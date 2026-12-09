using System.Buffers;
using System.Runtime.CompilerServices;
using Pixiu.Transport;

namespace Pixiu.Protocol;

/// <summary>
/// 可插拔的外层线协议帧编解码器接口（100% NativeAOT 零反射、零 GC 池化支持）。
/// </summary>
/// <remarks>
/// <para>框架默认提供 <see cref="DefaultGamePacketFrameCodec.Instance"/>（14 字节大端固定帧头 + Bit-31 透明压缩 + CRC32 + LCG-XOR/AES-GCM）。</para>
/// <para>
/// 若业务需要兼容存量老客户端的自定义帧头（例如 8 字节小端帧头、带 Magic 魔数/Flag 标志位的帧头，或 H5 JSON 封装帧），
/// 只需实现本接口的 4 个核心成员并赋值给 <see cref="ProtocolOptions.FrameCodec"/>，即可零侵入替换网关整套拆包、单发与合包编码逻辑。
/// </para>
/// </remarks>
public interface IPacketFrameCodec
{
    /// <summary>
    /// 单帧协议头（不含业务负载与可选加密标签）的基准字节开销，
    /// 供下行调度器执行协议感知 MTU 硬切分、分片字节预算统计与自适应合包判断。
    /// </summary>
    int HeaderOverheadBytes { get; }

    /// <summary>
    /// 为单个客户端连接创建独立的流式粘包/拆包解码过滤器（每连接独占，无跨连接竞争）。
    /// </summary>
    /// <param name="options">协议编解码与安全校验配置项。</param>
    /// <param name="onValidationFailure">可选的完整性校验失败回调（如 CRC32 或 AEAD 验签失败）。</param>
    IPipelineFilter<PooledPacket> CreateDecoder(
        ProtocolOptions options,
        Action<ushort, uint, uint, uint>? onValidationFailure = null);

    /// <summary>
    /// 估算编码单条数据包所需的最大目标缓冲区字节数（返回值必须大于或等于 <c>EncodeToSpan</c> 实际写入的字节数）。
    /// </summary>
    /// <param name="payloadLength">原始明文业务负载字节长度。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="sessionKey">可选的会话级 AEAD 密钥切片。</param>
    int GetMaxEncodedLength(
        int payloadLength,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default);

    /// <summary>
    /// 将单条数据包直接编码写入调用方提供的目标字节切片，并返回实际写入的线上总字节数。
    /// </summary>
    /// <param name="destination">目标写入切片（长度至少为 <see cref="GetMaxEncodedLength"/> 返回值）。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="payload">原始明文业务负载。</param>
    /// <param name="sessionSeed">会话加密种子（为 0 表示跳过流加密）。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="sessionKey">可选的会话级 AEAD 密钥切片。</param>
    /// <returns>实际写入目标切片的线上总字节数。</returns>
    int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default);

    /// <summary>
    /// 按显式传输方向创建解码过滤器；未覆写的自定义编解码器默认回落至 2 参数版本。
    /// </summary>
    IPipelineFilter<PooledPacket> CreateDecoder(
        ProtocolOptions options,
        PacketDirection direction,
        Action<ushort, uint, uint, uint>? onValidationFailure = null) =>
        CreateDecoder(options, onValidationFailure);

    /// <summary>
    /// 按显式传输方向将数据包编码写入目标切片；未覆写的自定义编解码器默认回落至基础版本。
    /// </summary>
    int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction) =>
        EncodeToSpan(destination, protoId, messageId, payload, sessionSeed, options, sessionKey);
}

/// <summary>
/// 基座内置默认线协议帧编解码器：14 字节大端固定帧头（Length+Bit31压缩位 + ProtoId + MessageId + CRC32），
/// 零额外开销直接委托给 <see cref="GamePacketPipelineFilter"/> 与 <see cref="GamePacketEncoder"/>。
/// </summary>
public sealed class DefaultGamePacketFrameCodec : IPacketFrameCodec
{
    /// <summary>全局无状态共享单例。</summary>
    public static DefaultGamePacketFrameCodec Instance { get; } = new();

    /// <inheritdoc />
    public int HeaderOverheadBytes => ProtocolOptions.HeaderSize;

    /// <inheritdoc />
    public IPipelineFilter<PooledPacket> CreateDecoder(
        ProtocolOptions options,
        Action<ushort, uint, uint, uint>? onValidationFailure = null) =>
        new GamePacketPipelineFilter(options, onValidationFailure, PacketDirection.ClientToServer);

    /// <inheritdoc />
    public IPipelineFilter<PooledPacket> CreateDecoder(
        ProtocolOptions options,
        PacketDirection direction,
        Action<ushort, uint, uint, uint>? onValidationFailure = null) =>
        new GamePacketPipelineFilter(options, onValidationFailure, direction);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetMaxEncodedLength(
        int payloadLength,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default)
    {
        var useAead = options.AeadCipher is not null && !sessionKey.IsEmpty && payloadLength > 0;
        return ProtocolOptions.HeaderSize + payloadLength + (useAead ? options.AeadCipher!.TagSize : 0);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default) =>
        GamePacketEncoder.EncodeToSpan(destination, protoId, messageId, payload, sessionSeed, options, sessionKey, PacketDirection.ClientToServer);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction) =>
        GamePacketEncoder.EncodeToSpan(destination, protoId, messageId, payload, sessionSeed, options, sessionKey, direction);
}

/// <summary>
/// 面向任意 <see cref="IPacketFrameCodec"/> 实现的通用零 GC 池化编码扩展方法（单发、批量合包与 <see cref="IBufferWriter{T}"/> 写入）。
/// </summary>
public static class PacketFrameCodecExtensions
{
    /// <summary>
    /// 使用指定帧编解码器将单条数据包编码写入 <see cref="IBufferWriter{T}"/>。
    /// </summary>
    public static int Encode(
        this IPacketFrameCodec codec,
        IBufferWriter<byte> writer,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default)
    {
        var maxLen = codec.GetMaxEncodedLength(payload.Length, options, sessionKey);
        var span = writer.GetSpan(maxLen);
        var actual = codec.EncodeToSpan(span, protoId, messageId, payload, sessionSeed, options, sessionKey);
        writer.Advance(actual);
        return actual;
    }

    /// <summary>
    /// 使用指定帧编解码器将单条数据包编码至 <see cref="ArrayPool{T}.Shared"/> 租借的缓冲区（调用方负责归还）。
    /// </summary>
    public static int EncodeSinglePooled(
        this IPacketFrameCodec codec,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey = default) =>
        codec.EncodeSinglePooled(protoId, messageId, payload, sessionSeed, options, out rentedBuffer, sessionKey, PacketDirection.ClientToServer);

    /// <summary>
    /// 使用指定帧编解码器按显式传输方向将数据包编码至池化缓冲区。
    /// </summary>
    public static int EncodeSinglePooled(
        this IPacketFrameCodec codec,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction)
    {
        var maxLen = codec.GetMaxEncodedLength(payload.Length, options, sessionKey);
        rentedBuffer = ArrayPool<byte>.Shared.Rent(maxLen);
        return codec.EncodeToSpan(rentedBuffer.AsSpan(0, maxLen), protoId, messageId, payload, sessionSeed, options, sessionKey, direction);
    }

    /// <summary>
    /// 使用指定帧编解码器将多条出站帧一次性连续编码至单个 <see cref="ArrayPool{T}.Shared"/> 缓冲区，支持单次 Socket 系统调用发出整批合包。
    /// </summary>
    public static int EncodeBatchPooled(
        this IPacketFrameCodec codec,
        ReadOnlySpan<OutboundFrame> frames,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey = default) =>
        codec.EncodeBatchPooled(frames, sessionSeed, options, out rentedBuffer, sessionKey, PacketDirection.ClientToServer);

    /// <summary>
    /// 使用指定帧编解码器按显式传输方向将多条出站帧连续编码至单个池化合并缓冲区。
    /// </summary>
    public static int EncodeBatchPooled(
        this IPacketFrameCodec codec,
        ReadOnlySpan<OutboundFrame> frames,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction)
    {
        var maxTotal = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            maxTotal += codec.GetMaxEncodedLength(frames[i].Payload.Length, options, sessionKey);
        }

        if (maxTotal == 0)
        {
            rentedBuffer = [];
            return 0;
        }

        rentedBuffer = ArrayPool<byte>.Shared.Rent(maxTotal);
        var offset = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            ref readonly var f = ref frames[i];
            offset += codec.EncodeToSpan(
                rentedBuffer.AsSpan(offset),
                f.ProtoId,
                f.MessageId,
                f.Payload.Span,
                sessionSeed,
                options,
                sessionKey,
                direction);
        }

        return offset;
    }
}
