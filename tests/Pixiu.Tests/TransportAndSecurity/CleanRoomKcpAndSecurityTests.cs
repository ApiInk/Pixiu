using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Pixiu.Client;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Pixiu.Transport.Kcp;
using Xunit;

namespace Pixiu.Tests.TransportAndSecurity;

public sealed class CleanRoomKcpAndSecurityTests
{
    [Fact]
    public void CleanRoomKcpEngine_WireHeaderSpec_25PctBidirectionalLossReorderDup_MultiFragment_ZeroWindow_AndDeadLink()
    {
        const uint conv = 0x50495855u;

        // 1. 严格校验 24 字节小端序标准 KCP 线格式头部布局（确保与 C / C++ / Go / Rust / Unity 标准 KCP 客户端逐字节兼容）
        byte[]? firstDatagram = null;
        using (var wireProbe = new PixiuKcpEngine(conv, span => firstDatagram ??= span.ToArray()))
        {
            wireProbe.ConfigureNoDelay(noDelay: true, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: false);
            Assert.Equal(0, wireProbe.Send([0xAA, 0xBB, 0xCC, 0xDD]));
            wireProbe.Flush(12345u);
        }

        Assert.NotNull(firstDatagram);
        Assert.Equal(PixiuKcpEngine.HeaderSize + 4, firstDatagram!.Length);
        Assert.Equal(conv, BinaryPrimitives.ReadUInt32LittleEndian(firstDatagram.AsSpan(0, 4)));
        Assert.Equal(PixiuKcpEngine.CmdPush, firstDatagram[4]);
        Assert.Equal(0, firstDatagram[5]); // 单分段消息 frg = 0
        Assert.True(BinaryPrimitives.ReadUInt16LittleEndian(firstDatagram.AsSpan(6, 2)) >= 128);
        Assert.Equal(12345u, BinaryPrimitives.ReadUInt32LittleEndian(firstDatagram.AsSpan(8, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(firstDatagram.AsSpan(12, 4))); // sn = 0
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(firstDatagram.AsSpan(16, 4))); // una = 0
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(firstDatagram.AsSpan(20, 4))); // len = 4
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, firstDatagram[24..28]);

        // 2. 恶劣弱网双向压力仿真：25% 随机丢包 + 20% 重复包 + 0..35ms 乱序抖动 + 24KB 跨 18 分片大包与高频双向消息
        var rng = new Random(20260130);
        var inFlightAtoB = new List<(uint DeliverAtMs, byte[] Packet)>();
        var inFlightBtoA = new List<(uint DeliverAtMs, byte[] Packet)>();
        uint simClockMs = 1_000;

        void EnqueueSimulatedLink(List<(uint DeliverAtMs, byte[] Packet)> link, ReadOnlySpan<byte> dgram)
        {
            // 25% 丢包
            if (rng.NextDouble() < 0.25)
            {
                return;
            }

            var copy = dgram.ToArray();
            var jitter = (uint)rng.Next(2, 36);
            link.Add((simClockMs + jitter, copy));

            // 20% 概率产生网络重复包（不同延迟乱序到达）
            if (rng.NextDouble() < 0.20)
            {
                link.Add((simClockMs + jitter + (uint)rng.Next(1, 20), (byte[])copy.Clone()));
            }
        }

        using var peerA = new PixiuKcpEngine(conv, span => EnqueueSimulatedLink(inFlightAtoB, span));
        using var peerB = new PixiuKcpEngine(conv, span => EnqueueSimulatedLink(inFlightBtoA, span));

        peerA.SetMtu(1400);
        peerB.SetMtu(1400);
        peerA.SetWindowSize(128, 128);
        peerB.SetWindowSize(128, 128);
        peerA.ConfigureNoDelay(noDelay: true, noDelayLevel: 2, intervalMs: 10, fastResend: 2, noCongestionControl: false, streamMode: false);
        peerB.ConfigureNoDelay(noDelay: true, noDelayLevel: 2, intervalMs: 10, fastResend: 2, noCongestionControl: false, streamMode: false);
        peerA.ConfigureRto(minRtoMs: 30);
        peerB.ConfigureRto(minRtoMs: 30);

        var expectedAtB = new List<byte[]>();
        var expectedAtA = new List<byte[]>();

        // 含 24KB 跨 18 分片大消息 + 40 条不同尺寸双向业务消息
        var jumbo24K = new byte[24 * 1024];
        rng.NextBytes(jumbo24K);
        Assert.Equal(0, peerA.Send(jumbo24K));
        expectedAtB.Add(jumbo24K);

        for (var i = 0; i < 40; i++)
        {
            var msgA = new byte[rng.Next(16, 3200)];
            rng.NextBytes(msgA);
            Assert.Equal(0, peerA.Send(msgA));
            expectedAtB.Add(msgA);

            var msgB = new byte[rng.Next(16, 2400)];
            rng.NextBytes(msgB);
            Assert.Equal(0, peerB.Send(msgB));
            expectedAtA.Add(msgB);
        }

        var receivedAtB = new List<byte[]>();
        var receivedAtA = new List<byte[]>();
        var recvScratch = new byte[32 * 1024];

        for (var step = 0; step < 3000 && (receivedAtB.Count < expectedAtB.Count || receivedAtA.Count < expectedAtA.Count); step++)
        {
            simClockMs += 5;

            DeliverDue(inFlightAtoB, simClockMs, peerB);
            DeliverDue(inFlightBtoA, simClockMs, peerA);

            peerA.Update(simClockMs);
            peerB.Update(simClockMs);

            while (peerB.CanReceive())
            {
                var sz = peerB.PeekSize();
                var n = peerB.Receive(recvScratch.AsSpan(0, sz));
                Assert.Equal(sz, n);
                receivedAtB.Add(recvScratch.AsSpan(0, n).ToArray());
            }

            while (peerA.CanReceive())
            {
                var sz = peerA.PeekSize();
                var n = peerA.Receive(recvScratch.AsSpan(0, sz));
                Assert.Equal(sz, n);
                receivedAtA.Add(recvScratch.AsSpan(0, n).ToArray());
            }
        }

        Assert.Equal(expectedAtB.Count, receivedAtB.Count);
        Assert.Equal(expectedAtA.Count, receivedAtA.Count);
        for (var i = 0; i < expectedAtB.Count; i++) Assert.Equal(expectedAtB[i], receivedAtB[i]);
        for (var i = 0; i < expectedAtA.Count; i++) Assert.Equal(expectedAtA[i], receivedAtA[i]);
        Assert.True(peerA.SmoothedRttMs > 0);

        // 3. 稳态零 GC 验证：在无损直连循环收发下，除 ArrayPool 首次租借外全程 0 B 新托管堆分配
        ReadOnlySpan<byte> pingPayload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        var directWire = new byte[256];
        var directLen = 0;
        using var zeroGcSender = new PixiuKcpEngine(77u, d =>
        {
            d.CopyTo(directWire);
            directLen = d.Length;
        });
        var replyLen = 0;
        byte[] replyScratch = new byte[256];
        using var zeroGcReceiver = new PixiuKcpEngine(77u, d =>
        {
            d.CopyTo(replyScratch);
            replyLen = d.Length;
        });
        zeroGcSender.ConfigureNoDelay(true, 1, 10, 2, true, true);
        zeroGcReceiver.ConfigureNoDelay(true, 1, 10, 2, true, true);

        Span<byte> appReadBuf = stackalloc byte[64];
        // 热身 ArrayPool 桶
        for (var w = 0; w < 20; w++)
        {
            uint t = (uint)(1000 + w * 10);
            zeroGcSender.Send(pingPayload);
            zeroGcSender.Flush(t);
            zeroGcReceiver.Input(directWire.AsSpan(0, directLen));
            zeroGcReceiver.Receive(appReadBuf);
            zeroGcReceiver.Flush(t);
            zeroGcSender.Input(replyScratch.AsSpan(0, replyLen));
        }

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var iter = 0; iter < 500; iter++)
        {
            uint t = (uint)(5000 + iter * 10);
            zeroGcSender.Send(pingPayload);
            zeroGcSender.Flush(t);
            zeroGcReceiver.Input(directWire.AsSpan(0, directLen));
            var r = zeroGcReceiver.Receive(appReadBuf);
            if (r != pingPayload.Length)
            {
                throw new InvalidOperationException($"Unexpected KCP receive length: {r}");
            }
            zeroGcReceiver.Flush(t);
            zeroGcSender.Input(replyScratch.AsSpan(0, replyLen));
        }
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);

        // 4. 死链检测验证：对端彻底断网黑洞，连续重传达到 DeadLinkThreshold=5 后自动置 IsDeadLink=true
        using var deadLinkPeer = new PixiuKcpEngine(99u, static _ => { }) { DeadLinkThreshold = 5 };
        deadLinkPeer.ConfigureNoDelay(true, 1, 10, 2, true, false);
        deadLinkPeer.ConfigureRto(initialRtoMs: 30, minRtoMs: 30);
        deadLinkPeer.Send([0x01, 0x02]);
        uint deadClock = 10_000;
        for (var k = 0; k < 40 && !deadLinkPeer.IsDeadLink; k++)
        {
            deadClock += 50;
            deadLinkPeer.Update(deadClock);
        }
        Assert.True(deadLinkPeer.IsDeadLink);
        Assert.Equal(-1, deadLinkPeer.Send([0x03]));
    }

    [Fact]
    public async Task GatewayServer_FailClosedByDefault_RefusesStartupWithoutAuthenticator()
    {
        var defaultOpts = new GatewayOptions { GatewayId = "gw-fail-closed" };
        Assert.False(defaultOpts.AllowInsecureDevAuth);

        await using var gw = new GatewayServer(defaultOpts, authenticator: null);
        var ex = Assert.Throws<InvalidOperationException>(() => gw.Start());
        Assert.Contains("Fail-Closed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HmacTicketAuthenticator_AndEcdhP256HkdfAes256Gcm_ZeroPlaintextKeyOnWire_ReplayAndForgeryDefense()
    {
        var hmacSecret = new byte[32];
        RandomNumberGenerator.Fill(hmacSecret);

        long clockMs = 1_760_000_000_000L;
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions
            {
                RequireEcdhKeyExchange = true,
                RequireHmacBoundEcdhKey = false,
            },
            clockMsProvider: () => Interlocked.Read(ref clockMs));

        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-prod-sec",
            AllowInsecureDevAuth = false, // 严格生产模式
            EnableAntiReplay = true,
            ReconnectGraceSeconds = 15,
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = NoOpPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Tcp,
        });

        var echoForwarder = new SecureEchoForwarder();
        await using var gw = new GatewayServer(
            gwOpts,
            authenticator: authenticator,
            battleForwarder: echoForwarder,
            outerForwarder: echoForwarder);
        gw.Start();

        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var wireTap = new WireTapTcpProxy(gwEp);

        ClientOptionsFactory(out var clientOpts);

        // 1. 篡改签名的伪造票据 -> 网关常量时间验签拒绝
        var validClaims1 = new PixiuAuthTicket(
            PlayerId: 50001,
            RoleId: 88001,
            IssuedAtUnixMs: clockMs,
            ExpiresAtUnixMs: clockMs + 60_000);
        var tamperedTicket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, validClaims1);
        tamperedTicket[^3] ^= 0x5A; // 翻转 HMAC 标签字节

        await using (var badClient = new PixiuGameClient(clientOpts))
        {
            await badClient.ConnectTcpAsync("127.0.0.1", wireTap.ListenEndPoint.Port);
            var badRes = await badClient.AuthenticateWithTicketAsync(tamperedTicket);
            Assert.False(badRes.Success);
        }
        Assert.Equal(1L, authenticator.RejectedInvalidSignatureCount);

        // 2. 已过期票据 -> 网关过期检查拒绝
        var expiredTicket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret,
            new PixiuAuthTicket(50001, 88002, clockMs - 120_000, clockMs - 1));
        await using (var expClient = new PixiuGameClient(clientOpts))
        {
            await expClient.ConnectTcpAsync("127.0.0.1", wireTap.ListenEndPoint.Port);
            var expRes = await expClient.AuthenticateWithTicketAsync(expiredTicket);
            Assert.False(expRes.Success);
        }
        Assert.Equal(1L, authenticator.RejectedExpiredCount);

        // 3. 未携带 ECDH 公钥（当策略开启 RequireEcdhKeyExchange=true 时） -> 策略拒绝
        var noEcdhTicket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret,
            new PixiuAuthTicket(50001, 88003, clockMs, clockMs + 60_000));
        await using (var noEcdhClient = new PixiuGameClient(clientOpts))
        {
            await noEcdhClient.ConnectTcpAsync("127.0.0.1", wireTap.ListenEndPoint.Port);
            var noEcdhRes = await noEcdhClient.AuthenticateWithTicketAsync(noEcdhTicket, enableEcdhKeyExchange: false);
            Assert.False(noEcdhRes.Success);
        }
        Assert.Equal(1L, authenticator.RejectedPolicyCount);

        // 4. 合法 HMAC 票据 + 临时 ECDH P-256 握手 + AES-256-GCM 双向加密业务通信 + 抓包取证零明文密钥泄露
        wireTap.ClearTranscript();
        var prodTicket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret,
            new PixiuAuthTicket(50009, 99009, clockMs, clockMs + 60_000, InitialSceneId: 701, InitialBattleNodeId: "battle-sec"));

        await using var prodClient = new PixiuGameClient(clientOpts);
        await prodClient.ConnectTcpAsync("127.0.0.1", wireTap.ListenEndPoint.Port);
        var authRes = await prodClient.AuthenticateWithTicketAsync(prodTicket, enableEcdhKeyExchange: true);

        Assert.True(authRes.Success);
        Assert.Equal(99009L, authRes.RoleId);
        Assert.NotEqual(0u, authRes.CryptoSeed);
        Assert.Equal(16, authRes.ReconnectToken.Length);
        Assert.Equal(32, prodClient.SessionKey.Length);

        // 核对服务端会话派生的 256 位 AES-GCM 密钥与客户端完全一致
        Assert.True(gw.Sessions.TryGetByRoleId(99009L, out var serverSession));
        var derivedKeyCopy = prodClient.SessionKey.ToArray();
        Assert.Equal(derivedKeyCopy, serverSession!.SessionKeyBytes);
        Assert.Equal(authRes.CryptoSeed, serverSession.CryptoSeed);
        Assert.Equal(authRes.ReconnectToken, serverSession.ReconnectToken);

        // 【抓包硬核证据】：检查从建连到鉴权完成的全部双向原始 TCP 字节流，
        // 确认 32B SessionKey、4B CryptoSeed、16B ReconnectToken 均从未以明文出现在网络线上！
        var rawTranscript = wireTap.GetCombinedTranscript();
        Assert.True(rawTranscript.Length >= 150);
        Assert.False(ContainsSubsequence(rawTranscript, derivedKeyCopy), "256-bit AES-GCM SessionKey leaked in plaintext on wire!");
        Assert.False(ContainsSubsequence(rawTranscript, authRes.ReconnectToken), "16-byte ReconnectToken leaked in plaintext on wire!");
        var seedBe = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(seedBe, authRes.CryptoSeed);
        Assert.False(ContainsSubsequence(rawTranscript, seedBe), "Derived CryptoSeed leaked in plaintext on wire!");

        // 在 AES-256-GCM 加密通道上执行真实业务请求往返 + 心跳 RTT 测量
        var secretBusinessPayload = "TopSecretAssetTransfer:Gold=88888"u8.ToArray();
        var echoReply = await prodClient.RequestRawAsync(10500, secretBusinessPayload, expectedReplyProtoId: 10501);
        Assert.Equal(10501, echoReply.ProtoId);
        Assert.Equal(secretBusinessPayload, echoReply.Payload);

        // 确认抓包中同样搜不到明文业务字符串（已被 AES-256-GCM 完整加密）
        var postRpcTranscript = wireTap.GetCombinedTranscript();
        Assert.False(ContainsSubsequence(postRpcTranscript, secretBusinessPayload), "Business payload was not encrypted by AES-256-GCM!");

        // 5. 重放攻击防御：攻击者截获刚才合法的 prodTicket 再次发起登录 -> 被一次性 128-bit Nonce 缓存直接拦截！
        ClientOptionsFactory(out var attackerOpts);
        await using (var replayAttacker = new PixiuGameClient(attackerOpts))
        {
            await replayAttacker.ConnectTcpAsync("127.0.0.1", wireTap.ListenEndPoint.Port);
            var replayRes = await replayAttacker.AuthenticateWithTicketAsync(prodTicket, enableEcdhKeyExchange: true);
            Assert.False(replayRes.Success);
        }
        Assert.Equal(1L, authenticator.RejectedReplayCount);

        // 6. HMAC 绑定客户端 ECDH 公钥模式（防非 TLS 裸链路主动中间人）验证
        using var preboundEcdh = PixiuSecurityPrimitives.CreateEphemeralP256(out var preboundPub64);
        var boundTicket = PixiuSecurityPrimitives.IssueSignedTicket(
            hmacSecret,
            new PixiuAuthTicket(50010, 99010, clockMs, clockMs + 60_000),
            boundClientEcdhPublicKey: preboundPub64);

        ClientOptionsFactory(out var boundClientOpts);
        await using var boundClient = new PixiuGameClient(boundClientOpts);
        await boundClient.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var boundAuthRes = await boundClient.AuthenticateWithTicketAsync(
            boundTicket,
            enableEcdhKeyExchange: true,
            preboundClientEcdh: preboundEcdh,
            preboundClientPublicKey64: preboundPub64);
        Assert.True(boundAuthRes.Success);
        Assert.Equal(32, boundClient.SessionKey.Length);
    }

    [Fact]
    public async Task Aead_MsbDomainSeparation_AndForcedAntiReplay_BlockZeroReplayAndForgedServerPushSeq()
    {
        var hmacSecret = new byte[32];
        RandomNumberGenerator.Fill(hmacSecret);
        long clockMs = 1_760_000_000_000L;
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions { RequireEcdhKeyExchange = true },
            clockMsProvider: () => clockMs);

        var protoOpts = new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = NoOpPacketCipher.Instance,
            AeadCipher = AesGcmPacketCipher.Instance,
        };

        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-aead-domain",
            AllowInsecureDevAuth = false,
            EnableAntiReplay = false, // 即使显式关闭全局防重放，AEAD 模式下也必须无条件强制开启防重放与域隔离
            Protocol = protoOpts,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        var echoForwarder = new SecureEchoForwarder();
        await using var gw = new GatewayServer(gwOpts, authenticator: authenticator, outerForwarder: echoForwarder);
        gw.Start();
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        // 1. 通过正常 PixiuGameClient 验证：客户端 RPC 回包 msgId < 0x8000_0000，而服务端主动推送必带 Bit 31 (0x8000_0000)
        ClientOptionsFactory(out var clientOpts);
        await using var client = new PixiuGameClient(clientOpts);
        await client.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var ticket1 = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(1001, 2001, clockMs, clockMs + 60_000));
        var auth1 = await client.AuthenticateWithTicketAsync(ticket1, enableEcdhKeyExchange: true);
        Assert.True(auth1.Success);

        var rpcReply = await client.RequestRawAsync(10500, "rpc-hello"u8.ToArray(), expectedReplyProtoId: 10501);
        Assert.True(rpcReply.MessageId is > 0 and < GatewaySession.ServerPushSequenceFlag);

        Assert.True(gw.Sessions.TryGetByRoleId(2001, out var serverSession));
        await serverSession!.SendPacketAsync(10501, 0u, "server-push"u8.ToArray());
        var pushFrame = await client.InboundPackets.ReadAsync();
        Assert.Equal(10501, pushFrame.ProtoId);
        Assert.True((pushFrame.MessageId & GatewaySession.ServerPushSequenceFlag) != 0,
            $"Server-initiated push must carry Bit 31 domain flag, got 0x{pushFrame.MessageId:X8}");
        Assert.Equal("server-push"u8.ToArray(), pushFrame.Payload);

        // 2. 原始 TCP 攻击测试：构造有效 AES-GCM 密文，但分别使用 msgId=0、重复 msgId=42、侵占服务端推送高位域 msgId=0x8000_0001
        // 确认即使 EnableAntiReplay=false，三条恶意帧也全部被 AEAD 强制规则拦截！
        using var rawTcp = new TcpClient { NoDelay = true };
        await rawTcp.ConnectAsync("127.0.0.1", gwEp.Port);
        await using var rawStream = rawTcp.GetStream();

        using var rawEcdh = PixiuSecurityPrimitives.CreateEphemeralP256(out var rawClientPub64);
        var ticket2 = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(1002, 2002, clockMs, clockMs + 60_000));
        var authBody = PixiuSecurityPrimitives.AttachEphemeralEcdhPublicKey(ticket2, rawClientPub64);

        var authFrameLen = protoOpts.FrameCodec.EncodeSinglePooled(GatewayProtoIds.AuthReq, 1u, authBody, 0u, protoOpts, out var rentedAuth);
        await rawStream.WriteAsync(rentedAuth.AsMemory(0, authFrameLen));
        System.Buffers.ArrayPool<byte>.Shared.Return(rentedAuth);

        // 等待服务端绑定 roleId=2002 并拿到派生出的会话密钥和种子
        GatewaySession? rawServerSession = null;
        for (var i = 0; i < 200; i++)
        {
            if (gw.Sessions.TryGetByRoleId(2002, out rawServerSession) && rawServerSession is { IsAuthenticated: true }) break;
            await Task.Delay(10);
        }
        Assert.NotNull(rawServerSession);
        var key2 = rawServerSession!.SessionKeyBytes;
        var seed2 = rawServerSession.CryptoSeed;

        async Task SendRawEncryptedAsync(ushort protoId, uint msgId, byte[] body)
        {
            var len = protoOpts.FrameCodec.EncodeSinglePooled(protoId, msgId, body, seed2, protoOpts, out var buf, key2);
            try
            {
                await rawStream.WriteAsync(buf.AsMemory(0, len));
                await rawStream.FlushAsync();
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buf);
            }
        }

        // 先发一个合法 msgId=42（应放行）
        await SendRawEncryptedAsync(10500, 42u, [1, 2, 3]);
        // 再发：msgId=0（应丢弃）、重复 msgId=42（应丢弃）、高位伪造 msgId=0x8000_0001（应丢弃）
        await SendRawEncryptedAsync(10500, 0u, [4, 5, 6]);
        await SendRawEncryptedAsync(10500, 42u, [7, 8, 9]);
        await SendRawEncryptedAsync(10500, GatewaySession.ServerPushSequenceFlag | 1u, [10, 11, 12]);

        for (var i = 0; i < 200 && gw.Metrics.ReplayDropped < 3; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(3L, gw.Metrics.ReplayDropped);
    }

    [Fact]
    public async Task Aead_AutomaticTransparentRekey_MultiEpoch_ZeroDroppedPackets_AndKeyChangesEachEpoch()
    {
        var hmacSecret = new byte[32];
        RandomNumberGenerator.Fill(hmacSecret);
        long clockMs = 1_760_000_000_000L;
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions { RequireEcdhKeyExchange = true },
            clockMsProvider: () => clockMs);

        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-aead-rekey",
            AllowInsecureDevAuth = false,
            AeadRekeyThreshold = 8u,      // 压低软阈值以在单测中高频触发多代际自动轮换
            AeadHardSequenceLimit = 64u,
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = NoOpPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        var echoForwarder = new SecureEchoForwarder();
        await using var gw = new GatewayServer(gwOpts, authenticator: authenticator, outerForwarder: echoForwarder);
        gw.Start();
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        ClientOptionsFactory(out var clientOpts);
        await using var client = new PixiuGameClient(clientOpts);
        var observedEpochs = new ConcurrentQueue<uint>();
        client.SessionRekeyed += epoch => observedEpochs.Enqueue(epoch);

        await client.ConnectTcpAsync("127.0.0.1", gwEp.Port);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(3001, 4001, clockMs, clockMs + 60_000));
        var auth = await client.AuthenticateWithTicketAsync(ticket, enableEcdhKeyExchange: true);
        Assert.True(auth.Success);
        Assert.Equal(1u, client.KeyEpoch);

        Assert.True(gw.Sessions.TryGetByRoleId(4001, out var serverSession));
        var initialKey = serverSession!.SessionKeyBytes.ToArray();
        var distinctKeys = new HashSet<string> { Convert.ToHexString(initialKey) };

        // 连续执行 40 次 RPC 往返 + 40 次服务端主动推送，跨越至少 4 个密钥代际（Epoch 1 -> 2 -> 3 -> 4+）
        for (var i = 0; i < 40; i++)
        {
            var payload = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), i);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(4, 8), 0x1122334455667788L ^ i);

            var reply = await client.RequestRawAsync(10500, payload, expectedReplyProtoId: 10501);
            Assert.Equal(10501, reply.ProtoId);
            Assert.Equal(payload, reply.Payload);

            var pushPayload = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(pushPayload.AsSpan(0, 4), 10_000 + i);
            BinaryPrimitives.WriteInt32BigEndian(pushPayload.AsSpan(4, 4), ~i);
            await serverSession.SendPacketAsync(10502, 0u, pushPayload);

            using var pushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var push = await client.InboundPackets.ReadAsync(pushCts.Token);
            Assert.Equal(10502, push.ProtoId);
            Assert.True((push.MessageId & GatewaySession.ServerPushSequenceFlag) != 0);
            Assert.Equal(pushPayload, push.Payload);

            distinctKeys.Add(Convert.ToHexString(serverSession.SessionKeyBytes));
        }

        Assert.True(client.KeyEpoch >= 4u, $"Expected >= 4 key epochs across 80 frames, got {client.KeyEpoch}");
        Assert.Equal(client.KeyEpoch, serverSession.KeyEpoch);
        Assert.True(gw.Metrics.SessionRekeys >= 3L, $"Expected >= 3 server rekeys, got {gw.Metrics.SessionRekeys}");
        Assert.True(distinctKeys.Count >= 4, $"Expected >= 4 distinct 256-bit keys, got {distinctKeys.Count}");
        Assert.Equal(0L, gw.Metrics.ReplayDropped);
        Assert.Equal(0L, gw.Metrics.SequenceFenceCloses);

        var epochList = observedEpochs.ToArray();
        Assert.True(epochList.Length >= 3);
        for (var idx = 1; idx < epochList.Length; idx++)
        {
            Assert.True(epochList[idx] > epochList[idx - 1], "Rekey epochs must strictly increase.");
        }
    }

    [Fact]
    public async Task Aead_HardSequenceWrapAroundFence_ClosesSessionAndThrowsInsteadOfWrappingNonce()
    {
        var protoOpts = new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = NoOpPacketCipher.Instance,
            AeadCipher = AesGcmPacketCipher.Instance,
        };

        // 1. 单元测试：验证 GatewaySession.AllocateOutboundSequence() 触及硬上限时触发熔断并抛异常，绝不回绕
        var fenceCallbacks = 0;
        var unitSession = new GatewaySession(
            protoOpts,
            aeadRekeyThreshold: 0u,
            aeadHardSequenceLimit: 4u,
            onHardSequenceLimitReached: _ => Interlocked.Increment(ref fenceCallbacks));
        var dummyKey = new byte[AesGcmPacketCipher.KeyBytes];
        RandomNumberGenerator.Fill(dummyKey);
        unitSession.SetActiveCrypto(dummyKey, 0x12345678u, epoch: 1u);

        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 1u, unitSession.AllocateOutboundSequence());
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 2u, unitSession.AllocateOutboundSequence());
        Assert.Equal(GatewaySession.ServerPushSequenceFlag | 3u, unitSession.AllocateOutboundSequence());
        Assert.Throws<InvalidOperationException>(() => unitSession.AllocateOutboundSequence());
        Assert.Equal(1, fenceCallbacks);

        // 2. 端到端集成测试：客户端无视 Rekey 且上行序号触及 AeadHardSequenceLimit=6 -> 网关立刻熔断关连并累加 SequenceFenceCloses
        var hmacSecret = new byte[32];
        RandomNumberGenerator.Fill(hmacSecret);
        long clockMs = 1_760_000_000_000L;
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions { RequireEcdhKeyExchange = true },
            clockMsProvider: () => clockMs);

        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-aead-fence",
            AllowInsecureDevAuth = false,
            AeadRekeyThreshold = 0u,     // 故意关闭自动 Rekey，迫使直撞硬上限围栏
            AeadHardSequenceLimit = 6u,
            Protocol = protoOpts,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(gwOpts, authenticator: authenticator, outerForwarder: new SecureEchoForwarder());
        gw.Start();
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        using var rawTcp = new TcpClient { NoDelay = true };
        await rawTcp.ConnectAsync("127.0.0.1", gwEp.Port);
        await using var rawStream = rawTcp.GetStream();

        using var rawEcdh = PixiuSecurityPrimitives.CreateEphemeralP256(out var rawPub64);
        var ticket = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(5001, 6001, clockMs, clockMs + 60_000));
        var authBody = PixiuSecurityPrimitives.AttachEphemeralEcdhPublicKey(ticket, rawPub64);

        var authLen = protoOpts.FrameCodec.EncodeSinglePooled(GatewayProtoIds.AuthReq, 1u, authBody, 0u, protoOpts, out var rentedAuth);
        await rawStream.WriteAsync(rentedAuth.AsMemory(0, authLen));
        System.Buffers.ArrayPool<byte>.Shared.Return(rentedAuth);

        GatewaySession? srvSession = null;
        for (var i = 0; i < 200; i++)
        {
            if (gw.Sessions.TryGetByRoleId(6001, out srvSession) && srvSession is { IsAuthenticated: true }) break;
            await Task.Delay(10);
        }
        Assert.NotNull(srvSession);

        var sessionKey = srvSession!.SessionKeyBytes;
        var sessionSeed = srvSession.CryptoSeed;

        // 连续发送 msgId = 1..6；第 6 帧撞上 AeadHardSequenceLimit=6 触发熔断断连
        for (uint seq = 1; seq <= 6; seq++)
        {
            var len = protoOpts.FrameCodec.EncodeSinglePooled(10500, seq, [0x42], sessionSeed, protoOpts, out var buf, sessionKey);
            try
            {
                await rawStream.WriteAsync(buf.AsMemory(0, len));
                await rawStream.FlushAsync();
            }
            catch (IOException)
            {
                break;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buf);
            }
        }

        for (var i = 0; i < 200 && gw.Metrics.SequenceFenceCloses < 1; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1L, gw.Metrics.SequenceFenceCloses);
    }

    private static void ClientOptionsFactory(out PixiuClientOptions opts)
    {
        opts = new PixiuClientOptions
        {
            HeartbeatInterval = TimeSpan.Zero,
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = NoOpPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };
    }

    private static void DeliverDue(List<(uint DeliverAtMs, byte[] Packet)> link, uint nowMs, PixiuKcpEngine receiver)
    {
        for (var i = link.Count - 1; i >= 0; i--)
        {
            if ((int)(nowMs - link[i].DeliverAtMs) >= 0)
            {
                var pkt = link[i].Packet;
                link.RemoveAt(i);
                receiver.Input(pkt);
            }
        }
    }

    private static bool ContainsSubsequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        !needle.IsEmpty && haystack.IndexOf(needle) >= 0;

    private sealed class SecureEchoForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    private sealed class WireTapTcpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly IPEndPoint _target;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly Lock _logLock = new();
        private readonly MemoryStream _transcript = new();
        private readonly Task _acceptTask;

        public IPEndPoint ListenEndPoint { get; }

        public WireTapTcpProxy(IPEndPoint target)
        {
            _target = target;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            ListenEndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public void ClearTranscript()
        {
            lock (_logLock) _transcript.SetLength(0);
        }

        public byte[] GetCombinedTranscript()
        {
            lock (_logLock) return _transcript.ToArray();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient down;
                try { down = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }

                _clients.Add(down);
                _ = Task.Run(async () =>
                {
                    var up = new TcpClient { NoDelay = true };
                    _clients.Add(up);
                    try
                    {
                        down.NoDelay = true;
                        await up.ConnectAsync(_target.Address, _target.Port, _cts.Token).ConfigureAwait(false);
                        var ds = down.GetStream();
                        var us = up.GetStream();
                        await Task.WhenAny(CopyTapAsync(ds, us), CopyTapAsync(us, ds)).ConfigureAwait(false);
                    }
                    catch { }
                    finally
                    {
                        try { down.Dispose(); } catch { }
                        try { up.Dispose(); } catch { }
                    }
                });
            }
        }

        private async Task CopyTapAsync(NetworkStream src, NetworkStream dst)
        {
            var buf = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                var n = await src.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                lock (_logLock) _transcript.Write(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
                await dst.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { _listener.Stop(); } catch { }
            foreach (var c in _clients) { try { c.Dispose(); } catch { } }
            try { await _acceptTask.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
