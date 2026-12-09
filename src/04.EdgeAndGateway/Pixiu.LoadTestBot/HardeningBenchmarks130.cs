using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Pixiu.AOI;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Pixiu.Transport.Kcp;

namespace Pixiu.LoadTestBot;

/// <summary>
/// Pixiu 1.3.0 可复现工程基准套件：
/// 1) Plain(NoOp) vs LCG-XOR(混淆) vs AES-256-GCM(ECDH+HKDF AEAD) 同条件对照压测；
/// 2) 自研零 GC KCP (PixiuKcpEngine) 模拟广域网 RTT + 双向丢包压测；
/// 3) DualRingGridAoi mapSpread=0 极限全员重叠同屏与非玩家观察者复杂度基准；
/// 4) 长时间稳定性 Soak 压测（周期性输出 RSS / 托管堆 / 操作系统句柄数 / GC / B/op 曲线）。
/// </summary>
internal static class HardeningBenchmarks130
{
    public static async Task RunCipherComparisonAsync(int[] connsList, int durationSec, int payloadBytes)
    {
        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine($"Pixiu 1.3.0 Cipher Comparison Suite (Loopback InProc, {durationSec}s window, {payloadBytes}B payload)");
        Console.WriteLine("  - none    : NoOpPacketCipher (14B Header + CRC32, 明文载荷)");
        Console.WriteLine("  - xor     : LcgXorPacketCipher (14B Header + CRC32 + LCG-XOR 混淆，非密码学加密)");
        Console.WriteLine("  - aes-gcm : HmacTicket + ECDH(P-256)+HKDF + AesGcmPacketCipher (256-bit AEAD + 16B Tag)");
        Console.WriteLine("======================================================================");

        foreach (var cipherMode in new[] { "none", "xor", "aes-gcm" })
        {
            await Program.RunInProcSuiteWithCipherAsync(connsList, durationSec, payloadBytes, cipherMode);
        }
    }

    public static void RunAoiDenseBenchmark()
    {
        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine("Pixiu 1.3.0 DualRingGridAoi Extreme Co-Location & Mixed-Observer Benchmark");
        Console.WriteLine("  GridCellSize=150, EnterRadius=300, LeaveRadius=380, TickRate=20Hz (50ms budget)");
        Console.WriteLine("  Observers: 80% Player + 20% Monster/Pet (non-player observers enabled in 1.3.0)");
        Console.WriteLine("======================================================================");
        Console.WriteLine($"{"Scenario",-42} | {"Entities",8} | {"Events/Tick",11} | {"Avg ms/tick",11} | {"P99 ms/tick",11} | {"Alloc B/tick",12}");
        Console.WriteLine(new string('-', 108));

        foreach (var spread in new[] { 2000, 0 })
        {
            foreach (var count in new[] { 100, 200, 500 })
            {
                MeasureAoiCase(count, spread, ticks: 200);
            }
        }
    }

    private static void MeasureAoiCase(int entityCount, int mapSpread, int ticks)
    {
        var aoi = new DualRingGridAoi(cellSize: 150f, enterRadius: 300f, leaveBuffer: 80f);
        var diff = new AoiDiff();
        var xs = new float[entityCount];
        var ys = new float[entityCount];

        var side = (int)Math.Ceiling(Math.Sqrt(entityCount));
        var step = side > 1 ? (float)mapSpread / (side - 1) : 0f;

        for (var i = 0; i < entityCount; i++)
        {
            xs[i] = (i % side) * step;
            ys[i] = (i / side) * step;
            var kind = (i % 5 == 0) ? EntityKind.Monster : EntityKind.Player;
            var key = new AoiEntityKey(kind, 10_000 + i);
            // 全部实体均作为观察者（80% 玩家 + 20% 怪物/召唤物 AI 观察者）以实测最坏双向反向索引开销
            aoi.AddEntity(key, xs[i], ys[i], isObserver: true, diff);
            diff.Clear();
        }

        // 预热 20 帧，消除首次扩容影响，仅测量稳态每帧位移与可见集维护成本
        for (var w = 0; w < 20; w++)
        {
            var delta = (w & 1) == 0 ? 4f : -4f;
            for (var i = 0; i < entityCount; i++)
            {
                xs[i] += delta;
                var kind = (i % 5 == 0) ? EntityKind.Monster : EntityKind.Player;
                aoi.UpdatePosition(new AoiEntityKey(kind, 10_000 + i), xs[i], ys[i], diff);
            }
            diff.Clear();
        }

        var tickTimesMs = new double[ticks];
        long totalEvents = 0;
        var freqMs = 1000.0 / Stopwatch.Frequency;

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var t = 0; t < ticks; t++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var delta = (t & 1) == 0 ? 4f : -4f;
            for (var i = 0; i < entityCount; i++)
            {
                xs[i] += delta;
                var kind = (i % 5 == 0) ? EntityKind.Monster : EntityKind.Player;
                aoi.UpdatePosition(new AoiEntityKey(kind, 10_000 + i), xs[i], ys[i], diff);
            }
            totalEvents += diff.Enters.Count + diff.Leaves.Count;
            diff.Clear();
            tickTimesMs[t] = (Stopwatch.GetTimestamp() - t0) * freqMs;
        }
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Array.Sort(tickTimesMs);
        var avgMs = tickTimesMs.Average();
        var p99Ms = tickTimesMs[Math.Min(ticks - 1, (int)(ticks * 0.99))];
        var allocPerTick = (allocAfter - allocBefore) / (double)ticks;
        var label = mapSpread == 0
            ? "mapSpread=0 (Extreme 100% Same-Cell)"
            : $"mapSpread={mapSpread} (Distributed Field)";

        Console.WriteLine($"{label,-42} | {entityCount,8} | {totalEvents / ticks,11:N0} | {avgMs,9:F3}ms | {p99Ms,9:F3}ms | {allocPerTick,10:F1} B");
    }

    public static async Task RunKcpWanBenchmarkAsync(int clients, int durationSec, int payloadBytes, int simRttMs, double simLossPct)
    {
        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine($"Pixiu 1.3.0 Clean-Room KCP (PixiuKcpEngine) Weak-Network Benchmark");
        Console.WriteLine($"  Conns={clients} | Duration={durationSec}s | Payload={payloadBytes}B | SimRTT={simRttMs}ms | SimLoss={simLossPct:F1}% (bidirectional)");
        Console.WriteLine("======================================================================");

        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true,
            GatewayId = "gw-kcp-wan",
            Transport = new TransportServerOptions
            {
                MaxConnections = Math.Max(4096, clients * 2),
                IdleTimeoutSeconds = 120,
                SendTimeoutMs = 5_000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = LcgXorPacketCipher.Instance,
            },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Kcp,
            Kcp = new KcpTransportOptions
            {
                NoDelay = true,
                IntervalMs = 10,
                FastResend = 2,
                NoCongestionControl = true,
                SendWindow = 256,
                ReceiveWindow = 256,
            },
        });

        var forwarder = new KcpBenchEchoForwarder();
        await using var gw = new GatewayServer(gwOpts, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();

        var serverEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;
        await using var wanRelay = new SimulatedWanUdpProxy(serverEp, simRttMs, simLossPct);
        var targetEp = (simRttMs > 0 || simLossPct > 0.0) ? wanRelay.ProxyEndPoint : serverEp;

        var runners = new KcpWanClientRunner[clients];
        for (var i = 0; i < clients; i++)
        {
            runners[i] = new KcpWanClientRunner((uint)(10_001 + i), targetEp, gwOpts.Protocol);
            await runners[i].AuthenticateAsync(800_000L + i);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var g0Start = GC.CollectionCount(0);
        var g1Start = GC.CollectionCount(1);
        var g2Start = GC.CollectionCount(2);
        var allocStart = GC.GetTotalAllocatedBytes(precise: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec));
        var sw = Stopwatch.StartNew();

        var tasks = new Task[clients];
        for (var i = 0; i < clients; i++)
        {
            var r = runners[i];
            tasks[i] = r.RunRoundTripLoopAsync(payloadBytes, cts.Token);
        }

        await Task.WhenAll(tasks);
        sw.Stop();

        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocStart;
        var g0 = GC.CollectionCount(0) - g0Start;
        var g1 = GC.CollectionCount(1) - g1Start;
        var g2 = GC.CollectionCount(2) - g2Start;

        long totalOps = 0;
        long totalUdpSent = 0;
        var allLatMs = new List<double>(clients * 512);
        foreach (var r in runners)
        {
            totalOps += r.CompletedOps;
            totalUdpSent += r.UdpDatagramsSent;
            allLatMs.AddRange(r.LatenciesMs);
            r.Dispose();
        }

        allLatMs.Sort();
        double Pct(double p) => allLatMs.Count == 0 ? 0 : allLatMs[Math.Min(allLatMs.Count - 1, (int)(allLatMs.Count * p))];
        var sec = sw.Elapsed.TotalSeconds;
        var qps = totalOps / Math.Max(0.001, sec);

        Console.WriteLine($"  Completed  = {totalOps:N0} round-trips in {sec:F2}s | Throughput = {qps:N0} rt/s ({qps * 2:N0} pkt/s)");
        Console.WriteLine($"  RTT        = P50 {Pct(0.50):F2}ms | P95 {Pct(0.95):F2}ms | P99 {Pct(0.99):F2}ms | Max {Pct(1.0):F2}ms");
        Console.WriteLine($"  ARQ / Wan  = ClientUdpDatagrams={totalUdpSent:N0} | ProxyDropped={wanRelay.DroppedPackets:N0}/{wanRelay.TotalPackets:N0}");
        Console.WriteLine($"  GC / Alloc = GC=({g0}/{g1}/{g2}) | Amortized={(totalOps > 0 ? allocDelta / (double)totalOps : 0):F0} B/rt");
    }

    public static async Task RunSoakSuiteAsync(int tcpClients, int durationSec, int reportEverySec, int payloadBytes)
    {
        var ticketSecret = RandomNumberGenerator.GetBytes(32);
        var authenticator = new HmacTicketGatewayAuthenticator(ticketSecret);
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = false,
            GatewayId = "gw-soak-130",
            OutboundShardCount = 8,
            Transport = new TransportServerOptions
            {
                MaxConnections = Math.Max(4096, tcpClients * 2),
                IdleTimeoutSeconds = 300,
                SendTimeoutMs = 5_000,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Tcp,
            Backlog = 4096,
        });

        var forwarder = new KcpBenchEchoForwarder();
        await using var gw = new GatewayServer(gwOpts, authenticator: authenticator, battleForwarder: forwarder, outerForwarder: forwarder);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine($"Pixiu 1.3.0 Continuous Soak Stability Runner (AES-256-GCM + ECDH P-256)");
        Console.WriteLine($"  Conns={tcpClients} | TargetDuration={durationSec}s | ReportEvery={reportEverySec}s | Payload={payloadBytes}B");
        Console.WriteLine("======================================================================");
        Console.WriteLine($"{"Elapsed",8} | {"TotalOps",12} | {"QPS",9} | {"Heap(MB)",9} | {"RSS(MB)",9} | {"Handles",8} | {"GC(0/1/2)",11} | {"B/op",7} | {"Errors",6}");
        Console.WriteLine(new string('-', 104));

        var sockets = new Socket[tcpClients];
        var seeds = new uint[tcpClients];
        var keys = new byte[tcpClients][];

        await Parallel.ForEachAsync(Enumerable.Range(0, tcpClients), new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (i, ct) =>
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await s.ConnectAsync(ep, ct);
            var (seed, key) = await Program.AuthTcpAeadTicketAsync(s, 900_000L + i, ticketSecret, gwOpts.Protocol, ct);
            sockets[i] = s;
            seeds[i] = seed;
            keys[i] = key;
        });

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var proc = Process.GetCurrentProcess();
        var startAlloc = GC.GetTotalAllocatedBytes(precise: true);
        long totalOps = 0;
        long totalErrors = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec));
        var sw = Stopwatch.StartNew();

        var workers = new Task[tcpClients];
        for (var i = 0; i < tcpClients; i++)
        {
            var idx = i;
            workers[idx] = Task.Run(async () =>
            {
                var sock = sockets[idx];
                var seed = seeds[idx];
                var key = keys[idx];
                var payload = new byte[payloadBytes];
                Array.Fill(payload, (byte)(idx & 0xFF));
                var wireLen = ProtocolOptions.HeaderSize + payloadBytes + AesGcmPacketCipher.Instance.TagSize;
                var tx = new byte[wireLen];
                var rx = new byte[wireLen];
                uint msgId = 100;

                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var n = GamePacketEncoder.EncodeToSpan(tx, 13001, ++msgId, payload, seed, gwOpts.Protocol, key, PacketDirection.ClientToServer);
                        await Program.SendExactSocketAsync(sock, tx.AsMemory(0, n), cts.Token);
                        await Program.RecvExactSocketAsync(sock, rx.AsMemory(0, n), cts.Token);
                        Interlocked.Increment(ref totalOps);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        if (!cts.IsCancellationRequested) Interlocked.Increment(ref totalErrors);
                        break;
                    }
                }
            });
        }

        var prevOps = 0L;
        var prevSec = 0.0;
        using var reporter = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, reportEverySec)));
        try
        {
            while (await reporter.WaitForNextTickAsync(cts.Token))
            {
                proc.Refresh();
                var nowSec = sw.Elapsed.TotalSeconds;
                var curOps = Volatile.Read(ref totalOps);
                var windowQps = (curOps - prevOps) / Math.Max(0.001, nowSec - prevSec);
                var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - startAlloc;
                var bPerOp = curOps > 0 ? allocDelta / (double)curOps : 0;
                var gcStr = $"{GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}";

                Console.WriteLine($"{nowSec,7:F1}s | {curOps,12:N0} | {windowQps,9:N0} | {GC.GetTotalMemory(false) / 1048576.0,9:F2} | {proc.WorkingSet64 / 1048576.0,9:F1} | {proc.HandleCount,8} | {gcStr,11} | {bPerOp,7:F0} | {Volatile.Read(ref totalErrors),6}");
                prevOps = curOps;
                prevSec = nowSec;
            }
        }
        catch (OperationCanceledException)
        {
        }

        await Task.WhenAll(workers);
        foreach (var s in sockets) s.Dispose();
    }

    private sealed class KcpBenchEchoForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    private sealed class KcpWanClientRunner : IDisposable
    {
        private readonly Socket _udp;
        private readonly IPEndPoint _remoteEp;
        private readonly PixiuKcpEngine _kcp;
        private readonly ProtocolOptions _protoOpts;
        private readonly Lock _kcpLock = new();
        private readonly CancellationTokenSource _bgCts = new();
        private readonly Task _rxLoop;
        private readonly Task _tickLoop;
        private readonly Queue<byte[]> _inboundFrames = new();
        private readonly SemaphoreSlim _frameSignal = new(0);
        private uint _seed;
        private long _udpDatagramsSent;

        public long CompletedOps { get; private set; }
        public long UdpDatagramsSent => Volatile.Read(ref _udpDatagramsSent);
        public List<double> LatenciesMs { get; } = new(2048);

        public KcpWanClientRunner(uint conv, IPEndPoint remoteEp, ProtocolOptions protoOpts)
        {
            _remoteEp = remoteEp;
            _protoOpts = protoOpts;
            _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            _kcp = new PixiuKcpEngine(conv, datagram =>
            {
                try
                {
                    _udp.SendTo(datagram, SocketFlags.None, _remoteEp);
                    Interlocked.Increment(ref _udpDatagramsSent);
                }
                catch { }
            });
            _kcp.ConfigureNoDelay(noDelay: true, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: true);
            _kcp.SetWindowSize(256, 256);

            _rxLoop = Task.Run(ReceiveUdpLoopAsync);
            _tickLoop = Task.Run(UpdateKcpLoopAsync);
        }

        private static uint NowMs() => (uint)(Environment.TickCount64 & 0xFFFF_FFFFu);

        private async Task ReceiveUdpLoopAsync()
        {
            var buf = new byte[4096];
            var streamAcc = new List<byte>(4096);
            var decodeTmp = new byte[4096];
            var hdr = new byte[4];

            while (!_bgCts.IsCancellationRequested)
            {
                try
                {
                    var res = await _udp.ReceiveFromAsync(buf, SocketFlags.None, _remoteEp, _bgCts.Token);
                    if (res.ReceivedBytes <= 0) continue;

                    lock (_kcpLock)
                    {
                        _kcp.Input(buf.AsSpan(0, res.ReceivedBytes));
                        while (true)
                        {
                            var peek = _kcp.PeekSize();
                            if (peek <= 0) break;
                            var target = peek <= decodeTmp.Length ? decodeTmp : new byte[peek];
                            var got = _kcp.Receive(target.AsSpan(0, peek));
                            if (got <= 0) break;
                            for (var i = 0; i < got; i++) streamAcc.Add(target[i]);
                        }
                    }

                    while (streamAcc.Count >= ProtocolOptions.HeaderSize)
                    {
                        for (var i = 0; i < 4; i++) hdr[i] = streamAcc[i];
                        var frameLen = (int)(BinaryPrimitives.ReadUInt32BigEndian(hdr) & ~ProtocolOptions.CompressedLengthFlag);
                        if (streamAcc.Count < frameLen) break;

                        var frame = new byte[frameLen];
                        streamAcc.CopyTo(0, frame, 0, frameLen);
                        streamAcc.RemoveRange(0, frameLen);
                        lock (_inboundFrames) _inboundFrames.Enqueue(frame);
                        _frameSignal.Release();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }

        private async Task UpdateKcpLoopAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            try
            {
                while (await timer.WaitForNextTickAsync(_bgCts.Token))
                {
                    lock (_kcpLock) _kcp.Update(NowMs());
                }
            }
            catch (OperationCanceledException) { }
        }

        public async Task AuthenticateAsync(long roleId)
        {
            var body = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(body, roleId);
            var req = new byte[ProtocolOptions.HeaderSize + 8];
            GamePacketEncoder.EncodeToSpan(req, GatewayProtoIds.AuthReq, 1, body, 0, _protoOpts);

            lock (_kcpLock)
            {
                _kcp.Send(req);
                _kcp.Flush(NowMs());
            }

            await _frameSignal.WaitAsync(TimeSpan.FromSeconds(5));
            byte[] res;
            lock (_inboundFrames) res = _inboundFrames.Dequeue();
            _seed = BinaryPrimitives.ReadUInt32BigEndian(res.AsSpan(ProtocolOptions.HeaderSize + 9, 4));
        }

        public async Task RunRoundTripLoopAsync(int payloadBytes, CancellationToken ct)
        {
            var payload = new byte[payloadBytes];
            Random.Shared.NextBytes(payload);
            var tx = new byte[ProtocolOptions.HeaderSize + payloadBytes];
            uint msgId = 10;
            var freqMs = 1000.0 / Stopwatch.Frequency;

            while (!ct.IsCancellationRequested)
            {
                var len = GamePacketEncoder.EncodeToSpan(tx, 13001, ++msgId, payload, _seed, _protoOpts);
                var t0 = Stopwatch.GetTimestamp();
                lock (_kcpLock)
                {
                    _kcp.Send(tx.AsSpan(0, len));
                    _kcp.Flush(NowMs());
                }

                try
                {
                    await _frameSignal.WaitAsync(ct);
                    lock (_inboundFrames) _ = _inboundFrames.Dequeue();
                    var dtMs = (Stopwatch.GetTimestamp() - t0) * freqMs;
                    if (LatenciesMs.Count < 4096) LatenciesMs.Add(dtMs);
                    CompletedOps++;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            try { _bgCts.Cancel(); } catch { }
            try { _udp.Dispose(); } catch { }
            lock (_kcpLock) _kcp.Dispose();
            _frameSignal.Dispose();
            _bgCts.Dispose();
        }
    }

    private sealed class SimulatedWanUdpProxy : IAsyncDisposable
    {
        private readonly Socket _front;
        private readonly IPEndPoint _serverEp;
        private readonly int _oneWayDelayMs;
        private readonly double _lossProbability;
        private readonly CancellationTokenSource _cts = new();
        private readonly Dictionary<EndPoint, Socket> _clientBackends = new();
        private readonly Lock _mapLock = new();
        private readonly Task _frontLoop;
        private long _totalPackets;
        private long _droppedPackets;

        public IPEndPoint ProxyEndPoint => (IPEndPoint)_front.LocalEndPoint!;
        public long TotalPackets => Volatile.Read(ref _totalPackets);
        public long DroppedPackets => Volatile.Read(ref _droppedPackets);

        public SimulatedWanUdpProxy(IPEndPoint serverEp, int rttMs, double lossPct)
        {
            _serverEp = serverEp;
            _oneWayDelayMs = Math.Max(0, rttMs / 2);
            _lossProbability = Math.Clamp(lossPct / 100.0, 0.0, 0.95);
            _front = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _frontLoop = Task.Run(FrontReceiveLoopAsync);
        }

        private bool ShouldDrop()
        {
            Interlocked.Increment(ref _totalPackets);
            if (_lossProbability > 0 && Random.Shared.NextDouble() < _lossProbability)
            {
                Interlocked.Increment(ref _droppedPackets);
                return true;
            }
            return false;
        }

        private async Task FrontReceiveLoopAsync()
        {
            var buf = new byte[4096];
            EndPoint anyEp = new IPEndPoint(IPAddress.Any, 0);
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await _front.ReceiveFromAsync(buf, SocketFlags.None, anyEp, _cts.Token);
                    if (res.ReceivedBytes <= 0 || ShouldDrop()) continue;

                    var clientEp = res.RemoteEndPoint;
                    var backend = GetOrCreateBackend(clientEp);
                    var copy = buf.AsSpan(0, res.ReceivedBytes).ToArray();
                    _ = ForwardAfterDelayAsync(backend, _serverEp, copy);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }

        private Socket GetOrCreateBackend(EndPoint clientEp)
        {
            lock (_mapLock)
            {
                if (_clientBackends.TryGetValue(clientEp, out var existing)) return existing;
                var backend = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                backend.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _clientBackends[clientEp] = backend;
                _ = Task.Run(() => BackendReceiveLoopAsync(backend, clientEp));
                return backend;
            }
        }

        private async Task BackendReceiveLoopAsync(Socket backend, EndPoint clientEp)
        {
            var buf = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await backend.ReceiveFromAsync(buf, SocketFlags.None, _serverEp, _cts.Token);
                    if (res.ReceivedBytes <= 0 || ShouldDrop()) continue;
                    var copy = buf.AsSpan(0, res.ReceivedBytes).ToArray();
                    _ = ForwardAfterDelayAsync(_front, clientEp, copy);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }

        private async Task ForwardAfterDelayAsync(Socket sender, EndPoint target, byte[] payload)
        {
            try
            {
                if (_oneWayDelayMs > 0)
                {
                    await Task.Delay(_oneWayDelayMs, _cts.Token);
                }
                await sender.SendToAsync(payload, SocketFlags.None, target, _cts.Token);
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { }
            try { _front.Dispose(); } catch { }
            lock (_mapLock)
            {
                foreach (var b in _clientBackends.Values)
                {
                    try { b.Dispose(); } catch { }
                }
                _clientBackends.Clear();
            }
            try { await _frontLoop; } catch { }
            _cts.Dispose();
        }
    }
}
