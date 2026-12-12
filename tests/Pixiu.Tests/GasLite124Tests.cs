using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Sync;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.2.4 版本新增的 NativeAOT 零 GC GAS-Lite 战斗机制骨架四大原语：
/// 1) <see cref="ChargeCooldownTable"/> 与 <see cref="AbilityTimelineRunner"/>（多充能惰性恢复、GCD、前摇/多段帧/后摇取消、状态标签与移动零幽灵帧自动打断、回调重入守卫）；
/// 2) <see cref="SpatialTargetQuery"/>（AOI 稀疏网格零装箱访客 + 五种几何形状 + 阵营/状态掩码过滤 + Top-K 原地排序 + 0 B 堆分配证明）；
/// 3) <see cref="ProjectileArena"/> 与 <see cref="HitDeduplicator"/>（胶囊体连续扫掠防高速穿模、hitT 碰撞先后顺序、回旋镖往返双段、追踪丢失策略、地面法阵与分裂重入安全 + 0 B 堆分配证明）；
/// 4) <see cref="CombatHookPipeline"/> 与 <see cref="DamageShieldBar"/>（最早过期优先护盾、免死锁血、吸血联动、双向无限反伤与伤害-治疗交叉环路硬熔断防栈溢出 + 0 B 堆分配证明）。
/// </summary>
public sealed class GasLite124Tests
{
    private sealed class NullOutboundSink : ISceneOutboundSink
    {
        public static readonly NullOutboundSink Instance = new();

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload) => ValueTask.CompletedTask;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  1. ChargeCooldownTable & AbilityTimelineRunner
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ChargeCooldownTable_MultiChargeContinuousTimer_ModifyCooldownCarryOver_AndGcd()
    {
        var cd = new ChargeCooldownTable();
        const int blinkId = 101;
        cd.Configure(blinkId, maxCharges: 3, rechargeMs: 4000, nowMs: 0);

        Assert.Equal(3, cd.GetAvailableCharges(blinkId, nowMs: 0));
        Assert.Equal(0, cd.NextChargeRemainingMs(blinkId, nowMs: 0));

        // t = 1000 消耗第 1 层 -> 剩 2 层，充能计时器定格在 5000ms
        Assert.True(cd.TryConsumeCharge(blinkId, nowMs: 1000, rechargeMs: 4000, maxCharges: 3));
        Assert.Equal(2, cd.GetAvailableCharges(blinkId, nowMs: 1000));
        Assert.Equal(4000, cd.NextChargeRemainingMs(blinkId, nowMs: 1000));

        // t = 2500 连续消耗第 2 层 -> 剩 1 层，已在运转的首层恢复时刻仍保持在 5000ms（剩余 2500ms），不被重置！
        Assert.True(cd.TryConsumeCharge(blinkId, nowMs: 2500, rechargeMs: 4000, maxCharges: 3));
        Assert.Equal(1, cd.GetAvailableCharges(blinkId, nowMs: 2500));
        Assert.Equal(2500, cd.NextChargeRemainingMs(blinkId, nowMs: 2500));

        // t = 3000 触发被动“减少 2600ms 冷却”：距 5000ms 原本差 2000ms，缩短 2600ms 后立即恢复 1 层（1 -> 2），且溢出 600ms 滚入下一层（剩 3400ms）！
        cd.ModifyCooldown(blinkId, nowMs: 3000, deltaMs: -2600);
        Assert.Equal(2, cd.GetAvailableCharges(blinkId, nowMs: 3000));
        Assert.Equal(3400, cd.NextChargeRemainingMs(blinkId, nowMs: 3000));

        // t = 6400 全部 3 层恢复满额
        Assert.Equal(3, cd.GetAvailableCharges(blinkId, nowMs: 6400));
        Assert.Equal(0, cd.NextChargeRemainingMs(blinkId, nowMs: 6400));

        // GCD 校验
        cd.TriggerGcd(nowMs: 7000, gcdMs: 1500);
        Assert.False(cd.IsGcdReady(7500));
        Assert.Equal(1000, cd.GcdRemainingMs(7500));
        Assert.True(cd.IsGcdReady(8500));
    }

    private sealed class RecordingAbilityCallbacks : IAbilityLifecycleCallbacks
    {
        public bool AllowCost { get; set; } = true;
        public List<(int AbilityId, int HitIndex, long TriggerMs)> Hits { get; } = [];
        public List<(int AbilityId, AbilityInterruptReason Reason)> Interrupts { get; } = [];
        public List<(int AbilityId, bool RecoveryCanceled)> Completions { get; } = [];
        public Action<int>? OnHitHook { get; set; }

        public bool TryConsumeCost(AoiEntityKey caster, AbilityDefinition definition, in AbilityTargetSpec target) => AllowCost;

        public void OnAbilityHit(in AbilityCastSnapshot cast, int hitIndex)
        {
            Hits.Add((cast.Definition.AbilityId, hitIndex, cast.TriggerMs));
            OnHitHook?.Invoke(hitIndex);
        }

        public void OnCastInterrupted(in AbilityCastSnapshot cast, AbilityInterruptReason reason) =>
            Interrupts.Add((cast.Definition.AbilityId, reason));

        public void OnCastCompleted(in AbilityCastSnapshot cast, bool recoveryCanceled) =>
            Completions.Add((cast.Definition.AbilityId, recoveryCanceled));
    }

    [Fact]
    public void AbilityTimeline_MultiHit_RecoveryCancel_ZeroGhostHitOnStunAndMove_AndReentrancySafe()
    {
        var caster = new AoiEntityKey(EntityKind.Player, 1001);
        var cd = new ChargeCooldownTable();
        var runner = new AbilityTimelineRunner();
        var cb = new RecordingAbilityCallbacks();

        var comboSlash = new AbilityDefinition
        {
            AbilityId = 1,
            CooldownMs = 5000,
            GcdMs = 1000,
            WindupMs = 200,
            HitOffsetsMs = [0, 150, 300],
            RecoveryMs = 400,
            AllowCancelRecovery = true,
            GrantedCastingTags = StateTagFlags.Custom1, // 施法期间临时霸体标签
        };

        var instantFinisher = new AbilityDefinition
        {
            AbilityId = 2,
            CooldownMs = 3000,
            IgnoresGcd = true,
            WindupMs = 0,
            RecoveryMs = 0,
        };

        // 1. 起手进入 200ms 前摇
        var reject = runner.TryStartCast(caster, comboSlash, AbilityTargetSpec.FromDirection(Vec2.UnitX), nowMs: 1000, StateTagFlags.None, cd, cb);
        Assert.Equal(CastRejectReason.None, reject);
        Assert.Equal(AbilityPhase.Windup, runner.Phase);
        Assert.Equal(StateTagFlags.Custom1, runner.ActiveCastingTags);

        // 前摇期间尝试新施法应被 BusyCasting 拒绝
        Assert.Equal(
            CastRejectReason.BusyCasting,
            runner.TryStartCast(caster, instantFinisher, default, nowMs: 1100, StateTagFlags.None, cd, cb));

        // 推进至 1200ms（前摇结束 + 第 0 段命中），1350ms（第 1 段），1500ms（第 2 段 -> 进入 400ms 后摇，结束时刻 1900ms）
        runner.Tick(1200, StateTagFlags.None, isMoving: false, cd, cb);
        Assert.Single(cb.Hits);
        Assert.Equal(AbilityPhase.Channeling, runner.Phase);

        runner.Tick(1500, StateTagFlags.None, isMoving: false, cd, cb);
        Assert.Equal(3, cb.Hits.Count);
        Assert.Equal(AbilityPhase.Recovery, runner.Phase);
        // 后摇阶段不再持有前摇/引导期的临时霸体标签
        Assert.Equal(StateTagFlags.None, runner.ActiveCastingTags);

        // 2. 在 1600ms（后摇未结束）提前释放瞬发收尾技 -> 自动合法取消后摇并同步完成瞬发命中！
        Assert.Equal(
            CastRejectReason.None,
            runner.TryStartCast(caster, instantFinisher, default, nowMs: 1600, StateTagFlags.None, cd, cb));
        Assert.Contains((1, true), cb.Completions);
        Assert.Contains((2, false), cb.Completions);
        Assert.Equal(4, cb.Hits.Count);
        Assert.Equal(AbilityPhase.Idle, runner.Phase);

        // 3. 验证零幽灵帧：读条大招（OnWindupComplete 提交冷却），哪怕同一帧时间戳已跨过前摇结束点，只要本帧携带 Stunned 标签，绝不出刀且不耗大招充能！
        cb.Hits.Clear();
        cb.Interrupts.Clear();
        var ultimate = new AbilityDefinition
        {
            AbilityId = 3,
            CooldownMs = 60_000,
            CooldownTiming = CooldownCommitTiming.OnWindupComplete,
            InterruptCooldownMs = 1500,
            WindupMs = 500,
            InterruptOnMove = true,
        };

        Assert.Equal(CastRejectReason.None, runner.TryStartCast(caster, ultimate, default, nowMs: 3000, StateTagFlags.None, cd, cb));
        // 在 3600ms（原本 3500ms 就该出刀）被眩晕 -> 必须打断、0 命中、仅施加 1500ms 短惩罚锁而非 60s 大 CD！
        runner.Tick(3600, StateTagFlags.Stunned, isMoving: false, cd, cb);
        Assert.Empty(cb.Hits);
        Assert.Single(cb.Interrupts);
        Assert.Equal(AbilityInterruptReason.StateTagControl, cb.Interrupts[0].Reason);
        Assert.Equal(1500, cd.NextChargeRemainingMs(ultimate.EffectiveCooldownKey, 3600));
        Assert.Equal(1, cd.GetAvailableCharges(ultimate.EffectiveCooldownKey, 5100)); // 5100ms 即恢复可用

        // 4. 验证回调重入安全：多段引导技能在第 0 段命中回调中反伤致死（主动 Interrupt），后续第 1、2 段绝不越界或继续触发
        var channelBeam = new AbilityDefinition
        {
            AbilityId = 4,
            WindupMs = 0,
            HitOffsetsMs = [0, 0, 0], // 同帧连续 3 段
        };
        cb.OnHitHook = hitIdx =>
        {
            if (hitIdx == 0)
            {
                runner.Interrupt(6000, AbilityInterruptReason.StateTagControl, cd, cb);
            }
        };

        runner.TryStartCast(caster, channelBeam, default, nowMs: 6000, StateTagFlags.None, cd, cb);
        Assert.Single(cb.Hits);
        Assert.Equal(AbilityPhase.Idle, runner.Phase);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  2. SpatialTargetQuery (5 Shapes + Filters + Top-K Sort + 0 B GC)
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void SpatialTargetQuery_ShapesFiltersTopKSort_AndZeroHeapAllocation()
    {
        var scene = new EcsSceneInstance(sceneId: 1, outbound: NullOutboundSink.Instance, aoiCellSize: 128f, aoiEnterRadius: 1000f);
        var caster = new AoiEntityKey(EntityKind.Player, 1);
        scene.SpawnEntity(caster, x: 0f, y: 0f, heading: 0f, maxHp: 1000, faction: 1, isObserver: true);

        // 生成不同距离、阵营、状态与血量比例的实体
        var enemyNear = new AoiEntityKey(EntityKind.Monster, 101); // dist = 80（处于甜甜圈内圈安全盲区 < 100）
        var enemyMid = new AoiEntityKey(EntityKind.Monster, 102);  // dist = 160
        var enemyFarBoss = new AoiEntityKey(EntityKind.Monster, 103); // 圆心 (220, 95) 在 90° 扇形射线外侧，但凭借大体型半径 40f 擦边命中！
        var enemyDead = new AoiEntityKey(EntityKind.Monster, 104); // 死亡单位，必须被自动过滤
        var allyLowRatio = new AoiEntityKey(EntityKind.Player, 201); // 100/1000 (10%)
        var allyLowAbs = new AoiEntityKey(EntityKind.Player, 202);   // 80/200 (40%)

        scene.SpawnEntity(enemyNear, x: 80f, y: 0f, heading: 0f, maxHp: 500, faction: 2);
        scene.SpawnEntity(enemyMid, x: 160f, y: 0f, heading: 0f, maxHp: 500, faction: 2);
        var bossEnt = scene.SpawnEntity(enemyFarBoss, x: 180f, y: 205f, heading: 0f, maxHp: 5000, faction: 2);
        scene.World.Set(bossEnt, new BodyRadiusComponent { Radius = 45f });

        var deadEnt = scene.SpawnEntity(enemyDead, x: 50f, y: 0f, heading: 0f, maxHp: 500, faction: 2);
        scene.World.Get<StateTagComponent>(deadEnt).BaseTags = StateTagFlags.Dead;

        var a1 = scene.SpawnEntity(allyLowRatio, x: 40f, y: 20f, heading: 0f, maxHp: 1000, faction: 1);
        scene.World.Get<VitalComponent>(a1).Hp = 100; // 10% HP
        var a2 = scene.SpawnEntity(allyLowAbs, x: 30f, y: -20f, heading: 0f, maxHp: 200, faction: 1);
        scene.World.Get<VitalComponent>(a2).Hp = 80;  // 40% HP

        Span<TargetHit> hits = stackalloc TargetHit[2];

        // A. 甜甜圈环形（内径 100，外径 200）：enemyNear (x=80) 在内圈安全盲区免伤，仅命中 enemyMid (x=160)
        var ringArea = TargetArea.FromRing(Vec2.Zero, innerRadius: 100f, outerRadius: 200f);
        var hostileFilter = new TargetFilter { Caster = caster, CasterFaction = 1, Relation = TargetRelation.Hostile };
        var ringCount = SpatialTargetQuery.QueryScene(scene, in ringArea, in hostileFilter, hits);
        Assert.Equal(1, ringCount);
        Assert.Equal(enemyMid, hits[0].Key);

        // B. 90° 扇形（朝向 +X，半张角 45°，半径 300）+ Top-2 NearestFirst 截断：
        // enemyDead 被排除；enemyNear (80)、enemyMid (160)、enemyFarBoss (圆心夹角 48.7° > 45°，但半径 45 擦左边界命中！) 共 3 个命中，按最近截断保留前 2 个
        var sectorArea = TargetArea.FromSector(Vec2.Zero, Vec2.UnitX, radius: 300f, halfAngleRadians: MathF.PI * 0.25f);
        Span<TargetHit> allThree = stackalloc TargetHit[4];
        var fullCount = SpatialTargetQuery.QueryScene(scene, in sectorArea, in hostileFilter, allThree);
        Assert.Equal(3, fullCount);
        Assert.Equal(enemyNear, allThree[0].Key);
        Assert.Equal(enemyMid, allThree[1].Key);
        Assert.Equal(enemyFarBoss, allThree[2].Key);

        var top2Count = SpatialTargetQuery.QueryScene(scene, in sectorArea, in hostileFilter, hits);
        Assert.Equal(2, top2Count);
        Assert.Equal(enemyNear, hits[0].Key);
        Assert.Equal(enemyMid, hits[1].Key);

        // C. 智能治疗排序：LowestHpRatioFirst 优先选择 10% 血量的坦克 (100/1000)，而非绝对血量 80 但占比 40% 的脆皮 (80/200)
        var healArea = TargetArea.FromCircle(Vec2.Zero, 200f);
        var healFilter = new TargetFilter
        {
            Caster = caster,
            CasterFaction = 1,
            Relation = TargetRelation.FriendlyIncludeSelf,
            SortMode = TargetSortMode.LowestHpRatioFirst,
        };
        Span<TargetHit> healTarget = stackalloc TargetHit[1];
        Assert.Equal(1, SpatialTargetQuery.QueryScene(scene, in healArea, in healFilter, healTarget));
        Assert.Equal(allyLowRatio, healTarget[0].Key);

        // D. 严苛零 GC 堆分配证明：预热分层 JIT 与 ArrayPool 桶后连续执行 1,000 次多实体空间几何选怪，当前线程堆分配严格为 0 字节！
        var inspector = new EcsTargetInspector(scene, defaultBodyRadius: 15f);
        var beamArea = TargetArea.FromBeam(Vec2.Zero, Vec2.UnitX, length: 400f, width: 80f);

        static int RunSpatialBatch(
            DualRingGridAoi aoi,
            in TargetArea sArea,
            in TargetArea bArea,
            in TargetFilter filter,
            ref EcsTargetInspector insp,
            Span<TargetHit> bufA,
            Span<TargetHit> bufB,
            int count)
        {
            var sum = 0;
            for (var i = 0; i < count; i++)
            {
                sum += SpatialTargetQuery.Query(aoi, in sArea, in filter, ref insp, bufA);
                sum += SpatialTargetQuery.Query(aoi, in bArea, in filter, ref insp, bufB);
            }
            return sum;
        }

        _ = RunSpatialBatch(scene.Aoi, in sectorArea, in beamArea, in hostileFilter, ref inspector, allThree, hits, 200);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var acc = RunSpatialBatch(scene.Aoi, in sectorArea, in beamArea, in hostileFilter, ref inspector, allThree, hits, 1000);
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(acc > 0);
        Assert.Equal(0, allocDelta);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  3. ProjectileArena & HitDeduplicator (Anti-Tunneling + Boomerang + Shrapnel + 0 B GC)
    // ════════════════════════════════════════════════════════════════════════

    private sealed class RecordingProjectileCallbacks : IProjectileCallbacks
    {
        public List<(int SkillId, AoiEntityKey Target, Vec2 ImpactPos, bool Returning)> Hits { get; } = [];
        public List<(int SkillId, ProjectileDespawnReason Reason)> Despawns { get; } = [];
        public Action<ProjectileSnapshot, long>? OnDespawnHook { get; set; }

        public void OnProjectileHit(in ProjectileSnapshot projectile, AoiEntityKey target, Vec2 targetPosition, long nowMs)
        {
            Hits.Add((projectile.SkillId, target, projectile.Position, projectile.IsReturning));
        }

        public void OnProjectileDespawned(in ProjectileSnapshot projectile, ProjectileDespawnReason reason, long nowMs)
        {
            Despawns.Add((projectile.SkillId, reason));
            OnDespawnHook?.Invoke(projectile, nowMs);
        }
    }

    private sealed class ZeroAllocProjectileSink : IProjectileCallbacks
    {
        public int HitCount;
        public int DespawnCount;

        public void OnProjectileHit(in ProjectileSnapshot projectile, AoiEntityKey target, Vec2 targetPosition, long nowMs) => HitCount++;
        public void OnProjectileDespawned(in ProjectileSnapshot projectile, ProjectileDespawnReason reason, long nowMs) => DespawnCount++;
    }

    [Fact]
    public void ProjectileArena_SweptAntiTunnelingFrontmostHit_BoomerangReturn_ShrapnelReentrancy_AndZeroAllocation()
    {
        // 1. 瞬时栈去重器校验（X 型双光束交叉处怪物只吃一次伤害）
        Span<AoiEntityKey> seenBuf = stackalloc AoiEntityKey[8];
        var valDedup = new ValueHitDeduplicator(seenBuf);
        var mobA = new AoiEntityKey(EntityKind.Monster, 1);
        Assert.True(valDedup.TryMarkHit(mobA));
        Assert.False(valDedup.TryMarkHit(mobA));

        var scene = new EcsSceneInstance(sceneId: 2, outbound: NullOutboundSink.Instance, aoiCellSize: 128f, aoiEnterRadius: 1000f);
        var caster = new AoiEntityKey(EntityKind.Player, 10);
        scene.SpawnEntity(caster, x: 0f, y: 0f, heading: 0f, maxHp: 1000, faction: 1, isObserver: true);

        // 三只共线排成一列的敌方怪物：前排肉盾 x=70，中排 x=140，后排 x=210
        var frontTank = new AoiEntityKey(EntityKind.Monster, 201);
        var midMage = new AoiEntityKey(EntityKind.Monster, 202);
        var backArcher = new AoiEntityKey(EntityKind.Monster, 203);
        scene.SpawnEntity(frontTank, x: 70f, y: 0f, heading: 0f, maxHp: 1000, faction: 2);
        scene.SpawnEntity(midMage, x: 140f, y: 0f, heading: 0f, maxHp: 500, faction: 2);
        scene.SpawnEntity(backArcher, x: 210f, y: 0f, heading: 0f, maxHp: 500, faction: 2);

        var arena = new ProjectileArena(initialCapacity: 32);
        var cb = new RecordingProjectileCallbacks();

        // 2. 超高速单体狙击弹（速度 6000/s，单帧 0.05s 直接飞越 300 单位穿过整排三只怪！MaxPierceCount = 1）：
        // 胶囊体连续扫掠防穿模 + hitT 排序必须确保精确撞在最前面的 frontTank (x=70) 身上并立即停止销毁，后排两只毫发无损！
        // 同时测试在 OnProjectileDespawned 回调内重入分裂 2 发穿透子弹片！
        cb.OnDespawnHook = (snap, tMs) =>
        {
            if (snap.SkillId == 1001)
            {
                for (var s = 0; s < 2; s++)
                {
                    arena.Spawn(new ProjectileSpawnSpec
                    {
                        SkillId = 1002,
                        Caster = caster,
                        CasterFaction = 1,
                        Origin = snap.Position,
                        Direction = Vec2.UnitX,
                        Speed = 1000f,
                        Radius = 15f,
                        MaxDistance = 300f,
                        MaxPierceCount = 0, // 无限穿透
                    }, tMs);
                }
            }
        };

        var sniperHandle = arena.Spawn(new ProjectileSpawnSpec
        {
            SkillId = 1001,
            Archetype = ProjectileArchetype.Linear,
            Caster = caster,
            CasterFaction = 1,
            Origin = Vec2.Zero,
            Direction = Vec2.UnitX,
            Speed = 6000f,
            Radius = 10f,
            MaxDistance = 500f,
            MaxPierceCount = 1,
        }, nowMs: 1000);

        arena.StepScene(scene, nowMs: 1050, deltaSeconds: 0.05f, cb, defaultBodyRadius: 10f);
        Assert.False(arena.IsAlive(sniperHandle));
        Assert.Single(cb.Hits);
        Assert.Equal(frontTank, cb.Hits[0].Target);
        // 碰撞点定格在 frontTank 前沿 (x = 70 - (10+10) = 50)
        Assert.InRange(cb.Hits[0].ImpactPos.X, 49.5f, 50.5f);
        // 子弹片已重入创建但在本帧受帧栅栏保护尚未偷跑，场内活跃数为 2
        Assert.Equal(2, arena.ActiveCount);

        arena.Clear();
        cb.Hits.Clear();
        cb.Despawns.Clear();
        cb.OnDespawnHook = null;

        // 3. 回旋镖往返双段命中校验：飞出 250 单位依次穿透 3 只怪各 1 次，折返后再穿透 3 只怪各 1 次并精准回到玩家手中！
        arena.Spawn(new ProjectileSpawnSpec
        {
            SkillId = 2001,
            Archetype = ProjectileArchetype.Boomerang,
            Caster = caster,
            CasterFaction = 1,
            Origin = Vec2.Zero,
            Direction = Vec2.UnitX,
            Speed = 1000f,
            Radius = 15f,
            MaxDistance = 250f,
            MaxPierceCount = 0,
            ResetHitsOnBoomerangReturn = true,
        }, nowMs: 2000);

        for (var step = 1; step <= 12 && arena.ActiveCount > 0; step++)
        {
            arena.StepScene(scene, nowMs: 2000 + step * 50, deltaSeconds: 0.05f, cb, defaultBodyRadius: 10f);
        }

        Assert.Equal(0, arena.ActiveCount);
        Assert.Equal(3, cb.Hits.Count(h => !h.Returning));
        Assert.Equal(3, cb.Hits.Count(h => h.Returning));
        Assert.Contains((2001, ProjectileDespawnReason.ReturnedToCaster), cb.Despawns);

        // 4. 预警延迟单次爆发地面法阵（InitialDelayMs = 300ms，TickIntervalMs = 0）：250ms 时 0 命中，300ms 爆发命中并自动销毁
        cb.Hits.Clear();
        cb.Despawns.Clear();
        arena.Spawn(new ProjectileSpawnSpec
        {
            SkillId = 3001,
            Archetype = ProjectileArchetype.GroundZone,
            Caster = caster,
            CasterFaction = 1,
            Origin = new Vec2(70f, 0f),
            Radius = 30f,
            InitialDelayMs = 300,
            TickIntervalMs = 0,
            MaxPierceCount = 0,
        }, nowMs: 5000);

        arena.StepScene(scene, nowMs: 5250, deltaSeconds: 0.25f, cb, defaultBodyRadius: 10f);
        Assert.Empty(cb.Hits);
        Assert.Equal(1, arena.ActiveCount);

        arena.StepScene(scene, nowMs: 5300, deltaSeconds: 0.05f, cb, defaultBodyRadius: 10f);
        Assert.Single(cb.Hits);
        Assert.Equal(frontTank, cb.Hits[0].Target);
        Assert.Equal(0, arena.ActiveCount);

        // 5. 稳态零 GC 堆分配证明：槽位池预热后连续生成、步进碰撞并回收 200 发弹道，线程堆内存分配严格为 0 字节！
        var zeroSink = new ZeroAllocProjectileSink();
        var inspector = new EcsTargetInspector(scene, defaultBodyRadius: 10f);
        var warmSpec = new ProjectileSpawnSpec
        {
            SkillId = 4001,
            Archetype = ProjectileArchetype.Linear,
            Caster = caster,
            CasterFaction = 1,
            Origin = Vec2.Zero,
            Direction = Vec2.UnitX,
            Speed = 4000f,
            Radius = 12f,
            MaxDistance = 300f,
            MaxPierceCount = 2,
        };
        var wh = arena.Spawn(in warmSpec, 10_000);
        arena.Step(10_050, 0.05f, scene.Aoi, ref inspector, zeroSink);
        if (arena.IsAlive(wh)) arena.TryDespawn(wh);

        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            var t0 = 20_000L + i * 100;
            arena.Spawn(in warmSpec, t0);
            arena.Step(t0 + 50, 0.05f, scene.Aoi, ref inspector, zeroSink);
            arena.Step(t0 + 100, 0.05f, scene.Aoi, ref inspector, zeroSink);
        }
        var deltaBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        Assert.True(zeroSink.HitCount >= 400);
        Assert.Equal(0, arena.ActiveCount);
        Assert.Equal(0, deltaBytes);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  4. CombatHookPipeline & DamageShieldBar (FIFO Shields + CheatDeath + Circuit Breaker + 0 B GC)
    // ════════════════════════════════════════════════════════════════════════

    private sealed class VulnerabilityAndCheatDeathHook : ICombatHook
    {
        public int Priority => 200;
        public AoiEntityKey CheatDeathProtectedEntity { get; set; }

        public void OnBeforeDamage(CombatHookPipeline pipeline, ref BeforeDamageContext ctx)
        {
            // +25% 易伤
            ctx.DamageMultiplierBp = ctx.DamageMultiplierBp * 12_500 / 10_000;
            if (ctx.Target == CheatDeathProtectedEntity)
            {
                ctx.MinimumRemainingHp = Math.Max(ctx.MinimumRemainingHp, 1);
            }
        }
    }

    private sealed class LifestealHook : ICombatHook
    {
        public int Priority => 50;

        public void OnAfterDamage(CombatHookPipeline pipeline, in AfterDamageContext ctx)
        {
            if (ctx.HpLost > 0 && (ctx.Flags & DamageFlags.Direct) != 0)
            {
                pipeline.ExecuteHeal(new HealTransaction
                {
                    Healer = ctx.Attacker,
                    Target = ctx.Attacker,
                    SkillId = ctx.SkillId,
                    RawHeal = ctx.HpLost / 2, // 50% 实际扣血吸血
                    NowMs = ctx.NowMs,
                });
            }
        }
    }

    private sealed class BuggyInfiniteReflectHook : ICombatHook
    {
        public void OnAfterDamage(CombatHookPipeline pipeline, in AfterDamageContext ctx)
        {
            // 故意不检查 DamageFlags.Reflected，制造 A <-> B 100% 无条件死循环互反！
            pipeline.ExecuteDamage(new DamageTransaction
            {
                Attacker = ctx.Target,
                Target = ctx.Attacker,
                SkillId = 9999,
                RawDamage = 10,
                Flags = DamageFlags.Reflected,
                NowMs = ctx.NowMs,
            });
        }
    }

    private sealed class BuggyDamageHealCrossLoopHook : ICombatHook
    {
        public void OnAfterDamage(CombatHookPipeline pipeline, in AfterDamageContext ctx)
        {
            pipeline.ExecuteHeal(new HealTransaction
            {
                Healer = ctx.Target,
                Target = ctx.Target,
                RawHeal = 5,
                NowMs = ctx.NowMs,
            });
        }

        public void OnAfterHeal(CombatHookPipeline pipeline, in AfterHealContext ctx)
        {
            pipeline.ExecuteDamage(new DamageTransaction
            {
                Attacker = ctx.Target,
                Target = ctx.Target,
                RawDamage = 5,
                Flags = DamageFlags.Proc,
                NowMs = ctx.NowMs,
            });
        }
    }

    [Fact]
    public void CombatHookPipeline_FifoShields_CheatDeath_Lifesteal_InfiniteLoopCircuitBreaker_AndZeroAllocation()
    {
        // 1. 最早过期优先护盾池（FIFO）验证
        var shieldBar = new DamageShieldBar();
        var caster = new AoiEntityKey(EntityKind.Player, 1);
        shieldBar.AddShield(shieldId: 1, caster, amount: 500, nowMs: 1000, durationMs: 0);     // 常驻永久盾 500
        shieldBar.AddShield(shieldId: 2, caster, amount: 300, nowMs: 1000, durationMs: 10_000); // 10s 盾 300 (expire 11000)
        shieldBar.AddShield(shieldId: 3, caster, amount: 150, nowMs: 1000, durationMs: 2_000);  // 2s 短盾 150 (expire 3000)

        Assert.Equal(950, shieldBar.GetTotalShield(1500));
        // 承受 200 伤害：必须优先吃光 2s 短盾 (150) + 扣掉 10s 盾 50 点（剩 250），永久盾 500 完好保留！
        Assert.Equal(200, shieldBar.Absorb(200, nowMs: 1500));
        Assert.Equal(750, shieldBar.GetTotalShield(1500));
        // 推进到 12000ms：10s 盾自然过期，仅剩永久盾 500！
        Assert.Equal(500, shieldBar.GetTotalShield(12_000));

        // 2. ECS 场景全链路：+25% 易伤 -> 护盾抵扣 -> 免死锁 1 血 -> 50% 净扣血吸血写回 ECS！
        var scene = new EcsSceneInstance(sceneId: 3, outbound: NullOutboundSink.Instance);
        var heroA = new AoiEntityKey(EntityKind.Player, 11);
        var heroB = new AoiEntityKey(EntityKind.Player, 22);
        var entA = scene.SpawnEntity(heroA, 0, 0, 0, maxHp: 1000, faction: 1);
        var entB = scene.SpawnEntity(heroB, 50, 0, 0, maxHp: 500, faction: 2);

        scene.World.Get<VitalComponent>(entA).Hp = 400; // A 当前不满血 400/1000
        scene.World.Get<CombatProfileComponent>(entB).Shields.AddShield(10, heroB, amount: 100, nowMs: 1000, durationMs: 5000);

        var accessor = new EcsCombatEntityAccessor(scene);
        var pipeline = new CombatHookPipeline(maxRecursionDepth: 4, entityAccessor: accessor);
        var vulnAndCheatDeath = new VulnerabilityAndCheatDeathHook { CheatDeathProtectedEntity = heroB };
        pipeline.RegisterHook(new LifestealHook());
        pipeline.RegisterHook(vulnAndCheatDeath);

        // 输入基础伤害 800 -> +25% 易伤变为 1000 -> 护盾吸收 100 剩 900 -> heroB 原本 500 HP 受免死锁血保护最多扣 499 HP（剩 1 HP 不死） -> heroA 吸血 499/2 = 249 HP（400 -> 649）！
        var res = pipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = heroA,
            Target = heroB,
            SkillId = 701,
            RawDamage = 800,
            NowMs = 1500,
        });

        Assert.False(res.KilledTarget);
        Assert.Equal(100, res.ShieldAbsorbed);
        Assert.Equal(499, res.HpLost);
        Assert.Equal(1, scene.World.Get<VitalComponent>(entB).Hp);
        Assert.Equal(649, scene.World.Get<VitalComponent>(entA).Hp);

        // 解除免死保护并附加 BypassShield 穿盾标签后再次攻击 -> 直接击杀并打上 StateTagFlags.Dead
        scene.World.Get<CombatProfileComponent>(entB).Shields.AddShield(11, heroB, amount: 9999, nowMs: 1600, durationMs: 5000);
        vulnAndCheatDeath.CheatDeathProtectedEntity = default;
        var killRes = pipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = heroA,
            Target = heroB,
            SkillId = 702,
            RawDamage = 50,
            Flags = DamageFlags.Direct | DamageFlags.BypassShield,
            NowMs = 1600,
        });
        Assert.True(killRes.KilledTarget);
        Assert.Equal(0, killRes.ShieldAbsorbed);
        Assert.True(scene.World.Get<StateTagComponent>(entB).IsDead);

        // 3. 递归硬熔断验证 A：双向无条件 100% 反伤死循环 -> 精确在深度 > 4 时熔断，0 栈溢出，退出后 CurrentDepth 归 0！
        scene.World.Get<VitalComponent>(entA).Hp = 1000;
        scene.World.Get<VitalComponent>(entB).Hp = 1000;
        scene.World.Get<StateTagComponent>(entB).BaseTags = StateTagFlags.None;
        scene.World.Get<CombatProfileComponent>(entB).Shields.Clear();

        var reflectPipeline = new CombatHookPipeline(maxRecursionDepth: 4, entityAccessor: accessor);
        reflectPipeline.RegisterHook(new BuggyInfiniteReflectHook());

        var reflectRes = reflectPipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = heroA,
            Target = heroB,
            RawDamage = 10,
            NowMs = 2000,
        });
        Assert.False(reflectRes.WasCircuitBroken); // 根攻击正常成功，第 5 层反伤被拦截
        Assert.Equal(1, reflectPipeline.CircuitBreakerTrips);
        Assert.Equal(0, reflectPipeline.CurrentDepth);
        // 根攻击(B-10) + 深度1(A-10) + 深度2(B-10) + 深度3(A-10) + 深度4(B-10) = B 扣 30，A 扣 20
        Assert.Equal(970, scene.World.Get<VitalComponent>(entB).Hp);
        Assert.Equal(980, scene.World.Get<VitalComponent>(entA).Hp);

        // 4. 递归硬熔断验证 B：受伤触发回血 + 回血触发自残的跨事件环路 -> 共享深度计数器同样精准熔断！
        var crossPipeline = new CombatHookPipeline(maxRecursionDepth: 3, entityAccessor: accessor);
        crossPipeline.RegisterHook(new BuggyDamageHealCrossLoopHook());
        _ = crossPipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = heroA,
            Target = heroA,
            RawDamage = 10,
            NowMs = 3000,
        });
        Assert.Equal(1, crossPipeline.CircuitBreakerTrips);
        Assert.Equal(0, crossPipeline.CurrentDepth);

        // 5. 稳态零 GC 堆分配证明：1,000 次完整管线伤害 + 吸血结算 0 字节堆分配！
        pipeline.ClearHooks();
        pipeline.RegisterHook(new LifestealHook());
        scene.World.Get<VitalComponent>(entB).Hp = 1_000_000;

        var warmTx = new DamageTransaction
        {
            Attacker = heroA,
            Target = heroB,
            SkillId = 800,
            RawDamage = 4,
            NowMs = 5000,
        };
        // 预热分层 JIT / OSR（完整执行一轮 1,000 次热循环确保 Tier 1 + OSR 全部就绪）
        static void RunDamageBatch(CombatHookPipeline pipe, in DamageTransaction tx, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _ = pipe.ExecuteDamage(in tx);
            }
        }

        RunDamageBatch(pipeline, in warmTx, 1000);

        var allocStart = GC.GetAllocatedBytesForCurrentThread();
        RunDamageBatch(pipeline, in warmTx, 1000);
        var allocUsed = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert.Equal(0, allocUsed);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  5. 四大原语全链路协同闭环：施法时间轴 -> 空间选怪 -> 弹道发射 -> 击杀刷新充能
    // ════════════════════════════════════════════════════════════════════════

    private sealed class KillResetCooldownHook(EcsSceneInstance scene, int resetSkillId) : ICombatHook
    {
        public void OnKill(CombatHookPipeline pipeline, in KillContext ctx)
        {
            var killerEnt = scene.ResolveEntity(ctx.Killer);
            if (!killerEnt.IsNull && scene.World.Has<CombatProfileComponent>(killerEnt))
            {
                scene.World.Get<CombatProfileComponent>(killerEnt).ChargeCooldowns.GrantCharges(resetSkillId, ctx.NowMs, 1);
            }
        }
    }

    private sealed class ComboOrchestrator(
        EcsSceneInstance scene,
        ProjectileArena projectiles,
        CombatHookPipeline hooks) : IAbilityLifecycleCallbacks, IProjectileCallbacks
    {
        public void OnAbilityHit(in AbilityCastSnapshot cast, int hitIndex)
        {
            if (!scene.Aoi.TryGetPosition(cast.Caster, out var cx, out var cy)) return;
            var origin = new Vec2(cx, cy);

            if (hitIndex == 0)
            {
                // 第 0 段：近战 90° 扇形横扫削盾扣血
                var area = TargetArea.FromSector(origin, cast.Target.AimDirection, radius: 150f, halfAngleRadians: MathF.PI * 0.25f);
                var filter = new TargetFilter { Caster = cast.Caster, CasterFaction = 1, Relation = TargetRelation.Hostile };
                Span<TargetHit> hits = stackalloc TargetHit[8];
                var count = SpatialTargetQuery.QueryScene(scene, in area, in filter, hits);
                for (var i = 0; i < count; i++)
                {
                    hooks.ExecuteDamage(new DamageTransaction
                    {
                        Attacker = cast.Caster,
                        Target = hits[i].Key,
                        SkillId = cast.Definition.AbilityId,
                        RawDamage = 120,
                        NowMs = cast.TriggerMs,
                    });
                }
            }
            else if (hitIndex == 1)
            {
                // 第 1 段：向前发射高速收割剑气飞弹
                projectiles.Spawn(new ProjectileSpawnSpec
                {
                    SkillId = cast.Definition.AbilityId,
                    Archetype = ProjectileArchetype.Linear,
                    Caster = cast.Caster,
                    CasterFaction = 1,
                    Origin = origin,
                    Direction = cast.Target.AimDirection,
                    Speed = 2000f,
                    Radius = 15f,
                    MaxDistance = 400f,
                    MaxPierceCount = 1,
                }, cast.TriggerMs);
            }
        }

        public void OnProjectileHit(in ProjectileSnapshot projectile, AoiEntityKey target, Vec2 targetPosition, long nowMs)
        {
            hooks.ExecuteDamage(new DamageTransaction
            {
                Attacker = projectile.Caster,
                Target = target,
                SkillId = projectile.SkillId,
                RawDamage = 200,
                NowMs = nowMs,
            });
        }
    }

    [Fact]
    public void GasLite_AllFourPillars_IntegratedComboCastProjectileShieldAndKillResetCd()
    {
        var scene = new EcsSceneInstance(sceneId: 9, outbound: NullOutboundSink.Instance);
        var playerKey = new AoiEntityKey(EntityKind.Player, 99);
        var bossKey = new AoiEntityKey(EntityKind.Monster, 801);
        var playerEnt = scene.SpawnEntity(playerKey, 0f, 0f, 0f, maxHp: 1000, faction: 1, isObserver: true);
        var bossEnt = scene.SpawnEntity(bossKey, 100f, 0f, 0f, maxHp: 220, faction: 2);

        // 怪物初始带 50 点护盾（总有效生命 270）
        scene.World.Get<CombatProfileComponent>(bossEnt).Shields.AddShield(1, bossKey, amount: 50, nowMs: 0, durationMs: 10_000);

        const int skillId = 501;
        var comboSkill = new AbilityDefinition
        {
            AbilityId = skillId,
            CooldownMs = 12_000,
            MaxCharges = 1,
            WindupMs = 100,
            HitOffsetsMs = [0, 100], // t+100 近战扇形(120伤) -> t+200 发射剑气飞弹(200伤)
            RecoveryMs = 50,
        };

        var projectiles = new ProjectileArena(16);
        var hooks = new CombatHookPipeline(4, new EcsCombatEntityAccessor(scene));
        hooks.RegisterHook(new KillResetCooldownHook(scene, skillId));
        var orchestrator = new ComboOrchestrator(scene, projectiles, hooks);

        var profile = scene.World.Get<CombatProfileComponent>(playerEnt);

        // t = 1000 起手施法 -> 消耗唯一 1 层充能（剩余 0 层）
        var res = profile.AbilityTimeline.TryStartCast(
            playerKey,
            comboSkill,
            AbilityTargetSpec.FromDirection(Vec2.UnitX),
            nowMs: 1000,
            StateTagFlags.None,
            profile.ChargeCooldowns,
            orchestrator);
        Assert.Equal(CastRejectReason.None, res);
        Assert.Equal(0, profile.ChargeCooldowns.GetAvailableCharges(skillId, 1000));

        // t = 1100 触发第 0 段扇形斩：破掉 50 盾并扣 70 血（Boss 220 -> 150 HP）
        profile.AbilityTimeline.Tick(1100, StateTagFlags.None, isMoving: false, profile.ChargeCooldowns, orchestrator);
        Assert.Equal(150, scene.World.Get<VitalComponent>(bossEnt).Hp);
        Assert.Equal(0, scene.World.Get<CombatProfileComponent>(bossEnt).Shields.GetTotalShield(1100));

        // t = 1200 触发第 1 段生成飞弹
        profile.AbilityTimeline.Tick(1200, StateTagFlags.None, isMoving: false, profile.ChargeCooldowns, orchestrator);
        Assert.Equal(1, projectiles.ActiveCount);

        // t = 1250 推进飞弹 0.05s（飞行 100 单位直击 x=100 的 Boss，造成 200 伤害直接击杀 -> OnKill 自动返还 1 层技能充能！）
        projectiles.StepScene(scene, nowMs: 1250, deltaSeconds: 0.05f, orchestrator, defaultBodyRadius: 12f);
        Assert.Equal(0, scene.World.Get<VitalComponent>(bossEnt).Hp);
        Assert.True(scene.World.Get<StateTagComponent>(bossEnt).IsDead);
        Assert.Equal(1, profile.ChargeCooldowns.GetAvailableCharges(skillId, 1250));
    }

    [Fact]
    public void AbilityTimeline_MultiChargeLockoutPreservesStoredCharges_AndDodgeCanCancelActiveWindup()
    {
        var caster = new AoiEntityKey(EntityKind.Player, 77);
        var cd = new ChargeCooldownTable();
        var runner = new AbilityTimelineRunner();
        var cb = new RecordingAbilityCallbacks();

        // 存有 2 层充能的蓄力狙击（前摇完成才扣层数，打断仅锁 1000ms 但不丢已存的 2 层！）
        var chargedShot = new AbilityDefinition
        {
            AbilityId = 601,
            CooldownMs = 20_000,
            MaxCharges = 2,
            CooldownTiming = CooldownCommitTiming.OnWindupComplete,
            InterruptCooldownMs = 1000,
            WindupMs = 800,
        };

        // 紧急翻滚闪避（拥有 CanCancelActiveCast = true 主动断招权限）
        var dodgeRoll = new AbilityDefinition
        {
            AbilityId = 602,
            CooldownMs = 4000,
            IgnoresGcd = true,
            CanCancelActiveCast = true,
            WindupMs = 0,
            RecoveryMs = 0,
        };

        cd.Configure(chargedShot.AbilityId, maxCharges: 2, rechargeMs: 20_000, nowMs: 0);
        Assert.Equal(CastRejectReason.None, runner.TryStartCast(caster, chargedShot, default, nowMs: 1000, StateTagFlags.None, cd, cb));
        Assert.Equal(AbilityPhase.Windup, runner.Phase);

        // 在 1300ms 蓄力前摇中途按下紧急翻滚 -> 自动打断蓄力狙击（触发 1000ms 短惩罚锁）并立即完成翻滚瞬发！
        Assert.Equal(CastRejectReason.None, runner.TryStartCast(caster, dodgeRoll, default, nowMs: 1300, StateTagFlags.None, cd, cb));
        Assert.Contains((601, AbilityInterruptReason.ExplicitCancel), cb.Interrupts);
        Assert.Single(cb.Hits);
        Assert.Equal(602, cb.Hits[0].AbilityId);

        // 在 1800ms（1000ms 打断锁期内）：暂时显示 0 层可用，剩余锁定 500ms
        Assert.Equal(0, cd.GetAvailableCharges(chargedShot.AbilityId, 1800, defaultMaxCharges: 2));
        Assert.Equal(500, cd.NextChargeRemainingMs(chargedShot.AbilityId, 1800));

        // 在 2300ms（1000ms 打断锁到期）：原先积攒的完整 2 层充能丝毫无损立即恢复可用！
        Assert.Equal(2, cd.GetAvailableCharges(chargedShot.AbilityId, 2300, defaultMaxCharges: 2));
    }
}
