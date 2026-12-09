using System.Text.Json.Serialization;
using Pixiu.Transport;

namespace Pixiu.Observability;

/// <summary>
/// 1 秒粒度的时序监控采样数据点，可直接被 ECharts、Grafana 或 Blazor 实时监控大盘消费。
/// </summary>
public sealed class MetricsPoint
{
    /// <summary>
    /// 采样点生成时的 UTC 毫秒时间戳。
    /// </summary>
    public long TimestampUnixMs { get; init; }

    // 连接数与并发度指标

    /// <summary>
    /// 当前活跃客户端连接总数（包含 TCP、UDP、KCP 与 WebSocket）。
    /// </summary>
    public long ActiveConnections { get; init; }

    /// <summary>
    /// 进程启动以来的历史峰值并发连接数。
    /// </summary>
    public long PeakConnections { get; init; }

    /// <summary>
    /// 当前活跃 TCP 连接数。
    /// </summary>
    public long TcpConnections { get; init; }

    /// <summary>
    /// 当前活跃 UDP 连接数。
    /// </summary>
    public long UdpConnections { get; init; }

    /// <summary>
    /// 当前活跃 KCP 连接数。
    /// </summary>
    public long KcpConnections { get; init; }

    /// <summary>
    /// 当前活跃 WebSocket（ws/wss）连接数。
    /// </summary>
    public long WebSocketConnections { get; init; }

    /// <summary>
    /// 当前已完成鉴权并绑定在线角色的会话数量。
    /// </summary>
    public long AuthenticatedRoles { get; init; }

    /// <summary>
    /// 当前正在并行执行的入站协议处理器数量（在途并发度）。
    /// </summary>
    public long InFlightConcurrency { get; init; }

    /// <summary>
    /// 历史峰值在途协议处理器并发度。
    /// </summary>
    public long PeakInFlightConcurrency { get; init; }

    // 每秒吞吐速率指标

    /// <summary>
    /// 当前采样窗口内每秒新接入的连接速率（连接/秒）。
    /// </summary>
    public double AcceptsPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内每秒断开关闭的连接速率（连接/秒）。
    /// </summary>
    public double ClosesPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内每秒接收的数据包速率（入站 QPS）。
    /// </summary>
    public double RxPacketsPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内每秒发送的数据包速率（出站包/秒）。
    /// </summary>
    public double TxPacketsPerSec { get; init; }

    /// <summary>
    /// 进程运行以来的历史峰值入站包速率（包/秒）。
    /// </summary>
    public double PeakRxPacketsPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内的入站带宽速率（字节/秒）。
    /// </summary>
    public double RxBytesPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内的出站带宽速率（字节/秒）。
    /// </summary>
    public double TxBytesPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内 TCP 协议的入站包速率（包/秒）。
    /// </summary>
    public double TcpRxPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内 UDP 协议的入站包速率（包/秒）。
    /// </summary>
    public double UdpRxPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内 KCP 协议的入站包速率（包/秒）。
    /// </summary>
    public double KcpRxPerSec { get; init; }

    /// <summary>
    /// 当前采样窗口内 WebSocket 协议的入站包速率（包/秒）。
    /// </summary>
    public double WebSocketRxPerSec { get; init; }

    // 处理器延迟分布指标（毫秒）

    /// <summary>
    /// 采样周期内数据包处理器的平均延迟（毫秒）。
    /// </summary>
    public double LatencyAvgMs { get; init; }

    /// <summary>
    /// 采样周期内数据包处理器的 P50 中位数延迟（毫秒）。
    /// </summary>
    public double LatencyP50Ms { get; init; }

    /// <summary>
    /// 采样周期内数据包处理器的 P95 延迟（毫秒）。
    /// </summary>
    public double LatencyP95Ms { get; init; }

    /// <summary>
    /// 采样周期内数据包处理器的 P99 尾延迟（毫秒）。
    /// </summary>
    public double LatencyP99Ms { get; init; }

    /// <summary>
    /// 采样周期内数据包处理器的最大单次处理延迟（毫秒）。
    /// </summary>
    public double LatencyMaxMs { get; init; }

    // 进程运行时、GC 与线程池指标

    /// <summary>
    /// 采样周期内当前进程实际消耗的逻辑 CPU 核心数。
    /// </summary>
    public double CpuCoresUsed { get; init; }

    /// <summary>
    /// 采样周期内当前进程占整机总逻辑核心的 CPU 利用率百分比。
    /// </summary>
    public double CpuPercent { get; init; }

    /// <summary>
    /// 当前 .NET 托管堆已分配内存大小（MB）。
    /// </summary>
    public double ManagedHeapMb { get; init; }

    /// <summary>
    /// 当前进程占用的物理常驻工作集内存 RSS（MB）。
    /// </summary>
    public double WorkingSetMb { get; init; }

    /// <summary>
    /// 采样周期内新增的 Gen0 垃圾回收次数。
    /// </summary>
    public int GcGen0Delta { get; init; }

    /// <summary>
    /// 采样周期内新增的 Gen1 垃圾回收次数。
    /// </summary>
    public int GcGen1Delta { get; init; }

    /// <summary>
    /// 采样周期内新增的 Gen2（Full GC）垃圾回收次数。
    /// </summary>
    public int GcGen2Delta { get; init; }

    /// <summary>
    /// 运行时统计的 GC 暂停时间占比（百分比）。
    /// </summary>
    public double GcPausePct { get; init; }

    /// <summary>
    /// 当前 .NET 线程池活动线程总数。
    /// </summary>
    public int ThreadPoolThreads { get; init; }

    /// <summary>
    /// 当前 .NET 线程池队列中待调度工作项数量。
    /// </summary>
    public long ThreadPoolPendingItems { get; init; }

    // 安全防护、背压卸载与出站聚合 v2（MTU 切分 / 优先级丢弃 / 双通道分流 / 自适应 Nagle）指标

    /// <summary>
    /// 累计发生的协议非法错误总数。
    /// </summary>
    public long ProtocolErrorsTotal { get; init; }

    /// <summary>
    /// 累计因 CRC32 校验不匹配或 AEAD 验签失败而丢弃的数据包总数。
    /// </summary>
    public long CrcMismatchDropsTotal { get; init; }

    /// <summary>
    /// 累计因未鉴权访问受保护协议而被拒绝丢弃的数据包总数。
    /// </summary>
    public long UnauthDropsTotal { get; init; }

    /// <summary>
    /// 累计发生的底层发送超时总数。
    /// </summary>
    public long SendTimeoutsTotal { get; init; }

    /// <summary>
    /// 累计因出站队列满载背压触发而丢弃的数据帧总数。
    /// </summary>
    public long OutboundBackpressureDropsTotal { get; init; }

    /// <summary>
    /// 出站分片队列中的最高饱和度百分比，用于提前感知慢客户端拥塞。
    /// </summary>
    public double OutboundMaxShardSaturationPct { get; init; }

    /// <summary>
    /// 采样周期内平均每次合并写 Socket 的线协议批次字节大小。
    /// </summary>
    public double OutboundAvgBatchBytes { get; init; }

    /// <summary>
    /// 采样周期内平均每次合并写 Socket 所聚合的数据帧数。
    /// </summary>
    public double OutboundAvgFramesPerBatch { get; init; }

    /// <summary>
    /// 累计因触及 MTU 或最大批次字节阈值而主动切分发送的次数。
    /// </summary>
    public long OutboundMtuSplitsTotal { get; init; }

    /// <summary>
    /// 累计在背压状态下主动丢弃的 Low 优先级帧总数（例如非关键表现同步包）。
    /// </summary>
    public long OutboundPriorityShedLowTotal { get; init; }

    /// <summary>
    /// 累计在重度背压状态下主动丢弃的 Normal 优先级帧总数。
    /// </summary>
    public long OutboundPriorityShedNormalTotal { get; init; }

    /// <summary>
    /// 累计被卸载分流至不可靠 UDP 侧通道发送的高频帧总数。
    /// </summary>
    public long OutboundDualChannelOffloadedTotal { get; init; }

    /// <summary>
    /// 当前自适应出站合并窗口时长（毫秒）。
    /// </summary>
    public double OutboundCoalesceWindowMs { get; init; }

    /// <summary>
    /// 累计因触发单会话令牌桶限流而丢弃的入站数据包总数。
    /// </summary>
    public long RateLimitedDropsTotal { get; init; }

    /// <summary>
    /// 累计被防重放滑动窗口拦截丢弃的重复或过期数据包总数。
    /// </summary>
    public long ReplayDropsTotal { get; init; }

    /// <summary>
    /// 当前断线后处于闪断重连宽限期内保持上下文的会话数量。
    /// </summary>
    public long ActiveHeldSessions { get; init; }

    /// <summary>
    /// 累计通过宽限期令牌成功无感恢复会话的总次数。
    /// </summary>
    public long SessionResumesTotal { get; init; }

    /// <summary>
    /// 当前在网关边缘登录队列中等待放行进服的玩家数量。
    /// </summary>
    public long LoginQueueLength { get; init; }

    /// <summary>
    /// 累计经由登录排队队列平滑放行进服的玩家总数。
    /// </summary>
    public long LoginQueueAdmittedTotal { get; init; }

    /// <summary>
    /// 累计因登录队列满载而被拒绝的登录请求总数。
    /// </summary>
    public long LoginQueueRejectedTotal { get; init; }
}

/// <summary>
/// 节点级完整实时监控快照，汇总节点身份信息、健康状态、最新秒级点以及累计计数器。
/// </summary>
public sealed class NodeMetricsSnapshot
{
    /// <summary>
    /// 当前节点唯一 ID。
    /// </summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>
    /// 节点角色类型名称（例如 Gateway、Battle、OuterSilo）。
    /// </summary>
    public string NodeType { get; init; } = "Gateway";

    /// <summary>
    /// 节点当前健康状态（<see langword="true"/> 表示健康，<see langword="false"/> 表示排空或异常）。
    /// </summary>
    public bool Healthy { get; init; } = true;

    /// <summary>
    /// 节点自采样器初始化以来已持续运行的秒数。
    /// </summary>
    public double UptimeSeconds { get; init; }

    /// <summary>
    /// 宿主机的逻辑 CPU 核心总数。
    /// </summary>
    public int ProcessorCount { get; init; }

    /// <summary>
    /// 最近一次采样生成的秒级时序数据点。
    /// </summary>
    public MetricsPoint Latest { get; init; } = new();

    /// <summary>
    /// 累计接受的客户端连接总数。
    /// </summary>
    public long TotalAcceptedConnections { get; init; }

    /// <summary>
    /// 累计关闭的客户端连接总数。
    /// </summary>
    public long TotalClosedConnections { get; init; }

    /// <summary>
    /// 累计接收的入站数据包总数。
    /// </summary>
    public long TotalPacketsReceived { get; init; }

    /// <summary>
    /// 累计发送的出站数据包总数。
    /// </summary>
    public long TotalPacketsSent { get; init; }

    /// <summary>
    /// 累计接收的入站总字节数。
    /// </summary>
    public long TotalBytesReceived { get; init; }

    /// <summary>
    /// 累计发送的出站总字节数。
    /// </summary>
    public long TotalBytesSent { get; init; }

    /// <summary>
    /// 网关本地直接处理完成的协议包累计总数。
    /// </summary>
    public long LocalHandledTotal { get; init; }

    /// <summary>
    /// 转发至战斗服实时平面的协议包累计总数。
    /// </summary>
    public long BattleForwardedTotal { get; init; }

    /// <summary>
    /// 转发至外围业务平面的协议包累计总数。
    /// </summary>
    public long OuterForwardedTotal { get; init; }

    /// <summary>
    /// 可选的业务自定义扩展指标字典（由外部业务回调注入）。
    /// </summary>
    public Dictionary<string, double>? ExtraMetrics { get; init; }
}

/// <summary>
/// 历史监控时序查询接口的 JSON 响应模型。
/// </summary>
public sealed class MetricsHistoryResponse
{
    /// <summary>
    /// 所属节点唯一 ID。
    /// </summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>
    /// 返回的采样点数量。
    /// </summary>
    public int Count { get; init; }

    /// <summary>
    /// 按时间正序排列的时序监控数据点列表。
    /// </summary>
    public List<MetricsPoint> Points { get; init; } = [];
}

/// <summary>
/// HTTP 健康探针（<c>/health</c>）的标准 JSON 响应模型。
/// </summary>
public sealed class HealthResponse
{
    /// <summary>
    /// 健康状态文本（通常为 <c>"healthy"</c> 或 <c>"draining"</c>）。
    /// </summary>
    public string Status { get; init; } = "healthy";

    /// <summary>
    /// 当前节点唯一 ID。
    /// </summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>
    /// 节点累计运行时长（秒）。
    /// </summary>
    public double UptimeSeconds { get; init; }
}

/// <summary>
/// 可选的网关/应用层扩展遥测计数器适配器结构体，由宿主按采样周期馈送给 <see cref="NetworkMetricsSampler"/>。
/// </summary>
/// <param name="AuthenticatedRoles">当前已完成鉴权的在线角色总数。</param>
/// <param name="LocalHandled">网关本地处理的协议包累计数。</param>
/// <param name="BattleForwarded">转发至战斗服的协议包累计数。</param>
/// <param name="OuterForwarded">转发至外围业务服的协议包累计数。</param>
/// <param name="UnauthDropped">未鉴权被拦截丢弃的协议包累计数。</param>
/// <param name="CrcMismatchDropped">CRC32 或 AEAD 校验失败被丢弃的包累计数。</param>
/// <param name="OutboundBackpressureDrops">出站背压丢弃的帧累计数。</param>
/// <param name="OutboundMaxShardSaturationPct">出站发送分片队列的最大饱和度百分比。</param>
/// <param name="OutboundSocketBatches">出站合并发送执行的总 Socket 写入批次数。</param>
/// <param name="OutboundDispatchedFrames">出站合并发送累计派发的数据帧总数。</param>
/// <param name="OutboundBatchWireBytes">出站合并发送累计写入的线协议总字节数。</param>
/// <param name="OutboundMtuSplits">触发 MTU 切分发送的累计次数。</param>
/// <param name="OutboundPriorityShedLow">背压丢弃的 Low 优先级帧累计数。</param>
/// <param name="OutboundPriorityShedNormal">背压丢弃的 Normal 优先级帧累计数。</param>
/// <param name="OutboundDualChannelOffloaded">通过不可靠 UDP 侧通道分流发送的帧累计数。</param>
/// <param name="OutboundCoalesceWindowMs">当前自适应合并窗口时长（毫秒）。</param>
/// <param name="RateLimitedDropped">因速率限制被丢弃的入站包累计数。</param>
/// <param name="ReplayDropped">因防重放窗口拦截而丢弃的包累计数。</param>
/// <param name="ActiveHeldSessions">当前处于闪断宽限期保持状态的会话数。</param>
/// <param name="SessionResumes">累计成功闪断重连恢复的会话总数。</param>
/// <param name="LoginQueueLength">当前在登录排队队列中等待的玩家人数。</param>
/// <param name="LoginQueueAdmitted">累计经由登录排队队列平滑放行进服的人数。</param>
/// <param name="LoginQueueRejected">累计因登录排队队列已满而被拒绝的人数。</param>
public readonly record struct ExtraGatewayCounters(
    long AuthenticatedRoles,
    long LocalHandled,
    long BattleForwarded,
    long OuterForwarded,
    long UnauthDropped,
    long CrcMismatchDropped,
    long OutboundBackpressureDrops,
    double OutboundMaxShardSaturationPct,
    long OutboundSocketBatches = 0,
    long OutboundDispatchedFrames = 0,
    long OutboundBatchWireBytes = 0,
    long OutboundMtuSplits = 0,
    long OutboundPriorityShedLow = 0,
    long OutboundPriorityShedNormal = 0,
    long OutboundDualChannelOffloaded = 0,
    double OutboundCoalesceWindowMs = 0,
    long RateLimitedDropped = 0,
    long ReplayDropped = 0,
    long ActiveHeldSessions = 0,
    long SessionResumes = 0,
    long LoginQueueLength = 0,
    long LoginQueueAdmitted = 0,
    long LoginQueueRejected = 0);

/// <summary>
/// 100% NativeAOT 兼容、零反射的 <c>System.Text.Json</c> 源生成序列化上下文，覆盖全部可观测性响应模型。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MetricsPoint))]
[JsonSerializable(typeof(NodeMetricsSnapshot))]
[JsonSerializable(typeof(MetricsHistoryResponse))]
[JsonSerializable(typeof(HealthResponse))]
public sealed partial class ObservabilityJsonContext : JsonSerializerContext;
