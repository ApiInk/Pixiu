using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using Pixiu.Ecs;
using Pixiu.InternalRpc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Battle.Core;

/// <summary>
/// 独立运行的 NativeAOT 战斗节点服务器，通过可插拔 <see cref="ISceneActorFactory"/> 托管多个固定帧率的 <see cref="ISceneActor"/>（支持经典 <see cref="SceneInstance"/> 与通用 ECS <see cref="Ecs.EcsSceneInstance"/>），
/// 并经由内部 RPC 服务端（<see cref="InternalRpcServer"/>）与网关集群直连通信。
/// </summary>
public sealed class BattleNodeServer : ISceneOutboundSink, IAsyncDisposable
{
    /// <summary>业务自定义控制面 RPC 允许注册的最小编号（<c>1..100</c> 保留给框架内置控制 RPC）。</summary>
    public const ushort CustomRpcMinId = BattleProtoIds.CustomRpcMinId;

    private readonly string _nodeId;
    private readonly int _tickIntervalMs;
    private readonly ILogger _logger;
    private readonly ISceneActorFactory _sceneFactory;
    private readonly InternalRpcServer _rpcServer;
    private readonly ConcurrentDictionary<long, ISceneActor> _scenes = new();
    private readonly ConcurrentDictionary<ushort, CustomInternalRpcHandler> _customRpcHandlers = new();
    private volatile CustomInternalRpcHandler? _fallbackCustomRpcHandler;
    private volatile bool _draining;
    private int _stopped;

    // 服务器级停机取消令牌：停机时 Cancel，用于中止仍在执行的自定义控制面 RPC（刻意不 Dispose，避免与在途 RPC 竞态访问 Token）
    private readonly CancellationTokenSource _stopCts = new();
    private TimeSpan _customRpcTimeout = TimeSpan.FromSeconds(30);
    private long _inFlightCustomRpcs;
    private readonly SemaphoreSlim _customRpcGate = new(64, 64);
    private long _customRpcFaults;
    private long _customRpcTimeouts;

    // 场景帧内异常告警日志限流（全节点每秒最多一条，其余累计为被抑制条数并在下一条日志中报告）
    private long _lastSceneFaultLogMs = long.MinValue;
    private long _suppressedSceneFaultLogs;

    /// <summary>场景帧内异常告警日志的最小间隔（毫秒）。</summary>
    public const int SceneFaultLogIntervalMs = 1000;

    /// <summary>获取当前战斗节点的唯一节点标识。</summary>
    public string NodeId => _nodeId;
    /// <summary>获取内部 RPC 监听器实际绑定的本地终结点（启动前为 <c>null</c>）。</summary>
    public IPEndPoint? BoundEndPoint => _rpcServer.BoundEndPoint;
    /// <summary>指示当前战斗节点是否已进入排空（Draining）优雅停服状态，排空期间将拒绝新玩家进场。</summary>
    public bool IsDraining => _draining;
    /// <summary>获取当前节点托管的活跃场景实例数量。</summary>
    public int SceneCount => _scenes.Count;
    /// <summary>获取当前正在后台执行中的业务自定义控制面 RPC 数量。</summary>
    public long InFlightCustomRpcs => Volatile.Read(ref _inFlightCustomRpcs);
    /// <summary>获取业务自定义控制面 RPC 处理器抛出异常（含超时）的累计次数。</summary>
    public long CustomRpcFaults => Volatile.Read(ref _customRpcFaults);
    /// <summary>获取业务自定义控制面 RPC 因超过 <see cref="CustomRpcTimeout"/> 或节点停机而被中止的累计次数。</summary>
    public long CustomRpcTimeouts => Volatile.Read(ref _customRpcTimeouts);
    /// <summary>获取因限流而被抑制的场景帧内异常告警日志累计条数。</summary>
    public long SuppressedSceneFaultLogs => Volatile.Read(ref _suppressedSceneFaultLogs);

    /// <summary>
    /// 获取或设置单次业务自定义控制面 RPC 的最长执行时间（默认 30 秒；可设为 <see cref="Timeout.InfiniteTimeSpan"/> 关闭）。
    /// </summary>
    /// <remarks>
    /// 处理器收到的 <see cref="CancellationToken"/> 同时关联节点停机与该超时；即使处理器忽略取消令牌，超时后也会立即向调用方回复失败应答（<c>flags = 0</c>）。
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">设置为非正且非无限的时间间隔时抛出。</exception>
    public TimeSpan CustomRpcTimeout
    {
        get => _customRpcTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "CustomRpcTimeout must be positive or Timeout.InfiniteTimeSpan.");
            }

            _customRpcTimeout = value;
        }
    }

    /// <summary>
    /// 初始化战斗节点服务器实例（默认使用 <see cref="DefaultSceneInstanceFactory"/> 创建经典场景实例）。
    /// </summary>
    /// <param name="nodeId">集群内唯一的战斗节点 ID。</param>
    /// <param name="listenEp">内部 RPC 服务监听的 IP 与端口。</param>
    /// <param name="tickIntervalMs">新建场景实例的默认逻辑帧步长（毫秒，默认 50ms 即 20Hz）。</param>
    /// <param name="logger">可选日志记录器。</param>
    public BattleNodeServer(
        string nodeId,
        IPEndPoint listenEp,
        int tickIntervalMs = 50,
        ILogger? logger = null)
        : this(nodeId, listenEp, tickIntervalMs, logger, DefaultSceneInstanceFactory.Instance)
    {
    }

    /// <summary>
    /// 初始化战斗节点服务器实例并注入自定义 <see cref="ISceneActorFactory"/>（例如 <see cref="Ecs.EcsSceneActorFactory"/>）。
    /// </summary>
    /// <param name="nodeId">集群内唯一的战斗节点 ID。</param>
    /// <param name="listenEp">内部 RPC 服务监听的 IP 与端口。</param>
    /// <param name="tickIntervalMs">新建场景实例的默认逻辑帧步长（毫秒，默认 50ms 即 20Hz）。</param>
    /// <param name="logger">可选日志记录器。</param>
    /// <param name="sceneFactory">场景 Actor 工厂；为空时回退至 <see cref="DefaultSceneInstanceFactory.Instance"/>。</param>
    public BattleNodeServer(
        string nodeId,
        IPEndPoint listenEp,
        int tickIntervalMs,
        ILogger? logger,
        ISceneActorFactory sceneFactory)
    {
        _nodeId = nodeId;
        _tickIntervalMs = tickIntervalMs;
        _logger = logger ?? NullLogger.Instance;
        _sceneFactory = sceneFactory ?? DefaultSceneInstanceFactory.Instance;
        _rpcServer = new InternalRpcServer(listenEp, OnInternalFrameAsync);
    }

    /// <summary>
    /// 获取已存在的场景 Actor，或在不存在时通过 <see cref="ISceneActorFactory"/> 原子创建并启动一个新的场景 Actor（支持 <see cref="SceneInstance"/> 与 <see cref="Ecs.EcsSceneInstance"/>）。
    /// </summary>
    /// <param name="sceneId">全局唯一的场景实例 ID。</param>
    /// <param name="aoiCellSize">场景稀疏网格 AOI 的格子边长。</param>
    /// <param name="aoiViewRadius">场景 AOI 的视野半径。</param>
    /// <returns>对应的运行中 <see cref="ISceneActor"/> 实例。</returns>
    public ISceneActor GetOrCreateSceneActor(long sceneId, float aoiCellSize = 1500f, float aoiViewRadius = 6000f)
    {
        if (_scenes.TryGetValue(sceneId, out var existing))
        {
            return existing;
        }

        var created = _sceneFactory.CreateScene(new SceneCreateOptions(sceneId, this, _tickIntervalMs, aoiCellSize, aoiViewRadius));
        var actual = _scenes.GetOrAdd(sceneId, created);
        if (ReferenceEquals(actual, created))
        {
            if (actual is Ecs.EcsSceneInstance ecsScene)
            {
                ecsScene.SystemTickFaulted += fault => OnSceneTickFaulted(sceneId, in fault);
            }

            actual.Start();
            return actual;
        }

        _ = created.DisposeAsync();
        return actual;
    }

    /// <summary>
    /// 获取已存在的经典 <see cref="SceneInstance"/>，或在不存在时创建并启动；若当前工厂产出的是其他 <see cref="ISceneActor"/> 类型请使用 <see cref="GetOrCreateSceneActor"/>。
    /// </summary>
    public SceneInstance GetOrCreateScene(long sceneId, float aoiCellSize = 1500f, float aoiViewRadius = 6000f)
    {
        var actor = GetOrCreateSceneActor(sceneId, aoiCellSize, aoiViewRadius);
        if (actor is SceneInstance scene)
        {
            return scene;
        }

        throw new InvalidOperationException(
            $"Scene {sceneId} was created as '{actor.GetType().Name}' via custom ISceneActorFactory; use GetOrCreateSceneActor or TryGetScene<TScene> instead.");
    }

    /// <summary>
    /// 尝试按场景 ID 查找当前节点托管的活跃场景 Actor 实例。
    /// </summary>
    public bool TryGetSceneActor(long sceneId, out ISceneActor? scene) => _scenes.TryGetValue(sceneId, out scene);

    /// <summary>
    /// 尝试按场景 ID 与强类型（如 <see cref="Ecs.EcsSceneInstance"/>）查找当前节点托管的活跃场景实例。
    /// </summary>
    public bool TryGetScene<TScene>(long sceneId, out TScene? scene)
        where TScene : class, ISceneActor
    {
        if (_scenes.TryGetValue(sceneId, out var actor) && actor is TScene typed)
        {
            scene = typed;
            return true;
        }

        scene = null;
        return false;
    }

    /// <summary>
    /// 尝试按场景 ID 查找当前节点托管的经典 <see cref="SceneInstance"/>。
    /// </summary>
    /// <param name="sceneId">目标场景实例 ID。</param>
    /// <param name="scene">找到时输出场景实例，否则为 <c>null</c>。</param>
    /// <returns>若该场景存在且为 <see cref="SceneInstance"/> 则返回 <c>true</c>。</returns>
    public bool TryGetScene(long sceneId, out SceneInstance? scene) => TryGetScene<SceneInstance>(sceneId, out scene);

    /// <summary>
    /// 注册业务自定义内部控制面 RPC 处理器（支持 <c>rpcId &gt;= 101</c>，例如 <c>101..120</c>；<c>1..100</c> 保留给框架内置 RPC）。
    /// </summary>
    /// <param name="rpcId">自定义控制面 RPC 编号（必须 <c>&gt;= 101</c>）。</param>
    /// <param name="handler">零反射异步处理委托。</param>
    public void RegisterCustomRpcHandler(ushort rpcId, CustomInternalRpcHandler handler)
    {
        if (rpcId < CustomRpcMinId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rpcId),
                rpcId,
                $"BattleNodeServer custom RPC ID must be >= {CustomRpcMinId} (1..{CustomRpcMinId - 1} are reserved for framework built-in RPCs).");
        }

        ArgumentNullException.ThrowIfNull(handler);
        _customRpcHandlers[rpcId] = handler;
    }

    /// <summary>
    /// 注销指定编号的业务自定义控制面 RPC 处理器。
    /// </summary>
    public bool UnregisterCustomRpcHandler(ushort rpcId) => _customRpcHandlers.TryRemove(rpcId, out _);

    /// <summary>
    /// 设置兜底的业务自定义控制面 RPC 处理器（当收到未单独注册且 <c>rpcId &gt;= 101</c> 的控制面 RPC 时调用；传 <see langword="null"/> 清除）。
    /// </summary>
    public void SetFallbackCustomRpcHandler(CustomInternalRpcHandler? handler) => _fallbackCustomRpcHandler = handler;

    /// <summary>
    /// 启动内部 RPC 网络监听，开始接收来自网关节点的转发包与场景控制 RPC。
    /// </summary>
    public void Start()
    {
        _rpcServer.Start();
        _logger.LogInformation("[Battle] Node {NodeId} started on {EndPoint} (Tick={Tick}ms)",
            _nodeId, BoundEndPoint, _tickIntervalMs);
    }

    /// <summary>
    /// 将战斗节点切换至排空（Draining）状态，拒绝新的进场 RPC 请求以便平滑迁服或停机维护。
    /// </summary>
    public void BeginDrain()
    {
        _draining = true;
        _logger.LogInformation("[Battle] Node {NodeId} entered Draining state (rejecting new enters).", _nodeId);
    }

    private async ValueTask OnInternalFrameAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        try
        {
            switch (frame.Kind)
            {
                case InternalFrameKind.ForwardPlayerPacket:
                {
                    if (!_scenes.TryGetValue(frame.SceneId, out var scene))
                    {
                        return;
                    }

                    byte[]? payloadCopy = null;
                    var len = frame.PayloadLength;
                    if (len > 0)
                    {
                        payloadCopy = ArrayPool<byte>.Shared.Rent(len);
                        frame.PayloadSpan.CopyTo(payloadCopy);
                    }

                    var ok = scene.TryEnqueueInput(new SceneInput
                    {
                        Kind = SceneInputKind.PlayerPacket,
                        RoleId = frame.RoleId,
                        GatewayNodeId = conn.PeerNodeId,
                        ProtoId = frame.ProtoId,
                        MessageId = frame.MessageId,
                        RentedPayload = payloadCopy,
                        PayloadLength = len,
                    });

                    if (!ok && payloadCopy is not null)
                    {
                        ArrayPool<byte>.Shared.Return(payloadCopy);
                    }

                    break;
                }

                case InternalFrameKind.RpcRequest:
                    await HandleRpcRequestAsync(conn, frame).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            frame.Dispose();
        }
    }

    private ValueTask HandleRpcRequestAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        switch (frame.ProtoId)
        {
            case BattleProtoIds.RpcEnterScene:
            {
                if (_draining)
                {
                    return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [0]);
                }

                float x = 0, y = 0, heading = 0;
                if (frame.PayloadLength >= 12)
                {
                    var s = frame.PayloadSpan;
                    x = BinaryPrimitives.ReadSingleBigEndian(s[0..4]);
                    y = BinaryPrimitives.ReadSingleBigEndian(s[4..8]);
                    heading = BinaryPrimitives.ReadSingleBigEndian(s[8..12]);
                }

                // 拒绝 NaN / Infinity 进场坐标（地图边界钳制由场景侧在配置了导航网格边界来源时完成）
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(heading))
                {
                    _logger.LogWarning(
                        "[Battle] Rejected RpcEnterScene with non-finite coordinates from '{Peer}' (roleId={RoleId}, sceneId={SceneId}).",
                        conn.PeerNodeId, frame.RoleId, frame.SceneId);
                    return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [0]);
                }

                var scene = GetOrCreateSceneActor(frame.SceneId);
                scene.TryEnqueueInput(new SceneInput
                {
                    Kind = SceneInputKind.PlayerEnter,
                    RoleId = frame.RoleId,
                    GatewayNodeId = conn.PeerNodeId,
                    X = x,
                    Y = y,
                    Heading = heading,
                });

                return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [1], flags: 1);
            }

            case BattleProtoIds.RpcLeaveScene:
            {
                if (_scenes.TryGetValue(frame.SceneId, out var scene))
                {
                    scene.TryEnqueueInput(new SceneInput
                    {
                        Kind = SceneInputKind.PlayerLeave,
                        RoleId = frame.RoleId,
                        GatewayNodeId = conn.PeerNodeId,
                    });
                }

                return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [1], flags: 1);
            }

            case BattleProtoIds.RpcGetSceneStats:
            {
                var statsPayload = BuildSceneStatsPayload(frame.SceneId);
                return conn.SendFrameAsync(
                    InternalFrameKind.RpcResponse,
                    frame.ProtoId,
                    frame.MessageId,
                    frame.RoleId,
                    frame.SceneId,
                    statsPayload ?? [],
                    flags: statsPayload is null ? (byte)0 : (byte)1);
            }

            default:
            {
                if (frame.ProtoId >= CustomRpcMinId &&
                    (_customRpcHandlers.TryGetValue(frame.ProtoId, out var handler) ||
                     (handler = _fallbackCustomRpcHandler) is not null))
                {
                    DispatchCustomRpc(conn, frame, handler);
                    return ValueTask.CompletedTask;
                }

                return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [0]);
            }
        }
    }

    /// <summary>
    /// 构造 <see cref="BattleProtoIds.RpcGetSceneStats"/> 应答载荷（格式见 <see cref="BattleSceneStatsCodec"/>）；目标场景不存在时返回 <see langword="null"/>。
    /// </summary>
    private byte[]? BuildSceneStatsPayload(long sceneId)
    {
        if (sceneId != 0)
        {
            if (!_scenes.TryGetValue(sceneId, out var actor))
            {
                return null;
            }

            var m = actor.GetMetrics();
            var unhandled = actor is Ecs.EcsSceneInstance ecs ? ecs.UnhandledTickExceptions : 0L;
            return BattleSceneStatsCodec.EncodeScene(new BattleSceneStats(
                m.SceneId,
                m.PlayerCount,
                m.TickCount,
                m.TotalInputsProcessed,
                m.TotalBroadcastFrames,
                m.TotalBroadcastRecipients,
                m.LastTickMs,
                m.MaxTickMs,
                unhandled));
        }

        var sceneCount = 0;
        var totalPlayers = 0;
        long totalTicks = 0;
        long totalFrames = 0;
        long totalUnhandled = 0;
        double maxLastTick = 0;
        foreach (var kv in _scenes)
        {
            var m = kv.Value.GetMetrics();
            sceneCount++;
            totalPlayers += m.PlayerCount;
            totalTicks += m.TickCount;
            totalFrames += m.TotalBroadcastFrames;
            if (m.LastTickMs > maxLastTick) maxLastTick = m.LastTickMs;
            if (kv.Value is Ecs.EcsSceneInstance ecs) totalUnhandled += ecs.UnhandledTickExceptions;
        }

        return BattleSceneStatsCodec.EncodeNode(new BattleNodeStatsSummary(
            sceneCount,
            totalPlayers,
            _draining,
            totalTicks,
            totalFrames,
            maxLastTick,
            totalUnhandled));
    }

    /// <summary>
    /// 以发即忘方式在线程池上执行业务自定义控制面 RPC，绝不阻塞网关连接的内部 RPC 读循环（同连接上的玩家包转发不受慢处理器影响）。
    /// </summary>
    private void DispatchCustomRpc(InternalRpcConnection conn, PooledInternalFrame frame, CustomInternalRpcHandler handler)
    {
        // 池化帧会在读循环回调返回后立即归还，必须同步拷贝全部所需字段
        var req = new CustomInternalRpcRequest(
            conn.PeerNodeId,
            frame.ProtoId,
            frame.RoleId,
            frame.SceneId,
            frame.CopyPayload(),
            frame.TraceId);
        var messageId = frame.MessageId;

        if (!_customRpcGate.Wait(0))
        {
            Interlocked.Increment(ref _customRpcFaults);
            TrySendCustomRpcFailure(conn, req, messageId);
            return;
        }

        Interlocked.Increment(ref _inFlightCustomRpcs);
        _ = Task.Run(async () =>
        {
            try
            {
                await RunCustomRpcAsync(conn, req, messageId, handler).ConfigureAwait(false);
            }
            finally
            {
                _customRpcGate.Release();
            }
        }, CancellationToken.None);
    }

    private async Task RunCustomRpcAsync(
        InternalRpcConnection conn,
        CustomInternalRpcRequest req,
        uint messageId,
        CustomInternalRpcHandler handler)
    {
        var responded = false;
        CancellationTokenSource? linkedCts = null;
        try
        {
            var stopToken = _stopCts.Token;
            var timeout = _customRpcTimeout;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                linkedCts.CancelAfter(timeout);
            }

            var pending = handler(req, linkedCts.Token);
            CustomInternalRpcResult result;
            if (pending.IsCompletedSuccessfully)
            {
                result = pending.Result;
            }
            else
            {
                var handlerTask = pending.AsTask();
                try
                {
                    // 即使处理器忽略取消令牌，也在超时/停机时立即结束等待并回复失败应答
                    result = await handlerTask.WaitAsync(timeout, stopToken).ConfigureAwait(false);
                }
                catch when (!handlerTask.IsCompleted)
                {
                    ObserveAbandonedHandler(handlerTask);
                    throw;
                }
            }

            if (!conn.IsClosed)
            {
                if (!conn.TrySendFrame(
                        InternalFrameKind.RpcResponse,
                        req.RpcId,
                        messageId,
                        req.RoleId,
                        req.SceneId,
                        result.Payload.Span,
                        flags: result.Success ? (byte)1 : (byte)0))
                {
                    throw new InvalidOperationException("Custom RPC response send queue is full or connection closed.");
                }
            }

            // 仅在应答已成功写入发送队列（或连接已关闭无需应答）后才标记。
            responded = true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Interlocked.Increment(ref _customRpcTimeouts);
            Interlocked.Increment(ref _customRpcFaults);
            _logger.LogWarning(
                ex,
                "[Battle] Custom control RPC {RpcId} from '{Peer}' (roleId={RoleId}, sceneId={SceneId}) timed out or was canceled (timeout={Timeout}).",
                req.RpcId, req.PeerNodeId, req.RoleId, req.SceneId, _customRpcTimeout);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _customRpcFaults);
            _logger.LogWarning(
                ex,
                "[Battle] Custom control RPC {RpcId} from '{Peer}' (roleId={RoleId}, sceneId={SceneId}) threw an unhandled exception.",
                req.RpcId, req.PeerNodeId, req.RoleId, req.SceneId);
        }
        finally
        {
            if (!responded)
            {
                TrySendCustomRpcFailure(conn, req, messageId);
            }

            linkedCts?.Dispose();
            Interlocked.Decrement(ref _inFlightCustomRpcs);
        }
    }

    private void TrySendCustomRpcFailure(InternalRpcConnection conn, in CustomInternalRpcRequest req, uint messageId)
    {
        if (conn.IsClosed)
        {
            return;
        }

        try
        {
            _ = conn.TrySendFrame(
                InternalFrameKind.RpcResponse,
                req.RpcId,
                messageId,
                req.RoleId,
                req.SceneId,
                ReadOnlySpan<byte>.Empty,
                flags: 0);
        }
        catch (Exception sendEx)
        {
            _logger.LogWarning(
                sendEx,
                "[Battle] Failed to send failure response for custom control RPC {RpcId} to '{Peer}'.",
                req.RpcId, req.PeerNodeId);
        }
    }

    private static void ObserveAbandonedHandler(Task<CustomInternalRpcResult> handlerTask)
    {
        // 超时后仍在后台运行的处理器若稍后失败，观察其异常以避免 UnobservedTaskException
        _ = handlerTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void OnSceneTickFaulted(long sceneId, in SceneSystemFault fault)
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastSceneFaultLogMs);
        if (last != long.MinValue && now - last < SceneFaultLogIntervalMs)
        {
            Interlocked.Increment(ref _suppressedSceneFaultLogs);
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSceneFaultLogMs, now, last) != last)
        {
            Interlocked.Increment(ref _suppressedSceneFaultLogs);
            return;
        }

        _logger.LogWarning(
            fault.Exception,
            "[Battle] Scene {SceneId} system '{SystemName}' faulted at tick {Tick} (consecutive={Consecutive}, disabled={Disabled}, suppressedLogsSoFar={Suppressed}).",
            sceneId, fault.SystemName, fault.TickNumber, fault.ConsecutiveFailures, fault.SystemDisabled, Volatile.Read(ref _suppressedSceneFaultLogs));
    }

    /// <inheritdoc />
    public ValueTask PushMultiPlayerAsync(
        string gatewayNodeId,
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlySpan<long> roleIds,
        ReadOnlySpan<byte> payload)
    {
        if (!_rpcServer.TryGetPeer(gatewayNodeId, out var peer) || peer is null || peer.IsClosed)
        {
            return ValueTask.CompletedTask;
        }

        return peer.SendMultiPlayerPushAsync(protoId, messageId, sceneId, roleIds, payload);
    }

    /// <summary>
    /// 优雅停止内部 RPC 监听并依次释放所有托管中的场景实例。
    /// </summary>
    /// <returns>表示异步停止完成的任务。</returns>
    public async ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        // 先取消全部在途自定义控制面 RPC（其等待会立即结束并尽力回复失败应答）
        try
        {
            await _stopCts.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            _logger.LogWarning(ex, "[Battle] Node {NodeId} stop-token callbacks threw during shutdown.", _nodeId);
        }

        await _rpcServer.StopAsync().ConfigureAwait(false);
        foreach (var kv in _scenes)
        {
            await kv.Value.DisposeAsync().ConfigureAwait(false);
        }
        _scenes.Clear();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => StopAsync();
}
