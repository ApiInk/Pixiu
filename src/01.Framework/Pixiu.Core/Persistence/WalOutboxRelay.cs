using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Persistence;

/// <summary>
/// <see cref="WalDurabilityMode.GroupCommit"/> 模式下物理 <c>fsync</c> 屏障的归属策略。
/// </summary>
public enum WalGroupCommitFsyncOwner : byte
{
    /// <summary>
    /// <b>自动兼容模式（默认）</b>：当 <see cref="WalOutboxRelayOptions.ForceGroupCommitFsync"/> 为 <see langword="true"/>
    /// 或底层 <see cref="IWalOutbox.DurabilityMode"/> 为 <see cref="WalDurabilityMode.GroupCommit"/> 时，由 <see cref="WalOutboxRelay"/> 在每批投递前后执行 <c>fsync</c>。
    /// </summary>
    Auto = 0,

    /// <summary>
    /// <b>投递泵独占负责</b>：无论底层 <see cref="IWalOutbox.DurabilityMode"/> 为何，均由 <see cref="WalOutboxRelay"/> 在每批投递前与提交后执行 <c>fsync</c>。
    /// </summary>
    Relay = 1,

    /// <summary>
    /// <b>外部写入/检查点管线负责</b>：例如调用方使用定时攒批（如 25ms 合批）写入协程统一执行物理 <c>fsync</c>；
    /// <see cref="WalOutboxRelay"/> 分片泵只负责并发投递与批量 <see cref="IWalOutbox.MarkCommittedBatch"/>，不在每批投递路径上重复触发 <c>fsync</c>，避免多分片争抢 WAL 写锁。
    /// </summary>
    External = 2,

    /// <summary>
    /// <b>关闭投递泵周期 fsync</b>：投递泵完全不触发 <see cref="IWalOutbox.Flush(bool)"/> 物理刷盘。
    /// </summary>
    None = 3,
}

/// <summary>
/// <see cref="WalOutboxRelay"/> 后台限速投递泵的批大小、分片并发度、令牌桶限流、fsync 归属与失败退避配置。
/// </summary>
public sealed class WalOutboxRelayOptions
{
    /// <summary>
    /// 单次投递给下游消费端（如 <c>OuterPlaneBridge.ConsumeWalSettlementBatchAsync</c>）的最大事件条数（默认 128）。
    /// </summary>
    public int MaxBatchSize { get; set; } = 128;

    /// <summary>
    /// 令牌桶限流上限（每秒最大投递事件数，默认 5,000；传入 &lt;= 0 表示不限速全速投递），防止停机恢复海量 WAL 重放击垮下游集群与数据库。
    /// </summary>
    public int MaxEventsPerSecond { get; set; } = 5_000;

    /// <summary>
    /// 允许瞬时突发的令牌桶容量（默认 &lt;= 0 时自动取 <c>min(MaxBatchSize, MaxEventsPerSecond)</c>）。
    /// </summary>
    public int BurstCapacity { get; set; }

    /// <summary>
    /// 投递失败或部分失败时的初始退避延迟毫秒数（默认 100 ms，最小 10 ms）。
    /// </summary>
    public int InitialBackoffMs { get; set; } = 100;

    /// <summary>
    /// 连续失败时的指数退避封顶毫秒数（默认 10,000 ms）。
    /// </summary>
    public int MaxBackoffMs { get; set; } = 10_000;

    /// <summary>
    /// 是否强制在每批事件跨网投递前及提交检查点后执行批量 <c>fsync</c>（仅当 <see cref="GroupCommitFsyncOwner"/> 为 <see cref="WalGroupCommitFsyncOwner.Auto"/> 时生效）。
    /// </summary>
    public bool ForceGroupCommitFsync { get; set; }

    /// <summary>
    /// <see cref="WalDurabilityMode.GroupCommit"/> 下物理 <c>fsync</c> 的归属策略（默认 <see cref="WalGroupCommitFsyncOwner.Auto"/> 保持向后兼容）。
    /// </summary>
    public WalGroupCommitFsyncOwner GroupCommitFsyncOwner { get; set; } = WalGroupCommitFsyncOwner.Auto;

    /// <summary>
    /// 并发投递分片泵数量（默认 1 保持单泵串行兼容；设为 N &gt; 1 时启动 N 个独立分片泵按 <see cref="ShardKeySelector"/> 哈希路由并发投递，同键内严格 FIFO 保序）。
    /// </summary>
    public int DeliveryShardCount { get; set; } = 1;

    /// <summary>
    /// 可选的保序分片键选择器（默认 <see langword="null"/>，按 <see cref="WalOutboxRecord.SceneId"/> 分片保序）。
    /// 同一分片键内的记录严格 FIFO 且失败退回队首；不同分片键落入不同分片时完全并发投递。
    /// </summary>
    public Func<WalOutboxRecord, long>? ShardKeySelector { get; set; }

    /// <summary>
    /// 调用 <see cref="WalOutboxRelay.DisposeAsync"/> 时是否在停止全部分片后自动刷盘并释放底层 <see cref="IWalOutbox"/>（默认 <see langword="false"/> 保持向后兼容）。
    /// </summary>
    public bool DisposeWalOnDispose { get; set; }
}

/// <summary>
/// <see cref="WalOutboxRelay"/> 的只读运行态聚合观测指标快照。
/// </summary>
public readonly record struct WalOutboxRelayMetrics(
    int PendingCount,
    long TotalRecovered,
    int RecoveredCorruptedTailRecords,
    long TotalBatchesAttempted,
    long TotalEventsCommitted,
    long TotalFailures,
    int ConsecutiveFailures,
    string? LastError);

/// <summary>
/// <see cref="WalOutboxRelay"/> 单个投递分片泵的只读运行态观测指标快照。
/// </summary>
public readonly record struct WalOutboxRelayShardMetrics(
    int ShardIndex,
    int PendingCount,
    long TotalBatchesAttempted,
    long TotalEventsCommitted,
    long TotalFailures,
    int ConsecutiveFailures,
    string? LastError);

/// <summary>
/// 通用崩溃安全 WAL 发件箱后台限速投递泵（原生支持多分片并发投递与可插拔保序键），衔接本地 <see cref="IWalOutbox"/> 与异步远程消费端（例如 <c>OuterPlaneBridge</c>）。
/// </summary>
/// <remarks>
/// 工作流水线：
/// <list type="number">
/// <item><description>启动调用 <see cref="Start"/> 时统一执行<b>一次</b> <see cref="IWalOutbox.RecoverUncommitted"/> 恢复上次异常退出的未提交记录，并按保序键路由至对应分片。</description></item>
/// <item><description>每个分片按保序键（默认 <see cref="WalOutboxRecord.SceneId"/>）公平轮转聚合，受 <see cref="WalOutboxRelayOptions.MaxBatchSize"/> 与令牌桶限速并发分批投递。</description></item>
/// <item><description>严格依据下游返回的 <c>committedEventIds</c> 调用 <see cref="IWalOutbox.MarkCommittedBatch"/> 批量推进本地 WAL 检查点（推动分段删段或单文件压缩）。</description></item>
/// <item><description>发生整批失败或部分提交时保持同键内严格 FIFO 因果顺序将未确认记录退回队首，仅该分片按指数退避重试，绝不阻塞其他健康分片。</description></item>
/// </list>
/// </remarks>
public sealed class WalOutboxRelay : IAsyncDisposable
{
    private sealed class KeyPendingQueue
    {
        public readonly List<WalOutboxRecord> RetryFront = new();
        public readonly Queue<WalOutboxRecord> Tail = new();

        public int Count => RetryFront.Count + Tail.Count;

        public void EnqueueTail(in WalOutboxRecord rec) => Tail.Enqueue(rec);

        public void PushFrontRange(List<WalOutboxRecord> failedInOrder)
        {
            if (failedInOrder.Count == 0) return;
            if (RetryFront.Count == 0)
            {
                RetryFront.AddRange(failedInOrder);
            }
            else
            {
                RetryFront.InsertRange(0, failedInOrder);
            }
        }

        public void DequeueBatch(int maxCount, List<WalOutboxRecord> dst)
        {
            dst.Clear();
            while (dst.Count < maxCount && RetryFront.Count > 0)
            {
                dst.Add(RetryFront[0]);
                RetryFront.RemoveAt(0);
            }

            while (dst.Count < maxCount && Tail.Count > 0)
            {
                dst.Add(Tail.Dequeue());
            }
        }
    }

    private sealed class ShardState(int shardIndex, int maxEventsPerSecond, int burstCapacity) : IDisposable
    {
        public readonly int ShardIndex = shardIndex;
        public readonly int MaxEventsPerSecond = maxEventsPerSecond;
        public readonly int BurstCapacity = burstCapacity;
        public readonly Lock QueueLock = new();
        public readonly Dictionary<long, KeyPendingQueue> KeyQueues = new();
        public readonly Queue<long> KeyTurnQueue = new();
        public readonly HashSet<long> ActiveKeysInTurnQueue = new();
        public readonly HashSet<long> PendingIds = new();
        public readonly SemaphoreSlim Signal = new(0, int.MaxValue);
        public Task? PumpTask;

        public long TotalBatchesAttempted;
        public long TotalEventsCommitted;
        public long TotalFailures;
        public int ConsecutiveFailures;
        public string? LastError;

        public void Dispose() => Signal.Dispose();
    }

    private readonly IWalOutbox _wal;
    private readonly Func<long, IReadOnlyList<WalOutboxRecord>, CancellationToken, ValueTask<long[]>> _deliverBatchAsync;
    private readonly Func<WalOutboxRecord, long>? _shardKeySelector;
    private readonly int _maxBatchSize;
    private readonly int _initialBackoffMs;
    private readonly int _maxBackoffMs;
    private readonly bool _relayPerformsGroupCommitFsync;
    private readonly bool _disposeWalOnDispose;
    private readonly ILogger _logger;
    private readonly Action<long, IReadOnlyList<WalOutboxRecord>, Exception>? _onBatchFailed;

    private readonly ShardState[] _shards;
    private readonly Lock _lifecycleLock = new();
    private TaskCompletionSource<bool>? _idleWaiterTcs;

    private CancellationTokenSource? _cts;
    private bool _started;
    private bool _stopping;
    private bool _disposed;

    private int _totalPendingCount;
    private long _totalRecovered;
    private int _recoveredCorruptedTailRecords;
    private int _recoveredMidFileCorruptedRecords;
    private long _pumpIterations;
    private long _totalBatchesAttempted;
    private long _totalEventsCommitted;
    private long _totalFailures;
    private string? _lastError;

    /// <summary>并发投递分片泵数量。</summary>
    public int DeliveryShardCount => _shards.Length;

    /// <summary>当前所有分片待投递与重试队列中的未提交事件总数（<c>PendingCount == 0</c> 代表已全部持久化并提交检查点）。</summary>
    public int PendingCount => Math.Max(0, Volatile.Read(ref _totalPendingCount));

    /// <summary>启动恢复阶段从本地 WAL 扫描出的未提交事件条数。</summary>
    public long TotalRecovered => Volatile.Read(ref _totalRecovered);

    /// <summary>启动恢复阶段从本地 WAL 安全截断的尾部损坏记录数。</summary>
    public int RecoveredCorruptedTailRecords => Volatile.Read(ref _recoveredCorruptedTailRecords);

    /// <summary>
    /// 启动恢复阶段在 WAL 文件中部检测到并跳过（未截断）的损坏记录数；大于 0 表示存储介质或文件曾遭破坏，需运维排查（见 <see cref="IWalOutbox.MidFileCorruptedRecordsSkipped"/>）。
    /// </summary>
    public int RecoveredMidFileCorruptedRecords => Volatile.Read(ref _recoveredMidFileCorruptedRecords);

    /// <summary>后台投递泵主循环累计迭代次数（仅供测试观测是否存在空转热循环）。</summary>
    internal long PumpIterations => Volatile.Read(ref _pumpIterations);

    /// <summary>累计发起的批次投递总数（跨全部分片聚合）。</summary>
    public long TotalBatchesAttempted => Volatile.Read(ref _totalBatchesAttempted);

    /// <summary>累计被下游确认并回写本地 WAL 提交检查点的事件总数（跨全部分片聚合）。</summary>
    public long TotalEventsCommitted => Volatile.Read(ref _totalEventsCommitted);

    /// <summary>累计遭遇整批异常或部分提交失败的重试总数（跨全部分片聚合）。</summary>
    public long TotalFailures => Volatile.Read(ref _totalFailures);

    /// <summary>当前连续失败次数（多分片模式下取各分片连续失败次数的最大值；所有分片恢复后归零）。</summary>
    public int ConsecutiveFailures
    {
        get
        {
            var max = 0;
            for (var i = 0; i < _shards.Length; i++)
            {
                var c = Volatile.Read(ref _shards[i].ConsecutiveFailures);
                if (c > max) max = c;
            }
            return max;
        }
    }

    /// <summary>
    /// 构造通用后台 WAL 限速投递泵（支持单泵及多分片并发投递）。
    /// </summary>
    /// <param name="wal">本地崩溃安全 WAL 发件箱（支持 <see cref="FileWalOutbox"/> 与 <see cref="SegmentedWalOutbox"/>）。</param>
    /// <param name="deliverBatchAsync">按保序分片键（默认 <c>SceneId</c>）分批投递的异步回调，返回已确认提交的事件 ID 数组。</param>
    /// <param name="options">分片并发度、限流、fsync 归属与重试配置（为 <see langword="null"/> 时使用默认生产配置）。</param>
    /// <param name="logger">可选日志记录器。</param>
    /// <param name="onBatchFailed">可选批次失败监控回调（在指数退避等待前触发）。</param>
    public WalOutboxRelay(
        IWalOutbox wal,
        Func<long, IReadOnlyList<WalOutboxRecord>, CancellationToken, ValueTask<long[]>> deliverBatchAsync,
        WalOutboxRelayOptions? options = null,
        ILogger? logger = null,
        Action<long, IReadOnlyList<WalOutboxRecord>, Exception>? onBatchFailed = null)
    {
        _wal = wal ?? throw new ArgumentNullException(nameof(wal));
        _deliverBatchAsync = deliverBatchAsync ?? throw new ArgumentNullException(nameof(deliverBatchAsync));

        var opts = options ?? new WalOutboxRelayOptions();
        _maxBatchSize = Math.Max(1, opts.MaxBatchSize);
        _initialBackoffMs = Math.Max(10, opts.InitialBackoffMs);
        _maxBackoffMs = Math.Max(_initialBackoffMs, opts.MaxBackoffMs);
        _shardKeySelector = opts.ShardKeySelector;
        _disposeWalOnDispose = opts.DisposeWalOnDispose;
        _relayPerformsGroupCommitFsync = opts.GroupCommitFsyncOwner switch
        {
            WalGroupCommitFsyncOwner.Relay => true,
            WalGroupCommitFsyncOwner.External => false,
            WalGroupCommitFsyncOwner.None => false,
            _ => opts.ForceGroupCommitFsync || wal.DurabilityMode == WalDurabilityMode.GroupCommit,
        };
        _logger = logger ?? NullLogger.Instance;
        _onBatchFailed = onBatchFailed;

        var shardCount = Math.Max(1, opts.DeliveryShardCount);
        _shards = new ShardState[shardCount];
        var globalMaxEps = opts.MaxEventsPerSecond;
        for (var i = 0; i < shardCount; i++)
        {
            var shardEps = globalMaxEps > 0
                ? Math.Max(1, (globalMaxEps / shardCount) + (i < (globalMaxEps % shardCount) ? 1 : 0))
                : 0;

            int shardBurst;
            if (opts.BurstCapacity > 0)
            {
                shardBurst = shardCount == 1
                    ? opts.BurstCapacity
                    : Math.Max(1, (opts.BurstCapacity + shardCount - 1) / shardCount);
            }
            else if (shardEps > 0)
            {
                shardBurst = Math.Max(1, Math.Min(_maxBatchSize, shardEps));
            }
            else
            {
                shardBurst = _maxBatchSize;
            }

            _shards[i] = new ShardState(i, shardEps, shardBurst);
        }
    }

    /// <summary>
    /// 执行启动期崩溃恢复（统一调用一次 <see cref="IWalOutbox.RecoverUncommitted"/>）并启动所有分片后台投递协程（幂等）。
    /// </summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            var recovered = _wal.RecoverUncommitted(out var corruptedTail);
            var midFileCorrupted = _wal.MidFileCorruptedRecordsSkipped;
            Volatile.Write(ref _totalRecovered, recovered.Count);
            Volatile.Write(ref _recoveredCorruptedTailRecords, corruptedTail);
            Volatile.Write(ref _recoveredMidFileCorruptedRecords, midFileCorrupted);

            Span<bool> shardTouched = _shards.Length <= 64
                ? stackalloc bool[_shards.Length]
                : new bool[_shards.Length];

            for (var i = 0; i < recovered.Count; i++)
            {
                var rec = recovered[i];
                var key = ResolveShardKey(in rec);
                var shardIdx = ResolveShardIndex(key);
                var shard = _shards[shardIdx];
                lock (shard.QueueLock)
                {
                    if (EnqueueShardLocked(shard, key, in rec))
                    {
                        shardTouched[shardIdx] = true;
                    }
                }
            }

            if (corruptedTail > 0)
            {
                _logger.LogWarning(
                    "[WalOutboxRelay] Truncated {CorruptedTail} corrupted tail record(s) and recovered {Recovered} uncommitted WAL event(s).",
                    corruptedTail, recovered.Count);
            }

            if (midFileCorrupted > 0)
            {
                _logger.LogError(
                    "[WalOutboxRelay] Detected {MidFileCorrupted} corrupted record slot(s) in the middle of the WAL; they were skipped (NOT truncated), valid records after them were preserved and {Recovered} uncommitted WAL event(s) were recovered. Inspect the storage medium.",
                    midFileCorrupted, recovered.Count);
            }

            _started = true;
            _stopping = false;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            for (var i = 0; i < _shards.Length; i++)
            {
                var shard = _shards[i];
                shard.PumpTask = RunShardPumpLoopAsync(shard, ct);
                if (shardTouched[i] && shard.Signal.CurrentCount == 0)
                {
                    shard.Signal.Release();
                }
            }
        }
    }

    /// <summary>
    /// 原子追加一条事件到本地 WAL 并立即路由至对应保序分片通知后台投递泵异步发送。
    /// </summary>
    /// <param name="rec">待持久化并投递的领域事件。</param>
    public void Publish(in WalOutboxRecord rec)
    {
        EnsureAcceptingWork();

        // 在分片锁之外执行 WAL 追加，避免磁盘写入/fsync 锁竞争阻塞监控快照与其他分片出队
        _wal.Append(in rec);

        Enqueue(in rec);
    }

    /// <summary>
    /// 若调用方已自行向 <see cref="IWalOutbox.Append"/> 写入记录，可通过本方法通知投递泵将其按保序键路由并纳入投递队列（按 <c>EventId</c> 自动去重）。
    /// </summary>
    /// <param name="rec">已在本地 WAL 落盘的领域事件。</param>
    public void Enqueue(in WalOutboxRecord rec)
    {
        EnsureAcceptingWork();

        var key = ResolveShardKey(in rec);
        var shard = _shards[ResolveShardIndex(key)];
        lock (shard.QueueLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _stopping, this);
            if (EnqueueShardLocked(shard, key, in rec) && shard.Signal.CurrentCount == 0)
            {
                shard.Signal.Release();
            }
        }
    }

    /// <summary>
    /// 批量将已由外部写入管线落盘的多条 WAL 记录路由至各自保序分片并唤醒对应分片泵。
    /// </summary>
    /// <param name="records">已在本地 WAL 落盘的事件切片。</param>
    public void EnqueueBatch(ReadOnlySpan<WalOutboxRecord> records)
    {
        if (records.IsEmpty)
        {
            return;
        }

        EnsureAcceptingWork();

        if (_shards.Length == 1)
        {
            var shard = _shards[0];
            var added = false;
            lock (shard.QueueLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _stopping, this);
                for (var i = 0; i < records.Length; i++)
                {
                    var key = ResolveShardKey(in records[i]);
                    if (EnqueueShardLocked(shard, key, in records[i]))
                    {
                        added = true;
                    }
                }

                if (added && shard.Signal.CurrentCount == 0)
                {
                    shard.Signal.Release();
                }
            }
            return;
        }

        for (var i = 0; i < records.Length; i++)
        {
            Enqueue(in records[i]);
        }
    }

    /// <summary>
    /// 获取当前投递泵跨全部分片的实时聚合观测指标快照。
    /// </summary>
    public WalOutboxRelayMetrics GetMetrics() =>
        new(
            PendingCount,
            TotalRecovered,
            RecoveredCorruptedTailRecords,
            TotalBatchesAttempted,
            TotalEventsCommitted,
            TotalFailures,
            ConsecutiveFailures,
            Volatile.Read(ref _lastError));

    /// <summary>
    /// 获取各投递分片泵的逐分片实时观测指标明细。
    /// </summary>
    public WalOutboxRelayShardMetrics[] GetShardMetrics()
    {
        var result = new WalOutboxRelayShardMetrics[_shards.Length];
        for (var i = 0; i < _shards.Length; i++)
        {
            var shard = _shards[i];
            int pending;
            lock (shard.QueueLock)
            {
                pending = shard.PendingIds.Count;
            }

            result[i] = new WalOutboxRelayShardMetrics(
                shard.ShardIndex,
                pending,
                Volatile.Read(ref shard.TotalBatchesAttempted),
                Volatile.Read(ref shard.TotalEventsCommitted),
                Volatile.Read(ref shard.TotalFailures),
                Volatile.Read(ref shard.ConsecutiveFailures),
                Volatile.Read(ref shard.LastError));
        }

        return result;
    }

    /// <summary>
    /// 异步等待所有分片队列中的待投递记录全部收到下游确认并完成本地 WAL 提交检查点。
    /// </summary>
    /// <param name="timeout">最大等待时长。</param>
    /// <param name="ct">外部取消令牌。</param>
    /// <returns>若在超时前排空则返回 <see langword="true"/>；超时返回 <see langword="false"/>。</returns>
    public async ValueTask<bool> DrainAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        Task waitTask;
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _totalPendingCount) == 0)
            {
                return true;
            }

            _idleWaiterTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _idleWaiterTcs.Task;

            // 二次检查，防止创建 TCS 前一刻最后一笔事件刚好落定造成丢唤醒
            if (Volatile.Read(ref _totalPendingCount) == 0)
            {
                _idleWaiterTcs.TrySetResult(true);
                _idleWaiterTcs = null;
                return true;
            }
        }

        if (timeout <= TimeSpan.Zero)
        {
            return Volatile.Read(ref _totalPendingCount) == 0;
        }

        try
        {
            await waitTask.WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// 停止接收新事件、在 <paramref name="drainTimeout"/> 预算内尽量排空所有分片队列，随后停止全部后台投递协程。
    /// </summary>
    public async ValueTask StopAsync(TimeSpan? drainTimeout = null)
    {
        Task[]? pumpTasks;
        CancellationTokenSource? cts;

        lock (_lifecycleLock)
        {
            if (!_started || _disposed)
            {
                return;
            }
            _stopping = true;
            cts = _cts;
            pumpTasks = new Task[_shards.Length];
            for (var i = 0; i < _shards.Length; i++)
            {
                pumpTasks[i] = _shards[i].PumpTask ?? Task.CompletedTask;
            }
        }

        if (drainTimeout is { } budget && budget > TimeSpan.Zero)
        {
            await DrainAsync(budget).ConfigureAwait(false);
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (pumpTasks is not null)
        {
            for (var i = 0; i < pumpTasks.Length; i++)
            {
                try
                {
                    await pumpTasks[i].ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }
        }

        await StopAsync(TimeSpan.Zero).ConfigureAwait(false);

        var shouldDisposeWal = false;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stopping = true;
            _cts?.Dispose();
            _cts = null;
            for (var i = 0; i < _shards.Length; i++)
            {
                _shards[i].PumpTask = null;
                _shards[i].Dispose();
            }
            _idleWaiterTcs?.TrySetCanceled();
            _idleWaiterTcs = null;
            shouldDisposeWal = _disposeWalOnDispose;
        }

        if (shouldDisposeWal)
        {
            try
            {
                _wal.Flush(flushToDisk: true);
            }
            catch
            {
                // 销毁阶段尽量刷盘但不掩盖释放流程
            }
            _wal.Dispose();
        }
    }

    private void EnsureAcceptingWork()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _stopping, this);
        }
    }

    private long ResolveShardKey(in WalOutboxRecord rec) =>
        _shardKeySelector is not null ? _shardKeySelector(rec) : rec.SceneId;

    private int ResolveShardIndex(long shardKey) =>
        _shards.Length == 1 ? 0 : (int)((ulong)shardKey % (ulong)_shards.Length);

    private bool EnqueueShardLocked(ShardState shard, long shardKey, in WalOutboxRecord rec)
    {
        if (!shard.PendingIds.Add(rec.EventId))
        {
            return false;
        }

        Interlocked.Increment(ref _totalPendingCount);

        if (!shard.KeyQueues.TryGetValue(shardKey, out var kq))
        {
            kq = new KeyPendingQueue();
            shard.KeyQueues[shardKey] = kq;
        }

        kq.EnqueueTail(in rec);
        if (shard.ActiveKeysInTurnQueue.Add(shardKey))
        {
            shard.KeyTurnQueue.Enqueue(shardKey);
        }

        return true;
    }

    private async Task RunShardPumpLoopAsync(ShardState shard, CancellationToken ct)
    {
        var batch = new List<WalOutboxRecord>(_maxBatchSize);
        var failedRetryBuffer = new List<WalOutboxRecord>(_maxBatchSize);
        var committedSet = new HashSet<long>();
        var committedBatchIds = new List<long>(_maxBatchSize);
        // 已成功写入本地 WAL 提交检查点（MarkCommittedBatch 未抛异常）的在途批次事件 ID
        var walCommittedSet = new HashSet<long>();

        // 在途批次追踪：自 TryDequeueShardBatch 出队起至 CommitBatchOutcomeLocked / RequeueBatchFront 落定为止
        var batchInFlight = false;
        long shardKey = 0;

        double tokens = shard.BurstCapacity;
        var lastTicks = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _pumpIterations);
            try
            {
                // 以真实分片队列状态（而非 PendingIds）判定是否有可出队工作，避免在途/异常残留 ID 导致无 await 热自旋
                if (GetHeadKeyPendingCount(shard) == 0)
                {
                    await shard.Signal.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                // 令牌桶限速控制（带批量聚合：积压期间尽量攒满 100ms 预算内的一整批再发包，避免退化为逐条 1 事件小包轰炸）
                var allowedCount = _maxBatchSize;
                if (shard.MaxEventsPerSecond > 0)
                {
                    var headPending = GetHeadKeyPendingCount(shard);
                    var desired = Math.Min(_maxBatchSize, Math.Max(1, headPending));
                    var windowCap = Math.Max(1, (int)Math.Ceiling(shard.MaxEventsPerSecond * 0.10));
                    var targetTokens = Math.Clamp(Math.Min(desired, windowCap), 1, shard.BurstCapacity);

                    var nowTicks = Stopwatch.GetTimestamp();
                    var elapsedSec = Stopwatch.GetElapsedTime(lastTicks, nowTicks).TotalSeconds;
                    lastTicks = nowTicks;
                    tokens = Math.Min(shard.BurstCapacity, tokens + elapsedSec * shard.MaxEventsPerSecond);

                    if (tokens < targetTokens)
                    {
                        var waitMs = Math.Max(1, (int)Math.Ceiling((targetTokens - tokens) * 1000.0 / shard.MaxEventsPerSecond));
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    allowedCount = Math.Min(_maxBatchSize, Math.Max(1, (int)Math.Floor(tokens)));
                }

                if (!TryDequeueShardBatch(shard, allowedCount, out shardKey, batch))
                {
                    // 防御性让渡：队列状态瞬时不一致时等待新信号或短暂超时，绝不无 await 空转
                    _ = await shard.Signal.WaitAsync(50, ct).ConfigureAwait(false);
                    continue;
                }

                batchInFlight = true;
                committedSet.Clear();
                committedBatchIds.Clear();
                failedRetryBuffer.Clear();
                walCommittedSet.Clear();

                if (shard.MaxEventsPerSecond > 0)
                {
                    tokens = Math.Max(0.0, tokens - batch.Count);
                }

                Interlocked.Increment(ref _totalBatchesAttempted);
                Interlocked.Increment(ref shard.TotalBatchesAttempted);

                if (_relayPerformsGroupCommitFsync)
                {
                    // GroupCommit 屏障：确保本批次所有待跨网发送的事件记录均已物理 fsync 落盘
                    _wal.Flush(flushToDisk: true);
                }

                long[]? committedIds;
                try
                {
                    committedIds = await _deliverBatchAsync(shardKey, batch, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    RequeueBatchFront(shard, shardKey, batch);
                    batchInFlight = false;
                    break;
                }
                catch (Exception ex)
                {
                    RequeueBatchFront(shard, shardKey, batch);
                    batchInFlight = false;
                    var failCount = Interlocked.Increment(ref shard.ConsecutiveFailures);
                    Interlocked.Increment(ref shard.TotalFailures);
                    Interlocked.Increment(ref _totalFailures);
                    Volatile.Write(ref shard.LastError, ex.Message);
                    Volatile.Write(ref _lastError, ex.Message);

                    _logger.LogWarning(
                        ex,
                        "[WalOutboxRelay] Batch delivery failed for shard {ShardIndex} key {ShardKey} (count={Count}, consecutiveFailures={FailCount}).",
                        shard.ShardIndex, shardKey, batch.Count, failCount);

                    try { _onBatchFailed?.Invoke(shardKey, batch, ex); } catch { /* 隔离监控回调异常 */ }

                    var backoffMs = ComputeBackoffMs(failCount);
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                    continue;
                }

                // 整理已确认提交与未提交事件列表
                if (committedIds is { Length: > 0 })
                {
                    for (var i = 0; i < committedIds.Length; i++)
                    {
                        committedSet.Add(committedIds[i]);
                    }
                }

                for (var i = 0; i < batch.Count; i++)
                {
                    var rec = batch[i];
                    if (committedSet.Contains(rec.EventId))
                    {
                        committedBatchIds.Add(rec.EventId);
                    }
                    else
                    {
                        failedRetryBuffer.Add(rec);
                    }
                }

                if (committedBatchIds.Count > 0)
                {
                    var walCommittedCount = 0;
                    try
                    {
                        _wal.MarkCommittedBatch(CollectionsMarshal.AsSpan(committedBatchIds), out walCommittedCount);
                    }
                    finally
                    {
                        if (walCommittedCount > 0)
                        {
                            for (var i = 0; i < walCommittedCount; i++)
                            {
                                walCommittedSet.Add(committedBatchIds[i]);
                            }
                            Interlocked.Add(ref _totalEventsCommitted, walCommittedCount);
                            Interlocked.Add(ref shard.TotalEventsCommitted, walCommittedCount);
                        }
                    }
                }

                if (_relayPerformsGroupCommitFsync && walCommittedSet.Count > 0)
                {
                    _wal.Flush(flushToDisk: true);
                }

                CommitBatchOutcomeLocked(shard, shardKey, walCommittedSet, failedRetryBuffer);
                batchInFlight = false;

                if (failedRetryBuffer.Count == 0)
                {
                    Interlocked.Exchange(ref shard.ConsecutiveFailures, 0);
                }
                else
                {
                    var failCount = Interlocked.Increment(ref shard.ConsecutiveFailures);
                    Interlocked.Increment(ref shard.TotalFailures);
                    Interlocked.Increment(ref _totalFailures);
                    var msg = $"Partial or empty commit on shard {shard.ShardIndex} key {shardKey}: committed={batch.Count - failedRetryBuffer.Count}/{batch.Count}";
                    Volatile.Write(ref shard.LastError, msg);
                    Volatile.Write(ref _lastError, msg);

                    var backoffMs = ComputeBackoffMs(failCount);
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (batchInFlight)
                {
                    FinalizeInFlightBatchAfterFault(shard, shardKey, batch, walCommittedSet, failedRetryBuffer);
                    batchInFlight = false;
                }
                break;
            }
            catch (Exception ex)
            {
                // 磁盘满、fsync 失败、自动压缩失败或未恢复撕裂尾等本地 WAL 异常隔离：
                // 先核销已写入提交检查点的事件，再将在途批次剩余未提交记录按原顺序退回队首，随后指数退避重试，绝不静默丢批或杀死投递泵
                var requeued = 0;
                var finalized = 0;
                if (batchInFlight)
                {
                    finalized = walCommittedSet.Count;
                    requeued = FinalizeInFlightBatchAfterFault(shard, shardKey, batch, walCommittedSet, failedRetryBuffer);
                    batchInFlight = false;
                }

                var failCount = Interlocked.Increment(ref shard.ConsecutiveFailures);
                Interlocked.Increment(ref shard.TotalFailures);
                Interlocked.Increment(ref _totalFailures);
                var errMsg = $"{ex.GetType().Name}: {ex.Message}";
                Volatile.Write(ref shard.LastError, errMsg);
                Volatile.Write(ref _lastError, errMsg);
                _logger.LogError(
                    ex,
                    "[WalOutboxRelay] Local WAL operation failed for shard {ShardIndex} key {ShardKey} (finalized={Finalized}, requeued={Requeued}, consecutiveFailures={FailCount}); backing off before retry.",
                    shard.ShardIndex, shardKey, finalized, requeued, failCount);
                try
                {
                    await Task.Delay(ComputeBackoffMs(failCount), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 本地 WAL 操作异常后落定在途批次：已写入提交检查点的事件立即核销，其余记录按原始顺序退回队首等待重试。
    /// </summary>
    /// <returns>退回队首的未提交记录条数。</returns>
    private int FinalizeInFlightBatchAfterFault(
        ShardState shard,
        long shardKey,
        List<WalOutboxRecord> batch,
        HashSet<long> walCommittedSet,
        List<WalOutboxRecord> retryBuffer)
    {
        retryBuffer.Clear();
        for (var i = 0; i < batch.Count; i++)
        {
            if (!walCommittedSet.Contains(batch[i].EventId))
            {
                retryBuffer.Add(batch[i]);
            }
        }

        CommitBatchOutcomeLocked(shard, shardKey, walCommittedSet, retryBuffer);
        return retryBuffer.Count;
    }

    private static int GetHeadKeyPendingCount(ShardState shard)
    {
        lock (shard.QueueLock)
        {
            while (shard.KeyTurnQueue.Count > 0)
            {
                var headKey = shard.KeyTurnQueue.Peek();
                if (shard.KeyQueues.TryGetValue(headKey, out var kq) && kq.Count > 0)
                {
                    return kq.Count;
                }
                shard.KeyTurnQueue.Dequeue();
                shard.ActiveKeysInTurnQueue.Remove(headKey);
            }
            return 0;
        }
    }

    private static bool TryDequeueShardBatch(ShardState shard, int maxCount, out long shardKey, List<WalOutboxRecord> dst)
    {
        lock (shard.QueueLock)
        {
            while (shard.KeyTurnQueue.Count > 0)
            {
                shardKey = shard.KeyTurnQueue.Dequeue();
                if (shard.KeyQueues.TryGetValue(shardKey, out var kq) && kq.Count > 0)
                {
                    kq.DequeueBatch(maxCount, dst);
                    if (kq.Count > 0)
                    {
                        shard.KeyTurnQueue.Enqueue(shardKey);
                    }
                    else
                    {
                        shard.ActiveKeysInTurnQueue.Remove(shardKey);
                    }
                    return dst.Count > 0;
                }

                shard.ActiveKeysInTurnQueue.Remove(shardKey);
            }

            shardKey = 0;
            dst.Clear();
            return false;
        }
    }

    private static void RequeueBatchFront(ShardState shard, long shardKey, List<WalOutboxRecord> batch)
    {
        lock (shard.QueueLock)
        {
            if (!shard.KeyQueues.TryGetValue(shardKey, out var kq))
            {
                kq = new KeyPendingQueue();
                shard.KeyQueues[shardKey] = kq;
            }

            kq.PushFrontRange(batch);
            if (shard.ActiveKeysInTurnQueue.Add(shardKey))
            {
                shard.KeyTurnQueue.Enqueue(shardKey);
            }
        }
    }

    private void CommitBatchOutcomeLocked(
        ShardState shard,
        long shardKey,
        HashSet<long> committedSet,
        List<WalOutboxRecord> failedRetryBuffer)
    {
        var removedCount = 0;
        lock (shard.QueueLock)
        {
            foreach (var id in committedSet)
            {
                if (shard.PendingIds.Remove(id))
                {
                    removedCount++;
                }
            }

            if (failedRetryBuffer.Count > 0)
            {
                if (!shard.KeyQueues.TryGetValue(shardKey, out var kq))
                {
                    kq = new KeyPendingQueue();
                    shard.KeyQueues[shardKey] = kq;
                }

                kq.PushFrontRange(failedRetryBuffer);
                if (shard.ActiveKeysInTurnQueue.Add(shardKey))
                {
                    shard.KeyTurnQueue.Enqueue(shardKey);
                }
            }
            else if (shard.KeyQueues.TryGetValue(shardKey, out var kq) && kq.Count == 0)
            {
                shard.KeyQueues.Remove(shardKey);
            }
        }

        if (removedCount > 0 && Interlocked.Add(ref _totalPendingCount, -removedCount) == 0)
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _totalPendingCount) == 0 && _idleWaiterTcs is not null)
                {
                    _idleWaiterTcs.TrySetResult(true);
                    _idleWaiterTcs = null;
                }
            }
        }
    }

    private int ComputeBackoffMs(int consecutiveFailures)
    {
        var shift = Math.Clamp(consecutiveFailures - 1, 0, 20);
        var raw = (long)_initialBackoffMs << shift;
        return (int)Math.Min(raw, _maxBackoffMs);
    }
}
