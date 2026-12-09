using System.Buffers;
using System.Runtime.CompilerServices;

namespace Pixiu.Protocol;

/// <summary>
/// 编译期零反射强类型协议编解码注册槽（由 <c>Pixiu.Generators</c> 通过 <c>[ModuleInitializer]</c> 自动注入，100% NativeAOT 兼容）。
/// </summary>
/// <typeparam name="TMessage">标注了 <see cref="PixiuMessageAttribute"/> 的强类型消息类型。</typeparam>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Intentional zero-reflection NativeAOT type-indexed static cache.")]
public static class PixiuPacketSerializer<TMessage>
{
    /// <summary>强类型消息零反射编码委托。</summary>
    public delegate byte[] EncodeDelegate(in TMessage message);

    /// <summary>强类型消息零反射解码委托。</summary>
    public delegate TMessage DecodeDelegate(ReadOnlyMemory<byte> payload);

    /// <summary>获取该消息类型绑定的协议号；未注册时为 0。</summary>
    public static ushort ProtoId { get; private set; }

    /// <summary>获取该消息类型声明的网关目标路由平面。</summary>
    public static RoutePlane Plane { get; private set; }

    /// <summary>获取该协议是否要求会话已完成鉴权。</summary>
    public static bool RequiresAuth { get; private set; }

    /// <summary>指示该消息类型是否已在编译期注册。</summary>
    public static bool IsRegistered { get; private set; }

    /// <summary>获取可选的编译期零反射编码器委托。</summary>
    public static EncodeDelegate? Encoder { get; private set; }

    /// <summary>获取可选的编译期零反射解码器委托。</summary>
    public static DecodeDelegate? Decoder { get; private set; }

    /// <summary>指示该消息类型是否具备可用的零反射出站编码器。</summary>
    public static bool CanEncode => Encoder is not null;

    /// <summary>指示该消息类型是否具备可用的零反射入站解码器。</summary>
    public static bool CanDecode => Decoder is not null;

    /// <summary>
    /// 由源生成的模块初始化器或业务启动逻辑注册指定消息类型的协议元数据与零反射编解码委托。
    /// </summary>
    public static void Register(
        ushort protoId,
        RoutePlane plane,
        bool requiresAuth,
        EncodeDelegate? encoder,
        DecodeDelegate? decoder)
    {
        ProtoId = protoId;
        Plane = plane;
        RequiresAuth = requiresAuth;
        IsRegistered = true;
        if (encoder is not null) Encoder = encoder;
        if (decoder is not null) Decoder = decoder;
    }

    /// <summary>
    /// 将强类型消息编码为字节数组并同时输出其注册协议号；未注册或缺少编码器时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte[] Encode(in TMessage message, out ushort protoId)
    {
        if (!IsRegistered || ProtoId == 0)
        {
            throw new InvalidOperationException(
                $"Message type '{typeof(TMessage).FullName}' is not registered with [PixiuMessage].");
        }

        var enc = Encoder ?? throw new InvalidOperationException(
            $"Message type '{typeof(TMessage).FullName}' (ProtoId={ProtoId}) has no registered outbound encoder. " +
            "Annotate it with [PixiuBinary], [MemoryPackable], [MessagePackObject], implement Google.Protobuf.IMessage, or expose ToBytes() / Encode(Span<byte>) / static Codec.");

        protoId = ProtoId;
        return enc(in message);
    }

    /// <summary>
    /// 从只读字节内存零反射解码出强类型消息实例；未注册解码器时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TMessage Decode(ReadOnlyMemory<byte> payload)
    {
        var dec = Decoder ?? throw new InvalidOperationException(
            $"Message type '{typeof(TMessage).FullName}' has no registered inbound decoder.");
        return dec(payload);
    }
}

/// <summary>
/// 供源生成编码器调用的池化自适应缓冲编码辅助类。
/// </summary>
public static class PixiuCodecBufferHelper
{
    /// <summary>
    /// 使用 <see cref="IBinaryMessageCodec{TMessage}"/> 将消息编码为精确长度的字节数组（自动通过 <see cref="ArrayPool{T}.Shared"/> 自适应扩容，无需预先获知长度）。
    /// </summary>
    public static byte[] EncodeWithCodec<TMessage>(IBinaryMessageCodec<TMessage> codec, in TMessage message)
    {
        ArgumentNullException.ThrowIfNull(codec);
        var cap = 512;
        while (true)
        {
            var rented = ArrayPool<byte>.Shared.Rent(cap);
            try
            {
                var written = codec.Encode(rented, in message);
                return written <= 0 ? [] : rented.AsSpan(0, written).ToArray();
            }
            catch (Exception ex) when (
                cap < 16 * 1024 * 1024 &&
                ex is ArgumentException or IndexOutOfRangeException)
            {
                cap *= 4;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
