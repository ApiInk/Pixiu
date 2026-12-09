using System.Buffers.Binary;
using System.Net;
using Pixiu.Battle.Core;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class BattleGatewayIntegrationTests
{
    [Fact]
    public async Task EndToEnd_ClientsOverTcpAndKcp_RouteThroughGatewayToStandaloneBattleAndReceiveMultiPlayerAoiBroadcast()
    {
        const long sceneId = 100001;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Start standalone Battle Server node (fixed 20ms tick for fast test)
        await using var battle = new BattleNodeServer("battle-1", new IPEndPoint(IPAddress.Loopback, 0), tickIntervalMs: 20);
        battle.GetOrCreateScene(sceneId);
        battle.Start();

        // 2. Start Gateway connected to Battle Server via Pixiu.InternalRpc
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-1",
            Transport = new TransportServerOptions { MaxConnections = 1000, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
            OutboundShardCount = 8,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Kcp });

        await using var bridge = new BattlePlaneBridge("gw-1");
        await bridge.ConnectBattleNodeAsync("battle-1", battle.BoundEndPoint!, cts.Token);

        await using var gw = new GatewayServer(gwOpts, battleForwarder: bridge);
        bridge.AttachOutbound(gw.Outbound);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;

        // 3. Connect Player A via TCP and Player B via KCP, authenticate & enter same scene
        await using var playerA = new TcpTestClient(gwOpts.Protocol);
        await playerA.ConnectAsync(tcpEp);
        var authA = await playerA.AuthenticateAsync(roleId: 10001);
        Assert.True(authA.Ok);
        Assert.True(await bridge.EnterSceneAsync("battle-1", sceneId, 10001, 100f, 100f, 0f, cts.Token));

        await using var playerB = new KcpTestClient(kcpEp, conv: 20002, gwOpts.Protocol);
        var authB = await playerB.AuthenticateAsync(roleId: 10002, ct: cts.Token);
        Assert.True(authB.Ok);
        Assert.True(await bridge.EnterSceneAsync("battle-1", sceneId, 10002, 200f, 200f, 0f, cts.Token));

        // Wait one tick for enters to settle
        await Task.Delay(50, cts.Token);

        // 4. Player A sends PlayerMoveSync (13001) -> Gateway -> InternalRpc -> Battle Scene -> PushMultiPlayerBatch -> Gateway -> Player A & Player B
        var movePayload = new byte[12];
        BinaryPrimitives.WriteSingleBigEndian(movePayload.AsSpan(0, 4), 150.5f);
        BinaryPrimitives.WriteSingleBigEndian(movePayload.AsSpan(4, 4), 250.25f);
        BinaryPrimitives.WriteSingleBigEndian(movePayload.AsSpan(8, 4), 1.5f);
        await playerA.SendAsync(BattleProtoIds.PlayerMoveSync, 77, movePayload);

        var recvA = await playerA.ReceiveAsync(cts.Token);
        var recvB = await playerB.ReceiveAsync(cts.Token);

        foreach (var pkt in new[] { recvA, recvB })
        {
            Assert.Equal(BattleProtoIds.PlayerMoveBroadcast, pkt.ProtoId);
            Assert.Equal(77u, pkt.MessageId);
            Assert.Equal(20, pkt.Payload.Length);
            Assert.Equal(10001L, BinaryPrimitives.ReadInt64BigEndian(pkt.Payload.AsSpan(0, 8)));
            Assert.Equal(150.5f, BinaryPrimitives.ReadSingleBigEndian(pkt.Payload.AsSpan(8, 4)));
            Assert.Equal(250.25f, BinaryPrimitives.ReadSingleBigEndian(pkt.Payload.AsSpan(12, 4)));
            Assert.Equal(1.5f, BinaryPrimitives.ReadSingleBigEndian(pkt.Payload.AsSpan(16, 4)));
        }

        // Verify Battle sent ONE multi-player batch frame for 2 recipients!
        Assert.True(bridge.MultiPushFramesReceived >= 1);
        Assert.True(bridge.MultiPushRecipientsFannedOut >= 2);
        Assert.True(battle.TryGetScene(sceneId, out var scene));
        Assert.Equal(2, scene!.PlayerCount);

        // 5. Verify graceful drain rejects new enters
        battle.BeginDrain();
        Assert.False(await bridge.EnterSceneAsync("battle-1", sceneId, 10003, 0f, 0f, 0f, cts.Token));
    }
}
