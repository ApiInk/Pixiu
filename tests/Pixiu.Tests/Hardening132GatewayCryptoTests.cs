using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Pixiu.Client;
using Pixiu.Config;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Tests;

/// <summary>
/// v1.3.2 网关加密与配置加固专项回归测试：
/// M1 Rekey 与断线重连密钥代际错位（37 字节带代际号与密钥确认标签的 ReconnectRes + 客户端回滚）、
/// M2 已鉴权会话拒绝 ReconnectReq、M3 下行序号计数器随密钥原子切换、M4 显式 messageId 重复改派、
/// M5 主/副通道共享防重放窗口，以及监控端口/通配 IP/配置导出脱敏一致性。
/// </summary>
public sealed class Hardening132GatewayCryptoTests
{
    private const long ClockMs = 1_760_000_000_000L;

    // ════════════════════════════════════════════════════════════════════════
    // M1：ReconnectRes 密钥代际绑定与密钥确认标签
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void M1_SealedReconnectResponse_RoundTrip_EpochBound_AndTagRejectsWrongKeyOrTamper()
    {
        var oldKey = AesGcmPacketCipher.GenerateRandomKey();
        var newKey = AesGcmPacketCipher.GenerateRandomKey();
        const uint oldSeed = 0x1122_3344u;
        const uint newSeed = 0x5566_7788u;
        const long roleId = 424242;
        const int routeVersion = 3;
        var token = SessionHoldManager.GenerateToken();

        var res = BuildPlainReconnectResponse(routeVersion, oldSeed, token);
        PixiuSecurityPrimitives.SealReconnectResponse(oldKey, oldSeed, 1u, roleId, res);

        Assert.Equal(PixiuSecurityPrimitives.ReconnectResponseSealedBytes, res.Length);
        Assert.Equal((byte)2, res[0]);
        Assert.Equal(routeVersion, BinaryPrimitives.ReadInt32BigEndian(res.AsSpan(1, 4)));
        Assert.True(PixiuSecurityPrimitives.TryReadReconnectResponseKeyEpoch(res, out var epoch));
        Assert.Equal(1u, epoch);
        Assert.False(res.AsSpan(9, 16).SequenceEqual(token), "Rotated token must be masked on the wire.");

        // 客户端已切换至新代际密钥而网关仍是旧代际：必须被标签检测出来（原缺陷会静默得到乱码种子/令牌）
        Assert.False(PixiuSecurityPrimitives.TryOpenReconnectResponse(newKey, newSeed, roleId, res, out _, out _));

        // 选对代际密钥后正确还原
        Assert.True(PixiuSecurityPrimitives.TryOpenReconnectResponse(oldKey, oldSeed, roleId, res, out var seed, out var openedToken));
        Assert.Equal(oldSeed, seed);
        Assert.Equal(token, openedToken);

        // roleId / 种子不匹配一律拒绝
        Assert.False(PixiuSecurityPrimitives.TryOpenReconnectResponse(oldKey, oldSeed, roleId + 1, res, out _, out _));
        Assert.False(PixiuSecurityPrimitives.TryOpenReconnectResponse(oldKey, oldSeed ^ 1u, roleId, res, out _, out _));

        // 篡改 routeVersion / 掩码体 / keyEpoch / 标签任一字节均被拒绝
        foreach (var idx in new[] { 2, 6, 20, 24, 27, 30, 36 })
        {
            var tampered = res.ToArray();
            tampered[idx] ^= 0x01;
            Assert.False(
                PixiuSecurityPrimitives.TryOpenReconnectResponse(oldKey, oldSeed, roleId, tampered, out _, out _),
                $"Tampered byte {idx} must be rejected.");
        }

        // 同一密钥但声明不同代际号 -> HKDF 绑定代际，派生结果不同
        var res2 = BuildPlainReconnectResponse(routeVersion, oldSeed, token);
        PixiuSecurityPrimitives.SealReconnectResponse(oldKey, oldSeed, 2u, roleId, res2);
        Assert.False(res.AsSpan(5, 20).SequenceEqual(res2.AsSpan(5, 20)));

        // 旧版 25 字节应答不具备代际号与标签
        Assert.False(PixiuSecurityPrimitives.TryReadReconnectResponseKeyEpoch(res.AsSpan(0, 25), out _));
        Assert.False(PixiuSecurityPrimitives.TryOpenReconnectResponse(oldKey, oldSeed, roleId, res.AsSpan(0, 25), out _, out _));
    }

    [Fact]
    public async Task M1_ReconnectAfterUnackedRekey_ClientRollsBackToGatewayEpoch_AndContinuesOldSequence()
    {
        var hmacSecret = NewHmacSecret();
        await using var gw = StartAeadGateway(hmacSecret, "gw-132-m1-rollback");
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        await using var client = new PixiuGameClient(AeadClientOptions());
        await client.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(7001, 8001, ClockMs, ClockMs + 60_000));
        Assert.True((await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true)).Success);

        uint lastOldEpochMsgId = 0;
        for (var i = 0; i < 3; i++)
        {
            var reply = await client.RequestRawAsync(10500, new byte[] { (byte)i, 0x5A }, expectedReplyProtoId: 10501);
            lastOldEpochMsgId = reply.MessageId;
        }

        Assert.True(gw.Sessions.TryGetByRoleId(8001, out var server));
        var oldKey = server!.SessionKeyBytes.ToArray();
        var oldSeed = server.CryptoSeed;
        var oldWindow = server.SnapshotReplayWindow();
        var oldOutbound = server.OutboundSequence;

        // 触发一次透明 Rekey 并等待双方切换到代际 2
        Assert.True(await gw.TriggerSessionRekeyAsync(8001));
        await WaitUntilAsync(() => client.KeyEpoch == 2u && server.KeyEpoch == 2u, "rekey to epoch 2");

        // 模拟 RekeyAck 未抵达网关即断线：网关会话仍停留在旧代际（密钥、种子、防重放窗口、下行游标）
        server.SetActiveCrypto(oldKey, oldSeed, 1u);
        server.RestoreReplayWindow(oldWindow);
        server.OutboundSequence = oldOutbound + 1u;

        await client.DisconnectAsync();
        await WaitUntilAsync(() => gw.SessionHold!.ActiveHeldCount == 1, "session held");

        var reconn = await client.ReconnectTcpAsync("127.0.0.1", gwEp.Port);
        Assert.True(reconn.Success);
        Assert.Equal(1u, client.KeyEpoch);
        Assert.Equal(oldSeed, reconn.CryptoSeed);

        // 回滚后以旧密钥 + Rekey 前的出站游标继续通信：不会被恢复的防重放窗口拒绝，也不会复用旧 Nonce
        var after = await client.RequestRawAsync(10500, "after-rollback"u8.ToArray(), expectedReplyProtoId: 10501, timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("after-rollback"u8.ToArray(), after.Payload);
        Assert.True(after.MessageId > lastOldEpochMsgId, $"Sequence must continue past {lastOldEpochMsgId}, got {after.MessageId}.");
        Assert.Equal(0L, gw.Metrics.ReplayDropped);

        Assert.True(gw.Sessions.TryGetByRoleId(8001, out var resumed));
        Assert.Equal(1u, resumed!.KeyEpoch);
    }

    [Fact]
    public async Task M1_ReconnectWithMismatchedGatewayKey_FailsInsteadOfAcceptingGarbageSeed()
    {
        var hmacSecret = NewHmacSecret();
        await using var gw = StartAeadGateway(hmacSecret, "gw-132-m1-mismatch");
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        await using var client = new PixiuGameClient(AeadClientOptions());
        await client.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(7002, 8002, ClockMs, ClockMs + 60_000));
        Assert.True((await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true)).Success);
        var tokenBefore = client.ReconnectToken.ToArray();

        Assert.True(gw.Sessions.TryGetByRoleId(8002, out var server));
        // 网关暂存一把客户端从未持有的密钥（同代际号）-> 密钥确认标签必然不匹配
        server!.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), server.CryptoSeed, server.KeyEpoch);

        await client.DisconnectAsync();
        await WaitUntilAsync(() => gw.SessionHold!.ActiveHeldCount == 1, "session held");

        var reconn = await client.ReconnectTcpAsync("127.0.0.1", gwEp.Port);
        Assert.False(reconn.Success);
        Assert.Equal(tokenBefore, client.ReconnectToken);
    }

    // ════════════════════════════════════════════════════════════════════════
    // M2：已鉴权会话禁止 ReconnectReq
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task M2_ReconnectReqOnAuthenticatedSession_IsRejected_AndHeldRecordSurvives()
    {
        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-132-m2",
            AllowInsecureDevAuth = true,
            ReconnectGraceSeconds = 15,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        // 角色 A 登录后断线 -> 进入宽限期暂存
        await using var victim = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
        await victim.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var victimAuth = await victim.AuthenticateByRoleIdAsync(9101);
        Assert.True(victimAuth.Success);
        await victim.DisconnectAsync();
        await WaitUntilAsync(() => gw.SessionHold!.ActiveHeldCount == 1, "victim held");

        // 角色 B 已鉴权连接上携带 A 的令牌发起 ReconnectReq -> 必须以 ProtocolError 断开且不得认领 A 的暂存
        await using var attacker = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
        await attacker.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        Assert.True((await attacker.AuthenticateByRoleIdAsync(9102)).Success);
        Assert.True(gw.Sessions.TryGetByRoleId(9102, out var attackerSession));

        var req = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(0, 8), 9101);
        victimAuth.ReconnectToken.CopyTo(req.AsSpan(8, 16));
        await attacker.SendAsync(GatewayProtoIds.ReconnectReq, req);

        await WaitUntilAsync(() => !attackerSession!.IsConnected, "attacker session closed");
        Assert.Equal(0L, gw.Metrics.SessionResumes);
        Assert.True(gw.Metrics.ReplayDropped >= 1);
        Assert.Equal(1, gw.SessionHold!.ActiveHeldCount);

        // 合法所有者仍可正常重连
        var reconn = await victim.ReconnectTcpAsync("127.0.0.1", gwEp.Port);
        Assert.True(reconn.Success);
        // ReconnectRes 先写入网卡，服务端随后才递增 SessionResumes；
        // 客户端收到应答与指标递增跨线程竞争，必须等待而不是立即断言。
        await WaitUntilAsync(() => gw.Metrics.SessionResumes >= 1L, "session resumes metric");
        Assert.Equal(1L, gw.Metrics.SessionResumes);
    }

    // ════════════════════════════════════════════════════════════════════════
    // M3：下行序号计数器归属每代际密钥状态
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void M3_EachSessionOwnsIndependentCounter_AndMetadataSettersNeverRewindIt()
    {
        var a = new GatewaySession(AeadProtocol());
        var b = new GatewaySession(AeadProtocol());

        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 1u, a.AllocateOutboundSequence());
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 2u, a.AllocateOutboundSequence());
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 3u, a.AllocateOutboundSequence());

        // 不得通过静态单例共享初始计数器
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 1u, b.AllocateOutboundSequence());
        Assert.Equal(3u, a.OutboundSequence);

        // 激活会话密钥时游标单调继承
        a.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), 0x1234u, 1u);
        Assert.Equal(3u, a.OutboundSequence);
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 4u, a.AllocateOutboundSequence());

        // 元数据 setter 仅替换种子/代际/密钥，沿用同一序号空间
        a.CryptoSeed = 0x9999u;
        a.KeyEpoch = 5u;
        Assert.Equal(4u, a.OutboundSequence);
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 5u, a.AllocateOutboundSequence());

        // 断线恢复写回暂存游标
        a.OutboundSequence = 100u;
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 101u, a.AllocateOutboundSequence());
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 2u, b.AllocateOutboundSequence());
    }

    [Fact]
    public async Task M3_M4_RekeyCommit_StartsFreshPerKeyCounterAndGuard_AndDuplicateExplicitIdIsReassignedEndToEnd()
    {
        var hmacSecret = NewHmacSecret();
        await using var gw = StartAeadGateway(hmacSecret, "gw-132-m3m4");
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        await using var client = new PixiuGameClient(AeadClientOptions());
        await client.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(7003, 8003, ClockMs, ClockMs + 60_000));
        Assert.True((await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true)).Success);
        Assert.True(gw.Sessions.TryGetByRoleId(8003, out var server));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // M4：同一 (ProtoId, MessageId) 显式应答两次 -> 第二次被改派为服务端推送序号（绝不复用 Nonce）
        await server!.SendPacketAsync(10501, 77u, "first"u8.ToArray());
        await server.SendPacketAsync(10501, 77u, "second"u8.ToArray());
        var first = await client.InboundPackets.ReadAsync(cts.Token);
        var second = await client.InboundPackets.ReadAsync(cts.Token);
        Assert.Equal(77u, first.MessageId);
        Assert.Equal("first"u8.ToArray(), first.Payload);
        Assert.NotEqual(77u, second.MessageId);
        Assert.True((second.MessageId & GatewaySession.ServerPushSequenceFlag) != 0);
        Assert.Equal("second"u8.ToArray(), second.Payload);
        Assert.Equal(1L, gw.Metrics.ExplicitMessageIdReassigned);
        Assert.Equal(1L, server.ExplicitMessageIdReassignments);

        // 推进旧代际下行游标
        for (var i = 0; i < 5; i++)
        {
            await server.SendPacketAsync(10502, 0u, new byte[] { (byte)i });
            var push = await client.InboundPackets.ReadAsync(cts.Token);
            Assert.Equal(10502, push.ProtoId);
        }

        Assert.True(server.OutboundSequence >= 6u);

        // M3：Rekey 提交后新密钥自带独立计数器（从 0 起步），旧代际游标不会泄漏到新密钥
        Assert.True(await gw.TriggerSessionRekeyAsync(8003, cts.Token));
        await WaitUntilAsync(() => client.KeyEpoch == 2u && server.KeyEpoch == 2u, "rekey to epoch 2");
        Assert.Equal(0u, server.OutboundSequence);

        // M4：显式 messageId 守卫随 Rekey 提交重置
        Assert.Equal(77u, server.ResolveOutboundMessageId(10501, 77u));
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 1u, server.ResolveOutboundMessageId(10501, 77u));

        await server.SendPacketAsync(10502, 0u, "post-rekey"u8.ToArray());
        var postRekey = await client.InboundPackets.ReadAsync(cts.Token);
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 2u, postRekey.MessageId);
        Assert.Equal("post-rekey"u8.ToArray(), postRekey.Payload);
    }

    // ════════════════════════════════════════════════════════════════════════
    // M4：显式 messageId 守卫（单元级）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void M4_ExplicitMessageIdGuard_ReassignsDuplicatesAndPushDomain_EvictsOldest_AndResetsPerKey()
    {
        const uint flag = GatewaySession.ServerPushSequenceFlag;
        var reassignedCallbacks = 0;
        var s = new GatewaySession(AeadProtocol())
        {
            OnExplicitMessageIdReassigned = _ => Interlocked.Increment(ref reassignedCallbacks),
        };
        s.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), 0xABCDu, 1u);

        Assert.Equal(7u, s.ResolveOutboundMessageId(10501, 7u));
        Assert.Equal(flag | 1u, s.ResolveOutboundMessageId(10501, 7u));
        Assert.Equal(1L, s.ExplicitMessageIdReassignments);
        Assert.Equal(7u, s.ResolveOutboundMessageId(10502, 7u)); // 不同 ProtoId 不冲突

        // 侵占服务端推送域（Bit 31）的显式值一律改派
        Assert.Equal(flag | 2u, s.ResolveOutboundMessageId(10501, flag | 5u));
        Assert.Equal(2L, s.ExplicitMessageIdReassignments);
        Assert.Equal(2, reassignedCallbacks);

        // messageId == 0 仍走推送序号分配
        Assert.Equal(flag | 3u, s.ResolveOutboundMessageId(10501, 0u));

        // 容量用尽后绝不淘汰旧记录再复用同一 Nonce（新密钥拥有独立空守卫）
        s.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), 0xABCDu, 2u);
        for (var id = 1000u; id < 1000u + GatewaySession.ExplicitMessageIdGuardCapacity; id++)
        {
            Assert.Equal(id, s.ResolveOutboundMessageId(20000, id));
        }

        Assert.Equal(flag | 4u, s.ResolveOutboundMessageId(20000, 1000u));
        var lastId = 1000u + GatewaySession.ExplicitMessageIdGuardCapacity - 1u;
        Assert.Equal(flag | 5u, s.ResolveOutboundMessageId(20000, lastId));

        // 新密钥（新鉴权/恢复）拥有独立守卫
        s.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), 0xABCDu, 2u);
        Assert.Equal(lastId, s.ResolveOutboundMessageId(20000, lastId));

        // 非 AEAD 会话不启用守卫（无 Nonce 语义）
        var plain = new GatewaySession(new ProtocolOptions());
        Assert.Equal(7u, plain.ResolveOutboundMessageId(10501, 7u));
        Assert.Equal(7u, plain.ResolveOutboundMessageId(10501, 7u));
        Assert.Equal(0L, plain.ExplicitMessageIdReassignments);
    }

    // ════════════════════════════════════════════════════════════════════════
    // M5：主/副通道共享唯一防重放窗口
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void M5_SideChannelAndPrimary_ShareOwnerReplayWindowAndPushCounter_ThreadSafely()
    {
        var primary = new GatewaySession(AeadProtocol());
        var side = new GatewaySession(AeadProtocol());
        primary.SetActiveCrypto(AesGcmPacketCipher.GenerateRandomKey(), 0x7777u, 1u);
        primary.IsAuthenticated = true;
        Assert.Null(primary.AttachUnreliableChannel(side));

        // 同一 msgId 跨通道只能被接受一次
        Assert.True(side.TryAcceptInbound(5u));
        Assert.False(primary.TryAcceptInbound(5u));
        Assert.True(primary.TryAcceptInbound(6u));
        Assert.False(side.TryAcceptInbound(6u));
        Assert.Equal(6ul, primary.SnapshotReplayWindow().MaxSequence);
        Assert.Equal(primary.SnapshotReplayWindow().MaxSequence, side.SnapshotReplayWindow().MaxSequence);

        // 副通道共享主通道的密钥状态与下行序号空间
        var p1 = primary.AllocateOutboundSequence();
        var s1 = side.AllocateOutboundSequence();
        Assert.Equal(p1 + 1u, s1);

        // 两条通道在不同线程上并发投递完全相同的序号序列：任何序号都不得被接受两次
        var accepted = new ConcurrentDictionary<uint, int>();
        var duplicates = 0;
        Parallel.For(0, 2, channel =>
        {
            var session = channel == 0 ? primary : side;
            for (var id = 100u; id < 20_100u; id++)
            {
                if (session.TryAcceptInbound(id) && !accepted.TryAdd(id, channel))
                {
                    Interlocked.Increment(ref duplicates);
                }
            }
        });

        Assert.Equal(0, duplicates);
        Assert.NotEmpty(accepted);
    }

    // ════════════════════════════════════════════════════════════════════════
    // Config-1/2/3/4：监控端口、通配 IP、导出脱敏与禁用提示
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Config1_MonitoringPortZeroOnWildcard_RequiresBearerToken_ConsistentWithGatewayEnableRule()
    {
        var exposed = new PixiuGatewayNodeConfig { MonitoringHttpIp = "0.0.0.0", MonitoringHttpPort = 0 };
        Assert.Contains(exposed.Validate(), e => e.Contains(nameof(PixiuGatewayNodeConfig.MonitoringHttpBearerToken), StringComparison.Ordinal));

        var wildcard = new PixiuGatewayNodeConfig { MonitoringHttpIp = "*", MonitoringHttpPort = 0 };
        Assert.Contains(wildcard.Validate(), e => e.Contains(nameof(PixiuGatewayNodeConfig.MonitoringHttpBearerToken), StringComparison.Ordinal));

        exposed.MonitoringHttpBearerToken = "ops-token";
        Assert.Empty(exposed.Validate());

        var loopback = new PixiuGatewayNodeConfig { MonitoringHttpIp = "127.0.0.1", MonitoringHttpPort = 0 };
        Assert.Empty(loopback.Validate());

        var disabled = new PixiuGatewayNodeConfig { MonitoringHttpIp = "0.0.0.0", MonitoringHttpPort = -1 };
        Assert.Empty(disabled.Validate());
    }

    [Fact]
    public void Config2_WildcardIps_MapToAnyConsistently_InGatewayParsingAndOptionsConversion()
    {
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress("*"));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress(" * "));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress("0.0.0.0"));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress("Any"));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress("any"));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress(string.Empty));
        Assert.Equal(IPAddress.Any, GatewayServer.ParseListenAddress(null));
        Assert.Equal(IPAddress.Loopback, GatewayServer.ParseListenAddress("127.0.0.1"));
        Assert.Equal(IPAddress.Loopback, GatewayServer.ParseListenAddress("localhost"));
        Assert.Equal(IPAddress.IPv6Loopback, GatewayServer.ParseListenAddress("::1"));

        var cfg = new PixiuGatewayNodeConfig
        {
            BindIp = "*",
            MonitoringHttpIp = "*",
            MonitoringHttpPort = -1,
        };
        Assert.Empty(cfg.Validate());

        var opts = cfg.ToGatewayOptions();
        Assert.Equal("0.0.0.0", opts.MonitoringHttpIp);
        Assert.NotEmpty(opts.Transport.Listeners);
        Assert.All(opts.Transport.Listeners, l =>
        {
            Assert.Equal("0.0.0.0", l.Ip);
            Assert.Equal(IPAddress.Any, l.ToEndPoint().Address);
        });
    }

    [Fact]
    public void Config3_ToJson_RedactsSecretsByDefault_AndIncludeSecretsRoundTrips()
    {
        var hmacHex = Convert.ToHexString(NewHmacSecret());
        var cfg = new PixiuGatewayNodeConfig
        {
            NodeId = "gw-132-redact",
            MonitoringHttpBearerToken = "bearer-SECRET-132",
            AuthHmacSecretHex = hmacHex,
            WebSocketTlsCertPassword = "pfx-pass-132",
        };

        var redacted = PixiuNodeConfigLoader.ToJson(cfg);
        Assert.Contains("\"NodeId\": \"gw-132-redact\"", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("bearer-SECRET-132", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(hmacHex, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("pfx-pass-132", redacted, StringComparison.Ordinal);
        Assert.Contains("***", redacted, StringComparison.Ordinal);

        // 导出不得修改原配置对象
        Assert.Equal("bearer-SECRET-132", cfg.MonitoringHttpBearerToken);
        Assert.Equal(hmacHex, cfg.AuthHmacSecretHex);

        // 空密钥保持为空，不伪造占位符
        var emptySecrets = PixiuNodeConfigLoader.ToJson(new PixiuGatewayNodeConfig());
        Assert.DoesNotContain("***", emptySecrets, StringComparison.Ordinal);

        // 显式 includeSecrets: true 可完整往返加载
        var full = PixiuNodeConfigLoader.ToJson(cfg, includeSecrets: true);
        Assert.Contains("bearer-SECRET-132", full, StringComparison.Ordinal);

        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu-132-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "pixiu.gateway.json");
            File.WriteAllText(path, full);
            var loaded = PixiuNodeConfigLoader.LoadFromSources<PixiuGatewayNodeConfig>(
                [new JsonFilePixiuConfigSource(path, optional: false)],
                PixiuNodeConfigLoader.ApplyToGateway,
                validate: false);
            Assert.Equal("gw-132-redact", loaded.NodeId);
            Assert.Equal("bearer-SECRET-132", loaded.MonitoringHttpBearerToken);
            Assert.Equal(hmacHex, loaded.AuthHmacSecretHex);
            Assert.Equal("pfx-pass-132", loaded.WebSocketTlsCertPassword);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Config4_GatewayStart_LogsOneInformationalLine_WhenMonitoringDisabled()
    {
        var logger = new CapturingLogger();
        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-132-mon-off",
            AllowInsecureDevAuth = true,
            MonitoringHttpPort = -1,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(gwOpts, logger: logger);
        gw.Start();

        Assert.Null(gw.MonitoringEndPoint);
        Assert.Single(logger.Messages, m => m.Contains("monitoring HTTP endpoint is disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void H133_ReconnectResponse_TruncatedSealedPacket_FailsClosed()
    {
        var key = AesGcmPacketCipher.GenerateRandomKey();
        const uint seed = 0x3344_5566u;
        const long roleId = 9133;
        var res = BuildPlainReconnectResponse(5, seed, SessionHoldManager.GenerateToken());
        PixiuSecurityPrimitives.SealReconnectResponse(key, seed, 1u, roleId, res);

        Assert.True(PixiuSecurityPrimitives.TryOpenReconnectResponse(key, seed, roleId, res, out _, out _));
        Assert.False(PixiuSecurityPrimitives.TryOpenReconnectResponse(
            key, seed, roleId, res.AsSpan(0, PixiuSecurityPrimitives.ReconnectResponseLegacyBytes), out _, out _));
        Assert.False(PixiuSecurityPrimitives.TryReadReconnectResponseKeyEpoch(
            res.AsSpan(0, PixiuSecurityPrimitives.ReconnectResponseLegacyBytes), out _));
    }

    [Fact]
    public async Task H133_RekeyReplayWindow_IsEpochIsolated_AndTransitionSequencesSurvive()
    {
        var hmacSecret = NewHmacSecret();
        await using var gw = StartAeadGateway(hmacSecret, "gw-133-replay-epoch");
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var client = new PixiuGameClient(AeadClientOptions());
        await client.ConnectTcpAsync("127.0.0.1", ep.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret, new PixiuAuthTicket(9134, 9135, ClockMs, ClockMs + 60_000));
        Assert.True((await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true)).Success);
        Assert.True(gw.Sessions.TryGetByRoleId(9135, out var server));

        // 旧代际序号 1 已消费；新代际从 1 重新计数时必须能再次通过，且重复包仍被拒绝。
        Assert.True(server!.TryAcceptInbound(1u, usedPendingKey: false));
        Assert.False(server.TryAcceptInbound(1u, usedPendingKey: false));

        Assert.True(server.TryAcceptInbound(1u, usedPendingKey: true));
        Assert.True(server.TryAcceptInbound(2u, usedPendingKey: true));
        Assert.False(server.TryAcceptInbound(2u, usedPendingKey: true));
        Assert.False(server.TryAcceptInbound(1u, usedPendingKey: true));
    }

    [Fact]
    public async Task H134_ExplicitMessageIdGuard_NeverRecyclesOldNonceAfterCapacity()
    {
        var hmacSecret = NewHmacSecret();
        await using var gw = StartAeadGateway(hmacSecret, "gw-134-explicit-guard");
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var client = new PixiuGameClient(AeadClientOptions());
        await client.ConnectTcpAsync("127.0.0.1", ep.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret, new PixiuAuthTicket(9136, 9137, ClockMs, ClockMs + 60_000));
        Assert.True((await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true)).Success);
        Assert.True(gw.Sessions.TryGetByRoleId(9137, out var server));

        for (uint id = 1; id <= GatewaySession.ExplicitMessageIdGuardCapacity; id++)
        {
            Assert.Equal(id, server!.ResolveOutboundMessageId(10501, id));
        }

        var reused = server!.ResolveOutboundMessageId(10501, 1u);
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 1u, reused);
    }

    [Fact]
    public void AesGcmSessionCipher_ConcurrentEncryptAndDecrypt_IsThreadSafeAcrossThreads()
    {
        var key = AesGcmPacketCipher.GenerateRandomKey();
        const uint seed = 0x5566_7788u;
        using var cipher = new AesGcmSessionCipher(key);

        // 8 线程并发加密与解密同一会话句柄（覆盖 Linux OpenSSL 3 下 EVP_CIPHER_CTX 非线程安全回归）
        Parallel.For(0, 8, worker =>
        {
            var plain = new byte[64];
            var sealedBuf = new byte[plain.Length + AesGcmPacketCipher.AuthTagBytes];
            var decBuf = new byte[plain.Length];
            for (var i = 0; i < 400; i++)
            {
                var msgId = (uint)(worker * 10_000 + i + 1);
                BinaryPrimitives.WriteInt32BigEndian(plain.AsSpan(0, 4), worker);
                BinaryPrimitives.WriteInt32BigEndian(plain.AsSpan(4, 4), i);
                var dir = (worker & 1) == 0 ? PacketDirection.ClientToServer : PacketDirection.ServerToClient;

                cipher.Encrypt(seed, 10502, msgId, plain, sealedBuf, dir);
                Assert.True(cipher.TryDecrypt(seed, 10502, msgId, sealedBuf, decBuf, dir));
                Assert.True(plain.AsSpan().SequenceEqual(decBuf));
            }
        });
    }

    // ════════════════════════════════════════════════════════════════════════
    // 辅助设施
    // ════════════════════════════════════════════════════════════════════════

    private static byte[] BuildPlainReconnectResponse(int routeVersion, uint seed, byte[] token)
    {
        var res = new byte[PixiuSecurityPrimitives.ReconnectResponseSealedBytes];
        res[0] = 2;
        BinaryPrimitives.WriteInt32BigEndian(res.AsSpan(1, 4), routeVersion);
        BinaryPrimitives.WriteUInt32BigEndian(res.AsSpan(5, 4), seed);
        token.CopyTo(res.AsSpan(9, 16));
        return res;
    }

    private static byte[] NewHmacSecret()
    {
        var secret = new byte[32];
        RandomNumberGenerator.Fill(secret);
        return secret;
    }

    private static ProtocolOptions AeadProtocol() => new()
    {
        ValidateCrc32 = true,
        Cipher = NoOpPacketCipher.Instance,
        AeadCipher = AesGcmPacketCipher.Instance,
    };

    private static PixiuClientOptions AeadClientOptions() => new()
    {
        HeartbeatInterval = TimeSpan.Zero,
        Protocol = AeadProtocol(),
    };

    private static GatewayServer StartAeadGateway(byte[] hmacSecret, string gatewayId)
    {
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions { RequireEcdhKeyExchange = true },
            clockMsProvider: () => ClockMs);

        var gwOpts = new GatewayOptions
        {
            GatewayId = gatewayId,
            AllowInsecureDevAuth = false,
            ReconnectGraceSeconds = 15,
            AeadRekeyThreshold = 0u, // 关闭自动 Rekey，由测试精确控制轮换时机
            Protocol = AeadProtocol(),
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        var gw = new GatewayServer(gwOpts, authenticator: authenticator, outerForwarder: new EchoForwarder());
        gw.Start();
        return gw;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5_000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail($"Timed out after {timeoutMs} ms waiting for: {what}");
            }

            await Task.Delay(10);
        }
    }

    private sealed class EchoForwarder : IOuterPlaneForwarder
    {
        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception));
    }
}
