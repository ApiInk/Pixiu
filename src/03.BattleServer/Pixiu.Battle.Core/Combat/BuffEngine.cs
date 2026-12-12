using Pixiu.AOI;

namespace Pixiu.Combat.Core;

/// <summary>
/// 同 ID Buff 重复施加时的叠层与持续时间更新策略。
/// </summary>
public enum BuffStackPolicy : byte
{
    /// <summary>保持当前层数不变，仅刷新过期时间为 <c>nowMs + DurationMs</c>。</summary>
    Refresh = 0,

    /// <summary>在不超过 <see cref="BuffDefinition.MaxStacks"/> 的前提下递增层数，并同时刷新过期时间。</summary>
    StackAndRefresh = 1,

    /// <summary>在当前剩余时间基础上延长 <see cref="BuffDefinition.DurationMs"/>（上限为 <c>MaxStacks * DurationMs</c>）。</summary>
    Extend = 2,

    /// <summary>当该 Buff 已处于生效状态时，直接忽略本次重复施加。</summary>
    Ignore = 3,
}

/// <summary>
/// Buff 逻辑分类，用于驱动驱散（Dispel）、免疫及客户端展示归类。
/// </summary>
public enum BuffCategory : byte
{
    /// <summary>中性效果。</summary>
    Neutral = 0,
    /// <summary>增益效果（正面 Buff）。</summary>
    Positive = 1,
    /// <summary>减益效果（负面 Debuff）。</summary>
    Negative = 2,
    /// <summary>硬控或软控类效果（眩晕、沉默、定身等）。</summary>
    Control = 3,
    /// <summary>持续伤害效果（Damage over Time）。</summary>
    Dot = 4,
    /// <summary>持续治疗效果（Heal over Time）。</summary>
    Hot = 5,
}

/// <summary>
/// 不可变的数据驱动 Buff 配置模板，可在全部实体与场景实例间安全共享，无需拷贝。
/// </summary>
public sealed class BuffDefinition
{
    /// <summary>获取 Buff 配置唯一标识 ID。</summary>
    public required int BuffId { get; init; }
    /// <summary>获取 Buff 逻辑分类，用于分类驱散和状态判定。</summary>
    public BuffCategory Category { get; init; } = BuffCategory.Neutral;
    /// <summary>获取互斥组编号；非 0 时同组内仅保留优先级更高或相等的新 Buff。</summary>
    public int MutexGroup { get; init; }
    /// <summary>获取同互斥组内的替换优先级，数值越大优先级越高。</summary>
    public int Priority { get; init; }
    /// <summary>获取最大可叠加层数（默认为 1）。</summary>
    public int MaxStacks { get; init; } = 1;
    /// <summary>获取重复施加同 ID Buff 时的叠层策略。</summary>
    public BuffStackPolicy StackPolicy { get; init; } = BuffStackPolicy.Refresh;
    /// <summary>获取单次施加的基础持续时长（毫秒）。</summary>
    public int DurationMs { get; init; } = 5000;
    /// <summary>获取周期性跳动（DoT/HoT）的触发间隔（毫秒）；为 0 表示不触发周期回调。</summary>
    public int TickIntervalMs { get; init; }
    /// <summary>获取每次周期跳动的基础数值（正负含义由业务回调解释）。</summary>
    public int TickValue { get; init; }
    /// <summary>获取该 Buff 生效期间附加到目标实体的状态标签位掩码。</summary>
    public StateTagFlags GrantedTags { get; init; }
    /// <summary>获取该 Buff 生效期间附加的属性修饰器数组（按层数线性缩放）。</summary>
    public AttrModifier[] AttrModifiers { get; init; } = [];
}

/// <summary>
/// 运行时挂载在单个实体上的 Buff 生效实例值类型。
/// </summary>
public struct BuffInstance
{
    /// <summary>实体容器内单调递增的实例唯一编号，用于在周期回调重入时校验实例身份。</summary>
    public long InstanceId;
    /// <summary>对应的 Buff 模板 ID。</summary>
    public int BuffId;
    /// <summary>施加该 Buff 的来源实体主键。</summary>
    public AoiEntityKey Source;
    /// <summary>当前生效的叠加层数。</summary>
    public int Stacks;
    /// <summary>首次施加的仿真时间戳（毫秒）。</summary>
    public long StartMs;
    /// <summary>预计过期的仿真时间戳（毫秒）。</summary>
    public long ExpireMs;
    /// <summary>下一次触发周期跳动的仿真时间戳（毫秒）；无周期触发时为 <see cref="long.MaxValue"/>。</summary>
    public long NextTickMs;
    /// <summary>指向不可变配置模板的引用。</summary>
    public BuffDefinition Definition;
}

/// <summary>
/// Buff 周期跳动（DoT/HoT）与自然过期回调接口，用于将通用 Buff 状态机与具体伤害/治疗结算解耦。
/// </summary>
public interface IBuffTickCallback
{
    /// <summary>
    /// 当某个周期性 Buff 到达跳动时间点时触发。
    /// </summary>
    /// <param name="target">持有该 Buff 的目标实体主键。</param>
    /// <param name="buff">当前触发跳动的 Buff 实例快照。</param>
    void OnBuffTick(AoiEntityKey target, in BuffInstance buff);

    /// <summary>
    /// 当某个 Buff 到达过期时间并被容器移除后触发。
    /// </summary>
    /// <param name="target">原持有该 Buff 的目标实体主键。</param>
    /// <param name="buff">刚刚过期的 Buff 实例快照。</param>
    void OnBuffExpired(AoiEntityKey target, in BuffInstance buff);
}

/// <summary>
/// 通用的单实体 Buff / DoT / HoT / 控制状态标签状态机容器。
/// </summary>
/// <remarks>
/// 完整支持叠层与刷新策略、互斥组按优先级顶替、带重入保护的周期性跳动结算、按分类驱散，
/// 以及属性脏标记（<see cref="AttrsDirty"/>）与状态位掩码（<see cref="ActiveTags"/>）增量追踪。
/// </remarks>
public sealed class BuffContainer
{
    private readonly List<BuffInstance> _buffs = new(8);
    private long _nextInstanceId = 1;

    /// <summary>获取当前所有生效 Buff 聚合后的状态标签位掩码。</summary>
    public StateTagFlags ActiveTags { get; private set; }
    /// <summary>指示自上次调用 <see cref="ApplyModifiersTo"/> 以来，Buff 属性加成是否发生变化而需要重算。</summary>
    public bool AttrsDirty { get; private set; }
    /// <summary>获取当前生效的 Buff 实例数量。</summary>
    public int Count => _buffs.Count;
    /// <summary>获取当前生效 Buff 实例的只读视图。</summary>
    public IReadOnlyList<BuffInstance> ActiveBuffs => _buffs;

    /// <summary>
    /// 尝试向实体施加一个 Buff，依次执行同 ID 叠层策略判定、互斥组优先级顶替以及新实例插入。
    /// </summary>
    /// <param name="source">施加者实体主键。</param>
    /// <param name="def">Buff 配置模板。</param>
    /// <param name="nowMs">当前仿真时钟时间戳（毫秒）。</param>
    /// <returns>若成功施加、刷新或叠层则返回 <c>true</c>；若被忽略策略或同互斥组更高优先级 Buff 阻挡则返回 <c>false</c>。</returns>
    public bool Apply(AoiEntityKey source, BuffDefinition def, long nowMs)
    {
        // 1. 优先检查是否已存在同 BuffId 的实例（按叠层/刷新策略处理）
        for (var i = 0; i < _buffs.Count; i++)
        {
            if (_buffs[i].BuffId != def.BuffId) continue;

            var inst = _buffs[i];
            switch (def.StackPolicy)
            {
                case BuffStackPolicy.Ignore:
                    return false;

                case BuffStackPolicy.Refresh:
                    inst.Source = source;
                    inst.ExpireMs = nowMs + def.DurationMs;
                    break;

                case BuffStackPolicy.StackAndRefresh:
                    inst.Source = source;
                    if (inst.Stacks < def.MaxStacks)
                    {
                        inst.Stacks++;
                        AttrsDirty = true;
                    }
                    inst.ExpireMs = nowMs + def.DurationMs;
                    break;

                case BuffStackPolicy.Extend:
                    inst.Source = source;
                    var maxExpire = nowMs + (long)def.DurationMs * Math.Max(1, def.MaxStacks);
                    inst.ExpireMs = Math.Min(maxExpire, Math.Max(inst.ExpireMs, nowMs) + def.DurationMs);
                    break;
            }

            _buffs[i] = inst;
            return true;
        }

        // 2. 检查非零互斥组：新 Buff 优先级大于等于已有 Buff 时执行替换，否则被阻挡
        if (def.MutexGroup != 0)
        {
            for (var i = _buffs.Count - 1; i >= 0; i--)
            {
                var existing = _buffs[i];
                if (existing.Definition.MutexGroup != def.MutexGroup) continue;

                if (def.Priority < existing.Definition.Priority)
                {
                    return false; // 被同互斥组内更高优先级的已有 Buff 阻挡
                }

                if (existing.Definition.AttrModifiers.Length > 0) AttrsDirty = true;
                _buffs.RemoveAt(i);
            }
        }

        // 3. 插入新的 Buff 实例并刷新状态标签与属性脏标记
        var newInst = new BuffInstance
        {
            InstanceId = _nextInstanceId++,
            BuffId = def.BuffId,
            Source = source,
            Stacks = 1,
            StartMs = nowMs,
            ExpireMs = nowMs + def.DurationMs,
            NextTickMs = def.TickIntervalMs > 0 ? nowMs + def.TickIntervalMs : long.MaxValue,
            Definition = def,
        };

        _buffs.Add(newInst);
        RecomputeTags();
        if (def.AttrModifiers.Length > 0) AttrsDirty = true;
        return true;
    }

    /// <summary>
    /// 按模板 ID 移除所有匹配的 Buff 实例，并在移除后重新聚合状态标签与属性脏标记。
    /// </summary>
    /// <param name="buffId">要移除的 Buff 模板 ID。</param>
    /// <returns>若至少移除了一个实例则返回 <c>true</c>。</returns>
    public bool RemoveById(int buffId)
    {
        var removed = false;
        for (var i = _buffs.Count - 1; i >= 0; i--)
        {
            if (_buffs[i].BuffId == buffId)
            {
                if (_buffs[i].Definition.AttrModifiers.Length > 0) AttrsDirty = true;
                _buffs.RemoveAt(i);
                removed = true;
            }
        }

        if (removed) RecomputeTags();
        return removed;
    }

    /// <summary>
    /// 按 Buff 分类执行驱散（例如驱散负面 Debuff 或控制效果），支持限制最大驱散数量。
    /// </summary>
    /// <param name="category">目标驱散分类。</param>
    /// <param name="maxCount">本次最多驱散的 Buff 个数，默认不限。</param>
    /// <returns>实际成功驱散的 Buff 实例数量。</returns>
    public int DispelByCategory(BuffCategory category, int maxCount = int.MaxValue)
    {
        var removed = 0;
        for (var i = _buffs.Count - 1; i >= 0 && removed < maxCount; i--)
        {
            if (_buffs[i].Definition.Category == category)
            {
                if (_buffs[i].Definition.AttrModifiers.Length > 0) AttrsDirty = true;
                _buffs.RemoveAt(i);
                removed++;
            }
        }

        if (removed > 0) RecomputeTags();
        return removed;
    }

    /// <summary>
    /// 推进当前实体所有 Buff 的时间状态，按顺序触发到期的周期性跳动回调（DoT/HoT）并清理过期 Buff。
    /// </summary>
    /// <param name="owner">持有当前容器的实体主键，透传给回调接口。</param>
    /// <param name="nowMs">当前仿真时钟时间戳（毫秒）。</param>
    /// <param name="callback">可选的周期跳动与过期回调接收器。</param>
    /// <remarks>
    /// 内部包含重入安全守卫：即使 <see cref="IBuffTickCallback.OnBuffTick"/> 导致实体死亡并触发 <see cref="Clear"/> 或 <see cref="RemoveById"/>，循环也不会发生越界或错位操作。
    /// </remarks>
    public void Tick(AoiEntityKey owner, long nowMs, IBuffTickCallback? callback)
    {
        if (_buffs.Count == 0) return;

        var changed = false;
        for (var i = _buffs.Count - 1; i >= 0; i--)
        {
            if (i >= _buffs.Count) continue;
            var inst = _buffs[i];
            var instId = inst.InstanceId;

            // 先结算所有在过期时间之前（含过期时刻）应触发的周期性跳动
            if (inst.Definition.TickIntervalMs > 0)
            {
                var tickLimit = Math.Min(nowMs, inst.ExpireMs);
                // 单帧补帧预算：时钟跳变时不得在一条逻辑帧内执行数万次 DoT/HoT 回调。
                const int maxCatchUpTicks = 64;
                var catchUpBudget = maxCatchUpTicks;
                while (inst.NextTickMs <= tickLimit && catchUpBudget-- > 0)
                {
                    inst.NextTickMs += inst.Definition.TickIntervalMs;
                    _buffs[i] = inst;
                    callback?.OnBuffTick(owner, in inst);

                    // 重入安全守卫：回调可能击杀宿主并触发 Clear() 或 RemoveById() 修改当前容器
                    if (_buffs.Count == 0)
                    {
                        RecomputeTags();
                        return;
                    }

                    if (i >= _buffs.Count || _buffs[i].InstanceId != instId)
                    {
                        break;
                    }
                }

                if (inst.NextTickMs <= tickLimit && i < _buffs.Count && _buffs[i].InstanceId == instId)
                {
                    // 预算耗尽后直接对齐到当前时刻，后续帧继续推进，避免单次帧卡死。
                    inst.NextTickMs = tickLimit + inst.Definition.TickIntervalMs;
                    _buffs[i] = inst;
                }
            }

            if (i >= _buffs.Count || _buffs[i].InstanceId != instId)
            {
                continue;
            }

            if (nowMs >= inst.ExpireMs)
            {
                _buffs.RemoveAt(i);
                if (inst.Definition.AttrModifiers.Length > 0) AttrsDirty = true;
                changed = true;
                callback?.OnBuffExpired(owner, in inst);
                if (_buffs.Count == 0) break;
            }
        }

        if (changed) RecomputeTags();
    }

    /// <summary>
    /// 将当前全部生效 Buff 的属性修饰器全量重写到目标分层属性表，并清除 <see cref="AttrsDirty"/> 脏标记。
    /// </summary>
    /// <param name="attrs">目标实体的分层属性表。</param>
    public void ApplyModifiersTo(AttrTable attrs)
    {
        attrs.ClearBuffModifiers();
        for (var i = 0; i < _buffs.Count; i++)
        {
            var inst = _buffs[i];
            var mods = inst.Definition.AttrModifiers;
            for (var m = 0; m < mods.Length; m++)
            {
                attrs.AddBuffModifier(in mods[m], inst.Stacks);
            }
        }

        AttrsDirty = false;
    }

    /// <summary>
    /// 清空全部生效 Buff，重置状态标签并将属性标记为脏（常用于角色死亡或重置场景）。
    /// </summary>
    public void Clear()
    {
        _buffs.Clear();
        ActiveTags = StateTagFlags.None;
        AttrsDirty = true;
    }

    private void RecomputeTags()
    {
        var tags = StateTagFlags.None;
        for (var i = 0; i < _buffs.Count; i++)
        {
            tags |= _buffs[i].Definition.GrantedTags;
        }

        ActiveTags = tags;
    }
}
