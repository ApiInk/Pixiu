using System.Buffers;
using System.Runtime.CompilerServices;

namespace Pixiu.Protocol;

/// <summary>
/// 可插拔的对称流密码接口，用于对数据包负载执行原地加解密变换（零堆分配）。
/// </summary>
public interface IPacketCipher
{
    /// <summary>
    /// 使用会话种子与当前包序号对负载切片执行原地对称加密或解密变换。
    /// </summary>
    /// <param name="payload">待原地变换的负载字节切片。</param>
    /// <param name="sessionSeed">会话级随机加密种子（为 0 时通常视为跳过加密）。</param>
    /// <param name="messageId">当前数据包的消息序号，用于确保相邻数据包密钥流不同。</param>
    void Transform(Span<byte> payload, uint sessionSeed, uint messageId);
}

/// <summary>
/// 高速线性同余（LCG）异或流密码实现（与 GameOrleans 线协议 100% 兼容，零堆分配）。
/// </summary>
/// <remarks>
/// 逐包初始状态计算为 <c>sessionSeed ^ messageId</c>，每字节使用经典 LCG 参数（乘子 214013、增量 2531011）推进状态并取第 16–23 位与负载异或。
/// 适用于内网基准测试、低算力轻量混淆或兼容旧版客户端；公网高安全场景推荐在 <see cref="ProtocolOptions.AeadCipher"/> 中启用 <see cref="AesGcmPacketCipher"/>。
/// </remarks>
public sealed class LcgXorPacketCipher : IPacketCipher
{
    /// <summary>
    /// 获取无状态的全局共享单例实例。
    /// </summary>
    public static LcgXorPacketCipher Instance { get; } = new();

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Transform(Span<byte> payload, uint sessionSeed, uint messageId)
    {
        if (sessionSeed == 0 || payload.IsEmpty)
        {
            return;
        }

        var state = sessionSeed ^ messageId;
        for (var i = 0; i < payload.Length; i++)
        {
            state = unchecked(state * 214013u + 2531011u);
            payload[i] ^= (byte)((state >> 16) & 0xFF);
        }
    }
}

/// <summary>
/// 空操作透传密码器，适用于明文调试、外层已启用 TLS/DTLS 隧道或裸传输吞吐基准压测场景。
/// </summary>
public sealed class NoOpPacketCipher : IPacketCipher
{
    /// <summary>
    /// 获取无状态的全局共享单例实例。
    /// </summary>
    public static NoOpPacketCipher Instance { get; } = new();

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Transform(Span<byte> payload, uint sessionSeed, uint messageId) { }
}

/// <summary>
/// 会话级加解密上下文契约，用于向 <c>Pixiu.Protocol</c> 解码过滤器暴露会话种子与可选的 256 位 AEAD 会话密钥，而不耦合具体网关会话实现。
/// </summary>
public interface ISessionCryptoContext
{
    /// <summary>
    /// 获取当前会话协商的 32 位加密种子（同时作为 AEAD Nonce 的盐值；为 0 时表示未开启流加密）。
    /// </summary>
    uint CryptoSeed { get; }

    /// <summary>
    /// 获取可选的 256 位（32 字节）AEAD 会话密钥切片；默认返回空切片表示未启用 AEAD 模式。
    /// </summary>
    ReadOnlySpan<byte> SessionKey => ReadOnlySpan<byte>.Empty;

    /// <summary>
    /// 获取 Rekey 密钥平滑轮换过渡期的备用 32 位加密种子（无进行中的轮换时返回 0）。
    /// </summary>
    uint SecondaryCryptoSeed => 0;

    /// <summary>
    /// 获取 Rekey 密钥平滑轮换过渡期的备用 256 位 AEAD 会话密钥切片（网关侧为待激活新密钥，客户端侧为待退场旧密钥；默认空切片）。
    /// </summary>
    ReadOnlySpan<byte> SecondarySessionKey => ReadOnlySpan<byte>.Empty;

    /// <summary>当解码器使用主活动密钥成功完成 AEAD 验签解密时触发通知（用于客户端退场旧密钥等过渡清理）。</summary>
    void OnDecryptedWithPrimaryKey(ushort protoId, uint messageId) { }

    /// <summary>当解码器命中备用过渡密钥成功完成 AEAD 验签解密时触发通知（用于网关确认 <c>RekeyAck</c> 确由新密钥签名）。</summary>
    void OnDecryptedWithSecondaryKey(ushort protoId, uint messageId) { }

    /// <summary>可选的会话级缓存 <see cref="AesGcmSessionCipher"/> 主活动句柄（复用原生 AES-NI 句柄，避免热路径每包 <c>new AesGcm</c>）。</summary>
    AesGcmSessionCipher? PrimaryAeadSessionCipher => null;

    /// <summary>可选的 Rekey 过渡期备用 <see cref="AesGcmSessionCipher"/> 句柄。</summary>
    AesGcmSessionCipher? SecondaryAeadSessionCipher => null;
}

/// <summary>
/// 游戏协议编解码、安全校验与加密器行为配置选项。
/// </summary>
public sealed class ProtocolOptions
{
    /// <summary>
    /// 固定二进制数据包帧头字节长度（14 字节）。
    /// </summary>
    public const int HeaderSize = 14;

    /// <summary>
    /// 帧头总长度字段的最高位（Bit 31）压缩标志位；置 1 表示该帧负载已启用透明压缩且前 4 字节为原始未压缩长度。
    /// </summary>
    public const uint CompressedLengthFlag = 0x8000_0000u;

    /// <summary>
    /// 允许接收的单个数据包最大字节长度（包含帧头），默认 1 MB。
    /// </summary>
    public int MaxPackageLength { get; set; } = 1024 * 1024;

    /// <summary>
    /// 允许的最小合法业务协议号，低于此值的帧将被视为非法协议并断开连接，默认 100。
    /// </summary>
    public ushort MinProtoId { get; set; } = 100;

    /// <summary>
    /// 是否启用帧头 CRC32 校验和验证与计算，默认为 <see langword="true"/>。
    /// </summary>
    public bool ValidateCrc32 { get; set; } = true;

    /// <summary>
    /// 默认使用的对称流密码器，默认为 <see cref="LcgXorPacketCipher.Instance"/>。
    /// </summary>
    public IPacketCipher Cipher { get; set; } = LcgXorPacketCipher.Instance;

    /// <summary>
    /// 可选的 AEAD 认证加密器（例如 <see cref="AesGcmPacketCipher.Instance"/>）；只要会话的 <see cref="ISessionCryptoContext.SessionKey"/> 非空即自动生效并优先于 <see cref="Cipher"/>。
    /// </summary>
    public IAeadPacketCipher? AeadCipher { get; set; }

    /// <summary>
    /// 可选的透明大包载荷压缩器（例如 <see cref="BrotliPacketCompressor.Fastest"/> 或 <see cref="DeflatePacketCompressor.Fastest"/>）；
    /// 为 <see langword="null"/> 时完全禁用压缩且与旧客户端线协议 100% 比特兼容。
    /// </summary>
    public IPacketCompressor? Compressor { get; set; }

    /// <summary>
    /// 触发透明载荷压缩的最小明文负载字节阈值（默认 256 字节）；小于该阈值的高频小包自动跳过压缩。
    /// </summary>
    public int CompressionThresholdBytes { get; set; } = 256;

    /// <summary>
    /// 可插拔的外层线协议帧编解码器（默认指向基座内置的 14 字节大端固定帧头 <see cref="DefaultGamePacketFrameCodec.Instance"/>）。
    /// 外部业务若需对接不同帧头布局（如 8 字节小端精简帧头、带魔数/标志位的存量旧客户端协议或文本封装帧），替换本属性即可全链路生效。
    /// </summary>
    public IPacketFrameCodec FrameCodec { get; set; } = DefaultGamePacketFrameCodec.Instance;
}

/// <summary>
/// 基于 <see cref="ArrayPool{T}.Shared"/> 的零分配池化入站游戏数据包对象。
/// </summary>
/// <remarks>
/// 调用方在处理完该数据包后必须调用 <see cref="Dispose"/> 归还底层租借缓冲区（在标准网关管线中由 <c>GatewayServer</c> 自动回收）。
/// </remarks>
public sealed class PooledPacket : IDisposable
{
    private byte[]? _rentedBuffer;
    private int _payloadLength;

    /// <summary>
    /// 获取业务协议号。
    /// </summary>
    public ushort ProtoId { get; }

    /// <summary>
    /// 获取客户端消息序号。
    /// </summary>
    public uint MessageId { get; }

    /// <summary>
    /// 获取解密后的明文有效负载字节长度。
    /// </summary>
    public int PayloadLength => _payloadLength;

    /// <summary>
    /// 获取有效负载的只读内存视图；若数据包已释放或负载为空则返回空切片。
    /// </summary>
    public ReadOnlyMemory<byte> Payload =>
        _rentedBuffer is null ? ReadOnlyMemory<byte>.Empty : _rentedBuffer.AsMemory(0, _payloadLength);

    /// <summary>
    /// 获取有效负载的只读 Span 视图；若数据包已释放或负载为空则返回空切片。
    /// </summary>
    public ReadOnlySpan<byte> PayloadSpan =>
        _rentedBuffer is null ? ReadOnlySpan<byte>.Empty : _rentedBuffer.AsSpan(0, _payloadLength);

    /// <summary>
    /// 初始化池化游戏数据包实例。
    /// </summary>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="rentedBuffer">从 <see cref="ArrayPool{T}.Shared"/> 租借的缓冲区，空负载时为 <see langword="null"/>。</param>
    /// <param name="payloadLength">有效负载实际字节数。</param>
    public PooledPacket(ushort protoId, uint messageId, byte[]? rentedBuffer, int payloadLength)
    {
        ProtoId = protoId;
        MessageId = messageId;
        _rentedBuffer = rentedBuffer;
        _payloadLength = payloadLength;
    }

    /// <summary>
    /// 将池化负载复制为独立的托管字节数组，供需要跨异步生命周期持有数据的调用方使用。
    /// </summary>
    /// <returns>包含有效负载副本的新数组；若负载为空则返回空数组。</returns>
    public byte[] CopyPayloadToArray()
    {
        if (_payloadLength == 0 || _rentedBuffer is null)
        {
            return [];
        }

        var copy = new byte[_payloadLength];
        _rentedBuffer.AsSpan(0, _payloadLength).CopyTo(copy);
        return copy;
    }

    /// <summary>
    /// 线程安全且幂等地将底层租借数组归还至 <see cref="ArrayPool{T}.Shared"/>。
    /// </summary>
    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _rentedBuffer, null);
        _payloadLength = 0;
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>
/// 轻量级值类型出站帧描述符，专用于零分配批量合并编码（<c>GamePacketEncoder.EncodeBatchPooled</c>）。
/// </summary>
/// <param name="protoId">业务协议号。</param>
/// <param name="messageId">消息序号。</param>
/// <param name="payload">待发送的明文业务负载只读内存视图。</param>
public readonly struct OutboundFrame(ushort protoId, uint messageId, ReadOnlyMemory<byte> payload)
{
    /// <summary>
    /// 获取业务协议号。
    /// </summary>
    public ushort ProtoId { get; } = protoId;

    /// <summary>
    /// 获取消息序号。
    /// </summary>
    public uint MessageId { get; } = messageId;

    /// <summary>
    /// 获取待编码的原始负载内存视图。
    /// </summary>
    public ReadOnlyMemory<byte> Payload { get; } = payload;
}
