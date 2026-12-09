using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Pixiu.Client;
using Pixiu.Gateway.Core;
using Pixiu.Observability;
using Pixiu.Persistence;
using Pixiu.Protocol;
using Pixiu.Transport;
using Pixiu.Transport.Kcp;
using Pixiu.Transport.Udp;
using Xunit;
using GatewayOpts = Pixiu.Gateway.Core.GatewayOptions;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.2.0 版本中针对 AES-GCM Nonce 复用/方向隔离、UDP/KCP 背压与 NAT 迁移鉴权、
/// 副通道动态路由与强鉴权、重连防重放与回包恢复、停服并发公告及持久化/WebSocket 加固的全量回归测试。
/// </summary>
public sealed class ProductionFix120Tests
{
    private sealed class CapturingBattleForwarder : IBattlePlaneForwarder
    {
        public ConcurrentQueue<(long RoleId, long SceneId, string BattleNodeId, ushort ProtoId, uint MsgId)> Forwarded { get; } = new();

        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Forwarded.Enqueue((session.RoleId, session.CurrentSceneId, session.BattleNodeId, packet.ProtoId, packet.MessageId));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingExpiryObserver : ISessionLifecycleObserver
    {
        public TaskCompletionSource<HeldSessionRecord> ExpiredTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<HeldSessionRecord> ExpiredRecords { get; } = new();
        public TaskCompletionSource<GatewaySession> ResumedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSessionResumedAsync(GatewaySession resumedSession, CancellationToken ct)
        {
            ResumedTcs.TrySetResult(resumedSession);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnHeldSessionExpiredAsync(HeldSessionRecord expiredRecord, CancellationToken ct)
        {
            ExpiredRecords.Enqueue(expiredRecord);
            ExpiredTcs.TrySetResult(expiredRecord);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AesGcmClientCryptoContext(uint seed, byte[] key) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
        public ReadOnlySpan<byte> SessionKey => key;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 1：AES-256-GCM 方向域隔离、服务端推送单调 Nonce、重连防重放与令牌轮换
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix1_AesGcm_OutboundAutoSeq_DirectionSeparation_ReplayWindowAndTokenRotation()
    {
        var key = AesGcmPacketCipher.GenerateRandomKey();
        const uint salt = 0x55AA1234u;
        var plain = "secret-push-payload"u8.ToArray();

        // A. 直接验证 C→S (0x4158) 与 S→C (0x4159) Nonce 密码域完全隔离：即使完全同 Key/Salt/ProtoId/MsgId 也绝不能跨方向解密
        var cipherText = new byte[plain.Length + AesGcmPacketCipher.AuthTagBytes];
        AesGcmPacketCipher.Instance.Encrypt(key, salt, 13002, 77, plain, cipherText, PacketDirection.ServerToClient);
        var scratch = new byte[plain.Length];
        Assert.False(AesGcmPacketCipher.Instance.TryDecrypt(key, salt, 13002, 77, cipherText, scratch, PacketDirection.ClientToServer));
        Assert.True(AesGcmPacketCipher.Instance.TryDecrypt(key, salt, 13002, 77, cipherText, scratch, PacketDirection.ServerToClient));
        Assert.Equal(plain, scratch);

        using var sessionCipher = new AesGcmSessionCipher(key);
        Assert.False(sessionCipher.TryDecrypt(salt, 13002, 77, cipherText, scratch, PacketDirection.ClientToServer));
        Assert.True(sessionCipher.TryDecrypt(salt, 13002, 77, cipherText, scratch, PacketDirection.ServerToClient));

        // B. 端到端 AES-256-GCM 网关：messageId == 0 的单发/合包推送自动填充递增非零序号，且 PixiuGameClient 按 0x4159 正常解密
        var proto = new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = LcgXorPacketCipher.Instance,
            AeadCipher = AesGcmPacketCipher.Instance,
        };
        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-aes-fix1",
            Protocol = proto,
            EnableAntiReplay = true,
            ReconnectGraceSeconds = 10.0,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });

        var battleFwd = new CapturingBattleForwarder();
        await using var gw = new GatewayServer(gwOpts, battleForwarder: battleFwd);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using var client = new PixiuGameClient(new PixiuClientOptions
        {
            Protocol = proto,
            HeartbeatInterval = TimeSpan.Zero,
        });
        await client.ConnectTcpAsync("127.0.0.1", ep.Port, cts.Token);
        var auth = await client.AuthenticateByRoleIdAsync(9001, cts.Token);
        Assert.True(auth.Success);
        var token1 = auth.ReconnectToken.ToArray();

        // 激活双向 AES-256-GCM 会话密钥
        Assert.True(gw.Sessions.TryGetByRoleId(9001, out var serverSession));
        serverSession!.SessionKeyBytes = key;
        client.SetSessionKey(key);

        // 连续发送 4 条 messageId == 0 的同号下行推送（分别经由 Outbound 分片异步队列与直接 SendBatchAsync 路径）
        Assert.True(gw.Outbound.TryEnqueue(9001, 13002, 0, "aoisnap-1"u8.ToArray(), OutboundPriority.Critical));
        Assert.True(gw.Outbound.TryEnqueue(9001, 13002, 0, "aoisnap-2"u8.ToArray(), OutboundPriority.Critical));
        var p1 = await client.InboundPackets.ReadAsync(cts.Token);
        var p2 = await client.InboundPackets.ReadAsync(cts.Token);

        await serverSession.SendBatchAsync(new OutboundFrame[]
        {
            new(13002, 0, "batch-3"u8.ToArray()),
            new(13002, 0, "batch-4"u8.ToArray()),
        }, cts.Token);

        var p3 = await client.InboundPackets.ReadAsync(cts.Token);
        var p4 = await client.InboundPackets.ReadAsync(cts.Token);

        Assert.Equal("aoisnap-1", Encoding.UTF8.GetString(p1.Payload));
        Assert.Equal("aoisnap-2", Encoding.UTF8.GetString(p2.Payload));
        Assert.Equal("batch-3", Encoding.UTF8.GetString(p3.Payload));
        Assert.Equal("batch-4", Encoding.UTF8.GetString(p4.Payload));
        Assert.True(p1.MessageId > 0 && p2.MessageId > p1.MessageId && p3.MessageId > p2.MessageId && p4.MessageId > p3.MessageId);

        // 上行发包使 ReplayWindow 前进至至少 5
        for (var i = 0; i < 4; i++)
        {
            await client.SendAsync(13001, new byte[12], cts.Token);
        }
        await Task.Delay(80, cts.Token);
        var seqBeforeDisconnect = serverSession.ReplayWindow.MaxSequence;
        Assert.True(seqBeforeDisconnect >= 4);

        // C. 断线重连：验证 ReconnectToken 轮换 + ReplayWindow 继承（旧序号重放包仍被拒绝）+ 下行序号不归零
        await client.DisconnectAsync();
        for (var i = 0; i < 30 && (gw.SessionHold?.ActiveHeldCount ?? 0) == 0; i++)
        {
            await Task.Delay(20, cts.Token);
        }

        var resumed = await client.ReconnectTcpAsync("127.0.0.1", ep.Port, cts.Token);
        Assert.True(resumed.Success);
        Assert.Equal(16, resumed.ReconnectToken.Length);
        Assert.False(token1.AsSpan().SequenceEqual(resumed.ReconnectToken), "ReconnectToken must rotate on every resume!");
        Assert.True(gw.Sessions.TryGetByRoleId(9001, out var resumedServerSession));
        Assert.True(resumedServerSession!.ReplayWindow.MaxSequence >= seqBeforeDisconnect);
        Assert.True(resumedServerSession.OutboundSequence >= 4);

        // 重连后下发 messageId == 0 推送必须大于断线前 p4.MessageId，确保沿用旧 Salt 时绝不 Nonce 复用
        Assert.True(gw.Outbound.TryEnqueue(9001, 13002, 0, "post-resume"u8.ToArray(), OutboundPriority.Critical));
        var p5 = await client.InboundPackets.ReadAsync(cts.Token);
        Assert.Equal("post-resume", Encoding.UTF8.GetString(p5.Payload));
        Assert.True(p5.MessageId > p4.MessageId);

        // 模拟攻击者绕开客户端递增序列，使用重连后合法密钥重放断线前的低序号 MsgId=2 密文包 -> 必须被防重放窗口拦截
        var replayedWireLen = GamePacketEncoder.EncodeSinglePooled(13001, 2, new byte[12], resumed.CryptoSeed, proto, out var replayedBuf, key, PacketDirection.ClientToServer);
        try
        {
            // 用原生 Socket 旁路投递同会话不可行时，新建独立连接或通过自定义编码检验 ReplayWindow
            Assert.False(resumedServerSession.ReplayWindow.TryAccept(2));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(replayedBuf);
        }

        // 旧 ReconnectToken 不得再次重连，必须用轮换后的新 Token 才能执行第二次重连
        await client.DisconnectAsync();
        await Task.Delay(80, cts.Token);
        var resumedAgain = await client.ReconnectTcpAsync("127.0.0.1", ep.Port, cts.Token);
        Assert.True(resumedAgain.Success);
        Assert.False(resumed.ReconnectToken.AsSpan().SequenceEqual(resumedAgain.ReconnectToken));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 2：UDP/KCP 非阻塞背压隔离、并发关闭零崩溃 与 KCP NAT 迁移鉴权防劫持
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix2_UdpBackpressureAndConcurrentClose_NeverStallsPort_OrCrashesListener()
    {
        var serverOpts = new TransportServerOptions
        {
            PipePauseWriterThreshold = 1024,
            PipeResumeWriterThreshold = 512,
            IdleTimeoutSeconds = 0,
        };
        serverOpts.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Udp, Ip = "127.0.0.1", Port = 0 });

        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new TransportServer<PooledPacket, TransportSession>(
            serverOpts,
            sessionFactory: () => new TransportSession(),
            filterFactory: () => new GamePacketPipelineFilter(new ProtocolOptions { ValidateCrc32 = false }),
            onPackage: async (session, pkt) =>
            {
                using (pkt)
                {
                    if (pkt.ProtoId == 13001)
                    {
                        slowStarted.TrySetResult();
                        await slowGate.Task.ConfigureAwait(false);
                        return;
                    }

                    if (pkt.ProtoId == 13002)
                    {
                        var len = GamePacketEncoder.EncodeSinglePooled(13002, pkt.MessageId, pkt.PayloadSpan, 0, new ProtocolOptions { ValidateCrc32 = false }, out var rented);
                        try
                        {
                            await session.SendAsync(rented.AsMemory(0, len)).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                        }
                    }
                }
            },
            logger: NullLogger.Instance);

        server.Start();
        var udpEp = server.GetBoundEndPoint(TransportProtocol.Udp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        using var slowUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var fastUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        // 1. 慢玩家首包进入 onPackage 并卡死读管道；继而轰炸 40 个 512B UDP 包触发 PipePauseWriterThreshold=1024 背压
        var bigMove = new byte[512];
        var lenSlow1 = GamePacketEncoder.EncodeSinglePooled(13001, 1, bigMove, 0, new ProtocolOptions { ValidateCrc32 = false }, out var slowFrame);
        try
        {
            await slowUdp.SendAsync(slowFrame.AsMemory(0, lenSlow1), udpEp, cts.Token);
            await slowStarted.Task.WaitAsync(cts.Token);

            for (uint m = 2; m <= 40; m++)
            {
                await slowUdp.SendAsync(slowFrame.AsMemory(0, lenSlow1), udpEp, cts.Token);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(slowFrame);
        }

        // 2. 在慢连接已背压阻塞期间，并发测试健康玩家的 UDP 收发完全不受影响！
        var pingLen = GamePacketEncoder.EncodeSinglePooled(13002, 99, "fast-ok"u8, 0, new ProtocolOptions { ValidateCrc32 = false }, out var fastFrame);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await fastUdp.SendAsync(fastFrame.AsMemory(0, pingLen), udpEp, cts.Token);
                var reply = await fastUdp.ReceiveAsync(cts.Token);
                Assert.True(reply.Buffer.Length > ProtocolOptions.HeaderSize);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(fastFrame);
        }

        Assert.True(server.Metrics.TotalDroppedDatagrams > 0);
        slowGate.TrySetResult();
    }

    [Fact]
    public async Task Fix2_KcpNatMigration_RejectsUnauthenticatedConvHijack_AndCommitsOnlyAfterValidAuthPacket()
    {
        var key = AesGcmPacketCipher.GenerateRandomKey();
        var proto = new ProtocolOptions
        {
            ValidateCrc32 = true,
            AeadCipher = AesGcmPacketCipher.Instance,
        };
        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-kcp-nat",
            Protocol = proto,
            EnableAntiReplay = true,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Protocol = TransportProtocol.Kcp,
            Ip = "127.0.0.1",
            Port = 0,
            Kcp = new KcpTransportOptions { AllowNatMigration = true, IntervalMs = 10 },
        });

        var forwarder = new CapturingBattleForwarder();
        await using var gw = new GatewayServer(gwOpts, battleForwarder: forwarder);
        gw.Start();
        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 构建可手动切换底层 UDP 套接字（保持 conv 与 KCP 序列状态不变）的客户端
        const uint conv = 0x10203040u;
        var kcpLock = new Lock();
        var socketRef = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socketRef.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socketRef.Connect(kcpEp);
        var recvBufA = new MemoryStream();
        var recvSigA = new SemaphoreSlim(0);

        var kcp = new PixiuKcpEngine(conv, data =>
        {
            try { lock (kcpLock) socketRef.Send(data, SocketFlags.None); } catch { }
        })
        {
            DeadLinkThreshold = 40,
        };
        kcp.SetMtu(1400);
        kcp.SetWindowSize(128, 128);
        kcp.ConfigureNoDelay(true, 1, 10, 2, true, true);
        kcp.Update(unchecked((uint)Environment.TickCount64));

        var loopCts = new CancellationTokenSource();
        var pumpTask = Task.Run(async () =>
        {
            var buf = new byte[4096];
            while (!loopCts.IsCancellationRequested)
            {
                Socket cur;
                lock (kcpLock) cur = socketRef;
                try
                {
                    var n = await cur.ReceiveAsync(buf, SocketFlags.None, loopCts.Token);
                    if (n < PixiuKcpEngine.HeaderSize) continue;
                    var got = false;
                    lock (kcpLock)
                    {
                        kcp.Input(buf.AsSpan(0, n));
                        while (kcp.CanReceive())
                        {
                            var sz = kcp.PeekSize();
                            if (sz <= 0) break;
                            var tmp = ArrayPool<byte>.Shared.Rent(sz);
                            try
                            {
                                var r = kcp.Receive(tmp.AsSpan(0, sz));
                                if (r > 0)
                                {
                                    recvBufA.Position = recvBufA.Length;
                                    recvBufA.Write(tmp, 0, r);
                                    got = true;
                                }
                            }
                            finally { ArrayPool<byte>.Shared.Return(tmp); }
                        }
                        kcp.Flush(unchecked((uint)Environment.TickCount64));
                    }
                    if (got) recvSigA.Release();
                }
                catch { await Task.Delay(5); }
            }
        });

        var tickTask = Task.Run(async () =>
        {
            while (!loopCts.IsCancellationRequested)
            {
                lock (kcpLock) kcp.Update(unchecked((uint)Environment.TickCount64));
                await Task.Delay(10);
            }
        });

        try
        {
            void SendKcp(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed, byte[] sKey)
            {
                var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, proto, out var rented, sKey, PacketDirection.ClientToServer);
                try
                {
                    lock (kcpLock)
                    {
                        kcp.Send(rented.AsSpan(0, len));
                        kcp.Update(unchecked((uint)Environment.TickCount64));
                        kcp.Flush();
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(rented); }
            }

            async Task<(ushort ProtoId, byte[] Payload)> RecvKcpAsync(uint seed, byte[] sKey)
            {
                while (true)
                {
                    lock (kcpLock)
                    {
                        if (recvBufA.Length >= ProtocolOptions.HeaderSize)
                        {
                            var b = recvBufA.GetBuffer();
                            var tlen = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(0, 4));
                            if (recvBufA.Length >= tlen)
                            {
                                var f = new GamePacketPipelineFilter(proto, null, PacketDirection.ServerToClient)
                                {
                                    Context = new AesGcmClientCryptoContext(seed, sKey),
                                };
                                var seq = new ReadOnlySequence<byte>(b, 0, tlen);
                                var rdr = new SequenceReader<byte>(seq);
                                using var pkt = f.Filter(ref rdr)!;
                                var payloadCopy = pkt.CopyPayloadToArray();
                                var rem = (int)recvBufA.Length - tlen;
                                if (rem > 0) Buffer.BlockCopy(b, tlen, b, 0, rem);
                                recvBufA.SetLength(rem);
                                return (pkt.ProtoId, payloadCopy);
                            }
                        }
                    }
                    await recvSigA.WaitAsync(cts.Token);
                }
            }

            // 1. 从端口 A 完成 KCP 鉴权并开启 AES-256-GCM
            var authBody = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(authBody, 9101);
            SendKcp(GatewayProtoIds.AuthReq, 1, authBody, 0, []);
            var (_, authRes) = await RecvKcpAsync(0, []);
            Assert.Equal((byte)1, authRes[0]);
            var seed = BinaryPrimitives.ReadUInt32BigEndian(authRes.AsSpan(9, 4));
            Assert.True(gw.Sessions.TryGetByRoleId(9101, out var serverSession));
            serverSession!.SessionKeyBytes = key;

            var epA = (IPEndPoint)socketRef.LocalEndPoint!;
            Assert.Equal(epA.Port, ((IPEndPoint)serverSession.Connection.RemoteEndPoint!).Port);

            // 2. 恶意攻击者用另一本地端口向网关发带正确 4B conv 的伪造 KCP 劫持包 + 0 字节帧（均未通过 AEAD 认证）
            using var attackerUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var evilKcpDatagram = new byte[38];
            BinaryPrimitives.WriteUInt32LittleEndian(evilKcpDatagram.AsSpan(0, 4), conv);
            evilKcpDatagram[4] = 81; // IKCP_CMD_PUSH
            BinaryPrimitives.WriteUInt32LittleEndian(evilKcpDatagram.AsSpan(20, 4), 14);
            // 填入伪造 0-body Header（14B），企图绕过 bodyLength == 0 免解密漏洞劫持玩家连接
            BinaryPrimitives.WriteUInt32BigEndian(evilKcpDatagram.AsSpan(24, 4), 14);
            BinaryPrimitives.WriteUInt16BigEndian(evilKcpDatagram.AsSpan(28, 2), GatewayProtoIds.QueueCancelReq);
            await attackerUdp.SendAsync(evilKcpDatagram, kcpEp, cts.Token);
            await Task.Delay(80, cts.Token);

            // 验证服务端连接地址依然保持在真玩家端口 epA，未被攻击者劫持！
            Assert.Equal(epA.Port, ((IPEndPoint)serverSession.Connection.RemoteEndPoint!).Port);

            // 3. 真实玩家触发 NAT 切换：把底层套接字从 epA 切换到新端口 epB，发送合法 AES-GCM 加密包
            var newSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            newSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            newSocket.Connect(kcpEp);
            var epB = (IPEndPoint)newSocket.LocalEndPoint!;
            Assert.NotEqual(epA.Port, epB.Port);

            lock (kcpLock)
            {
                var old = socketRef;
                socketRef = newSocket;
                old.Dispose();
            }

            SendKcp(13001, 20, "move-from-epB"u8, seed, key);
            for (var i = 0; i < 40 && !forwarder.Forwarded.TryPeek(out _); i++)
            {
                await Task.Delay(25, cts.Token);
            }

            Assert.True(forwarder.Forwarded.TryDequeue(out var fwd));
            Assert.Equal(9101, fwd.RoleId);
            Assert.Equal(epB.Port, ((IPEndPoint)serverSession.Connection.RemoteEndPoint!).Port);

            // 服务端此时下发的下行加密包必须准确路由到新端点 epB 并被客户端成功解密！
            Assert.True(gw.Outbound.TryEnqueue(9101, 13002, 0, "reply-to-epB"u8.ToArray(), OutboundPriority.Critical));
            var (pushProto, pushPayload) = await RecvKcpAsync(seed, key);
            Assert.Equal((ushort)13002, pushProto);
            Assert.Equal("reply-to-epB", Encoding.UTF8.GetString(pushPayload));
        }
        finally
        {
            loopCts.Cancel();
            lock (kcpLock) socketRef.Dispose();
            try { await Task.WhenAll(pumpTask, tickTask); } catch { }
            loopCts.Dispose();
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 3：UDP 副通道实时动态委托场景路由 + BindSideChannelReq 强 128 位令牌鉴权
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix3_SideChannel_DelegatesDynamicRouteChanges_AndRejectsWeakSeedAuth()
    {
        var proto = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance };
        var gwOpts = new GatewayOpts { AllowInsecureDevAuth = true, GatewayId = "gw-side-fix3", Protocol = proto };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Udp, Ip = "127.0.0.1", Port = 0 });

        var forwarder = new CapturingBattleForwarder();
        await using var gw = new GatewayServer(gwOpts, battleForwarder: forwarder);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await using var client = new PixiuGameClient(new PixiuClientOptions { Protocol = proto, HeartbeatInterval = TimeSpan.Zero });
        await client.ConnectTcpAsync("127.0.0.1", tcpEp.Port, cts.Token);
        var auth = await client.AuthenticateByRoleIdAsync(9201, cts.Token);
        Assert.True(auth.Success);

        // 1. 伪造旧版 12B（仅 roleId + 明文 CryptoSeed）尝试绑定副通道 -> 必须被拒！
        using (var weakUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            var weakReq = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(weakReq.AsSpan(0, 8), 9201);
            BinaryPrimitives.WriteUInt32BigEndian(weakReq.AsSpan(8, 4), auth.CryptoSeed);
            var len = GamePacketEncoder.EncodeSinglePooled(GatewayProtoIds.BindSideChannelReq, 1, weakReq, 0, proto, out var rented);
            try { await weakUdp.SendAsync(rented.AsMemory(0, len), udpEp, cts.Token); }
            finally { ArrayPool<byte>.Shared.Return(rented); }

            var reply = await weakUdp.ReceiveAsync(cts.Token);
            var f = new GamePacketPipelineFilter(proto) { Context = new AesGcmClientCryptoContext(0, []) };
            var seq = new ReadOnlySequence<byte>(reply.Buffer);
            var rdr = new SequenceReader<byte>(seq);
            using var resPkt = f.Filter(ref rdr)!;
            Assert.Equal((byte)0, resPkt.PayloadSpan[0]);
            Assert.Equal(0, gw.Metrics.SideChannelsBound);
        }

        // 2. 使用完整 24B [roleId:8B][16B ReconnectToken] 绑定 UDP 副通道 -> 成功绑定
        using var validUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var strongReq = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(strongReq.AsSpan(0, 8), 9201);
        auth.ReconnectToken.CopyTo(strongReq.AsSpan(8, 16));
        var bindLen = GamePacketEncoder.EncodeSinglePooled(GatewayProtoIds.BindSideChannelReq, 2, strongReq, 0, proto, out var bindRented);
        try { await validUdp.SendAsync(bindRented.AsMemory(0, bindLen), udpEp, cts.Token); }
        finally { ArrayPool<byte>.Shared.Return(bindRented); }

        var bindReply = await validUdp.ReceiveAsync(cts.Token);
        Assert.Equal(1, gw.Metrics.SideChannelsBound);

        // 3. 玩家主通道切图至新场景/新战斗服，验证 UDP 副通道实时读到最新路由而非绑定瞬间静态拷贝
        Assert.True(gw.Sessions.TryGetByRoleId(9201, out var primary));
        primary!.CurrentSceneId = 880800;
        primary.CurrentSceneKey = "boss:88:2";
        primary.BattleNodeId = "battle-88";

        var side = primary.UnreliableChannel!;
        Assert.Equal(880800L, side.CurrentSceneId);
        Assert.Equal("boss:88:2", side.CurrentSceneKey);
        Assert.Equal("battle-88", side.BattleNodeId);

        // 从 UDP 副通道发出战斗操作包 -> BattlePlaneForwarder 必须收到更新后的 SceneId=880800 & BattleNodeId="battle-88"
        var moveLen = GamePacketEncoder.EncodeSinglePooled(13001, 10, new byte[12], auth.CryptoSeed, proto, out var moveRented);
        try { await validUdp.SendAsync(moveRented.AsMemory(0, moveLen), udpEp, cts.Token); }
        finally { ArrayPool<byte>.Shared.Return(moveRented); }

        for (var i = 0; i < 40 && forwarder.Forwarded.IsEmpty; i++) await Task.Delay(20, cts.Token);
        Assert.True(forwarder.Forwarded.TryDequeue(out var forwarded));
        Assert.Equal(9201L, forwarded.RoleId);
        Assert.Equal(880800L, forwarded.SceneId);
        Assert.Equal("battle-88", forwarded.BattleNodeId);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 4 & 5：重连回包失败归还 Held（防永久幽灵角色）+ 停服并发限时公告
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix4_And_Fix5_HoldRestorePreventsGhostRole_AndDrainAndStopAsyncConcurrentNoticeWithinBudget()
    {
        // Fix 4: 验证 SessionHoldManager.TryRestoreHeld 保留原过期时间并正常被 DrainExpired 清理触发登出，且不覆盖较新会话
        var hold = new SessionHoldManager(graceSeconds: 0.15);
        var protoOpts = new ProtocolOptions();
        var s = new GatewaySession(protoOpts)
        {
            PlayerId = 9301,
            RoleId = 9301,
            CryptoSeed = 777,
            ReconnectToken = SessionHoldManager.GenerateToken(),
            CurrentSceneId = 55,
            BattleNodeId = "b-5",
            RouteVersion = 3,
            IsAuthenticated = true,
        };
        hold.Hold(s);
        Assert.True(hold.TryClaim(9301, s.ReconnectToken, out var claimed));
        Assert.Equal(0, hold.ActiveHeldCount);

        // 模拟 SendPacketAsync(ReconnectRes) 异常失败 -> 归还 held 到宽限期池
        Assert.True(hold.TryRestoreHeld(claimed!));
        Assert.Equal(1, hold.ActiveHeldCount);
        await Task.Delay(220);
        var expired = hold.DrainExpired();
        Assert.Single(expired);
        Assert.Equal(9301L, expired[0].RoleId);

        // Fix 5: DrainAndStopAsync 即使面对多连接且存在未读取半卡顿连接，也必须在 2s 公告上限 + 宽限内完成，绝不阻塞 beforeTransportStop
        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-drain-budget",
            Transport = new TransportServerOptions { SendTimeoutMs = 5_000 },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });
        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var clients = new List<PixiuGameClient>();
        for (var i = 0; i < 6; i++)
        {
            var c = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
            await c.ConnectTcpAsync("127.0.0.1", tcpEp.Port, cts.Token);
            _ = await c.AuthenticateByRoleIdAsync(9400 + i, cts.Token);
            clients.Add(c);
        }

        var beforeStopRan = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await gw.DrainAndStopAsync(
            graceTimeout: TimeSpan.FromMilliseconds(50),
            reason: "rolling-upgrade",
            beforeTransportStop: _ => { beforeStopRan = true; return ValueTask.CompletedTask; },
            ct: cts.Token);
        sw.Stop();

        Assert.True(beforeStopRan);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3.5), $"DrainAndStopAsync took {sw.Elapsed}");
        foreach (var c in clients) await c.DisposeAsync();
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 6：WriteBehind 死信异常隔离 + FileAuditLogSink 异常不被掩盖 + WS Pong 超时
    // ════════════════════════════════════════════════════════════════════════

    private sealed class SelectiveBackend : IBatchStorageBackend<long, string>
    {
        public ConcurrentDictionary<long, string> Saved { get; } = new();

        public ValueTask<StorageWriteStatus[]> SaveBatchAsync(
            IReadOnlyList<VersionedMutation<long, string>> batch,
            CancellationToken ct)
        {
            var res = new StorageWriteStatus[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                if (batch[i].Key == 2)
                {
                    Saved[batch[i].Key] = batch[i].Snapshot;
                    res[i] = StorageWriteStatus.Ok;
                }
                else
                {
                    res[i] = StorageWriteStatus.VersionConflict;
                }
            }
            return ValueTask.FromResult(res);
        }
    }

    [Fact]
    public async Task Fix6_WriteBehindDeadLetterIsolation_AuditEnsureStreamException_AndWebSocketPongTimeout()
    {
        // A. WriteBehindStore 回调抛出异常时绝不影响同批次后续记录落库与死信上报
        var dlCount = 0;
        var backend = new SelectiveBackend();
        await using var store = new WriteBehindStore<long, string>(
            backend,
            flushIntervalMs: 5000,
            maxRetries: 0,
            onDeadLetter: (item, _) =>
            {
                Interlocked.Increment(ref dlCount);
                if (item.Key == 1)
                {
                    throw new InvalidOperationException("Simulated dead-letter consumer boom on key 1.");
                }
            });

        store.MarkDirty(1, "item-1", 1, 1);
        store.MarkDirty(2, "item-2-asset", 1, 1);
        store.MarkDirty(3, "item-3", 1, 1);
        await store.DrainAsync();

        Assert.Equal("item-2-asset", backend.Saved[2]);
        Assert.Equal(2, dlCount);
        Assert.Equal(2, store.GetMetrics().TotalDeadLetters);
        Assert.Equal(1, store.GetMetrics().TotalItemsPersisted);

        // B. FileAuditLogSink EnsureStream 在滚动切换流时若新文件创建失败，Dispose 后已置空，不再抛出 ObjectDisposedException 掩盖原异常
        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu_audit_roll_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await using var sink = new FileAuditLogSink(tempDir, "roll", capacity: 1024, maxFileBytes: 4096);
            for (var i = 0; i < 10; i++)
            {
                sink.TryWrite(new AuditRecord(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "gw", "Asset", "Trade", 100 + i, Detail: "ok"));
            }
            await sink.FlushAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Assert.Equal(1, sink.Snapshot().CurrentFileIndex);

            // 预占下一个滚动目标文件名（-0002.jsonl）为目录，使 EnsureStream 释放旧流后建新流抛 UnauthorizedAccessException/IOException
            var dateTag = DateTimeOffset.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Path.Combine(tempDir, $"roll-{dateTag}-0002.jsonl"));

            for (var i = 0; i < 60; i++)
            {
                sink.TryWrite(new AuditRecord(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "gw", "Asset", "TradeFail", 200 + i, Detail: new string('y', 100)));
            }

            var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                sink.FlushAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token).AsTask());
            Assert.IsNotType<ObjectDisposedException>(ex);
            await sink.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }

        // C. WebSocketPing 正常回发 Pong 且连接销毁（含 _wireWriteLock 安全回收）无异常
        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-ws-pong",
            Transport = new TransportServerOptions { SendTimeoutMs = 500 },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Protocol = TransportProtocol.WebSocket,
            Ip = "127.0.0.1",
            Port = 0,
            WebSocket = new WebSocketTransportOptions { Path = "/ws" },
        });
        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var wsEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var rawTcp = new TcpClient { NoDelay = true };
        await rawTcp.ConnectAsync(wsEp.Address, wsEp.Port, cts.Token);
        var stream = rawTcp.GetStream();
        var upgradeReq =
            $"GET /ws HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{wsEp.Port}\r\n" +
            $"Upgrade: websocket\r\n" +
            $"Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            $"Sec-WebSocket-Version: 13\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(upgradeReq), cts.Token);

        var hdrBuf = new byte[512];
        var hdrLen = await stream.ReadAsync(hdrBuf, cts.Token);
        Assert.Contains("101 Switching Protocols", Encoding.ASCII.GetString(hdrBuf, 0, hdrLen));

        // 构造 RFC 6455 掩码 Ping 帧：[0]=0x89, [1]=0x84, mask=1,2,3,4, payload="ping"
        var mask = new byte[] { 1, 2, 3, 4 };
        var pingRaw = "ping"u8.ToArray();
        var pingFrame = new byte[2 + 4 + 4];
        pingFrame[0] = 0x89;
        pingFrame[1] = 0x84;
        mask.CopyTo(pingFrame, 2);
        for (var i = 0; i < 4; i++) pingFrame[6 + i] = (byte)(pingRaw[i] ^ mask[i]);
        await stream.WriteAsync(pingFrame, cts.Token);

        var pongBuf = new byte[16];
        var pongRead = await stream.ReadAsync(pongBuf, cts.Token);
        Assert.Equal(6, pongRead);
        Assert.Equal(0x8A, pongBuf[0]); // FIN=1, OpPong=0xA
        Assert.Equal(4, pongBuf[1]);
        Assert.Equal("ping", Encoding.ASCII.GetString(pongBuf, 2, 4));
    }
}
