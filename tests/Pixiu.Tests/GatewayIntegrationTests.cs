using System.Buffers.Binary;
using System.Net;
using System.Text;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class GatewayIntegrationTests
{
    private sealed class RecordingDualPlaneForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        private int _battleCount;
        private int _outerCount;

        public int BattleCount => Volatile.Read(ref _battleCount);
        public int OuterCount => Volatile.Read(ref _outerCount);

        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Interlocked.Increment(ref _battleCount);
            // Echo back with protoId + 1 (simulate Battle -> Client response)
            return session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
        }

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Interlocked.Increment(ref _outerCount);
            return session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
        }
    }

    private static GatewayOptions CreateAllProtocolsOptions(int idleTimeoutSec = 30)
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-test",
            Transport = new TransportServerOptions
            {
                MaxConnections = 2000,
                IdleTimeoutSeconds = idleTimeoutSec,
                IdleSweepIntervalSeconds = 1,
                SendTimeoutMs = 3000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
            OutboundShardCount = 8,
            OutboundShardByteBudget = 4 * 1024 * 1024,
        };

        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Udp });
        opts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Kcp,
            Kcp = new KcpTransportOptions { IntervalMs = 10, TickShards = 2 },
        });
        return opts;
    }

    [Fact]
    public async Task UnifiedGateway_TcpUdpKcp_SimultaneousAuthDualPlaneAndOutboundBatchPush()
    {
        var opts = CreateAllProtocolsOptions();
        var forwarder = new RecordingDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using var tcp = new TcpTestClient(opts.Protocol);
        await tcp.ConnectAsync(tcpEp);
        var tcpAuth = await tcp.AuthenticateAsync(roleId: 1001);
        Assert.True(tcpAuth.Ok);
        Assert.NotEqual(0u, tcpAuth.Seed);

        await using var udp = new UdpTestClient(udpEp, opts.Protocol);
        var udpAuth = await udp.AuthenticateAsync(roleId: 1002);
        Assert.True(udpAuth.Ok);

        await using var kcp = new KcpTestClient(kcpEp, conv: 777, opts.Protocol);
        var kcpAuth = await kcp.AuthenticateAsync(roleId: 1003, ct: cts.Token);
        Assert.True(kcpAuth.Ok);

        // 1. Heartbeat over TCP
        var hbReq = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(hbReq, 123456789L);
        await tcp.SendAsync(GatewayProtoIds.HeartbeatReq, 10, hbReq);
        var hbRes = await tcp.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.HeartbeatRes, hbRes.ProtoId);
        Assert.Equal(123456789L, BinaryPrimitives.ReadInt64BigEndian(hbRes.Payload.AsSpan(0, 8)));

        // 2. Battle plane (13001) & Outer plane (16001) across TCP, UDP, and KCP
        await tcp.SendAsync(13001, 11, "tcp-battle-move"u8);
        var tcpBattleRes = await tcp.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, tcpBattleRes.ProtoId);
        Assert.Equal("tcp-battle-move", Encoding.UTF8.GetString(tcpBattleRes.Payload));

        await udp.SendAsync(13001, 12, "udp-battle-move"u8);
        var udpBattleRes = await udp.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, udpBattleRes.ProtoId);
        Assert.Equal("udp-battle-move", Encoding.UTF8.GetString(udpBattleRes.Payload));

        await kcp.SendAsync(16001, 13, "kcp-outer-bag"u8);
        var kcpOuterRes = await kcp.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)16002, kcpOuterRes.ProtoId);
        Assert.Equal("kcp-outer-bag", Encoding.UTF8.GetString(kcpOuterRes.Payload));

        Assert.Equal(2, forwarder.BattleCount);
        Assert.Equal(1, forwarder.OuterCount);

        // 3. Sharded Outbound Dispatcher coalesced batch push to TCP & KCP roles
        Assert.True(gw.Outbound.TryEnqueue(1001, 13101, 101, "push-a"u8.ToArray()));
        Assert.True(gw.Outbound.TryEnqueue(1001, 13102, 102, "push-b"u8.ToArray()));
        Assert.True(gw.Outbound.TryEnqueue(1003, 13103, 103, "push-kcp"u8.ToArray()));

        var p1 = await tcp.ReceiveAsync(cts.Token);
        var p2 = await tcp.ReceiveAsync(cts.Token);
        var pk = await kcp.ReceiveAsync(cts.Token);

        Assert.Equal("push-a", Encoding.UTF8.GetString(p1.Payload));
        Assert.Equal("push-b", Encoding.UTF8.GetString(p2.Payload));
        Assert.Equal("push-kcp", Encoding.UTF8.GetString(pk.Payload));
        SpinWait.SpinUntil(() => gw.Outbound.TotalDispatched >= 3, millisecondsTimeout: 500);
        Assert.Equal(3, gw.Outbound.TotalDispatched);
    }

    [Fact]
    public async Task KcpTransport_LargeMultiMtuPayloadAndPacketLossRecovery()
    {
        var opts = CreateAllProtocolsOptions();
        var forwarder = new RecordingDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 12% simulated uplink packet loss + 8 KB payload (spans ~6 KCP MTU segments)
        await using var kcp = new KcpTestClient(kcpEp, conv: 9001, opts.Protocol, dropProbability: 0.12);
        var auth = await kcp.AuthenticateAsync(roleId: 9001, ct: cts.Token);
        Assert.True(auth.Ok);

        var largePayload = new byte[8192];
        Random.Shared.NextBytes(largePayload);

        for (uint i = 1; i <= 5; i++)
        {
            await kcp.SendAsync(13001, i + 10, largePayload);
            var res = await kcp.ReceiveAsync(cts.Token);
            Assert.Equal((ushort)13002, res.ProtoId);
            Assert.Equal(i + 10, res.MessageId);
            Assert.True(res.Payload.AsSpan().SequenceEqual(largePayload));
        }

        Assert.True(kcp.SimulatedDrops > 0, "Expected deterministic packet drops under 12% dropProbability across 5x8KB multi-MTU frames.");
    }

    [Fact]
    public async Task Security_UnauthenticatedPacketsDropped_AndDuplicateLoginKicksOldSession()
    {
        var opts = CreateAllProtocolsOptions();
        var forwarder = new RecordingDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Send Battle packet BEFORE authenticating -> must be dropped
        await using var c1 = new TcpTestClient(opts.Protocol);
        await c1.ConnectAsync(tcpEp);
        await c1.SendAsync(13001, 1, "hack-move"u8);

        // Send a Heartbeat right after to guarantee server has processed packet #1
        await c1.SendAsync(GatewayProtoIds.HeartbeatReq, 2, new byte[8]);
        var hb = await c1.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.HeartbeatRes, hb.ProtoId);
        Assert.Equal(0, forwarder.BattleCount);
        Assert.Equal(1, gw.Metrics.UnauthDropped);

        // 2. Authenticate c1 as Role 5000, then c2 as Role 5000 -> c1 must be kicked
        var a1 = await c1.AuthenticateAsync(5000, msgId: 3);
        Assert.True(a1.Ok);

        await using var c2 = new TcpTestClient(opts.Protocol);
        await c2.ConnectAsync(tcpEp);
        var a2 = await c2.AuthenticateAsync(5000, msgId: 4);
        Assert.True(a2.Ok);

        // c1 should observe EOF / disconnect
        await Assert.ThrowsAnyAsync<Exception>(() => c1.ReceiveAsync(cts.Token));
        Assert.True(gw.Sessions.TryGetByRoleId(5000, out var current));
        Assert.NotNull(current);
        Assert.True(current!.IsConnected);
    }

    [Fact]
    public async Task ShardedOutbound_EnforcesByteBudgetBackpressureAccurately()
    {
        var registry = new SessionRegistry();
        // Tiny 64KB byte budget to deterministically trigger backpressure
        await using var dispatcher = new ShardedOutboundDispatcher(
            registry,
            shardCount: 1,
            shardByteBudget: 64 * 1024,
            shardFrameLimit: 10000);

        var bigPayload = new byte[16 * 1024];
        var rejected = 0;
        for (var i = 0; i < 200; i++)
        {
            if (!dispatcher.TryEnqueue(1001, 13101, (uint)i, bigPayload))
            {
                rejected++;
            }
        }

        Assert.True(rejected > 0, "Expected 3.2MB burst into 64KB shard budget to reject excess frames.");
        Assert.True(dispatcher.TotalDroppedBackpressure > 0);
        Assert.Equal(rejected, dispatcher.TotalDroppedBackpressure);
    }

    [Fact]
    public void GatewaySession_Reset_ClearsAllFieldsCompletely()
    {
        var session = new GatewaySession(new ProtocolOptions())
        {
            PlayerId = 11,
            RoleId = 22,
            CryptoSeed = 33,
            IsAuthenticated = true,
            CurrentSceneKey = "map1:100001:1",
            BattleNodeId = "battle-3",
            RouteVersion = 7,
        };

        session.Reset();

        Assert.Equal(0, session.PlayerId);
        Assert.Equal(0, session.RoleId);
        Assert.Equal(0u, session.CryptoSeed);
        Assert.False(session.IsAuthenticated);
        Assert.False(session.IsSideChannel);
        Assert.Null(session.PrimarySession);
        Assert.Null(session.UnreliableChannel);
        Assert.Equal(string.Empty, session.CurrentSceneKey);
        Assert.Equal(string.Empty, session.BattleNodeId);
        Assert.Equal(0, session.RouteVersion);
    }
}
