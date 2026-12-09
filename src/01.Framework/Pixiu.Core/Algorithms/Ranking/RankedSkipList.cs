using Pixiu.Algorithms.Random;

namespace Pixiu.Algorithms.Ranking;

/// <summary>
/// 实时排行榜条目只读快照。
/// </summary>
/// <typeparam name="TKey">上榜对象主键类型（如 RoleId、GuildId）。</typeparam>
/// <typeparam name="TScore">排行分值类型（如战力、积分、通关耗时）。</typeparam>
/// <param name="Key">上榜对象主键。</param>
/// <param name="Score">当前分值。</param>
/// <param name="TieBreaker">同分决胜键（默认数值越小越靠前，通常填入达成该分数的 Unix 毫秒时间戳实现“同分先达者居前”）。</param>
/// <param name="Rank">当前 1-based 精确排名（第 1 名为 1）。</param>
public readonly record struct LeaderboardEntry<TKey, TScore>(
    TKey Key,
    TScore Score,
    long TieBreaker,
    int Rank);

/// <summary>
/// 高性能内存实时排行榜引擎（类 Redis ZSET 的带跨度计数跳表 + 哈希表双索引实现）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>解决 .NET 原生 <see cref="SortedSet{T}"/> 查排名与按名次分页退化为 <c>O(N)</c> 的痛点。</item>
///   <item>所有核心操作均保证严格对数复杂度：插入/更新/删除 <c>O(log N)</c>、查任意玩家精确排名 <c>O(log N)</c>、
///   按名次范围切片与查询前后 K 名邻居 <c>O(log N + K)</c>。</item>
///   <item>原生支持多维排序：默认按 <typeparamref name="TScore"/> 降序排列，同分时按 <c>TieBreaker</c> 升序（先达成者排名靠前）；
///   也支持竞速/竞时榜所需的分值升序模式（<c>scoreDescending: false</c>）。</item>
///   <item>非线程安全设计（遵循单 Actor/Grain 或分片锁持有模式，避免内部隐式锁开销）。</item>
/// </list>
/// </remarks>
/// <typeparam name="TKey">上榜对象唯一主键类型。</typeparam>
/// <typeparam name="TScore">可比较的分值类型。</typeparam>
public sealed class RankedSkipList<TKey, TScore>
    where TKey : notnull
    where TScore : IComparable<TScore>
{
    private const int MaxLevel = 32;
    private const double LevelProbability = 0.25;

    private sealed class Node
    {
        public readonly TKey Key;
        public TScore Score;
        public long TieBreaker;
        public readonly Node?[] Forward;
        public readonly int[] Span;

        public Node(TKey key, TScore score, long tieBreaker, int level)
        {
            Key = key;
            Score = score;
            TieBreaker = tieBreaker;
            Forward = new Node?[level];
            Span = new int[level];
        }
    }

    private readonly Node _head;
    private readonly Dictionary<TKey, Node> _index;
    private readonly IComparer<TKey> _keyComparer;
    private readonly bool _scoreDescending;
    private readonly Node[] _updateBuf = new Node[MaxLevel];
    private readonly int[] _rankBuf = new int[MaxLevel];
    private Xoshiro256Rng _rng;
    private int _level = 1;
    private int _count;

    /// <summary>当前排行榜内的总上榜人数。</summary>
    public int Count => _count;

    /// <summary>
    /// 初始化高性能跳表排行榜实例。
    /// </summary>
    /// <param name="scoreDescending">为 <see langword="true"/> 时分数越高排名越前（战力/积分榜）；为 <see langword="false"/> 时分数越低排名越前（竞速/耗时榜）。</param>
    /// <param name="initialCapacity">哈希索引初始容量。</param>
    /// <param name="keyComparer">同分且同时间戳时的最终确定性主键比较器（默认 <see cref="Comparer{T}.Default"/>）。</param>
    /// <param name="rngSeed">内部跳表层高随机种子。</param>
    public RankedSkipList(
        bool scoreDescending = true,
        int initialCapacity = 1024,
        IComparer<TKey>? keyComparer = null,
        ulong rngSeed = 0x517CC1B727220A95UL)
    {
        _scoreDescending = scoreDescending;
        _keyComparer = keyComparer ?? Comparer<TKey>.Default;
        _index = new Dictionary<TKey, Node>(Math.Max(16, initialCapacity));
        _head = new Node(default!, default!, 0, MaxLevel);
        _rng = new Xoshiro256Rng(rngSeed);
    }

    /// <summary>
    /// 插入或更新指定对象的分数与同分决胜时间戳（<c>O(log N)</c>）。
    /// </summary>
    /// <param name="key">对象主键。</param>
    /// <param name="score">最新分值。</param>
    /// <param name="tieBreaker">同分决胜键（越小越靠前，通常为达成时间戳）。</param>
    /// <returns>若为首次上榜返回 <see langword="true"/>；若为已有条目更新分数返回 <see langword="false"/>。</returns>
    public bool Upsert(TKey key, TScore score, long tieBreaker = 0)
    {
        if (_index.TryGetValue(key, out var existing))
        {
            if (existing.Score.CompareTo(score) == 0 && existing.TieBreaker == tieBreaker)
            {
                return false;
            }

            DeleteNodeInternal(existing);
            InsertNodeInternal(key, score, tieBreaker);
            return false;
        }

        InsertNodeInternal(key, score, tieBreaker);
        return true;
    }

    /// <summary>
    /// 从排行榜中移除指定主键（<c>O(log N)</c>）。
    /// </summary>
    public bool Remove(TKey key)
    {
        if (!_index.TryGetValue(key, out var existing))
        {
            return false;
        }

        DeleteNodeInternal(existing);
        _index.Remove(key);
        return true;
    }

    /// <summary>
    /// 查询指定主键是否在榜及其当前分数快照（<c>O(1)</c>）。
    /// </summary>
    public bool TryGetScore(TKey key, out TScore score, out long tieBreaker)
    {
        if (_index.TryGetValue(key, out var node))
        {
            score = node.Score;
            tieBreaker = node.TieBreaker;
            return true;
        }

        score = default!;
        tieBreaker = 0;
        return false;
    }

    /// <summary>
    /// 查询指定主键的 1-based 精确排名（第 1 名返回 1，未上榜返回 -1；复杂度 <c>O(log N)</c>）。
    /// </summary>
    public int GetRank(TKey key)
    {
        if (!_index.TryGetValue(key, out var target))
        {
            return -1;
        }

        var rank = 0;
        var curr = _head;
        for (var i = _level - 1; i >= 0; i--)
        {
            while (curr.Forward[i] is { } next &&
                   CompareOrder(next.Score, next.TieBreaker, next.Key, target.Score, target.TieBreaker, target.Key) <= 0)
            {
                rank += curr.Span[i];
                curr = next;
            }

            if (ReferenceEquals(curr, target))
            {
                return rank;
            }
        }

        return -1;
    }

    /// <summary>
    /// 按 1-based 名次精确获取第 <paramref name="rank1Based"/> 名条目（<c>O(log N)</c>）。
    /// </summary>
    public bool TryGetByRank(int rank1Based, out LeaderboardEntry<TKey, TScore> entry)
    {
        if (rank1Based < 1 || rank1Based > _count)
        {
            entry = default;
            return false;
        }

        var node = FindNodeByRank(rank1Based);
        if (node is null)
        {
            entry = default;
            return false;
        }

        entry = new LeaderboardEntry<TKey, TScore>(node.Key, node.Score, node.TieBreaker, rank1Based);
        return true;
    }

    /// <summary>
    /// 按名次区间零分配批量拉取排行榜切片（<c>O(log N + count)</c>），常用于排行榜分页展示。
    /// </summary>
    /// <param name="startRank1Based">起始 1-based 名次（例如 1 表示 Top 榜单首页）。</param>
    /// <param name="destination">接收结果的目标切片。</param>
    /// <returns>实际写入的条目数。</returns>
    public int GetRange(int startRank1Based, Span<LeaderboardEntry<TKey, TScore>> destination)
    {
        if (destination.IsEmpty || _count == 0 || startRank1Based > _count)
        {
            return 0;
        }

        var start = Math.Max(1, startRank1Based);
        var node = FindNodeByRank(start);
        var written = 0;
        var rank = start;

        while (node is not null && written < destination.Length)
        {
            destination[written++] = new LeaderboardEntry<TKey, TScore>(node.Key, node.Score, node.TieBreaker, rank++);
            node = node.Forward[0];
        }

        return written;
    }

    /// <summary>
    /// 查询指定玩家前后各 <paramref name="radius"/> 名的邻居榜单（含玩家本人，零分配写入目标切片，<c>O(log N + radius)</c>）。
    /// </summary>
    /// <param name="key">中心玩家主键。</param>
    /// <param name="radius">前后扩展名次半径（例如 5 表示最多返回 11 人）。</param>
    /// <param name="destination">接收结果的目标切片。</param>
    /// <returns>实际写入的条目数；若该玩家未上榜返回 0。</returns>
    public int GetAround(TKey key, int radius, Span<LeaderboardEntry<TKey, TScore>> destination)
    {
        var rank = GetRank(key);
        if (rank < 1 || destination.IsEmpty)
        {
            return 0;
        }

        var r = Math.Max(0, radius);
        var startRank = Math.Max(1, rank - r);
        var maxCount = Math.Min(destination.Length, rank + r - startRank + 1);
        return GetRange(startRank, destination[..maxCount]);
    }

    /// <summary>
    /// 清空整个排行榜并重置索引。
    /// </summary>
    public void Clear()
    {
        _index.Clear();
        Array.Clear(_head.Forward);
        Array.Clear(_head.Span);
        _level = 1;
        _count = 0;
    }

    private void InsertNodeInternal(TKey key, TScore score, long tieBreaker)
    {
        var curr = _head;
        for (var i = _level - 1; i >= 0; i--)
        {
            _rankBuf[i] = i == _level - 1 ? 0 : _rankBuf[i + 1];
            while (curr.Forward[i] is { } next &&
                   CompareOrder(next.Score, next.TieBreaker, next.Key, score, tieBreaker, key) < 0)
            {
                _rankBuf[i] += curr.Span[i];
                curr = next;
            }
            _updateBuf[i] = curr;
        }

        var lvl = RandomLevel();
        if (lvl > _level)
        {
            for (var i = _level; i < lvl; i++)
            {
                _rankBuf[i] = 0;
                _updateBuf[i] = _head;
                _updateBuf[i].Span[i] = _count;
            }
            _level = lvl;
        }

        var newNode = new Node(key, score, tieBreaker, lvl);
        for (var i = 0; i < lvl; i++)
        {
            newNode.Forward[i] = _updateBuf[i].Forward[i];
            _updateBuf[i].Forward[i] = newNode;

            // 维护跨度计数：新节点承接原跨度减去本层前进的距离
            newNode.Span[i] = _updateBuf[i].Span[i] - (_rankBuf[0] - _rankBuf[i]);
            _updateBuf[i].Span[i] = (_rankBuf[0] - _rankBuf[i]) + 1;
        }

        // 未被新节点触及的高层跨度全部加 1
        for (var i = lvl; i < _level; i++)
        {
            _updateBuf[i].Span[i]++;
        }

        _index[key] = newNode;
        _count++;
    }

    private void DeleteNodeInternal(Node target)
    {
        var curr = _head;
        for (var i = _level - 1; i >= 0; i--)
        {
            while (curr.Forward[i] is { } next &&
                   CompareOrder(next.Score, next.TieBreaker, next.Key, target.Score, target.TieBreaker, target.Key) < 0)
            {
                curr = next;
            }
            _updateBuf[i] = curr;
        }

        for (var i = 0; i < _level; i++)
        {
            if (ReferenceEquals(_updateBuf[i].Forward[i], target))
            {
                _updateBuf[i].Span[i] += target.Span[i] - 1;
                _updateBuf[i].Forward[i] = target.Forward[i];
            }
            else
            {
                _updateBuf[i].Span[i]--;
            }
        }

        while (_level > 1 && _head.Forward[_level - 1] is null)
        {
            _level--;
        }

        _count--;
    }

    private Node? FindNodeByRank(int rank1Based)
    {
        var traversed = 0;
        var curr = _head;
        for (var i = _level - 1; i >= 0; i--)
        {
            while (curr.Forward[i] is not null && traversed + curr.Span[i] <= rank1Based)
            {
                traversed += curr.Span[i];
                curr = curr.Forward[i]!;
            }
            if (traversed == rank1Based)
            {
                return curr;
            }
        }
        return null;
    }

    private int CompareOrder(TScore scoreA, long tieA, TKey keyA, TScore scoreB, long tieB, TKey keyB)
    {
        var cmp = scoreA.CompareTo(scoreB);
        if (cmp != 0)
        {
            return _scoreDescending ? -cmp : cmp;
        }

        var tieCmp = tieA.CompareTo(tieB);
        if (tieCmp != 0)
        {
            return tieCmp;
        }

        return _keyComparer.Compare(keyA, keyB);
    }

    private int RandomLevel()
    {
        var lvl = 1;
        while (lvl < MaxLevel && _rng.NextDouble() < LevelProbability)
        {
            lvl++;
        }
        return lvl;
    }
}
