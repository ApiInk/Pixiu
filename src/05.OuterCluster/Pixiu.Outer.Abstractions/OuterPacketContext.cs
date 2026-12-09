using System.Runtime.CompilerServices;
using Pixiu.Observability;
using Pixiu.Protocol;

namespace Pixiu.Outer.Abstractions;

/// <summary>
/// 支持在无返回值（<c>ValueTask</c>/<c>Task</c>）外围协议处理器中动态设置同步回包载荷的上下文契约。
/// </summary>
public interface IOuterReplyContext
{
    /// <summary>构建最终返回给 <see cref="ISessionAnchorGrain"/> 的应答对象。</summary>
    OuterPacketResponse BuildOuterResponse();
}

/// <summary>
/// 外围业务平面（Orleans <c>OuterBusiness</c>）强类型 <c>[PixiuHandler]</c> 的标准请求上下文。
/// </summary>
/// <remarks>
/// 聚合当前玩家会话锚点 <see cref="SessionAnchorState"/>、上行数据包信封 <see cref="OuterPacketEnvelope"/> 与网关主动推送汇口 <see cref="IOuterGatewayPushSink"/>，
/// 同时提供零反射强类型主动推送（<see cref="PushToSelfAsync{TMessage}"/>）与动态同步回包（<see cref="SetReply{TResponse}"/>）能力。
/// </remarks>
public sealed class OuterPacketContext : IOuterReplyContext
{
    private OuterPacketResponse? _explicitReply;

    /// <summary>获取当前玩家的在线会话锚点只读快照。</summary>
    public SessionAnchorState Anchor { get; }

    /// <summary>获取客户端上行外围业务数据包信封。</summary>
    public OuterPacketEnvelope Envelope { get; }

    /// <summary>获取外围集群到边缘网关的下行主动推送汇口。</summary>
    public IOuterGatewayPushSink PushSink { get; }

    /// <summary>获取当前协议处理请求的取消令牌。</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>获取发起请求的角色全局唯一 ID。</summary>
    public long RoleId => Envelope.RoleId;

    /// <summary>获取当前请求来源（或锚点当前挂载）的边缘网关节点 ID。</summary>
    public string GatewayNodeId =>
        !string.IsNullOrEmpty(Envelope.GatewayNodeId) ? Envelope.GatewayNodeId : Anchor.GatewayNodeId;

    /// <summary>获取玩家当前所在的实时战斗场景实例 ID。</summary>
    public long SceneId => Envelope.SceneId != 0 ? Envelope.SceneId : Anchor.SceneId;

    /// <summary>获取玩家当前所在的战斗节点 ID。</summary>
    public string BattleNodeId => Anchor.BattleNodeId;

    /// <summary>获取上行业务协议号。</summary>
    public ushort ProtoId => Envelope.ProtoId;

    /// <summary>获取客户端上行消息序列号（同步回包会自动原样回传该序号以支持客户端 <c>RequestAsync</c> 关联）。</summary>
    public uint MessageId => Envelope.MessageId;

    /// <summary>获取跨节点透传的 64 位分布式链路追踪 ID。</summary>
    public long TraceId => Envelope.TraceId;

    /// <summary>获取业务自定义拦截器（<see cref="IOuterPacketFilter"/>）与处理器之间共享的可选请求级字典槽（惰性分配）。</summary>
    public IDictionary<string, object?> Items => field ??= new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>指示处理器是否已显式设置了同步回包。</summary>
    public bool HasExplicitReply => _explicitReply is not null;

    /// <summary>
    /// 初始化标准外围业务协议上下文。
    /// </summary>
    public OuterPacketContext(
        SessionAnchorState anchor,
        OuterPacketEnvelope envelope,
        IOuterGatewayPushSink pushSink,
        CancellationToken cancellationToken = default)
    {
        Anchor = anchor ?? throw new ArgumentNullException(nameof(anchor));
        Envelope = envelope ?? throw new ArgumentNullException(nameof(envelope));
        PushSink = pushSink ?? throw new ArgumentNullException(nameof(pushSink));
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// 动态指定原始字节同步回包（适用于单个 <c>ValueTask</c> 处理器按分支返回不同协议号应答包的场景）。
    /// </summary>
    public void SetReply(ushort replyProtoId, byte[]? replyPayload)
    {
        _explicitReply = replyProtoId == 0
            ? OuterPacketResponse.HandledNoReply
            : new OuterPacketResponse(true, replyProtoId, replyPayload ?? []);
    }

    /// <summary>
    /// 动态指定完整的 <see cref="OuterPacketResponse"/> 应答结果。
    /// </summary>
    public void SetReply(OuterPacketResponse response)
    {
        _explicitReply = response ?? OuterPacketResponse.HandledNoReply;
    }

    /// <summary>
    /// 零反射自动提取 <typeparamref name="TResponse"/> 上的 <c>[PixiuMessage]</c> 协议号并编码设置为本次请求的同步回包。
    /// </summary>
    public void SetReply<TResponse>(in TResponse response)
    {
        var bytes = PixiuPacketSerializer<TResponse>.Encode(in response, out var replyProtoId);
        _explicitReply = new OuterPacketResponse(true, replyProtoId, bytes);
    }

    /// <summary>
    /// 显式声明本次请求已处理完毕且无需发送同步回包。
    /// </summary>
    public void SuppressReply() => _explicitReply = OuterPacketResponse.HandledNoReply;

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public OuterPacketResponse BuildOuterResponse() => _explicitReply ?? OuterPacketResponse.HandledNoReply;

    /// <summary>
    /// 向当前发起请求的玩家主动下推一条原始二进制协议帧。
    /// </summary>
    public ValueTask PushToSelfAsync(
        ushort protoId,
        ReadOnlyMemory<byte> payload,
        uint messageId = 0,
        CancellationToken ct = default) =>
        PushSink.PushSinglePlayerAsync(
            GatewayNodeId,
            RoleId,
            protoId,
            messageId,
            payload,
            ct.CanBeCanceled ? ct : CancellationToken);

    /// <summary>
    /// 零反射编码并向当前发起请求的玩家主动下推一条已标注 <c>[PixiuMessage]</c> 的强类型消息（免传协议号）。
    /// </summary>
    public ValueTask PushToSelfAsync<TMessage>(
        in TMessage message,
        uint messageId = 0,
        CancellationToken ct = default)
    {
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in message, out var protoId);
        return PushToSelfAsync(protoId, bytes, messageId, ct);
    }

    /// <summary>
    /// 零反射编码并向指定网关上的目标角色主动下推一条强类型消息。
    /// </summary>
    public ValueTask PushToRoleAsync<TMessage>(
        string gatewayNodeId,
        long targetRoleId,
        in TMessage message,
        uint messageId = 0,
        CancellationToken ct = default)
    {
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in message, out var protoId);
        return PushSink.PushSinglePlayerAsync(
            gatewayNodeId,
            targetRoleId,
            protoId,
            messageId,
            bytes,
            ct.CanBeCanceled ? ct : CancellationToken);
    }

    /// <summary>
    /// 零反射编码并向同一网关上的多名在线角色发送共享载荷组播推送。
    /// </summary>
    public ValueTask PushToRolesAsync<TMessage>(
        string gatewayNodeId,
        ReadOnlyMemory<long> targetRoleIds,
        in TMessage sharedMessage,
        long sceneId = 0,
        uint messageId = 0,
        CancellationToken ct = default)
    {
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in sharedMessage, out var protoId);
        return PushSink.PushMultiPlayerAsync(
            gatewayNodeId,
            targetRoleIds,
            protoId,
            messageId,
            sceneId,
            bytes,
            ct.CanBeCanceled ? ct : CancellationToken);
    }
}

/// <summary>
/// <see cref="IOuterGatewayPushSink"/> 强类型零反射发送扩展方法。
/// </summary>
public static class OuterGatewayPushSinkExtensions
{
    /// <summary>
    /// 零反射编码并向单个在线玩家推送已标注 <c>[PixiuMessage]</c> 的强类型消息。
    /// </summary>
    public static ValueTask PushSinglePlayerAsync<TMessage>(
        this IOuterGatewayPushSink pushSink,
        string gatewayNodeId,
        long roleId,
        in TMessage message,
        uint messageId = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pushSink);
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in message, out var protoId);
        return pushSink.PushSinglePlayerAsync(gatewayNodeId, roleId, protoId, messageId, bytes, ct);
    }

    /// <summary>
    /// 零反射编码并向同一网关上的多名在线玩家组播已标注 <c>[PixiuMessage]</c> 的强类型消息。
    /// </summary>
    public static ValueTask PushMultiPlayerAsync<TMessage>(
        this IOuterGatewayPushSink pushSink,
        string gatewayNodeId,
        ReadOnlyMemory<long> roleIds,
        in TMessage sharedMessage,
        long sceneId = 0,
        uint messageId = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pushSink);
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in sharedMessage, out var protoId);
        return pushSink.PushMultiPlayerAsync(gatewayNodeId, roleIds, protoId, messageId, sceneId, bytes, ct);
    }
}

/// <summary>
/// 外围业务协议拦截器链下一跳执行委托。
/// </summary>
public delegate ValueTask<OuterPacketResponse> OuterPacketFilterNext(OuterPacketContext context);

/// <summary>
/// 外围业务协议级 AOP 拦截器（中间件）契约，可用于统一慢请求监控、未捕获异常转通用错误码回包、资产审计打点及 GM 功能协议临时熔断。
/// </summary>
public interface IOuterPacketFilter
{
    /// <summary>
    /// 拦截并包裹外围业务协议的执行过程。
    /// </summary>
    /// <param name="context">当前请求的标准上下文。</param>
    /// <param name="next">调用后续拦截器或目标 <see cref="IOuterPacketHandler"/> 的委托。</param>
    /// <returns>最终返回给网关的应答结果。</returns>
    ValueTask<OuterPacketResponse> InvokeAsync(OuterPacketContext context, OuterPacketFilterNext next);
}

/// <summary>
/// 供源生成器与模块化业务程序集向依赖注入容器（<c>IServiceCollection</c>）自动挂载 <see cref="IOuterPacketHandler"/> 的注册器契约。
/// </summary>
public interface IOuterPacketHandlerRegistrar
{
    /// <summary>将本模块内绑定的全部协议处理器写入目标注册表。</summary>
    void Register(IOuterPacketHandlerRegistry registry);
}

/// <summary>
/// 基于编译期生成委托的高性能零反射 <see cref="IOuterPacketHandler"/> 适配器，支持复用拦截器阶段已创建的 <see cref="OuterPacketContext"/> 实例并自动还原跨 Silo <c>TraceId</c>。
/// </summary>
public sealed class DelegateOuterPacketHandler : IOuterPacketHandler
{
    private readonly Func<OuterPacketContext, ValueTask<OuterPacketResponse>> _invoker;

    /// <summary>使用强类型上下文异步处理委托构造处理器。</summary>
    public DelegateOuterPacketHandler(Func<OuterPacketContext, ValueTask<OuterPacketResponse>> invoker)
    {
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
    }

    /// <summary>直接使用已构造的 <see cref="OuterPacketContext"/> 执行调用（避免拦截器链二次分配上下文）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<OuterPacketResponse> HandleContextAsync(OuterPacketContext context) => _invoker(context);

    /// <inheritdoc />
    public async ValueTask<OuterPacketResponse> HandleAsync(
        SessionAnchorState anchor,
        OuterPacketEnvelope envelope,
        IOuterGatewayPushSink pushSink,
        CancellationToken ct)
    {
        var needScope = envelope.TraceId != 0 && PixiuTraceContext.CurrentTraceId != envelope.TraceId;
        using var _ = needScope ? PixiuTraceContext.BeginScope(envelope.TraceId) : default;
        var ctx = new OuterPacketContext(anchor, envelope, pushSink, ct);
        return await _invoker(ctx).ConfigureAwait(false);
    }
}
