using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Pixiu.Algorithms.Caching;
using Pixiu.Gateway.Core;
using Pixiu.Observability;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 0.1.0-preview.6 生产加固四件套测试：透明大包压缩、优雅停服维护白名单、异步滚动审计日志、LRU 缓存与布隆过滤器。
/// </summary>
public sealed class ProductionHardeningTests
{
    private sealed class DummyCryptoContext(uint seed, byte[]? key = null) : ISessionCryptoContext
    {
        public uint CryptoSeed { get; } = seed;
        public ReadOnlySpan<byte> SessionKey => key is null ? ReadOnlySpan<byte>.Empty : key;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] MakeAuthPayload(long roleId)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, roleId);
        return buf;
    }

    [Fact]
    public void PayloadCompression_BrotliAndDeflate_SmallBypass_LargeShrink_AeadInterop_AndZipBombGuard()
    {
        // 构造模拟 16 KB 重复结构大包（进主城快照/大背包/排行榜）与 64 B 高频移动小包
        var largeSnapshot = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"role\":10001,\"x\":245,\"y\":312,\"hp\":9800,\"buff\":[1,2,3]}", 280)));
        Assert.True(largeSnapshot.Length > 14_000);
        var smallMove = new byte[64];
        Random.Shared.NextBytes(smallMove);

        var sessionKey = new byte[32];
        Random.Shared.NextBytes(sessionKey);

        foreach (var compressor in new IPacketCompressor[] { BrotliPacketCompressor.Fastest, DeflatePacketCompressor.Fastest })
        {
            var opts = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
                Compressor = compressor,
                CompressionThresholdBytes = 256,
                MaxPackageLength = 64 * 1024,
            };

            // 1. 小包自动跳过压缩（Bit 31 == 0）
            var smallLen = GamePacketEncoder.EncodeSinglePooled(13001, 1, smallMove, 12345u, opts, out var smallBuf, sessionKey);
            try
            {
                var rawHdr = BinaryPrimitives.ReadUInt32BigEndian(smallBuf.AsSpan(0, 4));
                Assert.Equal(0u, rawHdr & ProtocolOptions.CompressedLengthFlag);

                var filter = new GamePacketPipelineFilter(opts) { Context = new DummyCryptoContext(12345u, sessionKey) };
                var seq = new ReadOnlySequence<byte>(smallBuf, 0, smallLen);
                var reader = new SequenceReader<byte>(seq);
                using var pkt = filter.Filter(ref reader);
                Assert.NotNull(pkt);
                Assert.True(pkt!.PayloadSpan.SequenceEqual(smallMove));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(smallBuf);
            }

            // 2. 大包透明压缩 + AEAD 加密（Bit 31 == 1，线协议体积大幅缩小 > 80%）
            var largeLen = GamePacketEncoder.EncodeSinglePooled(16001, 2, largeSnapshot, 12345u, opts, out var largeBuf, sessionKey);
            try
            {
                var rawHdr = BinaryPrimitives.ReadUInt32BigEndian(largeBuf.AsSpan(0, 4));
                Assert.NotEqual(0u, rawHdr & ProtocolOptions.CompressedLengthFlag);
                Assert.True(largeLen < largeSnapshot.Length / 4, $"Expected >75% shrink, raw={largeSnapshot.Length}, wire={largeLen}");

                var filter = new GamePacketPipelineFilter(opts) { Context = new DummyCryptoContext(12345u, sessionKey) };
                var seq = new ReadOnlySequence<byte>(largeBuf, 0, largeLen);
                var reader = new SequenceReader<byte>(seq);
                using var pkt = filter.Filter(ref reader);
                Assert.NotNull(pkt);
                Assert.Equal((ushort)16001, pkt!.ProtoId);
                Assert.True(pkt.PayloadSpan.SequenceEqual(largeSnapshot));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(largeBuf);
            }
        }

        // 3. Zip-Bomb 恶意声明超大解压长度 -> 必须抛出 ProtocolViolationException 拒绝分配
        var guardOpts = new ProtocolOptions
        {
            ValidateCrc32 = false,
            Cipher = NoOpPacketCipher.Instance,
            Compressor = BrotliPacketCompressor.Fastest,
            MaxPackageLength = 4096,
        };
        var malicious = new byte[ProtocolOptions.HeaderSize + 16];
        BinaryPrimitives.WriteUInt32BigEndian(malicious.AsSpan(0, 4), (uint)malicious.Length | ProtocolOptions.CompressedLengthFlag);
        BinaryPrimitives.WriteUInt16BigEndian(malicious.AsSpan(4, 2), 13001);
        BinaryPrimitives.WriteInt32BigEndian(malicious.AsSpan(ProtocolOptions.HeaderSize, 4), 100_000_000); // 伪造 100MB 原始长度
        var bombFilter = new GamePacketPipelineFilter(guardOpts);
        Assert.Throws<Pixiu.Transport.ProtocolViolationException>(() =>
        {
            var seq = new ReadOnlySequence<byte>(malicious);
            var reader = new SequenceReader<byte>(seq);
            _ = bombFilter.Filter(ref reader);
        });
    }

    [Fact]
    public async Task Gateway_MaintenanceWhitelist_Health503_AndGracefulDrainWithFlushHook()
    {
        var metricsPort = GetFreeTcpPort();
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-maint-test",
            MonitoringHttpIp = "127.0.0.1",
            MonitoringHttpPort = metricsPort,
            MetricsSampleIntervalMs = 5000,
            InitialServiceState = GatewayServiceState.Maintenance,
            MaintenanceReason = "周四例行维护中",
            MaintenanceWhitelistResolver = (_, payload) =>
            {
                var roleId = payload.Length >= 8 ? BinaryPrimitives.ReadInt64BigEndian(payload.Span[..8]) : 0;
                return roleId == 8888; // GM 白名单验收账号
            },
            Transport = new TransportServerOptions { MaxConnections = 200, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(opts);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 1. 维护模式下 /health 返回 503，方便 SLB 自动摘流
        gw.MetricsSampler.SampleNow();
        using var http = new HttpClient();
        var healthMaint = await http.GetAsync($"http://127.0.0.1:{metricsPort}/health", cts.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, healthMaint.StatusCode);

        // 2. 普通玩家 1001 被维护闸门拦截并收到 MaintenanceNoticePush
        await using (var normal = new TcpTestClient(opts.Protocol))
        {
            await normal.ConnectAsync(ep);
            await normal.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(1001));
            var notice = await normal.ReceiveAsync(cts.Token);
            Assert.Equal(GatewayProtoIds.MaintenanceNoticePush, notice.ProtoId);
            Assert.Equal((byte)GatewayServiceState.Maintenance, notice.Payload[0]);
            Assert.Equal("周四例行维护中", Encoding.UTF8.GetString(notice.Payload.AsSpan(5)));
        }

        // 3. 白名单 GM 8888 照常放行进服验收
        await using var gm = new TcpTestClient(opts.Protocol);
        await gm.ConnectAsync(ep);
        Assert.True((await gm.AuthenticateAsync(8888)).Ok);

        // 4. 恢复正常对外开放 -> /health 变 200，普通玩家 1002 可登录
        gw.ResumeOpen();
        gw.MetricsSampler.SampleNow();
        var healthOpen = await http.GetAsync($"http://127.0.0.1:{metricsPort}/health", cts.Token);
        Assert.Equal(HttpStatusCode.OK, healthOpen.StatusCode);

        await using var p2 = new TcpTestClient(opts.Protocol);
        await p2.ConnectAsync(ep);
        Assert.True((await p2.AuthenticateAsync(1002)).Ok);

        // 5. 触发优雅停服排空：在线玩家收到倒计时通知 + 停服前执行业务刷盘钩子
        var flushed = false;
        var drainTask = gw.DrainAndStopAsync(
            graceTimeout: TimeSpan.FromSeconds(2),
            reason: "即将停服更新",
            beforeTransportStop: _ =>
            {
                flushed = true;
                return ValueTask.CompletedTask;
            },
            ct: cts.Token).AsTask();

        var gmNotice = await gm.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.MaintenanceNoticePush, gmNotice.ProtoId);
        Assert.Equal((byte)GatewayServiceState.Draining, gmNotice.Payload[0]);
        Assert.True(BinaryPrimitives.ReadInt32BigEndian(gmNotice.Payload.AsSpan(1, 4)) >= 1);
        Assert.Equal("即将停服更新", Encoding.UTF8.GetString(gmNotice.Payload.AsSpan(5)));

        // 在线玩家自然退出 -> DrainAndStopAsync 提前结束并执行刷盘钩子
        await gm.DisposeAsync();
        await p2.DisposeAsync();
        await drainTask;
        Assert.True(flushed);
        Assert.Equal(GatewayServiceState.Draining, gw.ServiceState);
    }

    [Fact]
    public async Task FileAuditLogSink_AsyncBatchJsonl_SizeRotation_AndZeroLossGracefulFlush()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu-audit-test-{Guid.NewGuid():N}");
        try
        {
            await using (var sink = new FileAuditLogSink(tempDir, "asset-audit", capacity: 4096, maxFileBytes: 12 * 1024, flushIntervalMs: 50))
            {
                const int threads = 4;
                const int perThread = 250;
                var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
                {
                    for (var i = 0; i < perThread; i++)
                    {
                        var seq = t * perThread + i;
                        Assert.True(sink.TryWrite(new AuditRecord(
                            TimestampUnixMs: 1765094400000L + seq,
                            NodeId: "outer-1",
                            Category: "Asset",
                            Action: "ShopBuy",
                            RoleId: 50000 + seq,
                            TxId: $"tx-{seq:D6}",
                            BeforeValue: 1000,
                            DeltaValue: -100,
                            AfterValue: 900,
                            ClientIp: "127.0.0.1",
                            Detail: "item=epic_weapon_101")));
                    }
                })).ToArray();
                await Task.WhenAll(tasks);

                await sink.FlushAsync();
                var snap = sink.Snapshot();
                Assert.Equal(1000, snap.TotalEnqueued);
                Assert.Equal(1000, snap.TotalWritten);
                Assert.Equal(0, snap.TotalDropped);
                Assert.True(snap.CurrentFileIndex >= 2, $"Expected rolling files >= 2, got {snap.CurrentFileIndex}");
            }

            // 校验落盘 JSONL 文件完整性与有效 JSON 格式
            var files = Directory.GetFiles(tempDir, "asset-audit-*.jsonl");
            Assert.True(files.Length >= 2);
            var totalLines = 0;
            foreach (var f in files)
            {
                foreach (var line in await File.ReadAllLinesAsync(f))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var doc = JsonDocument.Parse(line);
                    Assert.Equal("Asset", doc.RootElement.GetProperty("cat").GetString());
                    Assert.Equal(-100, doc.RootElement.GetProperty("delta").GetInt64());
                    totalLines++;
                }
            }
            Assert.Equal(1000, totalLines);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FastLruCache_EvictionTtlConcurrency_AndBloomFilter_FalsePositiveMergeSnapshot()
    {
        // 1. FastLruCache：单分片精确验证 LRU 淘汰与 TTL 过期
        var fakeTicks = Stopwatch.Frequency * 100;
        var lru = new FastLruCache<int, string>(
            totalCapacity: 3,
            defaultTtl: TimeSpan.FromSeconds(10),
            stripeCount: 1,
            tickProvider: () => Volatile.Read(ref fakeTicks));

        lru.Set(1, "A");
        lru.Set(2, "B");
        lru.Set(3, "C");
        Assert.True(lru.TryGet(1, out var v1) && v1 == "A"); // 访问 1 -> 淘汰顺序变为 2 最旧
        lru.Set(4, "D"); // 淘汰 2
        Assert.False(lru.TryGet(2, out _));
        Assert.True(lru.TryGet(1, out _));
        Assert.True(lru.TryGet(3, out _));
        Assert.True(lru.TryGet(4, out _));

        // 推进 11 秒 -> TTL 过期惰性清理
        Volatile.Write(ref fakeTicks, fakeTicks + Stopwatch.Frequency * 11);
        Assert.False(lru.TryGet(1, out _));
        Assert.True(lru.Snapshot().Expirations >= 1);

        // 16 分片 8 线程并发压测无竞态
        var mtCache = new FastLruCache<long, long>(totalCapacity: 2048, stripeCount: 16);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                var k = (long)((t * 1000 + i) % 3000);
                mtCache.Set(k, k * 2);
                mtCache.TryGet(k, out _);
            }
        })));
        Assert.True(mtCache.Snapshot().Hits > 0);

        // 2. BloomFilter：2 万角色名 0 假阴性 + 超低误判率 + 快照还原 + 跨服合并
        var bloomA = BloomFilter.CreateForCapacity(expectedItems: 50_000, falsePositiveRate: 0.001);
        var bloomB = BloomFilter.CreateForCapacity(expectedItems: 50_000, falsePositiveRate: 0.001);

        for (var i = 0; i < 10_000; i++) bloomA.Add($"StarfirePlayer_{i}", ignoreCase: true);
        for (var i = 10_000; i < 20_000; i++) bloomB.Add($"StarfirePlayer_{i}", ignoreCase: true);

        // 合并两个区服的布隆过滤器 + 导出/恢复快照
        bloomA.MergeFrom(bloomB);
        var restored = BloomFilter.FromBitArray(bloomA.ExportBitArray(), bloomA.HashCount);

        // 20,000 个已存在角色名必须 100% 命中（零假阴性）
        for (var i = 0; i < 20_000; i++)
        {
            Assert.True(restored.MightContain($"StarfirePlayer_{i}", ignoreCase: true));
        }

        // 20,000 个不存在角色名误判率应远低于 0.5%
        var falsePositives = 0;
        for (var i = 0; i < 20_000; i++)
        {
            if (restored.MightContain($"全新角色名称_{i}", ignoreCase: true)) falsePositives++;
        }
        var fpRate = falsePositives / 20_000.0;
        Assert.True(fpRate < 0.005, $"Expected FP rate < 0.5%, actual {fpRate:P3}");
    }
}
