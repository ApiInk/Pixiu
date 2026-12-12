using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Persistence;

/// <summary>
/// <see cref="WalOutboxRelay"/> 后台限速投递泵的批大小、令牌桶限流与失败退避配置。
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
    /// 是否强制在每批事件跨网投递前及提交检查点后执行批量 <c>fsync</c>（当底层 <see cref="IWalOutbox.DurabilityMode"/> 为 <see cref="WalDurabilityMode.GroupCommit"/> 时自动开启）。
    /// </summary>
    public bool ForceGroupCommitFsync { get; set; }
}

/// <summary>
/// <see cref="WalOutboxRelay"/> 的只读运行态观测指标快照。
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
/// 通用崩溃安全 WAL 发件箱后台限速投递泵，衔接本地 <see cref="IWalOutbox"/> 与异步远程消费端（例如 <c>OuterPlaneBridge</c>）。
/// </summary>
/// <remarks>
/// 工作流水线：
/// <list type="number">
/// <item><description>启动调用 <see cref="Start"/> 时自动执行 <see cref="IWalOutbox.RecoverUncommitted"/> 恢复上次异常退出的未提交记录。</description></item>
/// <item><description>按 <see cref="WalOutboxRecord.SceneId"/> 公平分片聚合，受 <see cref="WalOutboxRelayOptions.MaxBatchSize"/> 与令牌桶 <see cref="WalOutboxRelayOptions.MaxEventsPerSecond"/> 限速分批投递。</description></item>
/// <item><description>严格依据下游返回的 <c>committedEventIds</c> 调用 <see cref="IWalOutbox.MarkCommitted"/> 推进本地 WAL 检查点（推动分段删段或单文件压缩）。</description></item>
/// <item><description>发生整批失败或部分提交时保持场景内严格 FIFO 因果顺序将未确认记录退回队首，按指数退避重试直至成功或优雅停机。</description></item>
/// </list>
/// </remarks>
public sealed class WalOutboxRelay : IAsyncDisposable
{
    private sealed class ScenePendingQueue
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

    private readonly IWalOutbox _wal;
    private readonly Func<long, IReadOnlyList<WalOutboxRecord>, CancellationToken, ValueTask<long[]>> _deliverBatchAsync;
    private readonly int _maxBatchSize;
    private readonly int _maxEventsPerSecond;
    private readonly int _burstCapacity;
    private readonly int _initialBackoffMs;
    private readonly int _maxBackoffMs;
    private readonly bool _groupCommitFsync;
    private readonly ILogger _logger;
    private readonly Action<long, IReadOnlyList<WalOutboxRecord>, Exception>? _onBatchFailed;

    private readonly Lock _queueLock = new();
    private readonly Dictionary<long, ScenePendingQueue> _sceneQueues = new();
    private readonly Queue<long> _sceneTurnQueue = new();
    private readonly HashSet<long> _activeSceneInTurnQueue = new();
    private readonly HashSet<long> _pendingIds = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private TaskCompletionSource<bool>? _idleWaiterTcs;

    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private bool _started;
    private bool _stopping;
    private bool _disposed;

    private long _totalRecovered;
    private int _recoveredCorruptedTailRecords;
    private int _recoveredMidFileCorruptedRecords;
    private long _pumpIterations;
    private long _totalBatchesAttempted;
    private long _totalEventsCommitted;
    private long _totalFailures;
    private int _consecutiveFailures;
    private string? _lastError;

    /// <summary>当前待投递与重试队列中的未提交事件数（<c>PendingCount == 0</c> 代表已全部持久化并提交检查点）。</summary>
    public int PendingCount
    {
        get
        {
            lock (_queueLock)
            {
                return _pendingIds.Count;
            }
        }
    }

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

    /// <summary>累计发起的批次投递次数。</summary>
    public long TotalBatchesAttempted => Volatile.Read(ref _totalBatchesAttempted);

    /// <summary>累计被下游确认并回写本地 WAL <c>MarkCommitted</c> 的事件条数。</summary>
    public long TotalEventsCommitted => Volatile.Read(ref _totalEventsCommitted);

    /// <summary>累计遭遇整批异常或部分提交失败的重试次数。</summary>
    public long TotalFailures => Volatile.Read(ref _totalFailures);

    /// <summary>当前连续失败次数（遇到完整成功批次后清零）。</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <summary>
    /// 构造通用后台 WAL 限速投递泵。
    /// </summary>
    /// <param name="wal">本地崩溃安全 WAL 发件箱（支持 <see cref="FileWalOutbox"/> 与 <see cref="SegmentedWalOutbox"/>）。</param>
    /// <param name="deliverBatchAsync">按 <c>SceneId</c> 分批投递的异步回调，返回已确认提交的事件 ID 数组。</param>
    /// <param name="options">限流与重试配置（为 <see langword="null"/> 时使用默认生产配置）。</param>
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
        _maxEventsPerSecond = opts.MaxEventsPerSecond;
        if (opts.BurstCapacity > 0)
        {
            _burstCapacity = opts.BurstCapacity;
        }
        else if (_maxEventsPerSecond > 0)
        {
            _burstCapacity = Math.Max(1, Math.Min(_maxBatchSize, _maxEventsPerSecond));
        }
        else
        {
            _burstCapacity = _maxBatchSize;
        }

        _initialBackoffMs = Math.Max(10, opts.InitialBackoffMs);
        _maxBackoffMs = Math.Max(_initialBackoffMs, opts.MaxBackoffMs);
        _groupCommitFsync = opts.ForceGroupCommitFsync || wal.DurabilityMode == WalDurabilityMode.GroupCommit;
        _logger = logger ?? NullLogger.Instance;
        _onBatchFailed = onBatchFailed;
    }

    /// <summary>
    /// 执行启动期崩溃恢复（调用 <see cref="IWalOutbox.RecoverUncommitted"/>）并启动后台限速投递协程（幂等）。
    /// </summary>
    public void Start()
    {
        lock (_queueLock)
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

            var added = 0;
            for (var i = 0; i < recovered.Count; i++)
            {
                if (EnqueueLocked(recovered[i]))
                {
                    added++;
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
            _pumpTask = RunPumpLoopAsync(_cts.Token);

            if (added > 0 && _signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// 原子追加一条事件到本地 WAL 并立即通知后台投递泵异步发送。
    /// </summary>
    /// <param name="rec">待持久化并投递的领域事件。</param>
    public void Publish(in WalOutboxRecord rec)
    {
        lock (_queueLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _stopping, this);
            _wal.Append(in rec);
            if (EnqueueLocked(in rec) && _signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// 若调用方已自行向 <see cref="IWalOutbox.Append"/> 写入记录，可通过本方法通知投递泵将其纳入投递队列（按 <c>EventId</c> 自动去重）。
    /// </summary>
    /// <param name="rec">已在本地 WAL 落盘的领域事件。</param>
    public void Enqueue(in WalOutboxRecord rec)
    {
        lock (_queueLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _stopping, this);
            if (EnqueueLocked(in rec) && _signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// 获取当前投递泵的实时观测指标快照。
    /// </summary>
    public WalOutboxRelayMetrics GetMetrics()
    {
        lock (_queueLock)
        {
            return new WalOutboxRelayMetrics(
                _pendingIds.Count,
                TotalRecovered,
                RecoveredCorruptedTailRecords,
                TotalBatchesAttempted,
                TotalEventsCommitted,
                TotalFailures,
                ConsecutiveFailures,
                Volatile.Read(ref _lastError));
        }
    }

    /// <summary>
    /// 异步等待当前队列中的所有待投递记录全部收到下游确认并完成本地 <see cref="IWalOutbox.MarkCommitted"/>。
    /// </summary>
    /// <param name="timeout">最大等待时长。</param>
    /// <param name="ct">外部取消令牌。</param>
    /// <returns>若在超时前排空则返回 <see langword="true"/>；超时返回 <see langword="false"/>。</returns>
    public async ValueTask<bool> DrainAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        Task waitTask;
        lock (_queueLock)
        {
            if (_pendingIds.Count == 0)
            {
                return true;
            }

            _idleWaiterTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _idleWaiterTcs.Task;
        }

        if (timeout <= TimeSpan.Zero)
        {
            lock (_queueLock)
            {
                return _pendingIds.Count == 0;
            }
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
    /// 停止接收新事件、在 <paramref name="drainTimeout"/> 预算内尽量排空剩余队列，随后停止后台投递协程。
    /// </summary>
    public async ValueTask StopAsync(TimeSpan? drainTimeout = null)
    {
        Task? pumpTask;
        CancellationTokenSource? cts;

        lock (_queueLock)
        {
            if (!_started || _disposed)
            {
                return;
            }
            _stopping = true;
            pumpTask = _pumpTask;
            cts = _cts;
        }

        if (drainTimeout is { } budget && budget > TimeSpan.Zero)
        {
            await DrainAsync(budget).ConfigureAwait(false);
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (pumpTask is not null)
        {
            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }
        }

        await StopAsync(TimeSpan.Zero).ConfigureAwait(false);

        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stopping = true;
            _cts?.Dispose();
            _cts = null;
            _pumpTask = null;
            _signal.Dispose();
            _idleWaiterTcs?.TrySetCanceled();
        }
    }

    private bool EnqueueLocked(in WalOutboxRecord rec)
    {
        if (!_pendingIds.Add(rec.EventId))
        {
            return false;
        }

        if (!_sceneQueues.TryGetValue(rec.SceneId, out var sq))
        {
            sq = new ScenePendingQueue();
            _sceneQueues[rec.SceneId] = sq;
        }

        sq.EnqueueTail(in rec);
        if (_activeSceneInTurnQueue.Add(rec.SceneId))
        {
            _sceneTurnQueue.Enqueue(rec.SceneId);
        }

        return true;
    }

    private async Task RunPumpLoopAsync(CancellationToken ct)
    {
        var batch = new List<WalOutboxRecord>(_maxBatchSize);
        var failedRetryBuffer = new List<WalOutboxRecord>(_maxBatchSize);
        var committedSet = new HashSet<long>();
        // 已成功写入本地 WAL 提交检查点（MarkCommitted 未抛异常）的在途批次事件 ID
        var walCommittedSet = new HashSet<long>();

        // 在途批次追踪：自 TryDequeueSceneBatch 出队起至 CommitBatchOutcomeLocked / RequeueBatchFront 落定为止
        var batchInFlight = false;
        long sceneId = 0;

        double tokens = _burstCapacity;
        var lastTicks = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _pumpIterations);
            try
            {
                // 以真实场景队列状态（而非 _pendingIds）判定是否有可出队工作，避免在途/异常残留 ID 导致无 await 热自旋
                if (GetHeadScenePendingCount() == 0)
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                // 令牌桶限速控制（带批量聚合：积压期间尽量攒满 100ms 预算内的一整批再发包，避免退化为逐条 1 事件小包轰炸）
                var allowedCount = _maxBatchSize;
                if (_maxEventsPerSecond > 0)
                {
                    var headPending = GetHeadScenePendingCount();
                    var desired = Math.Min(_maxBatchSize, Math.Max(1, headPending));
                    var windowCap = Math.Max(1, (int)Math.Ceiling(_maxEventsPerSecond * 0.10));
                    var targetTokens = Math.Clamp(Math.Min(desired, windowCap), 1, _burstCapacity);

                    var nowTicks = Stopwatch.GetTimestamp();
                    var elapsedSec = Stopwatch.GetElapsedTime(lastTicks, nowTicks).TotalSeconds;
                    lastTicks = nowTicks;
                    tokens = Math.Min(_burstCapacity, tokens + elapsedSec * _maxEventsPerSecond);

                    if (tokens < targetTokens)
                    {
                        var waitMs = Math.Max(1, (int)Math.Ceiling((targetTokens - tokens) * 1000.0 / _maxEventsPerSecond));
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    allowedCount = Math.Min(_maxBatchSize, Math.Max(1, (int)Math.Floor(tokens)));
                }

                if (!TryDequeueSceneBatch(allowedCount, out sceneId, batch))
                {
                    // 防御性让渡：队列状态瞬时不一致时等待新信号或短暂超时，绝不无 await 空转
                    _ = await _signal.WaitAsync(50, ct).ConfigureAwait(false);
                    continue;
                }

                batchInFlight = true;
                committedSet.Clear();
                failedRetryBuffer.Clear();
                walCommittedSet.Clear();

                if (_maxEventsPerSecond > 0)
                {
                    tokens = Math.Max(0.0, tokens - batch.Count);
                }

                Interlocked.Increment(ref _totalBatchesAttempted);

                if (_groupCommitFsync)
                {
                    // GroupCommit 屏障：确保本批次所有待跨网发送的事件记录均已物理 fsync 落盘
                    _wal.Flush(flushToDisk: true);
                }

                long[]? committedIds;
                try
                {
                    committedIds = await _deliverBatchAsync(sceneId, batch, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    RequeueBatchFront(sceneId, batch);
                    batchInFlight = false;
                    break;
                }
                catch (Exception ex)
                {
                    RequeueBatchFront(sceneId, batch);
                    batchInFlight = false;
                    var failCount = Interlocked.Increment(ref _consecutiveFailures);
                    Interlocked.Increment(ref _totalFailures);
                    Volatile.Write(ref _lastError, ex.Message);

                    _logger.LogWarning(
                        ex,
                        "[WalOutboxRelay] Batch delivery failed for scene {SceneId} (count={Count}, consecutiveFailures={FailCount}).",
                        sceneId, batch.Count, failCount);

                    try { _onBatchFailed?.Invoke(sceneId, batch, ex); } catch { /* 隔离监控回调异常 */ }

                    var backoffMs = ComputeBackoffMs(failCount);
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                    continue;
                }

                // 标记已确认提交的事件为 Committed 并在队中核销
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
                        _wal.MarkCommitted(rec.EventId);
                        walCommittedSet.Add(rec.EventId);
                        Interlocked.Increment(ref _totalEventsCommitted);
                    }
                    else
                    {
                        failedRetryBuffer.Add(rec);
                    }
                }

                if (_groupCommitFsync && committedSet.Count > 0)
                {
                    _wal.Flush(flushToDisk: true);
                }

                CommitBatchOutcomeLocked(sceneId, walCommittedSet, failedRetryBuffer);
                batchInFlight = false;

                if (failedRetryBuffer.Count == 0)
                {
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                }
                else
                {
                    var failCount = Interlocked.Increment(ref _consecutiveFailures);
                    Interlocked.Increment(ref _totalFailures);
                    var msg = $"Partial or empty commit on scene {sceneId}: committed={batch.Count - failedRetryBuffer.Count}/{batch.Count}";
                    Volatile.Write(ref _lastError, msg);

                    var backoffMs = ComputeBackoffMs(failCount);
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (batchInFlight)
                {
                    FinalizeInFlightBatchAfterFault(sceneId, batch, walCommittedSet, failedRetryBuffer);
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
                    requeued = FinalizeInFlightBatchAfterFault(sceneId, batch, walCommittedSet, failedRetryBuffer);
                    batchInFlight = false;
                }

                var failCount = Interlocked.Increment(ref _consecutiveFailures);
                Interlocked.Increment(ref _totalFailures);
                Volatile.Write(ref _lastError, $"{ex.GetType().Name}: {ex.Message}");
                _logger.LogError(
                    ex,
                    "[WalOutboxRelay] Local WAL operation failed for scene {SceneId} (finalized={Finalized}, requeued={Requeued}, consecutiveFailures={FailCount}); backing off before retry.",
                    sceneId, finalized, requeued, failCount);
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
    /// 本地 WAL 操作异常后落定在途批次：已写入提交检查点的事件立即核销，其余记录按原始顺序退回场景队首等待重试。
    /// </summary>
    /// <returns>退回队首的未提交记录条数。</returns>
    private int FinalizeInFlightBatchAfterFault(
        long sceneId,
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

        CommitBatchOutcomeLocked(sceneId, walCommittedSet, retryBuffer);
        return retryBuffer.Count;
    }

    private int GetHeadScenePendingCount()
    {
        lock (_queueLock)
        {
            while (_sceneTurnQueue.Count > 0)
            {
                var headScene = _sceneTurnQueue.Peek();
                if (_sceneQueues.TryGetValue(headScene, out var sq) && sq.Count > 0)
                {
                    return sq.Count;
                }
                _sceneTurnQueue.Dequeue();
                _activeSceneInTurnQueue.Remove(headScene);
            }
            return 0;
        }
    }

    private bool TryDequeueSceneBatch(int maxCount, out long sceneId, List<WalOutboxRecord> dst)
    {
        lock (_queueLock)
        {
            while (_sceneTurnQueue.Count > 0)
            {
                sceneId = _sceneTurnQueue.Dequeue();
                if (_sceneQueues.TryGetValue(sceneId, out var sq) && sq.Count > 0)
                {
                    sq.DequeueBatch(maxCount, dst);
                    if (sq.Count > 0)
                    {
                        _sceneTurnQueue.Enqueue(sceneId);
                    }
                    else
                    {
                        _activeSceneInTurnQueue.Remove(sceneId);
                    }
                    return dst.Count > 0;
                }

                _activeSceneInTurnQueue.Remove(sceneId);
            }

            sceneId = 0;
            dst.Clear();
            return false;
        }
    }

    private void RequeueBatchFront(long sceneId, List<WalOutboxRecord> batch)
    {
        lock (_queueLock)
        {
            if (!_sceneQueues.TryGetValue(sceneId, out var sq))
            {
                sq = new ScenePendingQueue();
                _sceneQueues[sceneId] = sq;
            }

            sq.PushFrontRange(batch);
            if (_activeSceneInTurnQueue.Add(sceneId))
            {
                _sceneTurnQueue.Enqueue(sceneId);
            }
        }
    }

    private void CommitBatchOutcomeLocked(
        long sceneId,
        HashSet<long> committedSet,
        List<WalOutboxRecord> failedRetryBuffer)
    {
        lock (_queueLock)
        {
            foreach (var id in committedSet)
            {
                _pendingIds.Remove(id);
            }

            if (failedRetryBuffer.Count > 0)
            {
                if (!_sceneQueues.TryGetValue(sceneId, out var sq))
                {
                    sq = new ScenePendingQueue();
                    _sceneQueues[sceneId] = sq;
                }

                sq.PushFrontRange(failedRetryBuffer);
                if (_activeSceneInTurnQueue.Add(sceneId))
                {
                    _sceneTurnQueue.Enqueue(sceneId);
                }
            }
            else if (_sceneQueues.TryGetValue(sceneId, out var sq) && sq.Count == 0)
            {
                _sceneQueues.Remove(sceneId);
            }

            if (_pendingIds.Count == 0)
            {
                _idleWaiterTcs?.TrySetResult(true);
                _idleWaiterTcs = null;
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
