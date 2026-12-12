using Pixiu.Observability;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 网关对外服务状态（用于维护白名单验收、负载均衡摘流量与优雅停服排空）。
/// </summary>
public enum GatewayServiceState : byte
{
    /// <summary>正常对外开放服务，<c>/health</c> 返回 200 healthy。</summary>
    Open = 0,

    /// <summary>维护模式：普通玩家登录收到 <see cref="GatewayProtoIds.MaintenanceNoticePush"/> 并拒绝接入，命中白名单的 GM/QA 账号照常放行；<c>/health</c> 返回 503。</summary>
    Maintenance = 1,

    /// <summary>停服排空模式：拒绝所有新登录，向已在线玩家推送停服倒计时并等待安全退出与落盘；<c>/health</c> 返回 503 draining。</summary>
    Draining = 2,
}

/// <summary>
/// 下行出站 QoS 优先级通道，用于消除队头阻塞（Head-of-Line）、执行优先级感知背压丢包，
/// 以及驱动双通道（Dual-Channel）传输分流（Critical 始终走可靠主通道；Normal/Low 可选卸载至不可靠 UDP 副通道）。
/// </summary>
/// <remarks>
/// 配合 <see cref="ShardedOutboundDispatcher"/> 的三车道隔离机制使用：
/// 不同优先级的协议帧绝不会混入同一个 Socket 批次包，从而防止高频快照或瞬态特效阻塞关键逻辑消息。
/// </remarks>
public enum OutboundPriority : byte
{
    /// <summary>
    /// 关键级（Tier-1）：登录、聊天、交易、技能释放以及核心状态事件（进出场景、死亡、全量重同步）。
    /// 绝不与低优先级帧合包，始终享受 0ms Nagle 零延迟直发，且严格走可靠主连接（TCP/KCP）。
    /// </summary>
    Critical = 0,

    /// <summary>
    /// 普通级（Tier-2）：常规状态快照（移动、停步、血量与属性同步）。
    /// 支持自动卸载到不可靠 UDP 副通道以及自适应微合包（Adaptive Coalescing），拥塞超过第二阈值时才触发背压丢弃。
    /// </summary>
    Normal = 1,

    /// <summary>
    /// 低优先级（Tier-3）：瞬态视觉效果（伤害飘字、受击动画等可容忍丢失的数据）。
    /// 在分片队列背压拥塞时最先被丢弃，以保护高优先级通道的带宽与延迟预算。
    /// </summary>
    Low = 2,
}

/// <summary>
/// 网关接入鉴权结果，携带玩家身份、加密随机种子及初始战斗场景路由信息。
/// </summary>
/// <param name="Success">鉴权是否通过。</param>
/// <param name="PlayerId">账号或玩家全局唯一标识。</param>
/// <param name="RoleId">当前登录角色全局唯一标识。</param>
/// <param name="CryptoSeed">会话级流加密或 AEAD 随机数派生种子。</param>
/// <param name="InitialSceneKey">初始逻辑或实例场景键（例如 <c>"{mapId}:{stageId}:{line}"</c>）。</param>
/// <param name="InitialBattleNodeId">初始目标战斗节点标识，用于网关直连战斗服转发。</param>
/// <param name="InitialSceneId">初始战斗场景实例数值 ID，用于热路径零字符串分配转发。</param>
/// <param name="SessionKey">可选的协商派生 256 位 AEAD 会话密钥（如由 ECDH P-256 + HKDF 派生）。</param>
/// <param name="ServerEphemeralPublicKey">可选的服务端 64 字节临时 ECDH P-256 公钥坐标（随 <c>AuthRes</c> 下发客户端）。</param>
/// <param name="ReconnectTokenMask">可选的 16 字节一次性 HKDF 掩码（用于对 <c>AuthRes</c> 中的重连令牌做传输期异或保护）。</param>
public readonly record struct AuthResult(
    bool Success,
    long PlayerId,
    long RoleId,
    uint CryptoSeed,
    string InitialSceneKey = "",
    string InitialBattleNodeId = "",
    long InitialSceneId = 0,
    byte[]? SessionKey = null,
    byte[]? ServerEphemeralPublicKey = null,
    byte[]? ReconnectTokenMask = null);

/// <summary>
/// 可插拔的网关鉴权扩展点，在收到 <c>GatewayProtoIds.AuthReq</c> 协议包时触发执行。
/// </summary>
public interface IGatewayAuthenticator
{
    /// <summary>
    /// 异步校验客户端提交的鉴权载荷，并返回绑定到会话的身份与路由结果。
    /// </summary>
    /// <param name="session">当前发起鉴权的网关会话。</param>
    /// <param name="payload">客户端上传的鉴权原始字节载荷。</param>
    /// <param name="ct">用于取消异步鉴权操作的取消令牌。</param>
    /// <returns>包含鉴权成败、角色 ID、加密种子与初始路由信息的 <see cref="AuthResult"/>。</returns>
    ValueTask<AuthResult> AuthenticateAsync(GatewaySession session, ReadOnlyMemory<byte> payload, CancellationToken ct);
}

/// <summary>
/// 可插拔的实时战斗面转发器，负责将战斗协议号区间（13000..15999）的报文直连转发至战斗服。
/// </summary>
public interface IBattlePlaneForwarder
{
    /// <summary>
    /// 将来自客户端的实时战斗数据包转发到目标战斗节点。
    /// </summary>
    /// <param name="session">已鉴权的客户端网关会话，包含目标战斗节点与场景 ID。</param>
    /// <param name="packet">池化解码后的客户端数据包（由调用方在方法返回后回收）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示异步转发操作完成的任务。</returns>
    ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct);
}

/// <summary>
/// 可插拔的外围业务面转发器，负责将常规业务协议号区间（10000..12999 及 16000+）转发至 Orleans Silo 或外围业务集群。
/// </summary>
public interface IOuterPlaneForwarder
{
    /// <summary>
    /// 将来自客户端的外围业务数据包转发至外围集群节点。
    /// </summary>
    /// <param name="session">已鉴权的客户端网关会话。</param>
    /// <param name="packet">池化解码后的客户端数据包（由调用方在方法返回后回收）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示异步转发操作完成的任务。</returns>
    ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct);
}

/// <summary>
/// 可插拔的网关本地控制协议处理器，用于扩展处理 1000..1999 区间内的自定义本地控制报文。
/// </summary>
public interface ILocalPacketHandler
{
    /// <summary>
    /// 在网关本地处理未由内置控制逻辑接管的本地协议包。
    /// </summary>
    /// <param name="session">触发该请求的客户端会话。</param>
    /// <param name="packet">池化解码后的控制数据包。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示异步处理完成的任务。</returns>
    ValueTask HandleLocalAsync(GatewaySession session, PooledPacket packet, CancellationToken ct);
}

/// <summary>
/// 网关服务端全局配置项，涵盖传输层监听、协议编解码、分片下行调度（v2）、HTTP 监控以及边缘安全防重放与断线续传策略。
/// </summary>
public sealed class GatewayOptions
{
    /// <summary>当前网关节点的唯一标识（例如 <c>"gw-1"</c>），用于集群路由与监控打标。</summary>
    public string GatewayId { get; set; } = "gw-1";

    /// <summary>底层多协议传输服务端配置（监听端点列表、最大连接数、空闲与发送超时等）。</summary>
    public TransportServerOptions Transport { get; set; } = new();

    /// <summary>游戏二进制协议配置（CRC32 校验开关、加解密算法实现等）。</summary>
    public ProtocolOptions Protocol { get; set; } = new();

    /// <summary>
    /// 可选的自定义双平面协议路由表（如直接赋值为 <c>PixiuGeneratedProtocol.CreateRouteTable()</c>）；
    /// 当 <see cref="GatewayServer"/> 构造函数未显式传入 <c>routeTable</c> 参数时自动采用本配置。
    /// </summary>
    public ProtoRouteTable? RouteTable { get; set; }

    // 分片下行调度器 v2 配置（协议感知 MTU 硬切分 + 三级优先级隔离 + 自适应微合包）
    /// <summary>下行调度分片数量（按 <c>RoleId</c> 确定性哈希映射，默认 16，有效范围 1..64）。</summary>
    public int OutboundShardCount { get; set; } = 16;

    /// <summary>单个下行分片允许缓存的最大字节预算（默认 8MB），用于分级背压保护与防 OOM。</summary>
    public long OutboundShardByteBudget { get; set; } = 8 * 1024 * 1024;

    /// <summary>单个下行分片允许缓存的最大帧数上限（默认 4096 帧）。</summary>
    public int OutboundShardFrameLimit { get; set; } = 4096;

    /// <summary>单次唤醒周期内单个玩家通道的基准合包帧数规模（默认 32）。</summary>
    public int OutboundMaxCoalesceBatch { get; set; } = 32;

    /// <summary>TCP 单次 Socket 批量发送最大字节数（默认 16KB；兼顾减少系统调用、避免缓冲膨胀且远低于 85KB LOH 阈值）。</summary>
    public int OutboundTcpMaxBatchBytes { get; set; } = 16 * 1024;

    /// <summary>KCP 单次批量发送最大字节数（默认 1344B &lt;= KCP MSS 1376B，确保单段 frg=0 发送，避免多分片队头阻塞）。</summary>
    public int OutboundKcpMaxBatchBytes { get; set; } = 1344;

    /// <summary>原始 UDP 单次数据报最大字节数（默认 1200B，遵循 RFC 9000 安全互联网 MTU 规范，杜绝 IP 层分片丢包）。</summary>
    public int OutboundUdpMaxBatchBytes { get; set; } = 1200;

    /// <summary>分片字节占用率触发丢弃 <see cref="OutboundPriority.Low"/> 帧的百分比阈值（默认 70%）。</summary>
    public double OutboundShedLowThresholdPct { get; set; } = 70.0;

    /// <summary>分片字节占用率触发丢弃 <see cref="OutboundPriority.Normal"/> 帧的百分比阈值（默认 85%），为 Critical 保留最后 15% 专属预算。</summary>
    public double OutboundShedNormalThresholdPct { get; set; } = 85.0;

    /// <summary>是否启用面向 Normal/Low 通道的动态应用层 Nagle 微合包窗口（Critical 通道始终保持 0ms 直发）。</summary>
    public bool OutboundEnableAdaptiveCoalescing { get; set; }

    /// <summary>自适应微合包窗口上限（毫秒，默认 4ms），运行时会根据 <see cref="OutboundTargetTickHz"/> 自动钳制。</summary>
    public int OutboundMaxCoalesceWindowMs { get; set; } = 4;

    /// <summary>目标战斗模拟帧率（Hz，默认 20Hz），用于自动收敛微合包窗口上限（例如 20Hz 最高 4ms；120Hz 自动降为 0ms）。</summary>
    public int OutboundTargetTickHz { get; set; } = 20;

    /// <summary>内嵌监控 HTTP 监听端口（小于 0 表示禁用；0 表示由系统分配临时端口；生产环境可设为如 15000）。</summary>
    public int MonitoringHttpPort { get; set; } = -1;

    /// <summary>内嵌监控 HTTP 服务绑定的监听 IP 地址（默认 <c>"127.0.0.1"</c>；空白、<c>"*"</c>、<c>"0.0.0.0"</c>、<c>"Any"</c> 均表示监听全部网卡）。</summary>
    public string MonitoringHttpIp { get; set; } = "127.0.0.1";

    /// <summary>监控指标环形历史缓冲保留时长（秒，默认 300 秒）。</summary>
    public int MetricsHistorySeconds { get; set; } = 300;

    /// <summary>监控采样器的周期性采样间隔（毫秒，默认 1000ms）。</summary>
    public int MetricsSampleIntervalMs { get; set; } = 1000;

    // 边缘安全、防重放与断线无缝重连配置（里程碑 A）
    /// <summary>
    /// 是否显式允许在未注册 <see cref="IGatewayAuthenticator"/> 时退回无密码学凭证的开发占位鉴权模式（<b>默认 <see langword="false"/>，安全默认关闭 Fail-Closed</b>）。
    /// 生产环境严禁开启，必须注入 <see cref="HmacTicketGatewayAuthenticator"/> 或自定义凭证校验器；本地压测或快速原型验证需显式设为 <see langword="true"/>。
    /// </summary>
    public bool AllowInsecureDevAuth { get; set; }

    /// <summary>是否为已鉴权且带非零序列号（MessageId）的上行包启用 64 位滑动窗口防重放校验（注意：只要会话启用了 AEAD 加密，网关将自动强制执行防重放校验与客户端 31 位序号隔离）。</summary>
    public bool EnableAntiReplay { get; set; }

    /// <summary>
    /// 启用 AEAD 会话加密时触发自动透明 Rekey（<see cref="GatewayProtoIds.RekeyNotify"/>）的双向序列号高水位阈值（默认 <c>0x7000_0000</c> ≈ 18.7 亿包，预留超 2.68 亿包轮换余量；设为 0 表示禁用自动水位触发，但仍保留硬上限熔断）。
    /// </summary>
    public uint AeadRekeyThreshold { get; set; } = 0x7000_0000u;

    /// <summary>
    /// 启用 AEAD 会话加密时的硬序列号围栏上限（默认 <c>0x7FFF_FFF0</c>）；若对端拒绝或未能及时完成 Rekey 导致单向计数触及此上限，网关立即拒绝继续加密并强制断连，从数学上杜绝 32 位序号回绕复用 Nonce。
    /// </summary>
    public uint AeadHardSequenceLimit { get; set; } = 0x7FFF_FFF0u;

    /// <summary>单会话可持续上行包速率上限（QPS；0 表示不限流，便于微基准压测）。</summary>
    public double MaxPacketsPerSecPerSession { get; set; }

    /// <summary>当 <see cref="MaxPacketsPerSecPerSession"/> &gt; 0 时，单会话令牌桶允许的突发容量（默认 100 包）。</summary>
    public double SessionBurstPackets { get; set; } = 100;

    /// <summary>单 IP 发起 <c>AuthReq</c> 鉴权请求的持续速率上限（次/秒；0 表示不限流）。</summary>
    public double MaxAuthPerSecPerIp { get; set; }

    /// <summary>单 IP 鉴权令牌桶的突发容量（默认 30 次）。</summary>
    public double AuthBurstPerIp { get; set; } = 30;

    /// <summary>已鉴权会话意外断线后的状态保留宽限期（秒，默认 15 秒；0 表示禁用断线续传），期间允许通过 <c>ReconnectReq</c> 无缝恢复。</summary>
    public double ReconnectGraceSeconds { get; set; } = 15.0;

    // 开服登录削峰与有序排队配置（边缘准入控制，防止瞬间万人洪峰打爆数据库、Orleans 与公网带宽）
    /// <summary>
    /// 允许同时在线的最大已鉴权角色上限（0 表示不限制；例如 30M 带宽服可设为 1200）。
    /// 超过上限后，新登录请求自动进入边缘排队队列，不再粗暴断开连接；断线宽限期内的 <c>ReconnectReq</c> 自动走绿色通道免排队。
    /// </summary>
    public int MaxOnlineRoles { get; set; }

    /// <summary>
    /// 全局平滑放行进服速率上限（人/秒；0 表示不限制；例如开服削峰可设为 50~100 人/秒）。
    /// 即使当前在线为 0，也按匀速令牌放行，防止开服首秒数千人同时查库、激活 Grain 与拉取全量进图快照造成带宽雪崩。
    /// </summary>
    public double MaxAdmissionsPerSecond { get; set; }

    /// <summary>
    /// 当启用 <see cref="MaxAdmissionsPerSecond"/> 时，放行令牌桶允许的瞬时突发容量（默认 10 人；设为 1 可实现严格匀速滴灌）。
    /// </summary>
    public double AdmissionBurst { get; set; } = 10;

    /// <summary>
    /// 登录排队队列最大容纳人数（默认 5000）；超出时直接下发 <c>QueueStatusPush(FullRejected)</c> 并优雅关闭连接。
    /// </summary>
    public int MaxLoginQueueSize { get; set; } = 5_000;

    /// <summary>
    /// 后台向排队中玩家周期推送实时排位与预估等待秒数的间隔（毫秒，默认 2000ms）。
    /// </summary>
    public int QueueStatusPushIntervalMs { get; set; } = 2_000;

    /// <summary>
    /// 可选的业务无关排队优先级计算钩子（返回值越大排位越靠前，同优先级严格 FIFO；如业务可按 GM=100、白名单/VIP=10、普通=0 分级）。
    /// </summary>
    public Func<GatewaySession, ReadOnlyMemory<byte>, int>? QueuePriorityResolver { get; set; }

    // 优雅停服排空与维护白名单配置
    /// <summary>网关启动时的初始对外服务状态（默认 <see cref="GatewayServiceState.Open"/>；灰度发布或维护开服前可设为 <see cref="GatewayServiceState.Maintenance"/>）。</summary>
    public GatewayServiceState InitialServiceState { get; set; } = GatewayServiceState.Open;

    /// <summary>维护模式下的默认提示文案（通过 <see cref="GatewayProtoIds.MaintenanceNoticePush"/> 下发给被拒绝的普通玩家）。</summary>
    public string MaintenanceReason { get; set; } = "Server under maintenance";

    /// <summary>
    /// 可选的维护模式白名单判定回调（返回 <see langword="true"/> 表示该连接/账号在 <see cref="GatewayServiceState.Maintenance"/> 状态下仍允许放行验收，如内网 IP 或 GM 账号）。
    /// </summary>
    public Func<GatewaySession, ReadOnlyMemory<byte>, bool>? MaintenanceWhitelistResolver { get; set; }

    // 安全运维控制面（/admin/*）与慢包诊断配置
    /// <summary>是否在监控 HTTP 服务上开放 <c>/admin/*</c> 运维控制端点（默认 <see langword="false"/>；生产开启时务必配强随机 <see cref="AdminBearerToken"/>）。</summary>
    public bool EnableAdminHttp { get; set; }

    /// <summary>安全运维控制面 Bearer Token（调用方需携带 <c>Authorization: Bearer &lt;token&gt;</c>）。</summary>
    public string AdminBearerToken { get; set; } = string.Empty;

    /// <summary>可选的自定义业务运维扩展处理器（处理内置 5 个端点之外的 <c>/admin/*</c> 路径）。</summary>
    public IAdminHttpHandler? CustomAdminHandler { get; set; }

    /// <summary>单包处理慢调用诊断阈值（毫秒，默认 50ms；设为 0 表示禁用慢包监控）。</summary>
    public double SlowPacketThresholdMs { get; set; } = 50.0;

    /// <summary>可选的慢包告警回调（默认自动记录 Warning 日志，包含 ProtoId / RoleId / TraceId / ElapsedMs）。</summary>
    public Action<SlowCallRecord>? OnSlowPacket { get; set; }

    /// <summary>
    /// 可选的内嵌静态页面路由映射（直接挂载在 <see cref="MonitoringHttpPort"/> 监控端口上，如 <c>/demo</c> 托管单文件 HTML5 控制台而无需 Nginx）。
    /// </summary>
    public Dictionary<string, StaticHttpContent> StaticPages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 向网关内置 HTTP 端口注册一段静态 UTF-8 HTML 页面（例如 <c>options.MapStaticHtml("/demo", html)</c>）。
    /// </summary>
    public GatewayOptions MapStaticHtml(string path, string html)
    {
        var normalized = path.StartsWith('/') ? path : "/" + path;
        StaticPages[normalized] = new StaticHttpContent("text/html; charset=utf-8", System.Text.Encoding.UTF8.GetBytes(html));
        return this;
    }
}

/// <summary>
/// 分片下行调度器运行状态快照，汇总各分片水位、合包效率、MTU 切分、分级丢包与双通道卸载等核心指标。
/// </summary>
/// <param name="ShardCount">下行分片总数。</param>
/// <param name="ShardByteBudget">单分片字节预算上限。</param>
/// <param name="TotalBufferedBytes">所有分片当前缓冲的总估算字节数。</param>
/// <param name="TotalBufferedFrames">所有分片当前排队的待发送总帧数。</param>
/// <param name="MaxShardBufferedBytes">单个最忙分片的当前缓冲字节数。</param>
/// <param name="MaxShardBufferedFrames">单个最忙分片的当前缓冲帧数。</param>
/// <param name="MaxShardSaturationPct">最忙分片的字节预算占用百分比（0..100+）。</param>
/// <param name="TotalEnqueued">累计成功入队的下行帧总数。</param>
/// <param name="TotalDispatched">累计成功派发到传输层的下行帧总数。</param>
/// <param name="TotalDroppedBackpressure">因分片满载或分级背压策略被丢弃的帧总数。</param>
/// <param name="TotalDroppedOffline">因目标角色已离线而被丢弃的帧总数。</param>
/// <param name="TotalSocketBatches">累计触发底层 Socket 批量写入的次数。</param>
/// <param name="TotalBatchWireBytes">累计批量写入到线上的总字节数。</param>
/// <param name="TotalMtuSplits">因超出协议 MTU 上限而触发硬切分的额外分段次数。</param>
/// <param name="TotalPriorityShedLow">因超过低优先级水位阈值而主动丢弃的 <see cref="OutboundPriority.Low"/> 帧数。</param>
/// <param name="TotalPriorityShedNormal">因超过普通优先级水位阈值而主动丢弃的 <see cref="OutboundPriority.Normal"/> 帧数。</param>
/// <param name="TotalDualChannelOffloaded">成功卸载到不可靠 UDP 副通道发送的帧总数。</param>
/// <param name="CurrentCoalesceWindowMs">当前自适应微合包窗口时长（毫秒）。</param>
public readonly record struct OutboundDispatcherSnapshot(
    int ShardCount,
    long ShardByteBudget,
    long TotalBufferedBytes,
    long TotalBufferedFrames,
    long MaxShardBufferedBytes,
    int MaxShardBufferedFrames,
    double MaxShardSaturationPct,
    long TotalEnqueued,
    long TotalDispatched,
    long TotalDroppedBackpressure,
    long TotalDroppedOffline,
    long TotalSocketBatches,
    long TotalBatchWireBytes = 0,
    long TotalMtuSplits = 0,
    long TotalPriorityShedLow = 0,
    long TotalPriorityShedNormal = 0,
    long TotalDualChannelOffloaded = 0,
    double CurrentCoalesceWindowMs = 0);

/// <summary>
/// 网关业务层无锁原子计数器集合，用于追踪本地处理、双面转发、安全拦截与会话续传等关键运行指标。
/// </summary>
public sealed class GatewayMetrics
{
    private long _localHandled;
    private long _battleForwarded;
    private long _outerForwarded;
    private long _unauthDropped;
    private long _unknownProtoDropped;
    private long _crcMismatchDropped;
    private long _sideChannelsBound;
    private long _rateLimitedDropped;
    private long _replayDropped;
    private long _sessionResumes;
    private long _sessionRekeys;
    private long _sequenceFenceCloses;
    private long _loginQueueAdmitted;
    private long _loginQueueRejectedFull;
    private long _loginQueueCancelled;
    private long _explicitMessageIdReassigned;

    /// <summary>在网关本地直接处理的控制协议包累计数量。</summary>
    public long LocalHandled => Volatile.Read(ref _localHandled);

    /// <summary>转发至实时战斗面的数据包累计数量。</summary>
    public long BattleForwarded => Volatile.Read(ref _battleForwarded);

    /// <summary>转发至外围业务集群的数据包累计数量。</summary>
    public long OuterForwarded => Volatile.Read(ref _outerForwarded);

    /// <summary>因未通过鉴权而被直接丢弃的数据包累计数量。</summary>
    public long UnauthDropped => Volatile.Read(ref _unauthDropped);

    /// <summary>因命中未知协议路由而被丢弃的数据包累计数量。</summary>
    public long UnknownProtoDropped => Volatile.Read(ref _unknownProtoDropped);

    /// <summary>因 CRC32 校验失败而被丢弃的数据包累计数量。</summary>
    public long CrcMismatchDropped => Volatile.Read(ref _crcMismatchDropped);

    /// <summary>成功完成双通道 UDP 副通道绑定的累计次数。</summary>
    public long SideChannelsBound => Volatile.Read(ref _sideChannelsBound);

    /// <summary>因触发会话级或 IP 级令牌桶限流而被丢弃的数据包累计数量。</summary>
    public long RateLimitedDropped => Volatile.Read(ref _rateLimitedDropped);

    /// <summary>因命中 64 位滑动窗口防重放检测而被丢弃的数据包累计数量。</summary>
    public long ReplayDropped => Volatile.Read(ref _replayDropped);

    /// <summary>在断线宽限期内通过重连令牌成功恢复会话的累计次数。</summary>
    public long SessionResumes => Volatile.Read(ref _sessionResumes);

    /// <summary>成功完成 AEAD 会话透明密钥轮换（Rekey）的累计次数。</summary>
    public long SessionRekeys => Volatile.Read(ref _sessionRekeys);

    /// <summary>因触及 AEAD 序列号硬上限熔断围栏而被强制关闭防回绕的会话累计次数。</summary>
    public long SequenceFenceCloses => Volatile.Read(ref _sequenceFenceCloses);

    /// <summary>经由登录排队队列平滑放行进服的累计人数。</summary>
    public long LoginQueueAdmitted => Volatile.Read(ref _loginQueueAdmitted);

    /// <summary>因登录排队队列满载而被拒绝的累计次数。</summary>
    public long LoginQueueRejectedFull => Volatile.Read(ref _loginQueueRejectedFull);

    /// <summary>在排队期间主动取消或断线离开队列的累计人数。</summary>
    public long LoginQueueCancelled => Volatile.Read(ref _loginQueueCancelled);

    /// <summary>
    /// AEAD 模式下业务层以显式 messageId 下发时，因侵占服务端推送域（Bit 31）或与同一密钥下最近已用的 <c>(ProtoId, MessageId)</c> 重复，
    /// 而被网关自动改派为新服务端推送序号（防 AES-GCM Nonce 复用）的累计次数。
    /// </summary>
    public long ExplicitMessageIdReassigned => Volatile.Read(ref _explicitMessageIdReassigned);

    internal void OnLocalHandled() => Interlocked.Increment(ref _localHandled);
    internal void OnBattleForwarded() => Interlocked.Increment(ref _battleForwarded);
    internal void OnOuterForwarded() => Interlocked.Increment(ref _outerForwarded);
    internal void OnUnauthDropped() => Interlocked.Increment(ref _unauthDropped);
    internal void OnUnknownProtoDropped() => Interlocked.Increment(ref _unknownProtoDropped);
    internal void OnCrcMismatch() => Interlocked.Increment(ref _crcMismatchDropped);
    internal void OnSideChannelBound() => Interlocked.Increment(ref _sideChannelsBound);
    internal void OnRateLimited() => Interlocked.Increment(ref _rateLimitedDropped);
    internal void OnReplayDropped() => Interlocked.Increment(ref _replayDropped);
    internal void OnSessionResumed() => Interlocked.Increment(ref _sessionResumes);
    internal void OnSessionRekeyed() => Interlocked.Increment(ref _sessionRekeys);
    internal void OnSequenceFenceClosed() => Interlocked.Increment(ref _sequenceFenceCloses);
    internal void OnLoginQueueAdmitted() => Interlocked.Increment(ref _loginQueueAdmitted);
    internal void OnLoginQueueRejectedFull() => Interlocked.Increment(ref _loginQueueRejectedFull);
    internal void OnLoginQueueCancelled() => Interlocked.Increment(ref _loginQueueCancelled);
    internal void OnExplicitMessageIdReassigned() => Interlocked.Increment(ref _explicitMessageIdReassigned);
}
