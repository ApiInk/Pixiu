using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.LoadTestBot;

/// <summary>
/// 纯服务端 RFC 6455 WebSocket（<c>ws://</c> 与 <c>wss://</c>）吞吐、延迟与分片合包基准压测套件。
/// </summary>
internal static class WebSocketBenchmark
{
    private sealed class BenchEchoForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    /// <summary>
    /// 依次执行 <c>ws://</c> 并发往返压测、<c>wss://</c> TLS 加密并发压测与 200 玩家下行合包广播压测。
    /// </summary>
    public static async Task RunAsync(int wsClients = 200, int wssClients = 100, int durationSec = 5, int payloadBytes = 64)
    {
        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine("Pixiu RFC 6455 WebSocket (ws:// & wss://) Benchmark");
        Console.WriteLine("======================================================================");

        // 1. ws:// 明文传输 + 内层 LCG-XOR 混淆高并发往返压测
        await RunRoundTripBenchAsync(
            label: $"ws:// Loopback ({wsClients} conns, {payloadBytes}B payload, CRC32+LCG-XOR obfuscation, {durationSec}s)",
            clientCount: wsClients,
            durationSec: durationSec,
            payloadBytes: payloadBytes,
            cert: null);

        // 2. wss:// TLS 1.2/1.3 密码学加密并发往返压测
        using var cert = CreateSelfSignedCertificate();
        await RunRoundTripBenchAsync(
            label: $"wss:// Loopback TLS 1.3 ({wssClients} conns, {payloadBytes}B payload, TLS + CRC32+LCG-XOR, {durationSec}s)",
            clientCount: wssClients,
            durationSec: durationSec,
            payloadBytes: payloadBytes,
            cert: cert);

        // 3. ws:// ShardedOutboundDispatcher 下行合包突发广播压测
        await RunOutboundCoalesceBurstBenchAsync(clientCount: wsClients, framesPerClient: 100, payloadBytes: payloadBytes);
    }

    private static async Task RunRoundTripBenchAsync(
        string label,
        int clientCount,
        int durationSec,
        int payloadBytes,
        X509Certificate2? cert)
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = cert is null ? "bench-ws" : "bench-wss",
            OutboundShardCount = 8,
            OutboundShardByteBudget = 16 * 1024 * 1024,
            Transport = new TransportServerOptions
            {
                MaxConnections = clientCount + 128,
                IdleTimeoutSeconds = 120,
                SendTimeoutMs = 10_000,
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
            Backlog = 4096,
            WebSocket = new WebSocketTransportOptions
            {
                Path = "/ws",
                Certificate = cert,
            },
        });

        var forwarder = new BenchEchoForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        var scheme = cert is null ? "ws" : "wss";
        var uri = new Uri($"{scheme}://127.0.0.1:{ep.Port}/ws");

        var clients = new ClientWebSocket[clientCount];
        var seeds = new uint[clientCount];

        // 并发建连与鉴权
        await Parallel.ForEachAsync(Enumerable.Range(0, clientCount), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, ct) =>
        {
            var ws = new ClientWebSocket();
            if (cert is not null)
            {
#pragma warning disable CA5359 // 本地环回压测临时生成的内存自签名证书，仅用于度量 TLS 1.3 密文帧吞吐
                ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
            }
            await ws.ConnectAsync(uri, ct);
            clients[i] = ws;
            seeds[i] = await AuthClientAsync(ws, 10_000 + i, opts.Protocol, ct);
        });

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        var g0Start = GC.CollectionCount(0);
        var g1Start = GC.CollectionCount(1);
        var g2Start = GC.CollectionCount(2);
        var allocStart = GC.GetTotalAllocatedBytes(precise: true);

        long totalRoundTrips = 0;
        var perClientLatencies = new List<double>[clientCount];
        var sw = Stopwatch.StartNew();
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec));
        var payloadTemplate = new byte[payloadBytes];
        Random.Shared.NextBytes(payloadTemplate);

        var workers = new Task[clientCount];
        for (var i = 0; i < clientCount; i++)
        {
            var idx = i;
            var list = new List<double>(4096);
            perClientLatencies[idx] = list;
            workers[idx] = Task.Run(async () =>
            {
                var ws = clients[idx];
                var seed = seeds[idx];
                var txBuf = new byte[ProtocolOptions.HeaderSize + payloadBytes];
                var rxBuf = new byte[4096];
                uint msgId = 100;
                var freqMs = 1000.0 / Stopwatch.Frequency;

                while (!runCts.IsCancellationRequested)
                {
                    msgId++;
                    GamePacketEncoder.EncodeToSpan(txBuf, 13001, msgId, payloadTemplate, seed, opts.Protocol);
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        await ws.SendAsync(txBuf, WebSocketMessageType.Binary, endOfMessage: true, runCts.Token);
                        var res = await ws.ReceiveAsync(rxBuf, runCts.Token);
                        if (res.MessageType == WebSocketMessageType.Close || res.Count < ProtocolOptions.HeaderSize)
                            break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var dtMs = (Stopwatch.GetTimestamp() - t0) * freqMs;
                    if (list.Count < 8000) list.Add(dtMs);
                    Interlocked.Increment(ref totalRoundTrips);
                }
            });
        }

        await Task.WhenAll(workers);
        sw.Stop();

        var g0 = GC.CollectionCount(0) - g0Start;
        var g1 = GC.CollectionCount(1) - g1Start;
        var g2 = GC.CollectionCount(2) - g2Start;
        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocStart;

        var allLat = new List<double>(clientCount * 1024);
        foreach (var l in perClientLatencies) allLat.AddRange(l);
        allLat.Sort();

        var qps = totalRoundTrips / sw.Elapsed.TotalSeconds;
        var p50 = Percentile(allLat, 0.50);
        var p95 = Percentile(allLat, 0.95);
        var p99 = Percentile(allLat, 0.99);
        var rssMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        var snap = gw.TransportMetrics.Snapshot();

        Console.WriteLine($"[{label}]");
        Console.WriteLine($"  RoundTrips = {totalRoundTrips:N0} in {sw.Elapsed.TotalSeconds:F2}s | QPS = {qps:N0} rt/s ({qps * 2:N0} pkt/s)");
        Console.WriteLine($"  Latency    = P50 {p50:F2}ms | P95 {p95:F2}ms | P99 {p99:F2}ms");
        Console.WriteLine($"  WS Metrics = RxPkts={snap.TotalPacketsReceived:N0} TxPkts={snap.TotalPacketsSent:N0} RxMB={snap.TotalBytesReceived / 1048576.0:F2} TxMB={snap.TotalBytesSent / 1048576.0:F2}");
        var bPerRt = totalRoundTrips > 0 ? allocDelta / (double)totalRoundTrips : 0;
        Console.WriteLine($"  GC / Mem   = {durationSec}s窗口GC=({g0}/{g1}/{g2}) | 精确均摊={bPerRt:F0} B/rt | WorkingSet={rssMb:F1} MB");

        foreach (var ws in clients)
        {
            try { ws.Dispose(); } catch { }
        }
    }

    private static async Task RunOutboundCoalesceBurstBenchAsync(int clientCount, int framesPerClient, int payloadBytes)
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "bench-ws-burst",
            OutboundShardCount = 8,
            OutboundShardByteBudget = 32 * 1024 * 1024,
            OutboundMaxCoalesceBatch = 64,
            Transport = new TransportServerOptions
            {
                MaxConnections = clientCount + 128,
                IdleTimeoutSeconds = 120,
                SendTimeoutMs = 10_000,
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
            Backlog = 4096,
            WebSocket = new WebSocketTransportOptions { Path = "/ws" },
        });

        await using var gw = new GatewayServer(opts);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;
        var uri = new Uri($"ws://127.0.0.1:{ep.Port}/ws");
        var clients = new ClientWebSocket[clientCount];

        await Parallel.ForEachAsync(Enumerable.Range(0, clientCount), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, ct) =>
        {
            var ws = new ClientWebSocket();
            await ws.ConnectAsync(uri, ct);
            clients[i] = ws;
            await AuthClientAsync(ws, 50_000 + i, opts.Protocol, ct);
        });

        var expectedBytesPerClient = framesPerClient * (ProtocolOptions.HeaderSize + payloadBytes);
        var payload = new byte[payloadBytes];
        Random.Shared.NextBytes(payload);

        // 启动接收任务统计每个玩家收到全部下行字节与实际 WebSocket 帧数
        long totalWsFramesReceived = 0;
        var rxTasks = new Task[clientCount];
        for (var i = 0; i < clientCount; i++)
        {
            var ws = clients[i];
            rxTasks[i] = Task.Run(async () =>
            {
                var buf = new byte[32 * 1024];
                var got = 0;
                long frames = 0;
                while (got < expectedBytesPerClient)
                {
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    got += r.Count;
                    if (r.EndOfMessage) frames++;
                }
                Interlocked.Add(ref totalWsFramesReceived, frames);
            });
        }

        var totalFrames = (long)clientCount * framesPerClient;
        var sw = Stopwatch.StartNew();
        for (var f = 0; f < framesPerClient; f++)
        {
            for (var c = 0; c < clientCount; c++)
            {
                gw.Outbound.TryEnqueue(50_000 + c, 13101, (uint)(f + 1), payload);
            }
        }

        await Task.WhenAll(rxTasks);
        sw.Stop();

        var avgCoalesce = totalWsFramesReceived > 0 ? (double)totalFrames / totalWsFramesReceived : 0;
        Console.WriteLine($"[ws:// Outbound Coalesce Burst ({clientCount} conns x {framesPerClient} frames = {totalFrames:N0} frames)]");
        Console.WriteLine($"  DrainTime  = {sw.Elapsed.TotalMilliseconds:F2} ms | Rate = {totalFrames / sw.Elapsed.TotalSeconds:N0} frames/s");
        Console.WriteLine($"  Coalescing = {totalFrames:N0} game frames -> {totalWsFramesReceived:N0} WS binary frames ({avgCoalesce:F2}x ratio) | SocketBatches={gw.Outbound.TotalSocketBatches:N0}");

        foreach (var ws in clients)
        {
            try { ws.Dispose(); } catch { }
        }
    }

    private static async Task<uint> AuthClientAsync(ClientWebSocket ws, long roleId, ProtocolOptions options, CancellationToken ct)
    {
        var reqBody = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(reqBody, roleId);
        var frame = new byte[ProtocolOptions.HeaderSize + 8];
        GamePacketEncoder.EncodeToSpan(frame, GatewayProtoIds.AuthReq, 1, reqBody, 0u, options);

        await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
        var rx = new byte[256];
        var res = await ws.ReceiveAsync(rx, ct);
        if (res.Count < ProtocolOptions.HeaderSize + 13)
        {
            throw new InvalidOperationException($"Auth response too short: {res.Count}B");
        }
        return BinaryPrimitives.ReadUInt32BigEndian(rx.AsSpan(ProtocolOptions.HeaderSize + 9, 4));
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}
