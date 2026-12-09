using Pixiu.Protocol;

namespace Pixiu.Showcase.Arena;

/// <summary>
/// Pixiu 30 秒可视化竞技场演示协议号定义（均位于 BattleRealtime 13000..15999 号段）。
/// </summary>
public static class ArenaProtoIds
{
    /// <summary>客户端上报移动意图（高频不可靠 UDP 通道语义：最新覆盖）。</summary>
    public const ushort MoveReq = 13101;

    /// <summary>客户端释放技能（0 = Sector2D 90° 扇形斩击，1 = Obb2D 贯穿剑气光束；可靠 TCP 通道语义）。</summary>
    public const ushort SkillReq = 13102;

    /// <summary>客户端实时切换竞技场 AI 机器人数量（50 / 150 / 300 / 500）。</summary>
    public const ushort SetBotCountReq = 13103;

    /// <summary>服务端 20Hz 权威 AOI 视野快照推送（含双环 AOI 波纹、Sector2D/Obb2D 几何框与可靠命中光束）。</summary>
    public const ushort SnapshotPush = 13201;
}

/// <summary>
/// 客户端移动输入请求（由 <c>[PixiuBinary]</c> 源生成器展开纯 <c>Span&lt;byte&gt;</c> 零 GC 编解码）。
/// </summary>
[PixiuBinary]
[PixiuMessage(ArenaProtoIds.MoveReq, RoutePlane.BattleRealtime)]
public partial struct ArenaMoveReq
{
    /// <summary>归一化 X 轴移动输入（-1..1）。</summary>
    public float MoveX { get; set; }

    /// <summary>归一化 Y 轴移动输入（-1..1）。</summary>
    public float MoveY { get; set; }

    /// <summary>角色朝向弧度。</summary>
    public float Heading { get; set; }
}

/// <summary>
/// 客户端技能释放请求（支持 <c>Sector2D</c> 扇形与 <c>Obb2D</c> 定向包围盒双几何体权威判定）。
/// </summary>
[PixiuBinary]
[PixiuMessage(ArenaProtoIds.SkillReq, RoutePlane.BattleRealtime)]
public partial struct ArenaSkillReq
{
    /// <summary>技能几何类型：0 = <c>Sector2D</c> 90° 扇形斩击，1 = <c>Obb2D</c> 240×64 贯穿剑气光束。</summary>
    public byte SkillKind { get; set; }

    /// <summary>施法方向单位向量 X。</summary>
    public float DirX { get; set; }

    /// <summary>施法方向单位向量 Y。</summary>
    public float DirY { get; set; }
}

/// <summary>
/// 客户端实时调节压测 AI 机器人总数请求。
/// </summary>
[PixiuBinary]
[PixiuMessage(ArenaProtoIds.SetBotCountReq, RoutePlane.BattleRealtime)]
public partial struct ArenaSetBotCountReq
{
    /// <summary>目标 AI 机器人数量（服务端钳制在 10..600 之间）。</summary>
    public int BotCount { get; set; }
}

/// <summary>
/// AOI 视野内可见实体状态 DTO（大端紧凑二进制布局，单实体 27 字节）。
/// </summary>
[PixiuBinary]
public partial struct ArenaEntityDto
{
    /// <summary>实体唯一 ID（玩家为 RoleId，AI 机器人为 900001+）。</summary>
    public long Id { get; set; }

    /// <summary>实体类型（1 = 真人玩家，2 = AI 机器人）。</summary>
    public byte Kind { get; set; }

    /// <summary>世界坐标 X。</summary>
    public float X { get; set; }

    /// <summary>世界坐标 Y。</summary>
    public float Y { get; set; }

    /// <summary>朝向弧度。</summary>
    public float Heading { get; set; }

    /// <summary>当前生命值。</summary>
    public short Hp { get; set; }

    /// <summary>最大生命值。</summary>
    public short MaxHp { get; set; }

    /// <summary>受击闪白剩余帧数。</summary>
    public byte HitFlash { get; set; }

    /// <summary>是否刚刚跨入 AOI 内环（1 = 刚进入视野）。</summary>
    public byte NewlyEntered { get; set; }
}

/// <summary>
/// 服务端 <c>Geometry2D</c> 帧级技能判定几何框 DTO（支持 <c>Sector2D</c> 与 <c>Obb2D</c> 原貌渲染）。
/// </summary>
[PixiuBinary]
public partial struct ArenaSkillFxDto
{
    /// <summary>施法者实体 ID。</summary>
    public long CasterId { get; set; }

    /// <summary>几何类型：0 = <c>Sector2D</c>，1 = <c>Obb2D</c>。</summary>
    public byte SkillKind { get; set; }

    /// <summary>施法原点 X。</summary>
    public float X { get; set; }

    /// <summary>施法原点 Y。</summary>
    public float Y { get; set; }

    /// <summary>中心朝向弧度。</summary>
    public float Angle { get; set; }

    /// <summary>几何参数 1：<c>Sector2D</c> 为半径 <c>Radius</c>；<c>Obb2D</c> 为总长 <c>Length</c>。</summary>
    public float Param1 { get; set; }

    /// <summary>几何参数 2：<c>Sector2D</c> 为半张角 <c>HalfAngle</c>；<c>Obb2D</c> 为总宽 <c>Width</c>。</summary>
    public float Param2 { get; set; }

    /// <summary>特效已存活帧数（0..8）。</summary>
    public byte AgeTicks { get; set; }
}

/// <summary>
/// 可靠 TCP 技能精准命中连线 DTO（金/红粗实线连接施法者与被命中目标）。
/// </summary>
[PixiuBinary]
public partial struct ArenaHitBeamDto
{
    /// <summary>施法者坐标 X。</summary>
    public float FromX { get; set; }

    /// <summary>施法者坐标 Y。</summary>
    public float FromY { get; set; }

    /// <summary>命中目标坐标 X。</summary>
    public float ToX { get; set; }

    /// <summary>命中目标坐标 Y。</summary>
    public float ToY { get; set; }

    /// <summary>技能几何类型：0 = Sector2D，1 = Obb2D。</summary>
    public byte SkillKind { get; set; }

    /// <summary>存活帧数（0..8）。</summary>
    public byte AgeTicks { get; set; }
}

/// <summary>
/// <c>DualRingGridAoi</c> 真实进/出视野波纹 DTO（0 = 绿色 Enter 波纹，1 = 红色 Leave 波纹）。
/// </summary>
[PixiuBinary]
public partial struct ArenaAoiRippleDto
{
    /// <summary>触发进/出视野的坐标 X。</summary>
    public float X { get; set; }

    /// <summary>触发进/出视野的坐标 Y。</summary>
    public float Y { get; set; }

    /// <summary>事件类型：0 = Enter（跨入内环绿色波纹），1 = Leave（跨出外环红色波纹）。</summary>
    public byte Kind { get; set; }

    /// <summary>波纹已扩散帧数（0..10）。</summary>
    public byte AgeTicks { get; set; }
}

/// <summary>
/// 伤害飘字 DTO。
/// </summary>
[PixiuBinary]
public partial struct ArenaDamageFxDto
{
    /// <summary>受击坐标 X。</summary>
    public float X { get; set; }

    /// <summary>受击坐标 Y。</summary>
    public float Y { get; set; }

    /// <summary>伤害数值。</summary>
    public short Amount { get; set; }

    /// <summary>是否 OBB 暴击（1 = 暴击高亮）。</summary>
    public byte IsCrit { get; set; }

    /// <summary>飘字已存活帧数（0..14）。</summary>
    public byte AgeTicks { get; set; }
}

/// <summary>
/// 服务端 20Hz 权威 AOI 视野快照推送包（经由 <c>[PixiuBinary]</c> 零反射直接编码到 <c>Span&lt;byte&gt;</c>）。
/// </summary>
[PixiuBinary]
[PixiuMessage(ArenaProtoIds.SnapshotPush, RoutePlane.BattleRealtime)]
public partial class ArenaSnapshotPush
{
    /// <summary>权威逻辑帧号。</summary>
    public uint ServerTick { get; set; }

    /// <summary>竞技场世界宽度。</summary>
    public float WorldWidth { get; set; }

    /// <summary>竞技场世界高度。</summary>
    public float WorldHeight { get; set; }

    /// <summary>双环 AOI 内环进入半径。</summary>
    public float EnterRadius { get; set; }

    /// <summary>双环 AOI 外环滞回离开半径。</summary>
    public float LeaveRadius { get; set; }

    /// <summary>自身 X 坐标。</summary>
    public float SelfX { get; set; }

    /// <summary>自身 Y 坐标。</summary>
    public float SelfY { get; set; }

    /// <summary>自身朝向弧度。</summary>
    public float SelfHeading { get; set; }

    /// <summary>自身当前血量。</summary>
    public int SelfHp { get; set; }

    /// <summary>自身最大血量。</summary>
    public int SelfMaxHp { get; set; }

    /// <summary>自身累计击杀数。</summary>
    public int SelfKills { get; set; }

    /// <summary>全服竞技场总实体数（玩家 + 机器人）。</summary>
    public int TotalEntities { get; set; }

    /// <summary>经过 DualRingGridAoi 裁剪后的当前可见实体数。</summary>
    public int VisibleCount { get; set; }

    /// <summary>本帧触发的 AOI Enter 事件数。</summary>
    public int AoiEnterDelta { get; set; }

    /// <summary>本帧触发的 AOI Leave 事件数。</summary>
    public int AoiLeaveDelta { get; set; }

    /// <summary>战斗服 20Hz 逻辑帧平均耗时（ms）。</summary>
    public float BattleTickAvgMs { get; set; }

    /// <summary>战斗服最近窗口峰值帧耗时（ms）。</summary>
    public float BattleTickMaxMs { get; set; }

    /// <summary>累计执行的零 GC <c>Geometry2D</c> 相交判定总次数。</summary>
    public long GeoChecksTotal { get; set; }

    /// <summary>当前视野内可见实体列表。</summary>
    public List<ArenaEntityDto> VisibleEntities { get; set; } = [];

    /// <summary>视野内活跃的 Sector2D / Obb2D 技能几何特效列表。</summary>
    public List<ArenaSkillFxDto> Skills { get; set; } = [];

    /// <summary>视野内活跃的可靠 TCP 命中光束连线列表。</summary>
    public List<ArenaHitBeamDto> HitBeams { get; set; } = [];

    /// <summary>当前玩家的真实 AOI Enter / Leave 波纹列表。</summary>
    public List<ArenaAoiRippleDto> AoiRipples { get; set; } = [];

    /// <summary>视野内活跃的受击伤害飘字列表。</summary>
    public List<ArenaDamageFxDto> Damages { get; set; } = [];
}
