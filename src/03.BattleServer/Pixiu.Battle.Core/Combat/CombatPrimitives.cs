using System.Runtime.CompilerServices;

namespace Pixiu.Combat.Core;

/// <summary>
/// 通用 64 位战斗与控制状态位掩码（玩法无关，完全兼容 NativeAOT），支持按位组合与低开销检测。
/// </summary>
[Flags]
public enum StateTagFlags : ulong
{
    /// <summary>无任何特殊状态。</summary>
    None = 0,
    /// <summary>死亡状态（免疫常规伤害与行动）。</summary>
    Dead = 1UL << 0,
    /// <summary>眩晕状态（无法移动与施法）。</summary>
    Stunned = 1UL << 1,
    /// <summary>沉默状态（无法释放技能）。</summary>
    Silenced = 1UL << 2,
    /// <summary>定身状态（无法移动，但通常可施法）。</summary>
    Rooted = 1UL << 3,
    /// <summary>无敌状态（免疫伤害）。</summary>
    Invincible = 1UL << 4,
    /// <summary>不可选中状态（无法被锁定为攻击或技能目标）。</summary>
    Untargetable = 1UL << 5,
    /// <summary>隐身状态（配合 AOI 隐藏或反隐逻辑使用）。</summary>
    Hidden = 1UL << 6,
    /// <summary>缴械状态（无法进行普通攻击）。</summary>
    Disarmed = 1UL << 7,
    /// <summary>冰冻状态。</summary>
    Frozen = 1UL << 8,
    /// <summary>业务自定义扩展状态位 1。</summary>
    Custom1 = 1UL << 32,
    /// <summary>业务自定义扩展状态位 2。</summary>
    Custom2 = 1UL << 33,
    /// <summary>业务自定义扩展状态位 3。</summary>
    Custom3 = 1UL << 34,
    /// <summary>业务自定义扩展状态位 4。</summary>
    Custom4 = 1UL << 35,
}

/// <summary>
/// 约定的通用基础属性槽位 ID（业务可自由扩展 16 及以上的槽位，或自行定义枚举映射到 0..63）。
/// </summary>
public static class GenericAttrIds
{
    /// <summary>最大生命值。</summary>
    public const int MaxHp = 0;
    /// <summary>最大法力/能量值。</summary>
    public const int MaxMp = 1;
    /// <summary>基础攻击力。</summary>
    public const int Attack = 2;
    /// <summary>基础防御力。</summary>
    public const int Defense = 3;
    /// <summary>移动速度（世界单位/秒）。</summary>
    public const int MoveSpeed = 4;
    /// <summary>暴击率（万分比基点：10000 = 100%）。</summary>
    public const int CritRateBp = 5;       // 万分比基点：10000 表示 100%
    /// <summary>暴击伤害倍率（万分比基点：15000 = 150%）。</summary>
    public const int CritDamageBp = 6;     // 万分比基点：15000 表示 150%
    /// <summary>闪避率（万分比基点）。</summary>
    public const int DodgeRateBp = 7;      // 万分比基点
    /// <summary>伤害减免比例（万分比基点）。</summary>
    public const int DamageReduceBp = 8;   // 万分比基点
    /// <summary>攻击速度加成（万分比基点）。</summary>
    public const int AttackSpeedBp = 9;    // 万分比基点
}

/// <summary>
/// 战斗仿真随机数生成器抽象，允许在生产环境的高性能随机与回放/测试环境的确定性伪随机之间无缝切换。
/// </summary>
public interface IRandom
{
    /// <summary>
    /// 生成位于半开区间 <c>[minInclusive, maxExclusive)</c> 内的随机整数。
    /// </summary>
    /// <param name="minInclusive">下界（包含）。</param>
    /// <param name="maxExclusive">上界（不包含）。</param>
    /// <returns>生成的随机整数。</returns>
    int NextInt(int minInclusive, int maxExclusive);

    /// <summary>
    /// 生成位于半开区间 <c>[0.0f, 1.0f)</c> 内的随机单精度浮点数。
    /// </summary>
    /// <returns>生成的随机浮点数。</returns>
    float NextSingle();
}

/// <summary>
/// 基于 <see cref="Random.Shared"/> 的高速线程安全随机数实现，作为生产环境默认随机源。
/// </summary>
public sealed class SharedRandom : IRandom
{
    /// <summary>全局共享单例实例。</summary>
    public static readonly SharedRandom Instance = new();

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int NextInt(int minInclusive, int maxExclusive) =>
        Random.Shared.Next(minInclusive, maxExclusive);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NextSingle() => Random.Shared.NextSingle();
}

/// <summary>
/// 确定性 XorShift64* 伪随机数生成器，用于可复现的战斗录像回放、帧同步验证及单元测试。
/// </summary>
public sealed class DeterministicRandom : IRandom
{
    private ulong _state;

    /// <summary>
    /// 使用指定种子初始化确定性随机数生成器；若传入 0 则自动替换为黄金比例非零常量种子。
    /// </summary>
    /// <param name="seed">64 位初始随机种子。</param>
    public DeterministicRandom(ulong seed)
    {
        _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    }

    /// <summary>
    /// 推进内部状态并返回下一个 64 位无符号伪随机整数。
    /// </summary>
    /// <returns>64 位无符号伪随机数。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong NextUInt64()
    {
        var x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return x * 0x2545F4914F6CDD1DUL;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int NextInt(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive) return minInclusive;
        var range = (ulong)((long)maxExclusive - (long)minInclusive);
        return minInclusive + (int)(NextUInt64() % range);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NextSingle() => (NextUInt64() >> 40) * (1.0f / (1UL << 24));
}

/// <summary>
/// 单实体零分配技能与动作冷却（Cooldown）管理表，采用紧凑结构体数组线性扫描以兼顾缓存局部性与零装箱开销。
/// </summary>
public sealed class CooldownTable
{
    private struct Entry
    {
        public int Key;
        public long ReadyAtMs;
    }

    private Entry[] _entries;
    private int _count;

    /// <summary>
    /// 初始化冷却表。
    /// </summary>
    /// <param name="initialCapacity">初始冷却槽位容量（最小为 4）。</param>
    public CooldownTable(int initialCapacity = 8)
    {
        _entries = new Entry[Math.Max(4, initialCapacity)];
    }

    /// <summary>
    /// 判断指定技能或动作键在当前时间戳是否已冷却就绪。
    /// </summary>
    /// <param name="key">技能或动作冷却键。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <returns>若从未触发或已过就绪时间则返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsReady(int key, long nowMs)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key)
            {
                return nowMs >= _entries[i].ReadyAtMs;
            }
        }

        return true;
    }

    /// <summary>
    /// 查询指定技能或动作的剩余冷却时间（毫秒）。
    /// </summary>
    /// <param name="key">技能或动作冷却键。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <returns>剩余冷却毫秒数；若已就绪则返回 0。</returns>
    public long RemainingMs(int key, long nowMs)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key)
            {
                var rem = _entries[i].ReadyAtMs - nowMs;
                return rem > 0 ? rem : 0;
            }
        }

        return 0;
    }

    /// <summary>
    /// 触发或刷新指定键的冷却倒计时。
    /// </summary>
    /// <param name="key">技能或动作冷却键。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="durationMs">冷却持续时长（毫秒）。</param>
    public void Trigger(int key, long nowMs, int durationMs)
    {
        var readyAt = nowMs + Math.Max(0, durationMs);
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key)
            {
                _entries[i].ReadyAtMs = readyAt;
                return;
            }
        }

        if (_count == _entries.Length)
        {
            Array.Resize(ref _entries, _entries.Length * 2);
        }

        _entries[_count++] = new Entry { Key = key, ReadyAtMs = readyAt };
    }

    /// <summary>
    /// 立即重置（清除）指定键的冷却记录，使其立即可用。
    /// </summary>
    /// <param name="key">待重置的冷却键。</param>
    public void Reset(int key)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key)
            {
                _entries[i] = _entries[--_count];
                return;
            }
        }
    }

    /// <summary>
    /// 清空全部冷却记录（不释放底层数组）。
    /// </summary>
    public void Clear() => _count = 0;
}

/// <summary>
/// 不可变属性修饰器定义，用于描述 Buff 或被动效果对指定属性的固定值与万分比加成。
/// </summary>
/// <param name="AttrId">目标属性槽位 ID（参见 <see cref="GenericAttrIds"/>）。</param>
/// <param name="FlatAdd">固定数值加减量。</param>
/// <param name="PercentBp">万分比缩放加减量（10000 表示 +100%）。</param>
public readonly record struct AttrModifier(int AttrId, int FlatAdd, int PercentBp);

/// <summary>
/// 分层属性聚合公式接口，允许不同游戏自定义“基础 + 装备 + Buff 固定值 + 百分比”的汇总算法。
/// </summary>
public interface IAttrAggregator
{
    /// <summary>
    /// 将四层属性分量聚合为单个最终属性值。
    /// </summary>
    /// <param name="baseValue">角色基础属性值。</param>
    /// <param name="equipFlat">装备提供的固定加成。</param>
    /// <param name="buffFlat">所有生效 Buff 叠加后的固定加成。</param>
    /// <param name="percentBp">所有生效 Buff 叠加后的万分比加成（10000 = 100%）。</param>
    /// <returns>聚合并截断至 32 位有符号整数范围内的最终属性值。</returns>
    int Aggregate(int baseValue, int equipFlat, int buffFlat, int percentBp);
}

/// <summary>
/// 默认分层属性聚合器，按 <c>(Base + EquipFlat + BuffFlat) * (10000 + PercentBp) / 10000</c> 计算最终属性。
/// </summary>
public sealed class DefaultLayeredAttrAggregator : IAttrAggregator
{
    /// <summary>全局共享单例实例。</summary>
    public static readonly DefaultLayeredAttrAggregator Instance = new();

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Aggregate(int baseValue, int equipFlat, int buffFlat, int percentBp)
    {
        long sum = (long)baseValue + equipFlat + buffFlat;
        long scaled = sum * (10_000L + percentBp) / 10_000L;
        return (int)Math.Clamp(scaled, int.MinValue, int.MaxValue);
    }
}

/// <summary>
/// 通用分层属性表，为属性 ID 0..63 提供 O(1) 定长数组快速通道（战斗热循环零哈希开销）。
/// </summary>
/// <remarks>
/// 属性分层结构：<c>基础层（Base） + 装备层（Equip） + Buff 固定加成层（BuffFlat）</c>，再按 <c>万分比层（PercentBp，10000 = 100%）</c> 进行缩放，并采用懒计算脏标记机制避免冗余重算。
/// </remarks>
public sealed class AttrTable
{
    /// <summary>定长快速属性槽位总数（支持属性 ID 0..63）。</summary>
    public const int FastSlotCount = 64;

    private readonly int[] _base = new int[FastSlotCount];
    private readonly int[] _equip = new int[FastSlotCount];
    private readonly int[] _buffFlat = new int[FastSlotCount];
    private readonly int[] _percentBp = new int[FastSlotCount];
    private readonly int[] _final = new int[FastSlotCount];
    private readonly IAttrAggregator _aggregator;
    private bool _dirty = true;

    /// <summary>
    /// 初始化分层属性表。
    /// </summary>
    /// <param name="aggregator">可选自定义属性聚合器；为 <c>null</c> 时使用 <see cref="DefaultLayeredAttrAggregator.Instance"/>。</param>
    public AttrTable(IAttrAggregator? aggregator = null)
    {
        _aggregator = aggregator ?? DefaultLayeredAttrAggregator.Instance;
    }

    /// <summary>
    /// 设置指定属性的基础层数值，并标记最终属性需要懒重算。
    /// </summary>
    /// <param name="attrId">属性槽位 ID（必须在 <c>[0, FastSlotCount)</c> 范围内）。</param>
    /// <param name="value">基础属性值。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBase(int attrId, int value)
    {
        if ((uint)attrId >= FastSlotCount) throw new ArgumentOutOfRangeException(nameof(attrId));
        _base[attrId] = value;
        _dirty = true;
    }

    /// <summary>
    /// 设置指定属性的装备层固定加成，并标记最终属性需要懒重算。
    /// </summary>
    /// <param name="attrId">属性槽位 ID（必须在 <c>[0, FastSlotCount)</c> 范围内）。</param>
    /// <param name="value">装备加成值。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetEquip(int attrId, int value)
    {
        if ((uint)attrId >= FastSlotCount) throw new ArgumentOutOfRangeException(nameof(attrId));
        _equip[attrId] = value;
        _dirty = true;
    }

    /// <summary>
    /// 清空全部 Buff 固定加成与万分比加成，并标记最终属性需要懒重算。
    /// </summary>
    public void ClearBuffModifiers()
    {
        Array.Clear(_buffFlat);
        Array.Clear(_percentBp);
        _dirty = true;
    }

    /// <summary>
    /// 向属性表叠加一条 Buff 属性修饰器（自动按当前叠层数相乘）。
    /// </summary>
    /// <param name="mod">属性修饰器。</param>
    /// <param name="stacks">当前 Buff 层数（默认为 1）。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddBuffModifier(in AttrModifier mod, int stacks = 1)
    {
        if ((uint)mod.AttrId >= FastSlotCount) return;
        _buffFlat[mod.AttrId] += mod.FlatAdd * stacks;
        _percentBp[mod.AttrId] += mod.PercentBp * stacks;
        _dirty = true;
    }

    /// <summary>
    /// 获取指定属性的最终聚合值；若属性表处于脏状态则先自动执行一次全槽位重算。
    /// </summary>
    /// <param name="attrId">属性槽位 ID。</param>
    /// <returns>聚合后的最终属性值；若槽位越界则返回 0。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetFinal(int attrId)
    {
        if ((uint)attrId >= FastSlotCount) return 0;
        if (_dirty) Recalculate();
        return _final[attrId];
    }

    /// <summary>
    /// 立即重算全部 64 个属性槽位的最终聚合值并清除脏标记。
    /// </summary>
    public void Recalculate()
    {
        for (var i = 0; i < FastSlotCount; i++)
        {
            _final[i] = _aggregator.Aggregate(_base[i], _equip[i], _buffFlat[i], _percentBp[i]);
        }

        _dirty = false;
    }
}
