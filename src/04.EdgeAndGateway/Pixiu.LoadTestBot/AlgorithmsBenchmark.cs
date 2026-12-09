using System.Diagnostics;
using Pixiu.Algorithms.Geometry;
using Pixiu.Algorithms.Id;
using Pixiu.Algorithms.Random;
using Pixiu.Algorithms.Ranking;
using Pixiu.Algorithms.RoutingAndMatchmaking;
using Pixiu.Algorithms.StateMachine;
using Pixiu.Algorithms.Text;

namespace Pixiu.LoadTestBot;

/// <summary>
/// <c>Pixiu.Algorithms</c> 六大通用游戏算法 P 核性能与零 GC 压测套件。
/// </summary>
internal static class AlgorithmsBenchmark
{
    public static void Run()
    {
        Console.WriteLine();
        Console.WriteLine("======================================================================");
        Console.WriteLine("Pixiu.Algorithms P0 Benchmark Suite (Throughput / Latency / GC)");
        Console.WriteLine("======================================================================");

        BenchSnowflake();
        BenchRandomAndAlias();
        BenchRankedSkipList();
        BenchAhoCorasick();
        BenchGeometry2D();
        BenchConsistentHashAndMatchmaking();
        BenchFsm();
    }

    private static void BenchSnowflake()
    {
        // 单线程无锁 CAS 吞吐（利用逻辑借位窗口测试纯生成速度）
        var gen = new SnowflakeIdGenerator(new SnowflakeOptions
        {
            WorkerId = 7,
            MaxLogicalBorrowMs = 60_000,
        });

        // 预热
        for (var i = 0; i < 10_000; i++) _ = gen.NextId();

        const int ops = 2_000_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        long sink = 0;
        for (var i = 0; i < ops; i++)
        {
            sink ^= gen.NextId();
        }
        sw.Stop();
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        PrintRow("1. Snowflake NextId (1T)", ops, sw.Elapsed, alloc, $"sink=0x{sink & 0xFFFF:X4}");

        // 8 线程并发 CAS 吞吐
        var mtGen = new SnowflakeIdGenerator(new SnowflakeOptions
        {
            WorkerId = 8,
            MaxLogicalBorrowMs = 60_000,
        });
        const int threads = 8;
        const int perThread = 250_000;
        var swMt = Stopwatch.StartNew();
        Parallel.For(0, threads, _ =>
        {
            long s = 0;
            for (var i = 0; i < perThread; i++) s ^= mtGen.NextId();
            if (s == 123456789) Console.Write(s);
        });
        swMt.Stop();
        PrintRow("   Snowflake NextId (8T)", threads * perThread, swMt.Elapsed, 0, "8-thread lock-free CAS");
    }

    private static void BenchRandomAndAlias()
    {
        var rng = new Xoshiro256Rng(0xCAFEBABEUL);
        var items = Enumerable.Range(0, 10_000).ToArray();
        var weights = new double[10_000];
        for (var i = 0; i < weights.Length; i++) weights[i] = rng.NextDouble() * 100.0 + 1.0;

        var sampler = AliasSampler<int>.Build(items, weights);
        for (var i = 0; i < 10_000; i++) _ = sampler.Sample(ref rng);

        const int ops = 5_000_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        long sum = 0;
        for (var i = 0; i < ops; i++)
        {
            sum += sampler.Sample(ref rng);
        }
        sw.Stop();
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        PrintRow("2. AliasSampler O(1) (10K pool)", ops, sw.Elapsed, alloc, $"sum={sum & 0xFFFF}");
    }

    private static void BenchRankedSkipList()
    {
        const int totalPlayers = 100_000;
        var board = new RankedSkipList<int, long>(scoreDescending: true, initialCapacity: totalPlayers);
        var rng = new Xoshiro256Rng(998877UL);

        for (var i = 1; i <= totalPlayers; i++)
        {
            board.Upsert(i, rng.NextInt(0, 10_000_000), i);
        }

        // 压测 10 万在榜玩家的实时 GetRank（O(log N)）
        const int rankOps = 500_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swRank = Stopwatch.StartNew();
        long rankSum = 0;
        for (var i = 0; i < rankOps; i++)
        {
            rankSum += board.GetRank(rng.NextInt(1, totalPlayers + 1));
        }
        swRank.Stop();
        var allocRank = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        PrintRow("3. SkipList GetRank (100K)", rankOps, swRank.Elapsed, allocRank, $"avgRank={rankSum / rankOps}");

        // 压测 10 万在榜玩家的实时 Upsert 改分
        const int upsertOps = 200_000;
        var swUp = Stopwatch.StartNew();
        for (var i = 0; i < upsertOps; i++)
        {
            board.Upsert(rng.NextInt(1, totalPlayers + 1), rng.NextInt(0, 10_000_000), i);
        }
        swUp.Stop();
        PrintRow("   SkipList Upsert (100K)", upsertOps, swUp.Elapsed, -1, "score update + re-rank");
    }

    private static void BenchAhoCorasick()
    {
        // 构建 5,000 条词库的敏感词 AC 自动机
        var words = new List<string>(5_000);
        for (var i = 0; i < 4_995; i++) words.Add($"违禁词条{i:D4}");
        words.Add("外挂");
        words.Add("加速器");
        words.Add("代充");
        words.Add("hack");
        words.Add("cheat");

        var filter = AhoCorasickFilter.Build(words);
        var cleanChat = "世界频道组队啦，晚上八点准时开荒团本，缺一名奶妈和两名输出，战力五万以上直接进队！";
        var dirtyChat = "低价出售 ＨＡ*Ｃ_Ｋ 和 外·挂 软件，稳定不封号！";

        for (var i = 0; i < 1_000; i++) { _ = filter.Replace(cleanChat); _ = filter.Replace(dirtyChat); }

        const int cleanOps = 200_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swClean = Stopwatch.StartNew();
        var cleanPass = 0;
        for (var i = 0; i < cleanOps; i++)
        {
            if (ReferenceEquals(filter.Replace(cleanChat), cleanChat)) cleanPass++;
        }
        swClean.Stop();
        var allocClean = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        PrintRow("4. AC Filter Clean (5K dict)", cleanOps, swClean.Elapsed, allocClean, $"zero-alloc pass={cleanPass}");

        const int dirtyOps = 100_000;
        var swDirty = Stopwatch.StartNew();
        var dirtyLen = 0;
        for (var i = 0; i < dirtyOps; i++)
        {
            dirtyLen += filter.Replace(dirtyChat).Length;
        }
        swDirty.Stop();
        PrintRow("   AC Filter Mask (5K dict)", dirtyOps, swDirty.Elapsed, -1, $"obfuscated hit={dirtyLen > 0}");
    }

    private static void BenchGeometry2D()
    {
        var sector = new Sector2D(Vec2.Zero, new Vec2(1f, 0.5f), radius: 15f, halfAngleRadians: MathF.PI / 3f);
        var obb = Obb2D.FromOriginForward(Vec2.Zero, new Vec2(1f, 1f), length: 20f, width: 3f);
        var capsule = new Capsule2D(Vec2.Zero, new Vec2(15f, 8f), Radius: 1.5f);
        var target = new Circle2D(new Vec2(6f, 5f), 1.2f);

        const int ops = 5_000_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var hits = 0;
        for (var i = 0; i < ops; i++)
        {
            if (sector.IntersectsCircle(target)) hits++;
            if (obb.IntersectsCircle(target)) hits++;
            if (capsule.IntersectsCircle(target)) hits++;
        }
        sw.Stop();
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        PrintRow("5. Geometry2D 3xHitCheck", ops * 3, sw.Elapsed, alloc, $"hits={hits:N0}");
    }

    private static void BenchConsistentHashAndMatchmaking()
    {
        var ring = new ConsistentHashRing<int>(virtualNodesPerUnitWeight: 150);
        for (var i = 0; i < 32; i++) ring.AddNode($"silo-{i:D2}", i);

        const int routeOps = 2_000_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swRoute = Stopwatch.StartNew();
        long nodeSum = 0;
        for (var i = 0; i < routeOps; i++)
        {
            ring.TryGetNode(100_000L + i, out var n);
            nodeSum += n;
        }
        swRoute.Stop();
        var allocRoute = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        PrintRow("6. ConsistentHash (32x150v)", routeOps, swRoute.Elapsed, allocRoute, $"sum={nodeSum & 0xFFFF}");

        // 5v5 匹配池 5,000 人单次撮合耗时
        var mm = new ExpandingMatchmaker<int>(new MatchmakerOptions
        {
            TeamSize = 5,
            BaseTolerance = 100,
            ExpandPerSecond = 20,
            MaxTolerance = 400,
        });
        var rng = new Xoshiro256Rng(12345UL);
        for (var p = 0; p < 5_000; p++) mm.Enqueue(p, 1000 + rng.NextDouble() * 1500, 0);

        var matches = new List<MatchFoundResult<int>>(512);
        var swMm = Stopwatch.StartNew();
        var formed = mm.TickMatch(5_000, matches);
        swMm.Stop();
        Console.WriteLine($"   Matchmaker 5v5 (5K pool)     | Formed {formed} matches in {swMm.Elapsed.TotalMilliseconds:F2} ms | Remaining={mm.QueuedCount}");
    }

    private enum BenchAiState : byte { Alive, Idle, Combat, Chase, Attack }
    private enum BenchAiEvent : byte { Spot, Close, Far }

    private struct BenchAiCtx { public long Ticks; }

    private static void BenchFsm()
    {
        var b = new FsmBuilder<BenchAiState, BenchAiEvent, BenchAiCtx>();
        b.State(BenchAiState.Alive);
        b.State(BenchAiState.Idle).WithParent(BenchAiState.Alive).Permit(BenchAiEvent.Spot, BenchAiState.Chase);
        b.State(BenchAiState.Combat).WithParent(BenchAiState.Alive).OnUpdate((ref BenchAiCtx c, float _) => c.Ticks++);
        b.State(BenchAiState.Chase).WithParent(BenchAiState.Combat).OnUpdate((ref BenchAiCtx c, float _) => c.Ticks++).Permit(BenchAiEvent.Close, BenchAiState.Attack);
        b.State(BenchAiState.Attack).WithParent(BenchAiState.Combat).OnUpdate((ref BenchAiCtx c, float _) => c.Ticks++).Permit(BenchAiEvent.Far, BenchAiState.Chase);

        var def = b.Build(BenchAiState.Idle);
        var fsm = def.CreateInstance();
        var ctx = new BenchAiCtx();
        fsm.Start(ref ctx);
        fsm.Fire(ref ctx, BenchAiEvent.Spot);

        for (var i = 0; i < 10_000; i++)
        {
            fsm.Update(ref ctx, 0.05f);
            fsm.Fire(ref ctx, (i & 1) == 0 ? BenchAiEvent.Close : BenchAiEvent.Far);
        }

        const int ops = 5_000_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < ops; i++)
        {
            fsm.Update(ref ctx, 0.05f);
            fsm.Fire(ref ctx, (i & 1) == 0 ? BenchAiEvent.Close : BenchAiEvent.Far);
        }
        sw.Stop();
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        PrintRow("7. HFSM Update+Fire (LCA)", ops, sw.Elapsed, alloc, $"ticks={ctx.Ticks:N0}");
    }

    private static void PrintRow(string name, long ops, TimeSpan elapsed, long allocBytes, string extra)
    {
        var opsPerSec = ops / elapsed.TotalSeconds;
        var nsPerOp = elapsed.TotalNanoseconds / ops;
        var allocStr = allocBytes < 0 ? "N/A" : $"{allocBytes / (double)ops:F2} B/op";
        Console.WriteLine($"{name,-32} | {opsPerSec,13:N0} op/s | {nsPerOp,7:F1} ns/op | {allocStr,-11} | {extra}");
    }
}
