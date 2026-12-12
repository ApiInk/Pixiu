using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Pixiu.Transport;

/// <summary>
/// 传输服务端全局配置选项，用于控制监听端点、连接上限、背压阈值、超时策略及缓冲区大小。
/// </summary>
public sealed class TransportServerOptions
{
    /// <summary>
    /// 获取要启动的监听端点配置列表（可同时混合监听 TCP、UDP 与 KCP 端口）。
    /// </summary>
    public List<ListenEndpointOptions> Listeners { get; } = [];

    /// <summary>
    /// 获取或设置服务端允许的最大并发连接数，默认 20,000。超出上限的新连接将被直接拒绝。
    /// </summary>
    public int MaxConnections { get; set; } = 20_000;

    /// <summary>
    /// 获取或设置单个业务数据包允许的最大字节长度，默认 1 MB。
    /// </summary>
    public int MaxPackageLength { get; set; } = 1024 * 1024;

    /// <summary>
    /// 获取或设置 TCP 套接字接收缓冲区及管道最小内存段参考大小（字节），默认 64 KB。
    /// </summary>
    public int ReceiveBufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// 获取或设置 TCP 套接字发送缓冲区大小（字节），默认 64 KB。
    /// </summary>
    public int SendBufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// 获取或设置输入 <see cref="System.IO.Pipelines.Pipe"/> 触发背压暂停写入的未读字节阈值，默认 256 KB。
    /// </summary>
    public int PipePauseWriterThreshold { get; set; } = 256 * 1024;

    /// <summary>
    /// 获取或设置输入 <see cref="System.IO.Pipelines.Pipe"/> 恢复写入的未读字节阈值，默认 128 KB。
    /// </summary>
    public int PipeResumeWriterThreshold { get; set; } = 128 * 1024;

    /// <summary>
    /// 获取或设置连接空闲超时时间（秒），默认 60 秒；设置为小于等于 0 时禁用空闲清理。
    /// </summary>
    public int IdleTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// 获取或设置后台空闲连接扫描任务的巡检周期（秒），默认 10 秒。
    /// </summary>
    public int IdleSweepIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// 获取或设置单次发送操作（含等待发送锁与底层写入）的超时时间（毫秒），默认 5,000 毫秒；超时将关闭慢连接。
    /// </summary>
    public int SendTimeoutMs { get; set; } = 5_000;
}

/// <summary>
/// 单个监听端点的网络绑定与协议参数配置。
/// </summary>
public sealed class ListenEndpointOptions
{
    /// <summary>
    /// 获取或设置绑定的 IP 地址字符串（支持 <c>"0.0.0.0"</c>、<c>"Any"</c>、<c>"::"</c>、<c>"IPv6Any"</c>、<c>"localhost"</c>、<c>"Loopback"</c> 或具体 IP），默认 <c>"0.0.0.0"</c>。
    /// </summary>
    public string Ip { get; set; } = "0.0.0.0";

    /// <summary>
    /// 获取或设置监听端口号；为 0 时由操作系统自动分配可用临时端口。
    /// </summary>
    public int Port { get; set; }

    /// <summary>
    /// 获取或设置该监听端点使用的传输协议，默认 <see cref="TransportProtocol.Tcp"/>。
    /// </summary>
    public TransportProtocol Protocol { get; set; } = TransportProtocol.Tcp;

    /// <summary>
    /// 获取或设置 TCP 监听套接字的挂起连接队列最大长度（Backlog），默认 5000。
    /// </summary>
    public int Backlog { get; set; } = 5000;

    /// <summary>
    /// 获取或设置 TCP 连接是否启用 <c>TCP_NODELAY</c> 以禁用 Nagle 算法、降低小包延迟，默认 <see langword="true"/>。
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    /// 获取或设置 UDP/KCP 底层套接字的内核接收缓冲区大小（字节），默认 4 MB，以吸收突发流量并降低内核丢包率。
    /// </summary>
    public int UdpReceiveBufferSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// 获取或设置 UDP/KCP 底层套接字的内核发送缓冲区大小（字节），默认 4 MB。
    /// </summary>
    public int UdpSendBufferSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// 获取或设置 UDP/KCP 单次接收缓冲区的最大数据报尺寸（字节），默认 4096。
    /// </summary>
    public int MaxDatagramSize { get; set; } = 4096;

    /// <summary>
    /// 获取或设置当 <see cref="Protocol"/> 为 <see cref="TransportProtocol.Kcp"/> 时的详细 KCP 协议调优参数。
    /// </summary>
    public KcpTransportOptions Kcp { get; set; } = new();

    /// <summary>
    /// 获取或设置当 <see cref="Protocol"/> 为 <see cref="TransportProtocol.WebSocket"/> 时的 WebSocket 握手与 TLS 配置参数。
    /// </summary>
    public WebSocketTransportOptions WebSocket { get; set; } = new();

    /// <summary>
    /// 将当前配置的 <see cref="Ip"/> 与 <see cref="Port"/> 解析为标准 <see cref="IPEndPoint"/> 实例。
    /// </summary>
    /// <returns>对应的 IP 终结点对象。</returns>
    public IPEndPoint ToEndPoint()
    {
        var ipAddress = Ip switch
        {
            "Any" or "0.0.0.0" or "" => IPAddress.Any,
            "IPv6Any" or "::" => IPAddress.IPv6Any,
            "Loopback" or "localhost" => IPAddress.Loopback,
            _ => IPAddress.Parse(Ip),
        };
        return new IPEndPoint(ipAddress, Port);
    }
}

/// <summary>
/// KCP 可靠传输协议的精细化调优选项。
/// </summary>
/// <remarks>
/// 默认配置面向低延迟实时游戏场景（极速模式：<c>NoDelay=true</c>、<c>IntervalMs=10</c>、<c>FastResend=2</c>、关闭拥塞控制、流模式），
/// 并内置分片时钟调度器与共享分段池以控制大规模并发连接下的内存与 CPU 开销。
/// </remarks>
public sealed class KcpTransportOptions
{
    /// <summary>
    /// 获取或设置 KCP 最大传输单元 MTU（字节），默认 1400。
    /// 建议不超过 1400 字节以避免公网以太网/PPPoE 路径上的 IP 层分片；有效 MSS 为 <c>Mtu - 24</c>。
    /// </summary>
    public uint Mtu { get; set; } = 1400;

    /// <summary>
    /// 获取或设置 KCP 发送窗口大小（单位：分段数），默认 256。
    /// </summary>
    public uint SendWindow { get; set; } = 256;

    /// <summary>
    /// 获取或设置 KCP 接收窗口大小（单位：分段数），默认 256，必须大于最大单消息分片数。
    /// </summary>
    public uint ReceiveWindow { get; set; } = 256;

    /// <summary>
    /// 获取或设置是否启用低延迟快速模式（nodelay），默认 <see langword="true"/>。
    /// 启用后 RTO 退避采用 1.5 倍而非标准 TCP 的 2 倍，重传恢复更迅速。
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    /// 获取或设置 nodelay 等级（通常 0 表示关闭，1 表示常规快速模式，2 表示更激进的快速模式），默认 1。
    /// </summary>
    public int NoDelayLevel { get; set; } = 1;

    /// <summary>
    /// 获取或设置 KCP 内部刷新时钟周期（毫秒），有效范围 10~5000ms，默认 10ms。
    /// </summary>
    public int IntervalMs { get; set; } = 10;

    /// <summary>
    /// 获取或设置快速重传触发阈值（跨越多少个 ACK 后立即触发快速重传，0 表示关闭），默认 2。
    /// </summary>
    public int FastResend { get; set; } = 2;

    /// <summary>
    /// 获取或设置是否关闭流控与拥塞控制（nc=1），默认 <see langword="true"/>。
    /// 关闭拥塞控制后仅受发送/接收窗口限制，适合强实时游戏同步场景。
    /// </summary>
    public bool NoCongestionControl { get; set; } = true;

    /// <summary>
    /// 获取或设置是否启用字节流模式（类似 TCP 将小包合并至同一分段发送，无消息边界限制），默认 <see langword="true"/>。
    /// 若设为 <see langword="false"/> 则为消息模式，单条消息最大长度受限于接收窗口和 MSS。
    /// </summary>
    public bool StreamMode { get; set; } = true;

    /// <summary>
    /// 获取或设置死链判定阈值（同一分段连续重传达到此次数后标记连接断链），默认 40。
    /// </summary>
    public int DeadLink { get; set; } = 40;

    /// <summary>
    /// 获取或设置最小重传超时时间 RTO（毫秒），默认 30ms。
    /// </summary>
    public int MinRto { get; set; } = 30;

    /// <summary>
    /// 获取或设置 KCP 后台驱动时钟的分片工作线程数，默认为 CPU 核心数的一半（钳制在 1~8 之间）。
    /// </summary>
    public int TickShards { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>
    /// 获取或设置所有 KCP 连接共享的分段对象池最大保留容量，默认 16,384，用于消除高频收发下的 GC 分配。
    /// </summary>
    public int SharedSegmentPoolMax { get; set; } = 16_384;

    /// <summary>
    /// 获取或设置是否允许 KCP 会话在 NAT 重绑定（如移动网络 4G/Wi-Fi 切换）时自动迁移远端地址。
    /// </summary>
    /// <remarks>
    /// 为 <see langword="true"/> 时，服务端仅依据会话编号 <c>Conv</c> 路由连接，并在收到新地址数据报时原子更新对端 <see cref="SocketAddress"/>；
    /// 为 <see langword="false"/>（默认）时，严格按 <c>(远端端点, Conv)</c> 组合路由以防止会话劫持。
    /// </remarks>
    public bool AllowNatMigration { get; set; }

    /// <summary>
    /// 获取或设置单条 KCP 连接允许堆积的最大未确认发送分段数（发送队列 + 在途窗口），防零窗口慢连接/恶意对端撑爆网关内存。
    /// </summary>
    /// <remarks>
    /// 默认 0 表示自动：取 <c>max(4096, SendWindow × 16)</c>，随发送窗口线性扩展（默认 <see cref="SendWindow"/>=256 时为 4096）。
    /// 每次写入前会按 <c>ceil(len / MSS)</c> 预估本次将新增的分段数并与上限比较，超限时以 <see cref="CloseReason.BackpressureExceeded"/> 关闭连接且不计为发送成功。
    /// </remarks>
    public int MaxPendingSendSegments { get; set; }

    /// <summary>
    /// 获取或设置单条 KCP 连接允许堆积的最大未确认发送载荷字节数（不含 24 字节包头）。
    /// </summary>
    /// <remarks>
    /// 默认 0 表示自动：取「生效的 <see cref="MaxPendingSendSegments"/> × MSS」（即不比分段上限更严格）；
    /// 生产环境可按单连接内存预算显式收紧（例如 1~2 MB），超限时以 <see cref="CloseReason.BackpressureExceeded"/> 关闭连接且不计为发送成功。
    /// </remarks>
    public long MaxPendingSendBytes { get; set; }

    /// <summary>
    /// 计算生效的单连接最大未确认发送分段数上限。
    /// </summary>
    internal int ResolveMaxPendingSendSegments()
    {
        if (MaxPendingSendSegments > 0)
        {
            return MaxPendingSendSegments;
        }

        var scaled = (long)SendWindow * 16L;
        return (int)Math.Clamp(scaled, global::Pixiu.Transport.Kcp.KcpPipeConnection.DefaultMaxPendingSendPackets, int.MaxValue);
    }

    /// <summary>
    /// 计算生效的单连接最大未确认发送载荷字节数上限。
    /// </summary>
    /// <param name="mss">KCP 单分段最大有效载荷字节数。</param>
    internal long ResolveMaxPendingSendBytes(int mss)
    {
        if (MaxPendingSendBytes > 0)
        {
            return MaxPendingSendBytes;
        }

        return (long)ResolveMaxPendingSendSegments() * Math.Max(1, mss);
    }
}

/// <summary>
/// RFC 6455 WebSocket 监听器专属配置（支持明文 <c>ws://</c> 与基于 TLS 1.2/1.3 的 <c>wss://</c>）。
/// </summary>
public sealed class WebSocketTransportOptions
{
    /// <summary>
    /// 允许接入的 HTTP 升级路径（如 <c>"/ws"</c>）；为空或 <c>"*"</c> 时接受任意路径。
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// 可选的 WebSocket 子协议名称（若非空且客户端在 <c>Sec-WebSocket-Protocol</c> 中请求则原样回显）。
    /// </summary>
    public string SubProtocol { get; set; } = string.Empty;

    /// <summary>
    /// HTTP 升级握手报文允许的最大字节数（默认 8 KB），防止恶意超大头部耗尽内存。
    /// </summary>
    public int MaxHandshakeBytes { get; set; } = 8 * 1024;

    /// <summary>
    /// HTTP 升级握手超时时间（毫秒，默认 5000ms），防止慢速连接（Slowloris）占用套接字。
    /// </summary>
    public int HandshakeTimeoutMs { get; set; } = 5_000;

    /// <summary>
    /// 可选的 X.509 服务端证书；配置后自动启用 TLS 加密升级（<c>wss://</c>），为 <see langword="null"/> 时使用明文 <c>ws://</c>。
    /// </summary>
    public X509Certificate2? Certificate { get; set; }
}

/// <summary>
/// 无锁、缓存行填充的原子传输层指标聚合器，提供按协议（TCP/UDP/KCP）细分的吞吐统计、
/// 在途业务处理并发度跟踪以及零分配延迟直方图。
/// </summary>
/// <remarks>
/// 所有读写方法均采用 <see cref="Interlocked"/> 与 <see cref="Volatile"/> 原子原语实现，完全线程安全且避免跨核缓存行伪共享（False Sharing）。
/// </remarks>
public sealed class TransportMetrics
{
    private readonly ProtocolCounters[] _perProtocol =
    [
        new ProtocolCounters(), // TCP 协议（索引 0）
        new ProtocolCounters(), // UDP 协议（索引 1）
        new ProtocolCounters(), // KCP 协议（索引 2）
        new ProtocolCounters(), // WebSocket 协议（索引 3）
    ];

    private PaddedCounter _activeConnections;
    private PaddedCounter _peakConnections;
    private PaddedCounter _totalAccepted;
    private PaddedCounter _totalClosed;
    private PaddedCounter _inFlightHandlers;
    private PaddedCounter _peakInFlightHandlers;
    private PaddedCounter _totalPacketsReceived;
    private PaddedCounter _totalPacketsSent;
    private PaddedCounter _totalBytesReceived;
    private PaddedCounter _totalBytesSent;
    private PaddedCounter _totalProtocolErrors;
    private PaddedCounter _totalSendTimeouts;
    private PaddedCounter _totalDroppedDatagrams;

    /// <summary>
    /// 获取业务数据包处理回调的执行耗时无锁直方图（微秒级分桶，用于计算 P50/P95/P99 延迟）。
    /// </summary>
    public LockFreeLatencyHistogram HandlerLatency { get; } = new();

    /// <summary>
    /// 获取当前所有协议合计的活跃连接数。
    /// </summary>
    public long ActiveConnections => Volatile.Read(ref _activeConnections.Value);

    /// <summary>
    /// 获取自进程启动以来记录到的历史峰值并发连接数。
    /// </summary>
    public long PeakConnections => Volatile.Read(ref _peakConnections.Value);

    /// <summary>
    /// 获取累计接收并建立的总连接数。
    /// </summary>
    public long TotalAccepted => Volatile.Read(ref _totalAccepted.Value);

    /// <summary>
    /// 获取累计已关闭的总连接数。
    /// </summary>
    public long TotalClosed => Volatile.Read(ref _totalClosed.Value);

    /// <summary>
    /// 获取当前正在执行中的业务数据包处理回调数量。
    /// </summary>
    public long InFlightHandlers => Volatile.Read(ref _inFlightHandlers.Value);

    /// <summary>
    /// 获取历史峰值同时在途的业务数据包处理回调数量。
    /// </summary>
    public long PeakInFlightHandlers => Volatile.Read(ref _peakInFlightHandlers.Value);

    /// <summary>
    /// 获取累计接收并成功解码的数据包总数。
    /// </summary>
    public long TotalPacketsReceived => Volatile.Read(ref _totalPacketsReceived.Value);

    /// <summary>
    /// 获取累计成功发送的数据包总数。
    /// </summary>
    public long TotalPacketsSent => Volatile.Read(ref _totalPacketsSent.Value);

    /// <summary>
    /// 获取累计接收的原始字节总数。
    /// </summary>
    public long TotalBytesReceived => Volatile.Read(ref _totalBytesReceived.Value);

    /// <summary>
    /// 获取累计发送的原始字节总数。
    /// </summary>
    public long TotalBytesSent => Volatile.Read(ref _totalBytesSent.Value);

    /// <summary>
    /// 获取累计检测到的协议违规错误次数。
    /// </summary>
    public long TotalProtocolErrors => Volatile.Read(ref _totalProtocolErrors.Value);

    /// <summary>
    /// 获取累计发生的发送超时次数。
    /// </summary>
    public long TotalSendTimeouts => Volatile.Read(ref _totalSendTimeouts.Value);

    /// <summary>
    /// 获取因连接上限或背压满载而丢弃的 UDP/KCP 数据报总数。
    /// </summary>
    public long TotalDroppedDatagrams => Volatile.Read(ref _totalDroppedDatagrams.Value);

    /// <summary>
    /// 获取指定传输协议的独立计数器集合。
    /// </summary>
    /// <param name="protocol">目标传输协议类型。</param>
    /// <returns>该协议对应的缓存行填充计数器实例。</returns>
    public ProtocolCounters GetProtocolCounters(TransportProtocol protocol) => _perProtocol[(int)protocol];

    internal void OnConnectionAccepted(TransportProtocol protocol)
    {
        var active = Interlocked.Increment(ref _activeConnections.Value);
        Interlocked.Increment(ref _totalAccepted.Value);
        UpdateMax(ref _peakConnections.Value, active);
        _perProtocol[(int)protocol].OnAccepted();
    }

    internal void OnConnectionClosed(TransportProtocol protocol)
    {
        Interlocked.Decrement(ref _activeConnections.Value);
        Interlocked.Increment(ref _totalClosed.Value);
        _perProtocol[(int)protocol].OnClosed();
    }

    internal void OnHandlerStart()
    {
        var cur = Interlocked.Increment(ref _inFlightHandlers.Value);
        UpdateMax(ref _peakInFlightHandlers.Value, cur);
    }

    internal void OnHandlerEnd(long elapsedTicks)
    {
        Interlocked.Decrement(ref _inFlightHandlers.Value);
        HandlerLatency.RecordTicks(elapsedTicks);
    }

    internal void OnPacketReceived(TransportProtocol protocol)
    {
        Interlocked.Increment(ref _totalPacketsReceived.Value);
        _perProtocol[(int)protocol].OnPacketReceived();
    }

    internal void OnPacketSent(TransportProtocol protocol)
    {
        Interlocked.Increment(ref _totalPacketsSent.Value);
        _perProtocol[(int)protocol].OnPacketSent();
    }

    internal void AddBytesReceived(TransportProtocol protocol, long bytes)
    {
        Interlocked.Add(ref _totalBytesReceived.Value, bytes);
        _perProtocol[(int)protocol].AddBytesReceived(bytes);
    }

    internal void AddBytesSent(TransportProtocol protocol, long bytes)
    {
        Interlocked.Add(ref _totalBytesSent.Value, bytes);
        _perProtocol[(int)protocol].AddBytesSent(bytes);
    }

    internal void OnProtocolError() => Interlocked.Increment(ref _totalProtocolErrors.Value);
    internal void OnSendTimeout() => Interlocked.Increment(ref _totalSendTimeouts.Value);
    internal void OnDroppedDatagram() => Interlocked.Increment(ref _totalDroppedDatagrams.Value);

    private static void UpdateMax(ref long target, long candidate)
    {
        var cur = Volatile.Read(ref target);
        while (candidate > cur)
        {
            var prev = Interlocked.CompareExchange(ref target, candidate, cur);
            if (prev == cur) break;
            cur = prev;
        }
    }

    /// <summary>
    /// 采集当前时刻所有全局指标与各协议细分指标的不可变快照。
    /// </summary>
    /// <returns>包含当前指标瞬时值的 <see cref="TransportMetricsSnapshot"/> 值类型快照。</returns>
    public TransportMetricsSnapshot Snapshot() => new(
        ActiveConnections,
        PeakConnections,
        TotalAccepted,
        TotalClosed,
        InFlightHandlers,
        PeakInFlightHandlers,
        TotalPacketsReceived,
        TotalPacketsSent,
        TotalBytesReceived,
        TotalBytesSent,
        TotalProtocolErrors,
        TotalSendTimeouts,
        TotalDroppedDatagrams,
        _perProtocol[0].Snapshot(TransportProtocol.Tcp),
        _perProtocol[1].Snapshot(TransportProtocol.Udp),
        _perProtocol[2].Snapshot(TransportProtocol.Kcp),
        _perProtocol[3].Snapshot(TransportProtocol.WebSocket));
}

/// <summary>
/// 传输层全局与各协议细分监控指标的只读快照。
/// </summary>
/// <param name="ActiveConnections">当前活跃连接总数。</param>
/// <param name="PeakConnections">历史峰值并发连接数。</param>
/// <param name="TotalAccepted">累计接受的连接总数。</param>
/// <param name="TotalClosed">累计关闭的连接总数。</param>
/// <param name="InFlightHandlers">当前正在处理的业务回调数。</param>
/// <param name="PeakInFlightHandlers">历史峰值在途业务回调数。</param>
/// <param name="TotalPacketsReceived">累计接收的数据包总数。</param>
/// <param name="TotalPacketsSent">累计发送的数据包总数。</param>
/// <param name="TotalBytesReceived">累计接收字节总数。</param>
/// <param name="TotalBytesSent">累计发送字节总数。</param>
/// <param name="TotalProtocolErrors">累计协议错误次数。</param>
/// <param name="TotalSendTimeouts">累计发送超时次数。</param>
/// <param name="TotalDroppedDatagrams">累计丢弃的数据报总数。</param>
/// <param name="Tcp">TCP 协议的细分指标快照。</param>
/// <param name="Udp">UDP 协议的细分指标快照。</param>
/// <param name="Kcp">KCP 协议的细分指标快照。</param>
/// <param name="WebSocket">WebSocket 协议的细分指标快照。</param>
public readonly record struct TransportMetricsSnapshot(
    long ActiveConnections,
    long PeakConnections,
    long TotalAccepted,
    long TotalClosed,
    long InFlightHandlers,
    long PeakInFlightHandlers,
    long TotalPacketsReceived,
    long TotalPacketsSent,
    long TotalBytesReceived,
    long TotalBytesSent,
    long TotalProtocolErrors,
    long TotalSendTimeouts,
    long TotalDroppedDatagrams,
    ProtocolCountersSnapshot Tcp,
    ProtocolCountersSnapshot Udp,
    ProtocolCountersSnapshot Kcp,
    ProtocolCountersSnapshot WebSocket);
