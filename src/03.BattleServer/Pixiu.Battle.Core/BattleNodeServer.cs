using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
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
    private readonly string _nodeId;
    private readonly int _tickIntervalMs;
    private readonly ILogger _logger;
    private readonly ISceneActorFactory _sceneFactory;
    private readonly InternalRpcServer _rpcServer;
    private readonly ConcurrentDictionary<long, ISceneActor> _scenes = new();
    private volatile bool _draining;
    private int _stopped;

    /// <summary>获取当前战斗节点的唯一节点标识。</summary>
    public string NodeId => _nodeId;
    /// <summary>获取内部 RPC 监听器实际绑定的本地终结点（启动前为 <c>null</c>）。</summary>
    public IPEndPoint? BoundEndPoint => _rpcServer.BoundEndPoint;
    /// <summary>指示当前战斗节点是否已进入排空（Draining）优雅停服状态，排空期间将拒绝新玩家进场。</summary>
    public bool IsDraining => _draining;
    /// <summary>获取当前节点托管的活跃场景实例数量。</summary>
    public int SceneCount => _scenes.Count;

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

                var scene = GetOrCreateSceneActor(frame.SceneId);
                float x = 0, y = 0, heading = 0;
                if (frame.PayloadLength >= 12)
                {
                    var s = frame.PayloadSpan;
                    x = BinaryPrimitives.ReadSingleBigEndian(s[0..4]);
                    y = BinaryPrimitives.ReadSingleBigEndian(s[4..8]);
                    heading = BinaryPrimitives.ReadSingleBigEndian(s[8..12]);
                }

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

            default:
                return conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, [0]);
        }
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
