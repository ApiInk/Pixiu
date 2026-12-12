using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using Pixiu.Transport;

namespace Pixiu.Protocol;

/// <summary>
/// 高性能 14 字节固定帧头游戏数据包流水线过滤器，负责流式粘包/拆包、CRC32 完整性校验及负载原地解密。
/// </summary>
/// <remarks>
/// <para>客户端 ↔ 网关线协议字节布局（大端序 Big-Endian）：</para>
/// <list type="bullet">
/// <item><description><c>[0..3]</c>：<c>totalLength</c>（<see cref="int"/> BE，包含 14 字节帧头在内的整包总长度）</description></item>
/// <item><description><c>[4..5]</c>：<c>protoId</c>（<see cref="ushort"/> BE 协议号）</description></item>
/// <item><description><c>[6..9]</c>：<c>messageId</c>（<see cref="uint"/> BE 客户端递增消息序号，用于防重放与加解密盐值混入）</description></item>
/// <item><description><c>[10..13]</c>：<c>crc32</c>（<see cref="uint"/> BE，基于线上加密后负载区计算的 CRC32 校验和）</description></item>
/// <item><description><c>[14..]</c>：<c>payload</c>（明文、LCG 流加密或 AES-256-GCM 密文+16 字节认证标签）</description></item>
/// </list>
/// <para>相较传统架构的核心零分配优化：</para>
/// <list type="number">
/// <item><description>从 <see cref="ArrayPool{T}.Shared"/> 租借负载缓冲区，消除每包 <c>new byte[]</c> 造成的 GC 压力。</description></item>
/// <item><description>在解密之前先执行 CRC32 校验，安全丢弃被篡改帧的同时保持 TCP 字节流边界不错位。</description></item>
/// <item><description>基于 <see cref="Span{T}"/> 原地解密（支持 LCG-XOR 流密码与 AES-256-GCM AEAD 自动切换），网关可直接透传原始字节而无需二次 Protobuf 反序列化。</description></item>
/// </list>
/// </remarks>
public sealed class GamePacketPipelineFilter : FixedHeaderPipelineFilter<PooledPacket>
{
    private readonly ProtocolOptions _options;
    private readonly Action<ushort, uint, uint, uint>? _onCrcMismatch;
    private readonly PacketDirection _direction;

    /// <summary>
    /// 初始化 14 字节固定帧头游戏数据包解码过滤器（默认解码客户端上行 C→S 数据包）。
    /// </summary>
    /// <param name="options">协议编解码、长度上限、CRC32 校验及加密器配置选项。</param>
    /// <param name="onCrcMismatch">可选的 CRC32 校验不匹配或 AEAD 认证标签验签失败回调，参数依次为 <c>(protoId, messageId, expectedCrc, actualCrc)</c>。</param>
    public GamePacketPipelineFilter(
        ProtocolOptions options,
        Action<ushort, uint, uint, uint>? onCrcMismatch = null)
        : this(options, onCrcMismatch, PacketDirection.ClientToServer)
    {
    }

    /// <summary>
    /// 初始化指定传输方向的游戏数据包解码过滤器（网关侧传 <see cref="PacketDirection.ClientToServer"/>，客户端 SDK 传 <see cref="PacketDirection.ServerToClient"/>）。
    /// </summary>
    public GamePacketPipelineFilter(
        ProtocolOptions options,
        Action<ushort, uint, uint, uint>? onCrcMismatch,
        PacketDirection direction)
        : base(ProtocolOptions.HeaderSize, options.MaxPackageLength)
    {
        _options = options;
        _onCrcMismatch = onCrcMismatch;
        _direction = direction;
    }

    /// <summary>
    /// 从 14 字节帧头前 4 字节解析整包总长度，并换算为包体（负载区）字节长度。
    /// </summary>
    /// <param name="buffer">包含完整帧头的输入字节序列。</param>
    /// <returns>不含 14 字节帧头的负载区字节长度。</returns>
    protected override int GetBodyLengthFromHeader(ref ReadOnlySequence<byte> buffer)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        buffer.Slice(0, 4).CopyTo(lenBytes);
        var rawLen = BinaryPrimitives.ReadUInt32BigEndian(lenBytes);
        var totalLength = (int)(rawLen & ~ProtocolOptions.CompressedLengthFlag);
        return totalLength - ProtocolOptions.HeaderSize;
    }

    /// <summary>
    /// 将一个完整的线协议帧解码为池化 <see cref="PooledPacket"/>，依次执行协议号范围检查、CRC32 校验、会话密钥解密以及可选大包透明解压。
    /// </summary>
    /// <param name="buffer">包含完整单帧（帧头 + 负载）的只读字节序列。</param>
    /// <returns>解码且校验通过时返回池化数据包；若 CRC32 或 AEAD 验签失败则返回 <see langword="null"/>（不破坏流对齐）。</returns>
    protected override PooledPacket? DecodePackage(ref ReadOnlySequence<byte> buffer)
    {
        Span<byte> header = stackalloc byte[ProtocolOptions.HeaderSize];
        buffer.Slice(0, ProtocolOptions.HeaderSize).CopyTo(header);

        var rawLen = BinaryPrimitives.ReadUInt32BigEndian(header[0..4]);
        var isCompressed = (rawLen & ProtocolOptions.CompressedLengthFlag) != 0;
        var totalLength = (int)(rawLen & ~ProtocolOptions.CompressedLengthFlag);
        var protoId = BinaryPrimitives.ReadUInt16BigEndian(header[4..6]);
        var messageId = BinaryPrimitives.ReadUInt32BigEndian(header[6..10]);
        var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(header[10..14]);

        if (protoId < _options.MinProtoId)
        {
            throw new ProtocolViolationException($"Invalid protoId {protoId} (< {_options.MinProtoId}).");
        }

        var bodyLength = totalLength - ProtocolOptions.HeaderSize;
        if (bodyLength == 0)
        {
            return new PooledPacket(protoId, messageId, null, 0);
        }

        var rented = ArrayPool<byte>.Shared.Rent(bodyLength);
        try
        {
            var bodySpan = rented.AsSpan(0, bodyLength);
            buffer.Slice(ProtocolOptions.HeaderSize, bodyLength).CopyTo(bodySpan);

            if (_options.ValidateCrc32)
            {
                var actualCrc = Crc32.HashToUInt32(bodySpan);
                if (actualCrc != expectedCrc)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    _onCrcMismatch?.Invoke(protoId, messageId, expectedCrc, actualCrc);
                    return null;
                }
            }

            var plainLen = bodyLength;
            if (Context is ISessionCryptoContext crypto)
            {
                var sessionKey = crypto.SessionKey;
                var primarySeed = crypto.CryptoSeed;
                if (_options.AeadCipher is not null && !sessionKey.IsEmpty)
                {
                    plainLen = bodyLength - _options.AeadCipher.TagSize;
                    if (plainLen < 0)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                        _onCrcMismatch?.Invoke(protoId, messageId, expectedCrc, 0);
                        return null;
                    }

                    var secondaryKey = crypto.SecondarySessionKey;
                    var primaryCached = _options.AeadCipher is AesGcmPacketCipher ? crypto.PrimaryAeadSessionCipher : null;
                    var secondaryCached = _options.AeadCipher is AesGcmPacketCipher ? crypto.SecondaryAeadSessionCipher : null;
                    if (secondaryKey.IsEmpty)
                    {
                        // 热路径（99.9999% 稳态帧）：无 Rekey 过渡密钥时原地零拷贝解密，优先复用会话级 AesGcm 原生句柄
                        var decrypted = primaryCached is not null
                            ? primaryCached.TryDecrypt(primarySeed, protoId, messageId, bodySpan, bodySpan[..plainLen], _direction)
                            : _options.AeadCipher.TryDecrypt(sessionKey, primarySeed, protoId, messageId, bodySpan, bodySpan[..plainLen], _direction);
                        if (!decrypted)
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                            _onCrcMismatch?.Invoke(protoId, messageId, expectedCrc, 0);
                            return null;
                        }

                        crypto.OnDecryptedWithPrimaryKey(protoId, messageId);
                    }
                    else
                    {
                        // Rekey 平滑轮换过渡窗口：写入独立明文缓冲避免首次尝试验签失败清零密文区，再尝试备用过渡密钥
                        var secondarySeed = crypto.SecondaryCryptoSeed;
                        var plainScratch = plainLen > 0 ? ArrayPool<byte>.Shared.Rent(plainLen) : Array.Empty<byte>();
                        try
                        {
                            var plainDst = plainLen > 0 ? plainScratch.AsSpan(0, plainLen) : Span<byte>.Empty;
                            var primaryOk = primaryCached is not null
                                ? primaryCached.TryDecrypt(primarySeed, protoId, messageId, bodySpan, plainDst, _direction)
                                : _options.AeadCipher.TryDecrypt(sessionKey, primarySeed, protoId, messageId, bodySpan, plainDst, _direction);
                            if (primaryOk)
                            {
                                plainDst.CopyTo(bodySpan[..plainLen]);
                                crypto.OnDecryptedWithPrimaryKey(protoId, messageId);
                            }
                            else if (secondaryCached is not null
                                         ? secondaryCached.TryDecrypt(secondarySeed, protoId, messageId, bodySpan, plainDst, _direction)
                                         : _options.AeadCipher.TryDecrypt(secondaryKey, secondarySeed, protoId, messageId, bodySpan, plainDst, _direction))
                            {
                                plainDst.CopyTo(bodySpan[..plainLen]);
                                crypto.OnDecryptedWithSecondaryKey(protoId, messageId);
                            }
                            else
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                                _onCrcMismatch?.Invoke(protoId, messageId, expectedCrc, 0);
                                return null;
                            }
                        }
                        finally
                        {
                            if (plainScratch.Length > 0)
                            {
                                ArrayPool<byte>.Shared.Return(plainScratch);
                            }
                        }
                    }
                }
                else if (primarySeed != 0)
                {
                    _options.Cipher.Transform(bodySpan, primarySeed, messageId);
                }
            }

            if (isCompressed)
            {
                if (_options.Compressor is null || plainLen < 4)
                {
                    throw new ProtocolViolationException("Compressed packet received but no valid Compressor is configured.");
                }

                var uncompressedLen = BinaryPrimitives.ReadInt32BigEndian(rented.AsSpan(0, 4));
                if (uncompressedLen <= 0 || uncompressedLen > _options.MaxPackageLength)
                {
                    throw new ProtocolViolationException($"Invalid decompressed payload length {uncompressedLen} (Zip-Bomb guard limit={_options.MaxPackageLength}).");
                }

                var decompBuf = ArrayPool<byte>.Shared.Rent(uncompressedLen);
                if (!_options.Compressor.TryDecompress(rented.AsSpan(4, plainLen - 4), decompBuf.AsSpan(0, uncompressedLen), out var actualLen) ||
                    actualLen != uncompressedLen)
                {
                    ArrayPool<byte>.Shared.Return(decompBuf);
                    throw new ProtocolViolationException("Failed to decompress packet payload.");
                }

                ArrayPool<byte>.Shared.Return(rented);
                return new PooledPacket(protoId, messageId, decompBuf, actualLen);
            }

            return new PooledPacket(protoId, messageId, rented, plainLen);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }
}

/// <summary>
/// 单遍零拷贝出站游戏数据包编码器。
/// </summary>
/// <remarks>
/// 直接将 14 字节大端序帧头、加密后负载（支持 AES-256-GCM AEAD 或 LCG-XOR 流加密）及 CRC32 校验和写入目标 <see cref="Span{T}"/> 或 <see cref="IBufferWriter{T}"/>，全程无中间临时缓冲区分配。
/// </remarks>
public static class GamePacketEncoder
{
    /// <summary>
    /// 将单条游戏数据包直接编码并加密写入调用方提供的目标字节切片中。
    /// </summary>
    /// <param name="destination">目标写入切片，其长度必须不少于整包线协议长度（14 字节帧头 + 负载 + 可选 AEAD 标签长度）。</param>
    /// <param name="protoId">业务协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="payload">原始明文业务负载。</param>
    /// <param name="sessionSeed">会话加密种子（在 AEAD 模式下同时作为 Nonce 的 32 位盐值，在流密码模式下作为密钥流种子，0 表示不加密）。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="sessionKey">可选的 256 位 AEAD 会话密钥；当非空且配置了 <see cref="ProtocolOptions.AeadCipher"/> 且负载非空时自动启用 AEAD 加密。</param>
    /// <returns>实际写入目标切片的线协议总字节数。</returns>
    public static int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default) =>
        EncodeToSpan(destination, protoId, messageId, payload, sessionSeed, options, sessionKey, PacketDirection.ClientToServer);

    /// <summary>
    /// 将单条游戏数据包按显式传输方向（C→S / S→C）编码并加密写入目标字节切片中（支持可选的会话级缓存 <see cref="AesGcmSessionCipher"/> 避免每包重建原生句柄）。
    /// </summary>
    public static int EncodeToSpan(
        Span<byte> destination,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction,
        AesGcmSessionCipher? cachedAesGcm = null)
    {
        byte[]? rentedCompBuf = null;
        var isCompressed = false;
        var effectivePayload = payload;

        // 透明大包压缩：仅当达到阈值且压缩后（含 4 字节原始长度前缀）严格变小时才启用，避免小包负优化
        if (options.Compressor is not null && payload.Length >= Math.Max(16, options.CompressionThresholdBytes))
        {
            rentedCompBuf = ArrayPool<byte>.Shared.Rent(payload.Length);
            if (options.Compressor.TryCompress(payload, rentedCompBuf.AsSpan(4, payload.Length - 4), out var compLen) &&
                compLen > 0 && compLen + 4 < payload.Length)
            {
                BinaryPrimitives.WriteInt32BigEndian(rentedCompBuf.AsSpan(0, 4), payload.Length);
                effectivePayload = rentedCompBuf.AsSpan(0, compLen + 4);
                isCompressed = true;
            }
        }

        try
        {
            var useAead = options.AeadCipher is not null && !sessionKey.IsEmpty && effectivePayload.Length > 0;
            var wireBodyLen = useAead ? effectivePayload.Length + options.AeadCipher!.TagSize : effectivePayload.Length;
            var totalLen = ProtocolOptions.HeaderSize + wireBodyLen;

            if (destination.Length < totalLen)
            {
                throw new ArgumentException($"Destination span too small: {destination.Length} < {totalLen}.", nameof(destination));
            }

            var lengthHeader = isCompressed
                ? ((uint)totalLen | ProtocolOptions.CompressedLengthFlag)
                : (uint)totalLen;
            BinaryPrimitives.WriteUInt32BigEndian(destination[0..4], lengthHeader);
            BinaryPrimitives.WriteUInt16BigEndian(destination[4..6], protoId);
            BinaryPrimitives.WriteUInt32BigEndian(destination[6..10], messageId);

            if (wireBodyLen == 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(destination[10..14], 0u);
                return totalLen;
            }

            var bodyDest = destination.Slice(ProtocolOptions.HeaderSize, wireBodyLen);
            if (useAead)
            {
                if (cachedAesGcm is not null && options.AeadCipher is AesGcmPacketCipher)
                {
                    cachedAesGcm.Encrypt(sessionSeed, protoId, messageId, effectivePayload, bodyDest, direction);
                }
                else
                {
                    options.AeadCipher!.Encrypt(sessionKey, sessionSeed, protoId, messageId, effectivePayload, bodyDest, direction);
                }
            }
            else
            {
                effectivePayload.CopyTo(bodyDest);
                if (sessionSeed != 0)
                {
                    options.Cipher.Transform(bodyDest, sessionSeed, messageId);
                }
            }

            var crc = options.ValidateCrc32 ? Crc32.HashToUInt32(bodyDest) : 0u;
            BinaryPrimitives.WriteUInt32BigEndian(destination[10..14], crc);
            return totalLen;
        }
        finally
        {
            if (rentedCompBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedCompBuf);
            }
        }
    }

    /// <summary>
    /// 将单条游戏数据包直接编码写入 <see cref="IBufferWriter{T}"/> 并推进写游标。
    /// </summary>
    /// <param name="writer">目标缓冲区写入器。</param>
    /// <param name="protoId">业务协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="payload">原始明文业务负载。</param>
    /// <param name="sessionSeed">会话加密种子或 AEAD 盐值。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="sessionKey">可选的 256 位 AEAD 会话密钥。</param>
    /// <returns>实际写入的线协议总字节数。</returns>
    public static int Encode(
        IBufferWriter<byte> writer,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        ReadOnlySpan<byte> sessionKey = default)
    {
        var useAead = options.AeadCipher is not null && !sessionKey.IsEmpty && payload.Length > 0;
        var maxLen = ProtocolOptions.HeaderSize + payload.Length + (useAead ? options.AeadCipher!.TagSize : 0);
        var span = writer.GetSpan(maxLen);
        var actualLen = EncodeToSpan(span, protoId, messageId, payload, sessionSeed, options, sessionKey);
        writer.Advance(actualLen);
        return actualLen;
    }

    /// <summary>
    /// 将单条数据包编码到按精确长度从 <see cref="ArrayPool{T}.Shared"/> 租借的缓冲区中。
    /// </summary>
    /// <param name="protoId">业务协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="payload">原始明文业务负载。</param>
    /// <param name="sessionSeed">会话加密种子或 AEAD 盐值。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="rentedBuffer">输出租借到的字节数组；调用方在发送完毕后必须归还至 <see cref="ArrayPool{T}.Shared"/>。</param>
    /// <param name="sessionKey">可选的 256 位 AEAD 会话密钥。</param>
    /// <returns>有效线协议字节长度。</returns>
    public static int EncodeSinglePooled(
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey = default) =>
        EncodeSinglePooled(protoId, messageId, payload, sessionSeed, options, out rentedBuffer, sessionKey, PacketDirection.ClientToServer);

    /// <summary>
    /// 将单条数据包按显式传输方向编码到从 <see cref="ArrayPool{T}.Shared"/> 租借的缓冲区中（支持会话级缓存 <see cref="AesGcmSessionCipher"/>）。
    /// </summary>
    public static int EncodeSinglePooled(
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction,
        AesGcmSessionCipher? cachedAesGcm = null)
    {
        var useAead = options.AeadCipher is not null && !sessionKey.IsEmpty && payload.Length > 0;
        var totalLen = ProtocolOptions.HeaderSize + payload.Length + (useAead ? options.AeadCipher!.TagSize : 0);
        rentedBuffer = ArrayPool<byte>.Shared.Rent(totalLen);
        return EncodeToSpan(rentedBuffer.AsSpan(0, totalLen), protoId, messageId, payload, sessionSeed, options, sessionKey, direction, cachedAesGcm);
    }

    /// <summary>
    /// 将多条出站帧一次性连续编码到单个按精确总大小租借的 <see cref="ArrayPool{T}.Shared"/> 缓冲区中。
    /// </summary>
    /// <param name="frames">待批量合并编码的出站帧切片。</param>
    /// <param name="sessionSeed">会话加密种子或 AEAD 盐值。</param>
    /// <param name="options">协议编解码与加密配置选项。</param>
    /// <param name="rentedBuffer">输出租借到的合并发送缓冲区；当返回值大于 0 时调用方必须将其归还至 <see cref="ArrayPool{T}.Shared"/>。</param>
    /// <param name="sessionKey">可选的 256 位 AEAD 会话密钥。</param>
    /// <returns>整批编码后的有效总字节数；若帧列表为空则返回 0。</returns>
    /// <remarks>
    /// 先预计算整批精确字节长度再一次租借，使底层 Socket 可通过单次系统调用发出整批数据，同时彻底避免动态扩容写入器（如 <c>ArrayBufferWriter</c>）翻倍分配落入 LOH 大对象堆。
    /// </remarks>
    public static int EncodeBatchPooled(
        ReadOnlySpan<OutboundFrame> frames,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey = default) =>
        EncodeBatchPooled(frames, sessionSeed, options, out rentedBuffer, sessionKey, PacketDirection.ClientToServer);

    /// <summary>
    /// 将多条出站帧按显式传输方向（通常为 <see cref="PacketDirection.ServerToClient"/>）连续编码至池化合并缓冲区中（支持会话级缓存 <see cref="AesGcmSessionCipher"/>）。
    /// </summary>
    public static int EncodeBatchPooled(
        ReadOnlySpan<OutboundFrame> frames,
        uint sessionSeed,
        ProtocolOptions options,
        out byte[] rentedBuffer,
        ReadOnlySpan<byte> sessionKey,
        PacketDirection direction,
        AesGcmSessionCipher? cachedAesGcm = null)
    {
        var aeadTag = options.AeadCipher is not null && !sessionKey.IsEmpty ? options.AeadCipher.TagSize : 0;
        var totalBytes = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            var pLen = frames[i].Payload.Length;
            totalBytes += ProtocolOptions.HeaderSize + pLen + (pLen > 0 ? aeadTag : 0);
        }

        if (totalBytes == 0)
        {
            rentedBuffer = [];
            return 0;
        }

        rentedBuffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        var offset = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            ref readonly var f = ref frames[i];
            offset += EncodeToSpan(
                rentedBuffer.AsSpan(offset),
                f.ProtoId,
                f.MessageId,
                f.Payload.Span,
                sessionSeed,
                options,
                sessionKey,
                direction,
                cachedAesGcm);
        }

        return offset;
    }
}
