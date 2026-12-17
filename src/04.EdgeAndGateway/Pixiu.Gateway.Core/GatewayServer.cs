using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Pixiu.Config;
using Pixiu.Observability;
using Pixiu.Protocol;
using Pixiu.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 高性能、100% 兼容 NativeAOT 的多协议（TCP + UDP + KCP + WebSocket）双面 MMO 边缘网关服务端。
/// </summary>
/// <remarks>
/// 全程零反射、零 Orleans 客户端耦合、池化数据包缓冲，并内置分片字节预算下行调度器（<see cref="ShardedOutboundDispatcher"/>）。
/// 内置支持心跳保活、鉴权与顶号踢线、断线宽限期无缝重连（<c>ReconnectReq</c>）、双通道 UDP 副通道绑定（<c>BindSideChannelReq</c>）、
/// 令牌桶限流、64 位滑动窗口防重放以及内嵌 HTTP 监控快照接口。
/// </remarks>
public sealed class GatewayServer : IAsyncDisposable
{
    private readonly GatewayOptions _options;
    private readonly ProtoRouteTable _routeTable;
    private readonly IGatewayAuthenticator? _authenticator;
    private readonly IBattlePlaneForwarder? _battleForwarder;
    private readonly IOuterPlaneForwarder? _outerForwarder;
    private readonly ILocalPacketHandler? _localHandler;
    private readonly ISessionLifecycleObserver? _lifecycleObserver;
    private readonly IpRateLimiter? _authIpLimiter;
    private readonly SessionHoldManager? _holdManager;
    private readonly object _dynamicConfigLock = new();
    private volatile LoginAdmissionController? _admissionController;
    private volatile HashSet<string>? _dynamicWhitelistIps;
    private readonly ILogger _logger;
    private readonly TransportServer<PooledPacket, GatewaySession> _transportServer;
    private MonitoringHttpServer? _monitoringServer;
    private CancellationTokenSource? _holdSweepCts;
    private Task? _holdSweepTask;
    private int _serviceState;
    private volatile string _maintenanceReason;
    private bool _started;
    private int _stopped;

    /// <summary>网关无锁在线会话与角色路由注册表。</summary>
    public SessionRegistry Sessions { get; } = new();

    /// <summary>网关当前生效的不可变双平面协议路由表。</summary>
    public ProtoRouteTable RouteTable => _routeTable;

    /// <summary>具备三级优先级隔离、MTU 硬切分、双通道分流与自适应微合包的分片下行调度器。</summary>
    public ShardedOutboundDispatcher Outbound { get; }

    /// <summary>网关业务层协议分发、限流、防重放与续传计数器集合。</summary>
    public GatewayMetrics Metrics { get; } = new();

    /// <summary>底层传输层收发字节、连接与数据包指标。</summary>
    public TransportMetrics TransportMetrics => _transportServer.Metrics;

    /// <summary>周期性网络与网关扩展指标采样器。</summary>
    public NetworkMetricsSampler MetricsSampler { get; }

    /// <summary>断线重连宽限期暂存管理器；当 <see cref="GatewayOptions.ReconnectGraceSeconds"/> &lt;= 0 时为 <see langword="null"/>。</summary>
    public SessionHoldManager? SessionHold => _holdManager;

    /// <summary>开服登录削峰与有序排队控制器；当未配置 <see cref="GatewayOptions.MaxOnlineRoles"/> 与 <see cref="GatewayOptions.MaxAdmissionsPerSecond"/> 时为 <see langword="null"/>。</summary>
    public LoginAdmissionController? LoginAdmission => _admissionController;

    /// <summary>网关当前对外服务状态（<see cref="GatewayServiceState.Open"/> / <see cref="GatewayServiceState.Maintenance"/> / <see cref="GatewayServiceState.Draining"/>）。</summary>
    public GatewayServiceState ServiceState => (GatewayServiceState)Volatile.Read(ref _serviceState);

    /// <summary>当前维护或停服排空提示文案。</summary>
    public string MaintenanceReason => _maintenanceReason;

    /// <summary>内嵌 HTTP 监控服务实际绑定的监听端点；未启用监控时为 <see langword="null"/>。</summary>
    public IPEndPoint? MonitoringEndPoint => _monitoringServer?.BoundEndPoint;

    /// <summary>网关上行单包慢调用诊断监视器（统计慢包总次数与历史峰值耗时）。</summary>
    public SlowCallMonitor SlowPackets { get; }

    /// <summary>
    /// 初始化多协议双面网关服务端实例。
    /// </summary>
    /// <param name="options">网关全局配置项。</param>
    /// <param name="routeTable">协议号到路由平面的映射表；为空时使用框架默认区间路由表。</param>
    /// <param name="authenticator">可选的可插拔鉴权器；为空时使用开发默认放行策略。</param>
    /// <param name="battleForwarder">可选的实时战斗面转发器（如 <see cref="BattlePlaneBridge"/>）。</param>
    /// <param name="outerForwarder">可选的外围业务面转发器（如 <see cref="OuterPlaneBridge"/>）。</param>
    /// <param name="localHandler">可选的自定义本地控制协议处理器。</param>
    /// <param name="logger">可选的日志记录器。</param>
    /// <param name="lifecycleObserver">可选的断线续传与过期清理生命周期观察者。</param>
    public GatewayServer(
        GatewayOptions options,
        ProtoRouteTable? routeTable = null,
        IGatewayAuthenticator? authenticator = null,
        IBattlePlaneForwarder? battleForwarder = null,
        IOuterPlaneForwarder? outerForwarder = null,
        ILocalPacketHandler? localHandler = null,
        ILogger? logger = null,
        ISessionLifecycleObserver? lifecycleObserver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _routeTable = routeTable ?? options.RouteTable ?? new ProtoRouteTable();
        _authenticator = authenticator;
        _battleForwarder = battleForwarder;
        _outerForwarder = outerForwarder;
        _localHandler = localHandler;
        _lifecycleObserver = lifecycleObserver;
        _logger = logger ?? NullLogger.Instance;
        _serviceState = (int)options.InitialServiceState;
        _maintenanceReason = options.MaintenanceReason;

        if (options.MaxAuthPerSecPerIp > 0)
        {
            _authIpLimiter = new IpRateLimiter(options.AuthBurstPerIp, options.MaxAuthPerSecPerIp);
        }

        if (options.ReconnectGraceSeconds > 0)
        {
            _holdManager = new SessionHoldManager(options.ReconnectGraceSeconds);
        }

        if (options.MaxOnlineRoles > 0 || options.MaxAdmissionsPerSecond > 0)
        {
            _admissionController = new LoginAdmissionController(
                options,
                getOnlineRoles: () => Sessions.AuthenticatedRoleCount,
                admitCallback: CompleteAuthAsync,
                metrics: Metrics,
                logger: _logger);
        }

        Outbound = new ShardedOutboundDispatcher(Sessions, options, _logger);

        _transportServer = new TransportServer<PooledPacket, GatewaySession>(
            options.Transport,
            sessionFactory: () => new GatewaySession(
                _options.Protocol,
                _options.MaxPacketsPerSecPerSession,
                _options.SessionBurstPackets,
                _options.AeadRekeyThreshold,
                _options.AeadHardSequenceLimit,
                onRekeyThresholdReached: s => _ = TriggerSessionRekeyAsync(s),
                onHardSequenceLimitReached: s =>
                {
                    Metrics.OnSequenceFenceClosed();
                    _ = s.CloseAsync(CloseReason.ProtocolError);
                })
            {
                OnExplicitMessageIdReassigned = _ => Metrics.OnExplicitMessageIdReassigned(),
            },
            filterFactory: () => _options.Protocol.FrameCodec.CreateDecoder(_options.Protocol, OnCrcMismatch),
            onPackage: HandlePacketAsync,
            onConnected: OnSessionConnectedAsync,
            onClosed: OnSessionClosedAsync,
            logger: _logger);

        MetricsSampler = new NetworkMetricsSampler(
            nodeId: options.GatewayId,
            transport: _transportServer.Metrics,
            nodeType: "Gateway",
            extraProvider: CaptureExtraCounters,
            healthProvider: () => ServiceState == GatewayServiceState.Open,
            historySeconds: options.MetricsHistorySeconds,
            sampleIntervalMs: options.MetricsSampleIntervalMs);

        SlowPackets = new SlowCallMonitor(
            options.SlowPacketThresholdMs,
            rec =>
            {
                options.OnSlowPacket?.Invoke(rec);
                _logger.LogWarning(
                    "[SlowPacket] protoId={ProtoId} roleId={RoleId} traceId={TraceId} elapsed={ElapsedMs:F2}ms (threshold={ThresholdMs:F1}ms)",
                    rec.TargetId, rec.ActorId, rec.TraceId, rec.ElapsedMs, rec.ThresholdMs);
            });
    }

    private ExtraGatewayCounters CaptureExtraCounters()
    {
        var outSnap = Outbound.Snapshot();
        return new ExtraGatewayCounters(
            AuthenticatedRoles: Sessions.AuthenticatedRoleCount,
            LocalHandled: Metrics.LocalHandled,
            BattleForwarded: Metrics.BattleForwarded,
            OuterForwarded: Metrics.OuterForwarded,
            UnauthDropped: Metrics.UnauthDropped,
            CrcMismatchDropped: Metrics.CrcMismatchDropped,
            OutboundBackpressureDrops: outSnap.TotalDroppedBackpressure,
            OutboundMaxShardSaturationPct: outSnap.MaxShardSaturationPct,
            OutboundSocketBatches: outSnap.TotalSocketBatches,
            OutboundDispatchedFrames: outSnap.TotalDispatched,
            OutboundBatchWireBytes: outSnap.TotalBatchWireBytes,
            OutboundMtuSplits: outSnap.TotalMtuSplits,
            OutboundPriorityShedLow: outSnap.TotalPriorityShedLow,
            OutboundPriorityShedNormal: outSnap.TotalPriorityShedNormal,
            OutboundDualChannelOffloaded: outSnap.TotalDualChannelOffloaded,
            OutboundCoalesceWindowMs: outSnap.CurrentCoalesceWindowMs,
            RateLimitedDropped: Metrics.RateLimitedDropped,
            ReplayDropped: Metrics.ReplayDropped,
            ActiveHeldSessions: _holdManager?.ActiveHeldCount ?? 0,
            SessionResumes: Metrics.SessionResumes,
            LoginQueueLength: _admissionController?.QueuedCount ?? 0,
            LoginQueueAdmitted: Metrics.LoginQueueAdmitted,
            LoginQueueRejected: Metrics.LoginQueueRejectedFull);
    }

    /// <summary>
    /// 获取指定传输协议监听器实际绑定的本地端点（在端口配置为 0 自动分配临时端口时尤为实用）。
    /// </summary>
    /// <param name="protocol">目标传输协议类型（TCP、UDP 或 KCP）。</param>
    /// <returns>绑定成功的本地监听端点；若未配置该协议监听器则返回 <see langword="null"/>。</returns>
    public IPEndPoint? GetBoundEndPoint(TransportProtocol protocol) =>
        _transportServer.GetBoundEndPoint(protocol);

    /// <summary>
    /// 启动网关所有传输协议监听器、监控指标采样器以及可选的内嵌 HTTP 监控服务。
    /// </summary>
    public void Start()
    {
        if (_authenticator is null && !_options.AllowInsecureDevAuth)
        {
            throw new InvalidOperationException(
                $"Gateway '{_options.GatewayId}' refused to start without an IGatewayAuthenticator while AllowInsecureDevAuth is false (Fail-Closed security default). " +
                "Inject a production authenticator (such as HmacTicketGatewayAuthenticator) or explicitly set GatewayOptions.AllowInsecureDevAuth = true for local development/benchmarks.");
        }

        _started = true;
        _admissionController?.Start();
        _transportServer.Start();
        MetricsSampler.Start();

        if (_holdManager is not null && _holdSweepTask is null)
        {
            _holdSweepCts = new CancellationTokenSource();
            _holdSweepTask = RunHoldExpirySweepLoopAsync(_holdSweepCts.Token);
        }

        if (_options.MonitoringHttpPort >= 0)
        {
            var ep = new IPEndPoint(ParseListenAddress(_options.MonitoringHttpIp), _options.MonitoringHttpPort);
            var adminOpts = _options.EnableAdminHttp
                ? new AdminHttpOptions
                {
                    Enabled = true,
                    BearerToken = _options.AdminBearerToken,
                    Handler = new GatewayAdminHandler(this, _options.CustomAdminHandler),
                }
                : null;
            var staticRoutes = _options.StaticPages.Count > 0 ? _options.StaticPages : null;
            _monitoringServer = new MonitoringHttpServer(ep, MetricsSampler, adminOpts, staticRoutes);
            _monitoringServer.Start();
        }
        else
        {
            _logger.LogInformation("[Gateway] {GatewayId} embedded monitoring HTTP endpoint is disabled (MonitoringHttpPort < 0); set MonitoringHttpPort >= 0 to enable /health and /metrics.",
                _options.GatewayId);
        }

        _logger.LogInformation("[Gateway] {GatewayId} started with {Count} listener(s).",
            _options.GatewayId, _options.Transport.Listeners.Count);
    }

    /// <summary>
    /// 解析监听 IP 配置：空白、<c>"*"</c>、<c>"0.0.0.0"</c>、<c>"Any"</c> 统一映射为 <see cref="IPAddress.Any"/>，
    /// <c>"localhost"</c> 映射为 <see cref="IPAddress.Loopback"/>，其余按标准 IP 字面量解析（与节点配置 <c>ValidateIp</c> 白名单保持一致）。
    /// </summary>
    internal static IPAddress ParseListenAddress(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return IPAddress.Any;
        }

        var trimmed = ip.Trim();
        if (trimmed is "*" or "0.0.0.0" || string.Equals(trimmed, "Any", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Any;
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        return IPAddress.Parse(trimmed);
    }

    private ValueTask OnSessionConnectedAsync(GatewaySession session)
    {
        if (session.Protocol == TransportProtocol.Kcp)
        {
            session.MarkRequireExplicitMigrationCommit();
        }

        Sessions.Register(session);
        return ValueTask.CompletedTask;
    }

    private async ValueTask OnSessionClosedAsync(GatewaySession session, CloseReason reason)
    {
        _admissionController?.Remove(session.SessionId);

        if (session.IsSideChannel)
        {
            session.PrimarySession?.DetachUnreliableChannel(session);
            Sessions.Unregister(session);
            return;
        }

        // 主通道断开时：仅当注销瞬间该连接仍为角色当前所有者且属于意外断线，才将其暂存入断线重连宽限期池
        var udpSide = session.DetachUnreliableChannel();
        var wasActiveRoleOwner = Sessions.UnregisterAndCheckRoleOwner(session);
        if (_holdManager is not null &&
            session.IsAuthenticated &&
            (session.RoleId == 0 || wasActiveRoleOwner) &&
            reason is CloseReason.RemoteClosing or CloseReason.IdleTimeout or CloseReason.SendTimeout)
        {
            _holdManager.Hold(session);
            // 并发兜底：若在注销与暂存微秒窗口内已有新会话 BindRole 接管，仅精确剔除本旧连接产生的新暂存记录
            if (session.RoleId != 0 &&
                Sessions.TryGetByRoleId(session.RoleId, out var currentOwner) &&
                !ReferenceEquals(currentOwner, session))
            {
                _holdManager.RemoveIfSession(session.RoleId, session.SessionId);
            }
        }
        if (udpSide is { IsConnected: true })
        {
            await udpSide.CloseAsync(reason).ConfigureAwait(false);
        }
    }

    private void OnCrcMismatch(ushort protoId, uint msgId, uint expected, uint actual)
    {
        Metrics.OnCrcMismatch();
        _logger.LogWarning("[Gateway] CRC32 mismatch dropped: protoId={ProtoId}, msgId={MsgId}, expected=0x{Exp:X8}, actual=0x{Act:X8}",
            protoId, msgId, expected, actual);
    }

    private async ValueTask HandlePacketAsync(GatewaySession session, PooledPacket packet)
    {
        var startTs = Stopwatch.GetTimestamp();
        var traceId = PixiuTraceContext.NextTraceId();
        using var _ = PixiuTraceContext.BeginScope(traceId);
        try
        {
            // 1. 单会话令牌桶限流校验（热路径零堆分配）
            if (!session.TryConsumeRateLimit())
            {
                Metrics.OnRateLimited();
                return;
            }

            var route = _routeTable.Resolve(packet.ProtoId);

            if (route.RequiresAuth && !session.IsAuthenticated)
            {
                Metrics.OnUnauthDropped();
                return;
            }

            // 2. 针对已鉴权数据包执行序号域校验、64 位滑动窗口防重放、AEAD 主动轮换（Rekey）与硬上限围栏
            if (session.IsAuthenticated)
            {
                if (packet.ProtoId == GatewayProtoIds.RekeyAck)
                {
                    // RekeyAck 使用新代际从 1 重新计数的序号，必须纳入对应代际的防重放窗口，
                    // 否则已提交后的旧 Ack 可被无限重放触发硬断连。
                    if (session.IsAeadActive &&
                        !session.TryAcceptInbound(packet.MessageId, session.UsedPendingKeyForLastPacket))
                    {
                        Metrics.OnReplayDropped();
                        LogReplayDropSampled(session, "RekeyAck", packet.ProtoId, packet.MessageId, session.UsedPendingKeyForLastPacket);
                        return;
                    }
                }
                else if (session.IsAeadActive)
                {
                    // AEAD 模式下强制拒绝 0 序号或侵占服务端推送高位域（Bit 31 = 1）的上行帧，彻底杜绝 Nonce 碰撞
                    if (packet.MessageId == 0 || (packet.MessageId & GatewaySession.ServerPushSequenceFlag) != 0)
                    {
                        Metrics.OnReplayDropped();
                        LogReplayDropSampled(session, "AeadInvalidSeq", packet.ProtoId, packet.MessageId, session.UsedPendingKeyForLastPacket);
                        return;
                    }

                    // 触及 AEAD 上行序号硬上限且客户端仍未完成 Rekey 时立即断连熔断，绝不允许 Nonce 回绕
                    var hardLimit = _options.AeadHardSequenceLimit == 0
                        ? 0x7FFF_FFF0u
                        : Math.Min(_options.AeadHardSequenceLimit, 0x7FFF_FFFFu);
                    if (packet.MessageId >= hardLimit)
                    {
                        Metrics.OnSequenceFenceClosed();
                        await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                        return;
                    }

                    // AEAD 模式下无条件强制开启滑动窗口防重放，确保每个 (Key, Seed, ProtoId, MessageId) 严格至多使用一次；
                    // 副通道与主通道共享密钥/种子/方向域，统一路由至主通道唯一窗口（加锁），杜绝跨通道重放
                    if (!session.TryAcceptInbound(packet.MessageId, session.UsedPendingKeyForLastPacket))
                    {
                        Metrics.OnReplayDropped();
                        LogReplayDropSampled(session, "AeadWindow", packet.ProtoId, packet.MessageId, session.UsedPendingKeyForLastPacket);
                        return;
                    }

                    // 触及软阈值后异步下发 RekeyNotify 触发无缝密钥轮换（不阻断当前帧处理）
                    if (_options.AeadRekeyThreshold > 0 && packet.MessageId >= _options.AeadRekeyThreshold)
                    {
                        FireAndForgetRekey(session);
                    }
                }
                else if (_options.EnableAntiReplay && packet.MessageId != 0)
                {
                    if (!session.TryAcceptInbound(packet.MessageId))
                    {
                        Metrics.OnReplayDropped();
                        LogReplayDropSampled(session, "SlidingWindow", packet.ProtoId, packet.MessageId);
                        return;
                    }
                }
            }

            var accepted = false;
            switch (route.Plane)
            {
                case RoutePlane.GatewayLocal:
                    Metrics.OnLocalHandled();
                    accepted = true;
                    await HandleLocalPacketAsync(session, packet).ConfigureAwait(false);
                    break;

                case RoutePlane.BattleRealtime:
                    Metrics.OnBattleForwarded();
                    accepted = true;
                    if (_battleForwarder is not null)
                    {
                        await _battleForwarder.ForwardToBattleAsync(session, packet, CancellationToken.None).ConfigureAwait(false);
                    }
                    break;

                case RoutePlane.OuterBusiness:
                    Metrics.OnOuterForwarded();
                    accepted = true;
                    if (_outerForwarder is not null)
                    {
                        await _outerForwarder.ForwardToOuterAsync(session, packet, CancellationToken.None).ConfigureAwait(false);
                    }
                    break;

                default:
                    Metrics.OnUnknownProtoDropped();
                    break;
            }

            // 仅当数据包已通过鉴权、防重放及合法加密负载校验后，才确认提交 KCP NAT 迁移新地址
            if (accepted && session.Protocol == TransportProtocol.Kcp && session.IsAuthenticated && packet.PayloadLength > 0)
            {
                session.ConfirmNatMigration();
            }
        }
        finally
        {
            SlowPackets.Observe(startTs, "GatewayPacket", packet.ProtoId, session.RoleId, traceId);
            packet.Dispose();
        }
    }

    private async ValueTask HandleLocalPacketAsync(GatewaySession session, PooledPacket packet)
    {
        switch (packet.ProtoId)
        {
            case GatewayProtoIds.HeartbeatReq:
            {
                // 内置零分配心跳应答：栈上分配 16 字节（前 8 字节回显客户端时间戳 + 后 8 字节写入服务端 UTC 毫秒时间戳）
                ValueTask sendTask;
                {
                    Span<byte> reply = stackalloc byte[16];
                    var clientSpan = packet.PayloadSpan;
                    if (clientSpan.Length >= 8)
                    {
                        clientSpan[..8].CopyTo(reply);
                    }
                    else
                    {
                        reply[..8].Clear();
                    }

                    BinaryPrimitives.WriteInt64BigEndian(reply[8..16], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    sendTask = session.SendPacketAsync(GatewayProtoIds.HeartbeatRes, packet.MessageId, reply);
                }

                await sendTask.ConfigureAwait(false);
                return;
            }

            case GatewayProtoIds.AuthReq:
            {
                // 禁止在同一已鉴权连接上重复发起 AuthReq（杜绝旧 RoleId 索引残留与冒名顶替）
                if (session.IsAuthenticated)
                {
                    Metrics.OnReplayDropped();
                    LogReplayDropSampled(session, "DuplicateAuthReq", packet.ProtoId, packet.MessageId);
                    await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                    return;
                }

                if (_authIpLimiter is not null && !_authIpLimiter.TryAcquire(session.RemoteEndPoint))
                {
                    Metrics.OnRateLimited();
                    return;
                }

                // 维护模式与停服排空闸门：Draining 拒绝一切新登录；Maintenance 仅放行命中白名单的 GM/QA 账号
                var state = ServiceState;
                if (state == GatewayServiceState.Draining ||
                    (state == GatewayServiceState.Maintenance && !IsMaintenanceWhitelisted(session, packet.Payload)))
                {
                    await SendMaintenanceNoticeAsync(session, state, countdownSeconds: 0, _maintenanceReason, packet.MessageId)
                        .ConfigureAwait(false);
                    await session.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                    return;
                }

                // 若启用了边缘登录削峰与有序排队：尝试立即放行，否则零后端开销进入优先级队列
                var admission = _admissionController;
                if (admission is not null)
                {
                    if (admission.TryAdmitImmediately())
                    {
                        try
                        {
                            await CompleteAuthAsync(session, packet.MessageId, packet.Payload).ConfigureAwait(false);
                        }
                        finally
                        {
                            admission.CompleteInFlightAdmission();
                        }
                        return;
                    }

                    var priority = _options.QueuePriorityResolver?.Invoke(session, packet.Payload) ?? 0;
                    if (admission.TryEnqueue(
                            session,
                            packet.MessageId,
                            packet.PayloadSpan,
                            priority,
                            out var pos,
                            out var total,
                            out var estWaitSec))
                    {
                        await LoginAdmissionController.SendQueueStatusAsync(
                            session,
                            LoginQueueState.Queued,
                            pos,
                            total,
                            estWaitSec,
                            packet.MessageId).ConfigureAwait(false);
                    }
                    else
                    {
                        await LoginAdmissionController.SendQueueStatusAsync(
                            session,
                            LoginQueueState.FullRejected,
                            0,
                            total,
                            0,
                            packet.MessageId).ConfigureAwait(false);
                        await session.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                    }

                    return;
                }

                await CompleteAuthAsync(session, packet.MessageId, packet.Payload).ConfigureAwait(false);
                return;
            }

            case GatewayProtoIds.QueueCancelReq:
            {
                _admissionController?.Remove(session.SessionId);
                await LoginAdmissionController.SendQueueStatusAsync(
                    session,
                    LoginQueueState.Cancelled,
                    0,
                    _admissionController?.QueuedCount ?? 0,
                    0,
                    packet.MessageId).ConfigureAwait(false);
                return;
            }

            case GatewayProtoIds.ReconnectReq:
            {
                // 与 AuthReq 对称：禁止在已鉴权连接（含已绑定的副通道）上发起重连，杜绝覆盖在线加密上下文与角色路由
                if (session.IsAuthenticated)
                {
                    Metrics.OnReplayDropped();
                    LogReplayDropSampled(session, "DuplicateReconnectReq", packet.ProtoId, packet.MessageId);
                    await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                    return;
                }

                // 宽限期内断线无缝重连请求格式：[0..8] roleId 大端, [8..24] reconnectToken (16 字节)
                var ok = false;
                HeldSessionRecord? held = null;
                if (_holdManager is not null && packet.PayloadSpan.Length >= 8 + SessionHoldManager.TokenLength)
                {
                    var roleId = BinaryPrimitives.ReadInt64BigEndian(packet.PayloadSpan[0..8]);
                    var tokenSpan = packet.PayloadSpan.Slice(8, SessionHoldManager.TokenLength);
                    if (_holdManager.TryClaim(roleId, tokenSpan, out held) && held is not null)
                    {
                        ok = true;
                    }
                }

                var newRouteVersion = ok ? held!.RouteVersion + 1 : 0;
                var restoredSeed = ok ? held!.CryptoSeed : 0u;
                var restoredEpoch = ok ? (held!.KeyEpoch == 0 ? 1u : held!.KeyEpoch) : 0u;
                var newReconnectToken = ok ? SessionHoldManager.GenerateToken() : new byte[SessionHoldManager.TokenLength];

                // 先绑定会话状态与角色路由，再以强制明文发送重连应答（消除客户端收到 ReconnectRes 后立即发包或查询时的多核微秒竞态）：
                // 状态 0/1（25 字节）：[0] 状态, [1..5] newRouteVersion 大端, [5..9] restoredCryptoSeed 大端, [9..25] rotatedReconnectToken (16 字节)
                // 状态 2（37 字节）：[0]=2, [1..5] newRouteVersion, [5..25] HKDF 掩码 seed+token, [25..29] keyEpoch 大端, [29..37] 8 字节密钥确认标签
                GatewaySession? kicked = null;
                if (ok && held is not null)
                {
                    session.PlayerId = held.PlayerId;
                    session.RoleId = held.RoleId;
                    session.SetActiveCrypto(held.SessionKey, held.CryptoSeed, restoredEpoch);
                    session.ReconnectToken = newReconnectToken;
                    session.RestoreReplayWindow(held.ReplayWindow);
                    session.OutboundSequence = held.OutboundSequence;
                    session.CurrentSceneId = held.CurrentSceneId;
                    session.CurrentSceneKey = held.CurrentSceneKey;
                    session.BattleNodeId = held.BattleNodeId;
                    session.RouteVersion = newRouteVersion;
                    session.IsAuthenticated = true;
                    kicked = Sessions.BindRole(held.RoleId, session);
                }

                try
                {
                    ValueTask reconnReply;
                    {
                        var useHkdfMask = ok && held is not null && held.SessionKey.Length == AesGcmPacketCipher.KeyBytes;
                        Span<byte> resBuf = stackalloc byte[PixiuSecurityPrimitives.ReconnectResponseSealedBytes];
                        var resLen = useHkdfMask
                            ? PixiuSecurityPrimitives.ReconnectResponseSealedBytes
                            : PixiuSecurityPrimitives.ReconnectResponseLegacyBytes;
                        // 0 = 失败, 1 = 传统明文应答, 2 = AEAD 掩码应答（seed 与新 reconnectToken 均经 HKDF-SHA256 掩码，绝不明文上网；
                        // 并携带网关暂存密钥代际号与密钥确认标签，客户端据此识别 Rekey 与断线交错导致的新旧密钥错位）
                        resBuf[0] = !ok ? (byte)0 : (useHkdfMask ? (byte)2 : (byte)1);
                        BinaryPrimitives.WriteInt32BigEndian(resBuf[1..5], newRouteVersion);
                        BinaryPrimitives.WriteUInt32BigEndian(resBuf[5..9], restoredSeed);
                        newReconnectToken.CopyTo(resBuf[9..25]);

                        if (useHkdfMask)
                        {
                            PixiuSecurityPrimitives.SealReconnectResponse(
                                held!.SessionKey,
                                restoredSeed,
                                restoredEpoch,
                                held.RoleId,
                                resBuf);
                        }

                        reconnReply = session.SendPlaintextControlPacketAsync(GatewayProtoIds.ReconnectRes, packet.MessageId, resBuf[..resLen]);
                    }

                    await reconnReply.ConfigureAwait(false);
                }
                catch
                {
                    // 若回包因对端断线失败，撤销预绑定并把原 held 归还宽限期池，避免角色变永久幽灵
                    if (ok && held is not null)
                    {
                        session.IsAuthenticated = false;
                        session.RoleId = 0;
                        session.PlayerId = 0;
                        session.ReconnectToken = [];
                        session.SetActiveCrypto([], 0u, 0u);
                        session.RestoreReplayWindow(default);
                        Sessions.TryUnbindRole(held.RoleId, session);
                        _holdManager?.TryRestoreHeld(held);
                    }

                    throw;
                }

                if (ok && held is not null)
                {
                    Metrics.OnSessionResumed();
                    if (kicked is not null)
                    {
                        _holdManager?.RemoveIfSession(held.RoleId, kicked.SessionId);
                        await kicked.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                    }

                    if (_lifecycleObserver is not null)
                    {
                        await _lifecycleObserver.OnSessionResumedAsync(session, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                else
                {
                    await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                }

                return;
            }

            case GatewayProtoIds.BindSideChannelReq:
            {
                // 双通道强鉴权握手：将不可靠 UDP 副通道绑定至已通过鉴权的 TCP/KCP 可靠主通道会话。
                // 载荷格式：[0..8] roleId 大端, [8..24] reconnectToken (16 字节高熵密钥，使用常量时间比较防侧信道)
                var ok = false;
                GatewaySession? previousSide = null;
                if (session.Protocol == TransportProtocol.Udp && packet.PayloadSpan.Length >= 8 + SessionHoldManager.TokenLength)
                {
                    var roleId = BinaryPrimitives.ReadInt64BigEndian(packet.PayloadSpan[0..8]);
                    var tokenSpan = packet.PayloadSpan.Slice(8, SessionHoldManager.TokenLength);

                    if (Sessions.TryGetByRoleId(roleId, out var primary) &&
                        primary is { IsAuthenticated: true, IsConnected: true, IsSideChannel: false } &&
                        primary.Protocol != TransportProtocol.Udp &&
                        primary.ReconnectToken.Length == SessionHoldManager.TokenLength &&
                        CryptographicOperations.FixedTimeEquals(primary.ReconnectToken, tokenSpan))
                    {
                        previousSide = primary.AttachUnreliableChannel(session);
                        Metrics.OnSideChannelBound();
                        ok = true;
                    }
                }

                // 使用当前加密种子回包（若绑定成功则已同步主会话的 CryptoSeed，客户端借此确认副通道加密状态一致）
                ValueTask bindReplyTask;
                {
                    Span<byte> resBuf = stackalloc byte[1];
                    resBuf[0] = ok ? (byte)1 : (byte)0;
                    bindReplyTask = session.SendPacketAsync(GatewayProtoIds.BindSideChannelRes, packet.MessageId, resBuf);
                }

                await bindReplyTask.ConfigureAwait(false);

                if (previousSide is { IsConnected: true })
                {
                    await previousSide.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                }

                if (!ok)
                {
                    await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                }

                return;
            }

            case GatewayProtoIds.RekeyAck:
            {
                // 客户端使用新代际密钥加密发送 RekeyAck：[0..4] ackedKeyEpoch 大端
                var committed = false;
                if (packet.PayloadSpan.Length >= 4)
                {
                    var ackedEpoch = BinaryPrimitives.ReadUInt32BigEndian(packet.PayloadSpan[..4]);
                    committed = session.TryCommitPendingRekey(ackedEpoch, packet.MessageId);
                }

                if (committed)
                {
                    Metrics.OnSessionRekeyed();
                }
                else
                {
                    Metrics.OnReplayDropped();
                    LogReplayDropSampled(session, "RekeyAckInvalidEpoch", packet.ProtoId, packet.MessageId, session.UsedPendingKeyForLastPacket);
                    await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                }

                return;
            }

            default:
                if (_localHandler is not null)
                {
                    await _localHandler.HandleLocalAsync(session, packet, CancellationToken.None).ConfigureAwait(false);
                }
                break;
        }
    }

    /// <summary>
    /// 执行真正的业务鉴权、下发 <see cref="GatewayProtoIds.AuthRes"/> 并绑定角色会话（供直接放行与队列唤醒共用）。
    /// </summary>
    private async ValueTask CompleteAuthAsync(GatewaySession session, uint messageId, ReadOnlyMemory<byte> payload)
    {
        AuthResult auth;
        if (_authenticator is not null)
        {
            auth = await _authenticator.AuthenticateAsync(session, payload, CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (_options.AllowInsecureDevAuth)
        {
            var span = payload.Span;
            var roleId = span.Length >= 8
                ? BinaryPrimitives.ReadInt64BigEndian(span[..8])
                : session.SessionId;
            var seed = (uint)Random.Shared.Next(1, int.MaxValue);
            auth = new AuthResult(true, roleId, roleId, seed, "default:1:1", "battle-1", 100001);
        }
        else
        {
            auth = new AuthResult(false, 0, 0, 0);
        }

        var reconnectToken = auth.Success ? SessionHoldManager.GenerateToken() : new byte[SessionHoldManager.TokenLength];

        GatewaySession? kicked = null;
        if (auth.Success)
        {
            if (session.RoleId != 0 && session.RoleId != auth.RoleId)
            {
                Sessions.TryUnbindRole(session.RoleId, session);
            }

            session.PlayerId = auth.PlayerId;
            session.RoleId = auth.RoleId;
            session.SetActiveCrypto(auth.SessionKey ?? [], auth.CryptoSeed, epoch: 1u);
            session.ReconnectToken = reconnectToken;
            session.CurrentSceneId = auth.InitialSceneId;
            session.CurrentSceneKey = auth.InitialSceneKey;
            session.BattleNodeId = auth.InitialBattleNodeId;
            session.IsAuthenticated = true;

            kicked = Sessions.BindRole(auth.RoleId, session);
            _holdManager?.Remove(auth.RoleId);
        }

        // AuthRes 线上二进制格式：
        // - 传统 29 字节：[0] ok, [1..9] roleId BE, [9..13] cryptoSeed BE, [13..29] reconnectToken (16B)
        // - ECDH P-256 前向安全模式（共 93 字节）：[0] ok, [1..9] roleId BE, [9..13] 0 (种子绝不明文上网),
        //   [13..29] (reconnectToken XOR HKDF掩码，重连令牌绝不明文上网), [29..93] 服务端 64B 临时 P-256 公钥
        ValueTask authSendTask;
        if (auth.Success && auth.ServerEphemeralPublicKey is { Length: PixiuSecurityPrimitives.P256PublicKeyBytes } serverPub)
        {
            Span<byte> resBuf = stackalloc byte[29 + PixiuSecurityPrimitives.P256PublicKeyBytes];
            resBuf[0] = 1;
            BinaryPrimitives.WriteInt64BigEndian(resBuf[1..9], auth.RoleId);
            BinaryPrimitives.WriteUInt32BigEndian(resBuf[9..13], 0u);
            var mask = auth.ReconnectTokenMask;
            for (var i = 0; i < SessionHoldManager.TokenLength; i++)
            {
                resBuf[13 + i] = mask is { Length: >= SessionHoldManager.TokenLength }
                    ? (byte)(reconnectToken[i] ^ mask[i])
                    : reconnectToken[i];
            }
            serverPub.CopyTo(resBuf.Slice(29, PixiuSecurityPrimitives.P256PublicKeyBytes));
            authSendTask = session.SendPlaintextControlPacketAsync(GatewayProtoIds.AuthRes, messageId, resBuf);
        }
        else
        {
            Span<byte> resBuf = stackalloc byte[29];
            resBuf[0] = auth.Success ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt64BigEndian(resBuf[1..9], auth.RoleId);
            BinaryPrimitives.WriteUInt32BigEndian(resBuf[9..13], auth.CryptoSeed);
            reconnectToken.CopyTo(resBuf[13..29]);
            authSendTask = session.SendPlaintextControlPacketAsync(GatewayProtoIds.AuthRes, messageId, resBuf);
        }

        await authSendTask.ConfigureAwait(false);

        if (auth.Success)
        {
            if (kicked is not null)
            {
                await kicked.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
            }
        }
        else
        {
            await session.CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 将网关切换至维护模式：普通玩家登录将被拒绝并收到维护提示，命中 <see cref="GatewayOptions.MaintenanceWhitelistResolver"/> 的白名单账号照常放行验收；
    /// 同时 <c>/health</c> 切换为非健康状态以便负载均衡自动摘流。
    /// </summary>
    public void EnterMaintenance(string? reason = null)
    {
        if (!string.IsNullOrEmpty(reason)) _maintenanceReason = reason;
        Volatile.Write(ref _serviceState, (int)GatewayServiceState.Maintenance);
    }

    /// <summary>
    /// 恢复网关为正常对外开放状态（<see cref="GatewayServiceState.Open"/>），<c>/health</c> 自动恢复 200 healthy。
    /// </summary>
    public void ResumeOpen() => Volatile.Write(ref _serviceState, (int)GatewayServiceState.Open);

    /// <summary>
    /// 主动对指定在线角色会话发起一次透明 AEAD 会话密钥轮换（<see cref="GatewayProtoIds.RekeyNotify"/> -> <see cref="GatewayProtoIds.RekeyAck"/>）。
    /// 当会话未启用 AEAD 或已有进行中的轮换时返回 <see langword="false"/>。
    /// </summary>
    public ValueTask<bool> TriggerSessionRekeyAsync(long roleId, CancellationToken ct = default)
    {
        if (!Sessions.TryGetByRoleId(roleId, out var session) || session is null)
        {
            return ValueTask.FromResult(false);
        }

        return TriggerSessionRekeyAsync(session, ct);
    }

    private static void FireAndForgetRekey(GatewaySession session) => _ = TriggerSessionRekeyAsync(session);

    internal static async ValueTask<bool> TriggerSessionRekeyAsync(GatewaySession session, CancellationToken ct = default)
    {
        if (!session.TryBeginRekey(out var nextEpoch, out var rekeySalt16))
        {
            return false;
        }

        try
        {
            var payload = new byte[4 + PixiuSecurityPrimitives.RekeySaltBytes];
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), nextEpoch);
            rekeySalt16.CopyTo(payload.AsSpan(4));
            await session.SendPacketAsync(GatewayProtoIds.RekeyNotify, 0u, payload, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            session.AbortPendingRekey();
            return false;
        }
    }

    /// <summary>
    /// 在运行时无损热应用 <see cref="PixiuGatewayNodeConfig"/> 中的动态运营配置（不中断已在线玩家连接）：
    /// 包括维护模式开关与公告文案、维护白名单 IP 集合、最大在线人数上限、平滑放行速率与登录队列容量。
    /// </summary>
    /// <remarks>
    /// 注意：监听端口号、绑定 IP、分片数量等属于静态拓扑配置，需重启节点生效；
    /// 若网关当前已处于 <see cref="GatewayServiceState.Draining"/> 停服排空阶段，则不会回退服务状态。
    /// </remarks>
    public void ApplyDynamicConfig(PixiuGatewayNodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_dynamicConfigLock)
        {
            // 1. 热更新维护白名单 IP 与维护开关（Draining 状态下保持停服单向不可逆）
            _dynamicWhitelistIps = config.MaintenanceWhitelistIps.Count > 0
                ? new HashSet<string>(config.MaintenanceWhitelistIps, StringComparer.OrdinalIgnoreCase)
                : null;

            if (ServiceState != GatewayServiceState.Draining)
            {
                if (config.InitialMaintenance)
                {
                    EnterMaintenance(config.MaintenanceReason);
                }
                else
                {
                    if (!string.IsNullOrEmpty(config.MaintenanceReason))
                    {
                        _maintenanceReason = config.MaintenanceReason;
                    }
                    ResumeOpen();
                }
            }

            // 2. 热更新登录削峰与排队容量（支持从无限制直接热开启排队上限）
            UpdateLoginAdmissionLimitsLocked(
                config.MaxOnlineRoles,
                config.MaxAdmissionsPerSecond,
                config.AdmissionBurst,
                config.MaxLoginQueueSize,
                config.QueueStatusPushIntervalMs);
        }
    }

    /// <summary>
    /// 在运行时无损调整网关登录排队容量与平滑放行速率（支持从 0 热启用排队阀门，无需重启）。
    /// </summary>
    public void UpdateLoginAdmissionLimits(
        int maxOnlineRoles,
        double maxAdmissionsPerSecond,
        double admissionBurst = 10,
        int maxLoginQueueSize = 5_000)
    {
        lock (_dynamicConfigLock)
        {
            UpdateLoginAdmissionLimitsLocked(
                maxOnlineRoles,
                maxAdmissionsPerSecond,
                admissionBurst,
                maxLoginQueueSize,
                _options.QueueStatusPushIntervalMs);
        }
    }

    private void UpdateLoginAdmissionLimitsLocked(
        int maxOnlineRoles,
        double maxAdmissionsPerSecond,
        double admissionBurst,
        int maxLoginQueueSize,
        int queueStatusPushIntervalMs)
    {
        var admission = _admissionController;
        if (admission is not null)
        {
            admission.UpdateLimits(maxOnlineRoles, maxAdmissionsPerSecond, admissionBurst, maxLoginQueueSize);
        }
        else if (maxOnlineRoles > 0 || maxAdmissionsPerSecond > 0)
        {
            _options.MaxOnlineRoles = maxOnlineRoles;
            _options.MaxAdmissionsPerSecond = maxAdmissionsPerSecond;
            _options.AdmissionBurst = admissionBurst;
            _options.MaxLoginQueueSize = maxLoginQueueSize;
            _options.QueueStatusPushIntervalMs = queueStatusPushIntervalMs;

            var created = new LoginAdmissionController(
                _options,
                getOnlineRoles: () => Sessions.AuthenticatedRoleCount,
                admitCallback: CompleteAuthAsync,
                metrics: Metrics,
                logger: _logger);
            if (_started)
            {
                created.Start();
            }

            _admissionController = created;
        }
    }

    private bool IsMaintenanceWhitelisted(GatewaySession session, ReadOnlyMemory<byte> authPayload)
    {
        var dynamicIps = _dynamicWhitelistIps;
        if (dynamicIps is not null && session.RemoteEndPoint is IPEndPoint ipEp)
        {
            var ipStr = ipEp.Address.IsIPv4MappedToIPv6
                ? ipEp.Address.MapToIPv4().ToString()
                : ipEp.Address.ToString();
            if (dynamicIps.Contains(ipStr))
            {
                return true;
            }
        }

        return _options.MaintenanceWhitelistResolver?.Invoke(session, authPayload) ?? false;
    }

    /// <summary>
    /// 编码并向目标会话发送 <see cref="GatewayProtoIds.MaintenanceNoticePush"/> 维护/停服倒计时通知帧。
    /// </summary>
    public static ValueTask SendMaintenanceNoticeAsync(
        GatewaySession session,
        GatewayServiceState state,
        int countdownSeconds,
        string reason,
        uint messageId = 0,
        CancellationToken cancellationToken = default)
    {
        var reasonBytes = string.IsNullOrEmpty(reason) ? [] : Encoding.UTF8.GetBytes(reason);
        var buf = new byte[5 + reasonBytes.Length];
        buf[0] = (byte)state;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), Math.Max(0, countdownSeconds));
        if (reasonBytes.Length > 0)
        {
            reasonBytes.CopyTo(buf.AsSpan(5));
        }
        return session.SendPacketAsync(GatewayProtoIds.MaintenanceNoticePush, messageId, buf, cancellationToken);
    }

    /// <summary>
    /// 执行生产级优雅停服排空流程：
    /// 1) 切入 <see cref="GatewayServiceState.Draining"/>（摘除 <c>/health</c> 流量、拒绝新登录）；
    /// 2) 向所有在线玩家广播停服倒计时 <see cref="GatewayProtoIds.MaintenanceNoticePush"/>；
    /// 3) 等待在线玩家自然退出（直至在线归 0 或到达 <paramref name="graceTimeout"/>）；
    /// 4) 执行 <paramref name="beforeTransportStop"/> 业务落盘刷空钩子（如 <c>WriteBehindStore</c> / <c>FileWalOutbox</c>）；
    /// 5) 优雅关闭全部剩余连接并停止网关。
    /// </summary>
    public async ValueTask DrainAndStopAsync(
        TimeSpan graceTimeout,
        string reason = "Server shutting down for maintenance",
        Func<CancellationToken, ValueTask>? beforeTransportStop = null,
        CancellationToken ct = default)
    {
        _maintenanceReason = reason;
        Volatile.Write(ref _serviceState, (int)GatewayServiceState.Draining);

        var countdownSec = Math.Max(0, (int)Math.Ceiling(graceTimeout.TotalSeconds));
        var onlineSessions = Sessions.SnapshotAuthenticatedSessions();
        if (onlineSessions.Count > 0)
        {
            using var noticeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            noticeCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await Parallel.ForEachAsync(
                    onlineSessions,
                    new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = noticeCts.Token },
                    async (s, token) =>
                    {
                        if (!s.IsConnected) return;
                        try
                        {
                            await SendMaintenanceNoticeAsync(s, GatewayServiceState.Draining, countdownSec, reason, cancellationToken: token)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            // 忽略排空通知期间对端断线、发送超时或限时裁剪
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 总停服公告发送预算已耗尽，立即放行进入后续停服排空与 beforeTransportStop 刷盘钩子
            }
        }

        // 等待在线玩家自然下线直至归零或宽限超时
        if (graceTimeout > TimeSpan.Zero && Sessions.AuthenticatedRoleCount > 0)
        {
            var deadline = DateTime.UtcNow + graceTimeout;
            while (Sessions.AuthenticatedRoleCount > 0 && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        // 停服前强制执行业务刷盘与 WAL 排空钩子
        if (beforeTransportStop is not null)
        {
            await beforeTransportStop(ct).ConfigureAwait(false);
        }

        // 关闭仍滞留的在线连接并执行标准停机
        var remaining = Sessions.SnapshotAuthenticatedSessions();
        for (var i = 0; i < remaining.Count; i++)
        {
            try { await remaining[i].CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false); } catch { }
        }

        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 优雅停止登录排队控制器、监控 HTTP 服务、指标采样器、底层传输监听器以及分片下行调度器。
    /// </summary>
    /// <returns>表示全部组件停止完成的异步任务。</returns>
    public async ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        var sweepCts = Interlocked.Exchange(ref _holdSweepCts, null);
        if (sweepCts is not null)
        {
            try { sweepCts.Cancel(); } catch { }
            if (_holdSweepTask is not null)
            {
                try { await _holdSweepTask.ConfigureAwait(false); } catch { }
            }
            sweepCts.Dispose();
        }

        if (_admissionController is not null)
        {
            await _admissionController.DisposeAsync().ConfigureAwait(false);
        }

        if (_monitoringServer is not null)
        {
            await _monitoringServer.StopAsync().ConfigureAwait(false);
        }

        await MetricsSampler.DisposeAsync().ConfigureAwait(false);
        await _transportServer.StopAsync().ConfigureAwait(false);
        await Outbound.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 异步释放网关服务端占用的全部网络与后台调度资源，等价于调用 <see cref="StopAsync"/>。
    /// </summary>
    /// <returns>表示异步释放完成的任务。</returns>
    public ValueTask DisposeAsync() => StopAsync();

    private async Task RunHoldExpirySweepLoopAsync(CancellationToken ct)
    {
        if (_holdManager is null)
        {
            return;
        }

        // 按宽限期 1/3 周期巡检过期会话（钳制在 50ms–5000ms），兼顾及时释放过期资产与低 CPU 开销
        var intervalMs = Math.Clamp((long)(_options.ReconnectGraceSeconds * 1000.0 / 3.0), 50, 5_000);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var expired = _holdManager.DrainExpired();
                for (var i = 0; i < expired.Count; i++)
                {
                    var held = expired[i];
                    if (Sessions.TryGetByRoleId(held.RoleId, out var active) && active is { IsConnected: true })
                    {
                        continue;
                    }

                    if (_lifecycleObserver is not null)
                    {
                        try
                        {
                            await _lifecycleObserver.OnHeldSessionExpiredAsync(held, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[Gateway] OnHeldSessionExpiredAsync failed for role {RoleId}.", held.RoleId);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 输出单会话限频采样后的防重放拦截诊断日志（前 5 次必打，之后每 5 秒最多采样 1 条并附带期间抑制数，
    /// 同时输出当前滑动窗口高水位序号 <c>WindowMaxSeq</c>，兼顾零盲猜排障与抗日志洪水攻击）。
    /// </summary>
    private void LogReplayDropSampled(
        GatewaySession session,
        string reason,
        ushort protoId,
        uint messageId,
        bool usedPendingKey = false)
    {
        if (!_logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        if (!session.TryAcquireReplayLogSlot(usedPendingKey, out var windowMaxSeq, out var suppressed))
        {
            return;
        }

        _logger.LogWarning(
            "[Gateway][ReplayDrop] Reason={Reason}, RoleId={RoleId}, SessionId={SessionId}, Protocol={Protocol}, Side={IsSide}, ProtoId={ProtoId}, MsgId={MsgId}, WindowMaxSeq={WindowMaxSeq}, Suppressed={Suppressed}",
            reason,
            session.RoleId,
            session.SessionId,
            session.Protocol,
            session.IsSideChannel,
            protoId,
            messageId,
            windowMaxSeq,
            suppressed);
    }
}
