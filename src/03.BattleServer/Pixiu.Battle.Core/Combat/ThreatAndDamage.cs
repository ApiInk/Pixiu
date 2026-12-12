using Pixiu.AOI;

namespace Pixiu.Combat.Core;

/// <summary>
/// 通用 MMO 仇恨与归属管理表。
/// </summary>
/// <remarks>
/// 核心能力包括：
/// <list type="bullet">
/// <item><description>按攻击者累计记录仇恨值与最近交互时间戳；</description></item>
/// <item><description>首刀掉落归属追踪，并在归属者超时脱战或失效（死亡/离开场景）时自动转移给最高仇恨有效攻击者；</description></item>
/// <item><description>滞回 OT（Over-Threat）目标切换策略：挑战者仇恨必须严格超过 <c>当前目标仇恨 * switchHysteresisRatio</c> 才会触发转火，防止 Boss 在两名坦克之间高频乒乓切换。</description></item>
/// </list>
/// </remarks>
public sealed class ThreatTable
{
    private struct ThreatEntry
    {
        public AoiEntityKey Attacker;
        public long ThreatValue;
        public long LastTouchMs;
    }

    private readonly List<ThreatEntry> _entries = new(8);

    /// <summary>获取当前记录的首刀（或接管后）掉落归属实体主键。</summary>
    public AoiEntityKey FirstHitOwner { get; private set; }
    /// <summary>获取当前归属者最近一次产生有效仇恨的时间戳（毫秒）。</summary>
    public long FirstHitLastTouchMs { get; private set; }
    /// <summary>获取仇恨表内当前记录的攻击者条目数量。</summary>
    public int EntryCount => _entries.Count;

    /// <summary>
    /// 为指定攻击者累加仇恨值，并在尚无归属者时记录首刀归属。
    /// </summary>
    /// <param name="attacker">产生仇恨的攻击者实体主键。</param>
    /// <param name="amount">新增仇恨值（小于等于 0 时自动忽略）。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    public void AddThreat(AoiEntityKey attacker, long amount, long nowMs)
    {
        if (amount <= 0) return;

        if (FirstHitOwner.Kind == EntityKind.Unknown)
        {
            FirstHitOwner = attacker;
            FirstHitLastTouchMs = nowMs;
        }
        else if (FirstHitOwner == attacker)
        {
            FirstHitLastTouchMs = nowMs;
        }

        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Attacker == attacker)
            {
                var e = _entries[i];
                e.ThreatValue += amount;
                e.LastTouchMs = nowMs;
                _entries[i] = e;
                return;
            }
        }

        _entries.Add(new ThreatEntry
        {
            Attacker = attacker,
            ThreatValue = amount,
            LastTouchMs = nowMs,
        });
    }

    /// <summary>
    /// 将指定攻击者从仇恨表中移除；若其恰好为当前归属者，同时清空归属记录。
    /// </summary>
    /// <param name="attacker">要移除的攻击者实体主键。</param>
    public void RemoveAttacker(AoiEntityKey attacker)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Attacker == attacker)
            {
                _entries.RemoveAt(i);
            }
        }

        if (FirstHitOwner == attacker)
        {
            FirstHitOwner = default;
            FirstHitLastTouchMs = 0;
        }
    }

    /// <summary>
    /// 校验并解析最终掉落归属者；若当前首刀归属者已超时未交互或已失效（死亡/离开场景），则自动将归属转移给仇恨最高的有效攻击者。
    /// </summary>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="ownerTimeoutMs">归属者最大无交互保持时长（毫秒）。</param>
    /// <param name="isValid">用于校验攻击者实体当前是否仍在场且存活有效的谓词委托。</param>
    /// <returns>最终生效的掉落归属实体主键；若无任何有效攻击者则返回默认值。</returns>
    public AoiEntityKey ResolveLootOwner(long nowMs, long ownerTimeoutMs, Func<AoiEntityKey, bool> isValid)
    {
        if (FirstHitOwner.Kind != EntityKind.Unknown &&
            nowMs - FirstHitLastTouchMs <= ownerTimeoutMs &&
            isValid(FirstHitOwner))
        {
            return FirstHitOwner;
        }

        // 原归属者失效或超时，自动转移给仇恨最高的有效攻击者
        var best = default(AoiEntityKey);
        long bestThreat = -1;
        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.ThreatValue > bestThreat && isValid(e.Attacker))
            {
                bestThreat = e.ThreatValue;
                best = e.Attacker;
            }
        }

        FirstHitOwner = best;
        FirstHitLastTouchMs = best.Kind != EntityKind.Unknown ? nowMs : 0;
        return best;
    }

    /// <summary>
    /// 基于滞回倍率评估并返回当前应当锁定的活跃仇恨目标，同时顺带清理表中已失效的攻击者条目。
    /// </summary>
    /// <param name="currentTarget">怪物当前正在锁定的目标实体主键。</param>
    /// <param name="switchHysteresisRatio">转火滞回倍率（例如 <c>1.2f</c> 表示挑战者仇恨必须大于当前目标的 120% 才能拉走仇恨）。</param>
    /// <param name="isTargetValid">用于校验候选目标是否仍在场且可攻击的谓词委托。</param>
    /// <returns>评估后的最优仇恨目标实体主键；若仇恨表已空则返回默认值。</returns>
    public AoiEntityKey EvaluateTarget(
        AoiEntityKey currentTarget,
        float switchHysteresisRatio,
        Func<AoiEntityKey, bool> isTargetValid)
    {
        long currentThreat = -1;
        var currentValid = false;

        var topKey = default(AoiEntityKey);
        long topThreat = -1;

        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (!isTargetValid(e.Attacker))
            {
                _entries.RemoveAt(i);
                continue;
            }

            if (e.Attacker == currentTarget)
            {
                currentValid = true;
                currentThreat = e.ThreatValue;
            }

            if (e.ThreatValue > topThreat)
            {
                topThreat = e.ThreatValue;
                topKey = e.Attacker;
            }
        }

        if (!currentValid)
        {
            return topKey;
        }

        // 用 double 承载大仇恨值与倍率乘积，避免 long→float 丢失低位导致滞回阈值偏移。
        var threshold = (long)Math.Ceiling(currentThreat * (double)MathF.Max(1.0f, switchHysteresisRatio));
        return topThreat > threshold ? topKey : currentTarget;
    }

    /// <summary>
    /// 清空全部仇恨条目与首刀归属记录（通常在怪物脱战回血或死亡重置时调用）。
    /// </summary>
    public void Clear()
    {
        _entries.Clear();
        FirstHitOwner = default;
        FirstHitLastTouchMs = 0;
    }
}

/// <summary>
/// 传递给 <see cref="IDamageRule"/> 的一次伤害结算请求上下文。
/// </summary>
public readonly struct DamageRequest
{
    /// <summary>获取攻击方实体主键。</summary>
    public AoiEntityKey Attacker { get; init; }
    /// <summary>获取受击方实体主键。</summary>
    public AoiEntityKey Target { get; init; }
    /// <summary>获取触发本次伤害的技能 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>获取技能附加基础威力值。</summary>
    public int BasePower { get; init; }
    /// <summary>获取技能伤害倍率（万分比基点：10000 = 100%）。</summary>
    public int SkillMultiplierBp { get; init; }
    /// <summary>获取攻击方的分层属性表引用。</summary>
    public AttrTable AttackerAttrs { get; init; }
    /// <summary>获取受击方的分层属性表引用。</summary>
    public AttrTable TargetAttrs { get; init; }
    /// <summary>获取受击方当前生效的状态标签位掩码（用于判定无敌/死亡/不可选中）。</summary>
    public StateTagFlags TargetTags { get; init; }
    /// <summary>指示本次攻击是否允许触发暴击判定。</summary>
    public bool CanCrit { get; init; }
    /// <summary>获取当前仿真时间戳（毫秒）。</summary>
    public long NowMs { get; init; }
}

/// <summary>
/// 单次伤害公式结算的输出结果。
/// </summary>
public readonly struct DamageOutcome
{
    /// <summary>获取最终生效的扣血数值（闪避或免疫时为 0）。</summary>
    public int FinalDamage { get; init; }
    /// <summary>指示本次命中是否触发暴击。</summary>
    public bool IsCrit { get; init; }
    /// <summary>指示本次攻击是否被目标闪避。</summary>
    public bool IsDodged { get; init; }
    /// <summary>指示目标是否因死亡、无敌或不可选中而免疫本次伤害。</summary>
    public bool IsImmune { get; init; }
}

/// <summary>
/// 可插拔的业务伤害公式契约接口。
/// </summary>
/// <remarks>
/// 不同品类游戏（MMO、ARPG、SLG、MOBA 等）只需替换实现该接口的规则类，无需修改底层战斗仿真引擎。
/// </remarks>
public interface IDamageRule
{
    /// <summary>
    /// 根据攻防双方属性、状态标签与随机源计算最终伤害结果。
    /// </summary>
    /// <param name="req">只读伤害结算请求上下文。</param>
    /// <param name="rng">本次计算使用的随机数生成器。</param>
    /// <returns>包含最终伤害值及暴击/闪避/免疫标记的结算结果。</returns>
    DamageOutcome Calculate(in DamageRequest req, IRandom rng);
}

/// <summary>
/// 通用线性 RPG 伤害规则默认参考实现（零玩法硬编码），依次执行免疫校验、闪避判定、线性攻防折算、暴击倍率、减伤及 ±5% 随机浮动。
/// </summary>
public sealed class DefaultLinearDamageRule : IDamageRule
{
    /// <summary>全局共享单例实例。</summary>
    public static readonly DefaultLinearDamageRule Instance = new();

    /// <inheritdoc />
    public DamageOutcome Calculate(in DamageRequest req, IRandom rng)
    {
        if ((req.TargetTags & (StateTagFlags.Dead | StateTagFlags.Invincible | StateTagFlags.Untargetable)) != 0)
        {
            return new DamageOutcome { IsImmune = true };
        }

        var dodgeBp = Math.Clamp(req.TargetAttrs.GetFinal(GenericAttrIds.DodgeRateBp), 0, 8000);
        if (dodgeBp > 0 && rng.NextInt(0, 10_000) < dodgeBp)
        {
            return new DamageOutcome { IsDodged = true };
        }

        var atk = req.AttackerAttrs.GetFinal(GenericAttrIds.Attack);
        var def = req.TargetAttrs.GetFinal(GenericAttrIds.Defense);
        var multBp = req.SkillMultiplierBp > 0 ? req.SkillMultiplierBp : 10_000;

        long raw = ((long)atk + req.BasePower) * multBp / 10_000L - def;
        if (raw < 1) raw = 1;

        var isCrit = false;
        if (req.CanCrit)
        {
            var critBp = Math.Clamp(req.AttackerAttrs.GetFinal(GenericAttrIds.CritRateBp), 0, 10_000);
            if (critBp > 0 && rng.NextInt(0, 10_000) < critBp)
            {
                isCrit = true;
                var critDmgBp = Math.Max(10_000, req.AttackerAttrs.GetFinal(GenericAttrIds.CritDamageBp));
                raw = raw * critDmgBp / 10_000L;
            }
        }

        var reduceBp = Math.Clamp(req.TargetAttrs.GetFinal(GenericAttrIds.DamageReduceBp), 0, 9000);
        if (reduceBp > 0)
        {
            raw = raw * (10_000L - reduceBp) / 10_000L;
        }

        // 施加 ±5% 的轻微伤害浮动以增强战斗数值表现感
        var varianceBp = rng.NextInt(9500, 10501);
        raw = Math.Max(1, raw * varianceBp / 10_000L);

        return new DamageOutcome
        {
            FinalDamage = (int)Math.Min(raw, int.MaxValue),
            IsCrit = isCrit,
        };
    }
}

/// <summary>
/// 战斗仿真向外围异步集群（如 Orleans/数据库/掉落服务）发出的结算事件类型枚举。
/// </summary>
public enum BattleEventKind : byte
{
    /// <summary>怪物或非玩家实体被击杀。</summary>
    EntityKilled = 1,
    /// <summary>玩家角色死亡。</summary>
    PlayerDied = 2,
    /// <summary>触发掉落物生成。</summary>
    DropGenerated = 3,
    /// <summary>场景状态检查点快照事件。</summary>
    SceneCheckpoint = 4,
    /// <summary>业务自定义扩展结算事件。</summary>
    Custom = 255,
}

/// <summary>
/// 战斗外发结算事件载荷，用于通过 Outbox 模式将高频战斗帧与外围异步持久化/经济系统彻底解耦。
/// </summary>
public readonly struct BattleSettlementEvent
{
    /// <summary>获取全局或场景内唯一的事件序号（用于消费端幂等去重）。</summary>
    public long EventId { get; init; }
    /// <summary>获取结算事件类型。</summary>
    public BattleEventKind Kind { get; init; }
    /// <summary>获取产生该事件的场景实例 ID。</summary>
    public long SceneId { get; init; }
    /// <summary>获取事件发生时的仿真时间戳（毫秒）。</summary>
    public long TimestampMs { get; init; }
    /// <summary>获取事件发起方（例如击杀者或归属者）实体主键。</summary>
    public AoiEntityKey Actor { get; init; }
    /// <summary>获取事件目标方（例如被击杀实体）实体主键。</summary>
    public AoiEntityKey Target { get; init; }
    /// <summary>获取业务扩展整型参数 1（例如配置模板 ID 或经验值）。</summary>
    public long Param1 { get; init; }
    /// <summary>获取业务扩展整型参数 2（例如掉落包 ID 或附加数量）。</summary>
    public long Param2 { get; init; }
}

/// <summary>
/// 战斗结算事件 Outbox 接收器抽象，用于将实时战斗模拟线程与异步外围集群结算（Orleans / DB / 掉落服）解耦。
/// </summary>
public interface IBattleEventSink
{
    /// <summary>
    /// 写入一条待异步处理的战斗结算事件。
    /// </summary>
    /// <param name="evt">只读战斗结算事件结构体。</param>
    void Emit(in BattleSettlementEvent evt);
}

/// <summary>
/// 轻量级内存环形缓冲区结算事件接收器，适用于性能基准测试、单元测试及本地 Outbox 批处理排空。
/// </summary>
public sealed class RingBufferBattleEventSink : IBattleEventSink
{
    private readonly BattleSettlementEvent[] _ring;
    private readonly Action<long>? _onOverflow;
    private long _totalEmitted;
    private long _overwrittenCount;
    private long _lastOverflowNotifyTicks;
    private long _overflowNotifications;
    private long _overflowCallbackFaults;

    /// <summary>溢出告警回调按时间节流的最小间隔（毫秒）；在此间隔内仅当累计覆盖数到达 2 的幂次时才会额外回调。</summary>
    public const int OverflowNotifyIntervalMs = 1000;

    /// <summary>获取自初始化以来累计接收到的事件总数。</summary>
    public long TotalEmitted => Volatile.Read(ref _totalEmitted);

    /// <summary>获取因环形容量满而覆盖最旧槽位的事件累计条数（非零表示内存缓冲已发生覆盖丢弃，生产环境应接入 <c>IWalOutbox</c>）。</summary>
    public long OverwrittenCount => Volatile.Read(ref _overwrittenCount);

    /// <summary>获取实际触发溢出告警回调的累计次数（经节流后，远小于 <see cref="OverwrittenCount"/>）。</summary>
    public long OverflowNotifications => Volatile.Read(ref _overflowNotifications);

    /// <summary>获取溢出告警回调自身抛出并被隔离吞掉的异常累计次数。</summary>
    public long OverflowCallbackFaults => Volatile.Read(ref _overflowCallbackFaults);

    /// <summary>
    /// 初始化内存环形事件接收器（仅用于基准/开发/本地排空；生产资产结算请接入 <c>IWalOutbox</c> + <c>WalOutboxRelay</c>）。
    /// </summary>
    /// <param name="capacity">环形缓冲区容量（最小为 16），超出容量后新事件会覆盖最旧槽位。</param>
    /// <param name="onOverflow">
    /// 可选的覆盖告警回调，参数为累计已覆盖条数。回调经过节流：首次溢出、累计覆盖数到达 2 的幂次（1、2、4、8…）时，
    /// 或距上次回调已超过 <see cref="OverflowNotifyIntervalMs"/> 毫秒时才会触发；回调抛出的异常会被隔离并计入 <see cref="OverflowCallbackFaults"/>，
    /// 绝不会从 <see cref="Emit"/> 向外传播。<see cref="OverwrittenCount"/> 始终精确计数。
    /// </param>
    public RingBufferBattleEventSink(int capacity = 4096, Action<long>? onOverflow = null)
    {
        _ring = new BattleSettlementEvent[Math.Max(16, capacity)];
        _onOverflow = onOverflow;
    }

    /// <inheritdoc />
    public void Emit(in BattleSettlementEvent evt)
    {
        var idx = Interlocked.Increment(ref _totalEmitted) - 1;
        _ring[idx % _ring.Length] = evt;
        if (idx >= _ring.Length)
        {
            var overwritten = Interlocked.Increment(ref _overwrittenCount);
            if (_onOverflow is not null)
            {
                MaybeNotifyOverflow(overwritten);
            }
        }
    }

    private void MaybeNotifyOverflow(long overwritten)
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastOverflowNotifyTicks);
        var isPowerOfTwo = (overwritten & (overwritten - 1)) == 0;
        var intervalElapsed = now - last >= OverflowNotifyIntervalMs;
        if (!isPowerOfTwo && !intervalElapsed)
        {
            return;
        }

        // 时间窗口触发时使用 CAS 抢占，避免多线程并发 Emit 在同一窗口内重复回调
        if (!isPowerOfTwo && Interlocked.CompareExchange(ref _lastOverflowNotifyTicks, now, last) != last)
        {
            return;
        }

        if (isPowerOfTwo)
        {
            Volatile.Write(ref _lastOverflowNotifyTicks, now);
        }

        Interlocked.Increment(ref _overflowNotifications);
        try
        {
            _onOverflow!.Invoke(overwritten);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 告警回调属于旁路观测逻辑，其异常绝不允许中断战斗结算事件写入
            Interlocked.Increment(ref _overflowCallbackFaults);
        }
    }

    /// <summary>
    /// 截取最近写入的若干条结算事件快照（按写入先后顺序返回）。
    /// </summary>
    /// <param name="maxCount">最多返回的近期事件条数。</param>
    /// <returns>包含最近事件的新列表。</returns>
    public List<BattleSettlementEvent> SnapshotRecent(int maxCount = 64)
    {
        var total = Volatile.Read(ref _totalEmitted);
        var count = (int)Math.Min(Math.Min(total, _ring.Length), maxCount);
        var result = new List<BattleSettlementEvent>(count);
        var start = total - count;
        for (var i = 0; i < count; i++)
        {
            result.Add(_ring[(start + i) % _ring.Length]);
        }

        return result;
    }
}
