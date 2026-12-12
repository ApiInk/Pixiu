using System.Runtime.CompilerServices;
using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;

namespace Pixiu.Combat.Core;

/// <summary>
/// 技能充能与正式冷却的提交时机策略。
/// </summary>
public enum CooldownCommitTiming : byte
{
    /// <summary>起手进入前摇时立即扣除技能充能并进入冷却。</summary>
    OnCastStart = 0,

    /// <summary>前摇读条完成、正式出招时才扣除充能；若在前摇阶段被打断，仅触发可选的 <see cref="AbilityDefinition.InterruptCooldownMs"/> 短惩罚而不消耗大招充能。</summary>
    OnWindupComplete = 1,
}

/// <summary>
/// 施法状态机当前所处的生命周期阶段。
/// </summary>
public enum AbilityPhase : byte
{
    /// <summary>空闲状态，当前无正在执行的技能。</summary>
    Idle = 0,

    /// <summary>前摇/吟唱读条阶段（尚未产生首个生效帧）。</summary>
    Windup = 1,

    /// <summary>多段生效或持续引导阶段（正在按时间轴依次触发 <see cref="AbilityDefinition.HitOffsetsMs"/>）。</summary>
    Channeling = 2,

    /// <summary>收招后摇硬直阶段（所有生效帧已触发完毕，可根据 <see cref="AbilityDefinition.AllowCancelRecovery"/> 提前取消）。</summary>
    Recovery = 3,
}

/// <summary>
/// 技能起手释放请求被拒绝的原因枚举。
/// </summary>
public enum CastRejectReason : byte
{
    /// <summary>校验通过，允许释放。</summary>
    None = 0,

    /// <summary>技能定义为空或参数非法。</summary>
    InvalidDefinition = 1,

    /// <summary>施法者当前携带了 <see cref="AbilityDefinition.BlockedByTags"/> 禁止状态标签（如死亡、眩晕、沉默、缴械）。</summary>
    BlockedByStateTag = 2,

    /// <summary>正处于全局公共冷却（GCD）期间且该技能不忽略 GCD。</summary>
    OnGlobalCooldown = 3,

    /// <summary>技能剩余可用充能数为 0（尚在冷却恢复中）。</summary>
    OnCooldown = 4,

    /// <summary>当前正在执行另一项不可取消的施法阶段（前摇、引导或禁止取消的后摇）。</summary>
    BusyCasting = 5,

    /// <summary>业务自定义资源消耗校验未通过（如法力、能量或怒气不足）。</summary>
    CostCheckFailed = 6,
}

/// <summary>
/// 正在执行的施法被中途打断的原因枚举。
/// </summary>
public enum AbilityInterruptReason : byte
{
    /// <summary>未被中断。</summary>
    None = 0,

    /// <summary>施法者被附加了 <see cref="AbilityDefinition.InterruptOnTags"/> 控制或死亡状态标签（如眩晕、沉默、击杀）。</summary>
    StateTagControl = 1,

    /// <summary>站桩读条/引导期间发生移动导致自动断招。</summary>
    Movement = 2,

    /// <summary>业务层主动调用取消接口（如玩家按下取消施法或切换形态）。</summary>
    ExplicitCancel = 3,

    /// <summary>实体死亡或退场重置。</summary>
    EntityReset = 4,
}

/// <summary>
/// 单实体零分配多充能冷却（Charge Cooldown）与全局公共冷却（GCD）管理表。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>兼容普通单次冷却技能（<c>MaxCharges = 1</c>）与多充能技能（如存 2~3 层闪现/翻滚，后台连续计时恢复）；</description></item>
/// <item><description>采用纯惰性时间戳推演计算已恢复层数，无需为每个实体挂载后台定时任务；</description></item>
/// <item><description>空状态下底层数组保持零分配（<see cref="Array.Empty{T}"/>），支持暴击减 CD、击杀刷新充能等精确时间平移操作。</description></item>
/// </list>
/// </remarks>
public sealed class ChargeCooldownTable
{
    private struct Entry
    {
        public int Key;
        public int MaxCharges;
        public int Charges;
        public int RechargeMs;
        public long NextChargeAtMs;
        public long LockoutUntilMs;
    }

    private Entry[] _entries = [];
    private int _count;
    private long _gcdReadyAtMs;

    /// <summary>获取当前已追踪的冷却槽位数量。</summary>
    public int TrackedSkillCount => _count;

    /// <summary>
    /// 查询当前全局公共冷却（GCD）的剩余毫秒数；若已就绪则返回 0。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GcdRemainingMs(long nowMs)
    {
        var rem = _gcdReadyAtMs - nowMs;
        return rem > 0 ? rem : 0;
    }

    /// <summary>
    /// 判断全局公共冷却在指定时间戳是否已就绪。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsGcdReady(long nowMs) => nowMs >= _gcdReadyAtMs;

    /// <summary>
    /// 触发或延长全局公共冷却（取当前剩余 GCD 与本次新 GCD 的较大结束时刻，避免短技能覆盖长 GCD）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void TriggerGcd(long nowMs, int gcdMs)
    {
        if (gcdMs <= 0) return;
        var candidate = nowMs + gcdMs;
        if (candidate > _gcdReadyAtMs)
        {
            _gcdReadyAtMs = candidate;
        }
    }

    /// <summary>
    /// 清除全局公共冷却。
    /// </summary>
    public void ResetGcd() => _gcdReadyAtMs = 0;

    /// <summary>
    /// 预先声明或更新指定技能键的最大充能层数与单层恢复时长（若已有记录则保留已消耗进度并惰性推进）。
    /// </summary>
    public void Configure(int key, int maxCharges, int rechargeMs, long nowMs = 0)
    {
        var clampedMax = Math.Max(1, maxCharges);
        var clampedRecharge = Math.Max(0, rechargeMs);
        var idx = FindIndex(key);
        if (idx >= 0)
        {
            ref var e = ref _entries[idx];
            AdvanceEntry(ref e, nowMs);
            var prevMax = e.MaxCharges;
            e.MaxCharges = clampedMax;
            e.RechargeMs = clampedRecharge;
            if (clampedMax > prevMax && e.NextChargeAtMs == 0)
            {
                e.Charges += clampedMax - prevMax;
            }
            if (e.Charges >= e.MaxCharges)
            {
                e.Charges = e.MaxCharges;
                e.NextChargeAtMs = 0;
            }
            else if (e.NextChargeAtMs == 0 && clampedRecharge > 0)
            {
                e.NextChargeAtMs = nowMs + clampedRecharge;
            }
            return;
        }

        AppendEntry(new Entry
        {
            Key = key,
            MaxCharges = clampedMax,
            Charges = clampedMax,
            RechargeMs = clampedRecharge,
            NextChargeAtMs = 0,
        });
    }

    /// <summary>
    /// 获取指定技能键在当前时刻的可用充能层数（若处于打断短惩罚锁定 <c>Lockout</c> 期内则暂时返回 0；若从未记录则返回 <paramref name="defaultMaxCharges"/>）。
    /// </summary>
    public int GetAvailableCharges(int key, long nowMs, int defaultMaxCharges = 1)
    {
        var idx = FindIndex(key);
        if (idx < 0) return Math.Max(1, defaultMaxCharges);

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        if (nowMs < e.LockoutUntilMs) return 0;
        return e.Charges;
    }

    /// <summary>
    /// 判断指定技能键当前是否至少拥有 1 层可用充能且未处于打断惩罚锁定期。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasCharge(int key, long nowMs) => GetAvailableCharges(key, nowMs, 1) > 0;

    /// <summary>
    /// 查询下一层充能恢复（或打断惩罚锁定解除）还需等待的毫秒数；若已满层且未锁定则返回 0。
    /// </summary>
    public long NextChargeRemainingMs(int key, long nowMs)
    {
        var idx = FindIndex(key);
        if (idx < 0) return 0;

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        var lockoutRem = e.LockoutUntilMs > nowMs ? e.LockoutUntilMs - nowMs : 0;
        var chargeRem = (e.Charges < e.MaxCharges && e.NextChargeAtMs > nowMs)
            ? e.NextChargeAtMs - nowMs
            : 0;
        return Math.Max(lockoutRem, chargeRem);
    }

    /// <summary>
    /// 查询距离该技能至少拥有 1 层可用充能且脱离打断惩罚锁定还需等待的毫秒数（即可再次按下释放的最短等待时间）。
    /// </summary>
    public long ReadyToCastRemainingMs(int key, long nowMs)
    {
        var idx = FindIndex(key);
        if (idx < 0) return 0;

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        var lockoutRem = e.LockoutUntilMs > nowMs ? e.LockoutUntilMs - nowMs : 0;
        if (e.Charges > 0) return lockoutRem;
        var chargeRem = e.NextChargeAtMs > nowMs ? e.NextChargeAtMs - nowMs : 0;
        return Math.Max(lockoutRem, chargeRem);
    }

    /// <summary>
    /// 尝试消耗 1 层技能充能并按需启动充能恢复计时。
    /// </summary>
    /// <param name="key">技能冷却键。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="rechargeMs">单层充能恢复时长（毫秒）。</param>
    /// <param name="maxCharges">该技能的最大充能层数（最小为 1）。</param>
    /// <returns>若存在可用充能并成功扣除则返回 <c>true</c>；否则返回 <c>false</c>。</returns>
    public bool TryConsumeCharge(int key, long nowMs, int rechargeMs, int maxCharges = 1)
    {
        var clampedMax = Math.Max(1, maxCharges);
        var clampedRecharge = Math.Max(0, rechargeMs);
        var idx = FindIndex(key);

        if (idx < 0)
        {
            if (clampedRecharge == 0)
            {
                return true;
            }

            AppendEntry(new Entry
            {
                Key = key,
                MaxCharges = clampedMax,
                Charges = clampedMax - 1,
                RechargeMs = clampedRecharge,
                NextChargeAtMs = nowMs + clampedRecharge,
            });
            return true;
        }

        ref var e = ref _entries[idx];
        e.MaxCharges = clampedMax;
        e.RechargeMs = clampedRecharge;
        AdvanceEntry(ref e, nowMs);

        if (nowMs < e.LockoutUntilMs || e.Charges <= 0)
        {
            return false;
        }

        if (clampedRecharge == 0)
        {
            e.Charges = e.MaxCharges;
            e.NextChargeAtMs = 0;
            return true;
        }

        var wasFull = e.Charges >= e.MaxCharges;
        e.Charges--;
        if (wasFull || e.NextChargeAtMs <= 0)
        {
            e.NextChargeAtMs = nowMs + clampedRecharge;
        }

        return true;
    }

    /// <summary>
    /// 施加一次独立的短冷却锁定（常用于前摇读条被打断时的短惩罚冷却，不损耗已积攒的多充能层数，锁定到期后原充能层数立即恢复可用）。
    /// </summary>
    public void ApplyLockout(int key, long nowMs, int lockoutMs, int maxCharges = 1, int rechargeMs = 0)
    {
        if (lockoutMs <= 0) return;

        var clampedMax = Math.Max(1, maxCharges);
        var clampedRecharge = Math.Max(0, rechargeMs);
        var idx = FindIndex(key);
        if (idx < 0)
        {
            AppendEntry(new Entry
            {
                Key = key,
                MaxCharges = clampedMax,
                Charges = clampedMax,
                RechargeMs = clampedRecharge,
                NextChargeAtMs = 0,
                LockoutUntilMs = nowMs + lockoutMs,
            });
            return;
        }

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        e.LockoutUntilMs = Math.Max(e.LockoutUntilMs, nowMs + lockoutMs);
    }

    /// <summary>
    /// 动态调整指定技能的冷却进度（负数 <paramref name="deltaMs"/> 代表缩短冷却，例如“暴击减少 1500ms 冷却”；正数代表延长冷却）。
    /// </summary>
    /// <remarks>
    /// 当缩短量跨越下一层恢复阈值时，余量会自动滚入再下一层充能计时，无精度损失。
    /// </remarks>
    public void ModifyCooldown(int key, long nowMs, int deltaMs)
    {
        if (deltaMs == 0) return;
        var idx = FindIndex(key);
        if (idx < 0) return;

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        if (e.Charges >= e.MaxCharges) return;

        e.NextChargeAtMs += deltaMs;
        AdvanceEntry(ref e, nowMs);
    }

    /// <summary>
    /// 立即为指定技能返还或奖励若干充能层数（上限不超过 <c>MaxCharges</c>）。
    /// </summary>
    public void GrantCharges(int key, long nowMs, int chargesToGrant = 1)
    {
        if (chargesToGrant <= 0) return;
        var idx = FindIndex(key);
        if (idx < 0) return;

        ref var e = ref _entries[idx];
        AdvanceEntry(ref e, nowMs);
        e.Charges = Math.Min(e.MaxCharges, e.Charges + chargesToGrant);
        if (e.Charges >= e.MaxCharges)
        {
            e.NextChargeAtMs = 0;
        }
    }

    /// <summary>
    /// 立即充满并重置指定技能键的全部冷却与锁定状态。
    /// </summary>
    public void ResetSkill(int key)
    {
        var idx = FindIndex(key);
        if (idx < 0) return;
        _entries[idx].Charges = _entries[idx].MaxCharges;
        _entries[idx].NextChargeAtMs = 0;
        _entries[idx].LockoutUntilMs = 0;
    }

    /// <summary>
    /// 清空全部技能冷却与 GCD 记录（不释放已分配的槽位数组以保持零 GC）。
    /// </summary>
    public void Clear()
    {
        _count = 0;
        _gcdReadyAtMs = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindIndex(int key)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key) return i;
        }
        return -1;
    }

    private void AppendEntry(in Entry entry)
    {
        if (_entries.Length == 0)
        {
            _entries = new Entry[4];
        }
        else if (_count == _entries.Length)
        {
            Array.Resize(ref _entries, _entries.Length * 2);
        }

        _entries[_count++] = entry;
    }

    private static void AdvanceEntry(ref Entry e, long nowMs)
    {
        if (e.Charges >= e.MaxCharges)
        {
            e.Charges = e.MaxCharges;
            e.NextChargeAtMs = 0;
            return;
        }

        if (e.RechargeMs <= 0)
        {
            e.Charges = e.MaxCharges;
            e.NextChargeAtMs = 0;
            return;
        }

        if (nowMs < e.NextChargeAtMs)
        {
            return;
        }

        var elapsed = nowMs - e.NextChargeAtMs;
        var gained = 1L + elapsed / e.RechargeMs;
        var newCharges = e.Charges + gained;
        if (newCharges >= e.MaxCharges)
        {
            e.Charges = e.MaxCharges;
            e.NextChargeAtMs = 0;
        }
        else
        {
            e.Charges = (int)newCharges;
            e.NextChargeAtMs += gained * e.RechargeMs;
        }
    }
}

/// <summary>
/// 不可变的玩法无关技能时序与打断机制模板（GAS-Lite Ability Spec），可在全场景所有实体间只读共享。
/// </summary>
public sealed class AbilityDefinition
{
    private static readonly int[] DefaultSingleHitOffset = [0];

    /// <summary>获取技能全局唯一 ID。</summary>
    public required int AbilityId { get; init; }

    /// <summary>获取冷却共享组键；为 0 时默认使用 <see cref="AbilityId"/>（多个技能配置相同非零键即可共享充能与 CD）。</summary>
    public int CooldownGroupKey { get; init; }

    /// <summary>获取实际生效的冷却键。</summary>
    public int EffectiveCooldownKey => CooldownGroupKey != 0 ? CooldownGroupKey : AbilityId;

    /// <summary>获取单层充能的冷却恢复时长（毫秒）。</summary>
    public int CooldownMs { get; init; }

    /// <summary>获取最大可积攒的充能层数（默认为 1）。</summary>
    public int MaxCharges { get; init; } = 1;

    /// <summary>获取释放该技能触发的全局公共冷却时长（毫秒，默认 0 表示不触发 GCD）。</summary>
    public int GcdMs { get; init; }

    /// <summary>指示该技能起手时是否无视当前正在进行的全局公共冷却（如瞬发防御技或解控技）。</summary>
    public bool IgnoresGcd { get; init; }

    /// <summary>获取技能充能扣除时机策略（默认起手即扣，读条大招可设为 <see cref="CooldownCommitTiming.OnWindupComplete"/>）。</summary>
    public CooldownCommitTiming CooldownTiming { get; init; } = CooldownCommitTiming.OnCastStart;

    /// <summary>获取当 <see cref="CooldownTiming"/> 为 <see cref="CooldownCommitTiming.OnWindupComplete"/> 且在前摇阶段被打断时的短惩罚锁定毫秒数（默认 0 表示全额返还不进 CD）。</summary>
    public int InterruptCooldownMs { get; init; }

    /// <summary>获取前摇/读条时长（毫秒，0 表示瞬发无前摇）。</summary>
    public int WindupMs { get; init; }

    /// <summary>
    /// 获取相对于前摇完成时刻（<c>StartMs + WindupMs</c>）的多段生效帧时间偏移毫秒数组（必须非负且单调非递减）。
    /// 未指定或为空时默认在前摇结束瞬间触发单次命中（即 <c>[0]</c>）。
    /// </summary>
    public int[] HitOffsetsMs { get; init; } = DefaultSingleHitOffset;

    /// <summary>获取最后一段生效帧触发后的收招后摇时长（毫秒，0 表示无后摇）。</summary>
    public int RecoveryMs { get; init; }

    /// <summary>指示收招后摇阶段（<see cref="AbilityPhase.Recovery"/>）是否允许被新技能提前取消（动作游戏“取消后摇”机制，默认 <c>true</c>）。</summary>
    public bool AllowCancelRecovery { get; init; } = true;

    /// <summary>指示该技能是否拥有高优主动断招权限（如闪避翻滚/解控瞬移，可在另一技能处于前摇或引导中途主动打断原技能并立即释放，默认 <c>false</c>）。</summary>
    public bool CanCancelActiveCast { get; init; }

    /// <summary>指示前摇与持续引导期间一旦发生移动是否立即自动打断施法（站桩吟唱/引导技能设为 <c>true</c>）。</summary>
    public bool InterruptOnMove { get; init; }

    /// <summary>获取禁止起手释放该技能的状态位掩码（默认包含死亡、眩晕、沉默、冰冻）。</summary>
    public StateTagFlags BlockedByTags { get; init; } =
        StateTagFlags.Dead | StateTagFlags.Stunned | StateTagFlags.Silenced | StateTagFlags.Frozen;

    /// <summary>获取施法进行中一旦出现即强制打断施法的状态位掩码（默认包含死亡、眩晕、沉默、冰冻）。</summary>
    public StateTagFlags InterruptOnTags { get; init; } =
        StateTagFlags.Dead | StateTagFlags.Stunned | StateTagFlags.Silenced | StateTagFlags.Frozen;

    /// <summary>获取在前摇与引导阶段临时授予施法者自身的状态位掩码（如霸体免控自定义标签或读条自我定身）。</summary>
    public StateTagFlags GrantedCastingTags { get; init; }
}

/// <summary>
/// 发起一次施法请求的目标与空间瞄准参数载荷（纯值类型零分配）。
/// </summary>
public readonly struct AbilityTargetSpec
{
    /// <summary>锁定的单体目标实体主键（无锁定技能可为 <c>default</c>）。</summary>
    public AoiEntityKey TargetEntity { get; init; }

    /// <summary>目标落点世界坐标（地面指向型 AOE 使用）。</summary>
    public Vec2 TargetPoint { get; init; }

    /// <summary>施法朝向单位向量（方向型扇形/激光/弹道使用）。</summary>
    public Vec2 AimDirection { get; init; }

    /// <summary>业务透传整型参数（如蓄力档位或派生段号）。</summary>
    public int UserParam { get; init; }

    /// <summary>快捷构造朝向型无锁定瞄准参数。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AbilityTargetSpec FromDirection(Vec2 direction, int userParam = 0) =>
        new() { AimDirection = direction.Normalized(), UserParam = userParam };

    /// <summary>快捷构造单体锁定目标参数。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AbilityTargetSpec FromEntity(AoiEntityKey target, Vec2 fallbackDirection = default) =>
        new() { TargetEntity = target, AimDirection = fallbackDirection.Normalized() };

    /// <summary>快捷构造地面坐标点瞄准参数。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AbilityTargetSpec FromPoint(Vec2 point, Vec2 aimDirection = default) =>
        new() { TargetPoint = point, AimDirection = aimDirection.Normalized() };
}

/// <summary>
/// 透传给生命周期回调的只读施法运行快照。
/// </summary>
public readonly struct AbilityCastSnapshot
{
    /// <summary>获取施法者实体主键。</summary>
    public AoiEntityKey Caster { get; init; }

    /// <summary>获取单调递增的本次施法实例唯一序号。</summary>
    public long CastSequenceId { get; init; }

    /// <summary>获取当前执行的技能模板定义。</summary>
    public AbilityDefinition Definition { get; init; }

    /// <summary>获取起手时锁定的目标与方向瞄准快照。</summary>
    public AbilityTargetSpec Target { get; init; }

    /// <summary>获取本次施法起手时的仿真时间戳（毫秒）。</summary>
    public long StartMs { get; init; }

    /// <summary>获取当前回调触发时的仿真时间戳（毫秒）。</summary>
    public long TriggerMs { get; init; }

    /// <summary>获取本次施法总生效段数。</summary>
    public int TotalHits { get; init; }
}

/// <summary>
/// 施法生命周期与命中帧回调契约接口，将通用时序状态机与具体资源扣减、空间选怪和伤害结算彻底解耦。
/// </summary>
public interface IAbilityLifecycleCallbacks
{
    /// <summary>
    /// 在通过状态标签与冷却校验后调用，由业务层校验并扣减法力/怒气/能量等资源。返回 <c>false</c> 时本次施法被拒绝且不扣冷却。
    /// </summary>
    bool TryConsumeCost(AoiEntityKey caster, AbilityDefinition definition, in AbilityTargetSpec target) => true;

    /// <summary>当施法成功起手（进入前摇或瞬发执行前）时触发。</summary>
    void OnCastStarted(in AbilityCastSnapshot cast) { }

    /// <summary>当时间轴推进到达第 <paramref name="hitIndex"/> 段生效帧时触发（0-based）。</summary>
    void OnAbilityHit(in AbilityCastSnapshot cast, int hitIndex);

    /// <summary>当施法在前摇或引导阶段被状态标签、移动或主动指令打断时触发（保证后续未触发的命中帧绝不再执行）。</summary>
    void OnCastInterrupted(in AbilityCastSnapshot cast, AbilityInterruptReason reason) { }

    /// <summary>当全部生效帧与收招后摇正常结束（或后摇被合法提前取消）时触发。</summary>
    void OnCastCompleted(in AbilityCastSnapshot cast, bool recoveryCanceled) { }
}

/// <summary>
/// 单实体零分配施法时间轴与状态标签自动打断状态机（GAS-Lite Ability Runner）。
/// </summary>
/// <remarks>
/// 核心工程保障：
/// <list type="bullet">
/// <item><description><b>零幽灵帧承诺</b>：施法者一旦挂载 <see cref="AbilityDefinition.InterruptOnTags"/>（如死亡/眩晕/沉默）或发生移动断招，立即终止时间轴，彻底杜绝“角色已死或被晕后延迟定时器仍劈出技能”的经典线上故障；</description></item>
/// <item><description><b>重入安全守卫</b>：所有回调点均通过单调 <c>CastSequenceId</c> 校验实例身份，即使在 <c>OnAbilityHit</c> 内部反伤致死、自我眩晕或立即派生下一技能，状态机也绝不会错乱或越界；</description></item>
/// <item><description><b>零堆分配</b>：整个施法周期仅读写结构体字段，稳态运行 0 字节 GC 分配。</description></item>
/// </list>
/// </remarks>
public sealed class AbilityTimelineRunner
{
    private long _nextSequenceId = 1;
    private long _activeSequenceId;
    private AoiEntityKey _caster;
    private AbilityDefinition? _activeDef;
    private AbilityTargetSpec _activeTarget;
    private AbilityPhase _phase = AbilityPhase.Idle;
    private long _startMs;
    private long _windupEndMs;
    private long _recoveryEndMs;
    private int _nextHitIndex;
    private bool _cooldownCommitted;

    /// <summary>获取当前所处的施法阶段。</summary>
    public AbilityPhase Phase => _phase;

    /// <summary>指示当前是否正在执行某个施法生命周期（含前摇、引导或后摇）。</summary>
    public bool IsBusy => _phase != AbilityPhase.Idle;

    /// <summary>获取当前正在执行的技能定义；空闲时为 <c>null</c>。</summary>
    public AbilityDefinition? ActiveDefinition => _activeDef;

    /// <summary>获取当前活跃施法的单调递增唯一序号；空闲时为 0。</summary>
    public long ActiveSequenceId => _activeSequenceId;

    /// <summary>
    /// 获取当前施法阶段临时授予宿主的状态位掩码（仅在 <see cref="AbilityPhase.Windup"/> 与 <see cref="AbilityPhase.Channeling"/> 期间生效，后摇与空闲阶段为 <see cref="StateTagFlags.None"/>）。
    /// </summary>
    public StateTagFlags ActiveCastingTags =>
        (_phase is AbilityPhase.Windup or AbilityPhase.Channeling) && _activeDef is not null
            ? _activeDef.GrantedCastingTags
            : StateTagFlags.None;

    /// <summary>
    /// 尝试为实体发起一次新技能施法，依次执行忙碌/后摇取消判定、禁止状态标签校验、GCD 与充能校验、业务消耗校验，并在瞬发（<c>WindupMs == 0</c>）时同步完成首帧推进。
    /// </summary>
    /// <param name="caster">施法者实体主键。</param>
    /// <param name="definition">技能时序机制定义。</param>
    /// <param name="target">目标与方向瞄准快照。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="externalStateTags">施法者当前外部生效的状态位掩码（基础状态 | Buff 状态）。</param>
    /// <param name="cooldowns">施法者的充能与 GCD 冷却管理表。</param>
    /// <param name="callbacks">生命周期与命中回调接收器。</param>
    /// <returns>若成功起手则返回 <see cref="CastRejectReason.None"/>，否则返回具体拒绝原因。</returns>
    public CastRejectReason TryStartCast(
        AoiEntityKey caster,
        AbilityDefinition? definition,
        in AbilityTargetSpec target,
        long nowMs,
        StateTagFlags externalStateTags,
        ChargeCooldownTable cooldowns,
        IAbilityLifecycleCallbacks? callbacks)
    {
        if (definition is null)
        {
            return CastRejectReason.InvalidDefinition;
        }

        // 1. 若当前仍处于另一技能生命周期：前摇/引导仅允许被 CanCancelActiveCast 高优技能打断；后摇阶段在 AllowCancelRecovery 为 true 时允许取消
        if (_phase != AbilityPhase.Idle)
        {
            var canPreempt = (_phase == AbilityPhase.Recovery && _activeDef is not null && _activeDef.AllowCancelRecovery)
                             || definition.CanCancelActiveCast;
            if (!canPreempt)
            {
                return CastRejectReason.BusyCasting;
            }
        }

        // 2. 校验禁止施法的状态位掩码（如眩晕、沉默、缴械、死亡）
        if ((externalStateTags & definition.BlockedByTags) != 0)
        {
            return CastRejectReason.BlockedByStateTag;
        }

        // 3. 校验全局公共冷却（GCD）与技能自身可用充能
        if (!definition.IgnoresGcd && !cooldowns.IsGcdReady(nowMs))
        {
            return CastRejectReason.OnGlobalCooldown;
        }

        var cdKey = definition.EffectiveCooldownKey;
        if (definition.CooldownMs > 0 &&
            cooldowns.GetAvailableCharges(cdKey, nowMs, definition.MaxCharges) <= 0)
        {
            return CastRejectReason.OnCooldown;
        }

        // 4. 回调业务层校验并扣减法力/能量等消耗
        if (callbacks is not null && !callbacks.TryConsumeCost(caster, definition, in target))
        {
            return CastRejectReason.CostCheckFailed;
        }

        // 5. 若此前处于可取消后摇阶段或高优主动断招（如翻滚取消前摇/引导），先干净闭合/中断上一技能生命周期（重入安全校验）
        if (_phase != AbilityPhase.Idle && _activeDef is not null)
        {
            if (_phase == AbilityPhase.Recovery)
            {
                var prevSnap = BuildSnapshot(nowMs);
                ClearState();
                callbacks?.OnCastCompleted(in prevSnap, recoveryCanceled: true);
            }
            else
            {
                Interrupt(nowMs, AbilityInterruptReason.ExplicitCancel, cooldowns, callbacks);
            }

            if (_phase != AbilityPhase.Idle)
            {
                return CastRejectReason.BusyCasting;
            }
        }

        // 6. 正式提交起手状态与冷却
        var seqId = _nextSequenceId++;
        _activeSequenceId = seqId;
        _caster = caster;
        _activeDef = definition;
        _activeTarget = target;
        _startMs = nowMs;
        _windupEndMs = nowMs + Math.Max(0, definition.WindupMs);
        _recoveryEndMs = 0;
        _nextHitIndex = 0;
        _phase = AbilityPhase.Windup;
        _cooldownCommitted = false;

        if (definition.GcdMs > 0)
        {
            cooldowns.TriggerGcd(nowMs, definition.GcdMs);
        }

        if (definition.CooldownTiming == CooldownCommitTiming.OnCastStart)
        {
            if (definition.CooldownMs > 0 &&
                !cooldowns.TryConsumeCharge(cdKey, nowMs, definition.CooldownMs, definition.MaxCharges))
            {
                // 抢占/重入可能已消耗共享冷却键；扣费失败必须撤销本次施法，绝不免费释放。
                ClearState();
                callbacks?.OnCastCompleted(BuildSnapshot(nowMs), recoveryCanceled: true);
                return CastRejectReason.OnCooldown;
            }
            _cooldownCommitted = true;
        }

        var startSnap = BuildSnapshot(nowMs);
        callbacks?.OnCastStarted(in startSnap);

        // 重入守卫：OnCastStarted 中可能触发状态变更导致当前施法已被取消或替换
        if (_activeSequenceId != seqId || _phase == AbilityPhase.Idle)
        {
            return CastRejectReason.None;
        }

        // 7. 若为瞬发（WindupMs == 0），在当前时间戳立即推进触发所有 0ms 偏移命中帧
        if (nowMs >= _windupEndMs)
        {
            AdvanceTimeline(nowMs, externalStateTags, isMoving: false, cooldowns, callbacks);
        }

        return CastRejectReason.None;
    }

    /// <summary>
    /// 在每个逻辑 Tick 推进施法状态机：优先检测状态标签与移动打断，随后按精确时间轴触发到期命中帧与阶段流转。
    /// </summary>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="externalStateTags">施法者当前外部生效的状态位掩码（基础状态 | Buff 状态，不含 <see cref="ActiveCastingTags"/>）。</param>
    /// <param name="isMoving">施法者本帧是否处于移动中（用于判定站桩读条/引导移动断招）。</param>
    /// <param name="cooldowns">施法者的充能冷却表（用于在 <see cref="CooldownCommitTiming.OnWindupComplete"/> 模式下提交充能扣除或打断惩罚）。</param>
    /// <param name="callbacks">生命周期与命中回调接收器。</param>
    public void Tick(
        long nowMs,
        StateTagFlags externalStateTags,
        bool isMoving,
        ChargeCooldownTable cooldowns,
        IAbilityLifecycleCallbacks? callbacks)
    {
        if (_phase == AbilityPhase.Idle || _activeDef is null)
        {
            return;
        }

        AdvanceTimeline(nowMs, externalStateTags, isMoving, cooldowns, callbacks);
    }

    /// <summary>
    /// 主动打断当前正在进行的前摇或引导施法（若已处于收招后摇阶段且允许取消则直接结束空闲）。
    /// </summary>
    /// <returns>若确实存在活跃施法并被成功终止则返回 <c>true</c>。</returns>
    public bool Interrupt(
        long nowMs,
        AbilityInterruptReason reason,
        ChargeCooldownTable? cooldowns = null,
        IAbilityLifecycleCallbacks? callbacks = null)
    {
        if (_phase == AbilityPhase.Idle || _activeDef is null)
        {
            return false;
        }

        if (_phase == AbilityPhase.Recovery)
        {
            var completeSnap = BuildSnapshot(nowMs);
            ClearState();
            callbacks?.OnCastCompleted(in completeSnap, recoveryCanceled: true);
            return true;
        }

        var def = _activeDef;
        var wasCommitted = _cooldownCommitted;
        var snap = BuildSnapshot(nowMs);
        ClearState();

        if (!wasCommitted && def.InterruptCooldownMs > 0 && cooldowns is not null)
        {
            cooldowns.ApplyLockout(
                def.EffectiveCooldownKey,
                nowMs,
                def.InterruptCooldownMs,
                def.MaxCharges,
                def.CooldownMs);
        }

        callbacks?.OnCastInterrupted(in snap, reason == AbilityInterruptReason.None ? AbilityInterruptReason.ExplicitCancel : reason);
        return true;
    }

    /// <summary>
    /// 强制清空当前施法状态（不触发完成回调，常用于实体彻底销毁或场景对象池回收）。
    /// </summary>
    public void Reset() => ClearState();

    private void AdvanceTimeline(
        long nowMs,
        StateTagFlags externalStateTags,
        bool isMoving,
        ChargeCooldownTable cooldowns,
        IAbilityLifecycleCallbacks? callbacks)
    {
        var seqId = _activeSequenceId;
        var def = _activeDef;
        if (def is null) return;

        // 1. 在前摇与引导阶段执行硬控/沉默/死亡打断与移动打断检测（哪怕同一帧跨过了命中时间点，只要本帧已被控就绝不允许幽灵出招！）
        if (_phase is AbilityPhase.Windup or AbilityPhase.Channeling)
        {
            if ((externalStateTags & def.InterruptOnTags) != 0)
            {
                Interrupt(nowMs, AbilityInterruptReason.StateTagControl, cooldowns, callbacks);
                return;
            }

            if (isMoving && def.InterruptOnMove)
            {
                Interrupt(nowMs, AbilityInterruptReason.Movement, cooldowns, callbacks);
                return;
            }
        }
        else if (_phase == AbilityPhase.Recovery)
        {
            // 后摇阶段若角色死亡，立即清空收招状态
            if ((externalStateTags & StateTagFlags.Dead) != 0)
            {
                ClearState();
                return;
            }
        }

        // 2. 前摇读条完成 -> 正式提交延迟型冷却并转入多段生效阶段
        if (_phase == AbilityPhase.Windup)
        {
            if (nowMs < _windupEndMs)
            {
                return;
            }

            if (!_cooldownCommitted)
            {
                if (def.CooldownMs > 0)
                {
                    if (!cooldowns.TryConsumeCharge(def.EffectiveCooldownKey, _windupEndMs, def.CooldownMs, def.MaxCharges))
                    {
                        // 极端保护：前摇期间充能被外部事件抽空则安全打断
                        Interrupt(nowMs, AbilityInterruptReason.ExplicitCancel, cooldowns, callbacks);
                        return;
                    }
                }
                _cooldownCommitted = true;
            }

            _phase = AbilityPhase.Channeling;
        }

        // 3. 多段生效帧推进：逐段触发所有已到达时间戳（<= nowMs）的命中点
        if (_phase == AbilityPhase.Channeling)
        {
            var offsets = def.HitOffsetsMs ?? [];
            var totalHits = offsets.Length > 0 ? offsets.Length : 1;

            while (_nextHitIndex < totalHits)
            {
                var offsetMs = offsets.Length > 0 ? Math.Max(0, offsets[_nextHitIndex]) : 0;
                var hitTimeMs = _windupEndMs + offsetMs;
                if (nowMs < hitTimeMs)
                {
                    return; // 尚有后续段未到触发时刻，继续留在 Channeling
                }

                var hitIdx = _nextHitIndex++;
                var hitSnap = BuildSnapshot(hitTimeMs, totalHits);
                callbacks?.OnAbilityHit(in hitSnap, hitIdx);

                // 重入安全守卫：OnAbilityHit 回调中可能反伤致死、自我打断或派生切换到另一技能
                if (_activeSequenceId != seqId || _phase != AbilityPhase.Channeling)
                {
                    return;
                }
            }

            // 全部命中段均已触发完毕 -> 进入收招后摇或直接完成闭合
            var lastOffsetMs = offsets.Length > 0 ? Math.Max(0, offsets[^1]) : 0;
            var lastHitMs = _windupEndMs + lastOffsetMs;
            var recoveryMs = Math.Max(0, def.RecoveryMs);
            _recoveryEndMs = lastHitMs + recoveryMs;

            if (recoveryMs > 0 && nowMs < _recoveryEndMs)
            {
                _phase = AbilityPhase.Recovery;
                return;
            }

            var doneSnap = BuildSnapshot(nowMs, totalHits);
            ClearState();
            callbacks?.OnCastCompleted(in doneSnap, recoveryCanceled: false);
            return;
        }

        // 4. 收招后摇阶段到期闭合
        if (_phase == AbilityPhase.Recovery && nowMs >= _recoveryEndMs)
        {
            var doneSnap = BuildSnapshot(nowMs);
            ClearState();
            callbacks?.OnCastCompleted(in doneSnap, recoveryCanceled: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AbilityCastSnapshot BuildSnapshot(long triggerMs, int totalHitsOverride = 0)
    {
        var def = _activeDef!;
        var offsets = def.HitOffsetsMs;
        var total = totalHitsOverride > 0
            ? totalHitsOverride
            : (offsets is { Length: > 0 } ? offsets.Length : 1);

        return new AbilityCastSnapshot
        {
            Caster = _caster,
            CastSequenceId = _activeSequenceId,
            Definition = def,
            Target = _activeTarget,
            StartMs = _startMs,
            TriggerMs = triggerMs,
            TotalHits = total,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearState()
    {
        _activeSequenceId = 0;
        _activeDef = null;
        _activeTarget = default;
        _phase = AbilityPhase.Idle;
        _startMs = 0;
        _windupEndMs = 0;
        _recoveryEndMs = 0;
        _nextHitIndex = 0;
        _cooldownCommitted = false;
    }
}
