using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Id;

/// <summary>
/// 雪花 ID <c>WorkerId</c> 集群租约凭证快照。
/// </summary>
/// <param name="WorkerId">分配给当前节点的唯一编号（<c>0..MaxWorkerId</c>）。</param>
/// <param name="NodeId">持有该租约的逻辑节点唯一标识。</param>
/// <param name="LeaseEpoch">单调递增的租约代际围栏号（每次新分配或失联重获时递增，用于拦截僵尸旧进程的过期续租）。</param>
/// <param name="AcquiredUnixMs">首次获取该租约时的 UTC 毫秒时间戳。</param>
/// <param name="ExpiresUnixMs">当前租约过期的绝对 UTC 毫秒时间戳（超过该时刻未续租成功时生成器立即熔断停发 ID）。</param>
public readonly record struct SnowflakeWorkerLease(
    int WorkerId,
    string NodeId,
    long LeaseEpoch,
    long AcquiredUnixMs,
    long ExpiresUnixMs);

/// <summary>
/// 雪花 <c>WorkerId</c> 槽位完整持久化快照（包含隔离冷却截止时刻，用于控制面跨 Silo 故障切换恢复）。
/// </summary>
public readonly record struct SnowflakeWorkerLeaseSlotSnapshot(
    int WorkerId,
    string NodeId,
    long LeaseEpoch,
    long AcquiredUnixMs,
    long ExpiresUnixMs,
    long QuarantinedUntilUnixMs);

/// <summary>
/// 分布式雪花 <c>WorkerId</c> 租约分配与冲突检测契约（可由内存管理器、Orleans <c>IClusterDirectoryGrain</c>、Redis 或数据库实现）。
/// </summary>
public interface ISnowflakeWorkerIdLeaseProvider
{
    /// <summary>
    /// 为指定节点申请一个唯一的 <c>WorkerId</c> 租约（若指定 <paramref name="preferredWorkerId"/> 且启用 <paramref name="strictPreferred"/>，则在撞号冲突时立即拒绝返回 <see langword="null"/>）。
    /// </summary>
    ValueTask<SnowflakeWorkerLease?> TryAcquireLeaseAsync(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false,
        CancellationToken ct = default);

    /// <summary>
    /// 携带预期 <paramref name="leaseEpoch"/> 围栏续期已有租约；若租约已过期被回收或代际不匹配则返回 <see langword="null"/>。
    /// </summary>
    ValueTask<SnowflakeWorkerLease?> TryRenewLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        long ttlMs = 30_000,
        CancellationToken ct = default);

    /// <summary>
    /// 节点优雅停机时主动归还租约。
    /// </summary>
    ValueTask<bool> ReleaseLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        CancellationToken ct = default);
}

/// <summary>
/// 线程安全的集群级 <c>WorkerId</c> 租约分配器（内嵌于 <c>ClusterDirectoryGrain</c> 或单机测试控制面），
/// 内置启动撞号冲突检测、<c>LeaseEpoch</c> 代际围栏以及<b>非正常失联后的冷却隔离期（Quarantine Cooldown）</b>。
/// </summary>
/// <remarks>
/// 为什么必须设置非正常失联冷却隔离期（默认 10,000ms，大于 <c>MaxClockBackwardMs(5000ms) + MaxLogicalBorrowMs(1000ms)</c>）：
/// 假设节点 A 在发生网络分区前突发借用了未来 1000ms 的逻辑时间戳，随后因分区导致租约到期。
/// 隔离冷却期确保该 <c>WorkerId</c> 绝不会在物理时钟尚未越过节点 A 曾借用的最大逻辑时间戳前立即复用给节点 B，从数学上杜绝跨节点 ID 碰撞。
/// </remarks>
public sealed class InMemoryWorkerIdLeaseManager : ISnowflakeWorkerIdLeaseProvider
{
    private sealed class SlotState
    {
        public string NodeId = string.Empty;
        public long LeaseEpoch;
        public long AcquiredUnixMs;
        public long ExpiresUnixMs;
        public long QuarantinedUntilUnixMs;
    }

    private readonly object _sync = new();
    private readonly Dictionary<int, SlotState> _slots = new();
    private readonly Func<long> _clockMs;
    private readonly long _quarantineCooldownMs;
    private long _globalEpochCounter;

    /// <summary>获取失联过期槽位重新分配给其他节点前的强制冷却隔离时长（毫秒）。</summary>
    public long QuarantineCooldownMs => _quarantineCooldownMs;

    /// <summary>
    /// 初始化 <c>WorkerId</c> 租约管理器。
    /// </summary>
    /// <param name="quarantineCooldownMs">失联租约过期后禁止跨节点立即复用的冷却隔离窗口（默认 10,000ms）。</param>
    /// <param name="clockMsProvider">可选的毫秒时钟源（默认 UTC 系统时间，测试可注入可控时钟）。</param>
    public InMemoryWorkerIdLeaseManager(long quarantineCooldownMs = 10_000, Func<long>? clockMsProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quarantineCooldownMs);
        _quarantineCooldownMs = quarantineCooldownMs;
        _clockMs = clockMsProvider ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// 同步申请 <c>WorkerId</c> 租约（供 Orleans Grain 单线程上下文零开销直接调用）。
    /// </summary>
    public SnowflakeWorkerLease? TryAcquire(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (maxWorkerId < 0 || maxWorkerId > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWorkerId), "maxWorkerId must be within [0, 65535].");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ttlMs);

        var now = _clockMs();
        lock (_sync)
        {
            // 1. 若同一逻辑节点已持有槽位（例如重连或幂等重入），且未请求冲突的其他槽位，直接递进 Epoch 接管原槽位（自动围栏旧僵尸实例）
            foreach (var (existingId, slot) in _slots)
            {
                if (existingId <= maxWorkerId &&
                    string.Equals(slot.NodeId, nodeId, StringComparison.Ordinal) &&
                    (preferredWorkerId < 0 || preferredWorkerId == existingId))
                {
                    // 同 nodeId 重启无法与旧进程区分：租约过期后的强制隔离冷却同样适用，避免逻辑借位时间重叠导致 ID 撞号。
                    if (now >= slot.ExpiresUnixMs)
                    {
                        var quarantineUntil = Math.Max(slot.QuarantinedUntilUnixMs, slot.ExpiresUnixMs + _quarantineCooldownMs);
                        if (now < quarantineUntil) return null;
                    }

                    slot.LeaseEpoch = ++_globalEpochCounter;
                    slot.AcquiredUnixMs = now;
                    slot.ExpiresUnixMs = now + ttlMs;
                    slot.QuarantinedUntilUnixMs = 0;
                    return new SnowflakeWorkerLease(existingId, nodeId, slot.LeaseEpoch, slot.AcquiredUnixMs, slot.ExpiresUnixMs);
                }
            }

            // 2. 若指定了期望槽位（如静态配置冲突校验模式），检查期望槽位是否可用
            if (preferredWorkerId >= 0)
            {
                if (preferredWorkerId > maxWorkerId)
                {
                    return null;
                }

                if (CanAssignSlotLocked(preferredWorkerId, nodeId, now))
                {
                    return AssignSlotLocked(preferredWorkerId, nodeId, now, ttlMs);
                }

                if (strictPreferred)
                {
                    // 严格静态槽位冲突检测失败：已有其他存活节点或处于冷却隔离期的节点占用该 WorkerId！
                    return null;
                }
            }

            // 3. 自动扫描 [0..maxWorkerId] 分配第一个既未存活占用、也不在失联冷却隔离期内的空闲槽位
            for (var candidate = 0; candidate <= maxWorkerId; candidate++)
            {
                if (CanAssignSlotLocked(candidate, nodeId, now))
                {
                    return AssignSlotLocked(candidate, nodeId, now, ttlMs);
                }
            }

            return null;
        }
    }

    /// <summary>
    /// 同步续期指定节点的租约（校验 <c>NodeId</c>、<c>WorkerId</c>、<c>LeaseEpoch</c> 且当前尚未过期）。
    /// </summary>
    public SnowflakeWorkerLease? TryRenew(string nodeId, int workerId, long leaseEpoch, long ttlMs = 30_000)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || ttlMs <= 0) return null;

        var now = _clockMs();
        lock (_sync)
        {
            if (!_slots.TryGetValue(workerId, out var slot))
            {
                return null;
            }

            if (!string.Equals(slot.NodeId, nodeId, StringComparison.Ordinal) ||
                slot.LeaseEpoch != leaseEpoch ||
                now >= slot.ExpiresUnixMs)
            {
                return null;
            }

            slot.ExpiresUnixMs = now + ttlMs;
            return new SnowflakeWorkerLease(workerId, nodeId, slot.LeaseEpoch, slot.AcquiredUnixMs, slot.ExpiresUnixMs);
        }
    }

    /// <summary>
    /// 优雅主动释放租约（仅优雅停机且当前尚未过期时免除跨节点长冷却，但仍保留 <paramref name="graceCooldownMs"/> 的逻辑借位安全余量）。
    /// </summary>
    public bool Release(string nodeId, int workerId, long leaseEpoch, long graceCooldownMs = 1_000)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return false;

        var now = _clockMs();
        lock (_sync)
        {
            if (!_slots.TryGetValue(workerId, out var slot)) return false;
            if (!string.Equals(slot.NodeId, nodeId, StringComparison.Ordinal) || slot.LeaseEpoch != leaseEpoch)
            {
                return false;
            }

            slot.ExpiresUnixMs = now;
            slot.QuarantinedUntilUnixMs = now + Math.Max(0, graceCooldownMs);
            return true;
        }
    }

    /// <summary>
    /// 当控制面判定某节点心跳失联（僵尸驱逐）时，立即作废其租约并打入强制隔离冷却窗口。
    /// </summary>
    public int QuarantineNodeLeases(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return 0;

        var now = _clockMs();
        var count = 0;
        lock (_sync)
        {
            foreach (var (_, slot) in _slots)
            {
                if (string.Equals(slot.NodeId, nodeId, StringComparison.Ordinal) && slot.ExpiresUnixMs > now)
                {
                    slot.ExpiresUnixMs = now;
                    slot.QuarantinedUntilUnixMs = now + _quarantineCooldownMs;
                    slot.LeaseEpoch = ++_globalEpochCounter; // 递增 Epoch 使旧节点恢复网络后的迟到续租全部失效
                    count++;
                }
            }
        }
        return count;
    }

    /// <inheritdoc />
    public ValueTask<SnowflakeWorkerLease?> TryAcquireLeaseAsync(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false,
        CancellationToken ct = default) =>
        ValueTask.FromResult(TryAcquire(nodeId, maxWorkerId, ttlMs, preferredWorkerId, strictPreferred));

    /// <inheritdoc />
    public ValueTask<SnowflakeWorkerLease?> TryRenewLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        long ttlMs = 30_000,
        CancellationToken ct = default) =>
        ValueTask.FromResult(TryRenew(nodeId, workerId, leaseEpoch, ttlMs));

    /// <inheritdoc />
    public ValueTask<bool> ReleaseLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        CancellationToken ct = default) =>
        ValueTask.FromResult(Release(nodeId, workerId, leaseEpoch));

    private bool CanAssignSlotLocked(int workerId, string requestingNodeId, long now)
    {
        if (!_slots.TryGetValue(workerId, out var slot))
        {
            return true;
        }

        // 租约仍在有效期内：禁止分配给其他节点
        if (now < slot.ExpiresUnixMs)
        {
            return string.Equals(slot.NodeId, requestingNodeId, StringComparison.Ordinal);
        }

        // 租约已自然过期但尚未登记隔离截止时间：按“过期时刻 + 冷却窗口”计算隔离截止时刻
        var effectiveQuarantineUntil = Math.Max(slot.QuarantinedUntilUnixMs, slot.ExpiresUnixMs + _quarantineCooldownMs);
        // 同 nodeId 的新进程无法与旧进程区分，冷却期内同样禁止复用，避免逻辑借位区间重叠导致 ID 撞号。
        if (now < effectiveQuarantineUntil)
        {
            return false;
        }

        return true;
    }

    private SnowflakeWorkerLease AssignSlotLocked(int workerId, string nodeId, long now, long ttlMs)
    {
        if (!_slots.TryGetValue(workerId, out var slot))
        {
            slot = new SlotState();
            _slots[workerId] = slot;
        }

        // 若当前节点还曾持有其他已过期的旧槽位，清理其 NodeId 绑定以避免后续重连歧义
        foreach (var (id, other) in _slots)
        {
            if (id != workerId && string.Equals(other.NodeId, nodeId, StringComparison.Ordinal))
            {
                other.NodeId = string.Empty;
            }
        }

        slot.NodeId = nodeId;
        slot.LeaseEpoch = ++_globalEpochCounter;
        slot.AcquiredUnixMs = now;
        slot.ExpiresUnixMs = now + ttlMs;
        slot.QuarantinedUntilUnixMs = 0;

        return new SnowflakeWorkerLease(workerId, nodeId, slot.LeaseEpoch, slot.AcquiredUnixMs, slot.ExpiresUnixMs);
    }

    /// <summary>导出全部雪花 <c>WorkerId</c> 槽位租约与冷却快照。</summary>
    public SnowflakeWorkerLeaseSlotSnapshot[] ExportSnapshot()
    {
        lock (_sync)
        {
            var arr = new SnowflakeWorkerLeaseSlotSnapshot[_slots.Count];
            var idx = 0;
            foreach (var (id, s) in _slots)
            {
                arr[idx++] = new SnowflakeWorkerLeaseSlotSnapshot(
                    id,
                    s.NodeId,
                    s.LeaseEpoch,
                    s.AcquiredUnixMs,
                    s.ExpiresUnixMs,
                    s.QuarantinedUntilUnixMs);
            }
            return arr;
        }
    }

    /// <summary>从持久化快照恢复雪花 <c>WorkerId</c> 租约表与全局单调 <c>LeaseEpoch</c> 计数器。</summary>
    public void RestoreSnapshot(ReadOnlySpan<SnowflakeWorkerLeaseSlotSnapshot> snapshots)
    {
        lock (_sync)
        {
            _slots.Clear();
            var maxEpoch = _globalEpochCounter;
            for (var i = 0; i < snapshots.Length; i++)
            {
                var snap = snapshots[i];
                _slots[snap.WorkerId] = new SlotState
                {
                    NodeId = snap.NodeId ?? string.Empty,
                    LeaseEpoch = snap.LeaseEpoch,
                    AcquiredUnixMs = snap.AcquiredUnixMs,
                    ExpiresUnixMs = snap.ExpiresUnixMs,
                    QuarantinedUntilUnixMs = snap.QuarantinedUntilUnixMs,
                };
                if (snap.LeaseEpoch > maxEpoch)
                {
                    maxEpoch = snap.LeaseEpoch;
                }
            }
            _globalEpochCounter = maxEpoch;
        }
    }
}

/// <summary>
/// 受集群租约保护的防脑裂分布式雪花 ID 生成器：后台自动续租，一旦网络分区或节点失联导致租约到期未能续期，
/// <see cref="NextId"/> 在单次 <c>Volatile.Read</c> 无锁围栏检查后立即快速失败（Fail-Fast），100% 杜绝多节点 <c>WorkerId</c> 撞号。
/// </summary>
public sealed class LeasedSnowflakeIdGenerator : IAsyncDisposable, IDisposable
{
    private readonly ISnowflakeWorkerIdLeaseProvider _provider;
    private readonly SnowflakeIdGenerator _inner;
    private readonly Func<long> _clockMs;
    private readonly string _nodeId;
    private readonly long _ttlMs;
    private readonly long _leaseEpoch;
    private readonly CancellationTokenSource? _renewCts;
    private readonly Task? _renewLoopTask;

    private long _expiresUnixMs;
    private int _disposed;

    /// <summary>当前租约绑定的节点标识。</summary>
    public string NodeId => _nodeId;

    /// <summary>当前租约分配的全局唯一 <c>WorkerId</c>。</summary>
    public int WorkerId => _inner.WorkerId;

    /// <summary>当前租约的代际围栏号。</summary>
    public long LeaseEpoch => _leaseEpoch;

    /// <summary>当前租约有效截止的 UTC 毫秒时间戳。</summary>
    public long ExpiresUnixMs => Volatile.Read(ref _expiresUnixMs);

    /// <summary>指示当前时刻租约是否仍然处于有效期内。</summary>
    public bool IsLeaseValid => Volatile.Read(ref _disposed) == 0 && _clockMs() < Volatile.Read(ref _expiresUnixMs);

    private LeasedSnowflakeIdGenerator(
        ISnowflakeWorkerIdLeaseProvider provider,
        SnowflakeIdGenerator inner,
        SnowflakeWorkerLease initialLease,
        long ttlMs,
        TimeSpan renewInterval,
        Func<long> clockMs)
    {
        _provider = provider;
        _inner = inner;
        _clockMs = clockMs;
        _nodeId = initialLease.NodeId;
        _leaseEpoch = initialLease.LeaseEpoch;
        _ttlMs = ttlMs;
        _expiresUnixMs = initialLease.ExpiresUnixMs;

        if (renewInterval > TimeSpan.Zero)
        {
            _renewCts = new CancellationTokenSource();
            _renewLoopTask = RunAutoRenewLoopAsync(renewInterval, _renewCts.Token);
        }
    }

    /// <summary>
    /// 向集群租约提供方申请 <c>WorkerId</c> 并创建带自动续租与分区熔断围栏的雪花 ID 生成器。
    /// </summary>
    /// <param name="provider">集群 <c>WorkerId</c> 租约提供方。</param>
    /// <param name="nodeId">当前进程/节点全局唯一名称。</param>
    /// <param name="templateOptions">位宽与时钟回拨配置模板（其中的 <see cref="SnowflakeOptions.WorkerId"/> 若 <paramref name="preferredWorkerId"/> 未指定将被动态分配的槽位替换）。</param>
    /// <param name="ttlMs">单次租约有效时长（默认 30,000ms）。</param>
    /// <param name="autoRenew">是否启动后台定时续租循环（周期默认为 <c>ttlMs / 3</c>）。</param>
    /// <param name="preferredWorkerId">可选的期望固定槽位（<c>&gt;= 0</c> 时优先申请该槽位）。</param>
    /// <param name="strictPreferred">为 <see langword="true"/> 时若期望槽位已被其他节点占用则直接抛异常拒绝启动（用于静态配置启动防撞号检测）。</param>
    /// <param name="clockMsProvider">可选毫秒时钟源。</param>
    /// <param name="ct">取消令牌。</param>
    public static async ValueTask<LeasedSnowflakeIdGenerator> AcquireAsync(
        ISnowflakeWorkerIdLeaseProvider provider,
        string nodeId,
        SnowflakeOptions? templateOptions = null,
        long ttlMs = 30_000,
        bool autoRenew = true,
        int preferredWorkerId = -1,
        bool strictPreferred = false,
        Func<long>? clockMsProvider = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfLessThan(ttlMs, 100);

        var baseOpt = templateOptions ?? SnowflakeOptions.CreateStandard64(0);
        var maxWorkerId = (1 << baseOpt.WorkerIdBits) - 1;
        var lease = await provider.TryAcquireLeaseAsync(
            nodeId, maxWorkerId, ttlMs, preferredWorkerId, strictPreferred, ct).ConfigureAwait(false);

        if (lease is null)
        {
            throw new InvalidOperationException(
                strictPreferred && preferredWorkerId >= 0
                    ? $"Snowflake WorkerId startup conflict: preferred WorkerId={preferredWorkerId} for node '{nodeId}' is already leased or in quarantine cooldown."
                    : $"Failed to acquire any free Snowflake WorkerId lease in [0..{maxWorkerId}] for node '{nodeId}'.");
        }

        var boundOptions = new SnowflakeOptions
        {
            WorkerId = lease.Value.WorkerId,
            EpochMs = baseOpt.EpochMs,
            TimestampBits = baseOpt.TimestampBits,
            WorkerIdBits = baseOpt.WorkerIdBits,
            SequenceBits = baseOpt.SequenceBits,
            MaxClockBackwardMs = baseOpt.MaxClockBackwardMs,
            MaxLogicalBorrowMs = baseOpt.MaxLogicalBorrowMs,
        };

        var clock = clockMsProvider ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var inner = new SnowflakeIdGenerator(boundOptions, clock);
        var interval = autoRenew
            ? TimeSpan.FromMilliseconds(Math.Max(25, ttlMs / 3))
            : TimeSpan.Zero;

        return new LeasedSnowflakeIdGenerator(provider, inner, lease.Value, ttlMs, interval, clock);
    }

    /// <summary>
    /// 手动触发一次租约续期；续期失败时立即将本地有效截止时间归零触发熔断围栏。
    /// </summary>
    public async ValueTask<bool> TryRenewOnceAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        var renewed = await _provider.TryRenewLeaseAsync(_nodeId, _inner.WorkerId, _leaseEpoch, _ttlMs, ct).ConfigureAwait(false);
        if (renewed is null)
        {
            // 控制面已明确拒绝续期（如已被驱逐或代际变更），立即收紧本地围栏
            Volatile.Write(ref _expiresUnixMs, 0);
            return false;
        }

        Volatile.Write(ref _expiresUnixMs, renewed.Value.ExpiresUnixMs);
        return true;
    }

    /// <summary>
    /// 在确认当前节点租约未过期的前提下，无锁生成下一个全局唯一雪花 ID。
    /// </summary>
    /// <exception cref="ObjectDisposedException">生成器已释放。</exception>
    /// <exception cref="InvalidOperationException">当前节点的 <c>WorkerId</c> 租约已过期失联，为防止脑裂撞号拒绝生成新 ID。</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long NextId()
    {
        EnsureLeaseActive();
        return _inner.NextId();
    }

    /// <summary>
    /// 在确认当前节点租约未过期的前提下，批量生成连续唯一雪花 ID。
    /// </summary>
    public void NextIds(Span<long> destination)
    {
        EnsureLeaseActive();
        _inner.NextIds(destination);
    }

    /// <summary>
    /// 反解析雪花 ID 的时间戳、节点号与序列号字段。
    /// </summary>
    public SnowflakeIdParts Parse(long id) => _inner.Parse(id);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureLeaseActive()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var now = _clockMs();
        var exp = Volatile.Read(ref _expiresUnixMs);
        if (now >= exp)
        {
            throw new InvalidOperationException(
                $"Snowflake WorkerId {_inner.WorkerId} lease (node='{_nodeId}', epoch={_leaseEpoch}) expired at {exp}ms (now={now}ms); refusing to issue IDs.");
        }
    }

    private async Task RunAutoRenewLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await TryRenewOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 单次瞬时网络抖动：保留当前剩余 TTL，在下次周期继续重试；若超过 ExpiresUnixMs 仍未成功，NextId() 将自动熔断
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Volatile.Write(ref _expiresUnixMs, 0);
        if (_renewCts is not null)
        {
            await _renewCts.CancelAsync().ConfigureAwait(false);
            if (_renewLoopTask is not null)
            {
                try { await _renewLoopTask.ConfigureAwait(false); } catch { }
            }
            _renewCts.Dispose();
        }

        try
        {
            await _provider.ReleaseLeaseAsync(_nodeId, _inner.WorkerId, _leaseEpoch, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Write(ref _expiresUnixMs, 0);
        _renewCts?.Cancel();
        _renewCts?.Dispose();
        try
        {
            _ = _provider.ReleaseLeaseAsync(_nodeId, _inner.WorkerId, _leaseEpoch, CancellationToken.None);
        }
        catch
        {
        }
    }
}
