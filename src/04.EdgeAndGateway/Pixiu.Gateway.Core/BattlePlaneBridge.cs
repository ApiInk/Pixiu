using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using Pixiu.InternalRpc;
using Pixiu.Observability;
using Pixiu.Protocol;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 自动服务发现返回的战斗节点描述（用于网关动态建连新增扩容节点与摘除下线节点）。
/// </summary>
public readonly record struct DiscoveredBattleNode(string NodeId, string Host, int Port, byte Status = 1);

/// <summary>
/// 网关侧实时战斗面桥接器，通过多路复用的 <c>Pixiu.InternalRpc</c> 长连接将网关直连至一个或多个独立战斗服。
/// </summary>
/// <remarks>
/// 负责双向上下行联动：上行将玩家战斗包按 <see cref="GatewaySession.BattleNodeId"/> 直传对应战斗节点；
/// 下行接收战斗服推送的 <c>PushSinglePlayer</c> 单播帧与 <c>PushMultiPlayerBatch</c> 组播聚合帧，
/// 并直接注入网关的 <see cref="ShardedOutboundDispatcher"/>（全程零 Orleans Stream 中转开销）。
/// 在组播扇出时，所有目标观察者共享同一份载荷字节数组，极大降低 AOI 广播场景下的堆内存分配。
/// </remarks>
public sealed class BattlePlaneBridge : IBattlePlaneForwarder, IAsyncDisposable
{
    /// <summary>向战斗节点发送业务自定义控制面 RPC 的最小编号（<c>1..100</c> 保留给框架内置 RPC）。</summary>
    public const ushort CustomRpcMinId = 101;

    private readonly string _gatewayId;
    private readonly ConcurrentDictionary<string, InternalRpcClient> _nodes = new();
    private readonly ConcurrentDictionary<string, IPEndPoint> _nodeEndpoints = new();
    private readonly ConcurrentDictionary<string, CircuitBreaker> _nodeBreakers = new();
    private ShardedOutboundDispatcher? _outbound;
    private CancellationTokenSource? _discoveryCts;
    private Task? _discoveryTask;

    private long _forwardedCount;
    private long _circuitBrokenDrops;
    private long _multiPushFramesReceived;
    private long _multiPushRecipientsFannedOut;

    /// <summary>已转发至战斗服的上行玩家数据包累计数量。</summary>
    public long ForwardedCount => Volatile.Read(ref _forwardedCount);

    /// <summary>因目标战斗节点熔断开路而被快速拒绝的数据包累计数量。</summary>
    public long CircuitBrokenDrops => Volatile.Read(ref _circuitBrokenDrops);

    /// <summary>当前已建立连接的战斗节点 ID 列表快照。</summary>
    public IReadOnlyCollection<string> ConnectedBattleNodes => _nodes.Keys.ToArray();

    /// <summary>获取指定战斗节点对应的轻量熔断器实例（用于监控与诊断）。</summary>
    public CircuitBreaker? GetNodeCircuitBreaker(string battleNodeId) =>
        _nodeBreakers.TryGetValue(battleNodeId, out var cb) ? cb : null;

    /// <summary>从战斗服接收到的多人组播聚合帧（<c>PushMultiPlayerBatch</c>）累计数量。</summary>
    public long MultiPushFramesReceived => Volatile.Read(ref _multiPushFramesReceived);

    /// <summary>由多人组播聚合帧在本网关展开扇出的目标接收角色累计人次。</summary>
    public long MultiPushRecipientsFannedOut => Volatile.Read(ref _multiPushRecipientsFannedOut);

    /// <summary>
    /// 初始化战斗面桥接器实例。
    /// </summary>
    /// <param name="gatewayId">当前网关节点唯一标识，握手时将上报给对端战斗服。</param>
    public BattlePlaneBridge(string gatewayId)
    {
        _gatewayId = gatewayId;
    }

    /// <summary>
    /// 绑定网关的分片下行调度器，用于承接来自战斗服的下行推送帧。
    /// </summary>
    /// <param name="outbound">网关下行调度器实例。</param>
    public void AttachOutbound(ShardedOutboundDispatcher outbound) => _outbound = outbound;

    /// <summary>
    /// 异步建立到指定独立战斗节点的 <c>InternalRpc</c> 长连接并注册到路由表。
    /// </summary>
    /// <param name="battleNodeId">战斗节点唯一标识（例如 <c>"battle-1"</c>）。</param>
    /// <param name="endpoint">战斗节点的内部 RPC 监听地址与端口。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示连接建立完成的异步任务。</returns>
    public async Task ConnectBattleNodeAsync(string battleNodeId, IPEndPoint endpoint, CancellationToken ct = default)
    {
        var client = new InternalRpcClient(_gatewayId, endpoint, OnBattleFrameAsync);
        await client.ConnectAsync(ct).ConfigureAwait(false);
        if (_nodes.TryGetValue(battleNodeId, out var old))
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }

        _nodes[battleNodeId] = client;
        _nodeEndpoints[battleNodeId] = endpoint;
        _nodeBreakers.GetOrAdd(battleNodeId, _ => new CircuitBreaker(failureThreshold: 5, openDuration: TimeSpan.FromSeconds(10)));
    }

    /// <summary>
    /// 断开并移除指定战斗节点的内部 RPC 连接（用于战斗服缩容下线）。
    /// </summary>
    public async ValueTask DisconnectBattleNodeAsync(string battleNodeId)
    {
        _nodeEndpoints.TryRemove(battleNodeId, out _);
        _nodeBreakers.TryRemove(battleNodeId, out _);
        if (_nodes.TryRemove(battleNodeId, out var client))
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 按最新发现的健康战斗节点列表执行增量拓扑对账：自动建连新增或变更端口的节点，并摘除已下线节点。
    /// </summary>
    public async ValueTask<(int Connected, int Removed)> SyncTopologyAsync(
        IEnumerable<DiscoveredBattleNode> healthyNodes,
        CancellationToken ct = default)
    {
        var desired = new Dictionary<string, IPEndPoint>(StringComparer.Ordinal);
        foreach (var node in healthyNodes)
        {
            if (string.IsNullOrWhiteSpace(node.NodeId) || node.Port <= 0) continue;
            var ip = string.IsNullOrWhiteSpace(node.Host) ? IPAddress.Loopback : IPAddress.Parse(node.Host);
            desired[node.NodeId] = new IPEndPoint(ip, node.Port);
        }

        var connected = 0;
        var removed = 0;

        foreach (var kv in desired)
        {
            if (_nodeEndpoints.TryGetValue(kv.Key, out var existingEp) && existingEp.Equals(kv.Value) && _nodes.ContainsKey(kv.Key))
            {
                continue;
            }

            try
            {
                await ConnectBattleNodeAsync(kv.Key, kv.Value, ct).ConfigureAwait(false);
                connected++;
            }
            catch
            {
                // 单节点建连失败留待下一轮周期重试，不影响其余战斗节点同步
            }
        }

        foreach (var existingId in _nodes.Keys.ToArray())
        {
            if (!desired.ContainsKey(existingId))
            {
                await DisconnectBattleNodeAsync(existingId).ConfigureAwait(false);
                removed++;
            }
        }

        return (connected, removed);
    }

    /// <summary>
    /// 启动后台战斗服自动服务发现循环（可一行代码对接 <c>OuterPlaneBridge.ListHealthyBattleNodesAsync</c> 实现动态扩缩容）。
    /// </summary>
    public void StartAutoDiscovery(
        Func<CancellationToken, ValueTask<IReadOnlyList<DiscoveredBattleNode>>> discoveryProvider,
        TimeSpan pollInterval)
    {
        ArgumentNullException.ThrowIfNull(discoveryProvider);
        if (_discoveryCts is not null) return;

        var interval = pollInterval < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : pollInterval;
        _discoveryCts = new CancellationTokenSource();
        var ct = _discoveryCts.Token;
        _discoveryTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var nodes = await discoveryProvider(ct).ConfigureAwait(false);
                    await SyncTopologyAsync(nodes, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 发现源临时抖动时保留当前已连拓扑，下轮重试
                }

                try
                {
                    if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 通过内部 RPC 请求将指定角色注册进入目标战斗节点的场景实例。
    /// </summary>
    /// <param name="battleNodeId">目标战斗节点标识。</param>
    /// <param name="sceneId">目标场景实例 ID。</param>
    /// <param name="roleId">进入场景的角色 ID。</param>
    /// <param name="x">角色初始 X 坐标。</param>
    /// <param name="y">角色初始 Y 坐标。</param>
    /// <param name="heading">角色初始朝向角。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若战斗节点成功受理并返回成功标志，则为 <see langword="true"/>；否则为 <see langword="false"/>。</returns>
    public async ValueTask<bool> EnterSceneAsync(
        string battleNodeId,
        long sceneId,
        long roleId,
        float x,
        float y,
        float heading,
        CancellationToken ct = default)
    {
        if (!_nodes.TryGetValue(battleNodeId, out var client) || client.Connection is not { IsClosed: false } conn)
        {
            return false;
        }

        var payload = new byte[12];
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(0, 4), x);
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(4, 4), y);
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(8, 4), heading);

        using var res = await conn.CallRpcAsync(1 /* 进入场景 RPC */, roleId, sceneId, payload, 5000, ct)
            .ConfigureAwait(false);
        return res.Flags == 1 && res.PayloadLength > 0 && res.PayloadSpan[0] == 1;
    }

    /// <summary>
    /// 通过内部 RPC 请求将指定角色从目标战斗节点的场景实例中移除。
    /// </summary>
    /// <param name="battleNodeId">目标战斗节点标识。</param>
    /// <param name="sceneId">待离开的场景实例 ID。</param>
    /// <param name="roleId">离开场景的角色 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示离开请求处理完成的异步任务。</returns>
    public async ValueTask LeaveSceneAsync(string battleNodeId, long sceneId, long roleId, CancellationToken ct = default)
    {
        if (!_nodes.TryGetValue(battleNodeId, out var client) || client.Connection is not { IsClosed: false } conn)
        {
            return;
        }

        using var _ = await conn.CallRpcAsync(2 /* 离开场景 RPC */, roleId, sceneId, ReadOnlyMemory<byte>.Empty, 5000, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 复用既有 <c>InternalRpc</c> 长连接向指定战斗节点发起业务自定义控制面 RPC（需在目标 <c>BattleNodeServer</c> 注册对应 <c>rpcId &gt;= 101</c> 处理器）。
    /// </summary>
    /// <param name="battleNodeId">目标战斗节点标识。</param>
    /// <param name="rpcId">自定义控制面 RPC 编号（必须 <c>&gt;= 101</c>，例如 <c>101..120</c>）。</param>
    /// <param name="roleId">关联角色 ID（无特定角色时传 0）。</param>
    /// <param name="sceneId">关联场景实例 ID（无特定场景时传 0）。</param>
    /// <param name="payload">自定义二进制请求载荷。</param>
    /// <param name="timeoutMs">RPC 等待超时（毫秒，默认 5000ms）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>包含成功标志与二进制应答载荷的 <see cref="CustomInternalRpcResult"/>；节点未连接或熔断时返回失败。</returns>
    public async ValueTask<CustomInternalRpcResult> CallCustomRpcAsync(
        string battleNodeId,
        ushort rpcId,
        long roleId,
        long sceneId,
        ReadOnlyMemory<byte> payload,
        int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        if (rpcId < CustomRpcMinId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rpcId),
                rpcId,
                $"Custom battle control RPC ID must be >= {CustomRpcMinId} (1..{CustomRpcMinId - 1} are reserved for framework built-in RPCs).");
        }

        if (string.IsNullOrEmpty(battleNodeId) ||
            !_nodes.TryGetValue(battleNodeId, out var client) ||
            client.Connection is not { IsClosed: false } conn)
        {
            return CustomInternalRpcResult.Fail();
        }

        using var res = await conn.CallRpcAsync(rpcId, roleId, sceneId, payload, timeoutMs, ct)
            .ConfigureAwait(false);
        return new CustomInternalRpcResult(res.Flags == 1, res.CopyPayload());
    }

    /// <summary>
    /// 将客户端实时战斗上行报文透传到会话绑定的战斗节点。
    /// </summary>
    /// <param name="session">已鉴权的客户端网关会话。</param>
    /// <param name="packet">解码后的池化协议数据包。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示内部帧发送完成的异步任务。</returns>
    public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(session.BattleNodeId) ||
            !_nodes.TryGetValue(session.BattleNodeId, out var client))
        {
            return ValueTask.CompletedTask;
        }

        var breaker = _nodeBreakers.TryGetValue(session.BattleNodeId, out var cb) ? cb : null;
        if (breaker is not null && !breaker.AllowRequest())
        {
            Interlocked.Increment(ref _circuitBrokenDrops);
            return ValueTask.CompletedTask;
        }

        var conn = client.Connection;
        if (conn is not { IsClosed: false })
        {
            breaker?.RecordFailure();
            return ValueTask.CompletedTask;
        }

        Interlocked.Increment(ref _forwardedCount);
        var traceId = PixiuTraceContext.CurrentTraceId;
        var enqueued = conn.TrySendFrame(
            InternalFrameKind.ForwardPlayerPacket,
            packet.ProtoId,
            packet.MessageId,
            session.RoleId,
            session.CurrentSceneId,
            packet.PayloadSpan,
            flags: 0,
            ct,
            traceId);

        if (enqueued)
        {
            breaker?.RecordSuccess();
        }
        else
        {
            breaker?.RecordFailure();
        }

        return ValueTask.CompletedTask;
    }

    private ValueTask OnBattleFrameAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        try
        {
            var outbound = _outbound;
            if (outbound is null)
            {
                return ValueTask.CompletedTask;
            }

            switch (frame.Kind)
            {
                case InternalFrameKind.PushSinglePlayer:
                {
                    var payloadCopy = frame.CopyPayload();
                    outbound.TryEnqueue(frame.RoleId, frame.ProtoId, frame.MessageId, payloadCopy);
                    break;
                }

                case InternalFrameKind.PushMultiPlayerBatch:
                {
                    Interlocked.Increment(ref _multiPushFramesReceived);
                    InternalFrameCodec.ParseMultiPlayerPushPayload(
                        frame.PayloadSpan,
                        out var roleCount,
                        out var roleIdBytes,
                        out var sharedPayloadSpan);

                    // 为本网关上的全部 N 个观察者仅分配一份共享 byte[]，避免广播扇出时的重复拷贝
                    var sharedPayload = sharedPayloadSpan.IsEmpty ? Array.Empty<byte>() : sharedPayloadSpan.ToArray();
                    var sharedMem = (ReadOnlyMemory<byte>)sharedPayload;

                    for (var i = 0; i < roleCount; i++)
                    {
                        var rid = BinaryPrimitives.ReadInt64BigEndian(roleIdBytes.Slice(i * 8, 8));
                        outbound.TryEnqueue(rid, frame.ProtoId, frame.MessageId, sharedMem);
                    }

                    Interlocked.Add(ref _multiPushRecipientsFannedOut, roleCount);
                    break;
                }
            }
        }
        finally
        {
            frame.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 异步释放所有已连接的战斗服 RPC 客户端并清空节点连接表。
    /// </summary>
    /// <returns>表示资源释放完成的异步任务。</returns>
    public async ValueTask DisposeAsync()
    {
        var discCts = Interlocked.Exchange(ref _discoveryCts, null);
        if (discCts is not null)
        {
            try { discCts.Cancel(); } catch { }
            if (_discoveryTask is not null) { try { await _discoveryTask.ConfigureAwait(false); } catch { } }
            discCts.Dispose();
        }

        foreach (var kv in _nodes)
        {
            await kv.Value.DisposeAsync().ConfigureAwait(false);
        }
        _nodes.Clear();
        _nodeEndpoints.Clear();
        _nodeBreakers.Clear();
    }
}
