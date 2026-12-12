using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Pixiu.Protocol;

/// <summary>
/// 数据包加密方向标识，用于在 AES-GCM Nonce 中隔离客户端上行与服务端下行密码域，彻底消除双向同序号撞 Nonce 风险。
/// </summary>
public enum PacketDirection : byte
{
    /// <summary>客户端发往网关（C→S），Nonce 域分隔符为 <c>0x4158</c>（<c>"AX"</c>）。</summary>
    ClientToServer = 0,

    /// <summary>网关或服务端发往客户端（S→C），Nonce 域分隔符为 <c>0x4159</c>（<c>"AY"</c>）。</summary>
    ServerToClient = 1,
}

/// <summary>
/// 面向公网安全传输的可插拔 AEAD（带关联数据的认证加密）数据包密码器接口。
/// </summary>
/// <remarks>
/// 同时保障数据包负载的机密性与完整性，并将关键帧头元数据（<c>ProtoId</c>、<c>MessageId</c>）作为关联认证数据（AAD）与密文密码学绑定，防止任何针对包头的篡改或跨协议重放。
/// </remarks>
public interface IAeadPacketCipher
{
    /// <summary>
    /// 获取认证标签（Authentication Tag）的固定字节长度（例如 AES-GCM 为 16 字节）。
    /// </summary>
    int TagSize { get; }

    /// <summary>
    /// 对明文负载执行认证加密，并将密文与认证标签连续写入目标切片。
    /// </summary>
    /// <param name="sessionKey">会话级对称加密密钥。</param>
    /// <param name="sessionSalt">32 位会话随机盐值，用于构造每包唯一 Nonce。</param>
    /// <param name="protoId">协议号，同时参与 Nonce 与 AAD 绑定。</param>
    /// <param name="messageId">单调递增的消息序号，确保同一会话内 Nonce 永不复用。</param>
    /// <param name="plaintext">原始明文负载切片。</param>
    /// <param name="ciphertextAndTag">输出缓冲区切片，长度必须不少于 <c>plaintext.Length + TagSize</c>。</param>
    void Encrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertextAndTag);

    /// <summary>
    /// 校验认证标签并将密文解密还原为明文。
    /// </summary>
    /// <param name="sessionKey">会话级对称加密密钥。</param>
    /// <param name="sessionSalt">32 位会话随机盐值。</param>
    /// <param name="protoId">协议号（必须与加密时一致，否则 AAD 校验失败）。</param>
    /// <param name="messageId">消息序号（必须与加密时一致，否则 Nonce/AAD 校验失败）。</param>
    /// <param name="ciphertextAndTag">输入的连续密文与尾部认证标签切片。</param>
    /// <param name="plaintext">输出明文缓冲区切片，长度必须不少于 <c>ciphertextAndTag.Length - TagSize</c>。</param>
    /// <returns>若认证标签验证通过且解密成功返回 <see langword="true"/>；若数据被篡改、截断或密钥不匹配则返回 <see langword="false"/>。</returns>
    bool TryDecrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> ciphertextAndTag,
        Span<byte> plaintext);

    /// <summary>
    /// 按显式传输方向（C→S / S→C）执行认证加密；自定义实现未覆写时默认回落至 6 参数重载。
    /// </summary>
    void Encrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertextAndTag,
        PacketDirection direction) =>
        Encrypt(sessionKey, sessionSalt, protoId, messageId, plaintext, ciphertextAndTag);

    /// <summary>
    /// 按显式传输方向（C→S / S→C）校验认证标签并解密；自定义实现未覆写时默认回落至 6 参数重载。
    /// </summary>
    bool TryDecrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> ciphertextAndTag,
        Span<byte> plaintext,
        PacketDirection direction) =>
        TryDecrypt(sessionKey, sessionSalt, protoId, messageId, ciphertextAndTag, plaintext);
}

/// <summary>
/// 硬件 AES-NI 加速的 AES-256-GCM AEAD 数据包密码器（100% NativeAOT 兼容，零反射）。
/// </summary>
/// <remarks>
/// <para>密码学构造规范（全部多字节字段均采用大端序 Big-Endian）：</para>
/// <list type="bullet">
/// <item><description><c>Nonce</c>（12 字节）：<c>[0..4] sessionSalt BE | [4..6] protoId BE | [6..8] 方向域分隔符 (C→S 为 0x4158 "AX" / S→C 为 0x4159 "AY") | [8..12] messageId BE</c>。</description></item>
/// <item><description><c>AAD</c>（6 字节）：<c>[0..2] protoId BE | [2..6] messageId BE</c>，将协议头字段密码学绑定至密文。</description></item>
/// <item><description><c>Tag</c>（16 字节）：紧跟在密文之后输出。</description></item>
/// </list>
/// 若同一会话存在极高吞吐加解密需求，推荐使用 <see cref="AesGcmSessionCipher"/> 缓存会话级硬件 AES 句柄以消除每包原生句柄创建开销。
/// </remarks>
public sealed class AesGcmPacketCipher : IAeadPacketCipher
{
    /// <summary>
    /// AES-256 对称密钥长度（32 字节 / 256 位）。
    /// </summary>
    public const int KeyBytes = 32;

    /// <summary>
    /// AES-GCM 标准初始化向量（Nonce）长度（12 字节 / 96 位）。
    /// </summary>
    public const int NonceBytes = 12;

    /// <summary>
    /// AES-GCM 认证标签（Tag）长度（16 字节 / 128 位）。
    /// </summary>
    public const int AuthTagBytes = 16;

    /// <summary>
    /// 获取无状态的全局共享单例实例。
    /// </summary>
    public static AesGcmPacketCipher Instance { get; } = new();

    /// <inheritdoc />
    public int TagSize => AuthTagBytes;

    /// <inheritdoc />
    public void Encrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertextAndTag) =>
        Encrypt(sessionKey, sessionSalt, protoId, messageId, plaintext, ciphertextAndTag, PacketDirection.ClientToServer);

    /// <summary>
    /// 按指定数据包方向构造防撞域 Nonce（<c>0x4158</c>/<c>0x4159</c>）并执行 AES-256-GCM 认证加密。
    /// </summary>
    public void Encrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertextAndTag,
        PacketDirection direction)
    {
        Span<byte> nonce = stackalloc byte[NonceBytes];
        Span<byte> aad = stackalloc byte[6];
        BuildNonceAndAad(sessionSalt, protoId, messageId, direction, nonce, aad);

        using var aes = new AesGcm(sessionKey, AuthTagBytes);
        var ciphertext = ciphertextAndTag[..plaintext.Length];
        var tag = ciphertextAndTag.Slice(plaintext.Length, AuthTagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
    }

    /// <inheritdoc />
    public bool TryDecrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> ciphertextAndTag,
        Span<byte> plaintext) =>
        TryDecrypt(sessionKey, sessionSalt, protoId, messageId, ciphertextAndTag, plaintext, PacketDirection.ClientToServer);

    /// <summary>
    /// 按指定数据包方向构造防撞域 Nonce（<c>0x4158</c>/<c>0x4159</c>）并执行 AES-256-GCM 验签解密。
    /// </summary>
    public bool TryDecrypt(
        ReadOnlySpan<byte> sessionKey,
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> ciphertextAndTag,
        Span<byte> plaintext,
        PacketDirection direction)
    {
        if (ciphertextAndTag.Length < AuthTagBytes)
        {
            return false;
        }

        var cipherLen = ciphertextAndTag.Length - AuthTagBytes;
        if (plaintext.Length < cipherLen)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[NonceBytes];
        Span<byte> aad = stackalloc byte[6];
        BuildNonceAndAad(sessionSalt, protoId, messageId, direction, nonce, aad);

        try
        {
            using var aes = new AesGcm(sessionKey, AuthTagBytes);
            var ciphertext = ciphertextAndTag[..cipherLen];
            var tag = ciphertextAndTag.Slice(cipherLen, AuthTagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext[..cipherLen], aad);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BuildNonceAndAad(
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        PacketDirection direction,
        Span<byte> nonce,
        Span<byte> aad)
    {
        BinaryPrimitives.WriteUInt32BigEndian(nonce[0..4], sessionSalt);
        BinaryPrimitives.WriteUInt16BigEndian(nonce[4..6], protoId);
        BinaryPrimitives.WriteUInt16BigEndian(
            nonce[6..8],
            direction == PacketDirection.ServerToClient ? (ushort)0x4159 : (ushort)0x4158);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..12], messageId);

        BinaryPrimitives.WriteUInt16BigEndian(aad[0..2], protoId);
        BinaryPrimitives.WriteUInt32BigEndian(aad[2..6], messageId);
    }

    /// <summary>
    /// 使用密码学安全随机数生成器（CSPRNG）生成一把全新的 256 位随机会话密钥。
    /// </summary>
    /// <returns>长度为 32 字节的随机密钥数组。</returns>
    public static byte[] GenerateRandomKey()
    {
        var key = new byte[KeyBytes];
        RandomNumberGenerator.Fill(key);
        return key;
    }

    /// <summary>
    /// 使用 HKDF-SHA256 从共享秘密（例如 ECDH 密钥交换输出或服务端鉴权密钥）派生一把 256 位会话密钥。
    /// </summary>
    /// <param name="sharedSecret">原始共享密钥材料（IKM）。</param>
    /// <param name="salt">随机盐值（例如登录握手随机数或角色会话盐）。</param>
    /// <returns>派生出的 32 字节会话密钥（上下文 info 绑定为 <c>"Pixiu.SessionKey.v1"</c>）。</returns>
    public static byte[] DeriveSessionKey(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> salt)
    {
        var key = new byte[KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, key, salt, "Pixiu.SessionKey.v1"u8);
        return key;
    }

    internal static void BuildNonceAndAadShared(
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        PacketDirection direction,
        Span<byte> nonce,
        Span<byte> aad) => BuildNonceAndAad(sessionSalt, protoId, messageId, direction, nonce, aad);
}

/// <summary>
/// 会话级缓存的 AES-256-GCM AEAD 密码器，在会话生命周期内复用硬件 AES-NI 原生句柄（全双工线程安全）。
/// </summary>
/// <remarks>
/// 彻底消除每包创建与销毁 Windows CNG / Linux OpenSSL 句柄的开销，实现热路径零堆分配与 5–10 倍更高的加解密吞吐性能。
/// 加密与解密分别持有独立的底层 <see cref="AesGcm"/> 句柄与轻量 <see cref="Lock"/>，
/// 既保证全双工收发零互斥竞争，又严格满足 Linux OpenSSL 3 下单个 <see cref="AesGcm"/> 实例不可并发调用的线程安全约束。
/// 线协议 Nonce 与 AAD 构造规则与 <see cref="AesGcmPacketCipher"/> 完全一致。
/// </remarks>
public sealed class AesGcmSessionCipher : IDisposable
{
    private readonly AesGcm _encryptAes;
    private readonly AesGcm _decryptAes;
    private readonly Lock _encryptLock = new();
    private readonly Lock _decryptLock = new();

    /// <summary>
    /// 使用指定的 256 位会话密钥初始化并缓存独立的加密/解密底层 <see cref="AesGcm"/> 实例。
    /// </summary>
    /// <param name="sessionKey">32 字节 AES-256 会话密钥。</param>
    public AesGcmSessionCipher(ReadOnlySpan<byte> sessionKey)
    {
        _encryptAes = new AesGcm(sessionKey, AesGcmPacketCipher.AuthTagBytes);
        try
        {
            _decryptAes = new AesGcm(sessionKey, AesGcmPacketCipher.AuthTagBytes);
        }
        catch
        {
            _encryptAes.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 使用缓存的硬件 AES-GCM 句柄执行零分配认证加密（线程安全；默认按 <see cref="PacketDirection.ClientToServer"/> 方向构造 Nonce）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Encrypt(
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertextAndTag,
        PacketDirection direction = PacketDirection.ClientToServer)
    {
        Span<byte> nonce = stackalloc byte[AesGcmPacketCipher.NonceBytes];
        Span<byte> aad = stackalloc byte[6];
        AesGcmPacketCipher.BuildNonceAndAadShared(sessionSalt, protoId, messageId, direction, nonce, aad);
        var ciphertext = ciphertextAndTag[..plaintext.Length];
        var tag = ciphertextAndTag.Slice(plaintext.Length, AesGcmPacketCipher.AuthTagBytes);
        lock (_encryptLock)
        {
            _encryptAes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }
    }

    /// <summary>
    /// 使用缓存的硬件 AES-GCM 句柄执行零分配认证解密与标签校验（线程安全；默认按 <see cref="PacketDirection.ClientToServer"/> 方向构造 Nonce）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDecrypt(
        uint sessionSalt,
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> ciphertextAndTag,
        Span<byte> plaintext,
        PacketDirection direction = PacketDirection.ClientToServer)
    {
        if (ciphertextAndTag.Length < AesGcmPacketCipher.AuthTagBytes) return false;
        var cipherLen = ciphertextAndTag.Length - AesGcmPacketCipher.AuthTagBytes;
        if (plaintext.Length < cipherLen) return false;

        Span<byte> nonce = stackalloc byte[AesGcmPacketCipher.NonceBytes];
        Span<byte> aad = stackalloc byte[6];
        AesGcmPacketCipher.BuildNonceAndAadShared(sessionSalt, protoId, messageId, direction, nonce, aad);
        var ciphertext = ciphertextAndTag[..cipherLen];
        var tag = ciphertextAndTag.Slice(cipherLen, AesGcmPacketCipher.AuthTagBytes);
        var plainSlice = plaintext[..cipherLen];
        try
        {
            lock (_decryptLock)
            {
                _decryptAes.Decrypt(nonce, ciphertext, tag, plainSlice, aad);
            }
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// 释放缓存的底层原生 <see cref="AesGcm"/> 密码学句柄。
    /// </summary>
    public void Dispose()
    {
        lock (_encryptLock)
        {
            _encryptAes.Dispose();
        }
        lock (_decryptLock)
        {
            _decryptAes.Dispose();
        }
    }
}

/// <summary>
/// 遵循 RFC 6479 思路的零分配 64 位防重放滑动窗口（Anti-Replay Sliding Window）。
/// </summary>
/// <remarks>
/// 仅需一个 64 位最大序号 <c>_maxSeq</c> 与一个 64 位位图 <c>_bitmap</c>，在 O(1) 时间（约 2 纳秒）内即可完成防重放判定：
/// <list type="bullet">
/// <item><description>容忍网络乱序：允许在当前最高序号回溯 64 个序号范围内的未出现数据包乱序到达。</description></item>
/// <item><description>拒绝重放与过期：序号为 0、已在位图中标记过（重复重放）或落后最高序号达到 64 及以上的陈旧数据包均被立即拒绝。</description></item>
/// </list>
/// </remarks>
public struct ReplayWindow64
{
    private ulong _maxSeq;
    private ulong _bitmap;
    private bool _initialized;

    /// <summary>
    /// 获取当前滑动窗口已接受的最大合法数据包序号。
    /// </summary>
    public readonly ulong MaxSequence => _maxSeq;

    /// <summary>
    /// 校验并尝试接纳指定序号的数据包；若合法则同步更新滑动窗口位图。
    /// </summary>
    /// <param name="sequence">数据包携带的单调序号（必须大于 0）。</param>
    /// <returns>若该序号有效且此前未出现过返回 <see langword="true"/>；若为 0、重复重放或超出窗口下界则返回 <see langword="false"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAccept(ulong sequence)
    {
        if (sequence == 0)
        {
            return false;
        }

        if (!_initialized)
        {
            _initialized = true;
            _maxSeq = sequence;
            _bitmap = 1UL;
            return true;
        }

        if (sequence > _maxSeq)
        {
            var shift = sequence - _maxSeq;
            _bitmap = shift >= 64 ? 1UL : (_bitmap << (int)shift) | 1UL;
            _maxSeq = sequence;
            return true;
        }

        var delta = _maxSeq - sequence;
        if (delta >= 64)
        {
            return false; // 序号过旧，已跌出 64 位滑动窗口下界
        }

        var mask = 1UL << (int)delta;
        if ((_bitmap & mask) != 0)
        {
            return false; // 命中已接收位图，判定为重复重放攻击
        }

        _bitmap |= mask;
        return true;
    }

    /// <summary>
    /// 重置滑动窗口状态至未初始化状态（通常用于会话彻底重建或测试复用）。
    /// </summary>
    public void Reset()
    {
        _maxSeq = 0;
        _bitmap = 0;
        _initialized = false;
    }
}
