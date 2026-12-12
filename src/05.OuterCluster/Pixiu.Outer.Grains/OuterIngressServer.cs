using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Pixiu.Cluster;
using Pixiu.InternalRpc;
using Pixiu.Observability;
using Pixiu.Outer.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;

namespace Pixiu.Outer.Grains;

/// <summary>
/// 高吞吐 Orleans 10 Silo 侧 <c>InternalRpc</c> 接入服务端，将 NativeAOT 边缘网关与战斗服桥接进入 Orleans Actor 集群，
/// 实现边缘节点完全零 <c>Orleans.Client</c> 依赖解耦。
/// </summary>
/// <remarks>
/// 收包主循环立即拷贝载荷并归还池化帧，再以并发异步任务派发至目标 Grain，确保多路复用在同一条 TCP 长连接上的众多玩家互不产生队头阻塞（HOL Blocking）。
/// 同时实现 <see cref="IOuterGatewayPushSink"/>，支持本地直连发送以及在找不到本机网关连接时记录告警并执行跨 Silo 转发路由。
/// </remarks>
public sealed class OuterIngressServer : IOuterGatewayPushSink, IAsyncDisposable
{
    /// <summary>业务自定义外围控制面 RPC 允许注册的最小编号（<c>1..999</c> 保留给框架内置 <c>OuterRpcIds</c>）。</summary>
    public const ushort CustomRpcMinId = 1000;

    private const string RelayPeerPrefix = "__silo-relay:";

    private readonly IGrainFactory _grains;
    private readonly InternalRpcServer _rpcServer;
    private readonly string _siloNodeId;
    private readonly string _advertisedHost;
    private readonly ILogger _logger;
    private readonly bool _enableClusterDirectoryRegistration;
    private readonly TimeSpan _heartbeatInterval;
    private readonly IOnlineRoleTracker? _onlineRoleTracker;
    private readonly ConcurrentDictionary<string, byte> _registeredGateways = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InternalRpcClient> _relayClients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ushort, CustomInternalRpcHandler> _customRpcHandlers = new();
    private volatile CustomInternalRpcHandler? _fallbackCustomRpcHandler;
    private readonly SemaphoreSlim _relayConnectLock = new(1, 1);
    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;

    private long _packetsDispatched;
    private long _rpcsHandled;
    private long _pushesSent;
    private long _settlementsCommitted;
    private long _localPeerMissWarnings;
    private long _crossSiloRelaysSent;
    private long _crossSiloRelaysDelivered;
    private long _pushesDroppedGatewayNotFound;
    private int _disposed;

    /// <summary>当前 Silo 入口节点唯一标识。</summary>
    public string SiloNodeId => _siloNodeId;

    /// <summary>内部 RPC 接入服务端实际绑定的本地监听端点。</summary>
    public IPEndPoint? BoundEndPoint => _rpcServer.BoundEndPoint;

    /// <summary>累计派发至 <see cref="ISessionAnchorGrain"/> 的外围业务玩家数据包总数。</summary>
    public long PacketsDispatched => Volatile.Read(ref _packetsDispatched);

    /// <summary>累计处理的控制面与 WAL 结算内部 RPC 请求总数。</summary>
    public long RpcsHandled => Volatile.Read(ref _rpcsHandled);

    /// <summary>累计向各边缘网关发出的下行单播与组播推送帧总数。</summary>
    public long PushesSent => Volatile.Read(ref _pushesSent);

    /// <summary>累计经由 <see cref="ISettlementConsumerGrain"/> 确认提交的战斗 WAL 结算事件总条数。</summary>
    public long SettlementsCommitted => Volatile.Read(ref _settlementsCommitted);

    /// <summary>推送时因本机未持有目标网关连接而触发告警与跨 Silo 转发检查的累计次数。</summary>
    public long LocalPeerMissWarnings => Volatile.Read(ref _localPeerMissWarnings);

    /// <summary>本机未命中网关后成功通过跨 Silo 中继转发给目标 Silo 的累计次数。</summary>
    public long CrossSiloRelaysSent => Volatile.Read(ref _crossSiloRelaysSent);

    /// <summary>本机作为中继接收端成功投递跨 Silo 推送帧至本地网关的累计次数。</summary>
    public long CrossSiloRelaysDelivered => Volatile.Read(ref _crossSiloRelaysDelivered);

    /// <summary>无论本地还是跨 Silo 均无法找到目标网关而最终丢弃的推送累计次数。</summary>
    public long PushesDroppedGatewayNotFound => Volatile.Read(ref _pushesDroppedGatewayNotFound);

    /// <summary>可选的 Silo 进程内零激活在线玩家追踪器。</summary>
    public IOnlineRoleTracker? OnlineRoleTracker => _onlineRoleTracker;

    /// <summary>
    /// 初始化外围集群 Silo 侧内部 RPC 接入服务端。
    /// </summary>
    /// <param name="listenEndPoint">内部 RPC 监听 IP 与端口（端口传 0 可由系统分配临时端口）。</param>
    /// <param name="grains">Orleans <see cref="IGrainFactory"/> 实例，用于按主键寻址各基础 Grain。</param>
    public OuterIngressServer(IPEndPoint listenEndPoint, IGrainFactory grains)
        : this(listenEndPoint, grains, siloNodeId: null)
    {
    }

    /// <summary>
    /// 初始化外围集群 Silo 侧内部 RPC 接入服务端，并显式配置 Silo 节点标识、对外宣告主机、日志、目录心跳周期与在线角色追踪器。
    /// </summary>
    public OuterIngressServer(
        IPEndPoint listenEndPoint,
        IGrainFactory grains,
        string? siloNodeId,
        string? advertisedHost = null,
        ILogger? logger = null,
        bool enableClusterDirectoryRegistration = true,
        TimeSpan? heartbeatInterval = null,
        IOnlineRoleTracker? onlineRoleTracker = null)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        _grains = grains ?? throw new ArgumentNullException(nameof(grains));
        _siloNodeId = string.IsNullOrWhiteSpace(siloNodeId) ? $"outer-{Guid.NewGuid():N}"[..14] : siloNodeId;
        _advertisedHost = ResolveAdvertisedHost(advertisedHost, listenEndPoint);
        _logger = logger ?? NullLogger.Instance;
        _enableClusterDirectoryRegistration = enableClusterDirectoryRegistration;
        var hb = heartbeatInterval ?? TimeSpan.FromSeconds(5);
        _heartbeatInterval = hb < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : hb;
        _onlineRoleTracker = onlineRoleTracker;
        _rpcServer = new InternalRpcServer(
            listenEndPoint,
            OnInternalFrameAsync,
            sendChannelCapacity: 4096,
            sendTimeoutMs: 5_000,
            onPeerClosed: OnPeerClosed);
    }

    private static string ResolveAdvertisedHost(string? advertisedHost, IPEndPoint listenEndPoint)
    {
        if (!string.IsNullOrWhiteSpace(advertisedHost) &&
            advertisedHost is not ("0.0.0.0" or "Any" or "*" or "::"))
        {
            return advertisedHost;
        }

        if (!listenEndPoint.Address.Equals(IPAddress.Any) &&
            !listenEndPoint.Address.Equals(IPAddress.IPv6Any))
        {
            return listenEndPoint.Address.ToString();
        }

        return "127.0.0.1";
    }

    /// <summary>
    /// 注册业务自定义外围控制面 RPC 处理器（支持 <c>rpcId &gt;= 1000</c>；<c>1..999</c> 保留给框架内置 <see cref="OuterRpcIds"/>）。
    /// </summary>
    public void RegisterCustomRpcHandler(ushort rpcId, CustomInternalRpcHandler handler)
    {
        if (rpcId < CustomRpcMinId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rpcId),
                rpcId,
                $"OuterIngressServer custom RPC ID must be >= {CustomRpcMinId} (1..{CustomRpcMinId - 1} are reserved for framework OuterRpcIds).");
        }

        ArgumentNullException.ThrowIfNull(handler);
        _customRpcHandlers[rpcId] = handler;
    }

    /// <summary>
    /// 注销指定编号的业务自定义外围控制面 RPC 处理器。
    /// </summary>
    public bool UnregisterCustomRpcHandler(ushort rpcId) => _customRpcHandlers.TryRemove(rpcId, out _);

    /// <summary>
    /// 设置兜底的业务自定义外围控制面 RPC 处理器（当收到未单独注册且 <c>rpcId &gt;= 1000</c> 的控制面 RPC 时调用；传 <see langword="null"/> 清除）。
    /// </summary>
    public void SetFallbackCustomRpcHandler(CustomInternalRpcHandler? handler) => _fallbackCustomRpcHandler = handler;

    /// <summary>
    /// 启动内部 RPC 监听器，并开启集群目录自注册心跳循环（供动态 Mesh 发现与跨 Silo 转发路由使用）。
    /// </summary>
    public void Start()
    {
        _rpcServer.Start();
        if (_enableClusterDirectoryRegistration && _heartbeatCts is null)
        {
            _heartbeatCts = new CancellationTokenSource();
            _heartbeatTask = RunDirectoryHeartbeatLoopAsync(_heartbeatCts.Token);
        }
    }

    /// <summary>
    /// 优雅停止内部 RPC 监听器、注销目录路由并关闭所有已接入的边缘节点与跨 Silo 中继连接。
    /// </summary>
    /// <returns>表示停止完成的异步任务。</returns>
    public async ValueTask StopAsync()
    {
        var hbCts = Interlocked.Exchange(ref _heartbeatCts, null);
        if (hbCts is not null)
        {
            try { hbCts.Cancel(); } catch { }
            if (_heartbeatTask is not null)
            {
                try { await _heartbeatTask.ConfigureAwait(false); } catch { }
            }
            hbCts.Dispose();
        }

        if (_enableClusterDirectoryRegistration)
        {
            try
            {
                await UnregisterDirectoryStateAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (var kv in _relayClients)
        {
            try { await kv.Value.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _relayClients.Clear();

        await _rpcServer.StopAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask PushSinglePlayerAsync(
        string gatewayNodeId,
        long roleId,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        if (_rpcServer.TryGetPeer(gatewayNodeId, out var conn) && conn is { IsClosed: false })
        {
            Interlocked.Increment(ref _pushesSent);
            return conn.SendFrameAsync(
                InternalFrameKind.PushSinglePlayer,
                protoId,
                messageId,
                roleId,
                sceneId: 0,
                payload.Span,
                flags: 0,
                ct);
        }

        return RelayPushSinglePlayerAsync(gatewayNodeId, roleId, protoId, messageId, payload, ct);
    }

    /// <inheritdoc />
    public ValueTask PushMultiPlayerAsync(
        string gatewayNodeId,
        ReadOnlyMemory<long> roleIds,
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlyMemory<byte> sharedPayload,
        CancellationToken ct = default)
    {
        if (roleIds.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        if (_rpcServer.TryGetPeer(gatewayNodeId, out var conn) && conn is { IsClosed: false })
        {
            Interlocked.Increment(ref _pushesSent);
            return conn.SendMultiPlayerPushAsync(
                protoId,
                messageId,
                sceneId,
                roleIds.Span,
                sharedPayload.Span,
                ct);
        }

        return RelayPushMultiPlayerAsync(gatewayNodeId, roleIds, protoId, messageId, sceneId, sharedPayload, ct);
    }

    private async ValueTask RelayPushSinglePlayerAsync(
        string gatewayNodeId,
        long roleId,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _localPeerMissWarnings);
        _logger.LogWarning(
            "[OuterIngress] Gateway '{GatewayNodeId}' not found on local silo '{SiloNodeId}'; attempting cross-silo relay (protoId={ProtoId}, roleId={RoleId}).",
            gatewayNodeId, _siloNodeId, protoId, roleId);

        if (string.IsNullOrWhiteSpace(gatewayNodeId))
        {
            Interlocked.Increment(ref _pushesDroppedGatewayNotFound);
            return;
        }

        var gwBytes = Encoding.UTF8.GetBytes(gatewayNodeId);
        var req = new byte[2 + 4 + 2 + gwBytes.Length + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), protoId);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(2, 4), messageId);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(6, 2), (ushort)gwBytes.Length);
        gwBytes.CopyTo(req.AsSpan(8));
        if (!payload.IsEmpty)
        {
            payload.Span.CopyTo(req.AsSpan(8 + gwBytes.Length));
        }

        var delivered = await TryRelayAcrossSilosAsync(
            gatewayNodeId,
            OuterRpcIds.RelayPushSinglePlayer,
            roleId,
            sceneId: 0,
            req,
            ct).ConfigureAwait(false);

        if (delivered)
        {
            Interlocked.Increment(ref _crossSiloRelaysSent);
        }
        else
        {
            Interlocked.Increment(ref _pushesDroppedGatewayNotFound);
            _logger.LogWarning(
                "[OuterIngress] Cross-silo push dropped: gateway '{GatewayNodeId}' unreachable locally on '{SiloNodeId}' and across cluster.",
                gatewayNodeId, _siloNodeId);
        }
    }

    private async ValueTask RelayPushMultiPlayerAsync(
        string gatewayNodeId,
        ReadOnlyMemory<long> roleIds,
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlyMemory<byte> sharedPayload,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _localPeerMissWarnings);
        _logger.LogWarning(
            "[OuterIngress] Gateway '{GatewayNodeId}' not found on local silo '{SiloNodeId}'; attempting cross-silo multi-player relay (protoId={ProtoId}, recipients={Count}).",
            gatewayNodeId, _siloNodeId, protoId, roleIds.Length);

        if (string.IsNullOrWhiteSpace(gatewayNodeId))
        {
            Interlocked.Increment(ref _pushesDroppedGatewayNotFound);
            return;
        }

        var gwBytes = Encoding.UTF8.GetBytes(gatewayNodeId);
        var roleSpan = roleIds.Span;
        var req = new byte[2 + 4 + 2 + gwBytes.Length + 2 + roleSpan.Length * 8 + sharedPayload.Length];
        var off = 0;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(off, 2), protoId); off += 2;
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(off, 4), messageId); off += 4;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(off, 2), (ushort)gwBytes.Length); off += 2;
        gwBytes.CopyTo(req.AsSpan(off)); off += gwBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(off, 2), (ushort)Math.Min(roleSpan.Length, ushort.MaxValue)); off += 2;
        for (var i = 0; i < roleSpan.Length && i < ushort.MaxValue; i++)
        {
            BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), roleSpan[i]);
            off += 8;
        }
        if (!sharedPayload.IsEmpty)
        {
            sharedPayload.Span.CopyTo(req.AsSpan(off));
        }

        var delivered = await TryRelayAcrossSilosAsync(
            gatewayNodeId,
            OuterRpcIds.RelayPushMultiPlayer,
            roleId: 0,
            sceneId,
            req,
            ct).ConfigureAwait(false);

        if (delivered)
        {
            Interlocked.Increment(ref _crossSiloRelaysSent);
        }
        else
        {
            Interlocked.Increment(ref _pushesDroppedGatewayNotFound);
            _logger.LogWarning(
                "[OuterIngress] Cross-silo multi-player push dropped: gateway '{GatewayNodeId}' unreachable locally on '{SiloNodeId}' and across cluster.",
                gatewayNodeId, _siloNodeId);
        }
    }

    private async ValueTask<bool> TryRelayAcrossSilosAsync(
        string gatewayNodeId,
        ushort relayRpcId,
        long roleId,
        long sceneId,
        byte[] reqBytes,
        CancellationToken ct)
    {
        try
        {
            var dir = _grains.GetGrain<IClusterDirectoryGrain>(0);
            var routes = await dir.GetGatewayIngressRoutesAsync(gatewayNodeId).ConfigureAwait(false);

            for (var i = 0; i < routes.Length; i++)
            {
                var r = routes[i];
                if (string.Equals(r.SiloNodeId, _siloNodeId, StringComparison.Ordinal)) continue;
                if (await SendRelayToTargetSiloAsync(r.SiloNodeId, r.Host, r.Port, relayRpcId, roleId, sceneId, reqBytes, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }

            // 兜底：若直连路由尚未刷入目录或刚迁移，尝试查询其余健康 OuterSilo 并执行直连探测转发
            var silos = await dir.GetHealthyNodesByRoleAsync((byte)ClusterNodeRole.OuterSilo).ConfigureAwait(false);
            for (var i = 0; i < silos.Length; i++)
            {
                var s = silos[i];
                if (string.Equals(s.NodeId, _siloNodeId, StringComparison.Ordinal)) continue;
                if (await SendRelayToTargetSiloAsync(s.NodeId, s.Host, s.Port, relayRpcId, roleId, sceneId, reqBytes, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[OuterIngress] Cross-silo relay lookup failed on silo '{SiloNodeId}'.", _siloNodeId);
        }

        return false;
    }

    private async ValueTask<bool> SendRelayToTargetSiloAsync(
        string targetSiloId,
        string host,
        int port,
        ushort relayRpcId,
        long roleId,
        long sceneId,
        byte[] reqBytes,
        CancellationToken ct)
    {
        if (port <= 0) return false;

        try
        {
            var client = await GetOrCreateRelayClientAsync(targetSiloId, host, port, ct).ConfigureAwait(false);
            var conn = client?.Connection;
            if (conn is not { IsClosed: false }) return false;

            using var reply = await conn.CallRpcAsync(relayRpcId, roleId, sceneId, reqBytes, timeoutMs: 2000, ct)
                .ConfigureAwait(false);
            return reply.Flags == 1 && reply.PayloadLength > 0 && reply.PayloadSpan[0] == 1;
        }
        catch
        {
            return false;
        }
    }

    private async ValueTask<InternalRpcClient?> GetOrCreateRelayClientAsync(
        string targetSiloId,
        string host,
        int port,
        CancellationToken ct)
    {
        var key = $"{targetSiloId}@{host}:{port}";
        if (_relayClients.TryGetValue(key, out var existing))
        {
            return existing;
        }

        await _relayConnectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_relayClients.TryGetValue(key, out existing))
            {
                return existing;
            }

            var ip = string.IsNullOrWhiteSpace(host) || host is "0.0.0.0" or "Any" or "*"
                ? IPAddress.Loopback
                : (IPAddress.TryParse(host, out var parsed)
                    ? parsed
                    : (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).FirstOrDefault() ?? IPAddress.Loopback);

            var client = new InternalRpcClient(
                $"{RelayPeerPrefix}{_siloNodeId}",
                new IPEndPoint(ip, port),
                static (_, frame) =>
                {
                    frame.Dispose();
                    return ValueTask.CompletedTask;
                },
                autoReconnect: true);

            await client.ConnectAsync(ct).ConfigureAwait(false);
            _relayClients[key] = client;
            return client;
        }
        finally
        {
            _relayConnectLock.Release();
        }
    }

    private async Task RunDirectoryHeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            await ReportSelfHeartbeatAsync(ClusterNodeStatus.Healthy).ConfigureAwait(false);
            using var timer = new PeriodicTimer(_heartbeatInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await ReportSelfHeartbeatAsync(ClusterNodeStatus.Healthy).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机退出
        }
    }

    private async Task ReportSelfHeartbeatAsync(ClusterNodeStatus status)
    {
        var port = BoundEndPoint?.Port ?? 0;
        if (port <= 0) return;

        try
        {
            var dir = _grains.GetGrain<IClusterDirectoryGrain>(0);
            await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                _siloNodeId,
                (byte)ClusterNodeRole.OuterSilo,
                _advertisedHost,
                port,
                (byte)status,
                CpuPercent: 0,
                AvgTickMs: 0,
                ActiveEntities: _registeredGateways.Count,
                ActiveScenes: 0,
                LastHeartbeatUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        }
        catch
        {
            // 测试无目录 Grain 或停机过程中安全忽略
        }
    }

    private async Task UnregisterDirectoryStateAsync()
    {
        try
        {
            var dir = _grains.GetGrain<IClusterDirectoryGrain>(0);
            await dir.SetNodeStatusAsync(_siloNodeId, (byte)ClusterNodeStatus.Unhealthy).ConfigureAwait(false);
            foreach (var gwId in _registeredGateways.Keys)
            {
                await dir.UnregisterGatewayIngressAsync(gwId, _siloNodeId).ConfigureAwait(false);
            }
            _registeredGateways.Clear();
        }
        catch
        {
            // 忽略停机阶段 Orleans Grain 停止引发的异常
        }
    }

    private void OnPeerClosed(InternalRpcConnection conn)
    {
        var peerId = conn.PeerNodeId;
        if (string.IsNullOrWhiteSpace(peerId) ||
            peerId.StartsWith(RelayPeerPrefix, StringComparison.Ordinal))
        {
            return;
        }

        if (!_rpcServer.TryGetPeer(peerId, out _))
        {
            _registeredGateways.TryRemove(peerId, out _);
            _onlineRoleTracker?.MarkGatewayOffline(peerId);
            if (_enableClusterDirectoryRegistration)
            {
                _ = UnregisterPeerRouteSafeAsync(peerId);
            }
        }
    }

    private async Task RegisterPeerRouteSafeAsync(string gatewayNodeId)
    {
        var port = BoundEndPoint?.Port ?? 0;
        if (port <= 0) return;

        try
        {
            _registeredGateways.TryAdd(gatewayNodeId, 0);
            await _grains.GetGrain<IClusterDirectoryGrain>(0)
                .RegisterGatewayIngressAsync(gatewayNodeId, _siloNodeId, _advertisedHost, port)
                .ConfigureAwait(false);
        }
        catch
        {
            // 测试/停机容错
        }
    }

    private async Task UnregisterPeerRouteSafeAsync(string gatewayNodeId)
    {
        try
        {
            await _grains.GetGrain<IClusterDirectoryGrain>(0)
                .UnregisterGatewayIngressAsync(gatewayNodeId, _siloNodeId)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private ValueTask OnInternalFrameAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        // 立即拷贝载荷并释放池化帧，避免并发等待 Orleans Grain 调用期间阻塞 TCP 读循环（消除跨玩家多路复用队头阻塞）
        var kind = frame.Kind;
        var protoId = frame.ProtoId;
        var msgId = frame.MessageId;
        var roleId = frame.RoleId;
        var sceneId = frame.SceneId;
        var traceId = frame.TraceId;
        var peerNodeId = conn.PeerNodeId;
        var payloadCopy = frame.CopyPayload();
        frame.Dispose();

        switch (kind)
        {
            case InternalFrameKind.NodeHandshake:
                if (_enableClusterDirectoryRegistration &&
                    !string.IsNullOrWhiteSpace(peerNodeId) &&
                    !peerNodeId.StartsWith(RelayPeerPrefix, StringComparison.Ordinal))
                {
                    return new ValueTask(RegisterPeerRouteSafeAsync(peerNodeId));
                }
                break;

            case InternalFrameKind.ForwardPlayerPacket:
                _ = DispatchOuterPacketAsync(conn, peerNodeId, roleId, sceneId, protoId, msgId, payloadCopy, traceId);
                break;

            case InternalFrameKind.RpcRequest:
                _ = DispatchRpcAsync(conn, peerNodeId, roleId, sceneId, protoId, msgId, payloadCopy, traceId);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private async Task DispatchOuterPacketAsync(
        InternalRpcConnection conn,
        string gatewayNodeId,
        long roleId,
        long sceneId,
        ushort protoId,
        uint messageId,
        byte[] payload,
        long traceId)
    {
        using var _ = traceId != 0 ? PixiuTraceContext.BeginScope(traceId) : default;
        try
        {
            Interlocked.Increment(ref _packetsDispatched);
            var anchor = _grains.GetGrain<ISessionAnchorGrain>(roleId);
            var response = await anchor.HandleOuterPacketAsync(
                new OuterPacketEnvelope(roleId, gatewayNodeId, protoId, messageId, sceneId, payload, traceId))
                .ConfigureAwait(false);

            if (response.ReplyProtoId != 0 && !conn.IsClosed)
            {
                Interlocked.Increment(ref _pushesSent);
                await conn.SendFrameAsync(
                    InternalFrameKind.PushSinglePlayer,
                    response.ReplyProtoId,
                    messageId,
                    roleId,
                    sceneId,
                    response.ReplyPayload,
                    flags: 0,
                    ct: CancellationToken.None,
                    traceId: traceId).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // 单请求故障隔离边界：记录结构化异常日志（含 TraceId），同时防止个别业务异常波及同连接上的其他玩家
            _logger.LogError(
                ex,
                "[OuterIngress] Unhandled exception dispatching outer packet (protoId={ProtoId}, roleId={RoleId}, msgId={MessageId}, traceId={TraceId}).",
                protoId, roleId, messageId, traceId);
        }
    }

    private async Task DispatchRpcAsync(
        InternalRpcConnection conn,
        string peerNodeId,
        long roleId,
        long sceneId,
        ushort rpcId,
        uint corrId,
        byte[] payload,
        long traceId)
    {
        var responded = false;
        try
        {
            Interlocked.Increment(ref _rpcsHandled);
            byte[] replyBytes;
            byte statusFlags = 1;

            switch (rpcId)
            {
                case OuterRpcIds.BindSession:
                {
                    // 二进制请求格式：[battleNodeId: 2字节长度 + UTF-8][sceneKey: 2字节长度 + UTF-8]
                    var off = 0;
                    var battleNodeId = ReadUtf8(payload, ref off);
                    var sceneKey = ReadUtf8(payload, ref off);
                    var res = await _grains.GetGrain<ISessionAnchorGrain>(roleId)
                        .BindOnlineAsync(peerNodeId, battleNodeId, sceneId, sceneKey)
                        .ConfigureAwait(false);
                    if (res.Accepted)
                    {
                        _onlineRoleTracker?.MarkOnline(roleId, peerNodeId);
                    }
                    replyBytes = EncodeBindResult(res);
                    break;
                }

                case OuterRpcIds.UnbindSession:
                {
                    _onlineRoleTracker?.MarkOffline(roleId, peerNodeId);
                    await _grains.GetGrain<ISessionAnchorGrain>(roleId)
                        .MarkOfflineAsync(peerNodeId)
                        .ConfigureAwait(false);
                    replyBytes = [1];
                    break;
                }

                case OuterRpcIds.NodeHeartbeat:
                {
                    var dto = DecodeClusterNode(payload);
                    await _grains.GetGrain<IClusterDirectoryGrain>(0)
                        .UpsertNodeHeartbeatAsync(dto)
                        .ConfigureAwait(false);
                    replyBytes = [1];
                    break;
                }

                case OuterRpcIds.SelectBestBattleNode:
                {
                    var role = payload.Length > 0 ? payload[0] : (byte)2;
                    var best = await _grains.GetGrain<IClusterDirectoryGrain>(0)
                        .SelectLeastLoadedNodeAsync(role)
                        .ConfigureAwait(false);
                    replyBytes = best is null ? [] : EncodeClusterNode(best);
                    break;
                }

                case OuterRpcIds.RegisterScene:
                {
                    var off = 0;
                    var sceneKey = ReadUtf8(payload, ref off);
                    var battleNodeId = ReadUtf8(payload, ref off);
                    var route = await _grains.GetGrain<IClusterDirectoryGrain>(0)
                        .TryRegisterSceneAsync(sceneId, sceneKey, battleNodeId)
                        .ConfigureAwait(false);
                    replyBytes = route is null ? [] : EncodeSceneRoute(route);
                    break;
                }

                case OuterRpcIds.GetSceneRoute:
                {
                    var route = await _grains.GetGrain<IClusterDirectoryGrain>(0)
                        .GetSceneRouteAsync(sceneId)
                        .ConfigureAwait(false);
                    replyBytes = route is null ? [] : EncodeSceneRoute(route);
                    break;
                }

                case OuterRpcIds.ConsumeSettlementBatch:
                {
                    // 二进制批量请求格式：[count: 4字节大端] 后接 count 条固定 59 字节 SettlementEventDto 记录
                    var events = DecodeSettlementBatch(payload);
                    var consumer = _grains.GetGrain<ISettlementConsumerGrain>(sceneId);
                    var result = await consumer.ConsumeBatchAsync(events).ConfigureAwait(false);
                    Interlocked.Add(ref _settlementsCommitted, result.CommittedEventIds.Length);

                    // 二进制应答格式：[committedCount: 4字节大端][eventId_0: 8字节大端]...[eventId_n: 8字节大端]
                    replyBytes = new byte[4 + result.CommittedEventIds.Length * 8];
                    BinaryPrimitives.WriteInt32BigEndian(replyBytes.AsSpan(0, 4), result.CommittedEventIds.Length);
                    for (var i = 0; i < result.CommittedEventIds.Length; i++)
                    {
                        BinaryPrimitives.WriteInt64BigEndian(replyBytes.AsSpan(4 + i * 8, 8), result.CommittedEventIds[i]);
                    }
                    break;
                }

                case OuterRpcIds.ListNodesByRole:
                {
                    var role = payload.Length > 0 ? payload[0] : (byte)2;
                    var nodes = await _grains.GetGrain<IClusterDirectoryGrain>(0)
                        .GetHealthyNodesByRoleAsync(role)
                        .ConfigureAwait(false);
                    replyBytes = EncodeClusterNodeList(nodes);
                    break;
                }

                case OuterRpcIds.RelayPushSinglePlayer:
                {
                    if (payload.Length < 8)
                    {
                        replyBytes = [0];
                        break;
                    }

                    var targetProtoId = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(0, 2));
                    var targetMsgId = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(2, 4));
                    var off = 6;
                    var gwId = ReadUtf8(payload, ref off);
                    if (_rpcServer.TryGetPeer(gwId, out var targetConn) && targetConn is { IsClosed: false } &&
                        targetConn.TrySendFrame(
                            InternalFrameKind.PushSinglePlayer,
                            targetProtoId,
                            targetMsgId,
                            roleId,
                            sceneId: 0,
                            payload.AsSpan(off),
                            flags: 0))
                    {
                        Interlocked.Increment(ref _pushesSent);
                        Interlocked.Increment(ref _crossSiloRelaysDelivered);
                        replyBytes = [1];
                    }
                    else
                    {
                        replyBytes = [0];
                    }
                    break;
                }

                case OuterRpcIds.RelayPushMultiPlayer:
                {
                    if (payload.Length < 10)
                    {
                        replyBytes = [0];
                        break;
                    }

                    var targetProtoId = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(0, 2));
                    var targetMsgId = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(2, 4));
                    var off = 6;
                    var gwId = ReadUtf8(payload, ref off);
                    if (off + 2 > payload.Length)
                    {
                        replyBytes = [0];
                        break;
                    }

                    var roleCount = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(off, 2));
                    off += 2;
                    if (roleCount == 0 || off + roleCount * 8 > payload.Length)
                    {
                        replyBytes = [0];
                        break;
                    }

                    var rentedRoles = ArrayPool<long>.Shared.Rent(roleCount);
                    try
                    {
                        for (var i = 0; i < roleCount; i++)
                        {
                            rentedRoles[i] = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(off, 8));
                            off += 8;
                        }

                        if (_rpcServer.TryGetPeer(gwId, out var targetConn) && targetConn is { IsClosed: false } &&
                            targetConn.TrySendMultiPlayerPush(
                                targetProtoId,
                                targetMsgId,
                                sceneId,
                                rentedRoles.AsSpan(0, roleCount),
                                payload.AsSpan(off)))
                        {
                            Interlocked.Increment(ref _pushesSent);
                            Interlocked.Increment(ref _crossSiloRelaysDelivered);
                            replyBytes = [1];
                        }
                        else
                        {
                            replyBytes = [0];
                        }
                    }
                    finally
                    {
                        ArrayPool<long>.Shared.Return(rentedRoles);
                    }
                    break;
                }

                default:
                {
                    if (rpcId >= CustomRpcMinId &&
                        (_customRpcHandlers.TryGetValue(rpcId, out var customHandler) ||
                         (customHandler = _fallbackCustomRpcHandler) is not null))
                    {
                        var customReq = new CustomInternalRpcRequest(peerNodeId, rpcId, roleId, sceneId, payload, traceId);
                        var customRes = await customHandler(customReq, CancellationToken.None).ConfigureAwait(false);
                        statusFlags = customRes.Success ? (byte)1 : (byte)0;
                        replyBytes = customRes.Payload.IsEmpty ? [] : customRes.Payload.ToArray();
                    }
                    else
                    {
                        statusFlags = 0;
                        replyBytes = [];
                    }
                    break;
                }
            }

            if (!conn.IsClosed)
            {
                await conn.SendFrameAsync(
                    InternalFrameKind.RpcResponse,
                    rpcId,
                    corrId,
                    roleId,
                    sceneId,
                    replyBytes,
                    flags: statusFlags).ConfigureAwait(false);
            }

            // 仅当正常应答已成功写入发送队列（或连接已关闭无需应答）后才标记，若应答编码/写入本身抛错则仍允许补发一次失败应答
            responded = true;
        }
        catch (Exception ex)
        {
            // 单 RPC 故障隔离边界：记录结构化异常日志（含 TraceId），并在尚未应答时补发一次失败应答，杜绝重复应答
            _logger.LogError(
                ex,
                "[OuterIngress] Unhandled exception dispatching internal RPC (rpcId={RpcId}, peer={Peer}, roleId={RoleId}, sceneId={SceneId}, traceId={TraceId}, responded={Responded}).",
                rpcId, peerNodeId, roleId, sceneId, traceId, responded);

            if (!responded && !conn.IsClosed)
            {
                try
                {
                    await conn.SendFrameAsync(InternalFrameKind.RpcResponse, rpcId, corrId, roleId, sceneId, [], flags: 0)
                        .ConfigureAwait(false);
                }
                catch (Exception sendEx)
                {
                    _logger.LogWarning(
                        sendEx,
                        "[OuterIngress] Failed to send failure response for internal RPC (rpcId={RpcId}, peer={Peer}, corrId={CorrId}).",
                        rpcId, peerNodeId, corrId);
                }
            }
        }
    }

    private static string ReadUtf8(byte[] data, ref int off)
    {
        if (off + 2 > data.Length) return string.Empty;
        var len = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(off, 2));
        off += 2;
        if (len == 0 || off + len > data.Length) return string.Empty;
        var s = Encoding.UTF8.GetString(data, off, len);
        off += len;
        return s;
    }

    private static byte[] EncodeBindResult(SessionBindResult res)
    {
        var prevBytes = Encoding.UTF8.GetBytes(res.PreviousGatewayNodeId);
        var buf = new byte[1 + 4 + 2 + prevBytes.Length];
        buf[0] = res.Accepted ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), res.RouteVersion);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(5, 2), (ushort)prevBytes.Length);
        prevBytes.CopyTo(buf.AsSpan(7));
        return buf;
    }

    private static ClusterNodeDto DecodeClusterNode(byte[] data)
    {
        var off = 0;
        var nodeId = ReadStrictUtf8(data, ref off);
        var host = ReadStrictUtf8(data, ref off);
        if (off + 38 > data.Length)
        {
            throw new InvalidDataException($"ClusterNodeDto payload truncated: need {off + 38} bytes, got {data.Length}.");
        }

        var role = data[off++];
        var status = data[off++];
        var port = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(off, 4)); off += 4;
        var cpu = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(off, 8)); off += 8;
        var tick = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(off, 8)); off += 8;
        var entities = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(off, 4)); off += 4;
        var scenes = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(off, 4)); off += 4;
        var hb = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8));
        return new ClusterNodeDto(nodeId, role, host, port, status, cpu, tick, entities, scenes, hb);
    }

    private static string ReadStrictUtf8(byte[] data, ref int off)
    {
        if (off + 2 > data.Length)
        {
            throw new InvalidDataException($"UTF-8 header truncated at offset {off} (length {data.Length}).");
        }

        var len = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(off, 2));
        off += 2;
        if (off + len > data.Length)
        {
            throw new InvalidDataException($"UTF-8 payload truncated: need {off + len} bytes, got {data.Length}.");
        }

        var s = len == 0 ? string.Empty : Encoding.UTF8.GetString(data, off, len);
        off += len;
        return s;
    }

    private static byte[] EncodeClusterNode(ClusterNodeDto n)
    {
        var idB = Encoding.UTF8.GetBytes(n.NodeId);
        var hostB = Encoding.UTF8.GetBytes(n.Host);
        var buf = new byte[2 + idB.Length + 2 + hostB.Length + 38];
        var off = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), (ushort)idB.Length); off += 2;
        idB.CopyTo(buf.AsSpan(off)); off += idB.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), (ushort)hostB.Length); off += 2;
        hostB.CopyTo(buf.AsSpan(off)); off += hostB.Length;
        buf[off++] = n.Role;
        buf[off++] = n.Status;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(off, 4), n.Port); off += 4;
        BinaryPrimitives.WriteDoubleBigEndian(buf.AsSpan(off, 8), n.CpuPercent); off += 8;
        BinaryPrimitives.WriteDoubleBigEndian(buf.AsSpan(off, 8), n.AvgTickMs); off += 8;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(off, 4), n.ActiveEntities); off += 4;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(off, 4), n.ActiveScenes); off += 4;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(off, 8), n.LastHeartbeatUnixMs);
        return buf;
    }

    private static byte[] EncodeClusterNodeList(ClusterNodeDto[] nodes)
    {
        using var ms = new MemoryStream(64 + nodes.Length * 48);
        Span<byte> len2 = stackalloc byte[2];
        Span<byte> int4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)Math.Min(nodes.Length, ushort.MaxValue));
        ms.Write(len2);

        for (var i = 0; i < nodes.Length && i < ushort.MaxValue; i++)
        {
            var n = nodes[i];
            var idBytes = Encoding.UTF8.GetBytes(n.NodeId);
            var hostBytes = Encoding.UTF8.GetBytes(n.Host);
            BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)idBytes.Length);
            ms.Write(len2);
            ms.Write(idBytes);
            BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)hostBytes.Length);
            ms.Write(len2);
            ms.Write(hostBytes);
            BinaryPrimitives.WriteInt32BigEndian(int4, n.Port);
            ms.Write(int4);
            ms.WriteByte(n.Status);
        }

        return ms.ToArray();
    }

    private static byte[] EncodeSceneRoute(SceneRouteDto r)
    {
        var keyB = Encoding.UTF8.GetBytes(r.SceneKey);
        var nodeB = Encoding.UTF8.GetBytes(r.BattleNodeId);
        var buf = new byte[8 + 2 + keyB.Length + 2 + nodeB.Length + 16];
        var off = 0;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(off, 8), r.SceneId); off += 8;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), (ushort)keyB.Length); off += 2;
        keyB.CopyTo(buf.AsSpan(off)); off += keyB.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), (ushort)nodeB.Length); off += 2;
        nodeB.CopyTo(buf.AsSpan(off)); off += nodeB.Length;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(off, 8), r.OwnerEpoch); off += 8;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(off, 8), r.UpdatedUnixMs);
        return buf;
    }

    private static List<SettlementEventDto> DecodeSettlementBatch(byte[] data)
    {
        if (data.Length < 4) return [];
        var count = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(0, 4));
        var list = new List<SettlementEventDto>(count);
        var off = 4;
        for (var i = 0; i < count && off + 59 <= data.Length; i++)
        {
            var eventId = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var kind = data[off++];
            var sceneId = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var ts = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var actorKind = data[off++];
            var actorId = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var targetKind = data[off++];
            var targetId = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var p1 = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            var p2 = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(off, 8)); off += 8;
            list.Add(new SettlementEventDto(eventId, kind, sceneId, ts, actorKind, actorId, targetKind, targetId, p1, p2));
        }

        return list;
    }

    /// <summary>
    /// 异步释放内部 RPC 服务端、中继锁及其底层监听与连接资源。
    /// </summary>
    /// <returns>表示资源释放完成的异步任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _relayConnectLock.Dispose();
    }
}
