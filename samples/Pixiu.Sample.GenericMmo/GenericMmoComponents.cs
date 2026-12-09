using Pixiu.AOI;
using Pixiu.Combat.Core;
using Pixiu.Ecs;

namespace Pixiu.Sample.GenericMmo;

/// <summary>
/// 通用 MMO 怪物七状态有限状态机（FSM）状态枚举。
/// </summary>
public enum MonsterAiState : byte
{
    /// <summary>原地待机状态。</summary>
    Idle = 0,
    /// <summary>在出生点周边巡逻漫游状态。</summary>
    Patrol = 1,
    /// <summary>锁定目标并追击状态。</summary>
    Chase = 2,
    /// <summary>进入攻击距离执行常规普攻状态。</summary>
    Attack = 3,
    /// <summary>释放特殊技能（如带 DoT 的技能）状态。</summary>
    CastSkill = 4,
    /// <summary>超出拉扯半径后脱战并回满血返回出生点状态。</summary>
    Return = 5,
    /// <summary>阵亡等待原地复活状态。</summary>
    Dead = 6,
}

/// <summary>
/// 挂载在怪物实体上的 AI 行为参数与运行期状态组件。
/// </summary>
public struct MonsterAiComponent
{
    /// <summary>所属动态刷怪区 ID。</summary>
    public int SpawnAreaId;
    /// <summary>出生点世界坐标 X。</summary>
    public float SpawnX;
    /// <summary>出生点世界坐标 Y。</summary>
    public float SpawnY;
    /// <summary>待机巡逻漫游半径（世界单位）。</summary>
    public float PatrolRadius;
    /// <summary>主动索敌警戒半径（世界单位）。</summary>
    public float AggroRadius;
    /// <summary>最大脱战拉扯（Leash）半径，超出后清空仇恨并返回出生点。</summary>
    public float LeashRadius;
    /// <summary>攻击有效距离（世界单位）。</summary>
    public float AttackRange;
    /// <summary>普通攻击冷却时间（毫秒）。</summary>
    public int AttackCooldownMs;
    /// <summary>特殊技能冷却时间（毫秒）。</summary>
    public int SpecialSkillCooldownMs;

    /// <summary>当前所处的 AI 状态机状态。</summary>
    public MonsterAiState State;
    /// <summary>当前锁定的目标实体 AOI 主键。</summary>
    public AoiEntityKey TargetKey;
    /// <summary>下一次执行错峰索敌/巡逻决策的时间戳（毫秒）。</summary>
    public long NextDecisionMs;
    /// <summary>进入死亡状态时的仿真时间戳（毫秒），用于原地复活计时。</summary>
    public long DeadSinceMs;
    /// <summary>当前巡逻目标点世界坐标 X。</summary>
    public float PatrolTargetX;
    /// <summary>当前巡逻目标点世界坐标 Y。</summary>
    public float PatrolTargetY;
}

/// <summary>
/// 支持自动冻结与唤醒状态机的动态刷怪区域状态对象。
/// </summary>
/// <remarks>
/// 当区域激活半径内连续超过 <see cref="FreezeGraceMs"/> 毫秒无任何玩家时，自动为区内全部怪物打上 <see cref="StateTagFlags.Frozen"/> 标记以跳过 AI 运算节省 CPU；
/// 一旦有玩家靠近则立即唤醒，并按 <see cref="RespawnDelayMs"/> 零分配原地复活已阵亡怪物。
/// </remarks>
public sealed class SpawnAreaState
{
    /// <summary>获取刷怪区域唯一编号。</summary>
    public int AreaId { get; init; }
    /// <summary>获取区域中心世界坐标 X。</summary>
    public float CenterX { get; init; }
    /// <summary>获取区域中心世界坐标 Y。</summary>
    public float CenterY { get; init; }
    /// <summary>获取怪物初始分布半径（世界单位）。</summary>
    public float SpawnRadius { get; init; } = 1200f;
    /// <summary>获取用于判定区域是否活跃的玩家检测半径（世界单位）。</summary>
    public float ActivationRadius { get; init; } = 7000f;
    /// <summary>获取怪物阵亡后的原地复活延迟时长（毫秒）。</summary>
    public int RespawnDelayMs { get; init; } = 8000;
    /// <summary>获取区域内无玩家后进入冻结状态前的宽限保持时长（毫秒）。</summary>
    public int FreezeGraceMs { get; init; } = 3000;

    /// <summary>获取或设置该刷怪区当前是否处于活跃（非冻结）状态。</summary>
    public bool IsActive { get; set; }
    /// <summary>获取或设置最近一次检测到附近存在玩家的仿真时间戳（毫秒）。</summary>
    public long LastPlayerSeenMs { get; set; }
    /// <summary>获取归属于该刷怪区的全部怪物 ECS 实体句柄列表。</summary>
    public List<Entity> Monsters { get; } = new(32);
}

/// <summary>
/// 通用 MMO 示例插件与压测内置的参考 Buff 配置模板集合。
/// </summary>
public static class GenericMmoBuffs
{
    /// <summary>中毒持续伤害（DoT）Buff 模板 ID。</summary>
    public const int PoisonDotId = 1001;
    /// <summary>震荡眩晕控制 Buff 模板 ID。</summary>
    public const int ConcussStunId = 1002;
    /// <summary>战斗狂怒攻击力加成 Buff 模板 ID。</summary>
    public const int BattleFuryId = 1003;

    /// <summary>中毒 DoT 模板：最多叠加 3 层，持续 5 秒，每秒造成 20×层数 的伤害。</summary>
    public static readonly BuffDefinition PoisonDot = new()
    {
        BuffId = PoisonDotId,
        Category = BuffCategory.Dot,
        MaxStacks = 3,
        StackPolicy = BuffStackPolicy.StackAndRefresh,
        DurationMs = 5000,
        TickIntervalMs = 1000,
        TickValue = 20,
    };

    /// <summary>震荡眩晕模板：互斥组 10，持续 1 秒，附加 <see cref="StateTagFlags.Stunned"/> 控制位。</summary>
    public static readonly BuffDefinition ConcussStun = new()
    {
        BuffId = ConcussStunId,
        Category = BuffCategory.Control,
        MutexGroup = 10,
        Priority = 1,
        MaxStacks = 1,
        StackPolicy = BuffStackPolicy.Refresh,
        DurationMs = 1000,
        GrantedTags = StateTagFlags.Stunned,
    };

    /// <summary>战斗狂怒模板：持续 8 秒，提升攻击力 20%（万分比 +2000）。</summary>
    public static readonly BuffDefinition BattleFury = new()
    {
        BuffId = BattleFuryId,
        Category = BuffCategory.Positive,
        MaxStacks = 1,
        StackPolicy = BuffStackPolicy.Refresh,
        DurationMs = 8000,
        AttrModifiers = [new AttrModifier(GenericAttrIds.Attack, 0, 2000)], // +20% 攻击力加成
    };

    /// <summary>
    /// 按 Buff 模板 ID 解析对应的不可变 <see cref="BuffDefinition"/> 定义。
    /// </summary>
    /// <param name="buffId">Buff 模板 ID。</param>
    /// <returns>匹配的 Buff 模板定义；未找到时返回 <c>null</c>。</returns>
    public static BuffDefinition? Resolve(int buffId) => buffId switch
    {
        PoisonDotId => PoisonDot,
        ConcussStunId => ConcussStun,
        BattleFuryId => BattleFury,
        _ => null,
    };
}
