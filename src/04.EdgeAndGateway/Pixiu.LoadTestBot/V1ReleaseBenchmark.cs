using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using Pixiu.Algorithms.Caching;
using Pixiu.Client;
using Pixiu.Gateway.Core;
using Pixiu.Observability;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.LoadTestBot;

/// <summary>
/// Pixiu 1.0.0 自定义专项压测套件：
/// 覆盖透明大包压缩、16 分片并发 LRU + 百万级布隆过滤器、10 万条异步滚动审计日志、以及 500 并发 PixiuGameClient 开服削峰排队。
/// </summary>
internal static class V1ReleaseBenchmark
{
    public static async Task RunAsync()
    {
        Console.WriteLine("=========================================================================");
        Console.WriteLine("Pixiu 1.0.0 Custom Scenarios Benchmark");
        Console.WriteLine("=========================================================================");

        BenchPayloadCompression();
        BenchFastCacheAndBloom();
        await BenchAuditLogSinkAsync();
        await BenchLaunchSurgeWithAxisClientAsync();
    }

    private static void BenchPayloadCompression()
    {
        Console.WriteLine();
        Console.WriteLine("--- [5.1] 透明大包载荷压缩基准（4KB 典型背包/排行榜 JSON，5,000 次完整编解码往返）---");

        var sb = new StringBuilder(4096);
        sb.Append("{\"bag\":[");
        for (var i = 0; i < 65; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"slot\":").Append(i).Append(",\"itemId\":").Append(10000 + (i % 12))
              .Append(",\"count\":").Append((i % 20) + 1).Append(",\"bind\":true,\"quality\":4}");
        }
        sb.Append("]}");
        var payload = Encoding.UTF8.GetBytes(sb.ToString());

        RunOne("NoOp (明文+LCG-XOR)", payload, NoOpPacketCompressor.Instance, 5000);
        RunOne("Brotli.Fastest (Bit-31)", payload, BrotliPacketCompressor.Fastest, 5000);
        RunOne("Deflate.Fastest (Bit-31)", payload, DeflatePacketCompressor.Fastest, 5000);

        static void RunOne(string label, byte[] raw, IPacketCompressor comp, int iters)
        {
            var opts = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
                Compressor = comp,
                CompressionThresholdBytes = 256,
            };
            var filter = new GamePacketPipelineFilter(opts) { Context = new BenchCryptoCtx(0x12345678u) };
            var wireBuf = new byte[raw.Length + 64];

            // Warmup
            var wireLen = GamePacketEncoder.EncodeToSpan(wireBuf, 16001, 1, raw, 0x12345678u, opts);
            var warmSeq = new ReadOnlySequence<byte>(wireBuf, 0, wireLen);
            var warmReader = new SequenceReader<byte>(warmSeq);
            filter.Filter(ref warmReader)?.Dispose();

            var g0 = GC.CollectionCount(0);
            var sw = Stopwatch.StartNew();
            for (var i = 1; i <= iters; i++)
            {
                wireLen = GamePacketEncoder.EncodeToSpan(wireBuf, 16001, (uint)i, raw, 0x12345678u, opts);
                var seq = new ReadOnlySequence<byte>(wireBuf, 0, wireLen);
                var reader = new SequenceReader<byte>(seq);
                using var pkt = filter.Filter(ref reader)!;
            }
            sw.Stop();
            var g0d = GC.CollectionCount(0) - g0;
            var ratio = (1.0 - (double)wireLen / (raw.Length + ProtocolOptions.HeaderSize)) * 100.0;
            var rps = iters / sw.Elapsed.TotalSeconds;
            Console.WriteLine($"  {label,-28} | Raw={raw.Length,4}B -> Wire={wireLen,4}B (省带宽 {ratio,5:F1}%) | {rps,9:N0} rt/s | Gen0={g0d}");
        }
    }

    private static void BenchFastCacheAndBloom()
    {
        Console.WriteLine();
        Console.WriteLine("--- [5.2] 高并发 16 分片 TTL LRU 缓存 & 百万级零 GC 布隆过滤器 ---");

        // 1. FastLruCache: 8 线程并发 4,000,000 次混合读/写（90% 读 + 10% 写）
        var cache = new FastLruCache<long, long>(totalCapacity: 65_536, defaultTtl: TimeSpan.FromMinutes(10), stripeCount: 16);
        for (long i = 0; i < 50_000; i++) cache.Set(i, i * 10);

        const int threads = 8;
        const int opsPerThread = 500_000;
        var g0 = GC.CollectionCount(0);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        Parallel.For(0, threads, t =>
        {
            long acc = 0;
            var key = (long)(t * 6000);
            for (var i = 0; i < opsPerThread; i++)
            {
                key = (key * 1664525 + 1013904223) & 0x7FFF;
                if ((i & 15) == 0)
                    cache.Set(key, i);
                else if (cache.TryGet(key, out var v))
                    acc += v;
            }
            if (acc == long.MinValue) Console.Write(acc);
        });
        sw.Stop();
        var totalOps = (long)threads * opsPerThread;
        var allocBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var snap = cache.Snapshot();
        Console.WriteLine(
            $"  FastLruCache (8T 混合读写)   | {totalOps / sw.Elapsed.TotalSeconds,12:N0} op/s | " +
            $"HitRate={snap.HitRate * 100:F1}% | Alloc={(double)allocBytes / totalOps:F2} B/op | Gen0={GC.CollectionCount(0) - g0}");

        // 2. BloomFilter: 百万角色名规模，5,000,000 次零 GC 查询
        var bloom = BloomFilter.CreateForCapacity(expectedItems: 1_000_000, falsePositiveRate: 0.001);
        for (long i = 0; i < 200_000; i++) bloom.Add(i);

        const int bloomOps = 5_000_000;
        var bg0 = GC.CollectionCount(0);
        var bAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var bsw = Stopwatch.StartNew();
        var hits = 0;
        for (long i = 0; i < bloomOps; i++)
        {
            if (bloom.MightContain(i & 0x7FFFF)) hits++;
        }
        bsw.Stop();
        var bAlloc = GC.GetTotalAllocatedBytes(precise: true) - bAllocBefore;
        Console.WriteLine(
            $"  BloomFilter (100万容量查询)  | {bloomOps / bsw.Elapsed.TotalSeconds,12:N0} op/s | " +
            $"BitMap={bloom.BitCount / 8.0 / 1048576.0:F2} MB (k={bloom.HashCount}) | Alloc={(double)bAlloc / bloomOps:F2} B/op | Gen0={GC.CollectionCount(0) - bg0} (hits={hits:N0})");
    }

    private static async Task BenchAuditLogSinkAsync()
    {
        Console.WriteLine();
        Console.WriteLine("--- [5.3] FileAuditLogSink 异步滚动审计日志（100,000 条资产变更零丢账）---");

        var dir = Path.Combine(Path.GetTempPath(), $"pixiu-audit-bench-{Guid.NewGuid():N}");
        try
        {
            const int count = 100_000;
            var swEnqueue = Stopwatch.StartNew();
            var swTotal = Stopwatch.StartNew();

            await using var sink = new FileAuditLogSink(dir, "bench-asset", capacity: 131_072, maxFileBytes: 16 * 1024 * 1024);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var i = 1; i <= count; i++)
            {
                var ok = sink.TryWrite(new AuditRecord(
                    nowMs, "outer-1", "Asset", "ShopBuy", 100000 + (i % 5000),
                    TxId: $"tx-{i}", BeforeValue: 10000, DeltaValue: -100, AfterValue: 9900,
                    ClientIp: "10.0.1.5", Detail: "item=3001", TraceId: i));
                if (!ok)
                {
                    await Task.Yield();
                    sink.TryWrite(new AuditRecord(nowMs, "outer-1", "Asset", "ShopBuy", 100000 + i, TraceId: i));
                }
            }
            swEnqueue.Stop();
            await sink.FlushAsync();
            swTotal.Stop();

            var m = sink.Snapshot();
            var files = Directory.GetFiles(dir, "*.jsonl");
            var totalBytes = files.Sum(f => new FileInfo(f).Length);
            Console.WriteLine(
                $"  热路径投递: {count / swEnqueue.Elapsed.TotalSeconds,10:N0} rec/s ({swEnqueue.Elapsed.TotalMilliseconds:F1}ms) | " +
                $"全量落盘: {m.TotalWritten / swTotal.Elapsed.TotalSeconds,10:N0} rec/s ({swTotal.Elapsed.TotalMilliseconds:F1}ms)");
            Console.WriteLine(
                $"  落盘统计  : Written={m.TotalWritten:N0} | Dropped={m.TotalDropped} | Files={files.Length} ({totalBytes / 1048576.0:F2} MB)");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task BenchLaunchSurgeWithAxisClientAsync()
    {
        Console.WriteLine();
        Console.WriteLine("--- [5.4] 500 并发 PixiuGameClient 开服瞬时洪峰削峰排队 + 断线无缝重连绿色通道 ---");

        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-surge-bench",
            MaxOnlineRoles = 250,
            MaxAdmissionsPerSecond = 250,
            AdmissionBurst = 50,
            MaxLoginQueueSize = 2000,
            QueueStatusPushIntervalMs = 200,
            ReconnectGraceSeconds = 15.0,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        const int totalClients = 500;
        var clients = new PixiuGameClient[totalClients];
        var queuedNotifications = 0;
        var admittedCount = 0;

        var swSurge = Stopwatch.StartNew();
        var authTasks = new Task<ClientAuthResult>[totalClients];
        for (var i = 0; i < totalClients; i++)
        {
            var idx = i;
            var c = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
            c.QueueStatusChanged += _ => Interlocked.Increment(ref queuedNotifications);
            clients[idx] = c;

            authTasks[idx] = Task.Run(async () =>
            {
                await c.ConnectTcpAsync("127.0.0.1", ep.Port);
                var res = await c.AuthenticateByRoleIdAsync(10000 + idx);
                if (res.Success) Interlocked.Increment(ref admittedCount);
                return res;
            });
        }

        // 等前 250 人全部匀速进服且后 250 人稳定进入边缘排队队列
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((Volatile.Read(ref admittedCount) < 250 || gw.LoginAdmission!.QueuedCount < 200) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        swSurge.Stop();

        var peakQueued = gw.LoginAdmission!.QueuedCount;

        // 从已在线的 250 人中选 50 人模拟断线 -> 立即走 ReconnectReq 绿色通道（即使队列里还排着 250 人也要毫秒级秒重连！）
        var onlineClients = clients.Where(c => c.RoleId > 0).Take(50).ToArray();
        var swReconnect = Stopwatch.StartNew();
        await Parallel.ForEachAsync(onlineClients, async (c, ct) =>
        {
            await c.DisconnectAsync();
            var r = await c.ReconnectTcpAsync("127.0.0.1", ep.Port, ct);
            if (!r.Success) throw new InvalidOperationException($"Reconnect failed for {c.RoleId}");
        });
        swReconnect.Stop();

        Console.WriteLine(
            $"  开服 500 并发涌入 : 首波 250 人匀速放行完成={swSurge.Elapsed.TotalMilliseconds:F1}ms | 边缘稳态排队={peakQueued}人 | 收到排位推送={queuedNotifications:N0}次");
        Console.WriteLine(
            $"  满员排队期间重连  : 50 并发绿色通道免排队重连={swReconnect.Elapsed.TotalMilliseconds:F1}ms (均摊 {swReconnect.Elapsed.TotalMilliseconds / onlineClients.Length:F2}ms/人) | SessionResumes={gw.Metrics.SessionResumes}");

        foreach (var c in clients)
        {
            await c.DisposeAsync();
        }
    }

    private sealed class BenchCryptoCtx(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed { get; } = seed;
    }
}
