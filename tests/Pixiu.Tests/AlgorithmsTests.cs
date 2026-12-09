using System.Collections.Concurrent;
using Pixiu.Algorithms.Geometry;
using Pixiu.Algorithms.Id;
using Pixiu.Algorithms.Random;
using Pixiu.Algorithms.Ranking;
using Pixiu.Algorithms.RoutingAndMatchmaking;
using Pixiu.Algorithms.Text;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// <c>Pixiu.Algorithms</c> 六大通用游戏算法核心模块单元测试套件。
/// </summary>
public sealed class AlgorithmsTests
{
    [Fact]
    public async Task Snowflake_Standard64_JsSafe53_ConcurrencyUniqueness_AndClockRollbackProtection()
    {
        // 1. 标准 64 位：8 线程并发生成 160,000 个 ID 零重复、严格为正且可反解析
        var gen64 = new SnowflakeIdGenerator(SnowflakeOptions.CreateStandard64(workerId: 37));
        const int threads = 8;
        const int perThread = 20_000;
        var bag = new ConcurrentBag<long[]>();

        var tasks = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            var local = new long[perThread];
            gen64.NextIds(local);
            bag.Add(local);
        })).ToArray();
        await Task.WhenAll(tasks);

        var unique = new HashSet<long>(threads * perThread);
        foreach (var arr in bag)
        {
            for (var i = 0; i < arr.Length; i++)
            {
                var id = arr[i];
                Assert.True(id > 0);
                Assert.True(unique.Add(id), $"Duplicate Snowflake ID detected: {id}");
                if (i > 0) Assert.True(id > arr[i - 1], "Per-thread Snowflake IDs must be strictly increasing.");
            }
        }
        Assert.Equal(threads * perThread, unique.Count);

        var sampleParts = gen64.Parse(unique.First());
        Assert.Equal(37, sampleParts.WorkerId);
        Assert.True(sampleParts.TimestampUnixMs >= SnowflakeOptions.DefaultEpochMs);

        // 2. JS 53 位安全整数模式：严格 <= Number.MAX_SAFE_INTEGER (9,007,199,254,740,991)
        const long jsMaxSafeInt = 9_007_199_254_740_991L;
        var genJs = new SnowflakeIdGenerator(SnowflakeOptions.CreateJsSafe53(workerId: 19));
        Span<long> jsIds = stackalloc long[256];
        genJs.NextIds(jsIds);
        for (var i = 0; i < jsIds.Length; i++)
        {
            Assert.InRange(jsIds[i], 1L, jsMaxSafeInt);
            Assert.Equal(19, genJs.Parse(jsIds[i]).WorkerId);
            if (i > 0) Assert.True(jsIds[i] > jsIds[i - 1]);
        }

        // 3. 时钟回拨保护：小幅回拨平滑单调递增，超阈值大幅回拨立即熔断抛异常
        var fakeClock = SnowflakeOptions.DefaultEpochMs + 100_000L;
        var rollbackGen = new SnowflakeIdGenerator(
            new SnowflakeOptions
            {
                WorkerId = 5,
                MaxClockBackwardMs = 200,
                MaxLogicalBorrowMs = 100,
            },
            clockMsProvider: () => Volatile.Read(ref fakeClock));

        var id1 = rollbackGen.NextId();
        Volatile.Write(ref fakeClock, fakeClock - 50); // 小幅回拨 50ms（在容忍阈值内）
        var id2 = rollbackGen.NextId();
        var id3 = rollbackGen.NextId();
        Assert.True(id2 > id1 && id3 > id2);

        Volatile.Write(ref fakeClock, fakeClock - 10_000); // 严重回拨 10s（超阈值熔断）
        Assert.Throws<InvalidOperationException>(() => rollbackGen.NextId());
    }

    [Fact]
    public void Random_XoshiroDeterminism_AliasSamplerDistribution_PrdConvergence_AndPityCurve()
    {
        // 1. Xoshiro256 确定性与状态快照还原
        var rngA = new Xoshiro256Rng(20261207UL);
        var rngB = new Xoshiro256Rng(20261207UL);
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(rngA.NextUInt64(), rngB.NextUInt64());
        }

        var (s0, s1, s2, s3) = rngA.GetState();
        var restored = Xoshiro256Rng.FromState(s0, s1, s2, s3);
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(rngA.NextInt(10_000), restored.NextInt(10_000));
        }

        // 无放回抽样（100 选 10 零重复）
        var pool = Enumerable.Range(1, 100).ToArray();
        Span<int> picked = stackalloc int[10];
        var got = rngA.SampleWithoutReplacement<int>(pool, picked);
        Assert.Equal(10, got);
        Assert.Equal(10, picked.ToArray().Distinct().Count());

        // 2. Walker Alias Method O(1) 加权采样分布验证
        string[] items = ["Common", "Rare", "Epic", "Legendary", "ZeroWeight"];
        double[] weights = [70.0, 20.0, 8.0, 2.0, 0.0];
        var alias = AliasSampler<string>.Build(items, weights);
        Assert.Equal(4, alias.Count); // 零权重项自动剔除

        var counts = new Dictionary<string, int>
        {
            ["Common"] = 0,
            ["Rare"] = 0,
            ["Epic"] = 0,
            ["Legendary"] = 0,
        };
        const int draws = 200_000;
        for (var i = 0; i < draws; i++)
        {
            counts[alias.Sample(ref rngA)]++;
        }

        Assert.InRange(counts["Common"] / (double)draws, 0.694, 0.706);
        Assert.InRange(counts["Rare"] / (double)draws, 0.195, 0.205);
        Assert.InRange(counts["Epic"] / (double)draws, 0.076, 0.084);
        Assert.InRange(counts["Legendary"] / (double)draws, 0.017, 0.023);

        // 3. PRD 伪随机分布：25% 标称概率对应著名 Dota 常数 C ≈ 0.084744，且理论期望与实测收敛
        var c25 = PrdDistribution.ComputeConstantC(0.25);
        Assert.InRange(c25, 0.08470, 0.08478);
        Assert.InRange(PrdDistribution.ComputeExpectedProbability(c25), 0.249999, 0.250001);

        var tracker = new PrdTracker(c25);
        var hits = 0;
        var maxMissStreak = 0;
        for (var i = 0; i < 100_000; i++)
        {
            if (tracker.TryTrigger(ref rngA))
            {
                hits++;
            }
            else if (tracker.ConsecutiveMisses > maxMissStreak)
            {
                maxMissStreak = tracker.ConsecutiveMisses;
            }
        }
        Assert.InRange(hits / 100_000.0, 0.245, 0.255);
        Assert.True(maxMissStreak <= 12, $"PRD 25% should hard-cap miss streak <= 12, got {maxMissStreak}");

        // 4. 软保底 + 硬保底曲线
        Assert.Equal(0.006, PityCalculator.ComputeRate(1, 0.006, softPityStart: 74, hardPityCount: 90), precision: 6);
        Assert.Equal(0.006, PityCalculator.ComputeRate(73, 0.006, softPityStart: 74, hardPityCount: 90), precision: 6);
        var r74 = PityCalculator.ComputeRate(74, 0.006, 74, 90);
        var r85 = PityCalculator.ComputeRate(85, 0.006, 74, 90);
        Assert.True(r74 > 0.006 && r85 > r74 && r85 < 1.0);
        Assert.Equal(1.0, PityCalculator.ComputeRate(90, 0.006, 74, 90));
    }

    [Fact]
    public void RankedSkipList_ExactRank_TieBreaker_Updates_Removals_Range_AndAround()
    {
        var board = new RankedSkipList<long, long>(scoreDescending: true);
        var oracle = new Dictionary<long, (long Score, long Time)>();
        var rng = new Xoshiro256Rng(42UL);

        // 随机插入 1000 名玩家、更新 400 次、删除 100 人，与全量排序标准答案逐一核对
        for (long id = 1; id <= 1000; id++)
        {
            var score = rng.NextInt(0, 500);
            var ts = rng.NextInt(1000, 9000);
            board.Upsert(id, score, ts);
            oracle[id] = (score, ts);
        }

        for (var i = 0; i < 400; i++)
        {
            var id = rng.NextInt(1, 1001);
            var score = rng.NextInt(0, 600);
            var ts = rng.NextInt(1000, 9000);
            board.Upsert(id, score, ts);
            oracle[id] = (score, ts);
        }

        for (var i = 0; i < 100; i++)
        {
            var id = rng.NextInt(1, 1001);
            board.Remove(id);
            oracle.Remove(id);
        }

        var expected = oracle
            .OrderByDescending(kv => kv.Value.Score)
            .ThenBy(kv => kv.Value.Time)
            .ThenBy(kv => kv.Key)
            .ToList();

        Assert.Equal(expected.Count, board.Count);

        // 验证每位玩家的精确 GetRank 与 TryGetByRank
        for (var idx = 0; idx < expected.Count; idx++)
        {
            var expectedRank = idx + 1;
            var key = expected[idx].Key;
            Assert.Equal(expectedRank, board.GetRank(key));
            Assert.True(board.TryGetByRank(expectedRank, out var entry));
            Assert.Equal(key, entry.Key);
            Assert.Equal(expected[idx].Value.Score, entry.Score);
            Assert.Equal(expectedRank, entry.Rank);
        }

        // 验证 GetRange 分页切片（第 21 ~ 40 名）
        Span<LeaderboardEntry<long, long>> page = stackalloc LeaderboardEntry<long, long>[20];
        var pageCount = board.GetRange(21, page);
        Assert.Equal(20, pageCount);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(expected[20 + i].Key, page[i].Key);
            Assert.Equal(21 + i, page[i].Rank);
        }

        // 验证 GetAround 前后邻居（以第 50 名为中心，半径 3 -> 第 47..53 名共 7 人）
        var centerKey = expected[49].Key;
        Span<LeaderboardEntry<long, long>> around = stackalloc LeaderboardEntry<long, long>[10];
        var aroundCount = board.GetAround(centerKey, radius: 3, around);
        Assert.Equal(7, aroundCount);
        Assert.Equal(47, around[0].Rank);
        Assert.Equal(53, around[6].Rank);
        Assert.Equal(centerKey, around[3].Key);

        // 验证同分先达者居前 + 升序模式（竞速榜）
        var speedBoard = new RankedSkipList<string, int>(scoreDescending: false);
        speedBoard.Upsert("p-late", 120, tieBreaker: 2000);
        speedBoard.Upsert("p-early", 120, tieBreaker: 1000);
        speedBoard.Upsert("p-fast", 95, tieBreaker: 3000);
        Assert.Equal(1, speedBoard.GetRank("p-fast"));
        Assert.Equal(2, speedBoard.GetRank("p-early"));
        Assert.Equal(3, speedBoard.GetRank("p-late"));
    }

    [Fact]
    public void AhoCorasickFilter_CaseFullWidthNoiseBypass_FindAll_AndZeroAllocCleanReplace()
    {
        var filter = AhoCorasickFilter.Build(["外挂", "加速器", "外挂加速器", "hack", "代充"]);
        Assert.Equal(5, filter.WordCount);

        // 1. 干净文本零分配返回原引用
        var clean = "今天组队刷世界Boss，掉落太香了！";
        Assert.False(filter.ContainsAny(clean));
        var replacedClean = filter.Replace(clean);
        Assert.True(ReferenceEquals(clean, replacedClean));

        // 2. 全角 + 大写 + 符号插入绕过精准拦截与打码
        var obfuscated = "低价出售 ＨＡ*Ｃ_Ｋ 和 外·挂 以及 代 充！";
        Assert.True(filter.ContainsAny(obfuscated));

        Span<SensitiveMatch> matches = stackalloc SensitiveMatch[16];
        var matchCount = filter.FindAll(obfuscated, matches);
        Assert.Equal(3, matchCount);
        Assert.Equal("ＨＡ*Ｃ_Ｋ", obfuscated.Substring(matches[0].StartIndex, matches[0].Length));
        Assert.Equal("外·挂", obfuscated.Substring(matches[1].StartIndex, matches[1].Length));
        Assert.Equal("代 充", obfuscated.Substring(matches[2].StartIndex, matches[2].Length));

        var masked = filter.Replace(obfuscated, '*');
        Assert.Equal("低价出售 ****** 和 *** 以及 ***！", masked);

        // 3. 重叠复合敏感词（"外挂加速器" 同时包含 "外挂" 与 "加速器"）完整打码
        Assert.Equal("严禁使用*****软件", filter.Replace("严禁使用外挂加速器软件"));
    }

    [Fact]
    public void Geometry2D_Sector_Obb_Capsule_Segment_AndConcavePolygon()
    {
        // 1. 扇形技能：朝 +X 方向、半径 10、总张角 90°（半角 45°）
        var cone = new Sector2D(Vec2.Zero, Vec2.UnitX, radius: 10f, halfAngleRadians: MathF.PI / 4f);
        Assert.True(cone.ContainsPoint(new Vec2(5f, 4f)));      // 角度内且距离内
        Assert.False(cone.ContainsPoint(new Vec2(5f, 6f)));     // 超出 45° 边线
        Assert.False(cone.ContainsPoint(new Vec2(-2f, 0f)));    // 背后
        // 擦边命中：圆心在 45° 线外 (5, 6)，但半径 1.0 足够擦到扇形上边界射线 y=x（点到 y=x 距离为 1/sqrt(2) ≈ 0.707 < 1.0）
        Assert.True(cone.IntersectsCircle(new Circle2D(new Vec2(5f, 6f), 1.0f)));
        Assert.False(cone.IntersectsCircle(new Circle2D(new Vec2(5f, 8f), 1.0f)));

        // 2. OBB 旋转 45° 直线光束（从原点出发长 10、宽 2）
        var beam = Obb2D.FromOriginForward(Vec2.Zero, new Vec2(1f, 1f), length: 10f, width: 2f);
        Assert.True(beam.ContainsPoint(new Vec2(4f, 4f)));
        Assert.False(beam.ContainsPoint(new Vec2(4f, 0f)));
        Assert.True(beam.IntersectsCircle(new Circle2D(new Vec2(3f, 5f), 1.0f))); // 离光束中心线距离 sqrt(2)≈1.414 <= 半宽1 + 半径1

        var crossingObb = new Obb2D(new Vec2(4f, 4f), new Vec2(1f, -1f), halfLength: 3f, halfWidth: 1f);
        var farObb = new Obb2D(new Vec2(20f, 0f), Vec2.UnitX, halfLength: 2f, halfWidth: 2f);
        Assert.True(beam.IntersectsObb(crossingObb));
        Assert.False(beam.IntersectsObb(farObb));

        // 3. 胶囊体扫掠碰撞（冲锋路径 (0,0)->(10,0)，宽度半径 1）
        var charge = new Capsule2D(Vec2.Zero, new Vec2(10f, 0f), Radius: 1f);
        Assert.True(charge.IntersectsCircle(new Circle2D(new Vec2(5f, 2.2f), 1.5f)));
        Assert.False(charge.IntersectsCircle(new Circle2D(new Vec2(5f, 3.0f), 1.5f)));

        // 4. 线段弹道与圆/线段求交
        var ray = new Segment2D(new Vec2(0f, 0f), new Vec2(10f, 0f));
        Assert.True(ray.IntersectsCircle(new Circle2D(new Vec2(5f, 0f), 1f), out var hitT));
        Assert.InRange(hitT, 0.399f, 0.401f); // 首次触圆于 x = 4 -> t = 0.4

        var wall = new Segment2D(new Vec2(5f, -5f), new Vec2(5f, 5f));
        Assert.True(ray.IntersectsSegment(wall, out var hitPt));
        Assert.InRange(hitPt.X, 4.999f, 5.001f);
        Assert.InRange(hitPt.Y, -0.001f, 0.001f);

        // 5. 凹多边形（U 形安全区）判定：凹槽内部为外部，两侧臂与底边为内部
        ReadOnlySpan<Vec2> uShape =
        [
            new Vec2(0, 0), new Vec2(10, 0), new Vec2(10, 10),
            new Vec2(7, 10), new Vec2(7, 3), new Vec2(3, 3),
            new Vec2(3, 10), new Vec2(0, 10),
        ];
        Assert.True(Polygon2D.ContainsPoint(uShape, new Vec2(1.5f, 8f)));  // 左臂内
        Assert.True(Polygon2D.ContainsPoint(uShape, new Vec2(5f, 1.5f)));  // 底部内
        Assert.False(Polygon2D.ContainsPoint(uShape, new Vec2(5f, 6f)));   // U 形中间凹槽外
    }

    [Fact]
    public void ConsistentHash_MinimalMigration_Elo_Glicko2OfficialExample_AndExpandingMatchmaker()
    {
        // 1. 一致性哈希环均衡性与缩容最小迁移率（10 节点删 1 节点仅迁移 ~10%）
        var ring = new ConsistentHashRing<string>(virtualNodesPerUnitWeight: 150);
        for (var i = 0; i < 10; i++)
        {
            var id = $"node-{i}";
            ring.AddNode(id, id);
        }

        const int totalKeys = 20_000;
        var beforeMap = new string[totalKeys];
        var dist = new Dictionary<string, int>();
        for (var k = 0; k < totalKeys; k++)
        {
            Assert.True(ring.TryGetNode($"player:{k}", out var node));
            beforeMap[k] = node;
            dist[node] = dist.GetValueOrDefault(node) + 1;
        }

        foreach (var count in dist.Values)
        {
            Assert.InRange(count, 1400, 2600); // 均值 2000 ± 30%
        }

        // 多副本无重复查询
        Span<string> replicas = new string[3];
        var replicaCount = ring.GetDistinctNodes("guild:9981", replicas);
        Assert.Equal(3, replicaCount);
        Assert.Equal(3, replicas.ToArray().Distinct().Count());

        // 下线 node-5：理想仅约 10% 的键迁移（且绝大多数被迁移的键原本在 node-5 上）
        Assert.True(ring.RemoveNode("node-5"));
        var migrated = 0;
        for (var k = 0; k < totalKeys; k++)
        {
            ring.TryGetNode($"player:{k}", out var afterNode);
            if (afterNode != beforeMap[k]) migrated++;
        }
        var migrationRate = migrated / (double)totalKeys;
        Assert.InRange(migrationRate, 0.06, 0.14);

        // 2. Elo 评分验证
        var (winNew, loseNew) = EloRating.UpdatePair(1500, 1500, actualScoreA: 1.0, kFactorA: 32, kFactorB: 32);
        Assert.Equal(1516.0, winNew, precision: 6);
        Assert.Equal(1484.0, loseNew, precision: 6);
        Assert.True(EloRating.CalculateDelta(1400, 1600, 1.0) > EloRating.CalculateDelta(1600, 1400, 1.0));

        // 3. Glicko-2 官方论文标准算例严格核对（Mark Glickman Example: 1500/200/0.06 -> 1464.06 / 151.52 / 0.05999）
        var player = new Glicko2Rating(1500.0, 200.0, 0.06);
        ReadOnlySpan<Glicko2MatchResult> officialMatches =
        [
            new(1400.0, 30.0, 1.0),
            new(1550.0, 100.0, 0.0),
            new(1700.0, 300.0, 0.0),
        ];
        var updated = player.Update(officialMatches, tau: 0.5);
        Assert.InRange(updated.Rating, 1463.9, 1464.2);
        Assert.InRange(updated.Rd, 151.4, 151.6);
        Assert.InRange(updated.Volatility, 0.0599, 0.0601);

        // 不活跃周期 RD 合理扩张
        var inactive = updated.Update(ReadOnlySpan<Glicko2MatchResult>.Empty);
        Assert.Equal(updated.Rating, inactive.Rating);
        Assert.True(inactive.Rd > updated.Rd);

        // 4. 3v3 动态扩圈匹配池 + 蛇形分队平衡
        var mm = new ExpandingMatchmaker<long>(new MatchmakerOptions
        {
            TeamSize = 3,
            BaseTolerance = 50,
            ExpandPerSecond = 20,
            MaxTolerance = 400,
        });

        long t0 = 1_000_000;
        // 6 名玩家跨度 200 分（1000..1200）：刚入队容忍 50 分不可成局
        mm.Enqueue(1, 1000, t0);
        mm.Enqueue(2, 1040, t0);
        mm.Enqueue(3, 1080, t0);
        mm.Enqueue(4, 1120, t0);
        mm.Enqueue(5, 1160, t0);
        mm.Enqueue(6, 1200, t0);

        var matches = new List<MatchFoundResult<long>>();
        Assert.Equal(0, mm.TickMatch(t0, matches));
        Assert.Equal(6, mm.QueuedCount);

        // 等待 8 秒后容忍度扩至 50 + 8 * 20 = 210 >= 200 -> 立即成局且蛇形分队完全均衡
        Assert.Equal(1, mm.TickMatch(t0 + 8_000, matches));
        Assert.Equal(0, mm.QueuedCount);
        Assert.Single(matches);
        Assert.Equal(3, matches[0].TeamA.Length);
        Assert.Equal(3, matches[0].TeamB.Length);
        // 蛇形分队：(1000+1120+1160)/3=1093.33 vs (1040+1080+1200)/3=1106.67，两队均值差极小
        Assert.True(Math.Abs(matches[0].TeamAAvgRating - matches[0].TeamBAvgRating) <= 20.0);
    }
}
