using System.Net;

namespace Pixiu.Config;

/// <summary>
/// 服务端进程节点角色枚举，用于集群目录注册、统一配置校验、监控打标与运维巡检。
/// </summary>
public enum PixiuNodeRole : byte
{
    /// <summary>NativeAOT 多协议边缘游戏网关节点。</summary>
    Gateway = 0,

    /// <summary>NativeAOT 独立实时战斗与 ECS 仿真节点。</summary>
    Battle = 1,

    /// <summary>Orleans 10 外围有状态业务集群 Silo 节点。</summary>
    Outer = 2,

    /// <summary>其他自定义扩展进程节点（如管理后台、匹配中心、数据中转服务）。</summary>
    Custom = 3,
}

/// <summary>
/// 服务端节点部署与运行配置统一基座接口（100% 业务无关、NativeAOT 零反射）。
/// </summary>
/// <remarks>
/// 与负责游戏数值/策划表热更新的 <see cref="ConfigSnapshotStore{TSnapshot}"/> 严格区分：
/// 本接口专注描述基础设施层的节点身份、监听端口、上游端点、队列/安全阈值等部署与运行配置，
/// 便于集群注册、日志打标、启动前置自检（Fail-Fast）及接入统一配置中心。
/// </remarks>
public interface IPixiuNodeConfig
{
    /// <summary>当前节点的全局唯一标识（例如 <c>"gw-1"</c>、<c>"battle-s1-01"</c>、<c>"outer-1"</c>）。</summary>
    string NodeId { get; }

    /// <summary>逻辑大区/服号标识（例如 1 区、1001 服；跨服共享节点可为 0）。</summary>
    int ZoneId { get; }

    /// <summary>运行环境标签（例如 <c>"dev"</c>、<c>"staging"</c>、<c>"prod"</c>）。</summary>
    string Environment { get; }

    /// <summary>当前配置所属的服务端节点角色。</summary>
    PixiuNodeRole Role { get; }

    /// <summary>
    /// 执行启动前置合法性自检（包括端口范围、同进程端口冲突、IP 合法性与关键阈值校验），
    /// 返回所有发现的错误列表；返回空集合表示配置完全合法。
    /// </summary>
    IReadOnlyList<string> Validate();

    /// <summary>
    /// 若 <see cref="Validate"/> 返回任意错误，立即抛出 <see cref="PixiuConfigValidationException"/> 阻断带病启动。
    /// </summary>
    void EnsureValid()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            throw new PixiuConfigValidationException(NodeId, Role, errors);
        }
    }
}

/// <summary>
/// 当节点部署或运行配置未通过启动前置自检（Fail-Fast）时抛出的配置校验异常。
/// </summary>
public sealed class PixiuConfigValidationException : InvalidOperationException
{
    /// <summary>校验失败的节点标识。</summary>
    public string NodeId { get; }

    /// <summary>校验失败的节点角色。</summary>
    public PixiuNodeRole Role { get; }

    /// <summary>全部校验错误明细列表。</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>构造包含全部配置错误明细的校验异常。</summary>
    public PixiuConfigValidationException(string nodeId, PixiuNodeRole role, IReadOnlyList<string> errors)
        : base($"[{role}:{nodeId}] 节点配置校验失败（共 {errors.Count} 项错误）：{string.Join("；", errors)}")
    {
        NodeId = nodeId;
        Role = role;
        Errors = errors;
    }
}

/// <summary>
/// 通用的上游或目标网络端点配置（用于描述网关连接的战斗节点、外围集群入口等）。
/// </summary>
public sealed class PixiuEndpointConfig
{
    /// <summary>目标节点逻辑名称（例如 <c>"battle-1"</c>、<c>"outer-1"</c>）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>目标主机 IP 地址（例如 <c>"127.0.0.1"</c> 或内网 IP）。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>目标监听端口号（1..65535）。</summary>
    public int Port { get; set; }

    /// <summary>是否启用该端点（默认 <see langword="true"/>）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>转换为 <see cref="IPEndPoint"/> 实例。</summary>
    public IPEndPoint ToIPEndPoint() => new(ParseIp(Host), Port);

    internal static IPAddress ParseIp(string ip) =>
        string.IsNullOrWhiteSpace(ip) || ip is "0.0.0.0" or "Any" or "*"
            ? IPAddress.Any
            : IPAddress.Parse(ip);
}

/// <summary>
/// NativeAOT 多协议游戏网关标准部署与运行配置模型（支持 JSON / 环境变量 / CLI / 外部配置中心分层覆盖与动态热更）。
/// </summary>
public sealed class PixiuGatewayNodeConfig : IPixiuNodeConfig
{
    /// <inheritdoc />
    public string NodeId { get; set; } = "gw-1";

    /// <inheritdoc />
    public int ZoneId { get; set; } = 1;

    /// <inheritdoc />
    public string Environment { get; set; } = "dev";

    /// <inheritdoc />
    public PixiuNodeRole Role => PixiuNodeRole.Gateway;

    // ── 静态监听端点配置（变更需重启网关生效）──────────────────────────────
    /// <summary>游戏协议统一绑定监听 IP（默认 <c>"0.0.0.0"</c>）。</summary>
    public string BindIp { get; set; } = "0.0.0.0";

    /// <summary>TCP 主通道监听端口（默认 20481；设为 0 表示关闭 TCP 监听）。</summary>
    public int TcpPort { get; set; } = 20481;

    /// <summary>UDP 通道监听端口（默认 20482；设为 0 表示关闭 UDP 监听）。</summary>
    public int UdpPort { get; set; } = 20482;

    /// <summary>KCP 弱网可靠通道监听端口（默认 20483；设为 0 表示关闭 KCP 监听）。</summary>
    public int KcpPort { get; set; } = 20483;

    /// <summary>WebSocket / WSS 通道监听端口（默认 20484；设为 0 表示关闭 WebSocket 监听）。</summary>
    public int WebSocketPort { get; set; } = 20484;

    /// <summary>WebSocket 握手路径（默认 <c>"/ws"</c>）。</summary>
    public string WebSocketPath { get; set; } = "/ws";

    /// <summary>可选的 WSS TLS PFX/PKCS#12 证书文件路径（留空则运行明文 <c>ws://</c>）。</summary>
    public string WebSocketTlsCertPath { get; set; } = string.Empty;

    /// <summary>可选的 WSS TLS 证书密码。</summary>
    public string WebSocketTlsCertPassword { get; set; } = string.Empty;

    /// <summary>TCP / WebSocket 监听器内核连接队列 Backlog（默认 8192）。</summary>
    public int TcpBacklog { get; set; } = 8192;

    // ── 内嵌监控与健康检查端点配置 ──────────────────────────────────────────
    /// <summary>内嵌 HTTP 监控与健康检查监听 IP（默认 <c>"127.0.0.1"</c>，与 <c>GatewayOptions</c> 安全默认保持一致；暴露公网/非环回网卡时必须配置 <see cref="MonitoringHttpBearerToken"/>）。</summary>
    public string MonitoringHttpIp { get; set; } = "127.0.0.1";

    /// <summary>内嵌 HTTP 监控与健康检查端口（默认 <c>-1</c> 表示禁用监控 HTTP 服务；<c>0</c> 表示启用并由系统分配临时端口；按需显式配置如 15000 开启）。</summary>
    public int MonitoringHttpPort { get; set; } = -1;

    /// <summary>监控与运维 HTTP 控制面可选 Bearer Token（非环回地址开启监控端口时必填）。</summary>
    public string MonitoringHttpBearerToken { get; set; } = string.Empty;

    /// <summary>监控采样周期（毫秒，默认 1000ms）。</summary>
    public int MetricsSampleIntervalMs { get; set; } = 1000;

    /// <summary>监控内存环形历史保留秒数（默认 300 秒）。</summary>
    public int MetricsHistorySeconds { get; set; } = 300;

    // ── 传输层与分片下行调度配置 ────────────────────────────────────────────
    /// <summary>单网关最大并发连接数上限（默认 20000）。</summary>
    public int MaxConnections { get; set; } = 20_000;

    /// <summary>连接空闲踢出超时秒数（默认 120 秒）。</summary>
    public int IdleTimeoutSeconds { get; set; } = 120;

    /// <summary>单次 Socket 发送超时毫秒数（默认 5000ms）。</summary>
    public int SendTimeoutMs { get; set; } = 5_000;

    /// <summary>下行调度分片数（1..64，默认 16）。</summary>
    public int OutboundShardCount { get; set; } = 16;

    /// <summary>单个下行分片缓冲字节预算（默认 32MB）。</summary>
    public long OutboundShardByteBudget { get; set; } = 32 * 1024 * 1024;

    /// <summary>单个下行分片最大排队帧数（默认 32768）。</summary>
    public int OutboundShardFrameLimit { get; set; } = 32_768;

    /// <summary>单次唤醒周期基准合包帧数（默认 64）。</summary>
    public int OutboundMaxCoalesceBatch { get; set; } = 64;

    /// <summary>是否开启 Normal/Low 车道自适应微合包（默认 <see langword="true"/>）。</summary>
    public bool OutboundEnableAdaptiveCoalescing { get; set; } = true;

    /// <summary>目标战斗模拟帧率 Hz（默认 20Hz，用于自动钳制微合包窗口上限）。</summary>
    public int OutboundTargetTickHz { get; set; } = 20;

    // ── 协议校验、压缩与边缘安全配置 ────────────────────────────────────────
    /// <summary>是否启用协议帧 CRC32 校验（默认 <see langword="true"/>）。</summary>
    public bool ValidateCrc32 { get; set; } = true;

    /// <summary>透明载荷压缩算法（<c>"none"</c> / <c>"brotli"</c> / <c>"deflate"</c>，默认 <c>"none"</c>）。</summary>
    public string CompressionAlgorithm { get; set; } = "none";

    /// <summary>触发透明压缩的最小载荷字节阈值（默认 256 字节）。</summary>
    public int CompressionThresholdBytes { get; set; } = 256;

    /// <summary>是否启用 64 位滑动窗口防重放（默认 <see langword="true"/>）。</summary>
    public bool EnableAntiReplay { get; set; } = true;

    /// <summary>是否显式允许未配置鉴权器时使用无凭证开发占位鉴权（默认 <see langword="false"/>，安全默认关闭 Fail-Closed）。</summary>
    public bool AllowInsecureDevAuth { get; set; }

    /// <summary>是否启用 AES-256-GCM 认证加密（AEAD，含方向域隔离、强制防重放与自动 HKDF-SHA256 Rekey；公网非 TLS 部署强烈建议设为 <see langword="true"/>）。</summary>
    public bool UseAesGcmAead { get; set; }

    /// <summary>可选的生产级 <c>HMAC-SHA256</c> 票据共享密钥十六进制字符串（至少 64 个十六进制字符 = 32 字节；推荐通过 <c>PIXIU_AUTHHMACSECRETHEX</c> 环境变量注入）。</summary>
    public string AuthHmacSecretHex { get; set; } = string.Empty;

    /// <summary>单会话可持续上行 QPS 限制（0 表示不限流）。</summary>
    public double MaxPacketsPerSecPerSession { get; set; }

    /// <summary>单 IP 每秒最大鉴权次数（0 表示不限流）。</summary>
    public double MaxAuthPerSecPerIp { get; set; }

    /// <summary>断线无缝重连宽限期秒数（默认 15 秒；0 表示禁用）。</summary>
    public double ReconnectGraceSeconds { get; set; } = 15.0;

    // ── 可动态热更项：开服排队、维护模式与白名单 ──────────────────────────────
    /// <summary>最大同时在线角色数上限（0 表示不限；支持运行时热更新）。</summary>
    public int MaxOnlineRoles { get; set; }

    /// <summary>全局平滑放行进服速率（人/秒；0 表示不限；支持运行时热更新）。</summary>
    public double MaxAdmissionsPerSecond { get; set; }

    /// <summary>登录放行令牌桶突发容量（默认 10；支持运行时热更新）。</summary>
    public double AdmissionBurst { get; set; } = 10;

    /// <summary>登录排队队列最大人数（默认 5000；支持运行时热更新）。</summary>
    public int MaxLoginQueueSize { get; set; } = 5_000;

    /// <summary>向排队玩家周期广播排位的时间间隔（毫秒，默认 2000ms）。</summary>
    public int QueueStatusPushIntervalMs { get; set; } = 2_000;

    /// <summary>是否处于维护模式（支持运行时热更新；维护模式下普通玩家拒接、白名单 IP 放行、/health 返回 503）。</summary>
    public bool InitialMaintenance { get; set; }

    /// <summary>维护模式公告文案（支持运行时热更新）。</summary>
    public string MaintenanceReason { get; set; } = "Server under maintenance";

    /// <summary>维护模式放行的白名单客户端 IP 列表（例如内网 QA/GM IP；支持运行时热更新）。</summary>
    public List<string> MaintenanceWhitelistIps { get; set; } = [];

    // ── 审计日志与上游节点拓扑 ──────────────────────────────────────────────
    /// <summary>可选的结构化审计日志落盘目录（留空表示不启用文件审计日志）。</summary>
    public string AuditLogDirectory { get; set; } = string.Empty;

    /// <summary>单个审计日志文件最大滚动字节数（默认 64MB）。</summary>
    public long AuditLogMaxFileSizeBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>上游独立战斗服节点端点列表。</summary>
    public List<PixiuEndpointConfig> BattleNodes { get; set; } = [];

    /// <summary>上游 Orleans 外围业务集群入口端点列表。</summary>
    public List<PixiuEndpointConfig> OuterNodes { get; set; } = [];

    /// <summary>面向业务扩展的通用自定义键值对槽位（不绑定任何具体业务）。</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(NodeId)) errors.Add("NodeId 不能为空");
        ValidateIp(BindIp, nameof(BindIp), errors);
        ValidateIp(MonitoringHttpIp, nameof(MonitoringHttpIp), errors);

        ValidateOptionalPort(TcpPort, nameof(TcpPort), errors);
        ValidateOptionalPort(UdpPort, nameof(UdpPort), errors);
        ValidateOptionalPort(KcpPort, nameof(KcpPort), errors);
        ValidateOptionalPort(WebSocketPort, nameof(WebSocketPort), errors);
        if (MonitoringHttpPort is < -1 or > 65535)
        {
            errors.Add($"{nameof(MonitoringHttpPort)}={MonitoringHttpPort} 超出有效范围（-1..65535）");
        }

        if (TcpPort <= 0 && UdpPort <= 0 && KcpPort <= 0 && WebSocketPort <= 0)
        {
            errors.Add("至少需要启用一种客户端协议监听端口（TcpPort/UdpPort/KcpPort/WebSocketPort 不能全为 0）");
        }

        // 同进程 TCP 族端口冲突检测（TCP、WebSocket、监控 HTTP 同属 TCP 监听）
        var tcpPorts = new Dictionary<int, string>();
        CheckPortConflict(tcpPorts, TcpPort, nameof(TcpPort), errors);
        CheckPortConflict(tcpPorts, WebSocketPort, nameof(WebSocketPort), errors);
        if (MonitoringHttpPort > 0 && IsSameOrWildcardIp(BindIp, MonitoringHttpIp))
        {
            CheckPortConflict(tcpPorts, MonitoringHttpPort, nameof(MonitoringHttpPort), errors);
        }

        // 同进程 UDP 族端口冲突检测（UDP 与 KCP 同属 UDP Socket 绑定）
        var udpPorts = new Dictionary<int, string>();
        CheckPortConflict(udpPorts, UdpPort, nameof(UdpPort), errors);
        CheckPortConflict(udpPorts, KcpPort, nameof(KcpPort), errors);

        if (OutboundShardCount is < 1 or > 64)
        {
            errors.Add($"{nameof(OutboundShardCount)}={OutboundShardCount} 必须在 1..64 之间");
        }

        if (MaxConnections <= 0) errors.Add($"{nameof(MaxConnections)} 必须大于 0");
        if (CompressionThresholdBytes < 0) errors.Add($"{nameof(CompressionThresholdBytes)} 不能为负数");

        if (!string.Equals(CompressionAlgorithm, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(CompressionAlgorithm, "brotli", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(CompressionAlgorithm, "deflate", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"不支持的压缩算法 CompressionAlgorithm='{CompressionAlgorithm}'（仅支持 none / brotli / deflate）");
        }

        // 与 GatewayServer 启用判定（MonitoringHttpPort >= 0，0 表示系统分配临时端口）严格一致，杜绝端口 0 绕过公网鉴权校验
        if (MonitoringHttpPort >= 0 &&
            !IsLoopbackIp(MonitoringHttpIp) &&
            string.IsNullOrWhiteSpace(MonitoringHttpBearerToken))
        {
            errors.Add($"MonitoringHttpIp='{MonitoringHttpIp}' 在非环回地址开启监控端口 {MonitoringHttpPort} 时必须配置 {nameof(MonitoringHttpBearerToken)}，禁止无鉴权公网暴露监控端点");
        }

        if (!string.IsNullOrWhiteSpace(WebSocketTlsCertPath) && !File.Exists(WebSocketTlsCertPath))
        {
            errors.Add($"WSS TLS 证书文件不存在：{WebSocketTlsCertPath}");
        }

        ValidateEndpoints(BattleNodes, nameof(BattleNodes), errors);
        ValidateEndpoints(OuterNodes, nameof(OuterNodes), errors);
        return errors;
    }

    /// <summary>敏感字段导出脱敏占位符。</summary>
    internal const string RedactedSecretPlaceholder = "***";

    /// <summary>
    /// 创建一份敏感字段（监控 Bearer Token、票据 HMAC 密钥、WSS 证书密码）非空时替换为 <c>"***"</c> 的浅拷贝，供日志/诊断导出使用（不修改原对象）。
    /// </summary>
    internal PixiuGatewayNodeConfig CloneWithRedactedSecrets()
    {
        var clone = (PixiuGatewayNodeConfig)MemberwiseClone();
        clone.MonitoringHttpBearerToken = Redact(MonitoringHttpBearerToken);
        clone.AuthHmacSecretHex = Redact(AuthHmacSecretHex);
        clone.WebSocketTlsCertPassword = Redact(WebSocketTlsCertPassword);
        return clone;

        static string Redact(string value) => string.IsNullOrEmpty(value) ? value : PixiuGatewayNodeConfig.RedactedSecretPlaceholder;
    }

    internal static bool IsLoopbackIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        if (string.Equals(ip, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed);
    }

    internal static void ValidateIp(string ip, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(ip) || ip is "0.0.0.0" or "Any" or "*") return;
        if (!IPAddress.TryParse(ip, out _))
        {
            errors.Add($"{fieldName}='{ip}' 不是合法的 IP 地址");
        }
    }

    internal static void ValidateOptionalPort(int port, string fieldName, List<string> errors)
    {
        if (port is < 0 or > 65535)
        {
            errors.Add($"{fieldName}={port} 超出有效范围（0..65535，0 表示关闭）");
        }
    }

    internal static void ValidateRequiredPort(int port, string fieldName, List<string> errors)
    {
        if (port is < 1 or > 65535)
        {
            errors.Add($"{fieldName}={port} 超出有效范围（1..65535）");
        }
    }

    internal static void CheckPortConflict(Dictionary<int, string> used, int port, string fieldName, List<string> errors)
    {
        if (port <= 0) return;
        if (!used.TryAdd(port, fieldName))
        {
            errors.Add($"端口冲突：{fieldName} 与 {used[port]} 同时绑定了端口 {port}");
        }
    }

    internal static bool IsSameOrWildcardIp(string ipA, string ipB)
    {
        static bool IsWild(string s) => string.IsNullOrWhiteSpace(s) || s is "0.0.0.0" or "Any" or "*" or "::";
        return IsWild(ipA) || IsWild(ipB) || string.Equals(ipA, ipB, StringComparison.OrdinalIgnoreCase);
    }

    internal static void ValidateEndpoints(List<PixiuEndpointConfig> list, string fieldName, List<string> errors)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var ep = list[i];
            if (!ep.Enabled) continue;
            ValidateIp(ep.Host, $"{fieldName}[{i}].Host", errors);
            ValidateRequiredPort(ep.Port, $"{fieldName}[{i}].Port", errors);
        }
    }
}

/// <summary>
/// NativeAOT 独立实时战斗与 ECS 仿真服标准部署配置模型。
/// </summary>
public sealed class PixiuBattleNodeConfig : IPixiuNodeConfig
{
    /// <inheritdoc />
    public string NodeId { get; set; } = "battle-1";

    /// <inheritdoc />
    public int ZoneId { get; set; } = 1;

    /// <inheritdoc />
    public string Environment { get; set; } = "dev";

    /// <inheritdoc />
    public PixiuNodeRole Role => PixiuNodeRole.Battle;

    /// <summary>InternalRpc 监听绑定 IP（默认 <c>"0.0.0.0"</c>）。</summary>
    public string BindIp { get; set; } = "0.0.0.0";

    /// <summary>InternalRpc 监听端口（供网关直连转发，默认 21001）。</summary>
    public int RpcPort { get; set; } = 21001;

    /// <summary>战斗主循环固定逻辑步长（毫秒，默认 50ms = 20Hz）。</summary>
    public int TickIntervalMs { get; set; } = 50;

    /// <summary>默认预创建场景 ID（设为 0 表示启动时不自动创建默认场景）。</summary>
    public long DefaultSceneId { get; set; } = 100001;

    /// <summary>默认 AOI 九宫格单格尺寸（默认 1500）。</summary>
    public float DefaultAoiCellSize { get; set; } = 1500f;

    /// <summary>默认 AOI 视野半径（默认 6000）。</summary>
    public float DefaultAoiViewRadius { get; set; } = 6000f;

    /// <summary>控制台/诊断性能统计打印间隔（秒，默认 2 秒）。</summary>
    public int StatIntervalSeconds { get; set; } = 2;

    /// <summary>防丢结算 WAL（Write-Ahead Log）落盘目录（生产建议挂载本地 NVMe 盘）。</summary>
    public string WalDirectory { get; set; } = "wal";

    /// <summary>可选的结构化审计日志落盘目录。</summary>
    public string AuditLogDirectory { get; set; } = string.Empty;

    /// <summary>上游 Orleans 外围结算集群端点列表。</summary>
    public List<PixiuEndpointConfig> OuterEndpoints { get; set; } = [];

    /// <summary>面向业务扩展的通用自定义键值对槽位。</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>构造 InternalRpc 绑定端点。</summary>
    public IPEndPoint GetListenEndPoint() => new(PixiuEndpointConfig.ParseIp(BindIp), RpcPort);

    /// <inheritdoc />
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(NodeId)) errors.Add("NodeId 不能为空");
        PixiuGatewayNodeConfig.ValidateIp(BindIp, nameof(BindIp), errors);
        PixiuGatewayNodeConfig.ValidateRequiredPort(RpcPort, nameof(RpcPort), errors);
        if (TickIntervalMs is < 5 or > 1000) errors.Add($"{nameof(TickIntervalMs)}={TickIntervalMs} 必须在 5..1000ms 之间");
        if (DefaultAoiCellSize <= 0f) errors.Add($"{nameof(DefaultAoiCellSize)} 必须大于 0");
        if (DefaultAoiViewRadius <= 0f) errors.Add($"{nameof(DefaultAoiViewRadius)} 必须大于 0");
        PixiuGatewayNodeConfig.ValidateEndpoints(OuterEndpoints, nameof(OuterEndpoints), errors);
        return errors;
    }

    internal PixiuBattleNodeConfig CloneWithRedactedSecrets()
    {
        var clone = (PixiuBattleNodeConfig)MemberwiseClone();
        clone.Settings = Settings.ToDictionary(
            static kv => kv.Key,
            static kv => string.IsNullOrEmpty(kv.Value) ? kv.Value : PixiuGatewayNodeConfig.RedactedSecretPlaceholder,
            Settings.Comparer);
        return clone;
    }
}

/// <summary>
/// Orleans 10 外围有状态业务集群 Silo 标准部署配置模型。
/// </summary>
public sealed class PixiuOuterNodeConfig : IPixiuNodeConfig
{
    /// <inheritdoc />
    public string NodeId { get; set; } = "outer-1";

    /// <inheritdoc />
    public int ZoneId { get; set; } = 1;

    /// <inheritdoc />
    public string Environment { get; set; } = "dev";

    /// <inheritdoc />
    public PixiuNodeRole Role => PixiuNodeRole.Outer;

    /// <summary>Orleans 集群 ID（同一逻辑区服内所有 Silo 保持一致）。</summary>
    public string ClusterId { get; set; } = "pixiu-outer-dev";

    /// <summary>Orleans 服务 ID（用于持久化与 Grain 状态隔离）。</summary>
    public string ServiceId { get; set; } = "Pixiu";

    /// <summary>InternalRpc 入口绑定监听 IP（默认 <c>"0.0.0.0"</c>）。</summary>
    public string BindIp { get; set; } = "0.0.0.0";

    /// <summary>Orleans Silo 对外宣告的内网 IP 地址（默认 <c>"127.0.0.1"</c>）。</summary>
    public string AdvertisedIp { get; set; } = "127.0.0.1";

    /// <summary>InternalRpc 入口监听端口（供 NativeAOT 网关与战斗服接入，默认 22001）。</summary>
    public int RpcPort { get; set; } = 22001;

    /// <summary>Orleans Silo 间通讯端口（默认 11111）。</summary>
    public int SiloPort { get; set; } = 11111;

    /// <summary>Orleans Client Gateway 端口（默认 30000）。</summary>
    public int OrleansGatewayPort { get; set; } = 30000;

    /// <summary>可插拔 Orleans 集群成员发现与聚类提供程序（内置 <c>"Development"</c>、<c>"Localhost"</c>、<c>"StaticPrimary"</c>；扩展如 <c>"AdoNet"</c>、<c>"Redis"</c>）。</summary>
    public string ClusteringProvider { get; set; } = "Development";

    /// <summary>多 Silo 静态主节点模式下的主 Silo 主机地址（留空表示单节点自举或本节点即主 Silo）。</summary>
    public string PrimarySiloHost { get; set; } = string.Empty;

    /// <summary>多 Silo 静态主节点模式下的主 Silo 通讯端口（默认 11111）。</summary>
    public int PrimarySiloPort { get; set; } = 11111;

    /// <summary>外部集群存储（如 PostgreSQL/Redis）专用连接串；留空时可由自定义配置器回退读取 <see cref="ConnectionStrings"/>。</summary>
    public string ClusteringConnectionString { get; set; } = string.Empty;

    /// <summary>外围 Silo 向 <c>IClusterDirectoryGrain</c> 上报健康心跳的周期（秒，默认 5 秒）。</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 5;

    /// <summary>可选的结构化审计日志落盘目录。</summary>
    public string AuditLogDirectory { get; set; } = string.Empty;

    /// <summary>业务数据库连接串槽位（例如 <c>"Postgres"</c>、<c>"Redis"</c>），基座不绑定具体数据库驱动。</summary>
    public Dictionary<string, string> ConnectionStrings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>面向业务扩展的通用自定义键值对槽位。</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>构造 InternalRpc 入口监听端点。</summary>
    public IPEndPoint GetRpcListenEndPoint() => new(PixiuEndpointConfig.ParseIp(BindIp), RpcPort);

    /// <inheritdoc />
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(NodeId)) errors.Add("NodeId 不能为空");
        if (string.IsNullOrWhiteSpace(ClusterId)) errors.Add("ClusterId 不能为空");
        if (string.IsNullOrWhiteSpace(ServiceId)) errors.Add("ServiceId 不能为空");
        PixiuGatewayNodeConfig.ValidateIp(BindIp, nameof(BindIp), errors);
        PixiuGatewayNodeConfig.ValidateIp(AdvertisedIp, nameof(AdvertisedIp), errors);

        PixiuGatewayNodeConfig.ValidateRequiredPort(RpcPort, nameof(RpcPort), errors);
        PixiuGatewayNodeConfig.ValidateRequiredPort(SiloPort, nameof(SiloPort), errors);
        PixiuGatewayNodeConfig.ValidateRequiredPort(OrleansGatewayPort, nameof(OrleansGatewayPort), errors);
        if (!string.IsNullOrWhiteSpace(PrimarySiloHost))
        {
            PixiuGatewayNodeConfig.ValidateRequiredPort(PrimarySiloPort, nameof(PrimarySiloPort), errors);
        }
        if (HeartbeatIntervalSeconds < 1)
        {
            errors.Add($"{nameof(HeartbeatIntervalSeconds)}={HeartbeatIntervalSeconds} 必须大于等于 1");
        }

        var tcpPorts = new Dictionary<int, string>();
        PixiuGatewayNodeConfig.CheckPortConflict(tcpPorts, RpcPort, nameof(RpcPort), errors);
        PixiuGatewayNodeConfig.CheckPortConflict(tcpPorts, SiloPort, nameof(SiloPort), errors);
        PixiuGatewayNodeConfig.CheckPortConflict(tcpPorts, OrleansGatewayPort, nameof(OrleansGatewayPort), errors);
        return errors;
    }

    internal PixiuOuterNodeConfig CloneWithRedactedSecrets()
    {
        var clone = (PixiuOuterNodeConfig)MemberwiseClone();
        clone.ClusteringConnectionString = Redact(ClusteringConnectionString);
        clone.ConnectionStrings = ConnectionStrings.ToDictionary(
            static kv => kv.Key,
            static kv => string.IsNullOrEmpty(kv.Value) ? kv.Value : PixiuGatewayNodeConfig.RedactedSecretPlaceholder,
            ConnectionStrings.Comparer);
        clone.Settings = Settings.ToDictionary(
            static kv => kv.Key,
            static kv => string.IsNullOrEmpty(kv.Value) ? kv.Value : PixiuGatewayNodeConfig.RedactedSecretPlaceholder,
            Settings.Comparer);
        return clone;

        static string Redact(string value) => string.IsNullOrEmpty(value) ? value : PixiuGatewayNodeConfig.RedactedSecretPlaceholder;
    }
}
