using System.Runtime.CompilerServices;
using Pixiu.AOI;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Ecs;

namespace Pixiu.Combat.Core;

/// <summary>
/// 伤害来源与机制特性位掩码，供战斗事件钩子精准区分直接攻击、持续跳血、反伤、派生特效与穿盾真实伤害。
/// </summary>
[Flags]
public enum DamageFlags : ushort
{
    /// <summary>未指定特殊标签。</summary>
    None = 0,

    /// <summary>主动技能或普通攻击造成的直接伤害。</summary>
    Direct = 1 << 0,

    /// <summary>周期性持续伤害（如流血、灼烧 DoT）。</summary>
    Periodic = 1 << 1,

    /// <summary>受击反伤/荆棘反射伤害（常规反伤钩子可检查该位以避免无意义的乒乓触发）。</summary>
    Reflected = 1 << 2,

    /// <summary>由装备、天赋或被动钩子派生触发的附带特效伤害（Proc）。</summary>
    Proc = 1 << 3,

    /// <summary>真实伤害标签（业务减伤钩子可据此跳过护甲/常规减伤）。</summary>
    TrueDamage = 1 << 4,

    /// <summary>穿透护盾标签（直接绕过 <see cref="DamageShieldBar"/> 扣减生命值）。</summary>
    BypassShield = 1 << 5,

    /// <summary>场景环境或机关陷阱伤害。</summary>
    Environmental = 1 << 6,
}

/// <summary>
/// 单实体零分配定时吸收护盾池（按最早过期优先 FIFO 顺序自动抵扣伤害）。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>解决多护盾并存时的经典浪费问题：优先消耗即将过期的短时技能护盾，保留长时或永久护盾；</description></item>
/// <item><description>未添加护盾时内部数组保持 <see cref="Array.Empty{T}"/>，对普通无护盾怪物零额外内存占用。</description></item>
/// </list>
/// </remarks>
public sealed class DamageShieldBar
{
    private struct ShieldEntry
    {
        public int ShieldId;
        public AoiEntityKey Source;
        public int Remaining;
        public long ExpireMs;
    }

    private ShieldEntry[] _shields = [];
    private int _count;

    /// <summary>获取当前未清零的护盾条目数（含尚未惰性清理的条目）。</summary>
    public int EntryCount => _count;

    /// <summary>
    /// 添加或刷新一层吸收护盾，并按过期时间由早到晚有序插入（永久护盾 <c>durationMs &lt;= 0</c> 排在末尾最后消耗）。
    /// </summary>
    /// <param name="shieldId">护盾模板 ID（非 0 时同 ID 护盾默认取较大剩余值或按 <paramref name="stackAmount"/> 累加）。</param>
    /// <param name="source">施加者实体主键。</param>
    /// <param name="amount">护盾吸收量（小于等于 0 时忽略）。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="durationMs">持续时长（毫秒；小于等于 0 表示不过期的常驻护盾）。</param>
    /// <param name="stackAmount">同 <paramref name="shieldId"/> 重复施加时是否累加盾量（<c>false</c> 则取当前剩余量与新盾量的较大值）。</param>
    public void AddShield(
        int shieldId,
        AoiEntityKey source,
        int amount,
        long nowMs,
        int durationMs,
        bool stackAmount = false)
    {
        if (amount <= 0) return;
        PurgeExpired(nowMs);

        var expireMs = durationMs > 0 ? nowMs + durationMs : long.MaxValue;

        if (shieldId != 0)
        {
            for (var i = 0; i < _count; i++)
            {
                if (_shields[i].ShieldId != shieldId) continue;

                var merged = stackAmount
                    ? (int)Math.Min((long)_shields[i].Remaining + amount, int.MaxValue)
                    : Math.Max(_shields[i].Remaining, amount);

                RemoveAtShift(i);
                InsertSorted(new ShieldEntry
                {
                    ShieldId = shieldId,
                    Source = source,
                    Remaining = merged,
                    ExpireMs = expireMs,
                });
                return;
            }
        }

        InsertSorted(new ShieldEntry
        {
            ShieldId = shieldId,
            Source = source,
            Remaining = amount,
            ExpireMs = expireMs,
        });
    }

    /// <summary>
    /// 计算指定时刻当前全部有效未过期护盾的总剩余吸收量。
    /// </summary>
    public int GetTotalShield(long nowMs)
    {
        PurgeExpired(nowMs);
        long sum = 0;
        for (var i = 0; i < _count; i++)
        {
            sum += _shields[i].Remaining;
        }
        return (int)Math.Min(sum, int.MaxValue);
    }

    /// <summary>
    /// 按最早过期优先（FIFO）顺序吸收传入伤害，自动移除耗尽或已过期的护盾层。
    /// </summary>
    /// <param name="incomingDamage">待吸收的伤害值。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <returns>实际被护盾成功吸收抵消的伤害数值（<c>0 .. incomingDamage</c>）。</returns>
    public int Absorb(int incomingDamage, long nowMs)
    {
        if (incomingDamage <= 0 || _count == 0) return 0;
        PurgeExpired(nowMs);
        if (_count == 0) return 0;

        var remainingDmg = incomingDamage;
        var absorbed = 0;
        var readIdx = 0;

        while (readIdx < _count && remainingDmg > 0)
        {
            ref var s = ref _shields[readIdx];
            if (s.Remaining <= remainingDmg)
            {
                absorbed += s.Remaining;
                remainingDmg -= s.Remaining;
                s.Remaining = 0;
                readIdx++;
            }
            else
            {
                s.Remaining -= remainingDmg;
                absorbed += remainingDmg;
                remainingDmg = 0;
                break;
            }
        }

        if (readIdx > 0)
        {
            var survivorCount = _count - readIdx;
            if (survivorCount > 0)
            {
                Array.Copy(_shields, readIdx, _shields, 0, survivorCount);
            }
            _count = survivorCount;
        }

        return absorbed;
    }

    /// <summary>按护盾模板 ID 移除指定护盾。</summary>
    public bool RemoveById(int shieldId)
    {
        var removed = false;
        for (var i = _count - 1; i >= 0; i--)
        {
            if (_shields[i].ShieldId == shieldId)
            {
                RemoveAtShift(i);
                removed = true;
            }
        }
        return removed;
    }

    /// <summary>清空全部护盾层（保留数组容量零 GC）。</summary>
    public void Clear() => _count = 0;

    private void PurgeExpired(long nowMs)
    {
        if (_count == 0) return;
        var write = 0;
        for (var read = 0; read < _count; read++)
        {
            if (_shields[read].ExpireMs > nowMs && _shields[read].Remaining > 0)
            {
                if (write != read) _shields[write] = _shields[read];
                write++;
            }
        }
        _count = write;
    }

    private void InsertSorted(in ShieldEntry entry)
    {
        if (_shields.Length == 0)
        {
            _shields = new ShieldEntry[4];
        }
        else if (_count == _shields.Length)
        {
            Array.Resize(ref _shields, _shields.Length * 2);
        }

        var pos = _count++;
        while (pos > 0 && entry.ExpireMs < _shields[pos - 1].ExpireMs)
        {
            _shields[pos] = _shields[pos - 1];
            pos--;
        }
        _shields[pos] = entry;
    }

    private void RemoveAtShift(int index)
    {
        var tail = _count - index - 1;
        if (tail > 0)
        {
            Array.Copy(_shields, index + 1, _shields, index, tail);
        }
        _count--;
    }
}

/// <summary>
/// 施法前钩子上下文（允许业务被动或场地词缀拦截施法、缩放冷却或修正威力倍率）。
/// </summary>
public struct BeforeCastContext
{
    /// <summary>施法者实体主键。</summary>
    public AoiEntityKey Caster;
    /// <summary>请求释放的技能 ID。</summary>
    public int AbilityId;
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs;
    /// <summary>当前递归触发深度（主动起手为 0）。</summary>
    public int TriggerDepth;
    /// <summary>技能冷却缩放万分比（默认 10000 = 100%，例如冷却缩减 20% 可改为 8000）。</summary>
    public int CooldownScaleBp;
    /// <summary>技能威力加成万分比（默认 10000 = 100%）。</summary>
    public int PowerScaleBp;
    /// <summary>设为 <c>true</c> 时否决并拦截本次施法。</summary>
    public bool CancelCast;
    /// <summary>业务透传扩展字段。</summary>
    public long UserTag;
}

/// <summary>
/// 伤害扣减前可变钩子上下文（用于无敌覆盖、易伤增幅、定值加减伤、自定义护盾抵扣及“免死锁血”保底）。
/// </summary>
public struct BeforeDamageContext
{
    /// <summary>攻击方实体主键。</summary>
    public AoiEntityKey Attacker;
    /// <summary>受击方实体主键。</summary>
    public AoiEntityKey Target;
    /// <summary>技能或伤害来源 ID。</summary>
    public int SkillId;
    /// <summary>初始输入伤害值（钩子可直接修改，或通过 <see cref="FlatModifier"/> / <see cref="DamageMultiplierBp"/> 叠加）。</summary>
    public int BaseDamage;
    /// <summary>固定伤害加减修正量。</summary>
    public int FlatModifier;
    /// <summary>乘算伤害缩放万分比（默认 10000 = 100%，如 25% 易伤设为 12500）。</summary>
    public int DamageMultiplierBp;
    /// <summary>已由前置自定义钩子吸收的护盾数值（管线内置 <see cref="TargetShields"/> 抵扣会在此基础上继续累加）。</summary>
    public int ShieldAbsorbed;
    /// <summary>受击方本次结算允许跌落的最低保底生命值（默认 0；“免死锁 1 血”被动可将其设为 <c>Math.Max(MinimumRemainingHp, 1)</c>）。</summary>
    public int MinimumRemainingHp;
    /// <summary>是否暴击。</summary>
    public bool IsCrit;
    /// <summary>是否被闪避（可由交易预置；全部 OnBeforeDamage 钩子执行完毕后仍为 <c>true</c> 则本次伤害为 0，必中类钩子可将其清除）。</summary>
    public bool IsDodged;
    /// <summary>是否免疫（可由交易预置或由 Invincible/Untargetable 标签推导；全部钩子执行完毕后仍为 <c>true</c> 则本次伤害为 0，真实伤害/破免疫钩子可将其清除）。</summary>
    public bool IsImmune;
    /// <summary>设为 <c>true</c> 时立即终止后续 OnBeforeDamage 钩子并取消本次伤害结算。</summary>
    public bool CancelDamage;
    /// <summary>伤害机制特性位掩码。</summary>
    public DamageFlags Flags;
    /// <summary>受击方结算前当前生命值。</summary>
    public int TargetCurrentHp;
    /// <summary>受击方最大生命值。</summary>
    public int TargetMaxHp;
    /// <summary>受击方可选绑定的定时护盾池。</summary>
    public DamageShieldBar? TargetShields;
    /// <summary>当前递归触发深度（根攻击为 0，首次派生/反伤为 1）。</summary>
    public int TriggerDepth;
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs;
    /// <summary>业务自定义透传标签。</summary>
    public long UserTag;
}

/// <summary>
/// 伤害扣减落地后的只读结果上下文（供吸血、反伤、暴击减 CD、受击回怒等后置钩子消费）。
/// </summary>
public readonly struct AfterDamageContext
{
    /// <summary>攻击方实体主键。</summary>
    public AoiEntityKey Attacker { get; init; }
    /// <summary>受击方实体主键。</summary>
    public AoiEntityKey Target { get; init; }
    /// <summary>技能或伤害来源 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>护盾抵扣前的折算有效伤害。</summary>
    public int MitigatedDamage { get; init; }
    /// <summary>本次被护盾吸收抵消的总伤害量。</summary>
    public int ShieldAbsorbed { get; init; }
    /// <summary>实际从目标生命值中扣除的净血量损失。</summary>
    public int HpLost { get; init; }
    /// <summary>目标扣血后的最新生命值。</summary>
    public int TargetRemainingHp { get; init; }
    /// <summary>本次伤害是否触发暴击。</summary>
    public bool IsCrit { get; init; }
    /// <summary>本次伤害是否直接导致目标生命值归零（击杀）。</summary>
    public bool KilledTarget { get; init; }
    /// <summary>伤害机制特性位掩码。</summary>
    public DamageFlags Flags { get; init; }
    /// <summary>当前递归触发深度。</summary>
    public int TriggerDepth { get; init; }
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
    /// <summary>业务自定义透传标签。</summary>
    public long UserTag { get; init; }
}

/// <summary>
/// 击杀事件只读上下文（供击杀刷新技能充能、击杀回血、赏金结算 Outbox 投递等消费）。
/// </summary>
public readonly struct KillContext
{
    /// <summary>击杀者实体主键。</summary>
    public AoiEntityKey Killer { get; init; }
    /// <summary>被击杀目标实体主键。</summary>
    public AoiEntityKey Victim { get; init; }
    /// <summary>致死技能 ID。</summary>
    public int KillingSkillId { get; init; }
    /// <summary>致死一击的实际扣血量。</summary>
    public int KillingBlowHpLost { get; init; }
    /// <summary>致死伤害特性标签。</summary>
    public DamageFlags Flags { get; init; }
    /// <summary>当前递归触发深度。</summary>
    public int TriggerDepth { get; init; }
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
    /// <summary>业务自定义透传标签。</summary>
    public long UserTag { get; init; }
}

/// <summary>
/// 治疗生效前可变钩子上下文（供重伤减疗、治疗暴击增幅、禁疗或过量治疗转护盾钩子修改）。
/// </summary>
public struct BeforeHealContext
{
    /// <summary>施疗者实体主键。</summary>
    public AoiEntityKey Healer;
    /// <summary>受疗目标实体主键。</summary>
    public AoiEntityKey Target;
    /// <summary>技能或治疗来源 ID。</summary>
    public int SkillId;
    /// <summary>基础治疗量。</summary>
    public int BaseHeal;
    /// <summary>治疗缩放万分比（默认 10000 = 100%，如 40% 重伤减疗可乘算改为 6000）。</summary>
    public int HealMultiplierBp;
    /// <summary>设为 <c>true</c> 时取消本次治疗（禁疗）。</summary>
    public bool CancelHeal;
    /// <summary>目标治疗前当前生命值。</summary>
    public int TargetCurrentHp;
    /// <summary>目标最大生命值上限。</summary>
    public int TargetMaxHp;
    /// <summary>当前递归触发深度。</summary>
    public int TriggerDepth;
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs;
    /// <summary>业务自定义透传标签。</summary>
    public long UserTag;
}

/// <summary>
/// 治疗落地后的只读结果上下文（供过量治疗转护盾、治疗联动伤害等被动钩子消费）。
/// </summary>
public readonly struct AfterHealContext
{
    /// <summary>施疗者实体主键。</summary>
    public AoiEntityKey Healer { get; init; }
    /// <summary>受疗目标实体主键。</summary>
    public AoiEntityKey Target { get; init; }
    /// <summary>技能或治疗来源 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>有效恢复的净生命值增量。</summary>
    public int EffectiveHeal { get; init; }
    /// <summary>溢出最大生命值上限的过量治疗数值（Overheal）。</summary>
    public int Overheal { get; init; }
    /// <summary>目标治疗后的最新生命值。</summary>
    public int TargetNewHp { get; init; }
    /// <summary>当前递归触发深度。</summary>
    public int TriggerDepth { get; init; }
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
    /// <summary>业务自定义透传标签。</summary>
    public long UserTag { get; init; }
}

/// <summary>
/// 发起一次完整伤害管线事务的请求载荷。
/// </summary>
public readonly struct DamageTransaction
{
    /// <summary>攻击方实体主键。</summary>
    public required AoiEntityKey Attacker { get; init; }
    /// <summary>受击方实体主键。</summary>
    public required AoiEntityKey Target { get; init; }
    /// <summary>技能 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>初始输入伤害数值（可由 <see cref="IDamageRule"/> 算出或直接指定）。</summary>
    public int RawDamage { get; init; }
    /// <summary>是否暴击。</summary>
    public bool IsCrit { get; init; }
    /// <summary>是否闪避。</summary>
    public bool IsDodged { get; init; }
    /// <summary>是否免疫。</summary>
    public bool IsImmune { get; init; }
    /// <summary>伤害特性位掩码（默认 <see cref="DamageFlags.Direct"/>）。</summary>
    public DamageFlags Flags { get; init; } = DamageFlags.Direct;
    /// <summary>当未绑定 <see cref="ICombatEntityAccessor"/> 时使用的目标当前生命值。</summary>
    public int TargetCurrentHp { get; init; }
    /// <summary>当未绑定 <see cref="ICombatEntityAccessor"/> 时使用的目标最大生命值。</summary>
    public int TargetMaxHp { get; init; }
    /// <summary>当未绑定 <see cref="ICombatEntityAccessor"/> 时使用的目标护盾池。</summary>
    public DamageShieldBar? TargetShields { get; init; }
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
    /// <summary>业务透传标签。</summary>
    public long UserTag { get; init; }

    /// <summary>构造默认直接伤害事务。</summary>
    public DamageTransaction()
    {
    }
}

/// <summary>
/// 一次伤害管线事务的完整输出结果。
/// </summary>
public readonly struct DamageTransactionResult
{
    /// <summary>指示本次递归调用是否因超出 <see cref="CombatHookPipeline.MaxRecursionDepth"/> 被硬熔断拦截。</summary>
    public bool WasCircuitBroken { get; init; }
    /// <summary>指示本次伤害是否因免疫、闪避或钩子取消而未生效。</summary>
    public bool WasCanceledOrAvoided { get; init; }
    /// <summary>被护盾抵消的伤害数值。</summary>
    public int ShieldAbsorbed { get; init; }
    /// <summary>实际扣除的净生命值。</summary>
    public int HpLost { get; init; }
    /// <summary>目标结算后的剩余生命值。</summary>
    public int TargetRemainingHp { get; init; }
    /// <summary>是否造成击杀。</summary>
    public bool KilledTarget { get; init; }
    /// <summary>是否暴击。</summary>
    public bool IsCrit { get; init; }
}

/// <summary>
/// 发起一次治疗管线事务的请求载荷。
/// </summary>
public readonly struct HealTransaction
{
    /// <summary>施疗者实体主键。</summary>
    public required AoiEntityKey Healer { get; init; }
    /// <summary>受疗目标实体主键。</summary>
    public required AoiEntityKey Target { get; init; }
    /// <summary>技能 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>原始治疗量。</summary>
    public required int RawHeal { get; init; }
    /// <summary>当未绑定 <see cref="ICombatEntityAccessor"/> 时使用的目标当前生命值。</summary>
    public int TargetCurrentHp { get; init; }
    /// <summary>当未绑定 <see cref="ICombatEntityAccessor"/> 时使用的目标最大生命值。</summary>
    public int TargetMaxHp { get; init; }
    /// <summary>当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
    /// <summary>业务透传标签。</summary>
    public long UserTag { get; init; }
}

/// <summary>
/// 一次治疗管线事务的输出结果。
/// </summary>
public readonly struct HealTransactionResult
{
    /// <summary>指示本次递归调用是否因超出最大触发深度被硬熔断拦截。</summary>
    public bool WasCircuitBroken { get; init; }
    /// <summary>指示本次治疗是否被禁疗钩子取消或目标已死亡。</summary>
    public bool WasCanceled { get; init; }
    /// <summary>实际恢复的净生命值。</summary>
    public int EffectiveHeal { get; init; }
    /// <summary>溢出的过量治疗量。</summary>
    public int Overheal { get; init; }
    /// <summary>目标治疗后的最新生命值。</summary>
    public int TargetNewHp { get; init; }
}

/// <summary>
/// 战斗事件管线与底层实体生命值/护盾/死亡状态读写的桥接契约，确保多级嵌套吸血与反伤能实时观察并更新真实血量。
/// </summary>
public interface ICombatEntityAccessor
{
    /// <summary>读取目标实体的实时生命值、最大生命值、状态标签与可选护盾池；实体不存在时返回 <c>false</c>。</summary>
    bool TryReadCombatState(
        AoiEntityKey entity,
        out int currentHp,
        out int maxHp,
        out StateTagFlags stateTags,
        out DamageShieldBar? shields);

    /// <summary>在伤害或治疗计算完毕后、触发后置 <c>OnAfter*</c> 钩子前，将最新生命值（及击杀死亡标记）写回实体存储。</summary>
    void WriteVitalState(AoiEntityKey entity, int newHp, bool markDead);
}

/// <summary>
/// 针对 <see cref="EcsSceneInstance"/> 的零分配内置实体战斗状态读写桥接器。
/// </summary>
public sealed class EcsCombatEntityAccessor : ICombatEntityAccessor
{
    private readonly EcsSceneInstance _scene;
    private readonly ComponentPool<VitalComponent> _vitalPool;
    private readonly ComponentPool<StateTagComponent> _statePool;
    private readonly ComponentPool<CombatProfileComponent> _profilePool;

    /// <summary>绑定指定 ECS 场景实例创建状态读写桥接器。</summary>
    public EcsCombatEntityAccessor(EcsSceneInstance scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _scene = scene;
        _vitalPool = scene.World.GetPool<VitalComponent>();
        _statePool = scene.World.GetPool<StateTagComponent>();
        _profilePool = scene.World.GetPool<CombatProfileComponent>();
    }

    /// <inheritdoc />
    public bool TryReadCombatState(
        AoiEntityKey entity,
        out int currentHp,
        out int maxHp,
        out StateTagFlags stateTags,
        out DamageShieldBar? shields)
    {
        var e = _scene.ResolveEntity(entity);
        if (e.IsNull || !_vitalPool.Has(e))
        {
            currentHp = 0;
            maxHp = 0;
            stateTags = StateTagFlags.None;
            shields = null;
            return false;
        }

        ref var vital = ref _vitalPool.Get(e);
        currentHp = vital.Hp;
        maxHp = vital.MaxHp;
        stateTags = _statePool.Has(e) ? _statePool.Get(e).Combined : StateTagFlags.None;
        shields = _profilePool.Has(e) ? _profilePool.Get(e).Shields : null;
        return true;
    }

    /// <inheritdoc />
    public void WriteVitalState(AoiEntityKey entity, int newHp, bool markDead)
    {
        var e = _scene.ResolveEntity(entity);
        if (e.IsNull) return;

        if (_vitalPool.Has(e))
        {
            ref var vital = ref _vitalPool.Get(e);
            if (vital.Hp != newHp)
            {
                vital.Hp = newHp;
                vital.Dirty = true;
            }
        }

        if (markDead && _statePool.Has(e))
        {
            ref var state = ref _statePool.Get(e);
            state.BaseTags |= StateTagFlags.Dead;
        }
    }
}

/// <summary>
/// 可插拔的玩法无关战斗钩子契约（所有阶段均提供空默认实现，业务被动/词缀类只需按需重写关心的阶段）。
/// </summary>
public interface ICombatHook
{
    /// <summary>
    /// 获取钩子执行优先级（数值越大越先执行；推荐约定：<c>1000</c> 免疫/无敌 -> <c>500</c> 增减伤倍率 -> <c>100</c> 特殊护盾 -> <c>-100</c> 免死锁血兜底）。
    /// </summary>
    int Priority => 0;

    /// <summary>施法起手前钩子。</summary>
    void OnBeforeCast(CombatHookPipeline pipeline, ref BeforeCastContext ctx) { }

    /// <summary>伤害结算与护盾抵扣前钩子。</summary>
    void OnBeforeDamage(CombatHookPipeline pipeline, ref BeforeDamageContext ctx) { }

    /// <summary>伤害扣血落地后钩子（可在此安全调用 <see cref="CombatHookPipeline.ExecuteDamage"/> / <see cref="CombatHookPipeline.ExecuteHeal"/> 触发反伤与吸血）。</summary>
    void OnAfterDamage(CombatHookPipeline pipeline, in AfterDamageContext ctx) { }

    /// <summary>目标生命值首次跌至 0 时的击杀钩子。</summary>
    void OnKill(CombatHookPipeline pipeline, in KillContext ctx) { }

    /// <summary>治疗生效前钩子（如重伤减疗）。</summary>
    void OnBeforeHeal(CombatHookPipeline pipeline, ref BeforeHealContext ctx) { }

    /// <summary>治疗生效后钩子（如过量治疗转护盾）。</summary>
    void OnAfterHeal(CombatHookPipeline pipeline, in AfterHealContext ctx) { }
}

/// <summary>
/// 带优先级确定性排序与递归深度硬熔断保护的零 GC 战斗事件钩子管线（GAS-Lite Combat Event Pipeline）。
/// </summary>
/// <remarks>
/// 彻底根治复杂技能系统中两大顽疾：
/// <list type="number">
/// <item><description><b>死循环栈溢出宕服防护</b>：无论业务层写出“A 反伤触发 B 反伤再反伤 A”还是“受伤自动回血 + 治疗转化伤害”的跨事件环路，一旦嵌套触发深度超过 <see cref="MaxRecursionDepth"/>（默认 4 层），管线立即硬熔断拦截并累加 <see cref="CircuitBreakerTrips"/> 告警指标，100% 杜绝 <see cref="StackOverflowException"/>；</description></item>
/// <item><description><b>结算时序一致性</b>：采用不可变快照数组按 <see cref="ICombatHook.Priority"/> 降序遍历，全程无委托闭包分配、支持回调期内增删钩子，并在进入 <c>OnAfterDamage</c> 前先行写回实时生命值与护盾状态。</description></item>
/// </list>
/// </remarks>
public sealed class CombatHookPipeline
{
    /// <summary>默认最大允许的被动派生递归深度（不含第 0 层根动作，即最多允许连续派生 4 层）。</summary>
    public const int DefaultMaxRecursionDepth = 4;

    private ICombatHook[] _hooks = [];
    private readonly int _maxRecursionDepth;
    private readonly ICombatEntityAccessor? _entityAccessor;
    private int _currentDepth;
    private long _circuitBreakerTrips;

    /// <summary>获取允许的最大递归派生深度（根调用深度为 0，派生深度 <c>1 .. MaxRecursionDepth</c> 允许执行，超出即熔断）。</summary>
    public int MaxRecursionDepth => _maxRecursionDepth;

    /// <summary>获取当前正在执行的调用栈嵌套深度（空闲时为 0）。</summary>
    public int CurrentDepth => _currentDepth;

    /// <summary>获取当前已注册的战斗钩子数量。</summary>
    public int HookCount => _hooks.Length;

    /// <summary>获取自创建以来触发递归硬熔断拦截的累计次数（可用于监控异常被动死循环配置）。</summary>
    public long CircuitBreakerTrips => _circuitBreakerTrips;

    /// <summary>
    /// 初始化战斗事件钩子管线。
    /// </summary>
    /// <param name="maxRecursionDepth">最大允许的递归派生层数（裁剪至 1..32，默认 4）。</param>
    /// <param name="entityAccessor">可选的底层实体生命值/护盾读写桥接器（传入 <see cref="EcsCombatEntityAccessor"/> 可自动读写 ECS 组件）。</param>
    public CombatHookPipeline(
        int maxRecursionDepth = DefaultMaxRecursionDepth,
        ICombatEntityAccessor? entityAccessor = null)
    {
        _maxRecursionDepth = Math.Clamp(maxRecursionDepth, 1, 32);
        _entityAccessor = entityAccessor;
    }

    /// <summary>
    /// 注册一个战斗钩子，并按 <see cref="ICombatHook.Priority"/> 从高到低稳定排序（同优先级保持注册先后顺序）。
    /// </summary>
    public void RegisterHook(ICombatHook hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var current = _hooks;
        for (var i = 0; i < current.Length; i++)
        {
            if (ReferenceEquals(current[i], hook)) return;
        }

        var next = new ICombatHook[current.Length + 1];
        var insertAt = current.Length;
        for (var i = 0; i < current.Length; i++)
        {
            if (hook.Priority > current[i].Priority)
            {
                insertAt = i;
                break;
            }
        }

        if (insertAt > 0)
        {
            Array.Copy(current, 0, next, 0, insertAt);
        }
        next[insertAt] = hook;
        if (insertAt < current.Length)
        {
            Array.Copy(current, insertAt, next, insertAt + 1, current.Length - insertAt);
        }

        _hooks = next;
    }

    /// <summary>
    /// 注销指定的战斗钩子（写时复制替换，即使在钩子遍历回调期间调用亦安全无异常）。
    /// </summary>
    public bool UnregisterHook(ICombatHook hook)
    {
        var current = _hooks;
        var idx = -1;
        for (var i = 0; i < current.Length; i++)
        {
            if (ReferenceEquals(current[i], hook))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0) return false;
        if (current.Length == 1)
        {
            _hooks = [];
            return true;
        }

        var next = new ICombatHook[current.Length - 1];
        if (idx > 0) Array.Copy(current, 0, next, 0, idx);
        if (idx < current.Length - 1) Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
        _hooks = next;
        return true;
    }

    /// <summary>清空全部已注册钩子。</summary>
    public void ClearHooks() => _hooks = [];

    /// <summary>
    /// 执行施法前钩子链；若超出递归深度或被任一钩子标记 <see cref="BeforeCastContext.CancelCast"/> 则返回 <c>false</c>。
    /// </summary>
    public bool ExecuteBeforeCast(ref BeforeCastContext ctx)
    {
        if (_currentDepth > _maxRecursionDepth)
        {
            _circuitBreakerTrips++;
            ctx.CancelCast = true;
            return false;
        }

        if (ctx.CooldownScaleBp == 0) ctx.CooldownScaleBp = 10_000;
        if (ctx.PowerScaleBp == 0) ctx.PowerScaleBp = 10_000;
        ctx.TriggerDepth = _currentDepth;

        _currentDepth++;
        try
        {
            var hooks = _hooks;
            for (var i = 0; i < hooks.Length; i++)
            {
                hooks[i].OnBeforeCast(this, ref ctx);
                if (ctx.CancelCast) return false;
            }
            return true;
        }
        finally
        {
            _currentDepth--;
        }
    }

    /// <summary>
    /// 执行一次完整的伤害结算事务：<c>BeforeDamage</c>（含倍率修正与免死锁血） -> 自动 <see cref="DamageShieldBar"/> 护盾吸收 -> 实时生命值扣减 -> <c>AfterDamage</c> -> 致死时触发 <c>OnKill</c>。
    /// </summary>
    public DamageTransactionResult ExecuteDamage(in DamageTransaction tx)
    {
        if (_currentDepth > _maxRecursionDepth)
        {
            _circuitBreakerTrips++;
            return new DamageTransactionResult { WasCircuitBroken = true };
        }

        int curHp = tx.TargetCurrentHp;
        int maxHp = tx.TargetMaxHp;
        StateTagFlags targetTags = StateTagFlags.None;
        DamageShieldBar? shields = tx.TargetShields;

        if (_entityAccessor is not null)
        {
            if (!_entityAccessor.TryReadCombatState(tx.Target, out curHp, out maxHp, out targetTags, out var ecsShields))
            {
                return new DamageTransactionResult { WasCanceledOrAvoided = true };
            }
            shields ??= ecsShields;
        }

        if (curHp <= 0 || (targetTags & StateTagFlags.Dead) != 0)
        {
            return new DamageTransactionResult
            {
                WasCanceledOrAvoided = true,
                TargetRemainingHp = curHp,
            };
        }

        var depth = _currentDepth;
        _currentDepth++;
        try
        {
            var before = new BeforeDamageContext
            {
                Attacker = tx.Attacker,
                Target = tx.Target,
                SkillId = tx.SkillId,
                BaseDamage = Math.Max(0, tx.RawDamage),
                FlatModifier = 0,
                DamageMultiplierBp = 10_000,
                ShieldAbsorbed = 0,
                MinimumRemainingHp = 0,
                IsCrit = tx.IsCrit,
                IsDodged = tx.IsDodged,
                IsImmune = tx.IsImmune || (targetTags & (StateTagFlags.Invincible | StateTagFlags.Untargetable)) != 0,
                CancelDamage = false,
                Flags = tx.Flags,
                TargetCurrentHp = curHp,
                TargetMaxHp = maxHp,
                TargetShields = shields,
                TriggerDepth = depth,
                NowMs = tx.NowMs,
                UserTag = tx.UserTag,
            };

            // 结算语义（v1.3.2）：
            // 1. 预置的 IsImmune/IsDodged（含 Invincible/Untargetable 标签推导）不会跳过 OnBeforeDamage 钩子链，
            //    钩子仍会全部执行，以便真实伤害/破免疫/必中类钩子清除这些标记，或对闪避/免疫做出反应（如闪避后触发反击）；
            // 2. 任一钩子设置 CancelDamage 会立即终止钩子链并取消本次伤害；
            // 3. 钩子链执行完毕后，若仍为免疫或闪避，则本次伤害结算为 0（零钩子路径同样严格遵守该规则）。
            var hooks = _hooks;
            for (var i = 0; i < hooks.Length; i++)
            {
                hooks[i].OnBeforeDamage(this, ref before);
                if (before.CancelDamage)
                {
                    break;
                }
            }

            if (before.CancelDamage || before.IsImmune || before.IsDodged)
            {
                return new DamageTransactionResult
                {
                    WasCanceledOrAvoided = true,
                    TargetRemainingHp = curHp,
                    IsCrit = before.IsCrit,
                };
            }

            long scaled = ((long)before.BaseDamage + before.FlatModifier) * Math.Max(0, before.DamageMultiplierBp) / 10_000L;
            var mitigated = (int)Math.Clamp(scaled, 0, int.MaxValue);
            var remainingDmg = mitigated;
            var totalAbsorbed = Math.Max(0, before.ShieldAbsorbed);

            // 自动执行定时护盾池最早过期优先抵扣（带 BypassShield 穿盾标签的伤害除外）
            if (remainingDmg > 0 && before.TargetShields is not null && (before.Flags & DamageFlags.BypassShield) == 0)
            {
                var barAbsorbed = before.TargetShields.Absorb(remainingDmg, before.NowMs);
                remainingDmg -= barAbsorbed;
                totalAbsorbed += barAbsorbed;
            }

            // 应用免死锁血保底（MinimumRemainingHp）与实际扣血
            var floorHp = Math.Clamp(before.MinimumRemainingHp, 0, curHp);
            var maxAllowedLoss = Math.Max(0, curHp - floorHp);
            var hpLost = Math.Min(remainingDmg, maxAllowedLoss);
            var newHp = curHp - hpLost;
            var killed = curHp > 0 && newHp <= 0;

            _entityAccessor?.WriteVitalState(tx.Target, newHp, markDead: killed);

            var after = new AfterDamageContext
            {
                Attacker = tx.Attacker,
                Target = tx.Target,
                SkillId = tx.SkillId,
                MitigatedDamage = mitigated,
                ShieldAbsorbed = totalAbsorbed,
                HpLost = hpLost,
                TargetRemainingHp = newHp,
                IsCrit = before.IsCrit,
                KilledTarget = killed,
                Flags = before.Flags,
                TriggerDepth = depth,
                NowMs = tx.NowMs,
                UserTag = before.UserTag,
            };

            for (var i = 0; i < hooks.Length; i++)
            {
                hooks[i].OnAfterDamage(this, in after);
            }

            if (killed)
            {
                var killCtx = new KillContext
                {
                    Killer = tx.Attacker,
                    Victim = tx.Target,
                    KillingSkillId = tx.SkillId,
                    KillingBlowHpLost = hpLost,
                    Flags = before.Flags,
                    TriggerDepth = depth,
                    NowMs = tx.NowMs,
                    UserTag = before.UserTag,
                };

                for (var i = 0; i < hooks.Length; i++)
                {
                    hooks[i].OnKill(this, in killCtx);
                }
            }

            return new DamageTransactionResult
            {
                ShieldAbsorbed = totalAbsorbed,
                HpLost = hpLost,
                TargetRemainingHp = newHp,
                KilledTarget = killed,
                IsCrit = before.IsCrit,
            };
        }
        finally
        {
            _currentDepth--;
        }
    }

    /// <summary>
    /// 结合 <see cref="IDamageRule"/> 先计算攻防公式结果，再自动送入 <see cref="ExecuteDamage"/> 完成护盾、锁血与被动钩子结算的便捷重载。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DamageTransactionResult CalculateAndExecuteDamage(
        IDamageRule rule,
        IRandom rng,
        in DamageRequest request,
        DamageFlags flags = DamageFlags.Direct,
        int targetCurrentHp = 0,
        int targetMaxHp = 0,
        DamageShieldBar? targetShields = null,
        long userTag = 0)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(rng);

        var outcome = rule.Calculate(in request, rng);
        var tx = new DamageTransaction
        {
            Attacker = request.Attacker,
            Target = request.Target,
            SkillId = request.SkillId,
            RawDamage = outcome.FinalDamage,
            IsCrit = outcome.IsCrit,
            IsDodged = outcome.IsDodged,
            IsImmune = outcome.IsImmune,
            Flags = flags,
            TargetCurrentHp = targetCurrentHp,
            TargetMaxHp = targetMaxHp,
            TargetShields = targetShields,
            NowMs = request.NowMs,
            UserTag = userTag,
        };
        return ExecuteDamage(in tx);
    }

    /// <summary>
    /// 执行一次完整的治疗结算事务（与 <see cref="ExecuteDamage"/> 共享同一递归深度计数器，防止“受伤回血 + 治疗转伤害”交叉死循环）。
    /// </summary>
    public HealTransactionResult ExecuteHeal(in HealTransaction tx)
    {
        if (_currentDepth > _maxRecursionDepth)
        {
            _circuitBreakerTrips++;
            return new HealTransactionResult { WasCircuitBroken = true };
        }

        int curHp = tx.TargetCurrentHp;
        int maxHp = tx.TargetMaxHp;
        StateTagFlags targetTags = StateTagFlags.None;

        if (_entityAccessor is not null)
        {
            if (!_entityAccessor.TryReadCombatState(tx.Target, out curHp, out maxHp, out targetTags, out _))
            {
                return new HealTransactionResult { WasCanceled = true };
            }
        }

        if (curHp <= 0 || (targetTags & StateTagFlags.Dead) != 0)
        {
            return new HealTransactionResult
            {
                WasCanceled = true,
                TargetNewHp = curHp,
            };
        }

        var depth = _currentDepth;
        _currentDepth++;
        try
        {
            var before = new BeforeHealContext
            {
                Healer = tx.Healer,
                Target = tx.Target,
                SkillId = tx.SkillId,
                BaseHeal = Math.Max(0, tx.RawHeal),
                HealMultiplierBp = 10_000,
                CancelHeal = false,
                TargetCurrentHp = curHp,
                TargetMaxHp = Math.Max(curHp, maxHp),
                TriggerDepth = depth,
                NowMs = tx.NowMs,
                UserTag = tx.UserTag,
            };

            var hooks = _hooks;
            for (var i = 0; i < hooks.Length; i++)
            {
                hooks[i].OnBeforeHeal(this, ref before);
                if (before.CancelHeal)
                {
                    return new HealTransactionResult
                    {
                        WasCanceled = true,
                        TargetNewHp = curHp,
                    };
                }
            }

            var scaledHeal = (int)Math.Clamp((long)before.BaseHeal * Math.Max(0, before.HealMultiplierBp) / 10_000L, 0, int.MaxValue);
            var effectiveCap = Math.Max(0, before.TargetMaxHp - curHp);
            var effectiveHeal = Math.Min(scaledHeal, effectiveCap);
            var overheal = Math.Max(0, scaledHeal - effectiveHeal);
            var newHp = curHp + effectiveHeal;

            if (effectiveHeal > 0)
            {
                _entityAccessor?.WriteVitalState(tx.Target, newHp, markDead: false);
            }

            var after = new AfterHealContext
            {
                Healer = tx.Healer,
                Target = tx.Target,
                SkillId = tx.SkillId,
                EffectiveHeal = effectiveHeal,
                Overheal = overheal,
                TargetNewHp = newHp,
                TriggerDepth = depth,
                NowMs = tx.NowMs,
                UserTag = before.UserTag,
            };

            for (var i = 0; i < hooks.Length; i++)
            {
                hooks[i].OnAfterHeal(this, in after);
            }

            return new HealTransactionResult
            {
                EffectiveHeal = effectiveHeal,
                Overheal = overheal,
                TargetNewHp = newHp,
            };
        }
        finally
        {
            _currentDepth--;
        }
    }
}
