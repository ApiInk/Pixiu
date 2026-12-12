using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Pixiu.Protocol;

/// <summary>
/// Pixiu 网关双平面路由目标枚举，决定入站协议由网关本地处理还是转发至实时战斗服或外围业务服。
/// </summary>
public enum RoutePlane : byte
{
    /// <summary>
    /// 未知或未匹配的非法协议路由目标。
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// 网关本地控制平面（心跳、鉴权、双通道绑定、闪断重连等）。
    /// </summary>
    GatewayLocal = 1,

    /// <summary>
    /// 战斗服实时模拟平面（移动、技能释放、AOI 同步等高实时协议）。
    /// </summary>
    BattleRealtime = 2,

    /// <summary>
    /// 外围有状态业务平面（背包、商城、邮件、公会等非实时业务协议）。
    /// </summary>
    OuterBusiness = 3,
}

/// <summary>
/// 单条协议号路由规则，描述协议所属目标平面及是否要求已完成会话鉴权。
/// </summary>
/// <param name="ProtoId">业务或控制协议号。</param>
/// <param name="Plane">目标转发或本地处理平面。</param>
/// <param name="RequiresAuth">是否要求客户端会话已完成鉴权（默认为 <see langword="true"/>）。</param>
public readonly record struct ProtoRouteRule(
    ushort ProtoId,
    RoutePlane Plane,
    bool RequiresAuth = true);

/// <summary>
/// 连续协议号区间（闭区间 <c>[MinProtoId..MaxProtoId]</c>）路由覆盖规则，允许业务侧按号段批量定义平面归属与鉴权策略。
/// </summary>
/// <param name="MinProtoId">区间起始协议号（含）。</param>
/// <param name="MaxProtoId">区间结束协议号（含）。</param>
/// <param name="Plane">目标转发或本地处理平面。</param>
/// <param name="RequiresAuth">是否要求客户端会话已完成鉴权（默认为 <see langword="true"/>）。</param>
public readonly record struct ProtoRouteRangeRule(
    ushort MinProtoId,
    ushort MaxProtoId,
    RoutePlane Plane,
    bool RequiresAuth = true)
{
    /// <summary>判断指定协议号是否落入本闭区间内（自动兼容上下界颠倒输入）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(ushort protoId) =>
        MinProtoId <= MaxProtoId
            ? protoId >= MinProtoId && protoId <= MaxProtoId
            : protoId >= MaxProtoId && protoId <= MinProtoId;
}

/// <summary>
/// 框架内置网关控制协议号段（<c>1000..1999</c>）及默认战斗协议号段常量定义。
/// </summary>
public static class GatewayProtoIds
{
    /// <summary>
    /// 网关本地控制协议默认号段下界（含）。
    /// </summary>
    public const ushort LocalMin = 1000;

    /// <summary>
    /// 网关本地控制协议默认号段上界（含）。
    /// </summary>
    public const ushort LocalMax = 1999;

    /// <summary>
    /// 客户端上行心跳请求协议号。
    /// </summary>
    public const ushort HeartbeatReq = 1001;

    /// <summary>
    /// 网关下行心跳响应协议号。
    /// </summary>
    public const ushort HeartbeatRes = 1002;

    /// <summary>
    /// 客户端会话鉴权请求协议号。
    /// </summary>
    public const ushort AuthReq = 1003;

    /// <summary>
    /// 网关会话鉴权响应协议号。
    /// </summary>
    public const ushort AuthRes = 1004;

    /// <summary>
    /// 将不可靠 UDP 侧通道绑定至已鉴权 TCP/KCP 主会话的请求协议号；负载格式：<c>[roleId:8B][reconnectToken:16B]</c>。
    /// </summary>
    /// <remarks>绑定后侧通道与主会话共享同一套密钥、种子、下行序号空间与上行防重放窗口，客户端必须在两条通道上使用同一个单调上行消息序号游标。</remarks>
    public const ushort BindSideChannelReq = 1005;

    /// <summary>
    /// UDP 侧通道绑定结果响应协议号。
    /// </summary>
    public const ushort BindSideChannelRes = 1006;

    /// <summary>
    /// 宽限期内断线无感重连恢复会话请求协议号；负载格式：<c>[roleId:8B][reconnectToken:16B]</c>。
    /// </summary>
    /// <remarks>仅允许在尚未鉴权的连接上发起；已鉴权会话重复发送将被网关以 <c>ProtocolError</c> 断开。</remarks>
    public const ushort ReconnectReq = 1007;

    /// <summary>
    /// 闪断重连会话恢复响应协议号（始终以明文控制帧下发）。
    /// </summary>
    /// <remarks>
    /// 负载格式（大端）：
    /// <list type="bullet">
    /// <item><description>状态码 0（失败）/ 1（传统明文，共 25 字节）：<c>[0]=status, [1..5] routeVersion, [5..9] restoredSeed, [9..25] rotatedReconnectToken</c>。</description></item>
    /// <item><description>状态码 2（AEAD 掩码，v1.3.2 起共 37 字节）：<c>[0]=2, [1..5] routeVersion, [5..25] 掩码 seed+token, [25..29] keyEpoch, [29..37] 8 字节密钥确认标签</c>；
    /// 掩码与标签子密钥来自同一次绑定 keyEpoch 的 HKDF-SHA256 输出（见 <see cref="PixiuSecurityPrimitives.SealReconnectResponse"/>）。
    /// 客户端按 keyEpoch 在当前与上一代际密钥间择一校验标签；若网关仍停留在 Rekey 前的旧代际，客户端回滚至旧密钥及其出站序号游标；标签不匹配则判定重连失败。
    /// 旧版 25 字节状态码 2 应答仍可解析（使用当前生效密钥）。</description></item>
    /// </list>
    /// </remarks>
    public const ushort ReconnectRes = 1008;

    /// <summary>
    /// 网关下行登录排队状态推送协议号；负载格式：<c>[state:1B][position:4B][totalQueued:4B][estimatedWaitSec:4B]</c>（共 13 字节大端）。
    /// 状态码：0=排队中，1=队列已满拒绝，2=已取消排队。
    /// </summary>
    public const ushort QueueStatusPush = 1009;

    /// <summary>
    /// 客户端主动取消登录排队请求协议号（无需鉴权）。
    /// </summary>
    public const ushort QueueCancelReq = 1010;

    /// <summary>
    /// 网关下行维护与停服排空倒计时通知协议号；负载格式：<c>[state:1B(0正常/1维护拒入/2排空倒计时)][countdownSec:4B][reasonUtf8...]</c>。
    /// </summary>
    public const ushort MaintenanceNoticePush = 1011;

    /// <summary>
    /// 网关下行会话密钥透明轮换通知协议号（在当前密钥代际下加密发送）；负载格式：<c>[nextKeyEpoch:4B BE][rekeySalt:16B]</c>（共 20 字节）。
    /// </summary>
    public const ushort RekeyNotify = 1012;

    /// <summary>
    /// 客户端上行会话密钥轮换确认协议号（必须使用新派生密钥代际且 <c>MessageId = 1</c> 加密发送）；负载格式：<c>[ackedKeyEpoch:4B BE]</c>（共 4 字节）。
    /// </summary>
    public const ushort RekeyAck = 1013;

    /// <summary>
    /// 战斗服实时模拟协议默认号段下界（含）。
    /// </summary>
    public const ushort BattleMin = 13000;

    /// <summary>
    /// 战斗服实时模拟协议默认号段上界（含）。
    /// </summary>
    public const ushort BattleMax = 15999;
}

/// <summary>
/// 不可变、无锁 O(1) 双平面协议路由表（100% NativeAOT 兼容，支持多模块路由表合并与自定义号段区间覆盖）。
/// </summary>
/// <remarks>
/// 解析优先级固定为：
/// <list type="number">
/// <item><description><b>显式单协议号规则（<see cref="ExplicitRules"/>）</b>：内部使用 <see cref="FrozenDictionary{TKey, TValue}"/> O(1) 查找（如 <c>[PixiuMessage]</c> 生成规则及单号覆盖）；</description></item>
/// <item><description><b>业务自定义号段区间规则（<see cref="RangeRules"/>）</b>：按追加先后逆序匹配（后追加的覆盖区间优先级更高）；</description></item>
/// <item><description><b>框架内置默认号段兜底</b>：<c>1000..1999</c> → <see cref="RoutePlane.GatewayLocal"/>，<c>13000..15999</c> → <see cref="RoutePlane.BattleRealtime"/>，<c>&gt;= 10000</c> 其余号段 → <see cref="RoutePlane.OuterBusiness"/>。</description></item>
/// </list>
/// </remarks>
public sealed class ProtoRouteTable
{
    private readonly FrozenDictionary<ushort, ProtoRouteRule> _explicitRules;
    private readonly ProtoRouteRangeRule[] _rangeRules;

    /// <summary>获取当前生效的全部显式单协议号路由规则只读字典。</summary>
    public IReadOnlyDictionary<ushort, ProtoRouteRule> ExplicitRules => _explicitRules;

    /// <summary>获取当前配置的自定义号段区间路由覆盖规则列表。</summary>
    public IReadOnlyList<ProtoRouteRangeRule> RangeRules => _rangeRules;

    /// <summary>
    /// 构造不可变协议路由表，自动预置免鉴权的网关核心控制协议并合并自定义显式覆盖规则。
    /// </summary>
    /// <param name="explicitRules">可选的自定义显式协议路由规则集合；若与内置协议号冲突则优先生效。</param>
    public ProtoRouteTable(IEnumerable<ProtoRouteRule>? explicitRules = null)
        : this(explicitRules, rangeRules: null)
    {
    }

    /// <summary>
    /// 构造包含显式单协议号规则与自定义连续号段区间规则的不可变协议路由表。
    /// </summary>
    /// <param name="explicitRules">可选的自定义显式单协议号路由规则集合。</param>
    /// <param name="rangeRules">可选的自定义连续号段区间覆盖规则集合（后添加的区间具有更高覆盖优先级）。</param>
    public ProtoRouteTable(
        IEnumerable<ProtoRouteRule>? explicitRules,
        IEnumerable<ProtoRouteRangeRule>? rangeRules)
    {
        var dict = CreateBuiltInControlRules();

        if (explicitRules is not null)
        {
            foreach (var r in explicitRules)
            {
                dict[r.ProtoId] = r;
            }
        }

        _explicitRules = dict.ToFrozenDictionary();
        _rangeRules = rangeRules is null ? [] : [.. rangeRules];
    }

    /// <summary>
    /// 将多个模块（例如多个业务协议程序集各自生成的 <c>PixiuGeneratedProtocol.CreateRouteTable()</c>）合并为一张统一不可变路由表。
    /// </summary>
    /// <param name="throwOnConflict">当不同输入路由表将同一协议号定义为不同路由规则时，是否抛出 <see cref="InvalidOperationException"/>（为 <see langword="false"/> 时后表覆盖前表）。</param>
    /// <param name="tables">待按序合并的路由表切片。</param>
    /// <returns>合并后的新 <see cref="ProtoRouteTable"/> 实例。</returns>
    public static ProtoRouteTable Merge(bool throwOnConflict, params ReadOnlySpan<ProtoRouteTable> tables)
    {
        var builtIns = CreateBuiltInControlRules();
        var mergedExplicit = new Dictionary<ushort, ProtoRouteRule>(builtIns);
        var definedByUserTable = new HashSet<ushort>();
        var mergedRanges = new List<ProtoRouteRangeRule>();

        for (var i = 0; i < tables.Length; i++)
        {
            var table = tables[i];
            if (table is null) continue;

            foreach (var kv in table._explicitRules)
            {
                // 跳过与框架预置完全一致的内置控制协议项，避免多表合并时误报冲突
                if (builtIns.TryGetValue(kv.Key, out var builtInRule) && builtInRule == kv.Value && !definedByUserTable.Contains(kv.Key))
                {
                    continue;
                }

                if (throwOnConflict &&
                    definedByUserTable.Contains(kv.Key) &&
                    mergedExplicit.TryGetValue(kv.Key, out var prev) &&
                    prev != kv.Value)
                {
                    throw new InvalidOperationException(
                        $"Conflicting ProtoRouteRule for ProtoId={kv.Key} during ProtoRouteTable.Merge: '{prev}' vs '{kv.Value}'.");
                }

                mergedExplicit[kv.Key] = kv.Value;
                definedByUserTable.Add(kv.Key);
            }

            if (table._rangeRules.Length > 0)
            {
                mergedRanges.AddRange(table._rangeRules);
            }
        }

        return new ProtoRouteTable(mergedExplicit.Values, mergedRanges);
    }

    /// <summary>
    /// 按后表覆盖前表的顺序合并多张协议路由表。
    /// </summary>
    public static ProtoRouteTable Merge(params ProtoRouteTable[] tables) =>
        Merge(throwOnConflict: false, tables.AsSpan());

    /// <summary>
    /// 基于当前路由表与另一张路由表合并生成新路由表（原实例保持不可变）。
    /// </summary>
    public ProtoRouteTable MergeWith(ProtoRouteTable other, bool throwOnConflict = false)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Merge(throwOnConflict, this, other);
    }

    /// <summary>
    /// 在当前路由表基础上叠加额外的单协议号覆盖规则与号段区间覆盖规则，返回新的不可变路由表。
    /// </summary>
    public ProtoRouteTable WithOverrides(
        IEnumerable<ProtoRouteRule>? explicitRules = null,
        IEnumerable<ProtoRouteRangeRule>? rangeRules = null)
    {
        var nextExplicit = new Dictionary<ushort, ProtoRouteRule>(_explicitRules);
        if (explicitRules is not null)
        {
            foreach (var r in explicitRules)
            {
                nextExplicit[r.ProtoId] = r;
            }
        }

        var nextRanges = new List<ProtoRouteRangeRule>(_rangeRules);
        if (rangeRules is not null)
        {
            nextRanges.AddRange(rangeRules);
        }

        return new ProtoRouteTable(nextExplicit.Values, nextRanges);
    }

    /// <summary>
    /// 在 O(1) 时间内无锁解析指定协议号的路由平面与鉴权要求。
    /// </summary>
    /// <param name="protoId">待解析的协议号。</param>
    /// <returns>匹配到的 <see cref="ProtoRouteRule"/>；未落入任何已定义规则或号段时返回 <see cref="RoutePlane.Unknown"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ProtoRouteRule Resolve(ushort protoId)
    {
        if (_explicitRules.TryGetValue(protoId, out var rule))
        {
            return rule;
        }

        for (var i = _rangeRules.Length - 1; i >= 0; i--)
        {
            ref readonly var range = ref _rangeRules[i];
            if (range.Contains(protoId))
            {
                return new ProtoRouteRule(protoId, range.Plane, range.RequiresAuth);
            }
        }

        if (protoId is >= GatewayProtoIds.LocalMin and <= GatewayProtoIds.LocalMax)
        {
            return new ProtoRouteRule(protoId, RoutePlane.GatewayLocal, RequiresAuth: true);
        }

        if (protoId is >= GatewayProtoIds.BattleMin and <= GatewayProtoIds.BattleMax)
        {
            return new ProtoRouteRule(protoId, RoutePlane.BattleRealtime, RequiresAuth: true);
        }

        if (protoId >= 10000)
        {
            return new ProtoRouteRule(protoId, RoutePlane.OuterBusiness, RequiresAuth: true);
        }

        return new ProtoRouteRule(protoId, RoutePlane.Unknown, RequiresAuth: true);
    }

    private static Dictionary<ushort, ProtoRouteRule> CreateBuiltInControlRules() => new()
    {
        [GatewayProtoIds.HeartbeatReq] = new(GatewayProtoIds.HeartbeatReq, RoutePlane.GatewayLocal, RequiresAuth: false),
        [GatewayProtoIds.AuthReq] = new(GatewayProtoIds.AuthReq, RoutePlane.GatewayLocal, RequiresAuth: false),
        [GatewayProtoIds.BindSideChannelReq] = new(GatewayProtoIds.BindSideChannelReq, RoutePlane.GatewayLocal, RequiresAuth: false),
        [GatewayProtoIds.ReconnectReq] = new(GatewayProtoIds.ReconnectReq, RoutePlane.GatewayLocal, RequiresAuth: false),
        [GatewayProtoIds.QueueCancelReq] = new(GatewayProtoIds.QueueCancelReq, RoutePlane.GatewayLocal, RequiresAuth: false),
    };
}
