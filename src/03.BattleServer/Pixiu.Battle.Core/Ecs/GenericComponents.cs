using System.Buffers.Binary;
using Pixiu.AOI;
using Pixiu.Combat.Core;

namespace Pixiu.Battle.Core.Ecs;

/// <summary>
/// 通用实时战斗仿真协议号常量定义（归属 13000..15999 实时战斗平面）。
/// </summary>
public static class SimProtoIds
{
    /// <summary>客户端上报玩家移动请求协议号（13001）。</summary>
    public const ushort PlayerMoveSync = BattleProtoIds.PlayerMoveSync;               // 13001
    /// <summary>实体移动位置快照下行通知协议号（13002）。</summary>
    public const ushort EntityMoveSnapshot = BattleProtoIds.PlayerMoveBroadcast;      // 13002
    /// <summary>实体停止移动位置快照下行通知协议号（13003）。</summary>
    public const ushort EntityStopSnapshot = 13003;
    /// <summary>
    /// 服务端权威位置纠正通知协议号（13004，v1.3.2 新增）：当反外挂校验拒绝客户端上报的位移时，以 Tier-1 状态帧单独下发给移动者本人，
    /// 载荷布局与 <see cref="EntityMoveSnapshot"/> 相同（大端序 <c>[kind:1][id:8][x:4][y:4][heading:4]</c>，共 21 字节），客户端收到后应立即拉回到该坐标。
    /// </summary>
    public const ushort EntityPositionCorrectNotify = 13004;
    /// <summary>客户端请求释放技能协议号（13010）。</summary>
    public const ushort PlayerSkillCastReq = BattleProtoIds.PlayerSkillCastReq;       // 13010
    /// <summary>实体释放技能广播通知协议号（13011）。</summary>
    public const ushort EntitySkillCastNotify = BattleProtoIds.PlayerSkillCastBroadcast; // 13011
    /// <summary>实体生命值变更快照下行通知协议号（13020）。</summary>
    public const ushort EntityHpSnapshot = 13020;
    /// <summary>实体死亡关键状态事件通知协议号（13021）。</summary>
    public const ushort EntityDieNotify = 13021;
    /// <summary>实体复活关键状态事件通知协议号（13022）。</summary>
    public const ushort EntityReviveNotify = 13022;
    /// <summary>伤害飘字瞬态表现效果通知协议号（13030）。</summary>
    public const ushort DamageFloatNotify = 13030;
    /// <summary>AOI 实体进入视野通知协议号（13101）。</summary>
    public const ushort EntityEnterNotify = BattleProtoIds.AoiPlayerEnterNotify;      // 13101
    /// <summary>AOI 实体离开视野通知协议号（13102）。</summary>
    public const ushort EntityLeaveNotify = BattleProtoIds.AoiPlayerLeaveNotify;      // 13102
}

// =====================================================================
// 通用内置 ECS 核心组件定义（100% 玩法无关）
// =====================================================================

/// <summary>
/// 实体身份与阵营归属组件，关联 AOI 复合主键、配置模板 ID 与敌我阵营。
/// </summary>
public struct EntityIdentityComponent
{
    /// <summary>场景内全局无歧义的 AOI 实体主键。</summary>
    public AoiEntityKey Key;
    /// <summary>对应的配置表模板编号（如怪物或 NPC 模板 ID）。</summary>
    public int TemplateId;
    /// <summary>实体所属阵营编号，用于友好/敌对目标筛选。</summary>
    public int Faction;
}

/// <summary>
/// 二维空间变换与移动状态组件，包含位置坐标、朝向、移动速度及同步脏标记。
/// </summary>
public struct Transform2DComponent
{
    /// <summary>当前世界坐标 X。</summary>
    public float X;
    /// <summary>当前世界坐标 Y。</summary>
    public float Y;
    /// <summary>当前朝向角度（弧度或业务约定角度）。</summary>
    public float Heading;
    /// <summary>当前有效移动速度（世界单位/秒）。</summary>
    public float MoveSpeed;
    /// <summary>标记本帧位置是否发生变动而需要触发 Tier-2 位置快照同步。</summary>
    public bool Dirty;
    /// <summary>标记实体本帧是否进入停止状态，用于在同语义域覆盖前序移动帧。</summary>
    public bool Stopped;
}

/// <summary>
/// 实体基础生命与法力资源组件。
/// </summary>
public struct VitalComponent
{
    /// <summary>当前生命值。</summary>
    public int Hp;
    /// <summary>最大生命值上限。</summary>
    public int MaxHp;
    /// <summary>当前法力/能量值。</summary>
    public int Mp;
    /// <summary>最大法力/能量值上限。</summary>
    public int MaxMp;
    /// <summary>标记本帧血量或法力是否变化而需要下发 Tier-2 HP 快照。</summary>
    public bool Dirty;
}

/// <summary>
/// 实体战斗与控制状态位掩码组件，合并基础状态（如死亡）与 Buff 授予状态（如眩晕、定身、无敌）。
/// </summary>
public struct StateTagComponent
{
    /// <summary>实体自身固有的基础状态标签（例如 <see cref="StateTagFlags.Dead"/>）。</summary>
    public StateTagFlags BaseTags;
    /// <summary>由 <see cref="BuffContainer"/> 聚合授予的动态状态标签。</summary>
    public StateTagFlags BuffTags;

    /// <summary>获取基础状态与 Buff 状态按位或合并后的完整生效状态掩码。</summary>
    public readonly StateTagFlags Combined => BaseTags | BuffTags;
    /// <summary>指示实体当前是否处于死亡状态。</summary>
    public readonly bool IsDead => (Combined & StateTagFlags.Dead) != 0;
    /// <summary>指示实体当前是否允许移动（未死亡且未受眩晕、定身、冰冻控制）。</summary>
    public readonly bool CanMove => (Combined & (StateTagFlags.Dead | StateTagFlags.Stunned | StateTagFlags.Rooted | StateTagFlags.Frozen)) == 0;
    /// <summary>指示实体当前是否允许执行攻击或施法动作（未死亡且未受眩晕、冰冻控制）。</summary>
    public readonly bool CanAct => (Combined & (StateTagFlags.Dead | StateTagFlags.Stunned | StateTagFlags.Frozen)) == 0;
}

/// <summary>
/// 玩家实体与网关会话的绑定组件，用于将下行广播精准路由回玩家所在的网关节点。
/// </summary>
public struct PlayerBindingComponent
{
    /// <summary>玩家角色唯一 ID。</summary>
    public long RoleId;
    /// <summary>当前承载该玩家长连接的网关节点 ID。</summary>
    public string GatewayNodeId;
    /// <summary>最近一次处理的客户端上行请求消息序号。</summary>
    public uint LastInputMessageId;
}

/// <summary>
/// 移动意图组件，由玩家输入系统或怪物 AI 系统写入，并由移动执行系统统一消费结算。
/// </summary>
public struct MoveIntentComponent
{
    /// <summary>期望移动到的目标世界坐标 X。</summary>
    public float TargetX;
    /// <summary>期望移动到的目标世界坐标 Y。</summary>
    public float TargetY;
    /// <summary>期望朝向角度。</summary>
    public float Heading;
    /// <summary>指示本次意图是否为停止移动指令。</summary>
    public bool IsStop;
    /// <summary>指示当前是否存在待消费的移动意图。</summary>
    public bool HasIntent;
}

/// <summary>
/// 攻击与技能释放意图组件，解耦输入/AI 决策阶段与战斗冷却/距离/伤害结算阶段。
/// </summary>
public struct AttackIntentComponent
{
    /// <summary>锁定的目标实体 AOI 主键。</summary>
    public AoiEntityKey TargetKey;
    /// <summary>要释放的技能 ID。</summary>
    public int SkillId;
    /// <summary>技能基础附加威力。</summary>
    public int BasePower;
    /// <summary>技能伤害倍率（万分比基点：10000 = 100%）。</summary>
    public int SkillMultiplierBp;
    /// <summary>技能最大有效射程（世界单位）。</summary>
    public float Range;
    /// <summary>技能冷却时长（毫秒）。</summary>
    public int CooldownMs;
    /// <summary>命中后可选附加给目标的 Buff 模板 ID（0 表示不附加 Buff）。</summary>
    public int ApplyBuffId;
    /// <summary>指示当前是否存在待执行的攻击意图。</summary>
    public bool HasIntent;
}

/// <summary>
/// 实体在 AOI 系统中的注册与可见性成员元数据组件。
/// </summary>
public struct AoiMemberComponent
{
    /// <summary>该实体是否为观察者（需要接收周围实体视野同步）。</summary>
    public bool IsObserver;
    /// <summary>标记该实体当前是否已注册到场景 AOI 网格中。</summary>
    public bool IsRegistered;
    /// <summary>标记该实体当前是否处于对他人隐藏状态。</summary>
    public bool HiddenFromOthers;
}

/// <summary>
/// 托管单实体全部战斗容器对象的复合组件（仅在实体出生或对象池复用时创建一次，懒加载内部槽位数组，每帧零堆分配）。
/// </summary>
public sealed class CombatProfileComponent
{
    /// <summary>获取实体的 64 槽位分层属性表。</summary>
    public AttrTable Attrs { get; } = new();
    /// <summary>获取实体的 Buff/DoT/HoT 状态机容器。</summary>
    public BuffContainer Buffs { get; } = new();
    /// <summary>获取实体的基础单槽位技能冷却表。</summary>
    public CooldownTable Cooldowns { get; } = new();
    /// <summary>获取实体的 GAS-Lite 多充能与全局公共冷却（GCD）管理表（空状态零数组分配）。</summary>
    public ChargeCooldownTable ChargeCooldowns { get; } = new();
    /// <summary>获取实体的 GAS-Lite 施法时间轴与状态标签自动打断状态机。</summary>
    public AbilityTimelineRunner AbilityTimeline { get; } = new();
    /// <summary>获取实体的 GAS-Lite 最早过期优先定时吸收护盾池（空状态零数组分配）。</summary>
    public DamageShieldBar Shields { get; } = new();
    /// <summary>获取或设置实体的仇恨与掉落归属表（通常仅怪物/Boss 挂载）。</summary>
    public ThreatTable? Threat { get; set; }
}

/// <summary>
/// 可复用的单帧连续字节块内存池（Slab Arena），用于在广播编码期间彻底消除每帧海量的 <c>byte[]</c> 堆分配。
/// </summary>
/// <remarks>
/// 生命周期约束：单帧内通过 <see cref="Rent"/> 切分出的所有 <see cref="Memory{T}"/> 切片仅在本帧有效，
/// 必须严格等到 <see cref="SyncBroadcastSystem"/> 将本帧全部下行包刷出至传输层完成后，方可调用 <see cref="Reset"/> 归零游标。
/// </remarks>
public sealed class TickPayloadArena
{
    private readonly List<byte[]> _chunks = new(8);
    private readonly int _chunkSize;
    private int _chunkIndex;
    private int _offset;

    /// <summary>获取本帧自上次 <see cref="Reset"/> 以来累计从内存池切分出的字节总数。</summary>
    public int TotalAllocatedBytes => _chunkIndex * _chunkSize + _offset;

    /// <summary>
    /// 初始化单帧序列化载荷内存池并预分配首个连续字节块。
    /// </summary>
    /// <param name="chunkSize">单个连续字节块大小（字节，最小 4096，默认 64 KB）。</param>
    public TickPayloadArena(int chunkSize = 64 * 1024)
    {
        _chunkSize = Math.Max(4096, chunkSize);
        _chunks.Add(new byte[_chunkSize]);
    }

    /// <summary>
    /// 从当前活跃字节块中 O(1) 线性切分指定长度的连续内存切片；当前块空间不足时自动切换或扩展至下一块。
    /// </summary>
    /// <param name="length">请求的字节长度。</param>
    /// <returns>供编码器直接写入的可变内存切片。</returns>
    public Memory<byte> Rent(int length)
    {
        if (length > _chunkSize)
        {
            // 极少见的超大单帧回退路径：直接独立分配以避免破坏固定块尺寸
            return new byte[length];
        }

        if (_offset + length > _chunkSize)
        {
            _chunkIndex++;
            _offset = 0;
            if (_chunkIndex >= _chunks.Count)
            {
                _chunks.Add(new byte[_chunkSize]);
            }
        }

        var mem = _chunks[_chunkIndex].AsMemory(_offset, length);
        _offset += length;
        return mem;
    }

    /// <summary>
    /// O(1) 重置内存池写入游标至起点以供下一帧复用，已分配的底层字节块数组保持常驻以实现稳态零 GC。
    /// </summary>
    public void Reset()
    {
        _chunkIndex = 0;
        _offset = 0;
    }
}

/// <summary>
/// 零堆分配的大端序（Big-Endian）二进制同步载荷编码器，直接写入 <see cref="TickPayloadArena"/> 切片并供多观察者零拷贝共享。
/// </summary>
public static class SimPayloadCodec
{
    /// <summary>
    /// 编码实体进入视野全量状态帧（固定 37 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="key">进入视野的实体主键。</param>
    /// <param name="tr">实体当前二维空间变换状态。</param>
    /// <param name="vital">实体当前生命值状态。</param>
    /// <param name="tags">实体当前生效的状态标签位掩码。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeEntityEnter(
        TickPayloadArena arena,
        AoiEntityKey key,
        in Transform2DComponent tr,
        in VitalComponent vital,
        StateTagFlags tags)
    {
        // 大端序布局：[kind:1][id:8][x:4][y:4][heading:4][hp:4][maxHp:4][tags:8] = 37 字节
        var mem = arena.Rent(37);
        var s = mem.Span;
        s[0] = (byte)key.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], key.Id);
        BinaryPrimitives.WriteSingleBigEndian(s[9..13], tr.X);
        BinaryPrimitives.WriteSingleBigEndian(s[13..17], tr.Y);
        BinaryPrimitives.WriteSingleBigEndian(s[17..21], tr.Heading);
        BinaryPrimitives.WriteInt32BigEndian(s[21..25], vital.Hp);
        BinaryPrimitives.WriteInt32BigEndian(s[25..29], vital.MaxHp);
        BinaryPrimitives.WriteUInt64BigEndian(s[29..37], (ulong)tags);
        return mem;
    }

    /// <summary>
    /// 编码实体离开视野通知帧（固定 9 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="key">离开视野的实体主键。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeEntityLeave(TickPayloadArena arena, AoiEntityKey key)
    {
        // 大端序布局：[kind:1][id:8] = 9 字节
        var mem = arena.Rent(9);
        var s = mem.Span;
        s[0] = (byte)key.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], key.Id);
        return mem;
    }

    /// <summary>
    /// 编码实体移动或停步位置快照帧（固定 21 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="key">移动实体的主键。</param>
    /// <param name="tr">实体当前位置与朝向状态。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeMoveOrStop(
        TickPayloadArena arena,
        AoiEntityKey key,
        in Transform2DComponent tr)
    {
        // 大端序布局：[kind:1][id:8][x:4][y:4][heading:4] = 21 字节
        var mem = arena.Rent(21);
        var s = mem.Span;
        s[0] = (byte)key.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], key.Id);
        BinaryPrimitives.WriteSingleBigEndian(s[9..13], tr.X);
        BinaryPrimitives.WriteSingleBigEndian(s[13..17], tr.Y);
        BinaryPrimitives.WriteSingleBigEndian(s[17..21], tr.Heading);
        return mem;
    }

    /// <summary>
    /// 编码实体生命值变更快照帧（固定 17 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="key">血量发生变化的实体主键。</param>
    /// <param name="vital">实体当前生命值组件。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeHpSnapshot(
        TickPayloadArena arena,
        AoiEntityKey key,
        in VitalComponent vital)
    {
        // 大端序布局：[kind:1][id:8][hp:4][maxHp:4] = 17 字节
        var mem = arena.Rent(17);
        var s = mem.Span;
        s[0] = (byte)key.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], key.Id);
        BinaryPrimitives.WriteInt32BigEndian(s[9..13], vital.Hp);
        BinaryPrimitives.WriteInt32BigEndian(s[13..17], vital.MaxHp);
        return mem;
    }

    /// <summary>
    /// 编码实体死亡事件帧（固定 18 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="victim">死亡的受击实体主键。</param>
    /// <param name="killer">击杀者实体主键。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeEntityDie(
        TickPayloadArena arena,
        AoiEntityKey victim,
        AoiEntityKey killer)
    {
        // 大端序布局：[victimKind:1][victimId:8][killerKind:1][killerId:8] = 18 字节
        var mem = arena.Rent(18);
        var s = mem.Span;
        s[0] = (byte)victim.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], victim.Id);
        s[9] = (byte)killer.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[10..18], killer.Id);
        return mem;
    }

    /// <summary>
    /// 编码伤害飘字瞬态效果帧（固定 23 字节）。
    /// </summary>
    /// <param name="arena">当前帧的载荷内存池。</param>
    /// <param name="attacker">攻击方实体主键。</param>
    /// <param name="target">受击方实体主键。</param>
    /// <param name="damage">最终伤害数值。</param>
    /// <param name="flags">伤害表现位标记（如暴击、闪避、免疫）。</param>
    /// <returns>编码完成的只读载荷切片。</returns>
    public static ReadOnlyMemory<byte> EncodeDamageFloat(
        TickPayloadArena arena,
        AoiEntityKey attacker,
        AoiEntityKey target,
        int damage,
        byte flags)
    {
        // 大端序布局：[atkKind:1][atkId:8][tgtKind:1][tgtId:8][dmg:4][flags:1] = 23 字节
        var mem = arena.Rent(23);
        var s = mem.Span;
        s[0] = (byte)attacker.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[1..9], attacker.Id);
        s[9] = (byte)target.Kind;
        BinaryPrimitives.WriteInt64BigEndian(s[10..18], target.Id);
        BinaryPrimitives.WriteInt32BigEndian(s[18..22], damage);
        s[22] = flags;
        return mem;
    }
}
