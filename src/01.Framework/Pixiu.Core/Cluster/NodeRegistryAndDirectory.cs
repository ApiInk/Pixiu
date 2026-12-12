using System.Collections.Concurrent;

namespace Pixiu.Cluster;

/// <summary>
/// 集群节点角色枚举，用于标识节点在分布式游戏后端架构中的职责平面。
/// </summary>
public enum ClusterNodeRole : byte
{
    /// <summary>
    /// 网关节点：负责客户端连接接入、协议加解密、防重放与双平面路由转发。
    /// </summary>
    Gateway = 1,

    /// <summary>
    /// 战斗服节点：负责实时场景模拟、实体同步与高帧率战斗计算。
    /// </summary>
    Battle = 2,

    /// <summary>
    /// 外围业务节点（Outer Silo）：负责背包、社交、公会、交易等非实时有状态业务逻辑。
    /// </summary>
    OuterSilo = 3,
}

/// <summary>
/// 集群节点健康与运维生命周期状态。
/// </summary>
public enum ClusterNodeStatus : byte
{
    /// <summary>
    /// 健康状态：节点心跳正常，可接收新会话或新场景调度分配。
    /// </summary>
    Healthy = 1,

    /// <summary>
    /// 排空状态（优雅下线中）：不再接受新负载分配，等待现有玩家或场景平滑迁移完毕。
    /// </summary>
    Draining = 2,

    /// <summary>
    /// 不健康状态：节点异常或失联，负载均衡器将自动跳过该节点。
    /// </summary>
    Unhealthy = 3,
}

/// <summary>
/// 集群节点的实时元数据与负载快照，由节点通过周期性心跳上报至注册中心。
/// </summary>
/// <param name="NodeId">集群内全局唯一的节点标识符。</param>
/// <param name="Role">节点所属角色平面。</param>
/// <param name="Host">节点对外提供内部 RPC 服务的主机地址或 IP。</param>
/// <param name="Port">节点内部 RPC 监听端口号。</param>
/// <param name="Status">节点当前健康或排空状态。</param>
/// <param name="CpuPercent">节点当前 CPU 利用率百分比（0–100）。</param>
/// <param name="AvgTickMs">节点模拟主循环的平均帧耗时（毫秒），用于评估实时计算压力。</param>
/// <param name="ActiveEntities">节点当前承载的活跃实体总数。</param>
/// <param name="ActiveScenes">节点当前托管的活跃场景实例总数。</param>
/// <param name="LastHeartbeatUnixMs">最近一次收到该节点心跳时的 UTC 毫秒时间戳。</param>
public sealed record ClusterNodeInfo(
    string NodeId,
    ClusterNodeRole Role,
    string Host,
    int Port,
    ClusterNodeStatus Status,
    double CpuPercent,
    double AvgTickMs,
    int ActiveEntities,
    int ActiveScenes,
    long LastHeartbeatUnixMs);

/// <summary>
/// 场景路由目录条目，记录场景实例到目标战斗节点的归属映射及防脑裂纪元号。
/// </summary>
/// <param name="SceneId">全局唯一场景实例 ID。</param>
/// <param name="SceneKey">场景逻辑键（例如地图模板名或副本业务标识）。</param>
/// <param name="BattleNodeId">当前拥有该场景权威归属权的战斗节点 ID。</param>
/// <param name="OwnerEpoch">单调递增的归属纪元号，用于 CAS 围栏（Fencing）防止并发迁移或脑裂覆盖。</param>
/// <param name="UpdatedUnixMs">路由条目最近一次注册或变更的 UTC 毫秒时间戳。</param>
public sealed record SceneRouteEntry(
    long SceneId,
    string SceneKey,
    string BattleNodeId,
    long OwnerEpoch,
    long UpdatedUnixMs);

/// <summary>
/// 通用可插拔的集群服务发现与负载感知节点注册中心接口。
/// </summary>
/// <remarks>
/// 框架内置 <see cref="InMemoryNodeRegistry"/> 作为单机/测试参考实现；生产环境可无缝替换为基于 Redis、Consul、Etcd 或 Orleans 的分布式实现。
/// </remarks>
public interface INodeRegistry
{
    /// <summary>
    /// 写入或刷新指定节点的最新心跳与负载信息。
    /// </summary>
    /// <param name="info">包含最新心跳时间戳及负载指标的节点信息。</param>
    void UpsertHeartbeat(ClusterNodeInfo info);

    /// <summary>
    /// 按节点 ID 查询节点信息。
    /// </summary>
    /// <param name="nodeId">目标节点 ID。</param>
    /// <param name="info">若找到则输出节点信息，否则为 <see langword="null"/>。</param>
    /// <returns>若节点存在则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool TryGetNode(string nodeId, out ClusterNodeInfo? info);

    /// <summary>
    /// 获取指定角色下所有处于 <see cref="ClusterNodeStatus.Healthy"/> 状态的节点列表。
    /// </summary>
    /// <param name="role">需要筛选的节点角色。</param>
    /// <returns>健康节点只读列表。</returns>
    IReadOnlyList<ClusterNodeInfo> GetHealthyNodes(ClusterNodeRole role);

    /// <summary>
    /// 从指定角色的健康节点中选择综合负载最低的节点。
    /// </summary>
    /// <param name="role">目标节点角色。</param>
    /// <returns>综合负载得分最低的健康节点；若无可用健康节点则返回 <see langword="null"/>。</returns>
    ClusterNodeInfo? SelectLeastLoadedNode(ClusterNodeRole role);

    /// <summary>
    /// 剔除心跳超时失联的过期节点。
    /// </summary>
    /// <param name="nowUnixMs">当前 UTC 毫秒时间戳。</param>
    /// <param name="staleTimeoutMs">允许的最大心跳间隔超时阈值（毫秒）。</param>
    /// <returns>本次被成功剔除的节点 ID 列表。</returns>
    IReadOnlyList<string> EvictStaleNodes(long nowUnixMs, long staleTimeoutMs);

    /// <summary>
    /// 更新指定节点的生命周期状态（例如切换为 <see cref="ClusterNodeStatus.Draining"/> 以开始优雅排空）。
    /// </summary>
    /// <param name="nodeId">目标节点 ID。</param>
    /// <param name="status">新的节点状态。</param>
    /// <returns>若节点存在且状态更新成功则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool SetNodeStatus(string nodeId, ClusterNodeStatus status);
}

/// <summary>
/// 通用场景路由目录接口，维护 <c>SceneId</c> 到 <c>BattleNodeId</c> 的权威映射。
/// </summary>
/// <remarks>
/// 通过单调递增的 <see cref="SceneRouteEntry.OwnerEpoch"/> 配合 CAS（Compare-And-Swap）围栏语义，
/// 保证同一时刻只有一个战斗节点合法持有某个场景的写入与模拟权，彻底杜绝网络分区引发的脑裂问题。
/// </remarks>
public interface ISceneDirectory
{
    /// <summary>
    /// 尝试首次注册新场景的路由归属（初始 <see cref="SceneRouteEntry.OwnerEpoch"/> 为 1）。
    /// </summary>
    /// <param name="sceneId">全局唯一场景 ID。</param>
    /// <param name="sceneKey">场景逻辑键。</param>
    /// <param name="battleNodeId">承接该场景的战斗节点 ID。</param>
    /// <param name="entry">注册成功时输出新条目；若场景已存在则输出当前已有条目。</param>
    /// <returns>若成功首次注册返回 <see langword="true"/>；若场景已存在则返回 <see langword="false"/>。</returns>
    bool TryRegisterScene(long sceneId, string sceneKey, string battleNodeId, out SceneRouteEntry? entry);

    /// <summary>
    /// 查询指定场景当前的路由归属条目。
    /// </summary>
    /// <param name="sceneId">目标场景 ID。</param>
    /// <param name="entry">若存在则输出场景路由条目，否则为 <see langword="null"/>。</param>
    /// <returns>若找到对应场景则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool TryGetScene(long sceneId, out SceneRouteEntry? entry);

    /// <summary>
    /// 基于 CAS 纪元围栏原子转移场景的归属战斗节点。
    /// </summary>
    /// <param name="sceneId">目标场景 ID。</param>
    /// <param name="newBattleNodeId">新的目标战斗节点 ID。</param>
    /// <param name="expectedEpoch">调用方持有的预期 <see cref="SceneRouteEntry.OwnerEpoch"/>；仅当与目录当前纪元完全一致时才允许转移。</param>
    /// <param name="updated">转移成功时输出纪元号自增后的最新路由条目，否则为 <see langword="null"/>。</param>
    /// <returns>若 CAS 校验通过且转移成功返回 <see langword="true"/>；若场景不存在或发生纪元冲突返回 <see langword="false"/>。</returns>
    bool TryTransferScene(long sceneId, string newBattleNodeId, long expectedEpoch, out SceneRouteEntry? updated);

    /// <summary>
    /// 注销指定场景的路由记录，支持可选的 CAS 纪元校验。
    /// </summary>
    /// <param name="sceneId">目标场景 ID。</param>
    /// <param name="expectedEpoch">预期纪元号；传入负值（默认 -1）表示无条件强制注销，传入非负值时仅当当前纪元匹配才移除。</param>
    /// <returns>若成功注销返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool UnregisterScene(long sceneId, long expectedEpoch = -1);

    /// <summary>
    /// 批量清理归属于指定故障或下线战斗节点的所有场景路由条目。
    /// </summary>
    /// <param name="battleNodeId">已下线或失联的战斗节点 ID。</param>
    /// <returns>本次被清理移除的场景路由条目列表。</returns>
    IReadOnlyList<SceneRouteEntry> EvictScenesOwnedBy(string battleNodeId);
}

/// <summary>
/// 线程安全的内存版节点注册中心实现，适用于单进程部署、本地联调及单元测试。
/// </summary>
public sealed class InMemoryNodeRegistry : INodeRegistry
{
    private readonly ConcurrentDictionary<string, ClusterNodeInfo> _nodes = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void UpsertHeartbeat(ClusterNodeInfo info) => _nodes[info.NodeId] = info;

    /// <inheritdoc />
    public bool TryGetNode(string nodeId, out ClusterNodeInfo? info) => _nodes.TryGetValue(nodeId, out info);

    /// <inheritdoc />
    public IReadOnlyList<ClusterNodeInfo> GetHealthyNodes(ClusterNodeRole role)
    {
        var list = new List<ClusterNodeInfo>();
        foreach (var kv in _nodes)
        {
            if (kv.Value.Role == role && kv.Value.Status == ClusterNodeStatus.Healthy)
            {
                list.Add(kv.Value);
            }
        }

        return list;
    }

    /// <summary>
    /// 根据综合负载评分公式选择负载最低的 <see cref="ClusterNodeStatus.Healthy"/> 节点。
    /// </summary>
    /// <param name="role">目标节点角色。</param>
    /// <returns>评分最低的健康节点；若无匹配节点则返回 <see langword="null"/>。</returns>
    /// <remarks>
    /// 综合负载评分公式为：<c>CpuPercent + AvgTickMs * 2.0 + ActiveEntities * 0.02</c>，得分越低表示余量越充足。
    /// 处于 <see cref="ClusterNodeStatus.Draining"/> 和 <see cref="ClusterNodeStatus.Unhealthy"/> 状态的节点将被自动忽略。
    /// </remarks>
    public ClusterNodeInfo? SelectLeastLoadedNode(ClusterNodeRole role)
    {
        ClusterNodeInfo? best = null;
        var bestScore = double.MaxValue;

        foreach (var kv in _nodes)
        {
            var n = kv.Value;
            if (n.Role != role || n.Status != ClusterNodeStatus.Healthy) continue;

            var score = n.CpuPercent + n.AvgTickMs * 2.0 + n.ActiveEntities * 0.02;
            if (score < bestScore)
            {
                bestScore = score;
                best = n;
            }
        }

        return best;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> EvictStaleNodes(long nowUnixMs, long staleTimeoutMs)
    {
        var evicted = new List<string>();
        foreach (var kv in _nodes)
        {
            if (nowUnixMs - kv.Value.LastHeartbeatUnixMs > staleTimeoutMs &&
                _nodes.TryRemove(new KeyValuePair<string, ClusterNodeInfo>(kv.Key, kv.Value)))
            {
                evicted.Add(kv.Key);
            }
        }

        return evicted;
    }

    /// <inheritdoc />
    public bool SetNodeStatus(string nodeId, ClusterNodeStatus status)
    {
        // CAS 更新，避免与并发心跳读改写互相覆盖导致心跳时间回退并误驱逐健康节点。
        while (_nodes.TryGetValue(nodeId, out var existing))
        {
            var updated = existing with { Status = status };
            if (_nodes.TryUpdate(nodeId, updated, existing)) return true;
        }
        return false;
    }

    /// <summary>导出当前全部节点心跳快照（用于跨 Silo 目录持久化与故障转移恢复）。</summary>
    public ClusterNodeInfo[] ExportSnapshot() => [.. _nodes.Values];

    /// <summary>恢复单个节点快照条目。</summary>
    public void RestoreEntry(ClusterNodeInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        _nodes[info.NodeId] = info;
    }
}

/// <summary>
/// 线程安全的内存版场景路由目录实现，基于 <see cref="ConcurrentDictionary{TKey, TValue}"/> 的值比较更新提供原子 CAS 纪元围栏。
/// </summary>
public sealed class InMemorySceneDirectory : ISceneDirectory
{
    private readonly ConcurrentDictionary<long, SceneRouteEntry> _scenes = new();
    private readonly ConcurrentDictionary<long, long> _evictedEpochs = new();

    /// <inheritdoc />
    public bool TryRegisterScene(long sceneId, string sceneKey, string battleNodeId, out SceneRouteEntry? entry)
    {
        // 节点被驱逐后路由条目会被移除，但纪元必须继续单调递增，否则新节点从 1 起算会失去对旧节点的 fencing。
        var initialEpoch = _evictedEpochs.TryGetValue(sceneId, out var evictedEpoch) ? Math.Max(1L, evictedEpoch + 1) : 1L;
        var candidate = new SceneRouteEntry(sceneId, sceneKey, battleNodeId, initialEpoch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (_scenes.TryAdd(sceneId, candidate))
        {
            entry = candidate;
            return true;
        }

        _scenes.TryGetValue(sceneId, out entry);
        return false;
    }

    /// <inheritdoc />
    public bool TryGetScene(long sceneId, out SceneRouteEntry? entry) => _scenes.TryGetValue(sceneId, out entry);

    /// <inheritdoc />
    public bool TryTransferScene(long sceneId, string newBattleNodeId, long expectedEpoch, out SceneRouteEntry? updated)
    {
        updated = null;
        if (!_scenes.TryGetValue(sceneId, out var existing) || existing.OwnerEpoch != expectedEpoch)
        {
            return false;
        }

        var next = existing with
        {
            BattleNodeId = newBattleNodeId,
            OwnerEpoch = existing.OwnerEpoch + 1,
            UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        if (_scenes.TryUpdate(sceneId, next, existing))
        {
            updated = next;
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public bool UnregisterScene(long sceneId, long expectedEpoch = -1)
    {
        if (expectedEpoch < 0)
        {
            return _scenes.TryRemove(sceneId, out _);
        }

        if (_scenes.TryGetValue(sceneId, out var existing) && existing.OwnerEpoch == expectedEpoch)
        {
            return _scenes.TryRemove(new KeyValuePair<long, SceneRouteEntry>(sceneId, existing));
        }

        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<SceneRouteEntry> EvictScenesOwnedBy(string battleNodeId)
    {
        var evicted = new List<SceneRouteEntry>();
        foreach (var kv in _scenes)
        {
            if (!string.Equals(kv.Value.BattleNodeId, battleNodeId, StringComparison.Ordinal)) continue;

            if (_scenes.TryRemove(new KeyValuePair<long, SceneRouteEntry>(kv.Key, kv.Value)))
            {
                // 路由条目可被清理，但纪元必须留档并单调递增，避免旧节点恢复后与新注册者失去 fencing 关系。
                var evictedEpoch = kv.Value.OwnerEpoch;
                _evictedEpochs.AddOrUpdate(
                    kv.Key,
                    evictedEpoch,
                    (_, prevEpoch) => Math.Max(prevEpoch, evictedEpoch));
                evicted.Add(kv.Value);
            }
        }

        return evicted;
    }

    /// <summary>导出当前全部场景路由与 <c>OwnerEpoch</c> 围栏快照。</summary>
    public SceneRouteEntry[] ExportSnapshot() => [.. _scenes.Values];

    /// <summary>恢复单个场景路由与 <c>OwnerEpoch</c> 围栏条目（用于控制面故障切换重建）。</summary>
    public void RestoreEntry(SceneRouteEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _scenes[entry.SceneId] = entry;
    }
}
