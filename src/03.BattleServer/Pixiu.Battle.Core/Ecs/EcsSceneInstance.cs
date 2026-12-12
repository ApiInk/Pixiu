using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Pixiu.AOI;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Navigation;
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
/// <param name="UnhandledTickExceptions">逻辑帧内被隔离吞掉的异常累计次数（含业务系统异常、下行派发同步异常与帧末兜底刷新异常，v1.3.2 新增）。</param>
/// <param name="SystemFaults">系统管线中各 <see cref="ISceneSystem"/> 累计抛出并被隔离的异常次数（v1.3.2 新增）。</param>
/// <param name="DisabledSystems">当前被连续失败熔断器禁用的系统数量（v1.3.2 新增）。</param>
/// <param name="BroadcastDispatchFaults">下行广播派发在帧内同步抛出并被隔离的异常次数（v1.3.2 新增）。</param>
/// <param name="InvalidCoordinateDrops">因非法坐标或反外挂拦截而被丢弃/回滚的移动报文累计次数（v1.3.2 新增）。</param>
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
    long SettlementEventsEmitted,
    long UnhandledTickExceptions = 0,
    long SystemFaults = 0,
    int DisabledSystems = 0,
    long BroadcastDispatchFaults = 0,
    long InvalidCoordinateDrops = 0);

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
    private long _unhandledTickExceptions;
    private long _invalidCoordinateDrops;
    private long _unknownRolePacketDrops;
    private long _faultCallbackErrors;

    // 每个实体最近一次被接受的客户端移动时间（场景逻辑时钟毫秒），用于按真实经过时间执行反加速校验
    private readonly Dictionary<Entity, long> _lastAcceptedMoveMs = new(512);

    /// <summary>获取当前场景实例的全局唯一 ID。</summary>
    public long SceneId => _sceneId;
    /// <summary>获取逻辑帧管线捕获并隔离的业务系统未处理异常累计次数（单帧异常绝不杀死整个场景循环）。</summary>
    public long UnhandledTickExceptions => Volatile.Read(ref _unhandledTickExceptions);
    /// <summary>获取因客户端上报非法坐标（<c>NaN</c>/<c>Infinity</c> 或反外挂拦截）而被丢弃/回滚的移动报文累计次数。</summary>
    public long InvalidCoordinateDrops => Volatile.Read(ref _invalidCoordinateDrops);
    internal void IncrementInvalidCoordinateDrops() => Interlocked.Increment(ref _invalidCoordinateDrops);
    /// <summary>获取因角色尚未进场（场景内无对应玩家实体）而被默认输入系统丢弃的上行报文累计次数。</summary>
    public long UnknownRolePacketDrops => Volatile.Read(ref _unknownRolePacketDrops);
    internal void IncrementUnknownRolePacketDrops() => Interlocked.Increment(ref _unknownRolePacketDrops);
    /// <summary>获取 <see cref="TickExceptionOccurred"/>/<see cref="SystemTickFaulted"/> 订阅者自身抛出并被忽略的异常累计次数。</summary>
    public long FaultCallbackErrors => Volatile.Read(ref _faultCallbackErrors);
    /// <summary>当逻辑帧内某个 <see cref="ISceneSystem"/> 抛出未捕获异常时触发，便于上层记录结构化日志或指标告警。</summary>
    public event Action<Exception>? TickExceptionOccurred;
    /// <summary>
    /// 当逻辑帧内发生被隔离的异常时触发（携带系统名、异常、连续失败次数与是否已被熔断禁用），覆盖管线系统异常、下行派发同步异常与帧末兜底刷新异常。
    /// </summary>
    /// <remarks>事件在场景单线程 Tick 内同步触发，订阅者应快速返回（例如仅做限流日志或指标累加）。</remarks>
    public event Action<SceneSystemFault>? SystemTickFaulted;
    /// <summary>客户端移动反加速校验采用的“距上次被接受移动”经过时间上限（毫秒，默认 1000），防止长时间静止后一次性瞬移。</summary>
    public int MaxMoveValidationElapsedMs { get; set; } = 1000;
    /// <summary>客户端移动反加速校验在真实经过时间基础上额外宽容的毫秒数（默认 20ms，吸收输入按帧边界量化带来的误差）。</summary>
    public int MoveValidationToleranceMs { get; set; } = 20;
    /// <summary>可选的服务端权威移动反外挂校验器（启用后将在默认移动处理中自动拦截越界、穿墙与加速挂）。</summary>
    public MovementAntiCheatValidator? AntiCheatValidator { get; set; }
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
            ResolveEntity)
        {
            // Arena 重置上移至 StepTick 的帧末 finally 固定步骤，确保排在 BroadcastSystem 之后的自定义系统不会踩到跨帧覆写
            AutoResetArena = false,
        };
        resyncProxy.Target = BroadcastSystem;

        _tickContext = new SceneTickContext
        {
            SceneId = sceneId,
            World = World,
        };

        // 逐系统隔离的管线故障与下行派发同步故障统一汇入场景级计数与告警事件
        Pipeline.SystemFaulted += OnPipelineSystemFaulted;
        BroadcastSystem.DispatchFaulted += OnBroadcastDispatchFaulted;
    }

    private void OnPipelineSystemFaulted(SceneSystemFault fault)
    {
        Interlocked.Increment(ref _unhandledTickExceptions);
        RaiseTickFault(in fault);
    }

    private void OnBroadcastDispatchFaulted(Exception ex)
    {
        Interlocked.Increment(ref _unhandledTickExceptions);
        var fault = new SceneSystemFault(BroadcastSystem.Name, -1, ex, _tickContext.TickNumber, 0, false);
        RaiseTickFault(in fault);
    }

    private void RaiseTickFault(in SceneSystemFault fault)
    {
        var legacy = TickExceptionOccurred;
        if (legacy is not null)
        {
            try
            {
                legacy(fault.Exception);
            }
            catch (Exception callbackEx) when (callbackEx is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _faultCallbackErrors);
            }
        }

        var typed = SystemTickFaulted;
        if (typed is not null)
        {
            try
            {
                typed(fault);
            }
            catch (Exception callbackEx) when (callbackEx is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _faultCallbackErrors);
            }
        }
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
    /// <param name="isObserver">是否为观察者实体；对 <see cref="EntityKind.Player"/> 主键为 <c>true</c> 时挂载 <see cref="PlayerBindingComponent"/>、建立网关路由并计入在线人数，非玩家观察者（NPC/宠物等）仅参与 AOI 视野计算。</param>
    /// <param name="gatewayNodeId">观察者所属网关节点 ID。</param>
    /// <param name="withThreatTable">是否为该实体初始化仇恨表（怪物/Boss 通常为 <c>true</c>）。</param>
    /// <returns>新创建的 ECS 代际实体句柄。</returns>
    /// <remarks>异常安全：任一装配步骤抛出异常时，会回滚键值索引、外部 ID 映射、网关路由、在线人数、AOI 注册与已创建的组件后再重新抛出。</remarks>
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
        var externalId = key.Kind == EntityKind.Player ? key.Id : 0;
        var isPlayerObserver = isObserver && key.Kind == EntityKind.Player;
        var gw = gatewayNodeId ?? string.Empty;

        // 记录生成前的索引状态，以便任一步骤抛出异常时精确回滚部分注册（键值索引、外部 ID、网关路由、在线人数与 AOI）
        var hadPrevKey = _keyToEntity.TryGetValue(key, out var prevKeyEntity);
        var prevExternal = Entity.Null;
        var hadPrevExternal = externalId != 0 && World.TryGetByExternalId(externalId, out prevExternal);
        string? prevGateway = null;
        var hadPrevGateway = isPlayerObserver && _observerGateways.TryGetValue(key.Id, out prevGateway);
        var aoiExisted = Aoi.TryGetPosition(key, out _, out _);

        // 成功路径同样禁止覆盖既有实体；否则旧 ECS 槽位/AOI/绑定组件会残留为幽灵实体。
        if (hadPrevKey || hadPrevExternal || aoiExisted)
        {
            throw new InvalidOperationException($"Entity {key} already exists in scene {SceneId}; despawn it before respawning.");
        }

        var entity = World.CreateEntity(externalId);
        var playerCounted = false;
        var aoiTouched = false;
        try
        {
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

            // 仅玩家观察者才挂载网关绑定、建立 RoleId 路由并计入在线人数；
            // NPC/宠物等非玩家观察者只参与 AOI 视野计算，杜绝与玩家 RoleId 撞号覆盖网关路由
            if (isPlayerObserver)
            {
                World.Set(entity, new PlayerBindingComponent
                {
                    RoleId = key.Id,
                    GatewayNodeId = gw,
                });
                _observerGateways[key.Id] = gw;
                Interlocked.Increment(ref _playerCount);
                playerCounted = true;
            }

            World.Set(entity, new AoiMemberComponent
            {
                IsObserver = isObserver,
                IsRegistered = true,
            });

            _lastAcceptedMoveMs[entity] = _tickContext.NowMs;

            AoiDiffScratch.Clear();
            aoiTouched = true;
            Aoi.AddEntity(key, x, y, isObserver, AoiDiffScratch);
            EnqueueAoiDiffToSync(AoiDiffScratch);

            return entity;
        }
        catch
        {
            RollbackSpawn(key, entity, externalId, isPlayerObserver, playerCounted, aoiTouched && !aoiExisted,
                hadPrevKey, prevKeyEntity, hadPrevExternal, prevExternal, hadPrevGateway, prevGateway);
            throw;
        }
    }

    private void RollbackSpawn(
        AoiEntityKey key,
        Entity entity,
        long externalId,
        bool isPlayerObserver,
        bool playerCounted,
        bool removeFromAoi,
        bool hadPrevKey,
        Entity prevKeyEntity,
        bool hadPrevExternal,
        Entity prevExternal,
        bool hadPrevGateway,
        string? prevGateway)
    {
        if (removeFromAoi)
        {
            try
            {
                // 先摘除 AOI（此时实体映射仍有效），并尽力向已收到 Enter 的观察者补发 Leave，保持客户端视野一致
                AoiDiffScratch.Clear();
                Aoi.RemoveEntity(key, AoiDiffScratch);
                EnqueueAoiDiffToSync(AoiDiffScratch);
            }
            catch (Exception rollbackEx) when (rollbackEx is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _unhandledTickExceptions);
            }
            finally
            {
                AoiDiffScratch.Clear();
            }
        }

        if (playerCounted)
        {
            Interlocked.Decrement(ref _playerCount);
        }

        if (isPlayerObserver)
        {
            if (hadPrevGateway)
            {
                _observerGateways[key.Id] = prevGateway ?? string.Empty;
            }
            else
            {
                _observerGateways.Remove(key.Id);
                Sync.RemoveObserver(key.Id);
            }
        }

        if (hadPrevKey)
        {
            _keyToEntity[key] = prevKeyEntity;
        }
        else if (_keyToEntity.TryGetValue(key, out var mapped) && mapped == entity)
        {
            _keyToEntity.Remove(key);
        }

        _lastAcceptedMoveMs.Remove(entity);
        World.DestroyImmediate(entity, externalId);
        if (hadPrevExternal && World.IsAlive(prevExternal))
        {
            World.BindExternalId(externalId, prevExternal);
        }
    }

    /// <summary>
    /// 从场景索引与 AOI 网格中移除实体，向所有目击观察者派发带销毁因果标记（<c>isDestroy = true</c>）的 Tier-1 离开视野通知，并将 ECS 实体排入本帧末尾延迟销毁队列。
    /// </summary>
    /// <param name="key">待退场销毁的实体复合主键。</param>
    /// <returns>若实体原本存在并已成功标记移除则返回 <c>true</c>。</returns>
    /// <remarks>
    /// 异常安全（前向完成语义）：即使 AOI 摘除或离开视野通知入队抛出异常，网关路由、同步缓冲、外部 ID 映射、在线人数与延迟销毁
    /// 也一定会在 <c>finally</c> 中完成清理，随后再向调用方重新抛出原始异常，绝不留下“半退场”的幽灵实体。
    /// </remarks>
    public bool DespawnEntity(AoiEntityKey key)
    {
        if (!_keyToEntity.Remove(key, out var entity))
        {
            return false;
        }

        var wasPlayerObserver = World.IsAlive(entity) && World.Has<PlayerBindingComponent>(entity);
        try
        {
            AoiDiffScratch.Clear();
            Aoi.RemoveEntity(key, AoiDiffScratch);
            EnqueueAoiDiffToSync(AoiDiffScratch);
        }
        finally
        {
            _lastAcceptedMoveMs.Remove(entity);
            if (key.Kind == EntityKind.Player)
            {
                _observerGateways.Remove(key.Id);
                Sync.RemoveObserver(key.Id);
                if (World.TryGetByExternalId(key.Id, out var bound) && bound == entity)
                {
                    World.UnbindExternalId(key.Id);
                }

                // 仅当该实体生成时作为玩家观察者计入了在线人数才扣减，杜绝非观察者玩家实体退场导致计数变负
                if (wasPlayerObserver)
                {
                    Interlocked.Decrement(ref _playerCount);
                }
            }

            World.DeferDestroy(entity);
        }

        return true;
    }

    /// <summary>
    /// 在运行期更新指定实体的权威移动速度（同步写入 <see cref="Transform2DComponent.MoveSpeed"/> 与属性表基础移速），
    /// 供加速/减速 Buff 生效或失效时调用，避免服务端反外挂校验以过期速度误判加速挂。
    /// </summary>
    /// <param name="key">目标实体复合主键。</param>
    /// <param name="moveSpeed">新的移动速度（世界单位/秒，必须为有限非负数）。</param>
    /// <returns>实体存在且速度合法并已更新时返回 <c>true</c>。</returns>
    public bool SetEntityMoveSpeed(AoiEntityKey key, float moveSpeed)
    {
        if (!float.IsFinite(moveSpeed) || moveSpeed < 0f)
        {
            return false;
        }

        var entity = ResolveEntity(key);
        if (entity.IsNull || !World.Has<Transform2DComponent>(entity))
        {
            return false;
        }

        World.Get<Transform2DComponent>(entity).MoveSpeed = moveSpeed;
        if (World.TryGet<CombatProfileComponent>(entity, out var profile) && profile is not null)
        {
            profile.Attrs.SetBase(GenericAttrIds.MoveSpeed, (int)moveSpeed);
        }

        return true;
    }

    /// <summary>
    /// 校验并规范化进场/出生坐标：拒绝 <c>NaN</c>/<c>Infinity</c>；若配置了 <see cref="AntiCheatValidator"/>，则以其导航网格作为边界来源将坐标钳制到地图范围内。
    /// </summary>
    /// <param name="x">待校验的世界坐标 X（成功时可能被钳制改写）。</param>
    /// <param name="y">待校验的世界坐标 Y（成功时可能被钳制改写）。</param>
    /// <returns>坐标为有限数值（并已钳制到边界内）时返回 <c>true</c>；非有限坐标返回 <c>false</c>。</returns>
    public bool TryNormalizeSpawnPosition(ref float x, ref float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }

        if (AntiCheatValidator is { } validator)
        {
            (x, y) = validator.ClampToBounds(x, y);
        }

        return true;
    }

    /// <summary>
    /// 以“距上次被接受移动的真实经过时间”对客户端上报的目标坐标执行服务端权威反外挂校验，并按裁决结果改写坐标。
    /// </summary>
    /// <param name="entity">移动实体句柄。</param>
    /// <param name="x">客户端请求的目标坐标 X；校验失败时被改写为服务端权威坐标。</param>
    /// <param name="y">客户端请求的目标坐标 Y；校验失败时被改写为服务端权威坐标。</param>
    /// <param name="nowMs">当前逻辑帧时钟（毫秒，通常为 <see cref="SceneTickContext.NowMs"/>）。</param>
    /// <returns>校验状态；未配置 <see cref="AntiCheatValidator"/> 时坐标有限即视为 <see cref="MovementValidationStatus.Valid"/>。</returns>
    /// <remarks>
    /// 经过时间 = <c>max(0, nowMs - 上次被接受移动时间) + MoveValidationToleranceMs</c>（首次上报使用 <c>MaxMoveValidationElapsedMs</c> 作为基准）；
    /// 被拒绝的移动不会推进“上次被接受时间”，因此低频上报的合法客户端在下一次上报时会获得相应更大的位移预算，不会被永久误判。
    /// 校验失败时自动累加 <see cref="InvalidCoordinateDrops"/>。
    /// </remarks>
    public MovementValidationStatus ValidateClientMove(Entity entity, ref float x, ref float y, long nowMs)
    {
        if (!World.IsAlive(entity) || !World.Has<Transform2DComponent>(entity))
        {
            return MovementValidationStatus.InvalidCoordinate;
        }

        ref var tr = ref World.Get<Transform2DComponent>(entity);
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            IncrementInvalidCoordinateDrops();
            x = tr.X;
            y = tr.Y;
            return MovementValidationStatus.InvalidCoordinate;
        }

        if (AntiCheatValidator is not { } validator)
        {
            _lastAcceptedMoveMs[entity] = nowMs;
            return MovementValidationStatus.Valid;
        }

        // 使用真实经过时间计算位移预算：低频上报的合法客户端必须获得更大的预算。
        // 配置上限仅作为首次上报的默认基准，不再截断真实间隔，否则 1.5s 间隔的玩家会被永久误判为加速。
        var maxElapsed = Math.Max(1, MaxMoveValidationElapsedMs);
        long elapsed = _lastAcceptedMoveMs.TryGetValue(entity, out var lastMs) ? nowMs - lastMs : maxElapsed;
        elapsed = Math.Max(0L, elapsed) + Math.Max(0, MoveValidationToleranceMs);

        var moveSpeed = float.IsFinite(tr.MoveSpeed) && tr.MoveSpeed > 0f ? tr.MoveSpeed : 380f;
        var verdict = validator.ValidateStep(tr.X, tr.Y, x, y, (int)Math.Min(elapsed, int.MaxValue), moveSpeed);
        x = verdict.AuthoritativeX;
        y = verdict.AuthoritativeY;
        if (verdict.Status == MovementValidationStatus.Valid)
        {
            _lastAcceptedMoveMs[entity] = nowMs;
        }
        else
        {
            IncrementInvalidCoordinateDrops();
        }

        return verdict.Status;
    }

    /// <summary>
    /// 以 Tier-1 状态帧（<see cref="SimProtoIds.EntityPositionCorrectNotify"/>）单独向玩家移动者本人下发其当前服务端权威坐标，用于反外挂拒绝后的强制拉回。
    /// </summary>
    /// <param name="key">移动者玩家实体主键（非玩家实体直接忽略）。</param>
    /// <param name="messageId">关联的客户端消息序号。</param>
    /// <returns>成功入队纠正帧时返回 <c>true</c>。</returns>
    public bool SendAuthoritativePositionCorrection(AoiEntityKey key, uint messageId = 0)
    {
        if (key.Kind != EntityKind.Player)
        {
            return false;
        }

        var entity = ResolveEntity(key);
        if (entity.IsNull || !World.TryGet<Transform2DComponent>(entity, out var tr))
        {
            return false;
        }

        var payload = SimPayloadCodec.EncodeMoveOrStop(PayloadArena, key, in tr);
        Sync.EnqueueState(key.Id, key, SimProtoIds.EntityPositionCorrectNotify, messageId, payload, isDestroy: false);
        return true;
    }

    internal void ResetMoveValidationClock(Entity entity, long nowMs) => _lastAcceptedMoveMs[entity] = nowMs;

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
            // 仅将玩家观察者的视野变更送入网关网络同步队列，杜绝非玩家观察者（NPC/宠物/怪物）数字 ID 与玩家 RoleId 撞号串包
            if (ev.Observer.Kind != EntityKind.Player) continue;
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
            if (ev.Observer.Kind != EntityKind.Player) continue;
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

        try
        {
            // 管线内部已逐系统隔离异常（见 SceneSystemPipeline.ExecuteTick），单个系统失败不会跳过同帧其余系统
            Pipeline.ExecuteTick(_tickContext);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 兜底：理论上仅在管线自身异常（例如系统列表在 Tick 期间被并发修改）时进入
            Interlocked.Increment(ref _unhandledTickExceptions);
            var fault = new SceneSystemFault(nameof(SceneSystemPipeline), -1, ex, _tickContext.TickNumber, 0, false);
            RaiseTickFault(in fault);
        }
        finally
        {
            // 若有自定义系统排在 BroadcastSystem 之后并入队了待发同步帧，先安全排空（无待发帧时为 O(1) 空操作）
            try
            {
                BroadcastSystem.FlushPending(_tickContext);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _unhandledTickExceptions);
                var fault = new SceneSystemFault(BroadcastSystem.Name, -1, ex, _tickContext.TickNumber, 0, false);
                RaiseTickFault(in fault);
            }

            // 兜底刷新仍未能排空同步引擎时，必须在重置 Arena 之前中止残留增量帧并降级为 Resync，杜绝跨帧引用已被覆写的 Arena 切片
            if (Sync.HasPendingFrames)
            {
                Sync.AbortPendingAndScheduleResync();
            }

            // 在单个逻辑帧末尾无论是否发生异常均统一执行延迟销毁并重置 Arena，防止实体残留与跨帧内存覆写
            try
            {
                World.FlushDeferredDestroys();
            }
            finally
            {
                PayloadArena.Reset();
            }
        }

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
            settlementCount,
            Volatile.Read(ref _unhandledTickExceptions),
            Pipeline.TotalSystemFaults,
            Pipeline.DisabledSystemCount,
            BroadcastSystem.DispatchFaults,
            Volatile.Read(ref _invalidCoordinateDrops));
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
                            HandleEnter(in input, ctx.NowMs);
                            break;

                        case SceneInputKind.PlayerLeave:
                            scene.DespawnEntity(new AoiEntityKey(EntityKind.Player, input.RoleId));
                            break;

                        case SceneInputKind.PlayerPacket:
                            HandlePacket(in input, ctx.NowMs);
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

        private void HandleEnter(in SceneInput input, long nowMs)
        {
            var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
            var x = input.X;
            var y = input.Y;
            var heading = float.IsFinite(input.Heading) ? input.Heading : 0f;

            // 进场坐标必须为有限数值（NaN/Infinity 直接拒绝），配置了反外挂校验器时还会钳制到导航网格边界内
            if (!scene.TryNormalizeSpawnPosition(ref x, ref y))
            {
                scene.IncrementInvalidCoordinateDrops();
                return;
            }

            var existing = scene.ResolveEntity(key);
            if (!existing.IsNull)
            {
                scene.UpdateObserverGateway(input.RoleId, input.GatewayNodeId);
                ref var tr = ref scene.World.Get<Transform2DComponent>(existing);
                tr.X = x;
                tr.Y = y;
                tr.Heading = heading;
                scene.ResetMoveValidationClock(existing, nowMs);
                scene.AoiDiffScratch.Clear();
                scene.Aoi.UpdatePosition(key, tr.X, tr.Y, scene.AoiDiffScratch);
                scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);
                return;
            }

            scene.SpawnEntity(
                key,
                x,
                y,
                heading,
                maxHp: 1000,
                maxMp: 200,
                moveSpeed: 380f,
                faction: 1,
                isObserver: true,
                gatewayNodeId: input.GatewayNodeId);
        }

        private void HandlePacket(in SceneInput input, long nowMs)
        {
            var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
            var entity = scene.ResolveEntity(key);
            if (entity.IsNull)
            {
                // 安全策略（v1.3.2）：尚未通过 RpcEnterScene 进场的角色，其上行业务包一律丢弃并计数，不再隐式生成实体。
                // 旧版本会在 (0,0) 隐式生成；若改为按客户端上报坐标生成，则被业务逻辑移出场景的玩家可借一条移动包在任意位置“瞬移复活”。
                scene.IncrementUnknownRolePacketDrops();
                return;
            }

            if (!string.IsNullOrEmpty(input.GatewayNodeId))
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

                // 严格过滤 NaN / Infinity 畸形坐标，防止污染 AOI 网格键（int.MinValue）
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(heading))
                {
                    scene.IncrementInvalidCoordinateDrops();
                    return;
                }

                // 按“距上次被接受移动”的真实经过时间执行反外挂校验（不再固定使用 TickIntervalMs）
                var status = scene.ValidateClientMove(entity, ref x, ref y, nowMs);
                var rejected = status != MovementValidationStatus.Valid;

                ref var tr = ref scene.World.Get<Transform2DComponent>(entity);
                tr.X = x;
                tr.Y = y;
                tr.Heading = heading;
                tr.Stopped = isStop;

                scene.AoiDiffScratch.Clear();
                scene.Aoi.UpdatePosition(key, x, y, scene.AoiDiffScratch);
                scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);

                if (rejected)
                {
                    // 拒绝后以 Tier-1 状态帧单独向移动者本人下发权威坐标纠正，客户端据此拉回，避免持续偏离而被反复判定
                    scene.SendAuthoritativePositionCorrection(key, input.MessageId);
                }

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
