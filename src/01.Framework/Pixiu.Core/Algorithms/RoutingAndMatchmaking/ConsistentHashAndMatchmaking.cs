using System.Runtime.CompilerServices;
using System.Text;

namespace Pixiu.Algorithms.RoutingAndMatchmaking;

/// <summary>
/// 带虚拟节点的高性能 64 位一致性哈希环（Deterministic Cross-Process Hash，零反射、100% NativeAOT）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>使用跨进程/跨机器完全确定的 64 位 FNV-1a + SplitMix64 混合散列，避免 <see cref="string.GetHashCode()"/> 进程级随机化导致的路由漂移。</item>
///   <item>支持为不同算力节点配置权重（动态倍增虚拟节点数）与无重复多副本节点查询（<see cref="GetDistinctNodes"/>）。</item>
///   <item>节点扩缩容时仅影响约 <c>1/N</c> 的键迁移，适用于跨服分片、聊天频道路由、场景网关映射与缓存集群选路。</item>
/// </list>
/// </remarks>
/// <typeparam name="TNode">环上挂载的节点对象类型（如节点 ID、连接代理或端点元数据）。</typeparam>
public sealed class ConsistentHashRing<TNode> where TNode : notnull
{
    private readonly record struct RingEntry(ulong Hash, string NodeKey, TNode Node);

    private readonly int _virtualNodesPerUnitWeight;
    private readonly Dictionary<string, (TNode Node, int Weight)> _nodes = new(StringComparer.Ordinal);
    private RingEntry[] _ring = [];

    /// <summary>当前环上的物理节点数量。</summary>
    public int NodeCount => _nodes.Count;

    /// <summary>当前环上的虚拟节点槽位总数。</summary>
    public int VirtualSlotCount => _ring.Length;

    /// <summary>
    /// 初始化一致性哈希环。
    /// </summary>
    /// <param name="virtualNodesPerUnitWeight">每单位权重对应的虚拟节点数量（默认 150，可在负载均衡与内存之间取得最佳平衡）。</param>
    public ConsistentHashRing(int virtualNodesPerUnitWeight = 150)
    {
        if (virtualNodesPerUnitWeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(virtualNodesPerUnitWeight), "Virtual nodes count must be > 0.");
        }

        _virtualNodesPerUnitWeight = virtualNodesPerUnitWeight;
    }

    /// <summary>
    /// 添加或更新一个物理节点并重建排序哈希环。
    /// </summary>
    /// <param name="nodeKey">节点稳定唯一标识（如 <c>"gw-01"</c>、<c>"silo-10.0.1.5:11111"</c>）。</param>
    /// <param name="node">节点负载对象。</param>
    /// <param name="weight">节点相对权重（默认 1，权重为 2 时分配双倍虚拟槽位）。</param>
    public void AddNode(string nodeKey, TNode node, int weight = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeKey);
        if (weight <= 0) throw new ArgumentOutOfRangeException(nameof(weight), "Weight must be > 0.");

        _nodes[nodeKey] = (node, weight);
        RebuildRing();
    }

    /// <summary>
    /// 移除指定物理节点并重建排序哈希环。
    /// </summary>
    public bool RemoveNode(string nodeKey)
    {
        if (!_nodes.Remove(nodeKey)) return false;
        RebuildRing();
        return true;
    }

    /// <summary>
    /// 根据字符串业务键（如角色 ID、公会名、房间号）在 <c>O(log V)</c> 时间内路由到主目标节点（零堆分配）。
    /// </summary>
    public bool TryGetNode(ReadOnlySpan<char> key, out TNode node) =>
        TryGetNodeByHash(ComputeHash64(key), out node);

    /// <summary>
    /// 根据 64 位整数业务键（如雪花 RoleId / SceneId）在 <c>O(log V)</c> 时间内路由到主目标节点（零堆分配）。
    /// </summary>
    public bool TryGetNode(long key, out TNode node) =>
        TryGetNodeByHash(Mix64((ulong)key), out node);

    /// <summary>
    /// 按顺时针方向为指定键选取最多 <c>destination.Length</c> 个**互不重复的物理节点**（常用于多副本容灾或备选节点路由）。
    /// </summary>
    /// <param name="key">路由键。</param>
    /// <param name="destination">接收不重复物理节点的目标切片。</param>
    /// <returns>实际写入的物理节点数量（不超过 <see cref="NodeCount"/>）。</returns>
    public int GetDistinctNodes(ReadOnlySpan<char> key, Span<TNode> destination)
    {
        var ring = _ring;
        if (ring.Length == 0 || destination.IsEmpty) return 0;

        var maxTarget = Math.Min(destination.Length, _nodes.Count);
        var startIdx = FindSlotIndex(ring, ComputeHash64(key));
        var written = 0;

        // 对小副本数（通常 2~5）直接线性查重，避免 HashSet 开销
        HashSet<string>? overflowSeen = maxTarget > 16 ? new HashSet<string>(maxTarget, StringComparer.Ordinal) : null;
        string[]? smallSeenKeys = maxTarget <= 16 ? new string[maxTarget] : null;

        for (var step = 0; step < ring.Length && written < maxTarget; step++)
        {
            var entry = ring[(startIdx + step) % ring.Length];
            if (overflowSeen is not null)
            {
                if (!overflowSeen.Add(entry.NodeKey)) continue;
            }
            else
            {
                var dup = false;
                for (var j = 0; j < written; j++)
                {
                    if (string.Equals(smallSeenKeys![j], entry.NodeKey, StringComparison.Ordinal))
                    {
                        dup = true;
                        break;
                    }
                }
                if (dup) continue;
                smallSeenKeys![written] = entry.NodeKey;
            }

            destination[written++] = entry.Node;
        }

        return written;
    }

    /// <summary>
    /// 计算跨平台、跨进程 100% 确定性的 64 位字符串散列值（UTF-16 字符 FNV-1a + SplitMix64 终混）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeHash64(ReadOnlySpan<char> text)
    {
        var hash = 14695981039346656037UL;
        for (var i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 1099511628211UL;
        }
        return Mix64(hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private bool TryGetNodeByHash(ulong hash, out TNode node)
    {
        var ring = _ring;
        if (ring.Length == 0)
        {
            node = default!;
            return false;
        }

        node = ring[FindSlotIndex(ring, hash)].Node;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindSlotIndex(RingEntry[] ring, ulong hash)
    {
        var lo = 0;
        var hi = ring.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (ring[mid].Hash < hash)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lo < ring.Length ? lo : 0;
    }

    private void RebuildRing()
    {
        long totalSlots = 0;
        foreach (var (_, (_, weight)) in _nodes)
        {
            totalSlots += (long)weight * _virtualNodesPerUnitWeight;
        }

        if (totalSlots == 0)
        {
            _ring = [];
            return;
        }

        if (totalSlots > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(_nodes),
                $"Total virtual node slots ({totalSlots}) exceed int.MaxValue; reduce node weight or virtualNodesPerUnitWeight.");
        }

        var list = new RingEntry[(int)totalSlots];
        var idx = 0;
        var sb = new StringBuilder(64);

        foreach (var (key, (node, weight)) in _nodes)
        {
            var vCount = (int)((long)weight * _virtualNodesPerUnitWeight);
            for (var v = 0; v < vCount; v++)
            {
                sb.Clear();
                sb.Append(key).Append('#').Append(v);
                var h = ComputeHash64(sb.ToString());
                list[idx++] = new RingEntry(h, key, node);
            }
        }

        Array.Sort(list, static (a, b) => a.Hash.CompareTo(b.Hash));
        _ring = list;
    }
}

/// <summary>
/// 经典 Elo 天梯积分计算原语（零状态、零分配，适用于 1v1 竞技场、天梯排位与公会战评分）。
/// </summary>
public static class EloRating
{
    /// <summary>
    /// 计算 A 相对 B 的理论胜率期望值（<c>0.0 ~ 1.0</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ExpectedScore(double ratingA, double ratingB) =>
        1.0 / (1.0 + Math.Pow(10.0, (ratingB - ratingA) / 400.0));

    /// <summary>
    /// 计算单场对局后 A 的积分变动值（<paramref name="actualScoreA"/>：胜=1.0、平=0.5、负=0.0）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CalculateDelta(double ratingA, double ratingB, double actualScoreA, double kFactor = 32.0) =>
        kFactor * (actualScoreA - ExpectedScore(ratingA, ratingB));

    /// <summary>
    /// 同步计算双方对局后的新积分，并支持下限保底（如防止掉分低于 0 或 100）。
    /// </summary>
    public static (double NewRatingA, double NewRatingB) UpdatePair(
        double ratingA,
        double ratingB,
        double actualScoreA,
        double kFactorA = 32.0,
        double kFactorB = 32.0,
        double floorRating = 0.0)
    {
        var expA = ExpectedScore(ratingA, ratingB);
        var newA = Math.Max(floorRating, ratingA + kFactorA * (actualScoreA - expA));
        var newB = Math.Max(floorRating, ratingB + kFactorB * ((1.0 - actualScoreA) - (1.0 - expA)));
        return (newA, newB);
    }
}

/// <summary>
/// Glicko-2 单场对手结算输入记录。
/// </summary>
/// <param name="OpponentRating">对手当前评分（标准量纲，默认初值 1500）。</param>
/// <param name="OpponentRd">对手当前评分偏差 RD（标准量纲，默认初值 350）。</param>
/// <param name="Score">己方实际赛果（胜=1.0、平=0.5、负=0.0）。</param>
public readonly record struct Glicko2MatchResult(double OpponentRating, double OpponentRd, double Score);

/// <summary>
/// 标准 Glicko-2 竞技天梯评分算法结构体（含评分 <see cref="Rating"/>、不确定度偏差 <see cref="Rd"/> 与水平波动率 <see cref="Volatility"/>）。
/// </summary>
/// <remarks>
/// 相比传统 Elo 能显著加速新号定级（大 RD 收敛快）、准确识别“久未登录回归玩家”（不活跃期 RD 扩张）
/// 与“连胜炸鱼/实力突变”（波动率自适应放大），是现代 MOBA/FPS/TCG 排位系统工业标准。
/// </remarks>
public readonly record struct Glicko2Rating(double Rating, double Rd, double Volatility)
{
    private const double Scale = 173.7178;

    /// <summary>标准 Glicko-2 新玩家初始评分（Rating=1500, RD=350, Volatility=0.06）。</summary>
    public static Glicko2Rating DefaultNewPlayer => new(1500.0, 350.0, 0.06);

    /// <summary>
    /// 根据一个评分周期内完成的一批对局记录，按完整 Mark Glickman Glicko-2 规范计算更新后的评分状态。
    /// 若本周期无对局（<paramref name="matches"/> 为空），自动执行不活跃周期 RD 膨胀。
    /// </summary>
    /// <param name="matches">本评分周期内的所有对局记录切片。</param>
    /// <param name="tau">系统波动率约束常数 <c>τ</c>（通常取 <c>0.3 ~ 1.2</c>，默认 <c>0.5</c>）。</param>
    /// <param name="maxRd">RD 上限（通常不超过初始值 350）。</param>
    /// <returns>更新后的不可变 <see cref="Glicko2Rating"/> 快照。</returns>
    public Glicko2Rating Update(ReadOnlySpan<Glicko2MatchResult> matches, double tau = 0.5, double maxRd = 350.0)
    {
        var mu = (Rating - 1500.0) / Scale;
        var phi = Rd / Scale;
        var sigma = Volatility;

        if (matches.IsEmpty)
        {
            // 不活跃周期：仅扩张不确定度 RD，不改变 Rating 与 Volatility
            var phiStar = Math.Sqrt(phi * phi + sigma * sigma);
            return new Glicko2Rating(Rating, Math.Min(maxRd, phiStar * Scale), sigma);
        }

        // Step 3 & 4: 计算估计方差 v 与改进量 delta
        var vInv = 0.0;
        var deltaSum = 0.0;

        for (var i = 0; i < matches.Length; i++)
        {
            var m = matches[i];
            var muJ = (m.OpponentRating - 1500.0) / Scale;
            var phiJ = m.OpponentRd / Scale;
            var gJ = G(phiJ);
            var eJ = E(mu, muJ, gJ);

            vInv += gJ * gJ * eJ * (1.0 - eJ);
            deltaSum += gJ * (m.Score - eJ);
        }

        var v = 1.0 / vInv;
        var delta = v * deltaSum;

        // Step 5: 使用 Illinois 迭代法求解新波动率 sigma'
        var a = Math.Log(sigma * sigma);
        var tauSq = tau * tau;
        var phiSq = phi * phi;
        var deltaSq = delta * delta;

        double F(double x)
        {
            var ex = Math.Exp(x);
            var num = ex * (deltaSq - phiSq - v - ex);
            var den = 2.0 * Math.Pow(phiSq + v + ex, 2.0);
            return (num / den) - ((x - a) / tauSq);
        }

        var A = a;
        double B;
        if (deltaSq > phiSq + v)
        {
            B = Math.Log(deltaSq - phiSq - v);
        }
        else
        {
            var k = 1;
            while (F(a - k * tau) < 0.0)
            {
                k++;
            }
            B = a - k * tau;
        }

        var fA = F(A);
        var fB = F(B);
        const double epsilon = 1e-6;

        for (var iter = 0; iter < 100 && Math.Abs(B - A) > epsilon; iter++)
        {
            var C = A + (A - B) * fA / (fB - fA);
            var fC = F(C);

            if (fC * fB <= 0.0)
            {
                A = B;
                fA = fB;
            }
            else
            {
                fA *= 0.5;
            }

            B = C;
            fB = fC;
        }

        var sigmaPrime = Math.Exp(A * 0.5);

        // Step 6 & 7: 更新新偏差 phi' 与新评分 mu'
        var phiPre = Math.Sqrt(phiSq + sigmaPrime * sigmaPrime);
        var phiPrime = 1.0 / Math.Sqrt((1.0 / (phiPre * phiPre)) + vInv);
        var muPrime = mu + phiPrime * phiPrime * deltaSum;

        return new Glicko2Rating(
            Rating: muPrime * Scale + 1500.0,
            Rd: Math.Min(maxRd, phiPrime * Scale),
            Volatility: sigmaPrime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double G(double phi) => 1.0 / Math.Sqrt(1.0 + 3.0 * phi * phi / (Math.PI * Math.PI));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double E(double mu, double muJ, double gJ) => 1.0 / (1.0 + Math.Exp(-gJ * (mu - muJ)));
}

/// <summary>
/// 动态扩圈匹配池的配置参数。
/// </summary>
public sealed class MatchmakerOptions
{
    /// <summary>每支队伍的玩家人数（1 表示 1v1，3 表示 3v3，5 表示 5v5）。</summary>
    public int TeamSize { get; init; } = 1;

    /// <summary>刚入队时的初始允许分差容忍度（默认 50 分）。</summary>
    public double BaseTolerance { get; init; } = 50.0;

    /// <summary>每多等待 1 秒自动向外扩展的容忍分差增量（默认 15 分/秒）。</summary>
    public double ExpandPerSecond { get; init; } = 15.0;

    /// <summary>最大分差容忍上限（默认 500 分，防止极端悬殊对局）。</summary>
    public double MaxTolerance { get; init; } = 500.0;
}

/// <summary>
/// 匹配成功产出的对局分组结果（包含红蓝两队成员及双方平均分差）。
/// </summary>
/// <typeparam name="TPlayerId">玩家唯一标识类型。</typeparam>
/// <param name="TeamA">A 队成员主键数组。</param>
/// <param name="TeamB">B 队成员主键数组。</param>
/// <param name="TeamAAvgRating">A 队平均分。</param>
/// <param name="TeamBAvgRating">B 队平均分。</param>
public sealed record MatchFoundResult<TPlayerId>(
    TPlayerId[] TeamA,
    TPlayerId[] TeamB,
    double TeamAAvgRating,
    double TeamBAvgRating);

/// <summary>
/// 基于“分数排序滑窗 + 等待时长线性扩圈 + 蛇形分队平衡”的高性能实时竞技匹配引擎。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>支持 1v1 与任意 NvN（如 3v3、5v5）匹配：先按匹配分排序，寻找连续 <c>2 * TeamSize</c> 名玩家构成的最小分差窗口，
///   仅当窗口内所有成员对边界分差均满足自身当前等待时间对应的扩圈阈值时成局。</item>
///   <item>多人生局时采用蛇形分队（Snake Draft：<c>[0,3,4,7...]</c> vs <c>[1,2,5,6...]</c>），自动最小化红蓝两队实力差距。</item>
///   <item>由服务端匹配定时 Tick（如每 500ms~1000ms）调用 <see cref="TickMatch"/> 批量撮合。</item>
/// </list>
/// </remarks>
/// <typeparam name="TPlayerId">玩家唯一标识类型。</typeparam>
public sealed class ExpandingMatchmaker<TPlayerId> where TPlayerId : notnull
{
    private readonly record struct Ticket(TPlayerId PlayerId, double Rating, long EnqueueTimeMs);

    private readonly MatchmakerOptions _options;
    private readonly Dictionary<TPlayerId, Ticket> _tickets = new();
    private readonly List<Ticket> _scratch = new(256);

    /// <summary>当前正在排队等待匹配的玩家数量。</summary>
    public int QueuedCount => _tickets.Count;

    /// <summary>
    /// 初始化动态扩圈匹配池。
    /// </summary>
    public ExpandingMatchmaker(MatchmakerOptions? options = null)
    {
        _options = options ?? new MatchmakerOptions();
        if (_options.TeamSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TeamSize must be >= 1.");
        }
    }

    /// <summary>
    /// 将玩家加入匹配队列；若玩家已在队列中则更新其评分与入队时间。
    /// </summary>
    public bool Enqueue(TPlayerId playerId, double rating, long nowMs)
    {
        var added = !_tickets.ContainsKey(playerId);
        _tickets[playerId] = new Ticket(playerId, rating, nowMs);
        return added;
    }

    /// <summary>
    /// 将玩家移出匹配队列（取消匹配或掉线清理）。
    /// </summary>
    public bool Cancel(TPlayerId playerId) => _tickets.Remove(playerId);

    /// <summary>
    /// 计算指定等待时长对应的当前分差容忍阈值。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetCurrentTolerance(long waitMs)
    {
        var waitSec = Math.Max(0.0, waitMs / 1000.0);
        return Math.Min(_options.MaxTolerance, _options.BaseTolerance + waitSec * _options.ExpandPerSecond);
    }

    /// <summary>
    /// 执行一轮批量撮合，将本轮成功匹配的对局追加到 <paramref name="results"/> 并从队列中原子移除已成局玩家。
    /// </summary>
    /// <param name="nowMs">当前 Unix 毫秒时间戳。</param>
    /// <param name="results">用于接收本轮成局结果的列表。</param>
    /// <returns>本轮成功撮合的对局场数。</returns>
    public int TickMatch(long nowMs, List<MatchFoundResult<TPlayerId>> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        var matchSize = _options.TeamSize * 2;
        if (_tickets.Count < matchSize) return 0;

        _scratch.Clear();
        foreach (var ticket in _tickets.Values)
        {
            _scratch.Add(ticket);
        }

        // 按天梯分升序排序，使实力相近的玩家在滑窗内自然相邻
        _scratch.Sort(static (a, b) =>
        {
            var cmp = a.Rating.CompareTo(b.Rating);
            return cmp != 0 ? cmp : a.EnqueueTimeMs.CompareTo(b.EnqueueTimeMs);
        });

        var matchedCount = 0;
        var i = 0;
        while (i + matchSize <= _scratch.Count)
        {
            var low = _scratch[i];
            var high = _scratch[i + matchSize - 1];
            var spread = high.Rating - low.Rating;

            // 校验窗口内每位玩家是否都接受当前跨度（以窗口中容忍度最严格者为准）
            var canMatch = true;
            for (var k = 0; k < matchSize; k++)
            {
                var t = _scratch[i + k];
                if (spread > GetCurrentTolerance(nowMs - t.EnqueueTimeMs))
                {
                    canMatch = false;
                    break;
                }
            }

            if (canMatch)
            {
                var teamSize = _options.TeamSize;
                var teamA = new TPlayerId[teamSize];
                var teamB = new TPlayerId[teamSize];
                double sumA = 0, sumB = 0;
                int idxA = 0, idxB = 0;

                // 蛇形分队（0->A, 1->B, 2->B, 3->A, 4->A, 5->B ...）最小化两队总分差
                for (var k = 0; k < matchSize; k++)
                {
                    var t = _scratch[i + k];
                    _tickets.Remove(t.PlayerId);

                    var toA = (k % 4) is 0 or 3;
                    if (toA)
                    {
                        teamA[idxA++] = t.PlayerId;
                        sumA += t.Rating;
                    }
                    else
                    {
                        teamB[idxB++] = t.PlayerId;
                        sumB += t.Rating;
                    }
                }

                results.Add(new MatchFoundResult<TPlayerId>(
                    teamA,
                    teamB,
                    sumA / teamSize,
                    sumB / teamSize));

                matchedCount++;
                i += matchSize;
            }
            else
            {
                i++;
            }
        }

        return matchedCount;
    }
}
