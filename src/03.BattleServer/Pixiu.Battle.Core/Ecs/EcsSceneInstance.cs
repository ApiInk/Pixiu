using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Pixiu.AOI;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Sync;

namespace Pixiu.Battle.Core.Ecs;

/// <summary>
/// ECS 场景实例运行期详细统计快照，涵盖帧耗时分位数（P50/P95/P99/Max）、同步引擎指标与外发结算事件数。
/// </summary>
/// <param name="SceneId">场景实例 ID。</param>
/// <param name="TickCount">累计执行的逻辑帧总数。</param>
/// <param name="AliveEntities">当前 ECS 世界中存活的实体总数。</param>
/// <param name="PlayerCount">当前在线玩家实体数量。</param>
/// <param name="TotalInputsProcessed">累计处理的上行输入指令数。</param>
/// <param name="TotalBroadcastFrames">累计下发至网关的聚合广播帧数。</param>
/// <param name="TotalBroadcastRecipients">累计广播触达的接收人次数。</param>
/// <param name="LastTickMs">最近一帧耗时（毫秒）。</param>
/// <param name="AvgTickMs">历史平均单帧耗时（毫秒）。</param>
/// <param name="P50TickMs">近 2048 帧滑动窗口 P50 帧耗时（毫秒）。</param>
/// <param name="P95TickMs">近 2048 帧滑动窗口 P95 帧耗时（毫秒）。</param>
/// <param name="P99TickMs">近 2048 帧滑动窗口 P99 帧耗时（毫秒）。</param>
/// <param name="MaxTickMs">历史峰值单帧耗时（毫秒）。</param>
/// <param name="SyncMetrics">三级同步引擎的细粒度统计指标快照。</param>
/// <param name="SettlementEventsEmitted">已写入外发结算 Outbox 的战斗结算事件总数。</param>
public readonly record struct EcsSceneMetricsSnapshot(
    long SceneId,
    long TickCount,
    int AliveEntities,
    int PlayerCount,
    long TotalInputsProcessed,
    long TotalBroadcastFrames,
    long TotalBroadcastRecipients,
    double LastTickMs,
    double AvgTickMs,
    double P50TickMs,
    double P95TickMs,
    double P99TickMs,
    double MaxTickMs,
    SyncEngineMetrics SyncMetrics,
    long SettlementEventsEmitted);

/// <summary>
/// Share-Nothing 单线程 ECS 战斗场景 Actor，完整组装了底层仿真与下行同步基础设施。
/// </summary>
/// <remarks>
/// 内置核心组件包括：
/// <list type="bullet">
/// <item><description><see cref="EcsWorld"/>：基于 Sparse-Set 与代际句柄的无锁轻量级 ECS 世界；</description></item>
/// <item><description><see cref="DualRingGridAoi"/>：双环滞回稀疏网格 AOI 与空间范围查询引擎；</description></item>
/// <item><description><see cref="SceneSyncEngine"/>：三级因果分级下行同步引擎（支持快照合并、销毁因果过滤与收敛重同步）；</description></item>
/// <item><description><see cref="SyncBroadcastSystem"/>：结合零 GC <see cref="TickPayloadArena"/> 与按网关聚合的 <c>PushMultiPlayerAsync</c> 广播系统；</description></item>
/// <item><description><see cref="SceneSystemPipeline"/>：可插拔确定性系统管线，游戏业务插件按需注册系统而无需改动引擎内核。</description></item>
/// </list>
/// 同时支持基于 <see cref="PeriodicTimer"/> 的实时驱动模式（<see cref="Start"/>）和面向压测/回放/单测的确定性单步步进模式（<see cref="StepTick"/>）。
/// </remarks>
public sealed class EcsSceneInstance : ISceneActor
{
    private readonly long _sceneId;
    private readonly int _tickIntervalMs;
    private readonly Channel<SceneInput> _inputQueue;
    private readonly CancellationTokenSource _cts = new();

    // EntityKey -> ECS Entity 映射索引，以及 ObserverRoleId -> GatewayNodeId 路由索引
    private readonly Dictionary<AoiEntityKey, Entity> _keyToEntity = new(2048);
    private readonly Dictionary<long, string> _observerGateways = new(512);

    // 单帧耗时环形采样缓冲区，用于精确统计 P50/P95/P99/Max 分位数指标
    private readonly double[] _tickMsSamples = new double[2048];
    private int _tickSampleCursor;
    private int _tickSampleCount;
    private double _totalTickMs;
    private double _lastTickMs;
    private double _maxTickMs;

    private Task? _tickTask;
    private long _tickCount;
    private long _totalInputsProcessed;
    private int _playerCount;
    private int _disposed;

    /// <summary>获取当前场景实例的全局唯一 ID。</summary>
    public long SceneId => _sceneId;
    /// <summary>获取当前场景内的实时在线玩家数量。</summary>
    public int PlayerCount => Volatile.Read(ref _playerCount);
    /// <summary>获取配置的实时逻辑帧步长（毫秒）。</summary>
    public int TickIntervalMs => _tickIntervalMs;
    /// <summary>获取场景独占的无锁 Sparse-Set ECS 世界实例。</summary>
    public EcsWorld World { get; }
    /// <summary>获取场景独占的双环滞回稀疏网格 AOI 引擎。</summary>
    public DualRingGridAoi Aoi { get; }
    /// <summary>获取场景独占的三级因果分级下行同步引擎。</summary>
    public SceneSyncEngine Sync { get; }
    /// <summary>获取每帧自动重置的零 GC 序列化载荷内存池（Arena）。</summary>
    public TickPayloadArena PayloadArena { get; }
    /// <summary>获取场景内置的同步与按网关聚合广播系统。</summary>
    public SyncBroadcastSystem BroadcastSystem { get; }
    /// <summary>获取确定性有序逻辑系统管线，供游戏业务侧追加自定义 <see cref="ISceneSystem"/>。</summary>
    public SceneSystemPipeline Pipeline { get; } = new();
    /// <summary>获取当前场景使用的可插拔伤害计算规则。</summary>
    public IDamageRule DamageRule { get; }
    /// <summary>获取战斗结算事件外发 Outbox 接收器。</summary>
    public IBattleEventSink EventSink { get; }
    /// <summary>获取场景使用的随机数生成器（可注入 <see cref="DeterministicRandom"/> 实现完全确定性仿真）。</summary>
    public IRandom Random { get; }
    /// <summary>获取场景有界输入通道的只读消费端，供输入处理系统在每帧排空。</summary>
    public ChannelReader<SceneInput> InputReader => _inputQueue.Reader;

    // 场景单线程 Tick 独占的可复用临时集合，消除热路径堆分配
    /// <summary>获取可复用的 AOI 视野变更暂存容器。</summary>
    public AoiDiff AoiDiffScratch { get; } = new();
    /// <summary>获取可复用的观察者角色 ID 临时列表。</summary>
    public List<long> ObserverScratch { get; } = new(512);
    /// <summary>获取可复用的空间范围查询结果临时列表。</summary>
    public List<AoiEntityKey> SpatialQueryScratch { get; } = new(128);

    private readonly SceneTickContext _tickContext;

    /// <summary>
    /// 初始化 ECS 场景实例及其全部底层仿真、AOI、同步与广播组件。
    /// </summary>
    /// <param name="sceneId">场景实例全局唯一 ID。</param>
    /// <param name="outbound">网关下行多播输出接口。</param>
    /// <param name="tickIntervalMs">实时 Tick 周期（毫秒，裁剪至 10..200，默认 50ms）。</param>
    /// <param name="aoiCellSize">AOI 稀疏网格单格边长。</param>
    /// <param name="aoiEnterRadius">AOI 内环进入视野半径。</param>
    /// <param name="aoiLeaveBuffer">AOI 外环滞回离开缓冲距离。</param>
    /// <param name="syncOptions">可选的三级同步引擎背压与重同步配置。</param>
    /// <param name="damageRule">可选自定义伤害规则，默认使用 <see cref="DefaultLinearDamageRule.Instance"/>。</param>
    /// <param name="eventSink">可选外发结算 Outbox 接收器，默认使用内存环形接收器。</param>
    /// <param name="random">可选随机数源，默认使用 <see cref="SharedRandom.Instance"/>。</param>
    /// <param name="inputQueueCapacity">输入有界队列容量。</param>
    public EcsSceneInstance(
        long sceneId,
        ISceneOutboundSink outbound,
        int tickIntervalMs = 50,
        float aoiCellSize = 1500f,
        float aoiEnterRadius = 6000f,
        float aoiLeaveBuffer = 1000f,
        SceneSyncOptions? syncOptions = null,
        IDamageRule? damageRule = null,
        IBattleEventSink? eventSink = null,
        IRandom? random = null,
        int inputQueueCapacity = 65_536)
    {
        _sceneId = sceneId;
        _tickIntervalMs = Math.Clamp(tickIntervalMs, 10, 200);
        World = new EcsWorld(2048);
        Aoi = new DualRingGridAoi(aoiCellSize, aoiEnterRadius, aoiLeaveBuffer);
        PayloadArena = new TickPayloadArena(64 * 1024);
        DamageRule = damageRule ?? DefaultLinearDamageRule.Instance;
        EventSink = eventSink ?? new RingBufferBattleEventSink();
        Random = random ?? SharedRandom.Instance;

        _inputQueue = Channel.CreateBounded<SceneInput>(new BoundedChannelOptions(inputQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        // SyncBroadcastSystem 依赖 SceneSyncEngine，而 SceneSyncEngine 又依赖 IResyncSnapshotProvider；
        // 使用轻量级转发代理打断构造循环依赖，同时保持零反射与 NativeAOT 友好。
        var resyncProxy = new ResyncProviderProxy();
        Sync = new SceneSyncEngine(sceneId, syncOptions, resyncProxy);
        BroadcastSystem = new SyncBroadcastSystem(
            sceneId,
            Aoi,
            Sync,
            PayloadArena,
            outbound,
            _observerGateways,
            ResolveEntity);
        resyncProxy.Target = BroadcastSystem;

        _tickContext = new SceneTickContext
        {
            SceneId = sceneId,
            World = World,
        };
    }

    /// <summary>
    /// 非阻塞地将玩家输入或控制命令写入场景有界输入队列。
    /// </summary>
    /// <param name="input">待入队的输入结构体。</param>
    /// <returns>成功入队返回 <c>true</c>。</returns>
    public bool TryEnqueueInput(in SceneInput input) => _inputQueue.Writer.TryWrite(input);

    /// <summary>
    /// 累加记录本帧已消费的输入指令数量，用于对外暴露吞吐指标。
    /// </summary>
    /// <param name="count">本帧处理的输入条数。</param>
    public void RecordInputsProcessed(int count)
    {
        if (count > 0) Interlocked.Add(ref _totalInputsProcessed, count);
    }

    /// <summary>
    /// 根据 AOI 实体复合主键解析对应的存活 ECS 实体句柄。
    /// </summary>
    /// <param name="key">AOI 实体复合主键。</param>
    /// <returns>若实体存在且仍存活则返回其代际句柄，否则返回 <see cref="Entity.Null"/>。</returns>
    public Entity ResolveEntity(AoiEntityKey key)
    {
        if (_keyToEntity.TryGetValue(key, out var e) && World.IsAlive(e))
        {
            return e;
        }

        return Entity.Null;
    }

    /// <summary>
    /// 更新已存在观察者玩家的网关节点路由（用于断线切换网关或重复进场同步）。
    /// </summary>
    /// <param name="roleId">观察者角色 ID。</param>
    /// <param name="gatewayNodeId">最新所在网关节点 ID。</param>
    public void UpdateObserverGateway(long roleId, string gatewayNodeId)
    {
        var gw = gatewayNodeId ?? string.Empty;
        _observerGateways[roleId] = gw;
        if (World.TryGetByExternalId(roleId, out var entity) && World.Has<PlayerBindingComponent>(entity))
        {
            World.Get<PlayerBindingComponent>(entity).GatewayNodeId = gw;
        }
    }

    /// <summary>
    /// 在场景中生成新实体并装配通用内置组件，同步注册到键值索引与双环 AOI 网格，并向所有目击观察者派发 Tier-1 进入视野通知。
    /// </summary>
    /// <param name="key">全局唯一的 AOI 实体复合主键。</param>
    /// <param name="x">初始世界坐标 X。</param>
    /// <param name="y">初始世界坐标 Y。</param>
    /// <param name="heading">初始朝向角度。</param>
    /// <param name="maxHp">初始最大生命值（当前生命值默认满血）。</param>
    /// <param name="maxMp">初始最大法力值。</param>
    /// <param name="moveSpeed">基础移动速度（世界单位/秒）。</param>
    /// <param name="templateId">配置表模板 ID（如怪物/NPC 模板编号）。</param>
    /// <param name="faction">阵营编号，用于敌我判定。</param>
    /// <param name="isObserver">是否为玩家观察者实体；为 <c>true</c> 时挂载 <see cref="PlayerBindingComponent"/> 并建立网关路由。</param>
    /// <param name="gatewayNodeId">观察者所属网关节点 ID。</param>
    /// <param name="withThreatTable">是否为该实体初始化仇恨表（怪物/Boss 通常为 <c>true</c>）。</param>
    /// <returns>新创建的 ECS 代际实体句柄。</returns>
    public Entity SpawnEntity(
        AoiEntityKey key,
        float x,
        float y,
        float heading,
        int maxHp,
        int maxMp = 0,
        float moveSpeed = 300f,
        int templateId = 0,
        int faction = 0,
        bool isObserver = false,
        string? gatewayNodeId = null,
        bool withThreatTable = false)
    {
        var entity = World.CreateEntity(key.Kind == EntityKind.Player ? key.Id : 0);
        _keyToEntity[key] = entity;

        World.Set(entity, new EntityIdentityComponent
        {
            Key = key,
            TemplateId = templateId,
            Faction = faction,
        });

        World.Set(entity, new Transform2DComponent
        {
            X = x,
            Y = y,
            Heading = heading,
            MoveSpeed = moveSpeed,
        });

        World.Set(entity, new VitalComponent
        {
            Hp = maxHp,
            MaxHp = maxHp,
            Mp = maxMp,
            MaxMp = maxMp,
        });

        World.Set(entity, new StateTagComponent());

        var profile = new CombatProfileComponent
        {
            Threat = withThreatTable ? new ThreatTable() : null,
        };
        profile.Attrs.SetBase(GenericAttrIds.MaxHp, maxHp);
        profile.Attrs.SetBase(GenericAttrIds.MaxMp, maxMp);
        profile.Attrs.SetBase(GenericAttrIds.MoveSpeed, (int)moveSpeed);
        World.Set(entity, profile);

        if (isObserver)
        {
            World.Set(entity, new PlayerBindingComponent
            {
                RoleId = key.Id,
                GatewayNodeId = gatewayNodeId ?? string.Empty,
            });
            _observerGateways[key.Id] = gatewayNodeId ?? string.Empty;
            Interlocked.Increment(ref _playerCount);
        }

        World.Set(entity, new AoiMemberComponent
        {
            IsObserver = isObserver,
            IsRegistered = true,
        });

        AoiDiffScratch.Clear();
        Aoi.AddEntity(key, x, y, isObserver, AoiDiffScratch);
        EnqueueAoiDiffToSync(AoiDiffScratch);

        return entity;
    }

    /// <summary>
    /// 从场景索引与 AOI 网格中移除实体，向所有目击观察者派发带销毁因果标记（<c>isDestroy = true</c>）的 Tier-1 离开视野通知，并将 ECS 实体排入本帧末尾延迟销毁队列。
    /// </summary>
    /// <param name="key">待退场销毁的实体复合主键。</param>
    /// <returns>若实体原本存在并已成功标记移除则返回 <c>true</c>。</returns>
    public bool DespawnEntity(AoiEntityKey key)
    {
        if (!_keyToEntity.Remove(key, out var entity))
        {
            return false;
        }

        AoiDiffScratch.Clear();
        Aoi.RemoveEntity(key, AoiDiffScratch);
        EnqueueAoiDiffToSync(AoiDiffScratch);

        if (key.Kind == EntityKind.Player)
        {
            _observerGateways.Remove(key.Id);
            Sync.RemoveObserver(key.Id);
            World.UnbindExternalId(key.Id);
            Interlocked.Decrement(ref _playerCount);
        }

        World.DeferDestroy(entity);
        return true;
    }

    /// <summary>
    /// 将 AOI 视野变更容器中的进入/离开事件批量编码至 <see cref="TickPayloadArena"/>，并入队为 Tier-1 状态同步帧。
    /// </summary>
    /// <param name="diff">包含本次位置更新或增删产生的进入/离开事件的暂存容器。</param>
    public void EnqueueAoiDiffToSync(AoiDiff diff)
    {
        var trPool = World.GetPool<Transform2DComponent>();
        var vitalPool = World.GetPool<VitalComponent>();
        var tagPool = World.GetPool<StateTagComponent>();

        for (var i = 0; i < diff.Enters.Count; i++)
        {
            var ev = diff.Enters[i];
            var targetEntity = ResolveEntity(ev.Target);
            if (targetEntity.IsNull) continue;
            if (!trPool.TryGet(targetEntity, out var tr)) continue;

            vitalPool.TryGet(targetEntity, out var vital);
            tagPool.TryGet(targetEntity, out var tags);

            var payload = SimPayloadCodec.EncodeEntityEnter(PayloadArena, ev.Target, in tr, in vital, tags.Combined);
            Sync.EnqueueState(ev.ObserverId, ev.Target, SimProtoIds.EntityEnterNotify, 0, payload, isDestroy: false);
        }

        for (var i = 0; i < diff.Leaves.Count; i++)
        {
            var ev = diff.Leaves[i];
            var payload = SimPayloadCodec.EncodeEntityLeave(PayloadArena, ev.Target);
            Sync.EnqueueState(ev.ObserverId, ev.Target, SimProtoIds.EntityLeaveNotify, 0, payload, isDestroy: true);
        }
    }

    /// <summary>
    /// 同步执行一次完整的确定性逻辑帧：推进帧上下文、按顺序运行 <see cref="Pipeline"/> 中的全部系统、在帧末执行延迟销毁并记录帧耗时样本。
    /// </summary>
    /// <param name="nowMs">当前帧对应的逻辑时钟时间戳（毫秒）。</param>
    /// <param name="deltaMs">本帧时间步长（毫秒）。</param>
    /// <returns>本次逻辑帧的实际执行耗时（毫秒）。</returns>
    public double StepTick(long nowMs, int deltaMs)
    {
        var t0 = Stopwatch.GetTimestamp();

        _tickContext.TickNumber = ++_tickCount;
        _tickContext.NowMs = nowMs;
        _tickContext.DeltaMs = deltaMs;
        _tickContext.DeltaSeconds = deltaMs * 0.001f;

        Pipeline.ExecuteTick(_tickContext);

        // 在单个逻辑帧末尾统一执行延迟销毁，确保各系统遍历组件池期间结构稳定
        World.FlushDeferredDestroys();

        var elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        RecordTickSample(elapsedMs);
        return elapsedMs;
    }

    /// <summary>
    /// 启动基于 <see cref="PeriodicTimer"/> 的后台实时固定帧率驱动循环。
    /// </summary>
    public void Start()
    {
        _tickTask = RunTickLoopAsync(_cts.Token);
    }

    private async Task RunTickLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tickIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                StepTick(Environment.TickCount64, _tickIntervalMs);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机取消信号
        }
        finally
        {
            while (_inputQueue.Reader.TryRead(out var leftover))
            {
                if (leftover.RentedPayload is not null)
                {
                    ArrayPool<byte>.Shared.Return(leftover.RentedPayload);
                }
            }
        }
    }

    private void RecordTickSample(double ms)
    {
        _lastTickMs = ms;
        _totalTickMs += ms;
        if (ms > _maxTickMs) _maxTickMs = ms;

        _tickMsSamples[_tickSampleCursor] = ms;
        _tickSampleCursor = (_tickSampleCursor + 1) % _tickMsSamples.Length;
        if (_tickSampleCount < _tickMsSamples.Length) _tickSampleCount++;
    }

    /// <summary>
    /// 聚合计算当前 ECS 场景的实时指标快照（含滑动窗口精确排序分位数 P50/P95/P99/Max）。
    /// </summary>
    /// <returns>场景运行指标快照。</returns>
    public EcsSceneMetricsSnapshot GetMetrics()
    {
        var count = _tickSampleCount;
        double p50 = 0, p95 = 0, p99 = 0;
        if (count > 0)
        {
            var copy = new double[count];
            Array.Copy(_tickMsSamples, copy, count);
            Array.Sort(copy);
            p50 = copy[(int)Math.Clamp((count - 1) * 0.50, 0, count - 1)];
            p95 = copy[(int)Math.Clamp((count - 1) * 0.95, 0, count - 1)];
            p99 = copy[(int)Math.Clamp((count - 1) * 0.99, 0, count - 1)];
        }

        var avg = _tickCount > 0 ? _totalTickMs / _tickCount : 0;
        var settlementCount = EventSink is RingBufferBattleEventSink rb ? rb.TotalEmitted : 0;

        return new EcsSceneMetricsSnapshot(
            _sceneId,
            _tickCount,
            World.AliveCount,
            Volatile.Read(ref _playerCount),
            Volatile.Read(ref _totalInputsProcessed),
            BroadcastSystem.TotalBroadcastFrames,
            BroadcastSystem.TotalBroadcastRecipients,
            _lastTickMs,
            avg,
            p50,
            p95,
            p99,
            _maxTickMs,
            Sync.GetMetrics(),
            settlementCount);
    }

    SceneMetricsSnapshot ISceneActor.GetMetrics() => new(
        _sceneId,
        PlayerCount,
        Volatile.Read(ref _tickCount),
        Volatile.Read(ref _totalInputsProcessed),
        BroadcastSystem.TotalBroadcastFrames,
        BroadcastSystem.TotalBroadcastRecipients,
        Volatile.Read(ref _lastTickMs),
        Volatile.Read(ref _maxTickMs));

    /// <summary>
    /// 停止后台实时帧循环、关闭输入通道并释放相关取消令牌资源。
    /// </summary>
    /// <returns>表示异步释放完成的任务。</returns>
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

    private sealed class ResyncProviderProxy : IResyncSnapshotProvider
    {
        public SyncBroadcastSystem? Target;

        public void BuildResyncFrames(long observerRoleId, List<SyncFrame> output) =>
            Target?.BuildResyncFrames(observerRoleId, output);
    }
}

/// <summary>
/// 基于 <see cref="EcsSceneInstance"/> 的通用 ECS 场景 Actor 工厂，支持一键以默认基础移动/AOI/三层同步管线接入 <see cref="BattleNodeServer"/>，
/// 也支持注入自定义完整玩法管线构建器（如 <c>GenericMmoSceneBuilder</c>）。
/// </summary>
public sealed class EcsSceneActorFactory : ISceneActorFactory
{
    private readonly Func<SceneCreateOptions, EcsSceneInstance>? _customCreator;
    private readonly Action<EcsSceneInstance>? _configurePipeline;
    private readonly float _aoiLeaveBuffer;
    private readonly SceneSyncOptions? _syncOptions;
    private readonly IDamageRule? _damageRule;
    private readonly IBattleEventSink? _eventSink;
    private readonly IRandom? _random;

    /// <summary>
    /// 初始化通用 ECS 场景 Actor 工厂；未提供 <paramref name="configurePipeline"/> 时自动装配内置基础输入+移动+AOI+同步广播管线。
    /// </summary>
    public EcsSceneActorFactory(
        Action<EcsSceneInstance>? configurePipeline = null,
        float aoiLeaveBuffer = 1000f,
        SceneSyncOptions? syncOptions = null,
        IDamageRule? damageRule = null,
        IBattleEventSink? eventSink = null,
        IRandom? random = null)
    {
        _configurePipeline = configurePipeline;
        _aoiLeaveBuffer = aoiLeaveBuffer;
        _syncOptions = syncOptions;
        _damageRule = damageRule;
        _eventSink = eventSink;
        _random = random;
    }

    /// <summary>
    /// 使用外部完整场景组装委托（例如调用 <c>GenericMmoSceneBuilder.Create(...).Scene</c>）初始化 ECS 场景 Actor 工厂。
    /// </summary>
    public EcsSceneActorFactory(Func<SceneCreateOptions, EcsSceneInstance> customCreator)
    {
        _customCreator = customCreator ?? throw new ArgumentNullException(nameof(customCreator));
    }

    /// <inheritdoc />
    public ISceneActor CreateScene(in SceneCreateOptions options)
    {
        if (_customCreator is not null)
        {
            return _customCreator(options);
        }

        var scene = new EcsSceneInstance(
            options.SceneId,
            options.Outbound,
            options.TickIntervalMs,
            options.AoiCellSize,
            options.AoiViewRadius,
            _aoiLeaveBuffer,
            _syncOptions,
            _damageRule,
            _eventSink,
            _random);

        if (_configurePipeline is not null)
        {
            _configurePipeline(scene);
        }
        else
        {
            scene.Pipeline
                .Add(new DefaultEcsSceneInputSystem(scene))
                .Add(scene.BroadcastSystem);
        }

        return scene;
    }

    /// <summary>
    /// 默认基础 ECS 输入处理系统：处理标准进场、离场与移动同步请求，更新 AOI 并入队 Tier-2 位置快照。
    /// </summary>
    private sealed class DefaultEcsSceneInputSystem(EcsSceneInstance scene) : ISceneSystem
    {
        public string Name => nameof(DefaultEcsSceneInputSystem);

        public void OnTick(SceneTickContext ctx)
        {
            var reader = scene.InputReader;
            var processed = 0;

            while (reader.TryRead(out var input))
            {
                processed++;
                try
                {
                    switch (input.Kind)
                    {
                        case SceneInputKind.PlayerEnter:
                            HandleEnter(in input);
                            break;

                        case SceneInputKind.PlayerLeave:
                            scene.DespawnEntity(new AoiEntityKey(EntityKind.Player, input.RoleId));
                            break;

                        case SceneInputKind.PlayerPacket:
                            HandlePacket(in input);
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

            scene.RecordInputsProcessed(processed);
        }

        private void HandleEnter(in SceneInput input)
        {
            var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
            var existing = scene.ResolveEntity(key);
            if (!existing.IsNull)
            {
                scene.UpdateObserverGateway(input.RoleId, input.GatewayNodeId);
                ref var tr = ref scene.World.Get<Transform2DComponent>(existing);
                tr.X = input.X;
                tr.Y = input.Y;
                tr.Heading = input.Heading;
                scene.AoiDiffScratch.Clear();
                scene.Aoi.UpdatePosition(key, tr.X, tr.Y, scene.AoiDiffScratch);
                scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);
                return;
            }

            scene.SpawnEntity(
                key,
                input.X,
                input.Y,
                input.Heading,
                maxHp: 1000,
                maxMp: 200,
                moveSpeed: 380f,
                faction: 1,
                isObserver: true,
                gatewayNodeId: input.GatewayNodeId);
        }

        private void HandlePacket(in SceneInput input)
        {
            var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
            var entity = scene.ResolveEntity(key);
            if (entity.IsNull)
            {
                entity = scene.SpawnEntity(
                    key,
                    x: 0f,
                    y: 0f,
                    heading: 0f,
                    maxHp: 1000,
                    maxMp: 200,
                    moveSpeed: 380f,
                    faction: 1,
                    isObserver: true,
                    gatewayNodeId: input.GatewayNodeId);
            }
            else if (!string.IsNullOrEmpty(input.GatewayNodeId))
            {
                scene.UpdateObserverGateway(input.RoleId, input.GatewayNodeId);
            }

            if (input.ProtoId == SimProtoIds.PlayerMoveSync && input.RentedPayload is not null && input.PayloadLength >= 12)
            {
                var span = input.RentedPayload.AsSpan(0, input.PayloadLength);
                var x = BinaryPrimitives.ReadSingleBigEndian(span[0..4]);
                var y = BinaryPrimitives.ReadSingleBigEndian(span[4..8]);
                var heading = BinaryPrimitives.ReadSingleBigEndian(span[8..12]);
                var isStop = input.PayloadLength >= 13 && span[12] != 0;

                ref var tr = ref scene.World.Get<Transform2DComponent>(entity);
                tr.X = x;
                tr.Y = y;
                tr.Heading = heading;
                tr.Stopped = isStop;

                scene.AoiDiffScratch.Clear();
                scene.Aoi.UpdatePosition(key, x, y, scene.AoiDiffScratch);
                scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);

                scene.Aoi.CopyObserversOf(key, scene.ObserverScratch, includeSelfIfPlayer: true);
                if (scene.ObserverScratch.Count > 0)
                {
                    var obsSpan = CollectionsMarshal.AsSpan(scene.ObserverScratch);
                    var payload = SimPayloadCodec.EncodeMoveOrStop(scene.PayloadArena, key, in tr);
                    scene.Sync.BroadcastSnapshot(
                        obsSpan,
                        key,
                        SyncDomain.Position,
                        isStop ? SimProtoIds.EntityStopSnapshot : SimProtoIds.EntityMoveSnapshot,
                        input.MessageId,
                        payload);
                }
            }
        }
    }
}
