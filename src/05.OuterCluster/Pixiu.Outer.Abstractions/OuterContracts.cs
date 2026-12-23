using Orleans;
using Orleans.Concurrency;

namespace Pixiu.Outer.Abstractions;

/// <summary>
/// NativeAOT 网关/战斗服与 Orleans 10 外围业务 Silo 之间共享的内置控制面内部 RPC 编号常量表。
/// </summary>
public static class OuterRpcIds
{
    /// <summary>将玩家在线会话锚点绑定到当前网关、战斗节点与场景（101）。</summary>
    public const ushort BindSession = 101;

    /// <summary>注销玩家在指定网关节点上的在线会话锚点（102）。</summary>
    public const ushort UnbindSession = 102;

    /// <summary>网关或战斗节点向集群目录上报负载与健康心跳（103）。</summary>
    public const ushort NodeHeartbeat = 103;

    /// <summary>从集群目录查询当前负载最低的可用战斗节点（104）。</summary>
    public const ushort SelectBestBattleNode = 104;

    /// <summary>向集群目录注册新创建的战斗场景实例路由（105）。</summary>
    public const ushort RegisterScene = 105;

    /// <summary>按场景实例 ID 查询当前权威归属的战斗节点路由（106）。</summary>
    public const ushort GetSceneRoute = 106;

    /// <summary>批量投递战斗服 WAL 结算事件至外围集群执行精确一次幂等消费（107）。</summary>
    public const ushort ConsumeSettlementBatch = 107;

    /// <summary>按节点角色查询当前全部健康节点列表（供网关自动服务发现与动态建连，108）。</summary>
    public const ushort ListNodesByRole = 108;

    /// <summary>跨 Silo 转发单玩家下行推送帧至持有该网关直连通道的目标 Silo（109）。</summary>
    public const ushort RelayPushSinglePlayer = 109;

    /// <summary>跨 Silo 转发多玩家共享载荷组播帧至持有该网关直连通道的目标 Silo（110）。</summary>
    public const ushort RelayPushMultiPlayer = 110;
}

/// <summary>
/// 网关接入点到外围 Orleans Silo 的映射路由条目，用于跨 Silo 转发向指定网关的下行推送。
/// </summary>
/// <param name="GatewayNodeId">边缘网关节点标识。</param>
/// <param name="SiloNodeId">当前持有该网关 <c>InternalRpc</c> 长连接的 Silo 节点标识。</param>
/// <param name="Host">目标 Silo <c>OuterIngressServer</c> 可达主机地址。</param>
/// <param name="Port">目标 Silo <c>OuterIngressServer</c> 内部 RPC 监听端口。</param>
[GenerateSerializer, Immutable]
public sealed record GatewayIngressRouteDto(
    [property: Id(0)] string GatewayNodeId,
    [property: Id(1)] string SiloNodeId,
    [property: Id(2)] string Host,
    [property: Id(3)] int Port);

/// <summary>
/// 集群节点状态与负载心跳数据传输对象，用于 Orleans 10 序列化传输与全局节点目录维护。
/// </summary>
/// <param name="NodeId">节点全局唯一标识（例如 <c>"gw-1"</c>、<c>"battle-1"</c>）。</param>
/// <param name="Role">节点角色类型字节编码（对应 <c>ClusterNodeRole</c>）。</param>
/// <param name="Host">节点对外或集群内可达的主机地址。</param>
/// <param name="Port">节点监听端口。</param>
/// <param name="Status">节点当前健康或排空状态字节编码（对应 <c>ClusterNodeStatus</c>）。</param>
/// <param name="CpuPercent">节点当前 CPU 占用率百分比。</param>
/// <param name="AvgTickMs">战斗节点平均单帧模拟耗时（毫秒）。</param>
/// <param name="ActiveEntities">节点当前活跃实体或在线连接数。</param>
/// <param name="ActiveScenes">节点当前承载的活跃场景实例数。</param>
/// <param name="LastHeartbeatUnixMs">最近一次心跳上报的 UTC 毫秒时间戳。</param>
[GenerateSerializer, Immutable]
public sealed record ClusterNodeDto(
    [property: Id(0)] string NodeId,
    [property: Id(1)] byte Role,
    [property: Id(2)] string Host,
    [property: Id(3)] int Port,
    [property: Id(4)] byte Status,
    [property: Id(5)] double CpuPercent,
    [property: Id(6)] double AvgTickMs,
    [property: Id(7)] int ActiveEntities,
    [property: Id(8)] int ActiveScenes,
    [property: Id(9)] long LastHeartbeatUnixMs);

/// <summary>
/// 场景实例到战斗节点的权威路由条目，内置单调递增的 <paramref name="OwnerEpoch"/> 以支持 CAS 无锁迁移与防脑裂。
/// </summary>
/// <param name="SceneId">场景实例数值唯一标识。</param>
/// <param name="SceneKey">场景逻辑键（例如 <c>"{mapId}:{stageId}:{line}"</c>）。</param>
/// <param name="BattleNodeId">当前持有该场景权威模拟权的战斗节点标识。</param>
/// <param name="OwnerEpoch">场景归属权单调递增纪元号，切服迁移时必须匹配预期纪元。</param>
/// <param name="UpdatedUnixMs">路由最后更新的 UTC 毫秒时间戳。</param>
[GenerateSerializer, Immutable]
public sealed record SceneRouteDto(
    [property: Id(0)] long SceneId,
    [property: Id(1)] string SceneKey,
    [property: Id(2)] string BattleNodeId,
    [property: Id(3)] long OwnerEpoch,
    [property: Id(4)] long UpdatedUnixMs);

/// <summary>
/// 单角色在 Orleans 外围集群中的全局在线会话锚点状态快照。
/// </summary>
/// <param name="RoleId">角色全局唯一标识（同时作为 <see cref="ISessionAnchorGrain"/> 的主键）。</param>
/// <param name="IsOnline">指示角色当前是否处于在线状态。</param>
/// <param name="GatewayNodeId">角色当前接入的边缘网关节点 ID。</param>
/// <param name="BattleNodeId">角色当前所在实时战斗服节点 ID。</param>
/// <param name="SceneId">角色当前所在的战斗场景实例 ID。</param>
/// <param name="SceneKey">角色当前所在的战斗场景逻辑键。</param>
/// <param name="RouteVersion">单调递增的会话路由版本号，用于跨节点 CAS 切图与防旧消息覆盖。</param>
/// <param name="LastActiveUnixMs">会话锚点最后活跃的 UTC 毫秒时间戳。</param>
[GenerateSerializer, Immutable]
public sealed record SessionAnchorState(
    [property: Id(0)] long RoleId,
    [property: Id(1)] bool IsOnline,
    [property: Id(2)] string GatewayNodeId,
    [property: Id(3)] string BattleNodeId,
    [property: Id(4)] long SceneId,
    [property: Id(5)] string SceneKey,
    [property: Id(6)] int RouteVersion,
    [property: Id(7)] long LastActiveUnixMs);

/// <summary>
/// 角色在线锚点绑定结果，供网关感知是否需要向旧网关发起顶号踢线。
/// </summary>
/// <param name="Accepted">本次在线绑定是否已被外围集群受理。</param>
/// <param name="PreviousGatewayNodeId">若该角色此前在其他网关节点在线，返回旧网关节点 ID；否则为空字符串。</param>
/// <param name="RouteVersion">本次绑定成功后递增生成的最新路由版本号。</param>
[GenerateSerializer, Immutable]
public sealed record SessionBindResult(
    [property: Id(0)] bool Accepted,
    [property: Id(1)] string PreviousGatewayNodeId,
    [property: Id(2)] int RouteVersion);

/// <summary>
/// 从边缘网关通过 <c>InternalRpc</c> 转发至 Orleans <see cref="ISessionAnchorGrain"/> 的外围业务数据包信封。
/// </summary>
/// <param name="RoleId">发起请求的角色全局唯一标识。</param>
/// <param name="GatewayNodeId">来源边缘网关节点标识，用于回包与主动推送路由。</param>
/// <param name="ProtoId">客户端业务协议号。</param>
/// <param name="MessageId">客户端消息序列号或请求关联 ID。</param>
/// <param name="SceneId">玩家当前所在的场景实例 ID。</param>
/// <param name="Payload">客户端上行原始业务载荷字节数组。</param>
/// <param name="TraceId">跨节点透传的 64 位分布式链路追踪 ID（未携带时为 0）。</param>
[GenerateSerializer, Immutable]
public sealed record OuterPacketEnvelope(
    [property: Id(0)] long RoleId,
    [property: Id(1)] string GatewayNodeId,
    [property: Id(2)] ushort ProtoId,
    [property: Id(3)] uint MessageId,
    [property: Id(4)] long SceneId,
    [property: Id(5)] byte[] Payload,
    [property: Id(6)] long TraceId = 0);

/// <summary>
/// 外围业务协议处理器的执行应答结果，支持直接携带同步回包载荷或无回包确认。
/// </summary>
/// <param name="Handled">指示该协议是否已被已注册的业务处理器识别并处理。</param>
/// <param name="ReplyProtoId">需要立即回推给客户端的应答协议号（0 表示不回推直接应答包）。</param>
/// <param name="ReplyPayload">应答协议载荷字节数组。</param>
[GenerateSerializer, Immutable]
public sealed record OuterPacketResponse(
    [property: Id(0)] bool Handled,
    [property: Id(1)] ushort ReplyProtoId,
    [property: Id(2)] byte[] ReplyPayload)
{
    /// <summary>预分配单例：表示未找到对应协议处理器且无回包。</summary>
    public static readonly OuterPacketResponse Unhandled = new(false, 0, []);

    /// <summary>预分配单例：表示已处理完成但无需由入口自动发送同步回包。</summary>
    public static readonly OuterPacketResponse HandledNoReply = new(true, 0, []);
}

/// <summary>
/// 战斗服 WAL 发件箱投递至外围集群的通用结算事件传输对象，供 <see cref="ISettlementConsumerGrain"/> 执行幂等消费。
/// </summary>
/// <param name="EventId">全局唯一事件 ID，作为精确一次（Exact-Once）幂等去重键。</param>
/// <param name="Kind">结算事件业务类型编码。</param>
/// <param name="SceneId">产生该事件的战斗场景实例 ID。</param>
/// <param name="TimestampMs">事件产生时的 UTC 毫秒时间戳。</param>
/// <param name="ActorKind">行为发起者实体类型编码。</param>
/// <param name="ActorId">行为发起者实体或角色 ID。</param>
/// <param name="TargetKind">行为目标实体类型编码。</param>
/// <param name="TargetId">行为目标实体或角色 ID。</param>
/// <param name="Param1">扩展业务数值参数 1。</param>
/// <param name="Param2">扩展业务数值参数 2。</param>
[GenerateSerializer, Immutable]
public sealed record SettlementEventDto(
    [property: Id(0)] long EventId,
    [property: Id(1)] byte Kind,
    [property: Id(2)] long SceneId,
    [property: Id(3)] long TimestampMs,
    [property: Id(4)] byte ActorKind,
    [property: Id(5)] long ActorId,
    [property: Id(6)] byte TargetKind,
    [property: Id(7)] long TargetId,
    [property: Id(8)] long Param1,
    [property: Id(9)] long Param2);

/// <summary>
/// 战斗 WAL 结算批次消费结果，区分已确认提交、幂等重复跳过与处理失败的事件 ID 列表。
/// </summary>
/// <param name="CommittedEventIds">已安全完成处理（含此前已幂等提交）的事件 ID 列表，战斗服可据此推进 WAL 位点。</param>
/// <param name="DuplicateEventIds">本次批次中因命中幂等账本而被安全跳过的重复事件 ID 列表。</param>
/// <param name="FailedEventIds">本次业务落库或处理失败、需要战斗服后续重试投递的事件 ID 列表。</param>
[GenerateSerializer, Immutable]
public sealed record SettlementBatchResult(
    [property: Id(0)] long[] CommittedEventIds,
    [property: Id(1)] long[] DuplicateEventIds,
    [property: Id(2)] long[] FailedEventIds);

/// <summary>
/// 集群全局分配的雪花 <c>WorkerId</c> 租约凭证传输对象。
/// </summary>
/// <param name="WorkerId">分配给该节点的唯一编号（<c>0..MaxWorkerId</c>）。</param>
/// <param name="NodeId">持有该租约的节点唯一标识。</param>
/// <param name="LeaseEpoch">单调递增的租约代际围栏号。</param>
/// <param name="AcquiredUnixMs">租约授予时的 UTC 毫秒时间戳。</param>
/// <param name="ExpiresUnixMs">租约到期的 UTC 毫秒时间戳。</param>
[GenerateSerializer, Immutable]
public sealed record WorkerIdLeaseDto(
    [property: Id(0)] int WorkerId,
    [property: Id(1)] string NodeId,
    [property: Id(2)] long LeaseEpoch,
    [property: Id(3)] long AcquiredUnixMs,
    [property: Id(4)] long ExpiresUnixMs);

/// <summary>
/// 雪花 <c>WorkerId</c> 槽位持久化记录（含隔离冷却截止时间戳）。
/// </summary>
[GenerateSerializer, Immutable]
public sealed record WorkerIdLeaseSlotDto(
    [property: Id(0)] int WorkerId,
    [property: Id(1)] string NodeId,
    [property: Id(2)] long LeaseEpoch,
    [property: Id(3)] long AcquiredUnixMs,
    [property: Id(4)] long ExpiresUnixMs,
    [property: Id(5)] long QuarantinedUntilUnixMs);

/// <summary>
/// <see cref="IClusterDirectoryGrain"/> 全局控制面完整持久化快照（确保承载目录单例的 Silo 宕机迁移后，<c>SceneRoute.OwnerEpoch</c> 围栏与雪花 <c>WorkerId</c> 租约零丢失）。
/// </summary>
[GenerateSerializer, Immutable]
public sealed record ClusterDirectorySnapshot(
    [property: Id(0)] ClusterNodeDto[] Nodes,
    [property: Id(1)] SceneRouteDto[] Scenes,
    [property: Id(2)] WorkerIdLeaseSlotDto[] WorkerLeases,
    [property: Id(3)] GatewayIngressRouteDto[] GatewayIngressRoutes);

/// <summary>
/// 集群目录控制面状态持久化存储抽象（生产多 Silo 集群可对接 Redis / PostgreSQL / SQLite / Orleans Storage，保障控制面 Silo 故障切换不丢 <c>OwnerEpoch</c> 与 <c>WorkerId</c> 租约）。
/// </summary>
public interface IClusterDirectoryStateStore
{
    /// <summary>在目录 Grain 激活时加载最近一次持久化的控制面快照。</summary>
    ValueTask<ClusterDirectorySnapshot?> LoadAsync(CancellationToken ct = default);

    /// <summary>在目录状态发生变更时持久化最新控制面快照。</summary>
    ValueTask SaveAsync(ClusterDirectorySnapshot snapshot, CancellationToken ct = default);
}

/// <summary>
/// 线程安全的内存共享控制面状态存储（适用于进程内多 Silo 故障切换混沌测试与单机多宿主共享验证）。
/// </summary>
public sealed class InMemoryClusterDirectoryStateStore : IClusterDirectoryStateStore
{
    private volatile ClusterDirectorySnapshot? _snapshot;

    /// <inheritdoc />
    public ValueTask<ClusterDirectorySnapshot?> LoadAsync(CancellationToken ct = default) =>
        ValueTask.FromResult(_snapshot);

    /// <inheritdoc />
    public ValueTask SaveAsync(ClusterDirectorySnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        return ValueTask.CompletedTask;
    }
}

// =========================================================================
// 100% 游戏无关的通用基础 Orleans 10 Grain 契约接口
// =========================================================================

/// <summary>
/// 集群全局控制面目录 Grain（单例主键 <c>Key = 0</c>）。
/// </summary>
/// <remarks>
/// 统一托管边缘网关与战斗节点的心跳状态、基于负载分数的最小负载调度、失联僵尸节点摘除，
/// 以及基于 <c>OwnerEpoch</c> CAS 乐观锁的场景归属路由注册与跨服迁移。
/// </remarks>
public interface IClusterDirectoryGrain : IGrainWithIntegerKey
{
    /// <summary>
    /// 写入或刷新指定集群节点的最新负载与健康心跳信息。
    /// </summary>
    /// <param name="info">节点心跳与实时负载快照。</param>
    /// <returns>表示更新完成的异步任务。</returns>
    ValueTask UpsertNodeHeartbeatAsync(ClusterNodeDto info);

    /// <summary>
    /// 手动更新指定节点的运维状态（如在线、排空 Draining、下线等）。
    /// </summary>
    /// <param name="nodeId">目标节点标识。</param>
    /// <param name="status">目标状态字节编码。</param>
    /// <returns>若节点存在并更新成功返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    ValueTask<bool> SetNodeStatusAsync(string nodeId, byte status);

    /// <summary>
    /// 从指定角色类型的在线健康节点中挑选当前综合负载最低的节点。
    /// </summary>
    /// <param name="role">目标节点角色类型字节编码。</param>
    /// <returns>最优节点快照；若无可用健康节点则返回 <see langword="null"/>。</returns>
    ValueTask<ClusterNodeDto?> SelectLeastLoadedNodeAsync(byte role);

    /// <summary>
    /// 获取指定角色类型的全部在线健康节点快照数组（供边缘网关自动服务发现与扩缩容同步）。
    /// </summary>
    /// <param name="role">目标节点角色类型字节编码（例如 2=Battle）。</param>
    ValueTask<ClusterNodeDto[]> GetHealthyNodesByRoleAsync(byte role);

    /// <summary>
    /// 扫描并摘除心跳超时失联的僵尸节点，同时自动清理归属于这些失联节点的失效场景路由。
    /// </summary>
    /// <param name="staleTimeoutMs">判定节点失联的心跳超时阈值（毫秒）。</param>
    /// <returns>本次被摘除的失联节点 ID 数组。</returns>
    ValueTask<string[]> EvictStaleNodesAsync(long staleTimeoutMs);

    /// <summary>
    /// 尝试为新创建的场景实例注册权威归属战斗节点。
    /// </summary>
    /// <param name="sceneId">场景实例数值 ID。</param>
    /// <param name="sceneKey">场景逻辑键。</param>
    /// <param name="battleNodeId">申请归属权的战斗节点 ID。</param>
    /// <returns>注册成功返回生成的场景路由条目；若已存在冲突则返回 <see langword="null"/>。</returns>
    ValueTask<SceneRouteDto?> TryRegisterSceneAsync(long sceneId, string sceneKey, string battleNodeId);

    /// <summary>
    /// 按场景实例 ID 查询当前有效的战斗节点归属路由。
    /// </summary>
    /// <param name="sceneId">场景实例数值 ID。</param>
    /// <returns>若路由存在则返回 <see cref="SceneRouteDto"/>；否则返回 <see langword="null"/>。</returns>
    ValueTask<SceneRouteDto?> GetSceneRouteAsync(long sceneId);

    /// <summary>
    /// 注销指定场景实例的路由记录（场景回收/卸载后调用），支持可选的 <c>OwnerEpoch</c> CAS 校验。
    /// <para>
    /// 典型用法：业务侧完成场景排空并在战斗节点卸载场景后，携带先前 <see cref="GetSceneRouteAsync"/> 读到的
    /// <see cref="SceneRouteDto.OwnerEpoch"/> 调用本方法，避免误删在此期间已被 <see cref="TryTransferSceneAsync"/> 迁移或重新注册的路由。
    /// 成功注销后若配置了持久化状态存储，会同步刷新目录快照。
    /// </para>
    /// </summary>
    /// <param name="sceneId">场景实例数值 ID。</param>
    /// <param name="expectedEpoch">预期纪元号；传入负值（默认 <c>-1</c>）表示无条件注销，传入非负值时仅当当前纪元匹配才移除。</param>
    /// <returns>成功注销返回 <see langword="true"/>；路由不存在或纪元不匹配返回 <see langword="false"/>。</returns>
    ValueTask<bool> UnregisterSceneAsync(long sceneId, long expectedEpoch = -1);

    /// <summary>
    /// 使用 <c>OwnerEpoch</c> CAS 校验尝试将场景归属权原子迁移至新的战斗节点。
    /// </summary>
    /// <param name="sceneId">待迁移的场景实例 ID。</param>
    /// <param name="newBattleNodeId">接管该场景的新战斗节点 ID。</param>
    /// <param name="expectedEpoch">调用方预期的当前归属纪元号，用于防止并发切服脑裂。</param>
    /// <returns>迁移成功返回递增纪元后的最新路由；若纪元不匹配或场景不存在则返回 <see langword="null"/>。</returns>
    ValueTask<SceneRouteDto?> TryTransferSceneAsync(long sceneId, string newBattleNodeId, long expectedEpoch);

    /// <summary>
    /// 注册某边缘网关当前已接入指定外围 Silo 的 <c>OuterIngressServer</c> 实例，供其他 Silo 执行跨 Silo 推送转发路由。
    /// </summary>
    /// <param name="gatewayNodeId">已建立连接的边缘网关节点标识。</param>
    /// <param name="siloNodeId">接收该网关连接的 Silo 节点标识。</param>
    /// <param name="host">该 Silo <c>OuterIngressServer</c> 的内网可达主机地址。</param>
    /// <param name="port">该 Silo <c>OuterIngressServer</c> 的内部 RPC 监听端口。</param>
    ValueTask RegisterGatewayIngressAsync(string gatewayNodeId, string siloNodeId, string host, int port);

    /// <summary>
    /// 在网关断开或 Silo 停机时注销指定网关与 Silo 之间的接入路由映射。
    /// </summary>
    /// <param name="gatewayNodeId">边缘网关节点标识。</param>
    /// <param name="siloNodeId">原持有连接的 Silo 节点标识。</param>
    ValueTask UnregisterGatewayIngressAsync(string gatewayNodeId, string siloNodeId);

    /// <summary>
    /// 查询当前持有指定网关长连接的所有在线 Silo 接入路由（用于跨 Silo 转发下行推送）。
    /// </summary>
    /// <param name="gatewayNodeId">目标边缘网关节点标识。</param>
    /// <returns>可用的 Silo 接入路由数组；若当前无 Silo 持有该网关连接则返回空数组。</returns>
    ValueTask<GatewayIngressRouteDto[]> GetGatewayIngressRoutesAsync(string gatewayNodeId);

    /// <summary>
    /// 为指定节点申请全局唯一的雪花 <c>WorkerId</c> 租约（内置启动撞号冲突检测与失联冷却隔离期保护）。
    /// </summary>
    /// <param name="nodeId">申请节点全局唯一标识。</param>
    /// <param name="maxWorkerId">允许分配的最大槽位上限（标准 10 位为 1023，JS 53 位安全模式 6 位为 63）。</param>
    /// <param name="ttlMs">租约有效毫秒数（默认 30,000ms）。</param>
    /// <param name="preferredWorkerId">可选期望固定槽位（负数表示自动分配）。</param>
    /// <param name="strictPreferred">为 <see langword="true"/> 时若期望固定槽位已被其他节点占用或处于隔离期，直接返回 <see langword="null"/> 触发启动冲突告警。</param>
    ValueTask<WorkerIdLeaseDto?> AcquireWorkerIdLeaseAsync(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false);

    /// <summary>
    /// 携带预期 <paramref name="leaseEpoch"/> 代际围栏续期雪花 <c>WorkerId</c> 租约。
    /// </summary>
    ValueTask<WorkerIdLeaseDto?> RenewWorkerIdLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        long ttlMs = 30_000);

    /// <summary>
    /// 节点优雅停机时主动归还雪花 <c>WorkerId</c> 租约。
    /// </summary>
    ValueTask<bool> ReleaseWorkerIdLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch);
}

/// <summary>
/// 通用单玩家会话锚点 Grain（主键 <c>Key = RoleId</c>）。
/// </summary>
/// <remarks>
/// 依托 Orleans 10 单线程 Actor 串行语义，无锁维护玩家在线状态、网关/战斗服/场景绑定关系与原子 <c>RouteVersion</c> CAS 切图，
/// 并将外围业务协议包分发至可插拔的游戏处理器（框架层零硬编码具体业务字段）。
/// </remarks>
public interface ISessionAnchorGrain : IGrainWithIntegerKey
{
    /// <summary>
    /// 绑定角色在指定网关与战斗场景上的在线状态，递增路由版本号并返回此前所在的旧网关节点。
    /// </summary>
    /// <param name="gatewayNodeId">当前接入的网关节点 ID。</param>
    /// <param name="battleNodeId">当前所在的战斗节点 ID。</param>
    /// <param name="sceneId">当前所在的场景实例 ID。</param>
    /// <param name="sceneKey">当前所在的场景逻辑键。</param>
    /// <returns>包含受理状态、旧网关节点与最新路由版本号的 <see cref="SessionBindResult"/>。</returns>
    ValueTask<SessionBindResult> BindOnlineAsync(string gatewayNodeId, string battleNodeId, long sceneId, string sceneKey);

    /// <summary>
    /// 将指定网关节点上的角色会话锚点标记为离线（仅当当前绑定的网关与参数一致时生效，避免误杀已重连的新会话）。
    /// </summary>
    /// <param name="gatewayNodeId">发起下线通知的网关节点 ID。</param>
    /// <returns>表示状态更新完成的异步任务。</returns>
    ValueTask MarkOfflineAsync(string gatewayNodeId);

    /// <summary>
    /// 获取当前角色的完整会话锚点状态快照。
    /// </summary>
    /// <returns>只读不可变的 <see cref="SessionAnchorState"/> 快照。</returns>
    ValueTask<SessionAnchorState> GetAnchorAsync();

    /// <summary>
    /// 通过路由版本号 CAS 校验原子切换角色的目标战斗节点与场景路由。
    /// </summary>
    /// <param name="targetBattleNodeId">目标战斗节点 ID。</param>
    /// <param name="targetSceneId">目标场景实例 ID。</param>
    /// <param name="targetSceneKey">目标场景逻辑键。</param>
    /// <param name="expectedRouteVersion">调用方持有的预期当前路由版本号。</param>
    /// <returns>切换成功返回递增后的新路由版本号；若版本号冲突则返回 -1。</returns>
    ValueTask<int> TrySwitchRouteAsync(string targetBattleNodeId, long targetSceneId, string targetSceneKey, int expectedRouteVersion);

    /// <summary>
    /// 受理来自边缘网关的外围业务协议信封，并路由到已注册的 <see cref="IOuterPacketHandler"/> 执行处理。
    /// </summary>
    /// <param name="envelope">外围业务数据包信封。</param>
    /// <returns>处理器返回的应答结果；未匹配处理器时返回 <see cref="OuterPacketResponse.Unhandled"/>。</returns>
    ValueTask<OuterPacketResponse> HandleOuterPacketAsync(OuterPacketEnvelope envelope);
}

/// <summary>
/// 通用战斗 WAL 发件箱结算消费者 Grain（主键 <c>Key = SceneId</c> 或分区 ID）。
/// </summary>
/// <remarks>
/// <para>
/// 内部维护的内存有界 <c>IdempotencyLedger</c>（容量 131,072）<b>仅作为热路径内存去重缓存</b>，
/// 用于零 DB 压力地拦截短时间窗口内的 RPC 重试或 WAL 重复投递；该缓存非持久化，在 Grain 失活、Silo 重启或超出环形淘汰窗口后不再保留历史键。
/// </para>
/// <para>
/// <b>最终精确一次（Exact-Once）兜底契约</b>：跨进程重启、跨 Silo 故障转移以及长周期重放的精确一次去重，
/// 必须由业务侧实现的 <see cref="ISettlementEventProcessor"/> 在数据库本地事务中对 <see cref="SettlementEventDto.EventId"/> 施加唯一约束（如主键或 <c>UNIQUE(event_id)</c> + <c>INSERT ... ON CONFLICT DO NOTHING</c>）与资产/掉落更新同事务原子提交来兜底保证。
/// </para>
/// </remarks>
public interface ISettlementConsumerGrain : IGrainWithIntegerKey
{
    /// <summary>
    /// 批量消费战斗服投递的 WAL 结算事件列表，执行幂等去重并返回确认提交结果。
    /// </summary>
    /// <param name="events">待消费的结算事件有序批次。</param>
    /// <returns>包含已提交、重复跳过与失败事件 ID 集合的 <see cref="SettlementBatchResult"/>。</returns>
    ValueTask<SettlementBatchResult> ConsumeBatchAsync(List<SettlementEventDto> events);
}

// =========================================================================
// 可插拔游戏业务扩展契约（基础设施层零具体游戏业务逻辑）
// =========================================================================

/// <summary>
/// 外围集群到边缘网关的下行主动推送汇口，允许任意 Orleans Grain 或业务处理器通过 <c>Pixiu.InternalRpc</c> 向在线玩家推送协议帧。
/// </summary>
public interface IOuterGatewayPushSink
{
    /// <summary>
    /// 向指定网关上的单个在线角色推送协议数据包。
    /// </summary>
    /// <param name="gatewayNodeId">目标角色所在的边缘网关节点 ID。</param>
    /// <param name="roleId">目标接收角色 ID。</param>
    /// <param name="protoId">下行协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读内存。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示推送帧写入完成的异步任务。</returns>
    ValueTask PushSinglePlayerAsync(
        string gatewayNodeId,
        long roleId,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default);

    /// <summary>
    /// 向同一网关上的多名在线角色发送共享载荷的组播聚合推送，网关收到后自动零拷贝扇出到各角色下行通道。
    /// </summary>
    /// <param name="gatewayNodeId">目标边缘网关节点 ID。</param>
    /// <param name="roleIds">目标接收角色 ID 切片集合。</param>
    /// <param name="protoId">下行协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="sceneId">关联场景实例 ID（非场景广播可传 0）。</param>
    /// <param name="sharedPayload">所有目标角色共享的协议载荷字节内存。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示组播聚合帧发送完成的异步任务。</returns>
    ValueTask PushMultiPlayerAsync(
        string gatewayNodeId,
        ReadOnlyMemory<long> roleIds,
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlyMemory<byte> sharedPayload,
        CancellationToken ct = default);
}

/// <summary>
/// 可插拔的游戏层外围业务协议处理器，由 <see cref="ISessionAnchorGrain"/> 按协议号路由调用。
/// </summary>
public interface IOuterPacketHandler
{
    /// <summary>
    /// 在玩家会话锚点 Actor 上下文中异步处理单条外围业务协议包。
    /// </summary>
    /// <param name="anchor">当前玩家的在线会话锚点只读快照。</param>
    /// <param name="envelope">客户端上行外围业务数据包信封。</param>
    /// <param name="pushSink">可用于向本人或其他在线玩家主动下推消息的网关推送汇口。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>处理结果及可选的同步回包内容。</returns>
    ValueTask<OuterPacketResponse> HandleAsync(
        SessionAnchorState anchor,
        OuterPacketEnvelope envelope,
        IOuterGatewayPushSink pushSink,
        CancellationToken ct);
}

/// <summary>
/// 外围业务协议处理器注册表查找与注册契约，负责将协议号映射至对应的 <see cref="IOuterPacketHandler"/> 实现并驱动可选的 <see cref="IOuterPacketFilter"/> 拦截管线。
/// </summary>
public interface IOuterPacketHandlerRegistry
{
    /// <summary>
    /// 尝试根据协议号解析已注册的外围业务处理器。
    /// </summary>
    /// <param name="protoId">待分发的业务协议号。</param>
    /// <param name="handler">若命中则输出对应处理器实例，否则为 <see langword="null"/>。</param>
    /// <returns>是否成功解析到处理器。</returns>
    bool TryResolve(ushort protoId, out IOuterPacketHandler? handler);

    /// <summary>
    /// 注册或覆盖指定协议号对应的外围业务处理器（供源生成的 <c>RegisterGeneratedOuterHandlers</c> 扩展方法直接调用）。
    /// </summary>
    void Register(ushort protoId, IOuterPacketHandler handler) =>
        throw new NotSupportedException($"Registry '{GetType().FullName}' does not support dynamic handler registration.");

    /// <summary>
    /// 在还原跨 Silo 分布式 <c>TraceId</c> 上下文后，按协议号分发并执行目标处理器（及已注册的 <see cref="IOuterPacketFilter"/> 拦截链）。
    /// </summary>
    async ValueTask<OuterPacketResponse> DispatchAsync(
        SessionAnchorState anchor,
        OuterPacketEnvelope envelope,
        IOuterGatewayPushSink pushSink,
        CancellationToken ct = default)
    {
        if (!TryResolve(envelope.ProtoId, out var handler) || handler is null)
        {
            return OuterPacketResponse.Unhandled;
        }

        using var _ = envelope.TraceId != 0 ? Pixiu.Observability.PixiuTraceContext.BeginScope(envelope.TraceId) : default;
        return await handler.HandleAsync(anchor, envelope, pushSink, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// 外围 Silo 进程内零 Grain 激活在线玩家追踪契约（<c>O(1)</c> 内存探测），用于在结算等高频链路快速探测玩家是否在线而无需激活冷 <see cref="ISessionAnchorGrain"/>。
/// </summary>
/// <remarks>
/// <para>
/// 在 <c>BindSession</c>/<c>BindOnlineAsync</c> 与 <c>UnbindSession</c>/<c>MarkOfflineAsync</c> 时自动更新本 Silo 进程内在线表，
/// 使 <see cref="ISettlementConsumerGrain"/> 能够以零远程 RPC 与零 Grain 激活成本向 <see cref="ISettlementEventProcessor"/> 透传 <c>isActorOnline</c> 提示。
/// </para>
/// <para>
/// <b>多 Silo 说明</b>：本追踪表属于 Silo 本地内存视图（<c>true</c> 代表近期已由本 Silo 观测到绑定在线；在多 Silo 部署中若返回 <c>false</c> 也可能是玩家挂载在其他 Silo），
/// 因此业务逻辑仅应将 <c>isActorOnline</c> 作为下行推送捷径/离线落邮件等启发式优化提示，最终幂等账本仍须依托数据库唯一约束保证。
/// </para>
/// </remarks>
public interface IOnlineRoleTracker
{
    /// <summary>获取当前本 Silo 内存追踪表中标记为在线的角色总数。</summary>
    int OnlineCount { get; }

    /// <summary>在会话绑定上线时将 <paramref name="roleId"/> 标记为在线，并可选关联当前挂载网关 <paramref name="gatewayNodeId"/>。</summary>
    void MarkOnline(long roleId, string? gatewayNodeId = null);

    /// <summary>在会话下线时注销在线状态；若传入非空 <paramref name="gatewayNodeId"/>，仅当与当前登记网关一致时执行移除（防异地顶号乱序退登误伤新会话）。</summary>
    void MarkOffline(long roleId, string? gatewayNodeId = null);

    /// <summary>在某边缘网关节点整机断连时，批量清理挂载于该网关的在线登记并返回清理条数。</summary>
    int MarkGatewayOffline(string gatewayNodeId);

    /// <summary>零激活 O(1) 探测指定角色当前是否处于在线追踪表中。</summary>
    bool IsOnline(long roleId);

    /// <summary>零激活 O(1) 尝试读取指定角色当前挂载的边缘网关节点 ID。</summary>
    bool TryGetGatewayNodeId(long roleId, out string? gatewayNodeId);
}

/// <summary>
/// 可插拔的游戏层战斗结算事件处理器，由 <see cref="ISettlementConsumerGrain"/> 在完成热缓存查重后调用。
/// </summary>
/// <remarks>
/// <b>精确一次持久化契约</b>：<see cref="ISettlementConsumerGrain"/> 内部的内存 <c>IdempotencyLedger</c> 仅作有界热缓存（非持久化且满容会淘汰旧键），
/// 不可作为唯一幂等防线。生产实现<b>必须</b>在同一个数据库事务中通过 <see cref="SettlementEventDto.EventId"/> 的唯一约束（如 <c>UNIQUE</c> 键 / <c>INSERT ... ON CONFLICT DO NOTHING</c>）与实际资产入账原子提交：
/// <list type="bullet">
/// <item><description>首次落库成功：执行业务发奖并提交事务，返回 <see langword="true"/>。</description></item>
/// <item><description>命中 DB 唯一约束冲突（说明此前已持久化但缓存未命中或重启后重放）：跳过业务入账且<b>必须返回 <see langword="true"/></b>，以便上游安全推进战斗服 WAL 位点。</description></item>
/// <item><description>发生数据库瞬态故障或连接超时：回滚事务并返回 <see langword="false"/>，等待战斗服下次重试。</description></item>
/// </list>
/// </remarks>
public interface ISettlementEventProcessor
{
    /// <summary>
    /// 异步执行单条战斗结算事件的持久化处理（须在业务 DB 事务中通过 <see cref="SettlementEventDto.EventId"/> 唯一约束保障最终精确一次）。
    /// </summary>
    /// <param name="evt">待处理的战斗结算事件。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若本次落库成功或 DB 唯一约束确认此前已落库（可安全推进 WAL 提交位点）则返回 <see langword="true"/>；瞬态失败待重试则返回 <see langword="false"/>。</returns>
    ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct);

    /// <summary>
    /// 带零激活在线提示（<paramref name="isActorOnline"/>）的战斗结算事件处理入口；
    /// 默认向后兼容直接转发至 <see cref="ProcessAsync(SettlementEventDto, CancellationToken)"/>，业务可重写本方法以按发起者在线/离线态分流发奖或邮件通知。
    /// </summary>
    /// <param name="evt">待处理的战斗结算事件。</param>
    /// <param name="isActorOnline">通过 <see cref="IOnlineRoleTracker"/> 零激活探测得到的发起角色在线启发式提示。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若本次落库成功或 DB 唯一约束确认此前已落库则返回 <see langword="true"/>；瞬态失败待重试则返回 <see langword="false"/>。</returns>
    ValueTask<bool> ProcessAsync(SettlementEventDto evt, bool isActorOnline, CancellationToken ct) =>
        ProcessAsync(evt, ct);
}

/// <summary>
/// 基于 Orleans <see cref="IClusterDirectoryGrain"/> 全局控制面的分布式雪花 <c>WorkerId</c> 租约提供方适配器。
/// </summary>
public sealed class OrleansWorkerIdLeaseProvider(IGrainFactory grainFactory) : Pixiu.Algorithms.Id.ISnowflakeWorkerIdLeaseProvider
{
    /// <inheritdoc />
    public async ValueTask<Pixiu.Algorithms.Id.SnowflakeWorkerLease?> TryAcquireLeaseAsync(
        string nodeId,
        int maxWorkerId = 1023,
        long ttlMs = 30_000,
        int preferredWorkerId = -1,
        bool strictPreferred = false,
        CancellationToken ct = default)
    {
        var dir = grainFactory.GetGrain<IClusterDirectoryGrain>(0);
        var dto = await dir.AcquireWorkerIdLeaseAsync(nodeId, maxWorkerId, ttlMs, preferredWorkerId, strictPreferred).ConfigureAwait(false);
        return dto is null
            ? null
            : new Pixiu.Algorithms.Id.SnowflakeWorkerLease(dto.WorkerId, dto.NodeId, dto.LeaseEpoch, dto.AcquiredUnixMs, dto.ExpiresUnixMs);
    }

    /// <inheritdoc />
    public async ValueTask<Pixiu.Algorithms.Id.SnowflakeWorkerLease?> TryRenewLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        long ttlMs = 30_000,
        CancellationToken ct = default)
    {
        var dir = grainFactory.GetGrain<IClusterDirectoryGrain>(0);
        var dto = await dir.RenewWorkerIdLeaseAsync(nodeId, workerId, leaseEpoch, ttlMs).ConfigureAwait(false);
        return dto is null
            ? null
            : new Pixiu.Algorithms.Id.SnowflakeWorkerLease(dto.WorkerId, dto.NodeId, dto.LeaseEpoch, dto.AcquiredUnixMs, dto.ExpiresUnixMs);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ReleaseLeaseAsync(
        string nodeId,
        int workerId,
        long leaseEpoch,
        CancellationToken ct = default)
    {
        var dir = grainFactory.GetGrain<IClusterDirectoryGrain>(0);
        return await dir.ReleaseWorkerIdLeaseAsync(nodeId, workerId, leaseEpoch).ConfigureAwait(false);
    }
}
