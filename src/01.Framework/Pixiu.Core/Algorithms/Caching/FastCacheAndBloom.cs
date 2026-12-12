using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Caching;

/// <summary>
/// 高性能并发分片 LRU + TTL 内存热缓存运行指标快照。
/// </summary>
public readonly record struct LruCacheMetrics(
    int Count,
    int Capacity,
    long Hits,
    long Misses,
    long Evictions,
    long Expirations)
{
    /// <summary>缓存命中率（0.0 ~ 1.0）。</summary>
    public double HitRate => (Hits + Misses) > 0 ? (double)Hits / (Hits + Misses) : 0.0;
}

/// <summary>
/// 分片并发、零节点对象分配（结构体侵入式双向链表）的高性能 LRU + TTL 热数据缓存（100% NativeAOT）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>按哈希将缓存均分到多个独立分片（默认 16 片），极大降低高并发下的锁竞争。</item>
///   <item>每个分片内部使用预分配结构体数组槽位模拟双向链表与空闲栈，读写与 LRU 淘汰严格 <c>O(1)</c> 且绝不产生 <c>LinkedListNode</c> 堆垃圾。</item>
///   <item>适用于玩家离线名片、公会基础信息、配置派生结果缓存与防数据库热点击穿。</item>
/// </list>
/// </remarks>
/// <typeparam name="TKey">缓存键类型。</typeparam>
/// <typeparam name="TValue">缓存值类型。</typeparam>
public sealed class FastLruCache<TKey, TValue> where TKey : notnull
{
    private struct Entry
    {
        public TKey Key;
        public TValue Value;
        public long ExpireAtTicks; // 0 表示永不过期
        public int Prev;
        public int Next;
        public bool Occupied;
    }

    private sealed class Stripe
    {
        private readonly object _lock = new();
        private readonly Dictionary<TKey, int> _map;
        private readonly Entry[] _entries;
        private readonly int[] _freeStack;
        private int _freeTop;
        private int _head = -1;
        private int _tail = -1;
        private int _count;

        public int Count { get { lock (_lock) return _count; } }
        public int Capacity => _entries.Length;

        public Stripe(int capacity, IEqualityComparer<TKey> comparer)
        {
            var cap = Math.Max(1, capacity);
            _map = new Dictionary<TKey, int>(cap, comparer);
            _entries = new Entry[cap];
            _freeStack = new int[cap];
            for (var i = 0; i < cap; i++) _freeStack[i] = cap - 1 - i;
            _freeTop = cap;
        }

        public bool TryGet(TKey key, long nowTicks, out TValue value, ref long hits, ref long misses, ref long expirations)
        {
            lock (_lock)
            {
                if (!_map.TryGetValue(key, out var idx))
                {
                    Interlocked.Increment(ref misses);
                    value = default!;
                    return false;
                }

                ref var e = ref _entries[idx];
                if (e.ExpireAtTicks != 0 && nowTicks >= e.ExpireAtTicks)
                {
                    RemoveSlotLocked(idx);
                    Interlocked.Increment(ref expirations);
                    Interlocked.Increment(ref misses);
                    value = default!;
                    return false;
                }

                MoveToHeadLocked(idx);
                value = e.Value;
                Interlocked.Increment(ref hits);
                return true;
            }
        }

        public void Set(TKey key, TValue value, long expireAtTicks, ref long evictions)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existingIdx))
                {
                    ref var e = ref _entries[existingIdx];
                    e.Value = value;
                    e.ExpireAtTicks = expireAtTicks;
                    MoveToHeadLocked(existingIdx);
                    return;
                }

                int slot;
                if (_freeTop > 0)
                {
                    slot = _freeStack[--_freeTop];
                }
                else
                {
                    // 淘汰最久未使用的队尾槽位
                    slot = _tail;
                    _map.Remove(_entries[slot].Key);
                    UnlinkLocked(slot);
                    _count--;
                    Interlocked.Increment(ref evictions);
                }

                ref var entry = ref _entries[slot];
                entry.Key = key;
                entry.Value = value;
                entry.ExpireAtTicks = expireAtTicks;
                entry.Occupied = true;
                entry.Prev = -1;
                entry.Next = -1;

                InsertAtHeadLocked(slot);
                _map[key] = slot;
                _count++;
            }
        }

        public bool Remove(TKey key)
        {
            lock (_lock)
            {
                if (!_map.TryGetValue(key, out var idx)) return false;
                RemoveSlotLocked(idx);
                return true;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                Array.Clear(_entries);
                for (var i = 0; i < _entries.Length; i++) _freeStack[i] = _entries.Length - 1 - i;
                _freeTop = _entries.Length;
                _head = -1;
                _tail = -1;
                _count = 0;
            }
        }

        private void RemoveSlotLocked(int idx)
        {
            ref var e = ref _entries[idx];
            _map.Remove(e.Key);
            UnlinkLocked(idx);
            e = default;
            _freeStack[_freeTop++] = idx;
            _count--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MoveToHeadLocked(int idx)
        {
            if (idx == _head) return;
            UnlinkLocked(idx);
            InsertAtHeadLocked(idx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InsertAtHeadLocked(int idx)
        {
            _entries[idx].Prev = -1;
            _entries[idx].Next = _head;
            if (_head >= 0) _entries[_head].Prev = idx;
            else _tail = idx;
            _head = idx;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UnlinkLocked(int idx)
        {
            var prev = _entries[idx].Prev;
            var next = _entries[idx].Next;
            if (prev >= 0) _entries[prev].Next = next;
            else _head = next;
            if (next >= 0) _entries[next].Prev = prev;
            else _tail = prev;
            _entries[idx].Prev = -1;
            _entries[idx].Next = -1;
        }
    }

    private readonly Stripe[] _stripes;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly long _defaultTtlTicks;
    private readonly Func<long> _tickProvider;

    private long _hits;
    private long _misses;
    private long _evictions;
    private long _expirations;

    /// <summary>缓存总容量上限。</summary>
    public int Capacity { get; }

    /// <summary>
    /// 初始化高性能分片 LRU + TTL 缓存。
    /// </summary>
    /// <param name="totalCapacity">缓存总条目容量。</param>
    /// <param name="defaultTtl">默认过期时长（为空或 &lt;= 0 表示永不过期）。</param>
    /// <param name="stripeCount">并发分片数（默认 16，自动钳制在 1..64）。</param>
    /// <param name="comparer">可选键比较器。</param>
    /// <param name="tickProvider">可选单调时钟源（默认 <see cref="Stopwatch.GetTimestamp"/>，单测可注入模拟过期）。</param>
    public FastLruCache(
        int totalCapacity,
        TimeSpan? defaultTtl = null,
        int stripeCount = 16,
        IEqualityComparer<TKey>? comparer = null,
        Func<long>? tickProvider = null)
    {
        if (totalCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(totalCapacity), "totalCapacity must be > 0.");

        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _tickProvider = tickProvider ?? Stopwatch.GetTimestamp;
        _defaultTtlTicks = defaultTtl is { Ticks: > 0 } ttl
            ? ToTtlTicks(ttl)
            : 0;

        var stripes = Math.Clamp(stripeCount, 1, Math.Min(64, totalCapacity));
        var perStripe = (totalCapacity + stripes - 1) / stripes;
        _stripes = new Stripe[stripes];
        for (var i = 0; i < stripes; i++)
        {
            _stripes[i] = new Stripe(perStripe, _comparer);
        }
        Capacity = perStripe * stripes;
    }

    /// <summary>尝试读取缓存值；命中时自动续期至 LRU 头部，若已过期则惰性清理并返回 <see langword="false"/>。</summary>
    public bool TryGet(TKey key, out TValue value)
    {
        var stripe = GetStripe(key);
        return stripe.TryGet(key, _tickProvider(), out value, ref _hits, ref _misses, ref _expirations);
    }

    /// <summary>写入或更新缓存条目，支持指定单条独立 TTL（为空时采用默认 TTL）。</summary>
    public void Set(TKey key, TValue value, TimeSpan? ttl = null)
    {
        var ttlTicks = ttl is { Ticks: > 0 } custom
            ? ToTtlTicks(custom)
            : _defaultTtlTicks;
        var nowTicks = _tickProvider();
        var expireAt = ttlTicks > 0
            ? (nowTicks > long.MaxValue - ttlTicks ? long.MaxValue : nowTicks + ttlTicks)
            : 0;
        GetStripe(key).Set(key, value, expireAt, ref _evictions);
    }

    private static long ToTtlTicks(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero) return 0;
        var seconds = ttl.TotalSeconds;
        if (seconds >= (long.MaxValue / (double)Stopwatch.Frequency) / 2)
        {
            return long.MaxValue / 4;
        }

        var ticks = (long)(seconds * Stopwatch.Frequency);
        return ticks > 0 ? ticks : 1;
    }

    /// <summary>主动使指定缓存键失效。</summary>
    public bool Remove(TKey key) => GetStripe(key).Remove(key);

    /// <summary>清空全部缓存分片。</summary>
    public void Clear()
    {
        for (var i = 0; i < _stripes.Length; i++) _stripes[i].Clear();
    }

    /// <summary>获取当前缓存占用量与命中/淘汰/过期指标快照。</summary>
    public LruCacheMetrics Snapshot()
    {
        var count = 0;
        for (var i = 0; i < _stripes.Length; i++) count += _stripes[i].Count;
        return new LruCacheMetrics(
            count,
            Capacity,
            Volatile.Read(ref _hits),
            Volatile.Read(ref _misses),
            Volatile.Read(ref _evictions),
            Volatile.Read(ref _expirations));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Stripe GetStripe(TKey key)
    {
        var hash = (uint)_comparer.GetHashCode(key);
        return _stripes[hash % (uint)_stripes.Length];
    }
}

/// <summary>
/// 零 GC、跨进程确定性的高性能布隆过滤器（Kirchner-Mitzenmacher 双重 64 位散列加速，100% NativeAOT）。
/// </summary>
/// <remarks>
/// 常用于角色起名秒级判重（百万已用名仅占约 1.8 MB 内存，99.9% 拦截在内存零查数据库）、
/// 防恶意查不存在的角色 ID 击穿数据库以及黑名单快速过滤；支持位数组快照导出/恢复与跨服并集合并。
/// </remarks>
public sealed class BloomFilter
{
    private readonly ulong[] _bits;
    private readonly long _bitCount;
    private readonly int _hashCount;
    private long _approximateAdded;

    /// <summary>布隆过滤器总位数。</summary>
    public long BitCount => _bitCount;

    /// <summary>每个键计算并置位的哈希次数 <c>k</c>。</summary>
    public int HashCount => _hashCount;

    /// <summary>底层位数组占用内存字节数。</summary>
    public long MemoryBytes => (long)_bits.Length * sizeof(ulong);

    /// <summary>已调用添加方法的累计次数。</summary>
    public long ApproximateAddedCount => Volatile.Read(ref _approximateAdded);

    private BloomFilter(ulong[] bits, long bitCount, int hashCount)
    {
        _bits = bits;
        _bitCount = bitCount;
        _hashCount = hashCount;
    }

    /// <summary>
    /// 根据预期元素规模 <paramref name="expectedItems"/> 与目标误判率 <paramref name="falsePositiveRate"/>（如 0.001 = 0.1%）
    /// 按信息论最优公式自动计算位宽与哈希次数并构建布隆过滤器。
    /// </summary>
    public static BloomFilter CreateForCapacity(long expectedItems, double falsePositiveRate = 0.001)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedItems);
        if (falsePositiveRate is <= 0.0 or >= 1.0) throw new ArgumentOutOfRangeException(nameof(falsePositiveRate));

        var ln2 = Math.Log(2.0);
        var m = (long)Math.Ceiling(-(expectedItems * Math.Log(falsePositiveRate)) / (ln2 * ln2));
        m = Math.Max(64, m);
        var k = Math.Clamp((int)Math.Round((m / (double)expectedItems) * ln2), 1, 30);
        var words = (int)((m + 63) / 64);
        return new BloomFilter(new ulong[words], (long)words * 64, k);
    }

    /// <summary>从已持久化的位数组快照还原布隆过滤器。</summary>
    public static BloomFilter FromBitArray(ReadOnlySpan<ulong> bitWords, int hashCount)
    {
        if (bitWords.IsEmpty) throw new ArgumentException("Bit array cannot be empty.", nameof(bitWords));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hashCount);
        return new BloomFilter(bitWords.ToArray(), (long)bitWords.Length * 64, hashCount);
    }

    /// <summary>将字符串键（如角色名、账号名）加入过滤器（零堆分配，不区分大小写可选）。</summary>
    public void Add(ReadOnlySpan<char> text, bool ignoreCase = false)
    {
        ComputeDoubleHash(text, ignoreCase, out var h1, out var h2);
        AddByHashes(h1, h2);
    }

    /// <summary>将 64 位整数键（如雪花 RoleId / ItemId）加入过滤器（零堆分配）。</summary>
    public void Add(long key)
    {
        ComputeDoubleHash((ulong)key, out var h1, out var h2);
        AddByHashes(h1, h2);
    }

    /// <summary>判断字符串键是否可能存在：返回 <see langword="false"/> 保证 100% 绝对不存在；返回 <see langword="true"/> 存在极低概率误判（再回源查库确认）。</summary>
    public bool MightContain(ReadOnlySpan<char> text, bool ignoreCase = false)
    {
        ComputeDoubleHash(text, ignoreCase, out var h1, out var h2);
        return MightContainByHashes(h1, h2);
    }

    /// <summary>判断 64 位整数键是否可能存在（零堆分配）。</summary>
    public bool MightContain(long key)
    {
        ComputeDoubleHash((ulong)key, out var h1, out var h2);
        return MightContainByHashes(h1, h2);
    }

    /// <summary>导出底层位数组副本以便快照持久化至磁盘或 Redis。</summary>
    public ulong[] ExportBitArray() => (ulong[])_bits.Clone();

    /// <summary>将同规格的另一布隆过滤器按位或合并进当前实例（常用于多区合服时秒级合并已用角色名）。</summary>
    public void MergeFrom(BloomFilter other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._bitCount != _bitCount || other._hashCount != _hashCount)
        {
            throw new ArgumentException("Cannot merge BloomFilters with different bitCount or hashCount.");
        }

        for (var i = 0; i < _bits.Length; i++)
        {
            _bits[i] |= other._bits[i];
        }
        Interlocked.Add(ref _approximateAdded, other.ApproximateAddedCount);
    }

    /// <summary>清空全部位标记。</summary>
    public void Clear()
    {
        Array.Clear(_bits);
        Volatile.Write(ref _approximateAdded, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddByHashes(ulong h1, ulong h2)
    {
        var bitCount = (ulong)_bitCount;
        for (var i = 0; i < _hashCount; i++)
        {
            var bitIdx = unchecked(h1 + (ulong)i * h2) % bitCount;
            var wordIdx = (int)(bitIdx >> 6);
            var mask = 1UL << (int)(bitIdx & 63);
            _bits[wordIdx] |= mask;
        }
        Interlocked.Increment(ref _approximateAdded);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MightContainByHashes(ulong h1, ulong h2)
    {
        var bitCount = (ulong)_bitCount;
        for (var i = 0; i < _hashCount; i++)
        {
            var bitIdx = unchecked(h1 + (ulong)i * h2) % bitCount;
            var wordIdx = (int)(bitIdx >> 6);
            var mask = 1UL << (int)(bitIdx & 63);
            if ((_bits[wordIdx] & mask) == 0) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeDoubleHash(ReadOnlySpan<char> text, bool ignoreCase, out ulong h1, out ulong h2)
    {
        var a = 14695981039346656037UL;
        var b = 0x9E3779B97F4A7C15UL;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (ignoreCase && c is >= 'A' and <= 'Z') c = (char)(c + 32);
            a ^= c;
            a *= 1099511628211UL;
            b = unchecked((b ^ ((ulong)c * 0xBF58476D1CE4E5B9UL)) * 0x94D049BB133111EBUL);
        }
        h1 = Mix64(a);
        h2 = Mix64(b) | 1UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeDoubleHash(ulong key, out ulong h1, out ulong h2)
    {
        h1 = Mix64(key ^ 0xA0761D6478BD642FUL);
        h2 = Mix64(key ^ 0xE7037ED1A0B428DBUL) | 1UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
