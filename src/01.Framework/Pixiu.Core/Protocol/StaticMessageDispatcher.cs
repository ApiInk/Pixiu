using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Pixiu.Protocol;

/// <summary>
/// 零反射二进制消息编解码器契约（在 NativeAOT 下可无缝适配自定义结构体、Protobuf 或 MemoryPack）。
/// </summary>
/// <typeparam name="TMessage">强类型业务消息类型。</typeparam>
public interface IBinaryMessageCodec<TMessage>
{
    /// <summary>
    /// 从原始二进制负载切片解码出强类型消息对象。
    /// </summary>
    /// <param name="payload">原始二进制负载切片。</param>
    /// <returns>解码得到的强类型消息实例。</returns>
    TMessage Decode(ReadOnlySpan<byte> payload);

    /// <summary>
    /// 将强类型消息编码写入目标字节切片。
    /// </summary>
    /// <param name="destination">目标写入缓冲区切片。</param>
    /// <param name="message">待编码的消息只读引用。</param>
    /// <returns>实际写入目标切片的字节长度。</returns>
    int Encode(Span<byte> destination, in TMessage message);
}

/// <summary>
/// 100% NativeAOT 兼容、零反射静态协议消息分发器，将 <c>ProtoId</c> 直接映射到强类型编解码器与异步处理器。
/// </summary>
/// <typeparam name="TContext">分发时传入的会话或业务上下文类型。</typeparam>
/// <remarks>
/// 启动阶段完成所有处理器注册后调用 <see cref="Freeze"/>，内部编译为不可变的 <see cref="FrozenDictionary{TKey, TValue}"/>，
/// 在热路径上以 O(1) 无锁查表直接调用强类型委托，彻底消除反射与 <c>DynamicInvoke</c> 开销。
/// </remarks>
public sealed class StaticMessageDispatcher<TContext>
{
    private readonly Dictionary<ushort, Func<TContext, PooledPacket, ValueTask>> _builder = new();
    private FrozenDictionary<ushort, Func<TContext, PooledPacket, ValueTask>>? _frozen;

    /// <summary>
    /// 获取当前已注册的协议处理器总数。
    /// </summary>
    public int RegisteredCount => _frozen?.Count ?? _builder.Count;

    /// <summary>
    /// 注册强类型消息协议处理器；分发时将自动通过 <paramref name="codec"/> 解码后再回调 <paramref name="handler"/>。
    /// </summary>
    /// <typeparam name="TMessage">强类型业务消息类型。</typeparam>
    /// <param name="protoId">绑定的协议号。</param>
    /// <param name="codec">负责将该协议二进制负载解码为 <typeparamref name="TMessage"/> 的零反射编解码器。</param>
    /// <param name="handler">强类型业务处理委托，参数依次为上下文、消息序号与解码后的消息实例。</param>
    /// <returns>当前分发器实例（支持链式注册）。</returns>
    public StaticMessageDispatcher<TContext> Register<TMessage>(
        ushort protoId,
        IBinaryMessageCodec<TMessage> codec,
        Func<TContext, uint, TMessage, ValueTask> handler)
    {
        if (_frozen is not null)
        {
            throw new InvalidOperationException("Cannot register handlers after Freeze() has been called.");
        }

        _builder[protoId] = (ctx, packet) =>
        {
            var msg = codec.Decode(packet.PayloadSpan);
            return handler(ctx, packet.MessageId, msg);
        };
        return this;
    }

    /// <summary>
    /// 注册直接消费原始 <see cref="PooledPacket"/> 的零拷贝底层处理器（适用于自定义二进制帧或透传场景）。
    /// </summary>
    /// <param name="protoId">绑定的协议号。</param>
    /// <param name="handler">直接接收上下文与池化数据包的异步处理委托。</param>
    /// <returns>当前分发器实例（支持链式注册）。</returns>
    public StaticMessageDispatcher<TContext> RegisterRaw(
        ushort protoId,
        Func<TContext, PooledPacket, ValueTask> handler)
    {
        if (_frozen is not null)
        {
            throw new InvalidOperationException("Cannot register handlers after Freeze() has been called.");
        }

        _builder[protoId] = handler;
        return this;
    }

    /// <summary>
    /// 冻结路由注册表并将其编译为只读无锁 <see cref="FrozenDictionary{TKey, TValue}"/> 以获得最佳运行期分发性能。
    /// </summary>
    /// <returns>当前已冻结的分发器实例。</returns>
    public StaticMessageDispatcher<TContext> Freeze()
    {
        _frozen = _builder.ToFrozenDictionary();
        return this;
    }

    /// <summary>
    /// 按数据包的 <see cref="PooledPacket.ProtoId"/> 尝试查找并调用对应的协议处理器。
    /// </summary>
    /// <param name="context">调用上下文（例如客户端会话对象）。</param>
    /// <param name="packet">待分发的池化入站数据包。</param>
    /// <param name="task">若命中处理器则输出其返回的异步任务；未命中时输出 <see cref="ValueTask.CompletedTask"/>。</param>
    /// <returns>若找到对应协议处理器并已触发执行返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDispatch(TContext context, PooledPacket packet, out ValueTask task)
    {
        var table = _frozen;
        if (table is not null)
        {
            if (table.TryGetValue(packet.ProtoId, out var handler))
            {
                task = handler(context, packet);
                return true;
            }
        }
        else if (_builder.TryGetValue(packet.ProtoId, out var handler))
        {
            task = handler(context, packet);
            return true;
        }

        task = ValueTask.CompletedTask;
        return false;
    }
}
