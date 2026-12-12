using System.Buffers.Binary;

namespace Pixiu.Battle.Core;

/// <summary>
/// 内置控制 RPC <see cref="BattleProtoIds.RpcGetSceneStats"/> 返回的单场景运行统计快照。
/// </summary>
/// <param name="SceneId">场景实例 ID。</param>
/// <param name="PlayerCount">当前在线玩家数。</param>
/// <param name="TickCount">累计执行的逻辑帧总数。</param>
/// <param name="TotalInputsProcessed">累计处理的上行输入指令数。</param>
/// <param name="TotalBroadcastFrames">累计下发至网关的聚合广播帧数。</param>
/// <param name="TotalBroadcastRecipients">累计广播触达的接收人次数。</param>
/// <param name="LastTickMs">最近一帧耗时（毫秒）。</param>
/// <param name="MaxTickMs">历史峰值单帧耗时（毫秒）。</param>
/// <param name="UnhandledTickExceptions">逻辑帧内被隔离的异常累计次数（经典 <see cref="SceneInstance"/> 恒为 0）。</param>
public readonly record struct BattleSceneStats(
    long SceneId,
    int PlayerCount,
    long TickCount,
    long TotalInputsProcessed,
    long TotalBroadcastFrames,
    long TotalBroadcastRecipients,
    double LastTickMs,
    double MaxTickMs,
    long UnhandledTickExceptions);

/// <summary>
/// 内置控制 RPC <see cref="BattleProtoIds.RpcGetSceneStats"/> 在 <c>sceneId == 0</c> 时返回的战斗节点汇总统计快照。
/// </summary>
/// <param name="SceneCount">当前托管的活跃场景数量。</param>
/// <param name="TotalPlayers">全部场景在线玩家总数。</param>
/// <param name="IsDraining">节点是否处于排空（Draining）状态。</param>
/// <param name="TotalTicks">全部场景累计逻辑帧数之和。</param>
/// <param name="TotalBroadcastFrames">全部场景累计聚合广播帧数之和。</param>
/// <param name="MaxLastTickMs">全部场景中最近一帧耗时的最大值（毫秒）。</param>
/// <param name="TotalUnhandledTickExceptions">全部 ECS 场景逻辑帧内被隔离的异常累计次数之和。</param>
public readonly record struct BattleNodeStatsSummary(
    int SceneCount,
    int TotalPlayers,
    bool IsDraining,
    long TotalTicks,
    long TotalBroadcastFrames,
    double MaxLastTickMs,
    long TotalUnhandledTickExceptions);

/// <summary>
/// <see cref="BattleProtoIds.RpcGetSceneStats"/> 应答载荷的紧凑大端序（Big-Endian）二进制编解码器（零反射，NativeAOT 安全）。
/// </summary>
/// <remarks>
/// 请求：内部 RPC 请求帧的 <c>SceneId</c> 指定目标场景；<c>SceneId == 0</c> 表示查询节点汇总，请求载荷忽略。<br/>
/// 应答：<c>flags = 1</c> 表示成功；目标场景不存在时 <c>flags = 0</c> 且载荷为空。所有多字节字段均为大端序：
/// <list type="bullet">
/// <item><description>
/// 单场景（<c>kind = 1</c>，共 <see cref="ScenePayloadLength"/> = 70 字节）：
/// <c>[version:1=1][kind:1=1][sceneId:i64][playerCount:i32][tickCount:i64][totalInputs:i64][broadcastFrames:i64][broadcastRecipients:i64][lastTickMs:f64][maxTickMs:f64][unhandledTickExceptions:i64]</c>。
/// </description></item>
/// <item><description>
/// 节点汇总（<c>kind = 2</c>，共 <see cref="NodePayloadLength"/> = 43 字节）：
/// <c>[version:1=1][kind:1=2][sceneCount:i32][totalPlayers:i32][isDraining:u8][totalTicks:i64][totalBroadcastFrames:i64][maxLastTickMs:f64][totalUnhandledTickExceptions:i64]</c>。
/// </description></item>
/// </list>
/// 解码端应先校验 <c>version</c> 与 <c>kind</c>，并允许未来版本在尾部追加字段（长度大于等于固定长度即可解码）。
/// </remarks>
public static class BattleSceneStatsCodec
{
    /// <summary>当前载荷格式版本号。</summary>
    public const byte Version = 1;
    /// <summary>单场景统计载荷类型标识。</summary>
    public const byte KindScene = 1;
    /// <summary>节点汇总统计载荷类型标识。</summary>
    public const byte KindNode = 2;
    /// <summary>单场景统计载荷固定长度（字节）。</summary>
    public const int ScenePayloadLength = 70;
    /// <summary>节点汇总统计载荷固定长度（字节）。</summary>
    public const int NodePayloadLength = 43;

    /// <summary>
    /// 将单场景统计快照编码为大端序二进制载荷。
    /// </summary>
    /// <param name="stats">单场景统计快照。</param>
    /// <returns>长度为 <see cref="ScenePayloadLength"/> 的新字节数组。</returns>
    public static byte[] EncodeScene(in BattleSceneStats stats)
    {
        var buf = new byte[ScenePayloadLength];
        var s = buf.AsSpan();
        s[0] = Version;
        s[1] = KindScene;
        BinaryPrimitives.WriteInt64BigEndian(s[2..10], stats.SceneId);
        BinaryPrimitives.WriteInt32BigEndian(s[10..14], stats.PlayerCount);
        BinaryPrimitives.WriteInt64BigEndian(s[14..22], stats.TickCount);
        BinaryPrimitives.WriteInt64BigEndian(s[22..30], stats.TotalInputsProcessed);
        BinaryPrimitives.WriteInt64BigEndian(s[30..38], stats.TotalBroadcastFrames);
        BinaryPrimitives.WriteInt64BigEndian(s[38..46], stats.TotalBroadcastRecipients);
        BinaryPrimitives.WriteDoubleBigEndian(s[46..54], stats.LastTickMs);
        BinaryPrimitives.WriteDoubleBigEndian(s[54..62], stats.MaxTickMs);
        BinaryPrimitives.WriteInt64BigEndian(s[62..70], stats.UnhandledTickExceptions);
        return buf;
    }

    /// <summary>
    /// 将节点汇总统计快照编码为大端序二进制载荷。
    /// </summary>
    /// <param name="summary">节点汇总统计快照。</param>
    /// <returns>长度为 <see cref="NodePayloadLength"/> 的新字节数组。</returns>
    public static byte[] EncodeNode(in BattleNodeStatsSummary summary)
    {
        var buf = new byte[NodePayloadLength];
        var s = buf.AsSpan();
        s[0] = Version;
        s[1] = KindNode;
        BinaryPrimitives.WriteInt32BigEndian(s[2..6], summary.SceneCount);
        BinaryPrimitives.WriteInt32BigEndian(s[6..10], summary.TotalPlayers);
        s[10] = summary.IsDraining ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(s[11..19], summary.TotalTicks);
        BinaryPrimitives.WriteInt64BigEndian(s[19..27], summary.TotalBroadcastFrames);
        BinaryPrimitives.WriteDoubleBigEndian(s[27..35], summary.MaxLastTickMs);
        BinaryPrimitives.WriteInt64BigEndian(s[35..43], summary.TotalUnhandledTickExceptions);
        return buf;
    }

    /// <summary>
    /// 尝试将应答载荷解码为单场景统计快照。
    /// </summary>
    /// <param name="payload">应答载荷。</param>
    /// <param name="stats">解码成功时输出统计快照。</param>
    /// <returns>版本、类型与长度均合法时返回 <c>true</c>。</returns>
    public static bool TryDecodeScene(ReadOnlySpan<byte> payload, out BattleSceneStats stats)
    {
        stats = default;
        if (payload.Length < ScenePayloadLength || payload[0] != Version || payload[1] != KindScene)
        {
            return false;
        }

        stats = new BattleSceneStats(
            BinaryPrimitives.ReadInt64BigEndian(payload[2..10]),
            BinaryPrimitives.ReadInt32BigEndian(payload[10..14]),
            BinaryPrimitives.ReadInt64BigEndian(payload[14..22]),
            BinaryPrimitives.ReadInt64BigEndian(payload[22..30]),
            BinaryPrimitives.ReadInt64BigEndian(payload[30..38]),
            BinaryPrimitives.ReadInt64BigEndian(payload[38..46]),
            BinaryPrimitives.ReadDoubleBigEndian(payload[46..54]),
            BinaryPrimitives.ReadDoubleBigEndian(payload[54..62]),
            BinaryPrimitives.ReadInt64BigEndian(payload[62..70]));
        return true;
    }

    /// <summary>
    /// 尝试将应答载荷解码为节点汇总统计快照。
    /// </summary>
    /// <param name="payload">应答载荷。</param>
    /// <param name="summary">解码成功时输出汇总快照。</param>
    /// <returns>版本、类型与长度均合法时返回 <c>true</c>。</returns>
    public static bool TryDecodeNode(ReadOnlySpan<byte> payload, out BattleNodeStatsSummary summary)
    {
        summary = default;
        if (payload.Length < NodePayloadLength || payload[0] != Version || payload[1] != KindNode)
        {
            return false;
        }

        summary = new BattleNodeStatsSummary(
            BinaryPrimitives.ReadInt32BigEndian(payload[2..6]),
            BinaryPrimitives.ReadInt32BigEndian(payload[6..10]),
            payload[10] != 0,
            BinaryPrimitives.ReadInt64BigEndian(payload[11..19]),
            BinaryPrimitives.ReadInt64BigEndian(payload[19..27]),
            BinaryPrimitives.ReadDoubleBigEndian(payload[27..35]),
            BinaryPrimitives.ReadInt64BigEndian(payload[35..43]));
        return true;
    }
}
