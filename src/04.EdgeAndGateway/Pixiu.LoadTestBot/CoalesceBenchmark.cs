using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.LoadTestBot;

internal static class CoalesceBenchmark
{
    private sealed class FixedSeed(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
    }

    public static async Task RunAsync()
    {
        Console.WriteLine("======================================================================");
        Console.WriteLine("Pixiu Gateway Coalescing v2 + Dual-Channel + MTU Benchmark");
        Console.WriteLine("======================================================================");

        await RunProfileAsync(
            label: "Dual-Channel (TCP Crit + UDP 1200B Normal/Low) | 120Hz (0ms window)",
            enableDualChannel: true,
            enableAdaptive: true,
            maxWindowMs: 4,
            targetTickHz: 120,
            clientCount: 64,
            burstRounds: 120,
            interRoundDelayMs: 2);

        await RunProfileAsync(
            label: "Dual-Channel (TCP Crit + UDP 1200B Normal/Low) | 20Hz Adaptive (<=4ms)",
            enableDualChannel: true,
            enableAdaptive: true,
            maxWindowMs: 4,
            targetTickHz: 20,
            clientCount: 64,
            burstRounds: 120,
            interRoundDelayMs: 2);

        await RunProfileAsync(
            label: "Single-TCP (All Priorities on TCP 16KB)        | 20Hz Adaptive (<=4ms)",
            enableDualChannel: false,
            enableAdaptive: true,
            maxWindowMs: 4,
            targetTickHz: 20,
            clientCount: 64,
            burstRounds: 120,
            interRoundDelayMs: 2);
    }

    private static async Task RunProfileAsync(
        string label,
        bool enableDualChannel,
        bool enableAdaptive,
        int maxWindowMs,
        int targetTickHz,
        int clientCount,
        int burstRounds,
        int interRoundDelayMs)
    {
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-coalesce-bench",
            OutboundShardCount = 8,
            OutboundTcpMaxBatchBytes = 16 * 1024,
            OutboundKcpMaxBatchBytes = 1344,
            OutboundUdpMaxBatchBytes = 1200,
            OutboundEnableAdaptiveCoalescing = enableAdaptive,
            OutboundMaxCoalesceWindowMs = maxWindowMs,
            OutboundTargetTickHz = targetTickHz,
            MonitoringHttpPort = -1,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Udp, Ip = "127.0.0.1", Port = 0 });

        await using var gw = new GatewayServer(gwOpts);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var tcpClients = new TcpClient[clientCount];
        var udpClients = enableDualChannel ? new UdpClient[clientCount] : null;
        var seeds = new uint[clientCount];
        var roleIds = new long[clientCount];

        // 建连并鉴权全部压测客户端（若开启双通道则同步完成 UDP 副通道绑定握手）
        for (var i = 0; i < clientCount; i++)
        {
            var roleId = 50_000L + i;
            roleIds[i] = roleId;

            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(tcpEp.Address, tcpEp.Port, cts.Token);
            tcpClients[i] = tcp;

            var stream = tcp.GetStream();
            var authBody = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(authBody, roleId);
            await stream.WriteAsync(EncodeSingle(GatewayProtoIds.AuthReq, 1, authBody, 0), cts.Token);

            var (_, _, resPayload) = await ReadOneTcpAsync(stream, 0, cts.Token);
            var seed = BinaryPrimitives.ReadUInt32BigEndian(resPayload.AsSpan(9, 4));
            var reconnectToken = resPayload.AsSpan(13, 16);
            seeds[i] = seed;

            if (enableDualChannel)
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                udpClients![i] = udp;

                var bindBody = new byte[24];
                BinaryPrimitives.WriteInt64BigEndian(bindBody.AsSpan(0, 8), roleId);
                reconnectToken.CopyTo(bindBody.AsSpan(8, 16));
                await udp.SendAsync(EncodeSingle(GatewayProtoIds.BindSideChannelReq, 2, bindBody, 0), udpEp, cts.Token);
                _ = await udp.ReceiveAsync(cts.Token);
            }
        }

        // 启动客户端接收协程，精确统计 Critical(10100) 与 Normal(13002) 的端到端下发延迟
        var critLatenciesMs = new System.Collections.Concurrent.ConcurrentBag<double>();
        var normLatenciesMs = new System.Collections.Concurrent.ConcurrentBag<double>();
        long totalTcpFrames = 0;
        long totalUdpFrames = 0;
        int maxUdpDatagramBytes = 0;

        using var recvCts = new CancellationTokenSource();
        var recvTasks = new List<Task>(clientCount * (enableDualChannel ? 2 : 1));

        for (var i = 0; i < clientCount; i++)
        {
            var idx = i;
            var stream = tcpClients[idx].GetStream();
            var seed = seeds[idx];
            recvTasks.Add(Task.Run(async () =>
            {
                try
                {
                    while (!recvCts.IsCancellationRequested)
                    {
                        var (protoId, _, payload) = await ReadOneTcpAsync(stream, seed, recvCts.Token);
                        Interlocked.Increment(ref totalTcpFrames);
                        if (payload.Length >= 8)
                        {
                            var sentTs = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
                            var ms = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                            if (protoId == 10100) critLatenciesMs.Add(ms);
                            else if (protoId == 13002) normLatenciesMs.Add(ms);
                        }
                    }
                }
                catch { }
            }));

            if (enableDualChannel)
            {
                var udp = udpClients![idx];
                recvTasks.Add(Task.Run(async () =>
                {
                    var filter = new GamePacketPipelineFilter(new ProtocolOptions()) { Context = new FixedSeed(seed) };
                    try
                    {
                        while (!recvCts.IsCancellationRequested)
                        {
                            var res = await udp.ReceiveAsync(recvCts.Token);
                            var len = res.Buffer.Length;
                            int prevMax;
                            while (len > (prevMax = Volatile.Read(ref maxUdpDatagramBytes)))
                            {
                                if (Interlocked.CompareExchange(ref maxUdpDatagramBytes, len, prevMax) == prevMax) break;
                            }

                            var seq = new ReadOnlySequence<byte>(res.Buffer);
                            var reader = new SequenceReader<byte>(seq);
                            while (true)
                            {
                                var pkt = filter.Filter(ref reader);
                                if (pkt is null) break;
                                using (pkt)
                                {
                                    Interlocked.Increment(ref totalUdpFrames);
                                    if (pkt.ProtoId == 13002 && pkt.PayloadSpan.Length >= 8)
                                    {
                                        var sentTs = BinaryPrimitives.ReadInt64BigEndian(pkt.PayloadSpan[..8]);
                                        var ms = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                                        normLatenciesMs.Add(ms);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }));
            }
        }

        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();

        // 零散 + 突发混合负载：每轮为每个客户端发送 30 条 Normal 移动帧 + 10 条 Low 伤害飘字 + 1 条 Critical 聊天/技能帧
        var lowPayload = new byte[24];
        for (var r = 0; r < burstRounds; r++)
        {
            var ts = Stopwatch.GetTimestamp();
            var normBuf = new byte[40];
            BinaryPrimitives.WriteInt64BigEndian(normBuf.AsSpan(0, 8), ts);
            var critBuf = new byte[32];
            BinaryPrimitives.WriteInt64BigEndian(critBuf.AsSpan(0, 8), ts);

            for (var c = 0; c < clientCount; c++)
            {
                var rid = roleIds[c];
                // 30 条 Normal 帧（30 * 54B = 1,620B > 1,200B UDP MTU -> 必然触发协议感知 MTU 硬切分）
                for (var m = 0; m < 30; m++)
                    gw.Outbound.TryEnqueue(rid, 13002, (uint)(r * 100 + m), normBuf, OutboundPriority.Normal);
                // 10 条 Low 优先级伤害飘字帧
                for (var f = 0; f < 10; f++)
                    gw.Outbound.TryEnqueue(rid, 13030, (uint)(r * 100 + 50 + f), lowPayload, OutboundPriority.Low);
                // 1 条 Critical 关键技能/聊天帧（必须抢占低优先级且保持 0ms Nagle 零延迟直发）
                gw.Outbound.TryEnqueue(rid, 10100, (uint)(r + 1), critBuf, OutboundPriority.Critical);
            }

            if (interRoundDelayMs > 0)
            {
                await Task.Delay(interRoundDelayMs, cts.Token);
            }
        }

        // 短暂等待尾部在途下行帧彻底排空
        await Task.Delay(150, cts.Token);
        sw.Stop();
        var snap = gw.Outbound.Snapshot();
        var gc0 = GC.CollectionCount(0) - gc0Before;
        var gc1 = GC.CollectionCount(1) - gc1Before;
        var gc2 = GC.CollectionCount(2) - gc2Before;

        recvCts.Cancel();
        foreach (var t in tcpClients) t.Dispose();
        if (udpClients is not null) foreach (var u in udpClients) u.Dispose();
        await Task.WhenAll(recvTasks);

        var critArr = critLatenciesMs.ToArray();
        var normArr = normLatenciesMs.ToArray();
        Array.Sort(critArr);
        Array.Sort(normArr);

        static double Pct(double[] arr, double p) =>
            arr.Length == 0 ? 0 : arr[(int)Math.Clamp((arr.Length - 1) * p, 0, arr.Length - 1)];

        var avgBatchBytes = snap.TotalSocketBatches > 0 ? snap.TotalBatchWireBytes / (double)snap.TotalSocketBatches : 0;
        var avgFrames = snap.TotalSocketBatches > 0 ? snap.TotalDispatched / (double)snap.TotalSocketBatches : 0;

        Console.WriteLine();
        Console.WriteLine($"[{label}]");
        Console.WriteLine($"  Dispatched={snap.TotalDispatched:N0} | SocketBatches={snap.TotalSocketBatches:N0} | AvgFrames/Batch={avgFrames:F2} | AvgBatchBytes={avgBatchBytes:F0}B");
        Console.WriteLine($"  MTU Splits={snap.TotalMtuSplits:N0} | MaxUdpDatagram={maxUdpDatagramBytes}B | DualChannelOffloaded={snap.TotalDualChannelOffloaded:N0} | Window={snap.CurrentCoalesceWindowMs:F0}ms");
        Console.WriteLine($"  TCP Recv={totalTcpFrames:N0} | UDP Recv={totalUdpFrames:N0} | GC=({gc0}/{gc1}/{gc2})");
        Console.WriteLine($"  Critical Latency : P50={Pct(critArr, 0.50):F2}ms | P95={Pct(critArr, 0.95):F2}ms | P99={Pct(critArr, 0.99):F2}ms (n={critArr.Length:N0})");
        Console.WriteLine($"  Normal Latency   : P50={Pct(normArr, 0.50):F2}ms | P95={Pct(normArr, 0.95):F2}ms | P99={Pct(normArr, 0.99):F2}ms (n={normArr.Length:N0})");
    }

    private static byte[] EncodeSingle(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed)
    {
        var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, new ProtocolOptions(), out var rented);
        var copy = rented.AsSpan(0, len).ToArray();
        ArrayPool<byte>.Shared.Return(rented);
        return copy;
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Payload)> ReadOneTcpAsync(
        NetworkStream stream, uint seed, CancellationToken ct)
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

        var filter = new GamePacketPipelineFilter(new ProtocolOptions()) { Context = new FixedSeed(seed) };
        var seq = new ReadOnlySequence<byte>(full);
        var reader = new SequenceReader<byte>(seq);
        using var pkt = filter.Filter(ref reader)!;
        return (pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray());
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
}
