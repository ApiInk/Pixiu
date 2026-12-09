using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 纯服务端 RFC 6455 WebSocket（ws:// 与 wss://）端到端集成测试套件。
/// </summary>
public sealed class WebSocketIntegrationTests
{
    private sealed class EchoDualPlaneForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        private int _battleCount;
        private int _outerCount;

        public int BattleCount => Volatile.Read(ref _battleCount);
        public int OuterCount => Volatile.Read(ref _outerCount);

        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Interlocked.Increment(ref _battleCount);
            return session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
        }

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Interlocked.Increment(ref _outerCount);
            return session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
        }
    }

    private sealed class WebSocketTestClient : IAsyncDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly ProtocolOptions _options;
        private readonly List<byte> _rxBuffer = new(4096);
        private readonly byte[] _chunk = new byte[16 * 1024];

        public uint Seed { get; set; }
        public string? NegotiatedSubProtocol => _ws.SubProtocol;

        public WebSocketTestClient(ProtocolOptions options, string? subProtocol = null, bool acceptAnyCert = false)
        {
            _options = options;
            if (!string.IsNullOrEmpty(subProtocol))
            {
                _ws.Options.AddSubProtocol(subProtocol);
            }
            if (acceptAnyCert)
            {
                _ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }
        }

        public Task ConnectAsync(Uri uri, CancellationToken ct = default) => _ws.ConnectAsync(uri, ct);

        public Task SendAsync(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, CancellationToken ct = default)
        {
            var frame = TestWireHelper.EncodePacket(protoId, msgId, payload, Seed, _options);
            return _ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }

        public async Task SendFragmentedAsync(
            ushort protoId,
            uint msgId,
            ReadOnlyMemory<byte> payload,
            int fragmentSize,
            CancellationToken ct = default)
        {
            var frame = TestWireHelper.EncodePacket(protoId, msgId, payload.Span, Seed, _options);
            var offset = 0;
            while (offset < frame.Length)
            {
                var count = Math.Min(fragmentSize, frame.Length - offset);
                var isLast = offset + count >= frame.Length;
                await _ws.SendAsync(
                    new ArraySegment<byte>(frame, offset, count),
                    WebSocketMessageType.Binary,
                    endOfMessage: isLast,
                    ct);
                offset += count;
            }
        }

        public async Task<RawTestPacket> ReceiveAsync(CancellationToken ct = default)
        {
            while (true)
            {
                if (_rxBuffer.Count >= ProtocolOptions.HeaderSize)
                {
                    var hdr = new byte[4];
                    _rxBuffer.CopyTo(0, hdr, 0, 4);
                    var totalLen = BinaryPrimitives.ReadInt32BigEndian(hdr);
                    if (_rxBuffer.Count >= totalLen)
                    {
                        var frame = new byte[totalLen];
                        _rxBuffer.CopyTo(0, frame, 0, totalLen);
                        _rxBuffer.RemoveRange(0, totalLen);
                        return TestWireHelper.DecodePacket(frame, Seed, _options);
                    }
                }

                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(_chunk), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new EndOfStreamException("WebSocket closed by server.");
                }

                for (var i = 0; i < result.Count; i++)
                {
                    _rxBuffer.Add(_chunk[i]);
                }
            }
        }

        public async Task<(bool Ok, long RoleId, uint Seed)> AuthenticateAsync(long roleId, uint msgId = 1, CancellationToken ct = default)
        {
            var req = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(req, roleId);
            await SendAsync(GatewayProtoIds.AuthReq, msgId, req, ct);
            var res = await ReceiveAsync(ct);
            Assert.Equal(GatewayProtoIds.AuthRes, res.ProtoId);
            var ok = res.Payload[0] == 1;
            var echoedRole = BinaryPrimitives.ReadInt64BigEndian(res.Payload.AsSpan(1, 8));
            var seed = BinaryPrimitives.ReadUInt32BigEndian(res.Payload.AsSpan(9, 4));
            if (ok) Seed = seed;
            return (ok, echoedRole, seed);
        }

        public Task CloseGracefullyAsync(CancellationToken ct = default) =>
            _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client-bye", ct);

        public ValueTask DisposeAsync()
        {
            _ws.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static X509Certificate2 CreateSelfSignedLoopbackCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());

        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Windows SslStream 需要可导出/持久化的 PFX 证书上下文以启用私钥签名
        var pfx = ephemeral.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    [Fact]
    public async Task WebSocket_ClientWebSocket_Auth_Heartbeat_DualPlane_CoalescedPush_AndMetrics()
    {
        var metricsPort = GetFreeTcpPort();
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-ws-test",
            MonitoringHttpIp = "127.0.0.1",
            MonitoringHttpPort = metricsPort,
            MetricsSampleIntervalMs = 5000,
            OutboundShardCount = 4,
            OutboundShardByteBudget = 4 * 1024 * 1024,
            Transport = new TransportServerOptions
            {
                MaxConnections = 1000,
                IdleTimeoutSeconds = 30,
                SendTimeoutMs = 3000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.WebSocket,
            WebSocket = new WebSocketTransportOptions
            {
                Path = "/ws",
                SubProtocol = "pixiu.v1",
            },
        });

        var forwarder = new EchoDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var wsEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var ws = new WebSocketTestClient(opts.Protocol, subProtocol: "pixiu.v1");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{wsEp.Port}/ws?token=preview"), cts.Token);
        Assert.Equal("pixiu.v1", ws.NegotiatedSubProtocol);

        // 1. 认证 + 动态加密种子协商
        var auth = await ws.AuthenticateAsync(roleId: 3001, ct: cts.Token);
        Assert.True(auth.Ok);
        Assert.Equal(3001L, auth.RoleId);
        Assert.NotEqual(0u, auth.Seed);

        // 2. 心跳
        var hbReq = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(hbReq, 987654321L);
        await ws.SendAsync(GatewayProtoIds.HeartbeatReq, 2, hbReq, cts.Token);
        var hbRes = await ws.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.HeartbeatRes, hbRes.ProtoId);
        Assert.Equal(987654321L, BinaryPrimitives.ReadInt64BigEndian(hbRes.Payload.AsSpan(0, 8)));

        // 3. 双平面转发（战斗平面 + 外围业务平面）
        await ws.SendAsync(13001, 3, "ws-battle-skill"u8, cts.Token);
        var battleRes = await ws.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, battleRes.ProtoId);
        Assert.Equal("ws-battle-skill", Encoding.UTF8.GetString(battleRes.Payload));

        await ws.SendAsync(16001, 4, "ws-outer-chat"u8, cts.Token);
        var outerRes = await ws.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)16002, outerRes.ProtoId);
        Assert.Equal("ws-outer-chat", Encoding.UTF8.GetString(outerRes.Payload));

        Assert.Equal(1, forwarder.BattleCount);
        Assert.Equal(1, forwarder.OuterCount);

        // 4. 分片下行合包批量推送（50 帧合入少量 WebSocket 二进制帧）
        for (uint i = 1; i <= 50; i++)
        {
            Assert.True(gw.Outbound.TryEnqueue(3001, 13101, 100 + i, Encoding.UTF8.GetBytes($"ws-push-{i}")));
        }

        for (uint i = 1; i <= 50; i++)
        {
            var pushed = await ws.ReceiveAsync(cts.Token);
            Assert.Equal((ushort)13101, pushed.ProtoId);
            Assert.Equal(100 + i, pushed.MessageId);
            Assert.Equal($"ws-push-{i}", Encoding.UTF8.GetString(pushed.Payload));
        }

        // 5. 监控 HTTP /api/metrics/snapshot 与 Prometheus /metrics 协议级指标校验
        gw.MetricsSampler.SampleNow();
        using var http = new HttpClient();
        var json = await http.GetStringAsync($"http://127.0.0.1:{metricsPort}/api/metrics/snapshot", cts.Token);
        using var doc = JsonDocument.Parse(json);
        var latest = doc.RootElement.GetProperty("latest");
        Assert.Equal(1, latest.GetProperty("webSocketConnections").GetInt64());
        Assert.True(latest.GetProperty("webSocketRxPerSec").GetDouble() > 0);

        var prom = await http.GetStringAsync($"http://127.0.0.1:{metricsPort}/metrics", cts.Token);
        Assert.Contains("protocol=\"ws\"} 1", prom);
    }

    [Fact]
    public async Task WebSocket_LargePayload70KB_FragmentedMessage_PathReject_AndGracefulClose()
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-ws-frag",
            Transport = new TransportServerOptions
            {
                MaxConnections = 1000,
                MaxPackageLength = 256 * 1024,
                IdleTimeoutSeconds = 30,
                SendTimeoutMs = 5000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.WebSocket,
            WebSocket = new WebSocketTransportOptions { Path = "/game-ws" },
        });

        var forwarder = new EchoDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var wsEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 1. 非法路径必须被服务端以 HTTP 400 拒绝
        await using (var badWs = new WebSocketTestClient(opts.Protocol))
        {
            await Assert.ThrowsAsync<WebSocketException>(() =>
                badWs.ConnectAsync(new Uri($"ws://127.0.0.1:{wsEp.Port}/invalid-path"), cts.Token));
        }

        // 2. 70 KB 大包（覆盖 RFC 6455 64 位扩展长度 127）+ 多片 Continuation 分片发送
        await using var ws = new WebSocketTestClient(opts.Protocol);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{wsEp.Port}/game-ws"), cts.Token);
        var auth = await ws.AuthenticateAsync(roleId: 3002, ct: cts.Token);
        Assert.True(auth.Ok);

        var payload70K = new byte[70_000];
        Random.Shared.NextBytes(payload70K);

        // 先测单帧 70KB（强制触发 64 位长度编码 127）
        await ws.SendAsync(13001, 10, payload70K, cts.Token);
        var resSingle = await ws.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, resSingle.ProtoId);
        Assert.True(resSingle.Payload.AsSpan().SequenceEqual(payload70K));

        // 再测 4 片分片（OpBinary FIN=0 -> OpContinuation FIN=0 -> ... -> FIN=1）
        await ws.SendFragmentedAsync(13001, 11, payload70K, fragmentSize: 20_000, ct: cts.Token);
        var resFrag = await ws.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, resFrag.ProtoId);
        Assert.Equal(11u, resFrag.MessageId);
        Assert.True(resFrag.Payload.AsSpan().SequenceEqual(payload70K));

        // 3. RFC 6455 优雅关闭握手并清理服务端会话
        await ws.CloseGracefullyAsync(cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (gw.TransportMetrics.ActiveConnections > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }
        Assert.Equal(0, gw.TransportMetrics.ActiveConnections);
    }

    [Fact]
    public async Task WebSocket_WssTls_SelfSignedCertificate_EndToEndEncrypted()
    {
        using var cert = CreateSelfSignedLoopbackCertificate();
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-wss-tls",
            Transport = new TransportServerOptions
            {
                MaxConnections = 1000,
                IdleTimeoutSeconds = 30,
                SendTimeoutMs = 5000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.WebSocket,
            WebSocket = new WebSocketTransportOptions
            {
                Path = "/wss",
                Certificate = cert,
            },
        });

        var forwarder = new EchoDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var wssEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var wss = new WebSocketTestClient(opts.Protocol, acceptAnyCert: true);
        await wss.ConnectAsync(new Uri($"wss://127.0.0.1:{wssEp.Port}/wss"), cts.Token);

        var auth = await wss.AuthenticateAsync(roleId: 3003, ct: cts.Token);
        Assert.True(auth.Ok);

        await wss.SendAsync(13001, 20, "wss-tls-secure-payload"u8, cts.Token);
        var res = await wss.ReceiveAsync(cts.Token);
        Assert.Equal((ushort)13002, res.ProtoId);
        Assert.Equal("wss-tls-secure-payload", Encoding.UTF8.GetString(res.Payload));

        await wss.CloseGracefullyAsync(cts.Token);
    }

    [Fact]
    public async Task UnifiedGateway_FourProtocolsSimultaneous_TcpUdpKcpWebSocket()
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-quad-proto",
            OutboundShardCount = 8,
            OutboundShardByteBudget = 4 * 1024 * 1024,
            Transport = new TransportServerOptions
            {
                MaxConnections = 2000,
                IdleTimeoutSeconds = 30,
                SendTimeoutMs = 3000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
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
        opts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.WebSocket,
            WebSocket = new WebSocketTransportOptions { Path = "/ws" },
        });

        var forwarder = new EchoDualPlaneForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var udpEp = gw.GetBoundEndPoint(TransportProtocol.Udp)!;
        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;
        var wsEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var tcp = new TcpTestClient(opts.Protocol);
        await tcp.ConnectAsync(tcpEp);
        Assert.True((await tcp.AuthenticateAsync(roleId: 4001)).Ok);

        await using var udp = new UdpTestClient(udpEp, opts.Protocol);
        Assert.True((await udp.AuthenticateAsync(roleId: 4002)).Ok);

        await using var kcp = new KcpTestClient(kcpEp, conv: 4003, opts.Protocol);
        Assert.True((await kcp.AuthenticateAsync(roleId: 4003, ct: cts.Token)).Ok);

        await using var ws = new WebSocketTestClient(opts.Protocol);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{wsEp.Port}/ws"), cts.Token);
        Assert.True((await ws.AuthenticateAsync(roleId: 4004, ct: cts.Token)).Ok);

        Assert.Equal(4, gw.TransportMetrics.ActiveConnections);

        // 同时经由统一 ShardedOutboundDispatcher 向四协议玩家广播下行帧
        Assert.True(gw.Outbound.TryEnqueue(4001, 13101, 1, "to-tcp"u8.ToArray()));
        Assert.True(gw.Outbound.TryEnqueue(4002, 13101, 2, "to-udp"u8.ToArray()));
        Assert.True(gw.Outbound.TryEnqueue(4003, 13101, 3, "to-kcp"u8.ToArray()));
        Assert.True(gw.Outbound.TryEnqueue(4004, 13101, 4, "to-ws"u8.ToArray()));

        Assert.Equal("to-tcp", Encoding.UTF8.GetString((await tcp.ReceiveAsync(cts.Token)).Payload));
        Assert.Equal("to-udp", Encoding.UTF8.GetString((await udp.ReceiveAsync(cts.Token)).Payload));
        Assert.Equal("to-kcp", Encoding.UTF8.GetString((await kcp.ReceiveAsync(cts.Token)).Payload));
        Assert.Equal("to-ws", Encoding.UTF8.GetString((await ws.ReceiveAsync(cts.Token)).Payload));
    }
}
