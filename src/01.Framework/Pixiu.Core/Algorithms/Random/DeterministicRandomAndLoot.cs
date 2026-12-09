using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Random;

/// <summary>
/// 高性能、100% 确定性的 256 位伪随机数发生器结构体（基于 <c>xoshiro256**</c> 算法，零 GC、无锁）。
/// </summary>
/// <remarks>
/// 相比 <see cref="System.Random"/> 具有状态可导出/还原（支持战斗录像回放、副本种子复现、帧同步校验）、
/// 值类型无堆分配、跨平台比特级完全一致且统计质量通过 BigCrush 的优势。
/// </remarks>
public struct Xoshiro256Rng
{
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    /// <summary>
    /// 使用 64 位种子通过 SplitMix64 扩散初始化 256 位内部状态。
    /// </summary>
    /// <param name="seed">任意 64 位初始种子（相同种子保证产出完全一致的随机序列）。</param>
    public Xoshiro256Rng(ulong seed)
    {
        var x = seed;
        _s0 = SplitMix64Next(ref x);
        _s1 = SplitMix64Next(ref x);
        _s2 = SplitMix64Next(ref x);
        _s3 = SplitMix64Next(ref x);
    }

    /// <summary>
    /// 直接从外部持久化的 256 位状态快照恢复随机发生器（用于回放或存档断点续演）。
    /// </summary>
    public static Xoshiro256Rng FromState(ulong s0, ulong s1, ulong s2, ulong s3)
    {
        if ((s0 | s1 | s2 | s3) == 0)
        {
            return new Xoshiro256Rng(0x9E3779B97F4A7C15UL);
        }

        return new Xoshiro256Rng { _s0 = s0, _s1 = s1, _s2 = s2, _s3 = s3 };
    }

    /// <summary>
    /// 导出当前 256 位内部状态快照，以便序列化至存档或战斗回放头。
    /// </summary>
    public readonly (ulong S0, ulong S1, ulong S2, ulong S3) GetState() => (_s0, _s1, _s2, _s3);

    /// <summary>
    /// 生成下一个均匀分布的 64 位无符号随机整数。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong NextUInt64()
    {
        var result = BitOperations.RotateLeft(_s1 * 5UL, 7) * 9UL;
        var t = _s1 << 17;

        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;

        _s2 ^= t;
        _s3 = BitOperations.RotateLeft(_s3, 45);
        return result;
    }

    /// <summary>
    /// 生成 <c>[0, maxExclusive)</c> 范围内的无偏 32 位随机整数（使用 Lemire 无取模快速范围算法）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int NextInt(int maxExclusive)
    {
        if (maxExclusive <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "maxExclusive must be > 0.");
        }

        var range = (uint)maxExclusive;
        var m = (ulong)(uint)NextUInt64() * range;
        var l = (uint)m;
        if (l < range)
        {
            var threshold = (uint)(-(int)range) % range;
            while (l < threshold)
            {
                m = (ulong)(uint)NextUInt64() * range;
                l = (uint)m;
            }
        }

        return (int)(m >> 32);
    }

    /// <summary>
    /// 生成 <c>[minInclusive, maxExclusive)</c> 范围内的无偏随机整数。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int NextInt(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "maxExclusive must be > minInclusive.");
        }

        var span = (ulong)(long)maxExclusive - (ulong)(long)minInclusive;
        if (span <= int.MaxValue)
        {
            return minInclusive + NextInt((int)span);
        }

        // 跨度超过 Int32 上限时走 64 位拒绝采样
        var limit = ulong.MaxValue - (ulong.MaxValue % span);
        ulong r;
        do
        {
            r = NextUInt64();
        } while (r >= limit);

        return (int)((long)minInclusive + (long)(r % span));
    }

    /// <summary>
    /// 生成 <c>[0.0, 1.0)</c> 区间均匀分布的 53 位精度双精度浮点数。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    /// <summary>
    /// 生成 <c>[0.0f, 1.0f)</c> 区间均匀分布的 24 位精度单精度浮点数。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NextSingle() => (NextUInt64() >> 40) * (1.0f / (1U << 24));

    /// <summary>
    /// 按指定命中概率 <paramref name="probability"/>（<c>0.0 ~ 1.0</c>）执行一次伯努利随机判定。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool NextChance(double probability)
    {
        if (probability <= 0.0) return false;
        if (probability >= 1.0) return true;
        return NextDouble() < probability;
    }

    /// <summary>
    /// 对目标切片执行原地 Fisher-Yates 均匀洗牌（零分配），常用于卡组洗牌、随机事件顺序打乱。
    /// </summary>
    public void Shuffle<T>(Span<T> items)
    {
        for (var i = items.Length - 1; i > 0; i--)
        {
            var j = NextInt(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    /// <summary>
    /// 从只读源池中执行无放回等概率抽样（水塘抽样算法，不修改源数组且零堆分配），常用于多目标随机点名/掉落去重。
    /// </summary>
    /// <param name="source">候选源元素只读切片。</param>
    /// <param name="destination">接收抽样结果的目标切片；长度大于源长度时仅填充 <c>source.Length</c> 项。</param>
    /// <returns>实际抽取的元素数量。</returns>
    public int SampleWithoutReplacement<T>(ReadOnlySpan<T> source, Span<T> destination)
    {
        var k = Math.Min(source.Length, destination.Length);
        if (k == 0) return 0;

        for (var i = 0; i < k; i++)
        {
            destination[i] = source[i];
        }

        for (var i = k; i < source.Length; i++)
        {
            var j = NextInt(i + 1);
            if (j < k)
            {
                destination[j] = source[i];
            }
        }

        return k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SplitMix64Next(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>
/// 基于 Vose's Walker Alias 算法的 <c>O(1)</c> 常数时间加权随机采样表（构建后不可变、并发读无锁、采样零分配）。
/// </summary>
/// <remarks>
/// 无论奖池/掉落表有 10 项还是 100,000 项，单次采样仅需 1 次整数随机 + 1 次浮点比较，
/// 彻底摆脱传统前缀和二分查找（<c>O(log N)</c>）或线性扫描开销；天然适合放入配置热更快照中全局共享。
/// </remarks>
/// <typeparam name="T">奖池条目类型（如道具 ID、配置对象引用或掉落项结构体）。</typeparam>
public sealed class AliasSampler<T>
{
    private readonly T[] _items;
    private readonly double[] _prob;
    private readonly int[] _alias;

    /// <summary>采样表包含的有效非零权重条目数量。</summary>
    public int Count => _items.Length;

    private AliasSampler(T[] items, double[] prob, int[] alias)
    {
        _items = items;
        _prob = prob;
        _alias = alias;
    }

    /// <summary>
    /// 从条目与权重并行切片构建不可变 Alias 采样表（时间与空间复杂度均为 <c>O(N)</c>）。
    /// </summary>
    /// <param name="items">条目列表。</param>
    /// <param name="weights">与条目一一对应的非负权重（权重为 0 的项将被自动剔除；至少需存在一项正权重）。</param>
    /// <returns>构建完成的不可变采样器实例。</returns>
    public static AliasSampler<T> Build(ReadOnlySpan<T> items, ReadOnlySpan<double> weights)
    {
        if (items.Length != weights.Length)
        {
            throw new ArgumentException("Items and weights must have the same length.");
        }

        // 过滤零权重并统计总权重
        var activeCount = 0;
        var totalWeight = 0.0;
        for (var i = 0; i < weights.Length; i++)
        {
            var w = weights[i];
            if (double.IsNaN(w) || double.IsInfinity(w) || w < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(weights), $"Weight at index {i} is invalid: {w}");
            }
            if (w > 0.0)
            {
                activeCount++;
                totalWeight += w;
            }
        }

        if (activeCount == 0 || totalWeight <= 0.0)
        {
            throw new ArgumentException("At least one item must have a positive weight.", nameof(weights));
        }

        var activeItems = new T[activeCount];
        var scaled = new double[activeCount];
        var prob = new double[activeCount];
        var alias = new int[activeCount];
        var small = new int[activeCount];
        var large = new int[activeCount];
        var smallTop = 0;
        var largeTop = 0;

        var scale = activeCount / totalWeight;
        var idx = 0;
        for (var i = 0; i < items.Length; i++)
        {
            if (weights[i] <= 0.0) continue;
            activeItems[idx] = items[i];
            var p = weights[i] * scale;
            scaled[idx] = p;
            if (p < 1.0)
            {
                small[smallTop++] = idx;
            }
            else
            {
                large[largeTop++] = idx;
            }
            idx++;
        }

        // Vose 配对循环：用大概率桶的溢出部分填补小概率桶的缺口
        while (smallTop > 0 && largeTop > 0)
        {
            var s = small[--smallTop];
            var l = large[--largeTop];

            prob[s] = scaled[s];
            alias[s] = l;

            scaled[l] = (scaled[l] + scaled[s]) - 1.0;
            if (scaled[l] < 1.0)
            {
                small[smallTop++] = l;
            }
            else
            {
                large[largeTop++] = l;
            }
        }

        // 浮点舍入残留兜底，确保所有剩余桶概率为 1.0
        while (largeTop > 0)
        {
            var l = large[--largeTop];
            prob[l] = 1.0;
            alias[l] = l;
        }
        while (smallTop > 0)
        {
            var s = small[--smallTop];
            prob[s] = 1.0;
            alias[s] = s;
        }

        return new AliasSampler<T>(activeItems, prob, alias);
    }

    /// <summary>
    /// 在 <c>O(1)</c> 时间内零分配抽取一个加权随机条目索引。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SampleIndex(ref Xoshiro256Rng rng)
    {
        var column = rng.NextInt(_items.Length);
        return rng.NextDouble() < _prob[column] ? column : _alias[column];
    }

    /// <summary>
    /// 在 <c>O(1)</c> 时间内零分配抽取一个加权随机条目。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Sample(ref Xoshiro256Rng rng) => _items[SampleIndex(ref rng)];
}

/// <summary>
/// 伪随机分布（PRD，Pseudo-Random Distribution）计算与状态追踪原语。
/// </summary>
/// <remarks>
/// 广泛应用于 MOBA/ARPG 暴击、闪避、被动触发与防极端连非/连欧体验优化：
/// 第 <c>N</c> 次尝试的触发概率为 <c>P(N) = min(1.0, C * N)</c>，未命中则递增 <c>N</c>，一旦命中立即重置为 1；
/// 通过二分法精确反求常数 <c>C</c>，确保长期数学期望严格等于目标标称概率。
/// </remarks>
public static class PrdDistribution
{
    /// <summary>
    /// 根据目标标称概率 <paramref name="targetProbability"/>（<c>0 &lt; p &lt;= 1</c>）精确反求 PRD 递增量常数 <c>C</c>。
    /// </summary>
    /// <param name="targetProbability">期望长期命中率（如 0.25 表示 25% 暴击率）。</param>
    /// <returns>对应的 PRD 常数 <c>C</c>。</returns>
    public static double ComputeConstantC(double targetProbability)
    {
        if (double.IsNaN(targetProbability) || targetProbability <= 0.0) return 0.0;
        if (targetProbability >= 1.0) return 1.0;

        var low = 0.0;
        var high = targetProbability;
        var mid = targetProbability;

        // 56 次二分迭代即可逼近 IEEE-754 double 精度极限（~1e-16）
        for (var iter = 0; iter < 56; iter++)
        {
            mid = (low + high) * 0.5;
            var expected = ComputeExpectedProbability(mid);
            if (expected < targetProbability)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return mid;
    }

    /// <summary>
    /// 计算给定 PRD 常数 <paramref name="c"/> 对应的理论长期平均命中率。
    /// </summary>
    public static double ComputeExpectedProbability(double c)
    {
        if (c <= 0.0) return 0.0;
        if (c >= 1.0) return 1.0;

        var maxAttempts = (int)Math.Ceiling(1.0 / c);
        var survival = 1.0;
        var expectedAttempts = 0.0;

        for (var n = 1; n <= maxAttempts; n++)
        {
            var pn = Math.Min(1.0, c * n);
            var hitOnN = survival * pn;
            expectedAttempts += n * hitOnN;
            survival *= (1.0 - pn);
        }

        return expectedAttempts > 0.0 ? 1.0 / expectedAttempts : 0.0;
    }
}

/// <summary>
/// 零 GC 的单通道 PRD 伪随机状态追踪结构体（可直接作为组件嵌入 ECS 实体或角色技能状态中）。
/// </summary>
public struct PrdTracker
{
    /// <summary>预计算好的 PRD 递增量常数 <c>C</c>。</summary>
    public double ConstantC { get; }

    /// <summary>距离上次成功触发以来已连续未命中的次数。</summary>
    public int ConsecutiveMisses { get; private set; }

    /// <summary>
    /// 使用已预计算好的常数 <paramref name="constantC"/> 创建 PRD 追踪器。
    /// </summary>
    public PrdTracker(double constantC)
    {
        ConstantC = constantC;
        ConsecutiveMisses = 0;
    }

    /// <summary>
    /// 直接从目标标称概率创建 PRD 追踪器（若频繁创建建议先缓存 <see cref="PrdDistribution.ComputeConstantC"/> 结果）。
    /// </summary>
    public static PrdTracker FromTargetProbability(double targetProbability) =>
        new(PrdDistribution.ComputeConstantC(targetProbability));

    /// <summary>
    /// 执行一次 PRD 触发判定：命中则清零连未计数并返回 <see langword="true"/>，否则连未计数加一。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryTrigger(ref Xoshiro256Rng rng)
    {
        var attempt = ConsecutiveMisses + 1;
        var prob = Math.Min(1.0, ConstantC * attempt);
        if (rng.NextChance(prob))
        {
            ConsecutiveMisses = 0;
            return true;
        }

        ConsecutiveMisses = attempt;
        return false;
    }

    /// <summary>重置连续未命中计数。</summary>
    public void Reset() => ConsecutiveMisses = 0;
}

/// <summary>
/// 抽卡/稀有掉落通用“软保底 + 硬保底”概率曲线计算器（纯无状态数学工具）。
/// </summary>
public static class PityCalculator
{
    /// <summary>
    /// 计算第 <paramref name="attemptsSinceLastHit"/> 次（从 1 开始计数）抽取时的实时命中概率。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>当 <c>attempt &lt; softPityStart</c>：保持基础概率 <paramref name="baseRate"/>。</item>
    ///   <item>当 <c>softPityStart &lt;= attempt &lt; hardPityCount</c>：按线性坡度平滑抬升概率至 1.0。</item>
    ///   <item>当 <c>attempt &gt;= hardPityCount</c>：触发硬保底，必中（返回 1.0）。</item>
    /// </list>
    /// </remarks>
    /// <param name="attemptsSinceLastHit">本次抽取序号（含本次，从 1 起计）。</param>
    /// <param name="baseRate">基础命中率（<c>0.0 ~ 1.0</c>）。</param>
    /// <param name="softPityStart">开始抬升概率的软保底抽数阈值（例如 90 抽硬保底时第 74 抽开始软保底）。</param>
    /// <param name="hardPityCount">必定命中的硬保底抽数阈值（例如 90）。</param>
    /// <returns>本次抽取的实际命中率（<c>[0.0, 1.0]</c>）。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ComputeRate(int attemptsSinceLastHit, double baseRate, int softPityStart, int hardPityCount)
    {
        baseRate = Math.Clamp(baseRate, 0.0, 1.0);
        if (hardPityCount > 0 && attemptsSinceLastHit >= hardPityCount)
        {
            return 1.0;
        }

        if (softPityStart > 0 && hardPityCount > softPityStart && attemptsSinceLastHit >= softPityStart)
        {
            var stepCount = hardPityCount - softPityStart + 1;
            var currentStep = attemptsSinceLastHit - softPityStart + 1;
            var rate = baseRate + (1.0 - baseRate) * currentStep / stepCount;
            return Math.Clamp(rate, 0.0, 1.0);
        }

        return baseRate;
    }
}
