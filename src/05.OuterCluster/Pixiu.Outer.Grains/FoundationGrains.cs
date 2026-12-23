using System.Collections.Concurrent;
using Pixiu.Algorithms.Id;
using Pixiu.Cluster;
using Pixiu.Observability;
using Pixiu.Outer.Abstractions;
using Pixiu.Persistence;
using Microsoft.Extensions.Logging;
using Orleans;

namespace Pixiu.Outer.Grains;

/// <summary>
/// 默认的线程安全协议号到 <see cref="IOuterPacketHandler"/> 的映射注册表，注入于 Orleans Silo 依赖注入容器中，
/// 原生支持通过 <see cref="IOuterPacketHandlerRegistrar"/> 自动收集源生成处理器，并支持可插拔 <see cref="IOuterPacketFilter"/> AOP 拦截器链。
/// </summary>
public sealed class OuterPacketHandlerRegistry : IOuterPacketHandlerRegistry
{
    private readonly ConcurrentDictionary<ushort, IOuterPacketHandler> _handlers = new();
    private IOuterPacketFilter[] _filters = [];
    private readonly object _filterLock = new();

    /// <summary>获取当前已注册的业务协议号数量。</summary>
    public int RegisteredCount => _handlers.Count;

    /// <summary>获取当前已挂载的全局协议拦截器数量。</summary>
    public int FilterCount => Volatile.Read(ref _filters).Length;

    /// <summary>
    /// 初始化外围业务协议处理器注册表，并自动执行所有通过 DI 注入的源生成注册器与全局协议拦截器。
    /// </summary>
    public OuterPacketHandlerRegistry(
        IEnumerable<IOuterPacketHandlerRegistrar>? registrars = null,
        IEnumerable<IOuterPacketFilter>? filters = null)
    {
        if (filters is not null)
        {
            foreach (var f in filters)
            {
                if (f is not null) AddFilter(f);
            }
        }

        if (registrars is not null)
        {
            foreach (var r in registrars)
            {
                r?.Register(this);
            }
        }
    }

    /// <summary>
    /// 注册或覆盖指定协议号对应的外围业务处理器，支持链式调用。
    /// </summary>
    /// <param name="protoId">目标业务协议号。</param>
    /// <param name="handler">外围业务协议处理器实例。</param>
    /// <returns>当前注册表实例，便于链式注册多个处理器。</returns>
    public OuterPacketHandlerRegistry Register(ushort protoId, IOuterPacketHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[protoId] = handler;
        return this;
    }

    void IOuterPacketHandlerRegistry.Register(ushort protoId, IOuterPacketHandler handler) =>
        Register(protoId, handler);

    /// <summary>
    /// 追加一个外围业务协议 AOP 拦截器（按添加先后形成洋葱模型调用链）。
    /// </summary>
    public OuterPacketHandlerRegistry AddFilter(IOuterPacketFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (_filterLock)
        {
            var current = _filters;
            var next = new IOuterPacketFilter[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = filter;
            Volatile.Write(ref _filters, next);
        }
        return this;
    }

    /// <summary>
    /// 根据协议号线程安全地查找已注册的外围业务处理器。
    /// </summary>
    /// <param name="protoId">待解析的协议号。</param>
    /// <param name="handler">命中时输出对应处理器，否则为 <see langword="null"/>。</param>
    /// <returns>是否成功找到处理器。</returns>
    public bool TryResolve(ushort protoId, out IOuterPacketHandler? handler) =>
        _handlers.TryGetValue(protoId, out handler);

    /// <summary>
    /// 自动还原跨 Silo <c>TraceId</c> 链路作用域，并执行拦截器链（若存在）及目标 <see cref="IOuterPacketHandler"/>。
    /// </summary>
    public async ValueTask<OuterPacketResponse> DispatchAsync(
        SessionAnchorState anchor,
        OuterPacketEnvelope envelope,
        IOuterGatewayPushSink pushSink,
        CancellationToken ct = default)
    {
        if (!_handlers.TryGetValue(envelope.ProtoId, out var handler) || handler is null)
        {
            return OuterPacketResponse.Unhandled;
        }

        using var _ = envelope.TraceId != 0 ? PixiuTraceContext.BeginScope(envelope.TraceId) : default;
        var filters = Volatile.Read(ref _filters);
        if (filters.Length == 0)
        {
            return await handler.HandleAsync(anchor, envelope, pushSink, ct).ConfigureAwait(false);
        }

        var context = new OuterPacketContext(anchor, envelope, pushSink, ct);
        return await InvokeFilterChainAsync(0, filters, handler, context).ConfigureAwait(false);
    }

    private static ValueTask<OuterPacketResponse> InvokeFilterChainAsync(
        int index,
        IOuterPacketFilter[] filters,
        IOuterPacketHandler terminalHandler,
        OuterPacketContext context)
    {
        if (index >= filters.Length)
        {
            return terminalHandler is DelegateOuterPacketHandler delegateHandler
                ? delegateHandler.HandleContextAsync(context)
                : terminalHandler.HandleAsync(context.Anchor, context.Envelope, context.PushSink, context.CancellationToken);
        }

        return filters[index].InvokeAsync(
            context,
            nextCtx => InvokeFilterChainAsync(index + 1, filters, terminalHandler, nextCtx));
    }
}

/// <summary>
/// 默认透传型结算事件处理器，仅执行原子计数并直接返回成功；正式游戏项目应在 DI 中替换为基于数据库事务（对 <c>EventId</c> 建唯一约束兜底）的实际落库、背包或掉落发奖处理器。
/// </summary>
public sealed class DefaultSettlementEventProcessor : ISettlementEventProcessor
{
    private long _processedCount;
    private long _onlineProcessedCount;
    private long _offlineProcessedCount;

    /// <summary>已通过精确一次去重并成功处理的结算事件累计条数。</summary>
    public long ProcessedCount => Volatile.Read(ref _processedCount);

    /// <summary>经由在线提示路径处理的累计事件条数（<c>isActorOnline == true</c>）。</summary>
    public long OnlineProcessedCount => Volatile.Read(ref _onlineProcessedCount);

    /// <summary>经由离线提示或常规路径处理的累计事件条数（<c>isActorOnline == false</c>）。</summary>
    public long OfflineProcessedCount => Volatile.Read(ref _offlineProcessedCount);

    /// <summary>
    /// 累加处理计数并立即确认单条结算事件处理成功。
    /// </summary>
    /// <param name="evt">待处理的战斗结算事件。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>始终返回 <see langword="true"/>。</returns>
    public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct) =>
        ProcessAsync(evt, isActorOnline: false, ct);

    /// <summary>
    /// 带发起者在线提示的默认透传结算计数实现。
    /// </summary>
    public ValueTask<bool> ProcessAsync(SettlementEventDto evt, bool isActorOnline, CancellationToken ct)
    {
        Interlocked.Increment(ref _processedCount);
        if (isActorOnline)
        {
            Interlocked.Increment(ref _onlineProcessedCount);
        }
        else
        {
            Interlocked.Increment(ref _offlineProcessedCount);
        }
        return ValueTask.FromResult(true);
    }
}

/// <summary>
/// <see cref="ClusterDirectoryGrain"/> 集群目录的僵尸节点自动驱逐巡检配置选项。
/// </summary>
public sealed class ClusterDirectoryOptions
{
    /// <summary>自动巡检并驱逐失联僵尸节点的定时器周期（默认 5 秒；设为小于等于零时禁用后台自动巡检）。</summary>
    public TimeSpan EvictionSweepInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>判定节点心跳超时的阈值（默认 15 秒；设为小于等于零时禁用后台自动驱逐）。</summary>
    public TimeSpan StaleNodeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>失联节点雪花 <c>WorkerId</c> 租约重新分配给其他节点前的强制隔离冷却窗口（默认 10 秒）。</summary>
    public TimeSpan WorkerIdQuarantineCooldown { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Orleans 10 集群全局控制面目录 Grain 实现，底层由 <c>Pixiu.Cluster</c> 的 <c>InMemoryNodeRegistry</c> 与 <c>InMemorySceneDirectory</c> 驱动。
/// </summary>
/// <remarks>
/// 单例激活（<c>Key = 0</c>），依托 Orleans 单线程转弯（Turn-Based）并发模型，在无需显式加锁的情况下为网关与战斗服提供强一致的节点心跳管理、最小负载选点、基于 <c>RegisterGrainTimer</c> 的心跳超时僵尸节点自动驱逐及场景归属路由控制。
/// </remarks>
public sealed class ClusterDirectoryGrain : Grain, IClusterDirectoryGrain
{
    private readonly InMemoryNodeRegistry _nodes = new();
    private readonly InMemorySceneDirectory _scenes = new();
    private readonly InMemoryWorkerIdLeaseManager _workerLeases;
    private readonly Dictionary<string, Dictionary<string, GatewayIngressRouteDto>> _gatewayIngressRoutes = new(StringComparer.Ordinal);
    private readonly ClusterDirectoryOptions _options;
    private readonly IClusterDirectoryStateStore? _stateStore;
    private readonly ILogger<ClusterDirectoryGrain>? _logger;
    private IDisposable? _evictTimerHandle;

    /// <summary>
    /// 初始化集群全局控制面目录 Grain（支持注入可选的 <see cref="ClusterDirectoryOptions"/> 与跨 Silo 容灾状态存储 <see cref="IClusterDirectoryStateStore"/>）。
    /// </summary>
    public ClusterDirectoryGrain(
        ClusterDirectoryOptions? options = null,
        IClusterDirectoryStateStore? stateStore = null,
        ILogger<ClusterDirectoryGrain>? logger = null)
    {
        _options = options ?? new ClusterDirectoryOptions();
        _stateStore = stateStore;
        _workerLeases = new InMemoryWorkerIdLeaseManager(
            (long)Math.Max(0, _options.WorkerIdQuarantineCooldown.TotalMilliseconds));
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (_stateStore is not null)
        {
            var snap = await _stateStore.LoadAsync(cancellationToken);
            if (snap is not null)
            {
                RestoreFromSnapshot(snap);
            }
        }

        if (_options.EvictionSweepInterval > TimeSpan.Zero && _options.StaleNodeTimeout > TimeSpan.Zero)
        {
            var period = _options.EvictionSweepInterval < TimeSpan.FromMilliseconds(20)
                ? TimeSpan.FromMilliseconds(20)
                : _options.EvictionSweepInterval;

            _evictTimerHandle = this.RegisterGrainTimer(
                static (state, ct) => state.SweepStaleNodesAsync(ct),
                this,
                new GrainTimerCreationOptions
                {
                    DueTime = period,
                    Period = period,
                    Interleave = false,
                });
        }

        await base.OnActivateAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        _evictTimerHandle?.Dispose();
        _evictTimerHandle = null;
        return base.OnDeactivateAsync(reason, cancellationToken);
    }

    private async Task SweepStaleNodesAsync(CancellationToken ct)
    {
        var timeoutMs = (long)Math.Max(1, _options.StaleNodeTimeout.TotalMilliseconds);
        var evicted = await EvictStaleNodesAsync(timeoutMs);
        if (evicted.Length > 0)
        {
            _logger?.LogWarning(
                "[ClusterDirectory] Automatically evicted {Count} stale zombie node(s) exceeding {TimeoutMs}ms: {NodeIds}",
                evicted.Length, timeoutMs, string.Join(", ", evicted));
        }
    }

    /// <inheritdoc />
    public async ValueTask UpsertNodeHeartbeatAsync(ClusterNodeDto info)
    {
        _nodes.UpsertHeartbeat(new ClusterNodeInfo(
            info.NodeId,
            (ClusterNodeRole)info.Role,
            info.Host,
            info.Port,
            (ClusterNodeStatus)info.Status,
            info.CpuPercent,
            info.AvgTickMs,
            info.ActiveEntities,
            info.ActiveScenes,
            info.LastHeartbeatUnixMs > 0 ? info.LastHeartbeatUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await PersistSnapshotIfConfiguredAsync();
    }

    /// <inheritdoc />
    public async ValueTask<bool> SetNodeStatusAsync(string nodeId, byte status)
    {
        var updated = _nodes.SetNodeStatus(nodeId, (ClusterNodeStatus)status);
        if (updated) await PersistSnapshotIfConfiguredAsync();
        return updated;
    }

    /// <inheritdoc />
    public ValueTask<ClusterNodeDto?> SelectLeastLoadedNodeAsync(byte role)
    {
        var best = _nodes.SelectLeastLoadedNode((ClusterNodeRole)role);
        return ValueTask.FromResult(best is null ? null : ToDto(best));
    }

    /// <inheritdoc />
    public ValueTask<ClusterNodeDto[]> GetHealthyNodesByRoleAsync(byte role)
    {
        var list = _nodes.GetHealthyNodes((ClusterNodeRole)role);
        var arr = new ClusterNodeDto[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            arr[i] = ToDto(list[i]);
        }
        return ValueTask.FromResult(arr);
    }

    /// <inheritdoc />
    public async ValueTask<string[]> EvictStaleNodesAsync(long staleTimeoutMs)
    {
        var evicted = _nodes.EvictStaleNodes(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), staleTimeoutMs);
        for (var i = 0; i < evicted.Count; i++)
        {
            var nodeId = evicted[i];
            _scenes.EvictScenesOwnedBy(nodeId);
            _workerLeases.QuarantineNodeLeases(nodeId);
            RemoveGatewayIngressByNode(nodeId);
        }

        if (evicted.Count > 0)
        {
            await PersistSnapshotIfConfiguredAsync();
        }
        return evicted.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask RegisterGatewayIngressAsync(string gatewayNodeId, string siloNodeId, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(gatewayNodeId) || string.IsNullOrWhiteSpace(siloNodeId) || port <= 0)
        {
            return;
        }

        if (!_gatewayIngressRoutes.TryGetValue(gatewayNodeId, out var bySilo))
        {
            bySilo = new Dictionary<string, GatewayIngressRouteDto>(StringComparer.Ordinal);
            _gatewayIngressRoutes[gatewayNodeId] = bySilo;
        }

        bySilo[siloNodeId] = new GatewayIngressRouteDto(gatewayNodeId, siloNodeId, host, port);
        await PersistSnapshotIfConfiguredAsync();
    }

    /// <inheritdoc />
    public async ValueTask UnregisterGatewayIngressAsync(string gatewayNodeId, string siloNodeId)
    {
        var removed = false;
        if (!string.IsNullOrEmpty(gatewayNodeId) &&
            !string.IsNullOrEmpty(siloNodeId) &&
            _gatewayIngressRoutes.TryGetValue(gatewayNodeId, out var bySilo))
        {
            removed = bySilo.Remove(siloNodeId);
            if (bySilo.Count == 0)
            {
                _gatewayIngressRoutes.Remove(gatewayNodeId);
            }
        }

        if (removed)
        {
            await PersistSnapshotIfConfiguredAsync();
        }
    }

    /// <inheritdoc />
    public ValueTask<GatewayIngressRouteDto[]> GetGatewayIngressRoutesAsync(string gatewayNodeId)
    {
        if (string.IsNullOrEmpty(gatewayNodeId) ||
            !_gatewayIngressRoutes.TryGetValue(gatewayNodeId, out var bySilo) ||
            bySilo.Count == 0)
        {
            return ValueTask.FromResult(Array.Empty<GatewayIngressRouteDto>());
        }

        var routes = new GatewayIngressRouteDto[bySilo.Count];
        var idx = 0;
        foreach (var r in bySilo.Values)
        {
            routes[idx++] = r;
        }

        return ValueTask.FromResult(routes);
    }

    private void RemoveGatewayIngressByNode(string nodeId)
    {
        _gatewayIngressRoutes.Remove(nodeId);
        if (_gatewayIngressRoutes.Count == 0) return;

        List<string>? emptyGateways = null;
        foreach (var kv in _gatewayIngressRoutes)
        {
            if (kv.Value.Remove(nodeId) && kv.Value.Count == 0)
            {
                emptyGateways ??= [];
                emptyGateways.Add(kv.Key);
            }
        }

        if (emptyGateways is not null)
        {
            for (var i = 0; i < emptyGateways.Count; i++)
            {
                _gatewayIngressRoutes.Remove(emptyGateways[i]);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<SceneRouteDto?> TryRegisterSceneAsync(long sceneId, string sceneKey, string battleNodeId)
    {
        var ok = _scenes.TryRegisterScene(sceneId, sceneKey, battleNodeId, out var entry);
        if (ok) await PersistSnapshotIfConfiguredAsync();
        return ok && entry is not null ? ToDto(entry) : null;
    }

    /// <inheritdoc />
    public ValueTask<SceneRouteDto?> GetSceneRouteAsync(long sceneId) =>
        ValueTask.FromResult(_scenes.TryGetScene(sceneId, out var entry) && entry is not null ? ToDto(entry) : null);

    /// <inheritdoc />
    public async ValueTask<bool> UnregisterSceneAsync(long sceneId, long expectedEpoch = -1)
    {
        var ok = _scenes.UnregisterScene(sceneId, expectedEpoch);
        if (ok) await PersistSnapshotIfConfiguredAsync();
        return ok;
    }

    /// <inheritdoc />
    public async ValueTask<SceneRouteDto?> TryTransferSceneAsync(long sceneId, string newBattleNodeId, long expectedEpoch)
    {
        var ok = _scenes.TryTransferScene(sceneId, newBattleNodeId, expectedEpoch, out var updated);
        if (ok) await PersistSnapshotIfConfiguredAsync();
        return ok && updated is not null ? ToDto(updated) : null;
    }

    /// <inheritdoc />
    public async ValueTask<WorkerIdLeaseDto?> AcquireWorkerIdLeaseAsync(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || maxWorkerId < 0 || ttlMs <= 0)
        {
            return null;
        }

        var lease = _workerLeases.TryAcquire(nodeId, maxWorkerId, ttlMs, preferredWorkerId, strictPreferred);
        if (lease is not null) await PersistSnapshotIfConfiguredAsync();
        return lease is null ? null : ToDto(lease.Value);
    }

    /// <inheritdoc />
    public async ValueTask<WorkerIdLeaseDto?> RenewWorkerIdLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        long ttlMs = 30_000)
    {
        var renewed = _workerLeases.TryRenew(nodeId, workerId, leaseEpoch, ttlMs);
        if (renewed is not null) await PersistSnapshotIfConfiguredAsync();
        return renewed is null ? null : ToDto(renewed.Value);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ReleaseWorkerIdLeaseAsync(string nodeId, int workerId, long leaseEpoch)
    {
        var released = _workerLeases.Release(nodeId, workerId, leaseEpoch);
        if (released) await PersistSnapshotIfConfiguredAsync();
        return released;
    }

    private ValueTask PersistSnapshotIfConfiguredAsync()
    {
        if (_stateStore is null) return ValueTask.CompletedTask;

        var nodes = _nodes.ExportSnapshot();
        var nodeDtos = new ClusterNodeDto[nodes.Length];
        for (var i = 0; i < nodes.Length; i++) nodeDtos[i] = ToDto(nodes[i]);

        var scenes = _scenes.ExportSnapshot();
        var sceneDtos = new SceneRouteDto[scenes.Length];
        for (var i = 0; i < scenes.Length; i++) sceneDtos[i] = ToDto(scenes[i]);

        var leases = _workerLeases.ExportSnapshot();
        var leaseDtos = new WorkerIdLeaseSlotDto[leases.Length];
        for (var i = 0; i < leases.Length; i++)
        {
            var l = leases[i];
            leaseDtos[i] = new WorkerIdLeaseSlotDto(
                l.WorkerId, l.NodeId, l.LeaseEpoch, l.AcquiredUnixMs, l.ExpiresUnixMs, l.QuarantinedUntilUnixMs);
        }

        var ingressList = new List<GatewayIngressRouteDto>();
        foreach (var bySilo in _gatewayIngressRoutes.Values)
        {
            ingressList.AddRange(bySilo.Values);
        }

        return _stateStore.SaveAsync(new ClusterDirectorySnapshot(nodeDtos, sceneDtos, leaseDtos, ingressList.ToArray()));
    }

    private void RestoreFromSnapshot(ClusterDirectorySnapshot snap)
    {
        if (snap.Nodes is not null)
        {
            foreach (var n in snap.Nodes)
            {
                _nodes.RestoreEntry(new ClusterNodeInfo(
                    n.NodeId, (ClusterNodeRole)n.Role, n.Host, n.Port, (ClusterNodeStatus)n.Status,
                    n.CpuPercent, n.AvgTickMs, n.ActiveEntities, n.ActiveScenes, n.LastHeartbeatUnixMs));
            }
        }

        if (snap.Scenes is not null)
        {
            foreach (var s in snap.Scenes)
            {
                _scenes.RestoreEntry(new SceneRouteEntry(s.SceneId, s.SceneKey, s.BattleNodeId, s.OwnerEpoch, s.UpdatedUnixMs));
            }
        }

        if (snap.WorkerLeases is { Length: > 0 })
        {
            var slots = new SnowflakeWorkerLeaseSlotSnapshot[snap.WorkerLeases.Length];
            for (var i = 0; i < snap.WorkerLeases.Length; i++)
            {
                var l = snap.WorkerLeases[i];
                slots[i] = new SnowflakeWorkerLeaseSlotSnapshot(
                    l.WorkerId, l.NodeId, l.LeaseEpoch, l.AcquiredUnixMs, l.ExpiresUnixMs, l.QuarantinedUntilUnixMs);
            }
            _workerLeases.RestoreSnapshot(slots);
        }

        _gatewayIngressRoutes.Clear();
        if (snap.GatewayIngressRoutes is not null)
        {
            foreach (var r in snap.GatewayIngressRoutes)
            {
                if (!_gatewayIngressRoutes.TryGetValue(r.GatewayNodeId, out var bySilo))
                {
                    bySilo = new Dictionary<string, GatewayIngressRouteDto>(StringComparer.Ordinal);
                    _gatewayIngressRoutes[r.GatewayNodeId] = bySilo;
                }
                bySilo[r.SiloNodeId] = r;
            }
        }
    }

    private static WorkerIdLeaseDto ToDto(SnowflakeWorkerLease l) =>
        new(l.WorkerId, l.NodeId, l.LeaseEpoch, l.AcquiredUnixMs, l.ExpiresUnixMs);

    private static ClusterNodeDto ToDto(ClusterNodeInfo n) => new(
        n.NodeId, (byte)n.Role, n.Host, n.Port, (byte)n.Status,
        n.CpuPercent, n.AvgTickMs, n.ActiveEntities, n.ActiveScenes, n.LastHeartbeatUnixMs);

    private static SceneRouteDto ToDto(SceneRouteEntry s) => new(
        s.SceneId, s.SceneKey, s.BattleNodeId, s.OwnerEpoch, s.UpdatedUnixMs);
}

/// <summary>
/// 通用单玩家会话锚点 Grain 实现（主键 <c>Key = RoleId</c>）。
/// </summary>
/// <remarks>
/// 借助 Orleans 10 单线程 Actor 串行执行语义，天然保证同一玩家的路由版本变更无锁化、并发外围业务请求严格串行化，避免跨系统数据竞态。
/// </remarks>
/// <param name="registry">注入的外围业务协议处理器注册表。</param>
/// <param name="pushSink">注入的外围集群到边缘网关下行推送汇口。</param>
/// <param name="onlineTracker">可选的进程内零激活在线追踪器，在绑定与解绑时同步刷新本 Silo 内存在线索引。</param>
public sealed class SessionAnchorGrain(
    IOuterPacketHandlerRegistry registry,
    IOuterGatewayPushSink pushSink,
    IOnlineRoleTracker? onlineTracker = null) : Grain, ISessionAnchorGrain, ISceneRouteVersionProbe
{
    private SessionAnchorState _state = new(0, false, "", "", 0, "", 0, 0);

    /// <summary>
    /// Grain 激活生命周期钩子：用整数主键初始化会话锚点的 <see cref="SessionAnchorState.RoleId"/>。
    /// </summary>
    /// <param name="cancellationToken">激活取消令牌。</param>
    /// <returns>表示激活完成的异步任务。</returns>
    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _state = _state with { RoleId = this.GetPrimaryKeyLong() };
        return base.OnActivateAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<SessionBindResult> BindOnlineAsync(string gatewayNodeId, string battleNodeId, long sceneId, string sceneKey)
    {
        var roleId = this.GetPrimaryKeyLong();
        var prevGw = _state.IsOnline && !string.Equals(_state.GatewayNodeId, gatewayNodeId, StringComparison.Ordinal)
            ? _state.GatewayNodeId
            : string.Empty;

        var nextVer = _state.RouteVersion + 1;
        _state = new SessionAnchorState(
            roleId,
            IsOnline: true,
            GatewayNodeId: gatewayNodeId,
            BattleNodeId: battleNodeId,
            SceneId: sceneId,
            SceneKey: sceneKey,
            RouteVersion: nextVer,
            LastActiveUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        onlineTracker?.MarkOnline(roleId, gatewayNodeId);
        return ValueTask.FromResult(new SessionBindResult(true, prevGw, nextVer));
    }

    /// <inheritdoc />
    public ValueTask MarkOfflineAsync(string gatewayNodeId)
    {
        if (string.Equals(_state.GatewayNodeId, gatewayNodeId, StringComparison.Ordinal))
        {
            _state = _state with
            {
                IsOnline = false,
                LastActiveUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            onlineTracker?.MarkOffline(_state.RoleId, gatewayNodeId);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<SessionAnchorState> GetAnchorAsync() => ValueTask.FromResult(_state);

    /// <inheritdoc />
    public ValueTask<int> TrySwitchRouteAsync(string targetBattleNodeId, long targetSceneId, string targetSceneKey, int expectedRouteVersion)
    {
        if (_state.RouteVersion != expectedRouteVersion)
        {
            return ValueTask.FromResult(-1);
        }

        var nextVer = _state.RouteVersion + 1;
        _state = _state with
        {
            BattleNodeId = targetBattleNodeId,
            SceneId = targetSceneId,
            SceneKey = targetSceneKey,
            RouteVersion = nextVer,
            LastActiveUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        return ValueTask.FromResult(nextVer);
    }

    /// <inheritdoc />
    public ValueTask<int?> TryGetCurrentRouteVersionAsync(long roleId, CancellationToken ct = default) =>
        ValueTask.FromResult<int?>(_state.RouteVersion);

    /// <inheritdoc />
    public ValueTask<OuterPacketResponse> HandleOuterPacketAsync(OuterPacketEnvelope envelope)
    {
        // 会话锚点的网关归属由 BindOnlineAsync 权威决定；旧网关的迟到上行包不得回滚该值。
        var authoritativeGateway = string.IsNullOrEmpty(_state.GatewayNodeId)
            ? envelope.GatewayNodeId
            : _state.GatewayNodeId;
        _state = _state with
        {
            GatewayNodeId = authoritativeGateway,
            LastActiveUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        return registry.DispatchAsync(_state, envelope, pushSink, CancellationToken.None);
    }
}

/// <summary>
/// <see cref="SettlementConsumerGrain"/> 结算消费行为配置选项。
/// </summary>
public sealed class SettlementConsumerOptions
{
    /// <summary>
    /// 在多 Silo 集群部署下，当本 Silo 本地内存 <see cref="IOnlineRoleTracker"/> 未命中（返回离线）时，
    /// 是否通过 <see cref="ISessionAnchorGrain.GetAnchorAsync"/> 执行跨 Silo 权威在线态二次核验并回填本 Silo 缓存（默认 <see langword="false"/> 以维持零跨 Grain RPC 开销）。
    /// </summary>
    public bool VerifyViaSessionAnchorOnLocalMiss { get; set; }
}

/// <summary>
/// 通用战斗 WAL 发件箱结算消费者 Grain 实现，内置容量为 131,072 的内存 <c>IdempotencyLedger</c> 作为热路径去重缓存。
/// </summary>
/// <remarks>
/// 内存 <c>IdempotencyLedger</c> 仅作为热缓存拦截短期重试与重复投递（随 Grain 失活/重启清空且超出容量 FIFO 淘汰）；
/// 跨重启或长周期的最终精确一次语义必须由注入的 <see cref="ISettlementEventProcessor"/> 在业务数据库本地事务中以 <c>EventId</c> 唯一约束（<c>UNIQUE</c> / <c>ON CONFLICT DO NOTHING</c>）兜底保证。
/// </remarks>
/// <param name="processor">注入的可插拔游戏层结算事件处理器。</param>
/// <param name="onlineTracker">可选的进程内零激活在线玩家追踪器，用于零成本探测事件发起者是否在线并透传 <c>isActorOnline</c> 提示。</param>
/// <param name="options">可选的多 Silo 在线态核验策略配置。</param>
public sealed class SettlementConsumerGrain(
    ISettlementEventProcessor processor,
    IOnlineRoleTracker? onlineTracker = null,
    SettlementConsumerOptions? options = null) : Grain, ISettlementConsumerGrain
{
    private readonly IdempotencyLedger _ledger = new(capacity: 131_072);

    /// <inheritdoc />
    public async ValueTask<SettlementBatchResult> ConsumeBatchAsync(List<SettlementEventDto> events)
    {
        if (events is null || events.Count == 0)
        {
            return new SettlementBatchResult([], [], []);
        }

        var committed = new List<long>(events.Count);
        var duplicates = new List<long>();
        var failed = new List<long>();

        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            if (_ledger.HasProcessed(evt.EventId))
            {
                duplicates.Add(evt.EventId);
                committed.Add(evt.EventId); // 该事件此前已提交成功，直接归入已确认列表以便战斗服安全推进 WAL 位点
                continue;
            }

            try
            {
                var isActorOnline = evt.ActorId > 0 && (onlineTracker?.IsOnline(evt.ActorId) ?? false);
                if (!isActorOnline && evt.ActorId > 0 && options?.VerifyViaSessionAnchorOnLocalMiss == true)
                {
                    var anchor = await GrainFactory.GetGrain<ISessionAnchorGrain>(evt.ActorId).GetAnchorAsync();
                    if (anchor.IsOnline)
                    {
                        isActorOnline = true;
                        onlineTracker?.MarkOnline(evt.ActorId, anchor.GatewayNodeId);
                    }
                }
                // 注意：Orleans Grain 内禁止使用 ConfigureAwait(false)，以保证回调回到当前 Grain 单线程调度上下文
                var ok = await processor.ProcessAsync(evt, isActorOnline, CancellationToken.None);
                if (ok)
                {
                    _ledger.TryMarkProcessed(evt.EventId);
                    committed.Add(evt.EventId);
                }
                else
                {
                    // 同场景事件必须保持 FIFO：失败事件之后的事件不得先提交，否则可能先发产出后补扣消耗。
                    failed.Add(evt.EventId);
                    for (var j = i + 1; j < events.Count; j++)
                    {
                        failed.Add(events[j].EventId);
                    }
                    break;
                }
            }
            catch
            {
                // 保持同批后续事件顺序性：一旦后续处理器抛异常，立即中止剩余批次执行并将当前及未处理事件记入 failed，
                // 同时保留此前已成功提交的 committed 列表以免已落库资产在战斗服 WAL 中重复触发
                for (var j = i; j < events.Count; j++)
                {
                    failed.Add(events[j].EventId);
                }
                break;
            }
        }

        return new SettlementBatchResult(committed.ToArray(), duplicates.ToArray(), failed.ToArray());
    }
}
