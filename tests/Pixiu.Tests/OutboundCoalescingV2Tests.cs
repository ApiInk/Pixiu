using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class OutboundCoalescingV2Tests
{
    private static async Task<GatewayServer> StartGatewayWithRetryAsync(GatewayOptions options)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            var gw = new GatewayServer(options);
            try
            {
                gw.Start();
                return gw;
            }
            catch (SocketException ex) when (
                ex.SocketErrorCode is SocketError.NoBufferSpaceAvailable or
                                     SocketError.AddressAlreadyInUse or
                                     SocketError.TryAgain)
            {
                // CI 上多组网络测试并行时可能瞬时耗尽临时端口/socket 缓冲；重建 GatewayServer 重试。
                try { await gw.DisposeAsync(); } catch { }
                if (attempt >= maxAttempts) throw;
                await Task.Delay(100 * attempt);
            }
            catch
            {
                try { await gw.DisposeAsync(); } catch { }
                throw;
            }
        }
    }

    private static byte[] EncodeFrame(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed)
    {
        var opts = new ProtocolOptions();
        var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, opts, out var rented);
        var copy = rented.AsSpan(0, len).ToArray();
        ArrayPool<byte>.Shared.Return(rented);
        return copy;
    }

    private static List<(ushort ProtoId, uint MsgId, byte[] Payload)> DecodeAllFrames(byte[] datagram, uint seed)
    {
        var filter = new GamePacketPipelineFilter(new ProtocolOptions())
        {
            Context = new FixedSeedContext(seed),
        };
        var seq = new ReadOnlySequence<byte>(datagram);
        var reader = new SequenceReader<byte>(seq);
        var result = new List<(ushort, uint, byte[])>();
        while (true)
        {
            var pkt = filter.Filter(ref reader);
            if (pkt is null) break;
            using (pkt)
            {
                result.Add((pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray()));
            }
        }
        return result;
    }

    private sealed class FixedSeedContext(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Payload)> ReadOneTcpPacketAsync(
        NetworkStream stream,
        uint seed,
        CancellationToken ct)
    {
        var header = new byte[ProtocolOptions.HeaderSize];
        await ReadExactAsync(stream, header, ct);
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var full = new byte[totalLen];
        header.CopyTo(full, 0);
        if (totalLen > ProtocolOptions.HeaderSize)
        {
            await ReadExactAsync(stream, full.AsMemory(ProtocolOptions.HeaderSize, totalLen - ProtocolOptions.HeaderSize), ct);
        }

        var decoded = DecodeAllFrames(full, seed);
        Assert.Single(decoded);
        return decoded[0];
    }

    private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> buf, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buf.Length)
        {
            var n = await stream.ReadAsync(buf[offset..], ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    [Fact]
    public async Task Udp_MtuHardSplit_PreventsIpFragmentation_When100EntitiesBurst()
    {
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-mtu-udp",
            OutboundShardCount = 1,
            OutboundUdpMaxBatchBytes = 1200,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Protocol = TransportProtocol.Udp,
            Ip = "127.0.0.1",
            Port = 0,
        });

        await using var gw = await StartGatewayWithRetryAsync(gwOpts);

        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        using var udpClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // 1. Authenticate over UDP
        var rolePayload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(rolePayload, 7001);
        var authReq = EncodeFrame(GatewayProtoIds.AuthReq, 1, rolePayload, seed: 0);
        await udpClient.SendAsync(authReq, udpEp, cts.Token);

        var authRecv = await udpClient.ReceiveAsync(cts.Token);
        var authFrames = DecodeAllFrames(authRecv.Buffer, seed: 0);
        Assert.Single(authFrames);
        Assert.Equal(GatewayProtoIds.AuthRes, authFrames[0].ProtoId);
        var seed = BinaryPrimitives.ReadUInt32BigEndian(authFrames[0].Payload.AsSpan(9, 4));

        // 2. Burst 100 AOI entity frames (40B payload -> 54B wire each -> 5,400B total >> 1,500B MTU!)
        var entityPayload = new byte[40];
        for (var i = 0; i < 100; i++)
        {
            Assert.True(gw.Outbound.TryEnqueue(7001, 13002, (uint)(1000 + i), entityPayload, OutboundPriority.Normal));
        }

        // 3. Receive raw UDP datagrams and verify EVERY datagram <= 1200B (0 IP fragmentation!)
        var receivedIds = new HashSet<uint>();
        var datagramCount = 0;
        var maxDatagramBytes = 0;

        while (receivedIds.Count < 100)
        {
            var dgram = await udpClient.ReceiveAsync(cts.Token);
            datagramCount++;
            if (dgram.Buffer.Length > maxDatagramBytes) maxDatagramBytes = dgram.Buffer.Length;
            Assert.True(dgram.Buffer.Length <= 1200, $"UDP datagram {dgram.Buffer.Length}B exceeded 1200B MTU cap!");

            foreach (var f in DecodeAllFrames(dgram.Buffer, seed))
            {
                receivedIds.Add(f.MsgId);
            }
        }

        Assert.Equal(100, receivedIds.Count);
        Assert.True(datagramCount >= 5, $"Expected >=5 MTU-safe UDP datagrams for 5,400B, got {datagramCount}");
        Assert.True(maxDatagramBytes <= 1200);
        Assert.True(gw.Outbound.TotalMtuSplits >= 1);
    }

    [Fact]
    public async Task DualChannel_TcpPrimaryPlusUdpSideChannel_IsolatesCriticalFromNormalAndLow_WithFallback()
    {
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-dual-channel",
            OutboundShardCount = 1,
            OutboundUdpMaxBatchBytes = 1200,
            OutboundTcpMaxBatchBytes = 16 * 1024,
            MonitoringHttpPort = 0, // Also verify 300s Observability JSON + Prometheus!
            MetricsSampleIntervalMs = 5000,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Udp, Ip = "127.0.0.1", Port = 0 });

        await using var gw = await StartGatewayWithRetryAsync(gwOpts);

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // 1. Primary TCP connect + AuthReq
        using var tcpClient = new TcpClient { NoDelay = true };
        await tcpClient.ConnectAsync(tcpEp.Address, tcpEp.Port, cts.Token);
        var tcpStream = tcpClient.GetStream();

        var authPayload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(authPayload, 8888);
        var authReq = EncodeFrame(GatewayProtoIds.AuthReq, 1, authPayload, seed: 0);
        await tcpStream.WriteAsync(authReq, cts.Token);

        var authRes = await ReadOneTcpPacketAsync(tcpStream, seed: 0, cts.Token);
        Assert.Equal(GatewayProtoIds.AuthRes, authRes.ProtoId);
        Assert.Equal((byte)1, authRes.Payload[0]);
        var seed = BinaryPrimitives.ReadUInt32BigEndian(authRes.Payload.AsSpan(9, 4));
        var reconnectToken = authRes.Payload.AsSpan(13, 16);

        // 2. Bind unreliable UDP side-channel via BindSideChannelReq([roleId:8B][reconnectToken:16B])
        using var udpClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var bindPayload = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(bindPayload.AsSpan(0, 8), 8888);
        reconnectToken.CopyTo(bindPayload.AsSpan(8, 16));
        var bindReq = EncodeFrame(GatewayProtoIds.BindSideChannelReq, 2, bindPayload, seed: 0);
        await udpClient.SendAsync(bindReq, udpEp, cts.Token);

        var bindRecv = await udpClient.ReceiveAsync(cts.Token);
        var bindFrames = DecodeAllFrames(bindRecv.Buffer, seed); // Encrypted with primary's CryptoSeed!
        Assert.Single(bindFrames);
        Assert.Equal(GatewayProtoIds.BindSideChannelRes, bindFrames[0].ProtoId);
        Assert.Equal((byte)1, bindFrames[0].Payload[0]);

        Assert.Equal(1, gw.Metrics.SideChannelsBound);
        Assert.True(gw.Sessions.TryGetByRoleId(8888, out var primarySession));
        Assert.NotNull(primarySession);
        Assert.True(primarySession!.HasActiveUnreliableChannel);

        // 3. Push mixed priorities: 10 Normal (Move) + 10 Low (DamageFloat) + 3 Critical (Chat/Skill)
        var movePayload = new byte[21];
        var floatPayload = new byte[23];
        var critPayload = new byte[32];

        for (var i = 0; i < 10; i++)
            Assert.True(gw.Outbound.TryEnqueue(8888, 13002, (uint)(100 + i), movePayload, OutboundPriority.Normal));
        for (var i = 0; i < 10; i++)
            Assert.True(gw.Outbound.TryEnqueue(8888, 13030, (uint)(200 + i), floatPayload, OutboundPriority.Low));
        for (var i = 0; i < 3; i++)
            Assert.True(gw.Outbound.TryEnqueue(8888, 10100, (uint)(300 + i), critPayload, OutboundPriority.Critical));

        // 4. Verify TCP receives ONLY the 3 Critical packets (ZERO Normal/Low pollution -> zero transport HOL!)
        var tcpReceived = new List<ushort>();
        for (var i = 0; i < 3; i++)
        {
            var pkt = await ReadOneTcpPacketAsync(tcpStream, seed, cts.Token);
            tcpReceived.Add(pkt.ProtoId);
        }
        Assert.All(tcpReceived, p => Assert.Equal((ushort)10100, p));

        // 5. Verify UDP side-channel receives ALL 20 Normal + Low packets (each datagram <= 1200B!)
        var udpMoves = 0;
        var udpFloats = 0;
        while (udpMoves + udpFloats < 20)
        {
            var dgram = await udpClient.ReceiveAsync(cts.Token);
            Assert.True(dgram.Buffer.Length <= 1200);
            foreach (var f in DecodeAllFrames(dgram.Buffer, seed))
            {
                if (f.ProtoId == 13002) udpMoves++;
                else if (f.ProtoId == 13030) udpFloats++;
                else Assert.Fail($"Unexpected Critical proto {f.ProtoId} on UDP side-channel!");
            }
        }
        Assert.Equal(10, udpMoves);
        Assert.Equal(10, udpFloats);
        Assert.True(gw.Outbound.TotalDualChannelOffloaded >= 20);

        // 6. Detach UDP side-channel -> verify transparent fallback of Normal frames back to TCP primary!
        var detached = primarySession.DetachUnreliableChannel();
        Assert.NotNull(detached);
        Assert.False(primarySession.HasActiveUnreliableChannel);

        Assert.True(gw.Outbound.TryEnqueue(8888, 13002, 999, movePayload, OutboundPriority.Normal));
        var fallbackPkt = await ReadOneTcpPacketAsync(tcpStream, seed, cts.Token);
        Assert.Equal((ushort)13002, fallbackPkt.ProtoId);
        Assert.Equal(999u, fallbackPkt.MsgId);

        // 7. Verify 300s Observability HTTP JSON + Prometheus expose the new Coalescing v2 metrics
        gw.MetricsSampler.SampleNow();
        using var http = new HttpClient();
        var baseUrl = $"http://127.0.0.1:{gw.MonitoringEndPoint!.Port}";
        var snapJson = await http.GetStringAsync($"{baseUrl}/api/metrics/snapshot", cts.Token);
        using var doc = JsonDocument.Parse(snapJson);
        var latest = doc.RootElement.GetProperty("latest");
        Assert.True(latest.GetProperty("outboundDualChannelOffloadedTotal").GetInt64() >= 20);
        Assert.True(latest.GetProperty("outboundAvgBatchBytes").GetDouble() > 0);
        Assert.True(latest.GetProperty("outboundAvgFramesPerBatch").GetDouble() >= 1.0);

        var prom = await http.GetStringAsync($"{baseUrl}/metrics", cts.Token);
        Assert.Contains("pixiu_outbound_avg_batch_bytes", prom);
        Assert.Contains("pixiu_outbound_mtu_splits_total", prom);
        Assert.Contains("pixiu_outbound_dual_channel_offloaded_total", prom);
    }

    [Fact]
    public async Task PriorityShedding_ProtectsCriticalLane_AndTickRateClampsAdaptiveWindow()
    {
        // 1. Tick-rate auto-clamp check: 120Hz -> 0ms adaptive window; 20Hz -> active adaptive window
        var reg = new SessionRegistry();
        await using var disp120Hz = new ShardedOutboundDispatcher(
            reg, shardCount: 1, enableAdaptiveCoalescing: true, maxCoalesceWindowMs: 4, targetTickHz: 120);
        Assert.Equal(0, disp120Hz.CurrentCoalesceWindowMs);

        await using var disp20Hz = new ShardedOutboundDispatcher(
            reg, shardCount: 1, enableAdaptiveCoalescing: true, maxCoalesceWindowMs: 4, targetTickHz: 20);
        Assert.True(disp20Hz.CurrentCoalesceWindowMs >= 1);

        // 2. Priority shedding: Low sheds >70%, Normal sheds >85%, Critical succeeds up to 100%!
        // Use a tiny 64KB shard budget & enqueue large payloads faster than offline drain or fill deterministically.
        await using var shedDisp = new ShardedOutboundDispatcher(
            reg,
            shardCount: 1,
            shardByteBudget: 64 * 1024,
            shardFrameLimit: 10000,
            shedLowThresholdPct: 70.0,
            shedNormalThresholdPct: 85.0);

        // Pre-fill rapidly with 12KB frames while checking priority boundaries
        var chunk = new byte[12 * 1024];
        var lowShedObserved = false;
        var normalShedObserved = false;
        var criticalSucceededAfterShed = false;

        for (var round = 0; round < 50 && (!lowShedObserved || !normalShedObserved || !criticalSucceededAfterShed); round++)
        {
            // Push 4 Critical (48KB = 75%) -> Low should be rejected (>70%)
            for (var i = 0; i < 4; i++) shedDisp.TryEnqueue(1, 10100, (uint)i, chunk, OutboundPriority.Critical);
            if (!shedDisp.TryEnqueue(1, 13030, 900, chunk, OutboundPriority.Low) && shedDisp.TotalPriorityShedLow > 0)
            {
                lowShedObserved = true;
            }

            // Push 1 more Critical (~60KB = 93%) -> Normal should be rejected (>85%), while a 1KB Critical still fits!
            shedDisp.TryEnqueue(1, 10100, 901, chunk, OutboundPriority.Critical);
            if (!shedDisp.TryEnqueue(1, 13002, 902, chunk, OutboundPriority.Normal) && shedDisp.TotalPriorityShedNormal > 0)
            {
                normalShedObserved = true;
                if (shedDisp.TryEnqueue(1, 10100, 903, new byte[512], OutboundPriority.Critical))
                {
                    criticalSucceededAfterShed = true;
                }
            }
        }

        Assert.True(lowShedObserved, "Low priority should shed above 70% shard budget");
        Assert.True(normalShedObserved, "Normal priority should shed above 85% shard budget");
        Assert.True(criticalSucceededAfterShed, "Critical priority should still succeed in protected final 15% budget");
    }
}
