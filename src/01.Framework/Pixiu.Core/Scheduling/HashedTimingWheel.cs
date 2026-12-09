using System.Runtime.CompilerServices;

namespace Pixiu.Scheduling;

/// <summary>
/// 带代际版本号的 64 位定时器句柄（低 32 位为节点槽位索引，高 32 位为代际版本号），可防止取消旧句柄时误删被回收复用的新定时器。
/// </summary>
public readonly struct TimerHandle : IEquatable<TimerHandle>
{
    /// <summary>表示无效定时器的哨兵句柄。</summary>
    public static readonly TimerHandle Invalid = new(0, 0);

    /// <summary>打包后的 64 位原始句柄值。</summary>
    public readonly ulong Raw;
    /// <summary>获取定时器节点槽位索引（低 32 位）。</summary>
    public int Index => (int)(Raw & 0xFFFFFFFFUL);
    /// <summary>获取定时器节点代际版本号（高 32 位）。</summary>
    public int Version => (int)(Raw >> 32);
    /// <summary>指示当前句柄是否非空有效。</summary>
    public bool IsValid => Raw != 0;

    /// <summary>
    /// 使用节点索引与代际版本号构造定时器句柄。
    /// </summary>
    /// <param name="index">节点槽位索引。</param>
    /// <param name="version">节点代际版本号。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimerHandle(int index, int version) => Raw = ((ulong)(uint)version << 32) | (uint)index;

    /// <inheritdoc />
    public bool Equals(TimerHandle other) => Raw == other.Raw;
    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TimerHandle h && h.Raw == Raw;
    /// <inheritdoc />
    public override int GetHashCode() => Raw.GetHashCode();
    /// <summary>判断两个定时器句柄是否相等。</summary>
    public static bool operator ==(TimerHandle a, TimerHandle b) => a.Raw == b.Raw;
    /// <summary>判断两个定时器句柄是否不等。</summary>
    public static bool operator !=(TimerHandle a, TimerHandle b) => a.Raw != b.Raw;
}

/// <summary>
/// 单线程、零 GC、确定性哈希时间轮（Hashed Timing Wheel），与场景逻辑时钟 <c>NowMs</c> 严格绑定。
/// </summary>
/// <remarks>
/// 核心设计特性：
/// <list type="bullet">
/// <item><description><b>O(1) 调度与取消</b>：基于数组侵入式双向链表维护每个时间槽桶，使 <see cref="ScheduleOnce"/>、<see cref="SchedulePeriodic"/> 与 <see cref="Cancel"/> 均达到 O(1) 时间复杂度。</description></item>
/// <item><description><b>零堆分配节点池</b>：采用预分配结构体数组与空闲栈（Free-List）复用节点，稳态运行下全程零 GC 分配。</description></item>
/// <item><description><b>确定性逻辑时钟推进</b>：完全由调用方通过 <see cref="AdvanceTo"/> 驱动，与系统墙钟解耦，天然支持场景暂停、倍速快进与帧同步确定性回放。</description></item>
/// </list>
/// </remarks>
public sealed class HashedTimingWheel
{
    private const int NullIdx = -1;

    private struct TimerNode
    {
        public int Version;
        public bool Active;
        public int Bucket;
        public int Prev;
        public int Next;
        public long RemainingRounds;
        public long IntervalMs; // 大于 0 表示周期性定时器
        public long ContextId;
        public Action<long>? Callback;
    }

    private readonly int _wheelSize;
    private readonly int _wheelMask;
    private readonly int _tickDurationMs;
    private readonly int[] _buckets;

    private TimerNode[] _nodes;
    private int[] _freeStack;
    private int _freeTop;
    private int _nextNodeIndex = 1; // 索引 0 保留给 TimerHandle.Invalid 无效句柄

    private long _currentTick;
    private long _startMs;
    private bool _clockInitialized;
    private int _activeCount;
    private long _totalFired;

    /// <summary>获取当前仍在时间轮中等待触发的活跃定时器数量。</summary>
    public int ActiveCount => _activeCount;
    /// <summary>获取自时间轮初始化以来累计触发的定时器总次数。</summary>
    public long TotalFired => _totalFired;
    /// <summary>获取单个时间轮槽位对应的时钟粒度（毫秒）。</summary>
    public int TickDurationMs => _tickDurationMs;

    /// <summary>
    /// 初始化确定性哈希时间轮。
    /// </summary>
    /// <param name="tickDurationMs">单个时间槽的时钟粒度（毫秒，必须大于 0，通常与场景 Tick 步长一致，如 20ms 或 50ms）。</param>
    /// <param name="wheelSizePowerOfTwo">时间轮槽位总数，必须为 2 的正整数次幂以便通过位掩码 O(1) 取模。</param>
    /// <param name="initialNodeCapacity">预分配的定时器节点池初始容量（最小为 64）。</param>
    public HashedTimingWheel(int tickDurationMs = 20, int wheelSizePowerOfTwo = 512, int initialNodeCapacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickDurationMs);
        if (wheelSizePowerOfTwo <= 0 || (wheelSizePowerOfTwo & (wheelSizePowerOfTwo - 1)) != 0)
        {
            throw new ArgumentException("wheelSizePowerOfTwo must be a positive power of 2.", nameof(wheelSizePowerOfTwo));
        }

        _tickDurationMs = tickDurationMs;
        _wheelSize = wheelSizePowerOfTwo;
        _wheelMask = wheelSizePowerOfTwo - 1;
        _buckets = new int[_wheelSize];
        Array.Fill(_buckets, NullIdx);

        var cap = Math.Max(64, initialNodeCapacity);
        _nodes = new TimerNode[cap];
        _freeStack = new int[cap];
    }

    /// <summary>
    /// 注册一个一次性延迟定时器，在经过 <paramref name="delayMs"/> 毫秒后触发回调并自动回收节点。
    /// </summary>
    /// <param name="delayMs">延迟时长（毫秒，向上取整至至少 1 个时间槽）。</param>
    /// <param name="contextId">透传给回调的 64 位上下文标识（如实体 ID 或技能实例 ID），避免闭包捕获产生堆分配。</param>
    /// <param name="callback">到期触发的回调委托。</param>
    /// <returns>可用于提前取消的代际定时器句柄。</returns>
    public TimerHandle ScheduleOnce(long delayMs, long contextId, Action<long> callback) =>
        ScheduleInternal(delayMs, intervalMs: 0, contextId, callback);

    /// <summary>
    /// 注册一个周期性重复定时器，在首次延迟后每隔 <paramref name="intervalMs"/> 毫秒重复触发，直至调用 <see cref="Cancel"/> 取消。
    /// </summary>
    /// <param name="initialDelayMs">首次触发前的初始延迟（毫秒）。</param>
    /// <param name="intervalMs">后续周期触发间隔（毫秒，必须大于 0）。</param>
    /// <param name="contextId">透传给回调的 64 位上下文标识，避免闭包捕获产生堆分配。</param>
    /// <param name="callback">每次到期触发的回调委托。</param>
    /// <returns>可用于在任意时刻（包括回调内部）取消该周期定时器的代际句柄。</returns>
    public TimerHandle SchedulePeriodic(long initialDelayMs, long intervalMs, long contextId, Action<long> callback)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(intervalMs);
        return ScheduleInternal(initialDelayMs, intervalMs, contextId, callback);
    }

    /// <summary>
    /// O(1) 取消指定的定时器；若句柄无效、已触发过期或已被新定时器复用，则安全返回 <c>false</c>。
    /// </summary>
    /// <param name="handle">注册时返回的代际定时器句柄。</param>
    /// <returns>成功取消活跃定时器时返回 <c>true</c>。</returns>
    public bool Cancel(TimerHandle handle)
    {
        if (!handle.IsValid) return false;
        var idx = handle.Index;
        if ((uint)idx >= (uint)_nodes.Length) return false;

        ref var node = ref _nodes[idx];
        if (!node.Active || node.Version != handle.Version) return false;

        UnlinkNode(idx, ref node);
        ReleaseNode(idx, ref node);
        return true;
    }

    /// <summary>
    /// 将确定性时间轮时钟推进至 <paramref name="nowMs"/>，按槽位顺序依次触发全部到期定时器。
    /// </summary>
    /// <param name="nowMs">当前场景逻辑仿真时钟时间戳（毫秒）。首次调用时仅锚定基准起始时间。</param>
    /// <returns>本次推进过程中实际触发的定时器总次数。</returns>
    public int AdvanceTo(long nowMs)
    {
        if (!_clockInitialized)
        {
            _clockInitialized = true;
            _startMs = nowMs;
            _currentTick = 0;
            return 0;
        }

        var targetTick = Math.Max(_currentTick, (nowMs - _startMs) / _tickDurationMs);
        var fired = 0;

        while (_currentTick < targetTick)
        {
            _currentTick++;
            var bucket = (int)(_currentTick & _wheelMask);
            var idx = _buckets[bucket];

            while (idx != NullIdx)
            {
                ref var node = ref _nodes[idx];
                var nextIdx = node.Next;

                if (node.RemainingRounds > 0)
                {
                    node.RemainingRounds--;
                    idx = nextIdx;
                    continue;
                }

                // 定时器已到期：在执行回调前先从当前桶摘链，确保回调内部可安全调用 Cancel 或重新调度
                UnlinkNode(idx, ref node);
                var cb = node.Callback;
                var ctxId = node.ContextId;
                var interval = node.IntervalMs;
                var expectedVersion = node.Version;

                if (interval > 0)
                {
                    // 周期定时器在执行回调前先重新入桶，版本号保持不变，因此回调内直接 Cancel(handle) 可精确命中并取消
                    var ticks = Math.Max(1L, (interval + _tickDurationMs - 1) / _tickDurationMs);
                    var target = _currentTick + ticks;
                    node.RemainingRounds = (ticks - 1) / _wheelSize;
                    InsertIntoBucket(idx, ref node, (int)(target & _wheelMask));
                }
                else
                {
                    ReleaseNode(idx, ref node);
                }

                fired++;
                _totalFired++;
                cb?.Invoke(ctxId);

                // 若回调内取消了原本的下一个节点导致其失效或离开当前桶，需要安全回退扫描
                if (nextIdx != NullIdx && (!_nodes[nextIdx].Active || _nodes[nextIdx].Bucket != bucket))
                {
                    // 安全回退：从当前桶头重新定位剩余已到期（RemainingRounds == 0）的节点
                    idx = _buckets[bucket];
                    while (idx != NullIdx && _nodes[idx].RemainingRounds > 0)
                    {
                        idx = _nodes[idx].Next;
                    }
                    // 避免重复触发刚刚重新入同一桶的周期定时器自身
                    if (idx != NullIdx && _nodes[idx].RemainingRounds == 0 && interval > 0 && idx == _buckets[bucket] && _nodes[idx].Version == expectedVersion)
                    {
                        break;
                    }
                }
                else
                {
                    idx = nextIdx;
                }
            }
        }

        return fired;
    }

    private TimerHandle ScheduleInternal(long delayMs, long intervalMs, long contextId, Action<long> callback)
    {
        var idx = AllocateNode();
        ref var node = ref _nodes[idx];

        var delayTicks = Math.Max(1L, (Math.Max(0, delayMs) + _tickDurationMs - 1) / _tickDurationMs);
        var targetTick = _currentTick + delayTicks;
        var bucket = (int)(targetTick & _wheelMask);

        node.Active = true;
        node.RemainingRounds = (delayTicks - 1) / _wheelSize;
        node.IntervalMs = intervalMs;
        node.ContextId = contextId;
        node.Callback = callback;

        InsertIntoBucket(idx, ref node, bucket);
        _activeCount++;
        return new TimerHandle(idx, node.Version);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InsertIntoBucket(int idx, ref TimerNode node, int bucket)
    {
        var head = _buckets[bucket];
        node.Bucket = bucket;
        node.Prev = NullIdx;
        node.Next = head;
        if (head != NullIdx)
        {
            _nodes[head].Prev = idx;
        }
        _buckets[bucket] = idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UnlinkNode(int idx, ref TimerNode node)
    {
        var prev = node.Prev;
        var next = node.Next;

        if (prev != NullIdx)
            _nodes[prev].Next = next;
        else if (node.Bucket >= 0 && _buckets[node.Bucket] == idx)
            _buckets[node.Bucket] = next;

        if (next != NullIdx)
            _nodes[next].Prev = prev;

        node.Prev = NullIdx;
        node.Next = NullIdx;
        node.Bucket = NullIdx;
    }

    private int AllocateNode()
    {
        if (_freeTop > 0)
        {
            return _freeStack[--_freeTop];
        }

        var idx = _nextNodeIndex++;
        if (idx >= _nodes.Length)
        {
            var newCap = _nodes.Length * 2;
            Array.Resize(ref _nodes, newCap);
            Array.Resize(ref _freeStack, newCap);
        }

        _nodes[idx].Version = 1;
        return idx;
    }

    private void ReleaseNode(int idx, ref TimerNode node)
    {
        node.Active = false;
        node.Callback = null;
        node.Version++;
        if (node.Version == 0) node.Version = 1;
        _activeCount--;
        _freeStack[_freeTop++] = idx;
    }
}
