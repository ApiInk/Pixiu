using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Channels;
using Pixiu.InternalRpc;

namespace Pixiu.Battle.Core;

/// <summary>
/// 投递至场景单线程输入队列的指令类别枚举。
/// </summary>
public enum SceneInputKind : byte
{
    /// <summary>玩家进入场景事件。</summary>
    PlayerEnter = 1,
    /// <summary>玩家离开场景事件。</summary>
    PlayerLeave = 2,
    /// <summary>网关转发的玩家上行实时业务协议包。</summary>
    PlayerPacket = 3,
}

/// <summary>
/// 写入场景实例单线程固定帧循环无锁有界通道的统一输入结构体。
/// </summary>
public readonly struct SceneInput
{
    /// <summary>获取输入事件类别。</summary>
    public SceneInputKind Kind { get; init; }
    /// <summary>获取发起该输入的玩家角色 ID。</summary>
    public long RoleId { get; init; }
    /// <summary>获取来源网关节点 ID。</summary>
    public string GatewayNodeId { get; init; }
    /// <summary>获取业务协议号（仅在 <see cref="SceneInputKind.PlayerPacket"/> 时有效）。</summary>
    public ushort ProtoId { get; init; }
    /// <summary>获取客户端消息序号。</summary>
    public uint MessageId { get; init; }
    /// <summary>获取初始/目标世界坐标 X（用于进场等控制指令）。</summary>
    public float X { get; init; }
    /// <summary>获取初始/目标世界坐标 Y（用于进场等控制指令）。</summary>
    public float Y { get; init; }
    /// <summary>获取初始朝向角度。</summary>
    public float Heading { get; init; }
    /// <summary>从 <see cref="ArrayPool{T}.Shared"/> 租借的载荷缓冲区，消费完成后由场景线程负责归还。</summary>
    public byte[]? RentedPayload { get; init; }
    /// <summary>获取 <see cref="RentedPayload"/> 中有效字节长度。</summary>
    public int PayloadLength { get; init; }
}

/// <summary>
/// 场景下行广播输出接口，负责将一份序列化载荷按网关节点聚合推送给多个在线玩家。
/// </summary>
public interface ISceneOutboundSink
{
    /// <summary>
    /// 向指定网关节点发送一条多玩家共享载荷广播帧，由网关在本地展开转发给 <paramref name="roleIds"/> 中的所有玩家。
    /// </summary>
    /// <param name="gatewayNodeId">目标网关节点 ID。</param>
    /// <param name="protoId">下行协议号。</param>
    /// <param name="messageId">消息关联序号。</param>
    /// <param name="sceneId">来源场景实例 ID。</param>
    /// <param name="roleIds">该网关上需要接收本帧的玩家角色 ID 切片。</param>
    /// <param name="payload">已序列化的只读二进制载荷切片。</param>
    /// <returns>表示异步推送操作的 <see cref="ValueTask"/>。</returns>
    /// <remarks>
    /// <b>切片生命周期契约</b>：<c>SyncBroadcastSystem.OnTick</c> 会在本帧全部 <see cref="PushMultiPlayerAsync"/> 调用返回后
    /// 立即调用 <c>TickPayloadArena.Reset()</c> 复用底层内存缓冲区。所有实现者（含业务自定义 Sink）必须在方法同步返回前
    /// 完成对 <paramref name="roleIds"/> 与 <paramref name="payload"/> 的编码、消费或独立拷贝；即使返回值是未完成的 <see cref="ValueTask"/>，
    /// 也不得在异步延续（<see langword="await"/> 之后）继续访问传入的 <see cref="ReadOnlySpan{T}"/> 数据源。
    /// </remarks>
    ValueTask PushMultiPlayerAsync(
        string gatewayNodeId,
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlySpan<long> roleIds,
        ReadOnlySpan<byte> payload);
}

/// <summary>
/// 单线程固定帧率战斗场景 Actor 统一抽象契约，由经典 <see cref="SceneInstance"/> 与通用 ECS <see cref="Ecs.EcsSceneInstance"/> 共同实现。
/// </summary>
public interface ISceneActor : IAsyncDisposable
{
    /// <summary>获取当前场景实例的全局唯一 ID。</summary>
    long SceneId { get; }

    /// <summary>获取当前场景内的实时在线玩家数量。</summary>
    int PlayerCount { get; }

    /// <summary>启动场景固定帧率逻辑循环。</summary>
    void Start();

    /// <summary>非阻塞地将玩家输入或控制命令投递到场景有界输入队列中。</summary>
    bool TryEnqueueInput(in SceneInput input);

    /// <summary>线程安全地采集当前场景的实时吞吐与帧耗时指标快照。</summary>
    SceneMetricsSnapshot GetMetrics();
}

/// <summary>
/// 传给 <see cref="ISceneActorFactory"/> 的场景实例创建参数快照。
/// </summary>
/// <param name="SceneId">全局唯一场景实例 ID。</param>
/// <param name="Outbound">下行聚合广播输出接收器（通常为 <see cref="BattleNodeServer"/>）。</param>
/// <param name="TickIntervalMs">逻辑帧固定步长（毫秒）。</param>
/// <param name="AoiCellSize">AOI 稀疏网格单格边长。</param>
/// <param name="AoiViewRadius">AOI 视野检测半径。</param>
public readonly record struct SceneCreateOptions(
    long SceneId,
    ISceneOutboundSink Outbound,
    int TickIntervalMs,
    float AoiCellSize,
    float AoiViewRadius);

/// <summary>
/// 可插拔的战斗场景 Actor 工厂接口，供 <see cref="BattleNodeServer"/> 按需实例化经典场景或 ECS 仿真场景。
/// </summary>
public interface ISceneActorFactory
{
    /// <summary>创建一个尚未启动的 <see cref="ISceneActor"/> 实例（<see cref="BattleNodeServer"/> 将负责调用 <see cref="ISceneActor.Start"/>）。</summary>
    ISceneActor CreateScene(in SceneCreateOptions options);
}

/// <summary>
/// 默认经典场景工厂：为 <see cref="BattleNodeServer"/> 创建轻量级 <see cref="SceneInstance"/>。
/// </summary>
public sealed class DefaultSceneInstanceFactory : ISceneActorFactory
{
    /// <summary>共享无状态单例。</summary>
    public static DefaultSceneInstanceFactory Instance { get; } = new();

    /// <inheritdoc />
    public ISceneActor CreateScene(in SceneCreateOptions options) =>
        new SceneInstance(options.SceneId, options.Outbound, options.TickIntervalMs, options.AoiCellSize, options.AoiViewRadius);
}

/// <summary>
/// 经典场景实例运行期性能与吞吐统计指标快照。
/// </summary>
/// <param name="SceneId">场景实例 ID。</param>
/// <param name="PlayerCount">当前在线玩家数。</param>
/// <param name="TickCount">累计执行的逻辑帧总数。</param>
/// <param name="TotalInputsProcessed">累计处理的输入指令总数。</param>
/// <param name="TotalBroadcastFrames">累计向网关发出的聚合广播帧总数。</param>
/// <param name="TotalBroadcastRecipients">累计覆盖的广播接收人次数。</param>
/// <param name="LastTickMs">最近一帧的耗时（毫秒）。</param>
/// <param name="MaxTickMs">历史观测到的最大单帧耗时（毫秒）。</param>
public readonly record struct SceneMetricsSnapshot(
    long SceneId,
    int PlayerCount,
    long TickCount,
    long TotalInputsProcessed,
    long TotalBroadcastFrames,
    long TotalBroadcastRecipients,
    double LastTickMs,
    double MaxTickMs);

/// <summary>
/// Share-Nothing 单线程固定帧率 MMO 场景 Actor（默认 20Hz，即 50ms/帧）。
/// </summary>
/// <remarks>
/// 所有玩家上行包与外部控制命令均通过多写单读有界通道（<see cref="Channel{T}"/>）进入，
/// 在单线程逻辑帧循环内按确定性顺序消费，场景内部状态全程无锁，移动广播按帧合并且按网关批量聚合推送。
/// </remarks>
public sealed class SceneInstance : ISceneActor
{
    private readonly long _sceneId;
    private readonly int _tickIntervalMs;
    private readonly ISceneOutboundSink _outbound;
    private readonly Channel<SceneInput> _inputQueue;
    private readonly Dictionary<long, ScenePlayer> _players = new();
    private readonly SceneGridAoi _aoi;
    private readonly CancellationTokenSource _cts = new();

    // 场景单线程独占的可复用临时缓冲区（无锁、零每帧堆分配）
    private readonly List<ScenePlayer> _dirtyMovePlayers = new(512);
    private readonly List<long> _observerScratch = new(512);
    private readonly Dictionary<string, List<long>> _gwGroupScratch = new(4);
    private readonly byte[] _broadcastScratch = new byte[256];

    private Task? _tickTask;
    private long _tickCount;
    private long _totalInputsProcessed;
    private long _totalBroadcastFrames;
    private long _totalBroadcastRecipients;
    private long _lastTickTicks;
    private long _maxTickTicks;
    private int _playerCount;
    private int _disposed;

    /// <summary>获取当前场景实例的唯一标识 ID。</summary>
    public long SceneId => _sceneId;
    /// <summary>获取当前场景内的实时在线玩家数量。</summary>
    public int PlayerCount => Volatile.Read(ref _playerCount);

    /// <summary>
    /// 初始化单线程固定帧率场景实例。
    /// </summary>
    /// <param name="sceneId">全局唯一的场景实例 ID。</param>
    /// <param name="outbound">负责向网关节点批量推送下行帧的输出接收器。</param>
    /// <param name="tickIntervalMs">逻辑帧时间间隔（毫秒，范围裁剪至 10..200，默认 50ms）。</param>
    /// <param name="aoiCellSize">AOI 稀疏网格单格边长。</param>
    /// <param name="aoiViewRadius">AOI 视野半径。</param>
    /// <param name="inputQueueCapacity">有界输入通道最大容量，满载时采用背压丢弃新写入策略保护内存。</param>
    public SceneInstance(
        long sceneId,
        ISceneOutboundSink outbound,
        int tickIntervalMs = 50,
        float aoiCellSize = 1500f,
        float aoiViewRadius = 6000f,
        int inputQueueCapacity = 65_536)
    {
        _sceneId = sceneId;
        _outbound = outbound;
        _tickIntervalMs = Math.Clamp(tickIntervalMs, 10, 200);
        _aoi = new SceneGridAoi(aoiCellSize, aoiViewRadius);
        _inputQueue = Channel.CreateBounded<SceneInput>(new BoundedChannelOptions(inputQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    }

    /// <summary>
    /// 启动场景后台固定帧率 Tick 循环。
    /// </summary>
    public void Start()
    {
        _tickTask = RunTickLoopAsync(_cts.Token);
    }

    /// <summary>
    /// 非阻塞地将一条玩家输入或控制命令投递到场景有界输入队列中。
    /// </summary>
    /// <param name="input">待投递的输入结构体。</param>
    /// <returns>成功入队返回 <c>true</c>；队列已满或已关闭时返回 <c>false</c>。</returns>
    public bool TryEnqueueInput(in SceneInput input) => _inputQueue.Writer.TryWrite(input);

    /// <summary>
    /// 线程安全地采集当前场景的实时吞吐与帧耗时指标快照。
    /// </summary>
    /// <returns>场景运行指标快照。</returns>
    public SceneMetricsSnapshot GetMetrics() => new(
        _sceneId,
        Volatile.Read(ref _playerCount),
        Volatile.Read(ref _tickCount),
        Volatile.Read(ref _totalInputsProcessed),
        Volatile.Read(ref _totalBroadcastFrames),
        Volatile.Read(ref _totalBroadcastRecipients),
        Volatile.Read(ref _lastTickTicks) * 1000.0 / Stopwatch.Frequency,
        Volatile.Read(ref _maxTickTicks) * 1000.0 / Stopwatch.Frequency);

    private async Task RunTickLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tickIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var t0 = Stopwatch.GetTimestamp();

                // 1. 按确定性顺序排空本帧收到的全部玩家输入
                DrainInputs();

                // 2. 刷出合并后的移动广播（每个移动实体本帧仅序列化一次）
                await FlushDirtyMovesAsync().ConfigureAwait(false);

                var dt = Stopwatch.GetTimestamp() - t0;
                Volatile.Write(ref _lastTickTicks, dt);
                if (dt > Volatile.Read(ref _maxTickTicks))
                {
                    Volatile.Write(ref _maxTickTicks, dt);
                }

                Interlocked.Increment(ref _tickCount);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机取消信号，无需作为异常处理
        }
        finally
        {
            // 归还输入队列中尚未消费的全部池化载荷数组，防止内存泄漏
            while (_inputQueue.Reader.TryRead(out var leftover))
            {
                if (leftover.RentedPayload is not null)
                {
                    ArrayPool<byte>.Shared.Return(leftover.RentedPayload);
                }
            }
        }
    }

    private void DrainInputs()
    {
        var reader = _inputQueue.Reader;
        var processed = 0;

        while (reader.TryRead(out var input))
        {
            processed++;
            try
            {
                switch (input.Kind)
                {
                    case SceneInputKind.PlayerEnter:
                        HandlePlayerEnter(input);
                        break;

                    case SceneInputKind.PlayerLeave:
                        HandlePlayerLeave(input.RoleId);
                        break;

                    case SceneInputKind.PlayerPacket:
                        HandlePlayerPacket(input);
                        break;
                }
            }
            finally
            {
                if (input.RentedPayload is not null)
                {
                    ArrayPool<byte>.Shared.Return(input.RentedPayload);
                }
            }
        }

        if (processed > 0)
        {
            Interlocked.Add(ref _totalInputsProcessed, processed);
        }
    }

    private void HandlePlayerEnter(in SceneInput input)
    {
        if (_players.TryGetValue(input.RoleId, out var existing))
        {
            existing.GatewayNodeId = input.GatewayNodeId;
            existing.X = input.X;
            existing.Y = input.Y;
            existing.Heading = input.Heading;
            _aoi.Move(existing.RoleId, ref existing.CellX, ref existing.CellY, existing.X, existing.Y);
            return;
        }

        var player = new ScenePlayer
        {
            RoleId = input.RoleId,
            GatewayNodeId = input.GatewayNodeId,
            X = input.X,
            Y = input.Y,
            Heading = input.Heading,
        };

        _aoi.Add(player.RoleId, player.X, player.Y, out player.CellX, out player.CellY);
        _players[player.RoleId] = player;
        Volatile.Write(ref _playerCount, _players.Count);
    }

    private void HandlePlayerLeave(long roleId)
    {
        if (_players.Remove(roleId, out var player))
        {
            _aoi.Remove(roleId, player.CellX, player.CellY);
            Volatile.Write(ref _playerCount, _players.Count);
        }
    }

    private void HandlePlayerPacket(in SceneInput input)
    {
        if (!_players.TryGetValue(input.RoleId, out var player))
        {
            // 兼容简化测试场景：若直接转发包先于显式进场指令到达，自动准入该玩家
            player = new ScenePlayer
            {
                RoleId = input.RoleId,
                GatewayNodeId = input.GatewayNodeId,
            };
            _aoi.Add(player.RoleId, 0f, 0f, out player.CellX, out player.CellY);
            _players[player.RoleId] = player;
            Volatile.Write(ref _playerCount, _players.Count);
        }

        if (input.ProtoId == BattleProtoIds.PlayerMoveSync && input.RentedPayload is not null && input.PayloadLength >= 12)
        {
            var span = input.RentedPayload.AsSpan(0, input.PayloadLength);
            player.X = BinaryPrimitives.ReadSingleBigEndian(span[0..4]);
            player.Y = BinaryPrimitives.ReadSingleBigEndian(span[4..8]);
            player.Heading = BinaryPrimitives.ReadSingleBigEndian(span[8..12]);
            player.LastMoveMessageId = input.MessageId;

            _aoi.Move(player.RoleId, ref player.CellX, ref player.CellY, player.X, player.Y);

            if (!player.PositionDirty)
            {
                player.PositionDirty = true;
                _dirtyMovePlayers.Add(player);
            }
        }
    }

    private async ValueTask FlushDirtyMovesAsync()
    {
        if (_dirtyMovePlayers.Count == 0)
        {
            return;
        }

        for (var i = 0; i < _dirtyMovePlayers.Count; i++)
        {
            var mover = _dirtyMovePlayers[i];
            mover.PositionDirty = false;

            // 收集当前移动实体视野内的全部观察者（含移动者自身确认及周边玩家）
            _aoi.CollectObservers(mover.CellX, mover.CellY, mover.X, mover.Y, _players, _observerScratch);
            if (_observerScratch.Count == 0)
            {
                continue;
            }

            // 仅序列化一次移动广播载荷（20 字节：RoleId + X + Y + Heading）
            EncodeMoveBroadcast(_broadcastScratch, mover);

            // 按 GatewayNodeId 对观察者分组，使每个网关仅需接收一次聚合后的 PushMultiPlayerBatch 帧
            foreach (var list in _gwGroupScratch.Values) list.Clear();

            for (var j = 0; j < _observerScratch.Count; j++)
            {
                var obsId = _observerScratch[j];
                if (!_players.TryGetValue(obsId, out var obs) || string.IsNullOrEmpty(obs.GatewayNodeId))
                {
                    continue;
                }

                if (!_gwGroupScratch.TryGetValue(obs.GatewayNodeId, out var gwList))
                {
                    gwList = new List<long>(128);
                    _gwGroupScratch[obs.GatewayNodeId] = gwList;
                }

                gwList.Add(obsId);
            }

            foreach (var kv in _gwGroupScratch)
            {
                var list = kv.Value;
                if (list.Count == 0) continue;

                // 向单个网关推送一帧共享载荷，携带该网关下全部目标观察者角色 ID
                var pushTask = PushGroupAsync(kv.Key, mover.LastMoveMessageId, list);
                await pushTask.ConfigureAwait(false);

                Interlocked.Increment(ref _totalBroadcastFrames);
                Interlocked.Add(ref _totalBroadcastRecipients, list.Count);
            }
        }

        _dirtyMovePlayers.Clear();
    }

    private static void EncodeMoveBroadcast(byte[] scratch, ScenePlayer mover)
    {
        var payload = scratch.AsSpan(0, 20);
        BinaryPrimitives.WriteInt64BigEndian(payload[0..8], mover.RoleId);
        BinaryPrimitives.WriteSingleBigEndian(payload[8..12], mover.X);
        BinaryPrimitives.WriteSingleBigEndian(payload[12..16], mover.Y);
        BinaryPrimitives.WriteSingleBigEndian(payload[16..20], mover.Heading);
    }

    private ValueTask PushGroupAsync(string gatewayNodeId, uint messageId, List<long> list)
    {
        var roleSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
        return _outbound.PushMultiPlayerAsync(
            gatewayNodeId,
            BattleProtoIds.PlayerMoveBroadcast,
            messageId,
            _sceneId,
            roleSpan,
            _broadcastScratch.AsSpan(0, 20));
    }

    /// <summary>
    /// 停止场景固定帧循环、完成输入通道并释放定时器取消令牌。
    /// </summary>
    /// <returns>表示异步资源释放完成的任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _inputQueue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        if (_tickTask is not null)
        {
            try { await _tickTask.ConfigureAwait(false); } catch { }
        }

        while (_inputQueue.Reader.TryRead(out var leftover))
        {
            if (leftover.RentedPayload is not null)
            {
                ArrayPool<byte>.Shared.Return(leftover.RentedPayload);
            }
        }

        _cts.Dispose();
    }
}
