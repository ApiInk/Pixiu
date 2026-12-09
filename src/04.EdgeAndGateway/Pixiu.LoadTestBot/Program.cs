using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.LoadTestBot;

internal static partial class Program
{
    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    private static partial nuint SetThreadAffinityMask(nint hThread, nuint dwThreadAffinityMask);

    private static async Task Main(string[] args)
    {
        var mode = GetStrArg(args, "--mode", "inproc");
        var affinityHex = GetStrArg(args, "--affinity", "");
        var host = GetStrArg(args, "--host", "127.0.0.1");
        var bindIp = GetStrArg(args, "--bind-ip", "127.0.0.1");
        var cipherMode = GetStrArg(args, "--cipher", "xor").ToLowerInvariant();
        var port = GetIntArg(args, "--port", 20501);
        var durationSec = GetIntArg(args, "--duration", 5);
        var payloadBytes = GetIntArg(args, "--payload", 64);
        var connsList = GetStrArg(args, "--conns", "500,1000,2000")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(int.Parse)
            .ToArray();

        if (!string.IsNullOrEmpty(affinityHex))
        {
            var mask = Convert.ToInt64(affinityHex.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            if (OperatingSystem.IsWindows())
            {
                Process.GetCurrentProcess().ProcessorAffinity = (nint)mask;
            }
        }

        var currentMask = OperatingSystem.IsWindows() ? (long)Process.GetCurrentProcess().ProcessorAffinity : -1L;

        Console.WriteLine("======================================================================");
        Console.WriteLine($"Pixiu .NET {Environment.Version} Diagnostic Benchmark | Mode={mode} | Cipher={cipherMode} | OS={RuntimeInformation.OSDescription}");
        Console.WriteLine($"Cores={Environment.ProcessorCount} | AffinityMask=0x{currentMask:X8} | ServerGC={GCSettings.IsServerGC} | GCHeaps={GC.GetGCMemoryInfo().HeapSizeBytes / 1048576.0:F1}MB");
        Console.WriteLine($"ISA: SSE4.2={Sse42.IsSupported} | PCLMULQDQ={Pclmulqdq.IsSupported} | AVX2={Avx2.IsSupported} | AVX512F={Avx512F.IsSupported}");
        Console.WriteLine("======================================================================");

        switch (mode.ToLowerInvariant())
        {
            case "crc":
                RunCrcAndCipherMicrobench();
                break;

            case "server":
                await RunStandaloneGatewayServerAsync(bindIp, port, cipherMode);
                break;

            case "client":
                await RunExternalClientSuiteAsync(new IPEndPoint(IPAddress.Parse(host), port), connsList, durationSec, payloadBytes, cipherMode);
                break;

            case "battle-siege":
                await RunBattleSiegeClientAsync(
                    new IPEndPoint(IPAddress.Parse(host), port),
                    GetIntArg(args, "--players", 500),
                    durationSec,
                    GetIntArg(args, "--move-interval-ms", 100),
                    GetIntArg(args, "--map-spread", 18000),
                    GetIntArg(args, "--metrics-port", 15088));
                break;

            case "cipher-bench":
                await HardeningBenchmarks130.RunCipherComparisonAsync(connsList, durationSec, payloadBytes);
                break;

            case "aoi-dense-bench":
                HardeningBenchmarks130.RunAoiDenseBenchmark();
                break;

            case "kcp-wan-bench":
                await HardeningBenchmarks130.RunKcpWanBenchmarkAsync(
                    clients: GetIntArg(args, "--kcp-conns", 100),
                    durationSec: durationSec,
                    payloadBytes: payloadBytes,
                    simRttMs: GetIntArg(args, "--sim-rtt-ms", 40),
                    simLossPct: double.TryParse(GetStrArg(args, "--sim-loss-pct", "12"), out var loss) ? loss : 12.0);
                break;

            case "soak":
                await HardeningBenchmarks130.RunSoakSuiteAsync(
                    tcpClients: GetIntArg(args, "--soak-conns", 200),
                    durationSec: durationSec,
                    reportEverySec: GetIntArg(args, "--report-every", 2),
                    payloadBytes: payloadBytes);
                break;

            case "coalesce-bench":
                await CoalesceBenchmark.RunAsync();
                break;

            case "foundation-bench":
                await FoundationBenchmark.RunAsync();
                break;

            case "outer-bench":
                await OuterClusterBenchmark.RunAsync(
                    concurrentPlayers: GetIntArg(args, "--players", 200),
                    requestsPerPlayer: GetIntArg(args, "--reqs", 100));
                break;

            case "ws-bench":
                await WebSocketBenchmark.RunAsync(
                    wsClients: GetIntArg(args, "--ws-conns", 200),
                    wssClients: GetIntArg(args, "--wss-conns", 100),
                    durationSec: durationSec,
                    payloadBytes: payloadBytes);
                break;

            case "algo-bench":
                AlgorithmsBenchmark.Run();
                break;

            case "v1-bench":
                await V1ReleaseBenchmark.RunAsync();
                break;

            case "inproc":
            default:
                await RunInProcSuiteWithCipherAsync(connsList, durationSec, payloadBytes, cipherMode);
                break;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 1. CRC32（System.IO.Hashing SIMD vs 纯软件查表 vs 硬件 SSE4.2 CRC32C）与 LCG XOR 加密微基准测试
    // ═══════════════════════════════════════════════════════════════════════════════
    private static void RunCrcAndCipherMicrobench()
    {
        var sizes = new[] { 64, 512, 4096 };
        var swTable = BuildSoftwareCrc32Table();

        Console.WriteLine();
        Console.WriteLine($"{"Algorithm",-34} | {"Size",6} | {"ns/op",8} | {"Throughput",12} | {"Checksum",10}");
        Console.WriteLine(new string('-', 82));

        foreach (var size in sizes)
        {
            var data = new byte[size];
            new Random(123).NextBytes(data);
            var iters = size <= 64 ? 4_000_000 : (size <= 512 ? 1_000_000 : 250_000);

            // 预热各校验实现
            _ = Crc32.HashToUInt32(data);
            _ = SoftwareCrc32(data, swTable);
            _ = HardwareCrc32C(data);

            Bench("System.IO.Hashing.Crc32 (当前使用)", size, iters, () => Crc32.HashToUInt32(data));
            Bench("纯 C# 查表法 (对比基线)", size, iters, () => SoftwareCrc32(data, swTable));
            if (Sse42.X64.IsSupported)
            {
                Bench("SSE4.2 硬件指令 CRC32C (单周期)", size, iters, () => HardwareCrc32C(data));
            }

            // 基准测试 LcgXorPacketCipher 逐字节流混淆 vs AesGcmPacketCipher (AES-256-GCM AEAD) 密码学认证加密
            var copy = data.ToArray();
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < iters; i++)
            {
                LcgXorPacketCipher.Instance.Transform(copy, 0x12345678u, (uint)i);
            }
            sw.Stop();
            var ns = sw.Elapsed.TotalNanoseconds / iters;
            var gbps = (double)size * iters / sw.Elapsed.TotalSeconds / (1024.0 * 1024.0 * 1024.0);
            Console.WriteLine($"{"LcgXorPacketCipher (LCG-XOR 混淆)",-34} | {size,5}B | {ns,8:F1} | {gbps,9:F2} GB/s | 0x{copy[0]:X2}..");

            var aeadKey = new byte[32];
            new Random(456).NextBytes(aeadKey);
            var aeadOut = new byte[size + AesGcmPacketCipher.Instance.TagSize];
            var aeadIters = Math.Max(50_000, iters / 4);
            AesGcmPacketCipher.Instance.Encrypt(aeadKey, 0x12345678u, 13001, 1u, data, aeadOut);
            var aeadSw = Stopwatch.StartNew();
            for (var i = 0; i < aeadIters; i++)
            {
                AesGcmPacketCipher.Instance.Encrypt(aeadKey, 0x12345678u, 13001, (uint)(i + 2), data, aeadOut);
            }
            aeadSw.Stop();
            var aeadNs = aeadSw.Elapsed.TotalNanoseconds / aeadIters;
            var aeadGbps = (double)size * aeadIters / aeadSw.Elapsed.TotalSeconds / (1024.0 * 1024.0 * 1024.0);
            Console.WriteLine($"{"AesGcmPacketCipher (AES-256-GCM)",-34} | {size,5}B | {aeadNs,8:F1} | {aeadGbps,9:F2} GB/s | 0x{aeadOut[0]:X2}..");
            Console.WriteLine(new string('-', 82));
        }

        static void Bench(string name, int size, int iters, Func<uint> fn)
        {
            uint acc = 0;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < iters; i++)
            {
                acc ^= fn();
            }
            sw.Stop();
            var ns = sw.Elapsed.TotalNanoseconds / iters;
            var gbps = (double)size * iters / sw.Elapsed.TotalSeconds / (1024.0 * 1024.0 * 1024.0);
            Console.WriteLine($"{name,-34} | {size,5}B | {ns,8:F1} | {gbps,9:F2} GB/s | 0x{acc:X8}");
        }
    }

    private static uint[] BuildSoftwareCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    private static uint SoftwareCrc32(ReadOnlySpan<byte> data, uint[] table)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint HardwareCrc32C(ReadOnlySpan<byte> data)
    {
        ulong crc = 0xFFFFFFFFu;
        var i = 0;
        var len = data.Length;
        while (i + 8 <= len)
        {
            crc = Sse42.X64.Crc32(crc, MemoryMarshal.Read<ulong>(data.Slice(i, 8)));
            i += 8;
        }
        var crc32 = (uint)crc;
        while (i < len)
        {
            crc32 = Sse42.Crc32(crc32, data[i]);
            i++;
        }
        return ~crc32;
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 2. 独立网关服务端模式（用于真实跨进程物理隔离压测）
    // ═══════════════════════════════════════════════════════════════════════════════
    private static readonly byte[] SharedBenchTicketSecret =
        Convert.FromHexString("506978697542656E63686D61726B486D61635469636B65745365637265743133");

    private static async Task RunStandaloneGatewayServerAsync(string bindIp, int port, string cipherMode)
    {
        var (options, auth) = CreateGatewayOptions(bindIp, port, cipherMode);
        var forwarder = new FastEchoForwarder();
        await using var gw = new GatewayServer(options, authenticator: auth, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        Console.WriteLine($"READY_PORT={gw.GetBoundEndPoint(TransportProtocol.Tcp)!.Port} | BIND_IP={bindIp} | CIPHER={cipherMode}");
        Console.Out.Flush();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // 每 2 秒打印一次仅统计网关进程的 CPU 与 GC 运行指标
        var proc = Process.GetCurrentProcess();
        var prevCpu = proc.TotalProcessorTime;
        var prevWall = Stopwatch.GetTimestamp();
        var prevPkts = 0L;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(cts.Token))
            {
                var nowWall = Stopwatch.GetTimestamp();
                var nowCpu = proc.TotalProcessorTime;
                var tm = gw.TransportMetrics.Snapshot();
                var wallSec = (nowWall - prevWall) / (double)Stopwatch.Frequency;
                var cpuCoresUsed = (nowCpu - prevCpu).TotalSeconds / wallSec;
                var rxDelta = tm.TotalPacketsReceived - prevPkts;

                if (rxDelta > 0 || tm.ActiveConnections > 0)
                {
                    var gcInfo = GC.GetGCMemoryInfo();
                    Console.WriteLine($"[GW-STAT] Active={tm.ActiveConnections} | RxRate={rxDelta / wallSec:N0}/s | CpuCoresUsed={cpuCoresUsed:F2} | GC=({GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}) | Pause={gcInfo.PauseTimePercentage:F2}% | Heap={GC.GetTotalMemory(false) / 1048576.0:F1}MB | RSS={proc.WorkingSet64 / 1048576.0:F1}MB");
                    Console.Out.Flush();
                }

                prevCpu = nowCpu;
                prevWall = nowWall;
                prevPkts = tm.TotalPacketsReceived;
            }
        }
        catch (OperationCanceledException) { }

        await gw.StopAsync();
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 3. 同进程与跨进程客户端压测套件（支持 500 / 1000 / 2000 并发连接）
    // ═══════════════════════════════════════════════════════════════════════════════
    internal static async Task RunInProcSuiteWithCipherAsync(int[] connsList, int durationSec, int payloadBytes, string cipherMode)
    {
        var (options, auth) = CreateGatewayOptions("127.0.0.1", 0, cipherMode);
        var forwarder = new FastEchoForwarder();
        await using var gw = new GatewayServer(options, authenticator: auth, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var cipherTag = DescribeCipherLabel(cipherMode);
        // 预热连接与编解码管道
        await RunTcpLoadAsync("Warmup", ep, options.Protocol, cipherMode, 20, 1, payloadBytes, print: false);

        foreach (var c in connsList)
        {
            await RunTcpLoadAsync($"InProc Loopback TCP {c} Conns ({payloadBytes}B+14B, {cipherTag})", ep, options.Protocol, cipherMode, c, durationSec, payloadBytes, print: true);
        }
    }

    private static async Task RunExternalClientSuiteAsync(IPEndPoint ep, int[] connsList, int durationSec, int payloadBytes, string cipherMode)
    {
        var protoOpts = CreateProtocolOptions(cipherMode);
        var cipherTag = DescribeCipherLabel(cipherMode);
        // 预热连接与编解码管道
        await RunTcpLoadAsync("Warmup", ep, protoOpts, cipherMode, 20, 1, payloadBytes, print: false);

        foreach (var c in connsList)
        {
            await RunTcpLoadAsync($"External TCP {c} Conns -> {ep} ({payloadBytes}B+14B, {cipherTag})", ep, protoOpts, cipherMode, c, durationSec, payloadBytes, print: true);
        }
    }

    private static string DescribeCipherLabel(string cipherMode) => cipherMode switch
    {
        "none" => "CRC32 + Plain/NoOp",
        "aes-gcm" => "CRC32 + ECDH-HKDF + AES-256-GCM(+16B Tag)",
        _ => "CRC32 + LCG-XOR(Obfuscation)",
    };

    // ═══════════════════════════════════════════════════════════════════════════════
    // 4. 真实三进程 NativeAOT MMO 战斗 AOI / 高密度大规模同屏活动客户端压测
    //    压测客户端 (TCP CRC32+XOR) -> Pixiu.Gateway.Host.exe -> InternalRpc -> Pixiu.Battle.Host.exe (20Hz AOI 广播)
    //    -> PushMultiPlayerBatch -> Pixiu.Gateway.Host.exe (ShardedOutbound 合包扇出) -> 压测客户端（精确逐帧解析 14B 协议头计数）
    // ═══════════════════════════════════════════════════════════════════════════════
    private static async Task RunBattleSiegeClientAsync(
        IPEndPoint gwEp,
        int players,
        int durationSec,
        int moveIntervalMs,
        int mapSpread,
        int gwMetricsPort)
    {
        var protoOpts = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance };
        var sockets = new Socket[players];
        var seeds = new uint[players];
        var initX = new float[players];
        var initY = new float[players];

        // 将全部玩家均匀分布在 mapSpread x mapSpread 方形区域内（当 mapSpread=0 时所有人重叠于同一点，即极限全员同屏高密度活动压测）
        var gridSide = (int)Math.Ceiling(Math.Sqrt(players));
        var step = gridSide > 1 ? (float)mapSpread / (gridSide - 1) : 0f;
        for (var i = 0; i < players; i++)
        {
            initX[i] = (i % gridSide) * step;
            initY[i] = (i / gridSide) * step;
        }

        var connSw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, players), new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (i, ct) =>
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await s.ConnectAsync(gwEp, ct);
            sockets[i] = s;
            seeds[i] = await AuthTcpAsync(s, 700_000L + i, protoOpts);

            // 发送初始位移包，使战斗场景将玩家实体注册到 (initX, initY) 网格坐标
            var moveBuf = new byte[ProtocolOptions.HeaderSize + 12];
            Span<byte> body = stackalloc byte[12];
            BinaryPrimitives.WriteSingleBigEndian(body[0..4], initX[i]);
            BinaryPrimitives.WriteSingleBigEndian(body[4..8], initY[i]);
            BinaryPrimitives.WriteSingleBigEndian(body[8..12], 0f);
            GamePacketEncoder.EncodeToSpan(moveBuf, 13001, 2, body, seeds[i], protoOpts);
            await SendExactAsync(s, moveBuf, ct);
        });
        connSw.Stop();

        // 等待 250ms 确保所有玩家均已进入战斗场景 AOI 视野索引
        await Task.Delay(250);

        long totalSentMoves = 0;
        long totalRecvBytes = 0;
        long totalDecodedFrames = 0;
        long totalMoveBroadcastFrames = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec));
        var sw = Stopwatch.StartNew();

        // 启动异步接收任务，基于 14 字节协议帧头流式精确拆包统计实收帧数（杜绝按固定 34B 除法估算带来的混包失真）
        var recvTasks = new Task[players];
        for (var i = 0; i < players; i++)
        {
            var sock = sockets[i];
            recvTasks[i] = Task.Run(async () =>
            {
                var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
                long localBytes = 0;
                long localFrames = 0;
                long localMoveFrames = 0;
                var carry = 0;
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        if (carry == buf.Length)
                        {
                            var grown = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                            Buffer.BlockCopy(buf, 0, grown, 0, carry);
                            ArrayPool<byte>.Shared.Return(buf);
                            buf = grown;
                        }

                        var n = await sock.ReceiveAsync(buf.AsMemory(carry), SocketFlags.None, cts.Token);
                        if (n <= 0) break;
                        localBytes += n;
                        var available = carry + n;
                        var offset = 0;

                        while (available - offset >= ProtocolOptions.HeaderSize)
                        {
                            var span = buf.AsSpan(offset);
                            var frameLen = (int)(BinaryPrimitives.ReadUInt32BigEndian(span[..4]) & ~ProtocolOptions.CompressedLengthFlag);
                            if (frameLen < ProtocolOptions.HeaderSize || frameLen > protoOpts.MaxPackageLength)
                            {
                                offset = available;
                                break;
                            }

                            if (available - offset < frameLen)
                            {
                                break;
                            }

                            var protoId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
                            localFrames++;
                            if (protoId >= 13000)
                            {
                                localMoveFrames++;
                            }
                            offset += frameLen;
                        }

                        carry = available - offset;
                        if (carry > 0 && offset > 0)
                        {
                            Buffer.BlockCopy(buf, offset, buf, 0, carry);
                        }
                    }
                }
                catch { }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                    Interlocked.Add(ref totalRecvBytes, localBytes);
                    Interlocked.Add(ref totalDecodedFrames, localFrames);
                    Interlocked.Add(ref totalMoveBroadcastFrames, localMoveFrames);
                }
            });
        }

        // 启动异步移动协程，按配置频率定时发送加密的 PlayerMoveSync(13001) 上行报文
        var sendTasks = new Task[players];
        for (var i = 0; i < players; i++)
        {
            var idx = i;
            sendTasks[idx] = Task.Run(async () =>
            {
                var sock = sockets[idx];
                var seed = seeds[idx];
                var x = initX[idx];
                var y = initY[idx];
                var sendBuf = new byte[ProtocolOptions.HeaderSize + 12];
                var body = new byte[12];
                uint msgId = 10;
                long localMoves = 0;

                // 轻微错峰启动，避免第 0 帧产生非真实的同步惊群尖峰
                await Task.Delay(idx % Math.Max(1, moveIntervalMs), cts.Token).ConfigureAwait(false);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(moveIntervalMs));

                try
                {
                    while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    {
                        x += ((msgId & 1) == 0) ? 10f : -10f;
                        BinaryPrimitives.WriteSingleBigEndian(body.AsSpan(0, 4), x);
                        BinaryPrimitives.WriteSingleBigEndian(body.AsSpan(4, 4), y);
                        BinaryPrimitives.WriteSingleBigEndian(body.AsSpan(8, 4), 1.0f);
                        var len = GamePacketEncoder.EncodeToSpan(sendBuf, 13001, ++msgId, body, seed, protoOpts);
                        await SendExactAsync(sock, sendBuf.AsMemory(0, len), cts.Token).ConfigureAwait(false);
                        localMoves++;
                    }
                }
                catch { }

                Interlocked.Add(ref totalSentMoves, localMoves);
            });
        }

        await Task.WhenAll(sendTasks);
        // 短暂等待接收端排空尾部广播包
        await Task.Delay(150);
        sw.Stop();

        // 在断开客户端连接前，拉取网关 NativeAOT 内嵌 HTTP /api/metrics/snapshot 实时监控快照
        string? gwSnapshotJson = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            gwSnapshotJson = await http.GetStringAsync($"http://127.0.0.1:{gwMetricsPort}/api/metrics/snapshot");
        }
        catch { }

        cts.Cancel();
        foreach (var s in sockets) s.Dispose();
        try { await Task.WhenAll(recvTasks); } catch { }

        var sec = sw.Elapsed.TotalSeconds;

        Console.WriteLine();
        Console.WriteLine($"--- [NativeAOT 跨进程 {players}人高密度活动压测 (Spread={mapSpread}, MoveEvery={moveIntervalMs}ms)] ---");
        Console.WriteLine($"  建连+鉴权  : {connSw.Elapsed.TotalMilliseconds:F1} ms | 持续: {sec:F2} s");
        Console.WriteLine($"  上行移动包 : {totalSentMoves:N0} 次 ({totalSentMoves / sec:N0} moves/s)");
        Console.WriteLine($"  下行精确拆帧: 总帧数={totalDecodedFrames:N0} ({totalDecodedFrames / sec:N0} frames/s) | 战斗同步帧={totalMoveBroadcastFrames:N0} | 实收带宽={totalRecvBytes / 1048576.0 / sec:F2} MB/s");
        if (!string.IsNullOrEmpty(gwSnapshotJson))
        {
            Console.WriteLine($"  Gateway原生监控快照: {gwSnapshotJson}");
        }
    }

    private static ProtocolOptions CreateProtocolOptions(string cipherMode) => cipherMode switch
    {
        "none" => new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = NoOpPacketCipher.Instance,
        },
        "aes-gcm" => new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = NoOpPacketCipher.Instance,
            AeadCipher = AesGcmPacketCipher.Instance,
        },
        _ => new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = LcgXorPacketCipher.Instance,
        },
    };

    private static (GatewayOptions Options, IGatewayAuthenticator? Authenticator) CreateGatewayOptions(string bindIp, int port, string cipherMode)
    {
        var isAead = string.Equals(cipherMode, "aes-gcm", StringComparison.OrdinalIgnoreCase);
        IGatewayAuthenticator? auth = isAead ? new HmacTicketGatewayAuthenticator(SharedBenchTicketSecret) : null;
        var options = new GatewayOptions
        {
            AllowInsecureDevAuth = !isAead,
            GatewayId = "gw-diag",
            Transport = new TransportServerOptions
            {
                MaxConnections = 20_000,
                IdleTimeoutSeconds = 120,
                SendTimeoutMs = 5_000,
            },
            Protocol = CreateProtocolOptions(cipherMode),
            OutboundShardCount = 16,
        };
        options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = bindIp, Port = port, Protocol = TransportProtocol.Tcp, Backlog = 8192 });
        return (options, auth);
    }

    private sealed class FastEchoForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    private static async Task RunTcpLoadAsync(
        string title,
        IPEndPoint ep,
        ProtocolOptions protoOpts,
        string cipherMode,
        int clients,
        int durationSec,
        int payloadBytes,
        bool print)
    {
        var isAead = string.Equals(cipherMode, "aes-gcm", StringComparison.OrdinalIgnoreCase);
        var sockets = new Socket[clients];
        var seeds = new uint[clients];
        var sessionKeys = isAead ? new byte[clients][] : null;
        var connectSw = Stopwatch.StartNew();

        await Parallel.ForEachAsync(Enumerable.Range(0, clients), new ParallelOptions { MaxDegreeOfParallelism = 128 }, async (i, ct) =>
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await s.ConnectAsync(ep, ct);
            sockets[i] = s;
            if (isAead)
            {
                var (seed, key) = await AuthTcpAeadTicketAsync(s, 500_000L + i, SharedBenchTicketSecret, protoOpts, ct);
                seeds[i] = seed;
                sessionKeys![i] = key;
            }
            else
            {
                seeds[i] = await AuthTcpAsync(s, 500_000L + i, protoOpts);
            }
        });
        connectSw.Stop();

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var proc = Process.GetCurrentProcess();
        var cpuBefore = proc.TotalProcessorTime;
        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        // 为每个压测客户端独立分配本地计数器，彻底避免压测端 Interlocked 缓存行伪共享
        var opsPerClient = new long[clients];
        var bytesPerClient = new long[clients];
        var latsPerClient = new List<double>[clients];

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec));
        var sw = Stopwatch.StartNew();

        var wireLen = ProtocolOptions.HeaderSize + payloadBytes + (isAead ? AesGcmPacketCipher.Instance.TagSize : 0);
        var tasks = new Task[clients];
        for (var i = 0; i < clients; i++)
        {
            var idx = i;
            latsPerClient[idx] = new List<double>(2048);
            tasks[idx] = Task.Run(async () =>
            {
                var sock = sockets[idx];
                var seed = seeds[idx];
                var key = sessionKeys is not null ? sessionKeys[idx] : Array.Empty<byte>();
                var payload = new byte[payloadBytes];
                Array.Fill(payload, (byte)(idx & 0xFF));
                var sendBuf = new byte[wireLen];
                var recvBuf = new byte[wireLen];
                var lats = latsPerClient[idx];
                long localOps = 0;
                long localBytes = 0;
                uint msgId = 10;

                while (!cts.IsCancellationRequested)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    var len = GamePacketEncoder.EncodeToSpan(sendBuf, 13001, ++msgId, payload, seed, protoOpts, key, PacketDirection.ClientToServer);
                    try
                    {
                        await SendExactAsync(sock, sendBuf.AsMemory(0, len), cts.Token);
                        await RecvExactAsync(sock, recvBuf.AsMemory(0, len), cts.Token);
                    }
                    catch
                    {
                        break;
                    }

                    lats.Add((Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency);
                    localOps++;
                    localBytes += len * 2L;
                }

                opsPerClient[idx] = localOps;
                bytesPerClient[idx] = localBytes;
            });
        }

        await Task.WhenAll(tasks);
        sw.Stop();

        var cpuDelta = (proc.TotalProcessorTime - cpuBefore).TotalSeconds;
        var g0 = GC.CollectionCount(0) - g0Before;
        var g1 = GC.CollectionCount(1) - g1Before;
        var g2 = GC.CollectionCount(2) - g2Before;
        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var gcInfo = GC.GetGCMemoryInfo();

        foreach (var s in sockets) s.Dispose();

        if (!print) return;

        var totalOps = opsPerClient.Sum();
        var totalBytes = bytesPerClient.Sum();
        var allLats = new List<double>((int)Math.Min(totalOps, 2_000_000));
        foreach (var l in latsPerClient) allLats.AddRange(l);
        allLats.Sort();

        double Pct(double p) => allLats.Count == 0 ? 0 : allLats[Math.Min(allLats.Count - 1, (int)(allLats.Count * p))];
        var avgMs = allLats.Count == 0 ? 0 : allLats.Average() / 1000.0;
        var sec = sw.Elapsed.TotalSeconds;
        var qps = totalOps / sec;
        var cpuCoresUsed = cpuDelta / sec;

        Console.WriteLine();
        Console.WriteLine($"--- [{title}] ---");
        Console.WriteLine($"  建连+鉴权: {connectSw.Elapsed.TotalMilliseconds:F1} ms | 吞吐: {qps:N0} QPS (双向 {qps * 2:N0} pkts/s) | {totalBytes / 1048576.0 / sec:F2} MB/s");
        Console.WriteLine($"  RTT 延迟 : Avg={avgMs:F2} ms | P50={Pct(0.50) / 1000.0:F2} ms | P95={Pct(0.95) / 1000.0:F2} ms | P99={Pct(0.99) / 1000.0:F2} ms | Max={Pct(1.0) / 1000.0:F2} ms");
        Console.WriteLine($"  CPU / GC : 消耗逻辑核={cpuCoresUsed:F2} 核 | {durationSec}s窗口GC=({g0}/{g1}/{g2}) | Pause={gcInfo.PauseTimePercentage:F2}% | 精确均摊={(totalOps > 0 ? allocDelta / (double)totalOps : 0):F0} B/往返 | RSS={proc.WorkingSet64 / 1048576.0:F1} MB");
    }

    private static async Task<uint> AuthTcpAsync(Socket sock, long roleId, ProtocolOptions opts)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(body, roleId);
        var req = new byte[ProtocolOptions.HeaderSize + 8];
        GamePacketEncoder.EncodeToSpan(req, GatewayProtoIds.AuthReq, 1, body, 0, opts);
        await SendExactAsync(sock, req, CancellationToken.None);

        var hdr = new byte[ProtocolOptions.HeaderSize];
        await RecvExactAsync(sock, hdr, CancellationToken.None);
        var frameLen = (int)(BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4)) & ~ProtocolOptions.CompressedLengthFlag);
        var resBody = new byte[frameLen - ProtocolOptions.HeaderSize];
        await RecvExactAsync(sock, resBody, CancellationToken.None);
        return BinaryPrimitives.ReadUInt32BigEndian(resBody.AsSpan(9, 4));
    }

    internal static async Task<(uint Seed, byte[] SessionKey)> AuthTcpAeadTicketAsync(
        Socket sock,
        long roleId,
        ReadOnlyMemory<byte> ticketSecret,
        ProtocolOptions opts,
        CancellationToken ct)
    {
        using var clientEcdh = PixiuSecurityPrimitives.CreateEphemeralP256(out var clientPub64);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var signedTicket = PixiuSecurityPrimitives.IssueSignedTicket(
            ticketSecret.Span,
            new PixiuAuthTicket(
                PlayerId: roleId + 10_000_000L,
                RoleId: roleId,
                IssuedAtUnixMs: nowMs,
                ExpiresAtUnixMs: nowMs + 120_000L),
            boundClientEcdhPublicKey: clientPub64);

        var req = new byte[ProtocolOptions.HeaderSize + signedTicket.Length];
        GamePacketEncoder.EncodeToSpan(req, GatewayProtoIds.AuthReq, 1, signedTicket, 0, opts);
        await SendExactAsync(sock, req, ct);

        var hdr = new byte[ProtocolOptions.HeaderSize];
        await RecvExactAsync(sock, hdr, ct);
        var frameLen = (int)(BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4)) & ~ProtocolOptions.CompressedLengthFlag);
        var resBody = new byte[frameLen - ProtocolOptions.HeaderSize];
        await RecvExactAsync(sock, resBody, ct);

        if (resBody.Length < 29 + PixiuSecurityPrimitives.P256PublicKeyBytes || resBody[0] != 1)
        {
            throw new InvalidOperationException("AEAD ticket + ECDH authentication failed.");
        }

        PixiuSecurityPrimitives.DeriveClientSessionMaterial(
            clientEcdh,
            clientPub64,
            resBody.AsSpan(29, PixiuSecurityPrimitives.P256PublicKeyBytes),
            roleId,
            out var key32,
            out var seed,
            out _);
        return (seed, key32);
    }

    internal static Task SendExactSocketAsync(Socket sock, ReadOnlyMemory<byte> data, CancellationToken ct) =>
        SendExactAsync(sock, data, ct);

    internal static Task RecvExactSocketAsync(Socket sock, Memory<byte> data, CancellationToken ct) =>
        RecvExactAsync(sock, data, ct);

    private static async Task SendExactAsync(Socket sock, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var off = 0;
        while (off < data.Length)
        {
            var n = await sock.SendAsync(data.Slice(off), SocketFlags.None, ct);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private static async Task RecvExactAsync(Socket sock, Memory<byte> data, CancellationToken ct)
    {
        var off = 0;
        while (off < data.Length)
        {
            var n = await sock.ReceiveAsync(data.Slice(off), SocketFlags.None, ct);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private static string GetStrArg(string[] args, string key, string def)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return def;
    }

    private static int GetIntArg(string[] args, string key, int def) =>
        int.TryParse(GetStrArg(args, key, ""), out var v) ? v : def;
}
