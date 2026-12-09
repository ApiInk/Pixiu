using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Sync;

namespace Pixiu.Sample.GenericMmo;

/// <summary>
/// 通用 MMO 示例场景组装完成后返回的句柄集合，便于外部调用方访问场景实例、核心系统与刷怪区列表。
/// </summary>
/// <param name="Scene">已装配完整 7 阶段系统管线的 ECS 场景实例。</param>
/// <param name="SpawnSystem">动态刷怪区冻结/唤醒与原地复活系统。</param>
/// <param name="MonsterAiSystem">怪物七状态 AI 决策系统。</param>
/// <param name="CombatSystem">通用战斗攻击与伤害结算系统。</param>
/// <param name="SpawnAreas">当前场景下已注册的全部刷怪区状态列表。</param>
public sealed record GenericMmoSceneHandle(
    EcsSceneInstance Scene,
    SpawnAreaFreezeSystem SpawnSystem,
    MonsterAiSystem MonsterAiSystem,
    GenericCombatSystem CombatSystem,
    List<SpawnAreaState> SpawnAreas);

/// <summary>
/// 通用 MMO 业务插件参考组装器，演示如何在不向底层 <c>Pixiu.Ecs / Pixiu.AOI / Pixiu.Sync / Pixiu.Combat.Core</c> 耦合任何业务规则的前提下，组合出完整的 7 阶段确定性战斗场景。
/// </summary>
public static class GenericMmoSceneBuilder
{
    /// <summary>
    /// 创建并装配一个完整的通用 MMO ECS 战斗场景及其确定性 7 阶段仿真管线。
    /// </summary>
    /// <param name="sceneId">全局唯一的场景实例 ID。</param>
    /// <param name="outbound">网关下行多玩家广播输出接口。</param>
    /// <param name="tickIntervalMs">逻辑帧周期（毫秒，默认 50ms 即 20Hz）。</param>
    /// <param name="aoiCellSize">AOI 稀疏网格单格边长。</param>
    /// <param name="aoiEnterRadius">AOI 进入视野内环半径。</param>
    /// <param name="aoiLeaveBuffer">AOI 离开视野外环滞回缓冲距离。</param>
    /// <param name="syncOptions">可选的三级同步引擎背压配置。</param>
    /// <param name="damageRule">可选自定义伤害计算公式。</param>
    /// <param name="eventSink">可选战斗结算 Outbox 接收器。</param>
    /// <param name="random">可选随机数源。</param>
    /// <returns>包含场景实例及各子系统引用的句柄记录。</returns>
    public static GenericMmoSceneHandle Create(
        long sceneId,
        ISceneOutboundSink outbound,
        int tickIntervalMs = 50,
        float aoiCellSize = 1500f,
        float aoiEnterRadius = 6000f,
        float aoiLeaveBuffer = 1000f,
        SceneSyncOptions? syncOptions = null,
        IDamageRule? damageRule = null,
        IBattleEventSink? eventSink = null,
        IRandom? random = null)
    {
        var scene = new EcsSceneInstance(
            sceneId,
            outbound,
            tickIntervalMs,
            aoiCellSize,
            aoiEnterRadius,
            aoiLeaveBuffer,
            syncOptions,
            damageRule,
            eventSink,
            random);

        var spawnAreas = new List<SpawnAreaState>(16);
        var spawnSystem = new SpawnAreaFreezeSystem(scene, spawnAreas);
        var monsterAi = new MonsterAiSystem(scene);
        var combatSystem = new GenericCombatSystem(scene);

        // 按确定性顺序装配 7 阶段战斗仿真管线：输入 -> Buff -> 刷怪区 -> 怪物AI -> 战斗结算 -> 移动与AOI -> 同步广播
        scene.Pipeline
            .Add(new GenericInputDrainSystem(scene))
            .Add(new GenericBuffTickSystem(scene))
            .Add(spawnSystem)
            .Add(monsterAi)
            .Add(combatSystem)
            .Add(new GenericMovementAndAoiSystem(scene))
            .Add(scene.BroadcastSystem);

        return new GenericMmoSceneHandle(scene, spawnSystem, monsterAi, combatSystem, spawnAreas);
    }

    /// <summary>
    /// 向指定通用 MMO 场景添加一个动态刷怪区，并在区域圆内随机分布生成指定数量的怪物实体。
    /// </summary>
    /// <param name="handle">场景句柄。</param>
    /// <param name="areaId">刷怪区唯一 ID。</param>
    /// <param name="centerX">区域中心世界坐标 X。</param>
    /// <param name="centerY">区域中心世界坐标 Y。</param>
    /// <param name="monsterCount">该区域内生成的怪物数量。</param>
    /// <param name="nextMonsterId">递增分配怪物实体 ID 的引用计数器。</param>
    /// <param name="spawnRadius">怪物出生随机散布半径。</param>
    /// <param name="activationRadius">触发区域唤醒的玩家检测半径。</param>
    /// <param name="monsterHp">每只怪物的初始最大生命值。</param>
    /// <param name="monsterAtk">每只怪物的基础攻击力。</param>
    /// <param name="monsterDef">每只怪物的基础防御力。</param>
    /// <param name="respawnDelayMs">怪物阵亡后的原地复活延迟（毫秒）。</param>
    /// <param name="startActive">初始是否处于活跃状态；为 <c>false</c> 时怪物出生即带有冻结标记。</param>
    /// <returns>新创建并注册到场景的刷怪区状态对象。</returns>
    public static SpawnAreaState AddSpawnAreaWithMonsters(
        GenericMmoSceneHandle handle,
        int areaId,
        float centerX,
        float centerY,
        int monsterCount,
        ref long nextMonsterId,
        float spawnRadius = 1200f,
        float activationRadius = 7000f,
        int monsterHp = 800,
        int monsterAtk = 45,
        int monsterDef = 10,
        int respawnDelayMs = 6000,
        bool startActive = true)
    {
        var area = new SpawnAreaState
        {
            AreaId = areaId,
            CenterX = centerX,
            CenterY = centerY,
            SpawnRadius = spawnRadius,
            ActivationRadius = activationRadius,
            RespawnDelayMs = respawnDelayMs,
            IsActive = startActive,
        };

        var scene = handle.Scene;
        for (var i = 0; i < monsterCount; i++)
        {
            var monsterId = nextMonsterId++;
            var angle = scene.Random.NextSingle() * MathF.Tau;
            var dist = scene.Random.NextSingle() * spawnRadius;
            var sx = centerX + MathF.Cos(angle) * dist;
            var sy = centerY + MathF.Sin(angle) * dist;

            var key = new AoiEntityKey(EntityKind.Monster, monsterId);
            var entity = scene.SpawnEntity(
                key,
                sx,
                sy,
                heading: angle,
                maxHp: monsterHp,
                moveSpeed: 260f,
                templateId: 100 + areaId,
                faction: 2,
                isObserver: false,
                withThreatTable: true);

            var profile = scene.World.Get<CombatProfileComponent>(entity);
            profile.Attrs.SetBase(GenericAttrIds.Attack, monsterAtk);
            profile.Attrs.SetBase(GenericAttrIds.Defense, monsterDef);
            profile.Attrs.SetBase(GenericAttrIds.CritRateBp, 500);
            profile.Attrs.SetBase(GenericAttrIds.CritDamageBp, 14000);

            if (!startActive)
            {
                scene.World.Get<StateTagComponent>(entity).BaseTags |= StateTagFlags.Frozen;
            }

            scene.World.Set(entity, new MonsterAiComponent
            {
                SpawnAreaId = areaId,
                SpawnX = sx,
                SpawnY = sy,
                PatrolRadius = 400f,
                AggroRadius = 1500f,
                LeashRadius = 2600f,
                AttackRange = 350f,
                AttackCooldownMs = 1200,
                SpecialSkillCooldownMs = 5000,
                State = MonsterAiState.Idle,
                NextDecisionMs = scene.Random.NextInt(0, 500), // 错峰随机初始化下次 AI 决策时间，避免首帧索敌尖峰
            });

            area.Monsters.Add(entity);
        }

        handle.SpawnAreas.Add(area);
        return area;
    }
}
