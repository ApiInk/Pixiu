using System.Collections.Concurrent;

namespace Pixiu.Persistence;

/// <summary>
/// 批量持久化存储后端对单条变更记录的写入执行状态。
/// </summary>
public enum StorageWriteStatus : byte
{
    /// <summary>
    /// 写入持久化成功。
    /// </summary>
    Ok = 0,

    /// <summary>
    /// CAS 乐观锁版本或围栏纪元冲突（例如已被更高纪元节点接管），属于不可重试的逻辑冲突，将直接转入死信回调。
    /// </summary>
    VersionConflict = 1,

    /// <summary>
    /// 暂时性存储故障（例如网络抖动、数据库超时或锁等待），在未超过最大重试次数前将自动重新入队重试。
    /// </summary>
    TransientError = 2,
}

/// <summary>
/// 携带单调版本号、围栏纪元与重试计数的待持久化状态变更记录。
/// </summary>
/// <typeparam name="TKey">实体主键类型。</typeparam>
/// <typeparam name="TState">待落盘的不可变状态快照类型。</typeparam>
/// <param name="Key">实体主键。</param>
/// <param name="Snapshot">需要持久化的最新状态快照。</param>
/// <param name="Version">同一围栏纪元内单调递增的数据版本号。</param>
/// <param name="FencingEpoch">节点归属围栏纪元号，用于防止脑裂旧节点覆盖新节点数据。</param>
/// <param name="RetryCount">该条目因暂时性错误已被重新入队重试的次数。</param>
public readonly record struct VersionedMutation<TKey, TState>(
    TKey Key,
    TState Snapshot,
    long Version,
    long FencingEpoch,
    int RetryCount);

/// <summary>
/// 批量持久化存储后端抽象接口（可对接 PostgreSQL、MySQL、MongoDB、Redis 或对象存储）。
/// </summary>
/// <typeparam name="TKey">实体主键类型。</typeparam>
/// <typeparam name="TState">状态快照类型。</typeparam>
public interface IBatchStorageBackend<TKey, TState> where TKey : notnull
{
    /// <summary>
    /// 异步批量持久化一组带版本与围栏纪元的状态变更记录，并返回与输入批次逐一对应的写入状态数组。
    /// </summary>
    /// <param name="batch">本次待落盘的状态变更批次。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>与 <paramref name="batch"/> 索引一一对应的 <see cref="StorageWriteStatus"/> 状态结果数组。</returns>
    ValueTask<StorageWriteStatus[]> SaveBatchAsync(
        IReadOnlyList<VersionedMutation<TKey, TState>> batch,
        CancellationToken ct);
}

/// <summary>
/// 异步写回引擎（<see cref="WriteBehindStore{TKey, TState}"/>）的运行态监控指标快照。
/// </summary>
/// <param name="PendingDirtyCount">当前仍在内存中等待刷盘的脏键数量。</param>
/// <param name="TotalMarkDirtyCalls">累计调用 <see cref="WriteBehindStore{TKey, TState}.MarkDirty"/> 的总次数。</param>
/// <param name="TotalCoalescedOverwrites">同一刷盘周期内因高频修改同一主键而被内存合并覆盖掉的冗余写入次数。</param>
/// <param name="TotalBatchesFlushed">累计成功完成后端调用的落盘批次数。</param>
/// <param name="TotalItemsPersisted">累计成功持久化落盘的记录总条数。</param>
/// <param name="TotalVersionConflicts">累计拦截的过期版本/围栏纪元冲突总次数（含内存侧与后端侧）。</param>
/// <param name="TotalRetries">累计因暂时性错误触发的重新入队重试总次数。</param>
/// <param name="TotalDeadLetters">累计因版本冲突或重试耗尽而移交死信回调的记录总条数。</param>
public readonly record struct WriteBehindMetrics(
    int PendingDirtyCount,
    long TotalMarkDirtyCalls,
    long TotalCoalescedOverwrites,
    long TotalBatchesFlushed,
    long TotalItemsPersisted,
    long TotalVersionConflicts,
    long TotalRetries,
    long TotalDeadLetters);

/// <summary>
/// 通用异步写回（Write-Behind）脏数据合并持久化引擎（100% NativeAOT 兼容）。
/// </summary>
/// <typeparam name="TKey">实体主键类型。</typeparam>
/// <typeparam name="TState">不可变状态快照类型。</typeparam>
/// <remarks>
/// 专为高并发游戏服务端角色存档与状态落库设计：
/// <list type="bullet">
/// <item><description>高频游戏主线程通过 <see cref="MarkDirty"/> 以 O(1) 非阻塞方式标记脏状态，永不阻塞于数据库 I/O。</description></item>
/// <item><description>单个刷盘窗口内对同一主键的多次变更自动在内存中合并（Dirty-Coalescing），仅保留最新快照与最高版本号，大幅削减数据库写放大。</description></item>
/// <item><description>在内存合并与后端写入两层均贯彻 <c>FencingEpoch + Version</c> CAS 围栏语义，杜绝脑裂旧节点脏覆盖。</description></item>
/// <item><description>对暂时性故障自动重试至上限，对不可恢复错误或版本冲突回调死信处理器（Dead-Letter）。</description></item>
/// <item><description>停服时通过 <see cref="DrainAsync"/> 排空全部残余脏数据，实现零数据丢失的优雅关闭。</description></item>
/// </list>
/// </remarks>
public sealed class WriteBehindStore<TKey, TState> : IAsyncDisposable where TKey : notnull
{
    private readonly IBatchStorageBackend<TKey, TState> _backend;
    private readonly int _flushIntervalMs;
    private readonly int _maxBatchSize;
    private readonly int _maxRetries;
    private readonly Action<VersionedMutation<TKey, TState>, StorageWriteStatus>? _onDeadLetter;

    private readonly ConcurrentDictionary<TKey, VersionedMutation<TKey, TState>> _dirty = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private Task? _flushTask;
    private int _disposed;

    private long _totalMarkDirty;
    private long _totalCoalesced;
    private long _totalBatches;
    private long _totalPersisted;
    private long _totalConflicts;
    private long _totalRetries;
    private long _totalDeadLetters;

    /// <summary>
    /// 初始化异步写回脏合并持久化引擎。
    /// </summary>
    /// <param name="backend">实际执行批量存储落盘的后端实现。</param>
    /// <param name="flushIntervalMs">后台定时刷盘周期（毫秒，自动钳制在 10–60000 之间），默认 500 毫秒。</param>
    /// <param name="maxBatchSize">单次批量提交给后端的最大脏键条数（自动钳制在 1–10000 之间），默认 256。</param>
    /// <param name="maxRetries">单条记录遇到暂时性错误时的最大重试次数（自动钳制在 0–20 之间），默认 3。</param>
    /// <param name="onDeadLetter">当记录发生不可重试的版本冲突或重试耗尽时触发的可选死信回调。</param>
    public WriteBehindStore(
        IBatchStorageBackend<TKey, TState> backend,
        int flushIntervalMs = 500,
        int maxBatchSize = 256,
        int maxRetries = 3,
        Action<VersionedMutation<TKey, TState>, StorageWriteStatus>? onDeadLetter = null)
    {
        _backend = backend;
        _flushIntervalMs = Math.Clamp(flushIntervalMs, 10, 60_000);
        _maxBatchSize = Math.Clamp(maxBatchSize, 1, 10_000);
        _maxRetries = Math.Clamp(maxRetries, 0, 20);
        _onDeadLetter = onDeadLetter;
    }

    /// <summary>
    /// 启动后台定时周期刷盘循环（幂等调用）。
    /// </summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _flushTask ??= RunFlushLoopAsync(_cts.Token);
    }

    /// <summary>
    /// 以 O(1) 非阻塞方式标记指定主键为脏状态，并在内存中合并同一主键尚未刷盘的较旧变更。
    /// </summary>
    /// <param name="key">实体主键。</param>
    /// <param name="snapshot">最新的不可变状态快照。</param>
    /// <param name="version">当前围栏纪元下的单调递增版本号。</param>
    /// <param name="fencingEpoch">当前节点持有的归属围栏纪元号。</param>
    /// <returns>若成功入队或合并更新返回 <see langword="true"/>；若传入的 <paramref name="fencingEpoch"/> 或 <paramref name="version"/> 落后于队列中已存在的较新变更，则拒绝并返回 <see langword="false"/>。</returns>
    public bool MarkDirty(TKey key, TState snapshot, long version, long fencingEpoch)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _totalMarkDirty);
        var incoming = new VersionedMutation<TKey, TState>(key, snapshot, version, fencingEpoch, 0);

        while (true)
        {
            if (!_dirty.TryGetValue(key, out var existing))
            {
                if (_dirty.TryAdd(key, incoming)) return true;
                continue;
            }

            // 围栏纪元与单调版本保护：严禁在内存中用过期纪元或更低版本覆盖已入队的较新状态
            if (incoming.FencingEpoch < existing.FencingEpoch ||
                (incoming.FencingEpoch == existing.FencingEpoch && incoming.Version < existing.Version))
            {
                Interlocked.Increment(ref _totalConflicts);
                return false;
            }

            if (_dirty.TryUpdate(key, incoming, existing))
            {
                Interlocked.Increment(ref _totalCoalesced);
                return true;
            }
        }
    }

    /// <summary>
    /// 立即摘取至多 <c>maxBatchSize</c> 条待刷盘脏记录并提交至存储后端执行一次批量落盘。
    /// </summary>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>本批次实际持久化成功的记录条数。</returns>
    public async ValueTask<int> FlushNowAsync(CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_dirty.IsEmpty) return 0;

            var batch = new List<VersionedMutation<TKey, TState>>(Math.Min(_dirty.Count, _maxBatchSize));
            foreach (var kv in _dirty)
            {
                if (batch.Count >= _maxBatchSize) break;
                if (_dirty.TryRemove(new KeyValuePair<TKey, VersionedMutation<TKey, TState>>(kv.Key, kv.Value)))
                {
                    batch.Add(kv.Value);
                }
            }

            if (batch.Count == 0) return 0;

            StorageWriteStatus[] results;
            try
            {
                results = await _backend.SaveBatchAsync(batch, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消异常时将未完成落盘的批次重新放回脏队列，防止数据丢失
                RequeueBatchOnFailure(batch, isTransient: true);
                throw;
            }
            catch
            {
                RequeueBatchOnFailure(batch, isTransient: true);
                return 0;
            }

            Interlocked.Increment(ref _totalBatches);
            var persisted = 0;

            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                var status = i < results.Length ? results[i] : StorageWriteStatus.TransientError;

                switch (status)
                {
                    case StorageWriteStatus.Ok:
                        persisted++;
                        Interlocked.Increment(ref _totalPersisted);
                        break;

                    case StorageWriteStatus.VersionConflict:
                        Interlocked.Increment(ref _totalConflicts);
                        Interlocked.Increment(ref _totalDeadLetters);
                        NotifyDeadLetterSafe(in item, status);
                        break;

                    case StorageWriteStatus.TransientError:
                        if (item.RetryCount < _maxRetries)
                        {
                            var retried = item with { RetryCount = item.RetryCount + 1 };
                            if (_dirty.TryAdd(item.Key, retried))
                            {
                                Interlocked.Increment(ref _totalRetries);
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref _totalDeadLetters);
                            NotifyDeadLetterSafe(in item, status);
                        }
                        break;
                }
            }

            return persisted;
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private void RequeueBatchOnFailure(List<VersionedMutation<TKey, TState>> batch, bool isTransient)
    {
        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (isTransient && item.RetryCount < _maxRetries)
            {
                if (_dirty.TryAdd(item.Key, item with { RetryCount = item.RetryCount + 1 }))
                {
                    Interlocked.Increment(ref _totalRetries);
                }
            }
            else
            {
                Interlocked.Increment(ref _totalDeadLetters);
                NotifyDeadLetterSafe(in item, StorageWriteStatus.TransientError);
            }
        }
    }

    private void NotifyDeadLetterSafe(in VersionedMutation<TKey, TState> item, StorageWriteStatus status)
    {
        if (_onDeadLetter is null) return;
        try
        {
            _onDeadLetter(item, status);
        }
        catch
        {
            // 隔离调用方死信回调异常，严禁中断批次循环导致同批后续玩家资产静默丢失
        }
    }

    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_flushIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                while (!_dirty.IsEmpty && !ct.IsCancellationRequested)
                {
                    var flushed = await FlushNowAsync(ct).ConfigureAwait(false);
                    if (flushed == 0) break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机取消
        }
    }

    /// <summary>
    /// 停止后台定时刷盘任务并将内存中剩余的所有脏条目循环刷入持久化后端，确保优雅停服零数据丢失。
    /// </summary>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>表示全部残余脏数据排空完成的异步任务。</returns>
    public async ValueTask DrainAsync(CancellationToken ct = default)
    {
        try { _cts.Cancel(); } catch { }
        if (_flushTask is not null)
        {
            try { await _flushTask.ConfigureAwait(false); } catch { }
        }

        var maxPasses = (int)Math.Min(
            1_000_000L,
            Math.Max(128L, (((long)_dirty.Count + _maxBatchSize - 1) / _maxBatchSize + 1) * (_maxRetries + 2L) * 2L));
        for (var pass = 0; pass < maxPasses && !_dirty.IsEmpty && !ct.IsCancellationRequested; pass++)
        {
            var persisted = await FlushNowAsync(ct).ConfigureAwait(false);
            if (persisted == 0 && !_dirty.IsEmpty && !ct.IsCancellationRequested)
            {
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 获取写回存储引擎当前的累计运行指标快照。
    /// </summary>
    /// <returns>包含待刷脏数、合并覆盖数、落盘数、冲突数、重试数与死信数的 <see cref="WriteBehindMetrics"/>。</returns>
    public WriteBehindMetrics GetMetrics() => new(
        _dirty.Count,
        Volatile.Read(ref _totalMarkDirty),
        Volatile.Read(ref _totalCoalesced),
        Volatile.Read(ref _totalBatches),
        Volatile.Read(ref _totalPersisted),
        Volatile.Read(ref _totalConflicts),
        Volatile.Read(ref _totalRetries),
        Volatile.Read(ref _totalDeadLetters));

    /// <summary>
    /// 自动排空全部残余脏数据并释放内部定时器及同步原语资源。
    /// </summary>
    /// <returns>表示异步释放完成的任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DrainAsync().ConfigureAwait(false);
        _cts.Dispose();
        _flushLock.Dispose();
    }
}
