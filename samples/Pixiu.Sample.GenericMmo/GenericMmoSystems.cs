using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Sync;

namespace Pixiu.Sample.GenericMmo;

/// <summary>
/// 共享的伤害扣血、仇恨更新、死亡判定、归属解析与三层同步/外发结算辅助类，供 <see cref="GenericCombatSystem"/> 与 <see cref="GenericBuffTickSystem"/>（DoT 致死击杀）共同复用。
/// </summary>
internal static class GenericMmoCombatHelper
{
    private static long _eventIdSeq;

    public static void ApplyDamageAndSync(
        EcsSceneInstance scene,
        AoiEntityKey attackerKey,
        Entity targetEntity,
        AoiEntityKey targetKey,
        int damage,
        byte floatFlags,
        long nowMs,
        Func<AoiEntityKey, bool> isLootOwnerValid)
    {
        var world = scene.World;
        var vitalPool = world.GetPool<VitalComponent>();
        var tagPool = world.GetPool<StateTagComponent>();
        var profilePool = world.GetPool<CombatProfileComponent>();

        if (!vitalPool.Has(targetEntity) || !tagPool.Has(targetEntity)) return;
        ref var tags = ref tagPool.Get(targetEntity);
        if (tags.IsDead) return;

        ref var vital = ref vitalPool.Get(targetEntity);
        if (damage > 0)
        {
            vital.Hp = Math.Max(0, vital.Hp - damage);
            vital.Dirty = true;

            // 若目标挂载了仇恨表（如怪物），累加攻击者仇恨值
            if (profilePool.TryGet(targetEntity, out var targetProfile) && targetProfile.Threat is not null)
            {
                targetProfile.Threat.AddThreat(attackerKey, damage, nowMs);
            }
        }

        // 收集该目标在 AOI 中的全部目击观察者（若目标自身是玩家则一并包含）
        scene.Aoi.CopyObserversOf(targetKey, scene.ObserverScratch, includeSelfIfPlayer: true);
        var obsSpan = CollectionsMarshal.AsSpan(scene.ObserverScratch);

        // Tier-3 瞬态效果帧：广播伤害飘字
        if (obsSpan.Length > 0)
        {
            var dmgPayload = SimPayloadCodec.EncodeDamageFloat(
                scene.PayloadArena, attackerKey, targetKey, damage, floatFlags);
            scene.Sync.BroadcastTransient(obsSpan, SimProtoIds.DamageFloatNotify, 0, dmgPayload);
        }

        if (vital.Hp <= 0)
        {
            // 致命一击：切换为死亡状态并重置怪物 AI 状态
            tags.BaseTags |= StateTagFlags.Dead;

            var aiPool = world.GetPool<MonsterAiComponent>();
            if (aiPool.Has(targetEntity))
            {
                ref var ai = ref aiPool.Get(targetEntity);
                ai.State = MonsterAiState.Dead;
                ai.TargetKey = default;
                ai.DeadSinceMs = nowMs;
            }

            // 解析最终掉落归属者（首刀归属优先，超时或失效时自动转移给最高仇恨有效攻击者）
            var lootOwner = attackerKey;
            if (profilePool.TryGet(targetEntity, out var prof) && prof.Threat is not null)
            {
                var resolved = prof.Threat.ResolveLootOwner(nowMs, 15_000, isLootOwnerValid);
                if (resolved.Kind != EntityKind.Unknown) lootOwner = resolved;
                prof.Threat.Clear();
                prof.Buffs.Clear();
            }

            // Tier-1 关键状态帧（isDestroy = true：打下因果墓碑，自动过滤掉死亡前同窗口内的陈旧移动/血量快照）
            if (obsSpan.Length > 0)
            {
                var diePayload = SimPayloadCodec.EncodeEntityDie(scene.PayloadArena, targetKey, attackerKey);
                scene.Sync.BroadcastState(obsSpan, targetKey, SimProtoIds.EntityDieNotify, 0, diePayload, isDestroy: true);
            }

            // 写入异步 Outbox 战斗结算事件，供外围业务集群（Orleans / DB / 掉落服务）幂等消费
            scene.EventSink.Emit(new BattleSettlementEvent
            {
                EventId = Interlocked.Increment(ref _eventIdSeq),
                Kind = targetKey.Kind == EntityKind.Player ? BattleEventKind.PlayerDied : BattleEventKind.EntityKilled,
                SceneId = scene.SceneId,
                TimestampMs = nowMs,
                Actor = lootOwner,
                Target = targetKey,
                Param1 = attackerKey.Id,
            });
        }
        else if (damage > 0 && obsSpan.Length > 0)
        {
            // Tier-2 状态快照帧：按 SyncDomain.Hp 语义域合并下发最新血量
            var hpPayload = SimPayloadCodec.EncodeHpSnapshot(scene.PayloadArena, targetKey, in vital);
            scene.Sync.BroadcastSnapshot(obsSpan, targetKey, SyncDomain.Hp, SimProtoIds.EntityHpSnapshot, 0, hpPayload);
        }
    }
}

/// <summary>
/// 阶段 1：输入排空系统，将外部投递的 <see cref="SceneInput"/> 指令（进场、离场、移动、施法）确定性地转化为 ECS 意图组件。
/// </summary>
/// <param name="scene">所属 ECS 场景实例。</param>
public sealed class GenericInputDrainSystem(EcsSceneInstance scene) : ISceneSystem
{
    /// <inheritdoc />
    public string Name => nameof(GenericInputDrainSystem);

    /// <inheritdoc />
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
                        HandlePlayerEnter(in input);
                        break;
                    case SceneInputKind.PlayerLeave:
                        scene.DespawnEntity(new AoiEntityKey(EntityKind.Player, input.RoleId));
                        break;
                    case SceneInputKind.PlayerPacket:
                        HandlePlayerPacket(in input);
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

    private void HandlePlayerEnter(in SceneInput input)
    {
        var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
        var existing = scene.ResolveEntity(key);
        if (!existing.IsNull)
        {
            ref var tr = ref scene.World.Get<Transform2DComponent>(existing);
            tr.X = input.X;
            tr.Y = input.Y;
            tr.Heading = input.Heading;
            scene.AoiDiffScratch.Clear();
            scene.Aoi.UpdatePosition(key, tr.X, tr.Y, scene.AoiDiffScratch);
            scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);
            return;
        }

        var entity = scene.SpawnEntity(
            key,
            input.X,
            input.Y,
            input.Heading,
            maxHp: 2000,
            maxMp: 500,
            moveSpeed: 380f,
            faction: 1,
            isObserver: true,
            gatewayNodeId: input.GatewayNodeId);

        var profile = scene.World.Get<CombatProfileComponent>(entity);
        profile.Attrs.SetBase(GenericAttrIds.Attack, 120);
        profile.Attrs.SetBase(GenericAttrIds.Defense, 25);
        profile.Attrs.SetBase(GenericAttrIds.CritRateBp, 1500);
        profile.Attrs.SetBase(GenericAttrIds.CritDamageBp, 15000);
        profile.Attrs.SetBase(GenericAttrIds.DodgeRateBp, 500);
    }

    private void HandlePlayerPacket(in SceneInput input)
    {
        var key = new AoiEntityKey(EntityKind.Player, input.RoleId);
        var entity = scene.ResolveEntity(key);
        if (entity.IsNull) return;

        if (scene.World.Has<PlayerBindingComponent>(entity))
        {
            scene.World.Get<PlayerBindingComponent>(entity).LastInputMessageId = input.MessageId;
        }

        if (input.ProtoId == SimProtoIds.PlayerMoveSync && input.RentedPayload is not null && input.PayloadLength >= 12)
        {
            var span = input.RentedPayload.AsSpan(0, input.PayloadLength);
            var tx = BinaryPrimitives.ReadSingleBigEndian(span[0..4]);
            var ty = BinaryPrimitives.ReadSingleBigEndian(span[4..8]);
            var heading = BinaryPrimitives.ReadSingleBigEndian(span[8..12]);
            var isStop = input.PayloadLength >= 13 && span[12] != 0;

            scene.World.Set(entity, new MoveIntentComponent
            {
                TargetX = tx,
                TargetY = ty,
                Heading = heading,
                IsStop = isStop,
                HasIntent = true,
            });
        }
        else if (input.ProtoId == SimProtoIds.PlayerSkillCastReq && input.RentedPayload is not null && input.PayloadLength >= 13)
        {
            // 技能请求大端序载荷布局：[skillId:4B][targetKind:1B][targetId:8B]
            var span = input.RentedPayload.AsSpan(0, input.PayloadLength);
            var skillId = BinaryPrimitives.ReadInt32BigEndian(span[0..4]);
            var targetKind = (EntityKind)span[4];
            var targetId = BinaryPrimitives.ReadInt64BigEndian(span[5..13]);

            scene.World.Set(entity, new AttackIntentComponent
            {
                TargetKey = new AoiEntityKey(targetKind, targetId),
                SkillId = skillId,
                BasePower = skillId == 2 ? 40 : 10,
                SkillMultiplierBp = skillId == 2 ? 13000 : 10000,
                Range = 550f,
                CooldownMs = skillId == 2 ? 2000 : 600,
                ApplyBuffId = skillId == 2 ? GenericMmoBuffs.PoisonDotId : 0,
                HasIntent = true,
            });
        }
    }
}

/// <summary>
/// 阶段 2：Buff 周期结算系统，推进全部实体的 Buff/DoT/HoT 计时器、同步 <see cref="StateTagComponent.BuffTags"/>，并仅在存在脏标记时重算 <see cref="AttrTable"/>。
/// </summary>
public sealed class GenericBuffTickSystem : ISceneSystem, IBuffTickCallback
{
    private readonly EcsSceneInstance _scene;
    private readonly Func<AoiEntityKey, bool> _isValidOwnerDelegate;
    private long _currentNowMs;
    private Entity _currentEntity;

    /// <inheritdoc />
    public string Name => nameof(GenericBuffTickSystem);

    /// <summary>
    /// 初始化 Buff 周期结算系统。
    /// </summary>
    /// <param name="scene">所属 ECS 场景实例。</param>
    public GenericBuffTickSystem(EcsSceneInstance scene)
    {
        _scene = scene;
        _isValidOwnerDelegate = IsValidOwner;
    }

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        _currentNowMs = ctx.NowMs;
        var world = ctx.World;
        var profilePool = world.GetPool<CombatProfileComponent>();
        var idPool = world.GetPool<EntityIdentityComponent>();
        var tagPool = world.GetPool<StateTagComponent>();

        var entities = profilePool.Entities;
        var profiles = profilePool.Values;

        for (var i = 0; i < profiles.Length; i++)
        {
            var profile = profiles[i];
            if (profile.Buffs.Count == 0 && !profile.Buffs.AttrsDirty) continue;

            var entity = entities[i];
            if (!idPool.TryGet(entity, out var id)) continue;

            _currentEntity = entity;
            profile.Buffs.Tick(id.Key, ctx.NowMs, this);

            if (tagPool.Has(entity))
            {
                tagPool.Get(entity).BuffTags = profile.Buffs.ActiveTags;
            }

            if (profile.Buffs.AttrsDirty)
            {
                profile.Buffs.ApplyModifiersTo(profile.Attrs);
            }
        }
    }

    /// <inheritdoc />
    public void OnBuffTick(AoiEntityKey target, in BuffInstance buff)
    {
        if (buff.Definition.Category == BuffCategory.Dot && buff.Definition.TickValue > 0)
        {
            var dotDmg = buff.Definition.TickValue * buff.Stacks;
            GenericMmoCombatHelper.ApplyDamageAndSync(
                _scene,
                buff.Source,
                _currentEntity,
                target,
                dotDmg,
                floatFlags: 4, // 持续伤害（DoT）飘字位标记
                _currentNowMs,
                _isValidOwnerDelegate);
        }
        else if (buff.Definition.Category == BuffCategory.Hot && buff.Definition.TickValue > 0)
        {
            var vitalPool = _scene.World.GetPool<VitalComponent>();
            if (vitalPool.Has(_currentEntity))
            {
                ref var vital = ref vitalPool.Get(_currentEntity);
                if (vital.Hp > 0 && vital.Hp < vital.MaxHp)
                {
                    vital.Hp = Math.Min(vital.MaxHp, vital.Hp + buff.Definition.TickValue * buff.Stacks);
                    vital.Dirty = true;
                }
            }
        }
    }

    /// <inheritdoc />
    public void OnBuffExpired(AoiEntityKey target, in BuffInstance buff)
    {
        // 状态标签与属性表会在 BuffContainer.Tick() 返回后立即统一重算，此处无需重复处理
    }

    private bool IsValidOwner(AoiEntityKey key)
    {
        var e = _scene.ResolveEntity(key);
        if (e.IsNull) return false;
        return _scene.World.TryGet<StateTagComponent>(e, out var tags) && !tags.IsDead;
    }
}

/// <summary>
/// 阶段 3：动态刷怪区冻结/唤醒状态机与零分配原地复活系统。
/// </summary>
/// <remarks>
/// 定期扫描各刷怪区周边玩家存在性：无玩家时冻结怪物群体以大幅削减大地图 AI CPU 开销，有玩家进入时瞬间唤醒并原地复活已阵亡怪物。
/// </remarks>
public sealed class SpawnAreaFreezeSystem : ISceneSystem
{
    private readonly EcsSceneInstance _scene;
    private readonly List<SpawnAreaState> _areas;
    private long _nextCheckMs;
    private readonly int _checkIntervalMs;

    /// <inheritdoc />
    public string Name => nameof(SpawnAreaFreezeSystem);
    /// <summary>获取受当前系统托管的全部刷怪区只读列表。</summary>
    public IReadOnlyList<SpawnAreaState> Areas => _areas;
    /// <summary>获取最近一次巡检时处于活跃状态的刷怪区数量。</summary>
    public int ActiveAreaCount { get; private set; }
    /// <summary>获取最近一次巡检时处于冻结节能状态的刷怪区数量。</summary>
    public int FrozenAreaCount { get; private set; }

    /// <summary>
    /// 初始化动态刷怪区冻结与复活管理系统。
    /// </summary>
    /// <param name="scene">所属 ECS 场景实例。</param>
    /// <param name="areas">场景内的刷怪区状态列表。</param>
    /// <param name="checkIntervalMs">刷怪区玩家活跃度巡检间隔（毫秒，最小 50ms，默认 250ms）。</param>
    public SpawnAreaFreezeSystem(EcsSceneInstance scene, List<SpawnAreaState> areas, int checkIntervalMs = 250)
    {
        _scene = scene;
        _areas = areas;
        _checkIntervalMs = Math.Max(50, checkIntervalMs);
    }

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        if (ctx.NowMs < _nextCheckMs) return;
        _nextCheckMs = ctx.NowMs + _checkIntervalMs;

        var world = ctx.World;
        var tagPool = world.GetPool<StateTagComponent>();
        var aiPool = world.GetPool<MonsterAiComponent>();
        var vitalPool = world.GetPool<VitalComponent>();
        var trPool = world.GetPool<Transform2DComponent>();
        var idPool = world.GetPool<EntityIdentityComponent>();

        var activeCount = 0;
        var frozenCount = 0;

        for (var a = 0; a < _areas.Count; a++)
        {
            var area = _areas[a];
            _scene.Aoi.QueryInRadius(
                area.CenterX,
                area.CenterY,
                area.ActivationRadius,
                EntityKind.Player,
                _scene.SpatialQueryScratch);

            var hasPlayers = _scene.SpatialQueryScratch.Count > 0;
            if (hasPlayers)
            {
                area.LastPlayerSeenMs = ctx.NowMs;
                if (!area.IsActive)
                {
                    area.IsActive = true;
                    SetAreaFrozen(area, frozen: false, tagPool);
                }
            }
            else if (area.IsActive && ctx.NowMs - area.LastPlayerSeenMs >= area.FreezeGraceMs)
            {
                area.IsActive = false;
                SetAreaFrozen(area, frozen: true, tagPool);
            }

            if (area.IsActive)
            {
                activeCount++;
                // 检查区域内已阵亡怪物，满足复活冷却时执行零分配原地复活
                for (var m = 0; m < area.Monsters.Count; m++)
                {
                    var monster = area.Monsters[m];
                    if (!world.IsAlive(monster) || !aiPool.Has(monster)) continue;

                    ref var ai = ref aiPool.Get(monster);
                    if (ai.State == MonsterAiState.Dead && ctx.NowMs - ai.DeadSinceMs >= area.RespawnDelayMs)
                    {
                        RespawnMonsterInPlace(monster, ref ai, tagPool, vitalPool, trPool, idPool);
                    }
                }
            }
            else
            {
                frozenCount++;
            }
        }

        ActiveAreaCount = activeCount;
        FrozenAreaCount = frozenCount;
    }

    private static void SetAreaFrozen(SpawnAreaState area, bool frozen, ComponentPool<StateTagComponent> tagPool)
    {
        for (var i = 0; i < area.Monsters.Count; i++)
        {
            var m = area.Monsters[i];
            if (!tagPool.Has(m)) continue;
            ref var tags = ref tagPool.Get(m);
            if (frozen)
                tags.BaseTags |= StateTagFlags.Frozen;
            else
                tags.BaseTags &= ~StateTagFlags.Frozen;
        }
    }

    private void RespawnMonsterInPlace(
        Entity monster,
        ref MonsterAiComponent ai,
        ComponentPool<StateTagComponent> tagPool,
        ComponentPool<VitalComponent> vitalPool,
        ComponentPool<Transform2DComponent> trPool,
        ComponentPool<EntityIdentityComponent> idPool)
    {
        ai.State = MonsterAiState.Idle;
        ai.TargetKey = default;
        ai.DeadSinceMs = 0;

        if (tagPool.Has(monster))
        {
            tagPool.Get(monster).BaseTags &= ~StateTagFlags.Dead;
        }

        ref var vital = ref vitalPool.Get(monster);
        vital.Hp = vital.MaxHp;
        vital.Dirty = false;

        ref var tr = ref trPool.Get(monster);
        tr.X = ai.SpawnX;
        tr.Y = ai.SpawnY;

        var key = idPool.Get(monster).Key;
        _scene.AoiDiffScratch.Clear();
        _scene.Aoi.UpdatePosition(key, tr.X, tr.Y, _scene.AoiDiffScratch);
        _scene.EnqueueAoiDiffToSync(_scene.AoiDiffScratch);

        _scene.Aoi.CopyObserversOf(key, _scene.ObserverScratch);
        if (_scene.ObserverScratch.Count > 0)
        {
            var obsSpan = CollectionsMarshal.AsSpan(_scene.ObserverScratch);
            var enterPayload = SimPayloadCodec.EncodeEntityEnter(_scene.PayloadArena, key, in tr, in vital, StateTagFlags.None);
            _scene.Sync.BroadcastState(obsSpan, key, SimProtoIds.EntityEnterNotify, 0, enterPayload, isDestroy: false);
        }
    }
}

/// <summary>
/// 阶段 4：通用七状态怪物 AI 状态机系统（待机 / 巡逻 / 追击 / 普攻 / 施法 / 脱战返回 / 死亡）。
/// </summary>
/// <remarks>
/// 以 O(1) 位运算快速跳过冻结态（<see cref="StateTagFlags.Frozen"/>）和死亡态怪物，并通过错峰定时索敌避免大批量怪物同帧扫描引起帧耗时尖峰。
/// </remarks>
public sealed class MonsterAiSystem : ISceneSystem
{
    private readonly EcsSceneInstance _scene;
    private readonly Func<AoiEntityKey, bool> _isValidTargetDelegate;

    /// <inheritdoc />
    public string Name => nameof(MonsterAiSystem);
    /// <summary>获取最近一帧实际参与状态机决策运算的活跃怪物数量。</summary>
    public int LastActiveAiEvaluated { get; private set; }

    /// <summary>
    /// 初始化怪物 AI 状态机系统。
    /// </summary>
    /// <param name="scene">所属 ECS 场景实例。</param>
    public MonsterAiSystem(EcsSceneInstance scene)
    {
        _scene = scene;
        _isValidTargetDelegate = IsTargetValid;
    }

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        var world = ctx.World;
        var aiPool = world.GetPool<MonsterAiComponent>();
        var trPool = world.GetPool<Transform2DComponent>();
        var tagPool = world.GetPool<StateTagComponent>();
        var idPool = world.GetPool<EntityIdentityComponent>();
        var profilePool = world.GetPool<CombatProfileComponent>();
        var vitalPool = world.GetPool<VitalComponent>();

        var entities = aiPool.Entities;
        var ais = aiPool.Values;
        var activeEvaluated = 0;

        for (var i = 0; i < ais.Length; i++)
        {
            ref var ai = ref ais[i];
            if (ai.State == MonsterAiState.Dead) continue;

            var entity = entities[i];
            var tags = tagPool.Get(entity);
            if ((tags.Combined & (StateTagFlags.Dead | StateTagFlags.Frozen)) != 0) continue;
            if (!tags.CanAct) continue;

            activeEvaluated++;
            ref var tr = ref trPool.Get(entity);
            var profile = profilePool.Get(entity);

            switch (ai.State)
            {
                case MonsterAiState.Idle:
                case MonsterAiState.Patrol:
                    HandleIdleOrPatrol(entity, ref ai, ref tr, profile, ctx.NowMs);
                    break;

                case MonsterAiState.Chase:
                    HandleChase(entity, ref ai, ref tr, profile, ctx.NowMs);
                    break;

                case MonsterAiState.Attack:
                case MonsterAiState.CastSkill:
                    HandleAttackOrSkill(entity, ref ai, ref tr, profile, ctx.NowMs);
                    break;

                case MonsterAiState.Return:
                    HandleReturn(entity, ref ai, ref tr, ref vitalPool.Get(entity));
                    break;
            }
        }

        LastActiveAiEvaluated = activeEvaluated;
    }

    private void HandleIdleOrPatrol(
        Entity entity,
        ref MonsterAiComponent ai,
        ref Transform2DComponent tr,
        CombatProfileComponent profile,
        long nowMs)
    {
        // 优先检查仇恨表是否已受到玩家攻击挑衅
        if (profile.Threat is not null && profile.Threat.EntryCount > 0)
        {
            var top = profile.Threat.EvaluateTarget(default, 1.2f, _isValidTargetDelegate);
            if (top.Kind != EntityKind.Unknown)
            {
                ai.TargetKey = top;
                ai.State = MonsterAiState.Chase;
                return;
            }
        }

        if (nowMs < ai.NextDecisionMs)
        {
            if (ai.State == MonsterAiState.Patrol)
            {
                MoveTowards(entity, tr.X, tr.Y, ai.PatrolTargetX, ai.PatrolTargetY);
            }
            return;
        }

        // 按 400..650ms 随机错峰执行主动索敌范围扫描
        ai.NextDecisionMs = nowMs + _scene.Random.NextInt(400, 651);
        _scene.Aoi.QueryInRadius(tr.X, tr.Y, ai.AggroRadius, EntityKind.Player, _scene.SpatialQueryScratch);

        var nearest = default(AoiEntityKey);
        var nearestDistSq = float.MaxValue;
        var trPool = _scene.World.GetPool<Transform2DComponent>();
        var tagPool = _scene.World.GetPool<StateTagComponent>();

        for (var i = 0; i < _scene.SpatialQueryScratch.Count; i++)
        {
            var candidateKey = _scene.SpatialQueryScratch[i];
            var candidateEntity = _scene.ResolveEntity(candidateKey);
            if (candidateEntity.IsNull) continue;
            if (tagPool.TryGet(candidateEntity, out var cTags) &&
                (cTags.Combined & (StateTagFlags.Dead | StateTagFlags.Hidden | StateTagFlags.Untargetable)) != 0)
            {
                continue;
            }

            ref var cTr = ref trPool.Get(candidateEntity);
            var dx = cTr.X - tr.X;
            var dy = cTr.Y - tr.Y;
            var dSq = dx * dx + dy * dy;
            if (dSq < nearestDistSq)
            {
                nearestDistSq = dSq;
                nearest = candidateKey;
            }
        }

        if (nearest.Kind != EntityKind.Unknown)
        {
            ai.TargetKey = nearest;
            ai.State = MonsterAiState.Chase;
            return;
        }

        // 未发现敌对目标时，按概率在出生点周边随机巡逻漫游
        if (_scene.Random.NextInt(0, 100) < 40)
        {
            var angle = _scene.Random.NextSingle() * MathF.Tau;
            var radius = _scene.Random.NextSingle() * ai.PatrolRadius;
            ai.PatrolTargetX = ai.SpawnX + MathF.Cos(angle) * radius;
            ai.PatrolTargetY = ai.SpawnY + MathF.Sin(angle) * radius;
            ai.State = MonsterAiState.Patrol;
            MoveTowards(entity, tr.X, tr.Y, ai.PatrolTargetX, ai.PatrolTargetY);
        }
        else
        {
            ai.State = MonsterAiState.Idle;
        }
    }

    private void HandleChase(
        Entity entity,
        ref MonsterAiComponent ai,
        ref Transform2DComponent tr,
        CombatProfileComponent profile,
        long nowMs)
    {
        // 拉扯脱战距离检查：远离出生点超过 LeashRadius 时清空仇恨并进入返回状态
        var homeDx = tr.X - ai.SpawnX;
        var homeDy = tr.Y - ai.SpawnY;
        if (homeDx * homeDx + homeDy * homeDy > ai.LeashRadius * ai.LeashRadius)
        {
            profile.Threat?.Clear();
            ai.TargetKey = default;
            ai.State = MonsterAiState.Return;
            return;
        }

        // 基于 1.2 倍滞回倍率重新评估当前仇恨目标，防止频繁 OT 抖动
        if (profile.Threat is not null && profile.Threat.EntryCount > 0)
        {
            ai.TargetKey = profile.Threat.EvaluateTarget(ai.TargetKey, 1.2f, _isValidTargetDelegate);
        }

        var targetEntity = _scene.ResolveEntity(ai.TargetKey);
        if (targetEntity.IsNull || !IsTargetValid(ai.TargetKey))
        {
            ai.TargetKey = default;
            ai.State = MonsterAiState.Return;
            return;
        }

        ref var targetTr = ref _scene.World.Get<Transform2DComponent>(targetEntity);
        var dx = targetTr.X - tr.X;
        var dy = targetTr.Y - tr.Y;
        var distSq = dx * dx + dy * dy;

        if (distSq <= ai.AttackRange * ai.AttackRange)
        {
            ai.State = profile.Cooldowns.IsReady(201, nowMs) ? MonsterAiState.CastSkill : MonsterAiState.Attack;
            HandleAttackOrSkill(entity, ref ai, ref tr, profile, nowMs);
            return;
        }

        MoveTowards(entity, tr.X, tr.Y, targetTr.X, targetTr.Y);
    }

    private void HandleAttackOrSkill(
        Entity entity,
        ref MonsterAiComponent ai,
        ref Transform2DComponent tr,
        CombatProfileComponent profile,
        long nowMs)
    {
        var targetEntity = _scene.ResolveEntity(ai.TargetKey);
        if (targetEntity.IsNull || !IsTargetValid(ai.TargetKey))
        {
            ai.TargetKey = default;
            ai.State = MonsterAiState.Return;
            return;
        }

        ref var targetTr = ref _scene.World.Get<Transform2DComponent>(targetEntity);
        var dx = targetTr.X - tr.X;
        var dy = targetTr.Y - tr.Y;
        if (dx * dx + dy * dy > ai.AttackRange * ai.AttackRange * 1.15f)
        {
            ai.State = MonsterAiState.Chase;
            return;
        }

        var useSpecial = ai.State == MonsterAiState.CastSkill && profile.Cooldowns.IsReady(201, nowMs);
        var skillId = useSpecial ? 201 : 200;
        var cdMs = useSpecial ? ai.SpecialSkillCooldownMs : ai.AttackCooldownMs;

        if (profile.Cooldowns.IsReady(skillId, nowMs))
        {
            _scene.World.Set(entity, new AttackIntentComponent
            {
                TargetKey = ai.TargetKey,
                SkillId = skillId,
                BasePower = useSpecial ? 30 : 8,
                SkillMultiplierBp = useSpecial ? 12500 : 10000,
                Range = ai.AttackRange * 1.2f,
                CooldownMs = cdMs,
                ApplyBuffId = useSpecial ? GenericMmoBuffs.PoisonDotId : 0,
                HasIntent = true,
            });
            ai.State = MonsterAiState.Attack;
        }
    }

    private void HandleReturn(
        Entity entity,
        ref MonsterAiComponent ai,
        ref Transform2DComponent tr,
        ref VitalComponent vital)
    {
        var dx = ai.SpawnX - tr.X;
        var dy = ai.SpawnY - tr.Y;
        if (dx * dx + dy * dy <= 2500f) // 距离出生点 50 世界单位以内即视为归位
        {
            tr.X = ai.SpawnX;
            tr.Y = ai.SpawnY;
            vital.Hp = vital.MaxHp;
            ai.State = MonsterAiState.Idle;
            _scene.World.Set(entity, new MoveIntentComponent
            {
                TargetX = ai.SpawnX,
                TargetY = ai.SpawnY,
                Heading = tr.Heading,
                IsStop = true,
                HasIntent = true,
            });
            return;
        }

        MoveTowards(entity, tr.X, tr.Y, ai.SpawnX, ai.SpawnY);
    }

    private void MoveTowards(Entity entity, float x, float y, float tx, float ty)
    {
        var heading = MathF.Atan2(ty - y, tx - x);
        _scene.World.Set(entity, new MoveIntentComponent
        {
            TargetX = tx,
            TargetY = ty,
            Heading = heading,
            IsStop = false,
            HasIntent = true,
        });
    }

    private bool IsTargetValid(AoiEntityKey key)
    {
        var e = _scene.ResolveEntity(key);
        if (e.IsNull) return false;
        return _scene.World.TryGet<StateTagComponent>(e, out var tags) &&
               (tags.Combined & (StateTagFlags.Dead | StateTagFlags.Hidden | StateTagFlags.Untargetable)) == 0;
    }
}

/// <summary>
/// 阶段 5：通用战斗攻击结算系统，依次校验动作状态、技能射程与冷却，调用可插拔的 <see cref="IDamageRule"/> 计算伤害，并联动 Buff 施加、仇恨累加、同步下发与 Outbox 结算。
/// </summary>
public sealed class GenericCombatSystem : ISceneSystem
{
    private readonly EcsSceneInstance _scene;
    private readonly Func<AoiEntityKey, bool> _isValidOwnerDelegate;

    /// <inheritdoc />
    public string Name => nameof(GenericCombatSystem);
    /// <summary>获取自场景启动以来累计完成公式结算的攻击总次数。</summary>
    public long TotalAttacksResolved { get; private set; }

    /// <summary>
    /// 初始化通用战斗结算系统。
    /// </summary>
    /// <param name="scene">所属 ECS 场景实例。</param>
    public GenericCombatSystem(EcsSceneInstance scene)
    {
        _scene = scene;
        _isValidOwnerDelegate = IsValidOwner;
    }

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        var world = ctx.World;
        var intentPool = world.GetPool<AttackIntentComponent>();
        if (intentPool.Count == 0) return;

        var idPool = world.GetPool<EntityIdentityComponent>();
        var trPool = world.GetPool<Transform2DComponent>();
        var tagPool = world.GetPool<StateTagComponent>();
        var profilePool = world.GetPool<CombatProfileComponent>();

        var entities = intentPool.Entities;
        var intents = intentPool.Values;

        for (var i = 0; i < intents.Length; i++)
        {
            ref var intent = ref intents[i];
            if (!intent.HasIntent) continue;
            intent.HasIntent = false;

            var attackerEntity = entities[i];
            if (!tagPool.TryGet(attackerEntity, out var atkTags) || !atkTags.CanAct) continue;

            var targetEntity = _scene.ResolveEntity(intent.TargetKey);
            if (targetEntity.IsNull || !tagPool.TryGet(targetEntity, out var tgtTags) || tgtTags.IsDead) continue;

            ref var atkTr = ref trPool.Get(attackerEntity);
            ref var tgtTr = ref trPool.Get(targetEntity);
            var dx = tgtTr.X - atkTr.X;
            var dy = tgtTr.Y - atkTr.Y;
            if (dx * dx + dy * dy > intent.Range * intent.Range) continue;

            var atkProfile = profilePool.Get(attackerEntity);
            if (!atkProfile.Cooldowns.IsReady(intent.SkillId, ctx.NowMs)) continue;

            var tgtProfile = profilePool.Get(targetEntity);
            var atkKey = idPool.Get(attackerEntity).Key;

            atkProfile.Cooldowns.Trigger(intent.SkillId, ctx.NowMs, intent.CooldownMs);

            var outcome = _scene.DamageRule.Calculate(new DamageRequest
            {
                Attacker = atkKey,
                Target = intent.TargetKey,
                SkillId = intent.SkillId,
                BasePower = intent.BasePower,
                SkillMultiplierBp = intent.SkillMultiplierBp,
                AttackerAttrs = atkProfile.Attrs,
                TargetAttrs = tgtProfile.Attrs,
                TargetTags = tgtTags.Combined,
                CanCrit = true,
                NowMs = ctx.NowMs,
            }, _scene.Random);

            TotalAttacksResolved++;

            if (outcome.IsImmune) continue;

            byte flags = outcome.IsDodged ? (byte)2 : (outcome.IsCrit ? (byte)1 : (byte)0);

            // 命中且未闪避时，按技能配置为目标施加附加 Buff
            if (!outcome.IsDodged && intent.ApplyBuffId != 0)
            {
                var buffDef = GenericMmoBuffs.Resolve(intent.ApplyBuffId);
                if (buffDef is not null)
                {
                    tgtProfile.Buffs.Apply(atkKey, buffDef, ctx.NowMs);
                    tagPool.Get(targetEntity).BuffTags = tgtProfile.Buffs.ActiveTags;
                }
            }

            GenericMmoCombatHelper.ApplyDamageAndSync(
                _scene,
                atkKey,
                targetEntity,
                intent.TargetKey,
                outcome.FinalDamage,
                flags,
                ctx.NowMs,
                _isValidOwnerDelegate);
        }
    }

    private bool IsValidOwner(AoiEntityKey key)
    {
        var e = _scene.ResolveEntity(key);
        if (e.IsNull) return false;
        return _scene.World.TryGet<StateTagComponent>(e, out var tags) && !tags.IsDead;
    }
}

/// <summary>
/// 阶段 6：移动与 AOI 联动系统，消费 <see cref="MoveIntentComponent"/>、推进二维坐标、更新双环滞回 AOI，并将最新移动/停步状态入队为 Tier-2 位置快照。
/// </summary>
/// <param name="scene">所属 ECS 场景实例。</param>
public sealed class GenericMovementAndAoiSystem(EcsSceneInstance scene) : ISceneSystem
{
    /// <inheritdoc />
    public string Name => nameof(GenericMovementAndAoiSystem);

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        var world = ctx.World;
        var movePool = world.GetPool<MoveIntentComponent>();
        if (movePool.Count == 0) return;

        var trPool = world.GetPool<Transform2DComponent>();
        var idPool = world.GetPool<EntityIdentityComponent>();
        var tagPool = world.GetPool<StateTagComponent>();
        var bindPool = world.GetPool<PlayerBindingComponent>();

        var entities = movePool.Entities;
        var moves = movePool.Values;

        for (var i = 0; i < moves.Length; i++)
        {
            ref var intent = ref moves[i];
            if (!intent.HasIntent) continue;
            intent.HasIntent = false;

            var entity = entities[i];
            if (!tagPool.TryGet(entity, out var tags) || !tags.CanMove) continue;

            ref var tr = ref trPool.Get(entity);
            var key = idPool.Get(entity).Key;

            var dx = intent.TargetX - tr.X;
            var dy = intent.TargetY - tr.Y;
            var distSq = dx * dx + dy * dy;
            var maxStep = tr.MoveSpeed * ctx.DeltaSeconds;

            if (intent.IsStop || distSq <= maxStep * maxStep)
            {
                tr.X = intent.TargetX;
                tr.Y = intent.TargetY;
            }
            else
            {
                var invDist = 1.0f / MathF.Sqrt(distSq);
                tr.X += dx * invDist * maxStep;
                tr.Y += dy * invDist * maxStep;
            }

            tr.Heading = intent.Heading;
            tr.Stopped = intent.IsStop;
            tr.Dirty = false;

            // 1. 更新双环滞回 AOI 索引并派发产生的 Tier-1 进出视野通知
            scene.AoiDiffScratch.Clear();
            scene.Aoi.UpdatePosition(key, tr.X, tr.Y, scene.AoiDiffScratch);
            if (scene.AoiDiffScratch.Enters.Count > 0 || scene.AoiDiffScratch.Leaves.Count > 0)
            {
                scene.EnqueueAoiDiffToSync(scene.AoiDiffScratch);
            }

            // 2. 广播 Tier-2 位置快照（同窗口内 Stop 与 Move 共用 SyncDomain.Position 语义域，停步帧自动覆盖旧移动帧）
            scene.Aoi.CopyObserversOf(key, scene.ObserverScratch, includeSelfIfPlayer: key.Kind == EntityKind.Player);
            if (scene.ObserverScratch.Count > 0)
            {
                var msgId = bindPool.TryGet(entity, out var bind) ? bind.LastInputMessageId : 0u;
                var protoId = intent.IsStop ? SimProtoIds.EntityStopSnapshot : SimProtoIds.EntityMoveSnapshot;
                var payload = SimPayloadCodec.EncodeMoveOrStop(scene.PayloadArena, key, in tr);
                var obsSpan = CollectionsMarshal.AsSpan(scene.ObserverScratch);

                scene.Sync.BroadcastSnapshot(obsSpan, key, SyncDomain.Position, protoId, msgId, payload);
            }
        }
    }
}
