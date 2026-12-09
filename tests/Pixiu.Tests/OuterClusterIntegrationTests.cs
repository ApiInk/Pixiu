using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Pixiu.Gateway.Core;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Persistence;
using Pixiu.Protocol;
using Pixiu.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class OuterClusterIntegrationTests
{
    private sealed class EchoOuterHandler : IOuterPacketHandler
    {
        public ValueTask<OuterPacketResponse> HandleAsync(
            SessionAnchorState anchor,
            OuterPacketEnvelope envelope,
            IOuterGatewayPushSink pushSink,
            CancellationToken ct)
        {
            // Reply with [anchor.RoleId:8B][originalPayload]
            var reply = new byte[8 + envelope.Payload.Length];
            BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(0, 8), anchor.RoleId);
            envelope.Payload.CopyTo(reply.AsSpan(8));
            return ValueTask.FromResult(new OuterPacketResponse(true, 10501, reply));
        }
    }

    private sealed class FixedSeed(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
    }

    [Fact]
    public async Task EndToEnd_ClientGatewayOrleans10Silo_ClusterDirectory_PushBroadcast_AndWalExactOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        // 1. Start a real Orleans 10.4.2 Silo with OuterIngressServer (100% generic foundation)
        var handlerRegistry = new OuterPacketHandlerRegistry()
            .Register(10500, new EchoOuterHandler());
        var settlementProcessor = new DefaultSettlementEventProcessor();

        // Pick ephemeral ports for Orleans Silo & Orleans Gateway to avoid collisions
        var siloPort = GetFreeTcpPort();
        var orleansGwPort = GetFreeTcpPort();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: siloPort,
                gatewayPort: orleansGwPort,
                serviceId: "PixiuOuterTest",
                clusterId: $"test-{Guid.NewGuid():N}");
        });
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(handlerRegistry);
        builder.Services.AddSingleton<ISettlementEventProcessor>(settlementProcessor);
        builder.Services.AddSingleton(sp =>
            new OuterIngressServer(new IPEndPoint(IPAddress.Loopback, 0), sp.GetRequiredService<IGrainFactory>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());

        using var siloHost = builder.Build();
        await siloHost.StartAsync(cts.Token);

        var ingress = siloHost.Services.GetRequiredService<OuterIngressServer>();
        ingress.Start();
        var ingressEp = ingress.BoundEndPoint!;

        try
        {
            // 2. Connect NativeAOT-compatible OuterPlaneBridge (ZERO Orleans.Client!) + GatewayServer
            await using var outerBridge = new OuterPlaneBridge("gw-outer-test");
            await outerBridge.ConnectOuterSiloAsync(ingressEp, cts.Token);

            var gwOpts = new GatewayOptions
            {
                AllowInsecureDevAuth = true, GatewayId = "gw-outer-test",
                OutboundShardCount = 2,
            };
            gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });

            await using var gw = new GatewayServer(gwOpts, outerForwarder: outerBridge);
            outerBridge.AttachOutbound(gw.Outbound);
            gw.Start();

            // 3. Verify ClusterDirectoryGrain load-aware scheduling over InternalRpc
            await outerBridge.ReportNodeHeartbeatAsync("battle-heavy", 2, "10.0.0.1", 21001, 1, 78.0, 18.0, 2000, 4, cts.Token);
            await outerBridge.ReportNodeHeartbeatAsync("battle-light", 2, "10.0.0.2", 21002, 1, 14.0, 2.5, 300, 1, cts.Token);

            var best = await outerBridge.SelectBestBattleNodeAsync(cts.Token);
            Assert.NotNull(best);
            Assert.Equal("battle-light", best!.Value.NodeId);
            Assert.Equal(21002, best.Value.Port);

            // 4. Bind SessionAnchorGrains for two players and connect real TCP clients
            var bind1 = await outerBridge.BindSessionAsync(8001, "battle-light", 100001, "map:1:1", cts.Token);
            var bind2 = await outerBridge.BindSessionAsync(8002, "battle-light", 100001, "map:1:1", cts.Token);
            Assert.True(bind1.Accepted && bind1.RouteVersion == 1);
            Assert.True(bind2.Accepted && bind2.RouteVersion == 1);

            var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
            using var c1 = new TcpClient { NoDelay = true };
            using var c2 = new TcpClient { NoDelay = true };
            await c1.ConnectAsync(gwEp.Address, gwEp.Port, cts.Token);
            await c2.ConnectAsync(gwEp.Address, gwEp.Port, cts.Token);

            var seed1 = await AuthenticateTcpAsync(c1.GetStream(), 8001, cts.Token);
            var seed2 = await AuthenticateTcpAsync(c2.GetStream(), 8002, cts.Token);

            // 5. Client 1 sends OuterBusiness packet (10500) -> Gateway -> Orleans SessionAnchorGrain(8001) -> Echo Reply (10501)
            var reqBytes = "Hello-Orleans10"u8.ToArray();
            await c1.GetStream().WriteAsync(EncodeSingle(10500, 77, reqBytes, seed1), cts.Token);

            var (replyProto, replyMsgId, replyBody) = await ReadOneTcpAsync(c1.GetStream(), seed1, cts.Token);
            Assert.Equal((ushort)10501, replyProto);
            Assert.Equal(77u, replyMsgId);
            Assert.Equal(8001L, BinaryPrimitives.ReadInt64BigEndian(replyBody.AsSpan(0, 8)));
            Assert.Equal(reqBytes, replyBody.AsSpan(8).ToArray());

            // 6. Orleans Silo initiates Multi-Player Push back to BOTH Gateway clients via IOuterGatewayPushSink!
            var broadcastPayload = "Global-Notice-From-Orleans"u8.ToArray();
            await ingress.PushMultiPlayerAsync("gw-outer-test", new long[] { 8001, 8002 }, 10502, 88, 0, broadcastPayload, cts.Token);

            var push1 = await ReadOneTcpAsync(c1.GetStream(), seed1, cts.Token);
            var push2 = await ReadOneTcpAsync(c2.GetStream(), seed2, cts.Token);
            Assert.Equal((ushort)10502, push1.ProtoId);
            Assert.Equal(broadcastPayload, push1.Payload);
            Assert.Equal((ushort)10502, push2.ProtoId);
            Assert.Equal(broadcastPayload, push2.Payload);

            // 7. Battle FileWalOutbox -> Orleans SettlementConsumerGrain exact-once commit loop!
            var tempWal = Path.Combine(Path.GetTempPath(), $"pixiu_orleans_wal_{Guid.NewGuid():N}.wal");
            try
            {
                using var wal = new FileWalOutbox(tempWal);
                var batch = new List<OuterWalRecord>(20);
                for (long id = 1; id <= 20; id++)
                {
                    var rec = new WalOutboxRecord(id, 1, 100001, 5000 + id, 1, 8001, 2, 90000 + id, 250, 0);
                    wal.Append(in rec);
                    batch.Add(new OuterWalRecord(rec.EventId, rec.Kind, rec.SceneId, rec.TimestampMs, rec.ActorKind, rec.ActorId, rec.TargetKind, rec.TargetId, rec.Param1, rec.Param2));
                }
                wal.Flush();

                // First delivery -> all 20 processed & committed
                var committed1 = await outerBridge.ConsumeWalSettlementBatchAsync(100001, batch, cts.Token);
                Assert.Equal(20, committed1.Length);
                Assert.Equal(20, settlementProcessor.ProcessedCount);

                // Simulate Battle crash before MarkCommitted -> duplicate redelivery MUST be deduplicated (exact-once!)
                var committed2 = await outerBridge.ConsumeWalSettlementBatchAsync(100001, batch, cts.Token);
                Assert.Equal(20, committed2.Length);
                Assert.Equal(20, settlementProcessor.ProcessedCount); // STILL 20 -> ZERO double-credit!

                // Battle marks all returned EventIds committed in FileWalOutbox -> 0 uncommitted remain on reopen!
                foreach (var cid in committed2) wal.MarkCommitted(cid);
                wal.Flush();

                var remaining = wal.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Empty(remaining);
            }
            finally
            {
                if (File.Exists(tempWal)) File.Delete(tempWal);
            }
        }
        finally
        {
            await ingress.StopAsync();
            await siloHost.StopAsync(CancellationToken.None);
        }
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task<uint> AuthenticateTcpAsync(NetworkStream stream, long roleId, CancellationToken ct)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(body, roleId);
        await stream.WriteAsync(EncodeSingle(GatewayProtoIds.AuthReq, 1, body, 0), ct);
        var (proto, _, payload) = await ReadOneTcpAsync(stream, 0, ct);
        Assert.Equal(GatewayProtoIds.AuthRes, proto);
        Assert.Equal((byte)1, payload[0]);
        return BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(9, 4));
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
