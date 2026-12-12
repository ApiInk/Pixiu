using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Pixiu.Protocol;

/// <summary>
/// 由外部登录服（HTTPS 账号鉴权服务）签发、交由客户端在网关 <c>AuthReq</c> 握手时出示的零反射二进制身份票据声明。
/// </summary>
/// <param name="PlayerId">账号全局唯一标识。</param>
/// <param name="RoleId">登录角色全局唯一标识。</param>
/// <param name="IssuedAtUnixMs">票据签发 UTC 毫秒时间戳。</param>
/// <param name="ExpiresAtUnixMs">票据过期 UTC 毫秒时间戳。</param>
/// <param name="Nonce">16 字节密码学随机一次性防重放标识（为 <see langword="null"/> 或空时在签发阶段自动生成）。</param>
/// <param name="InitialSceneId">初始进入的战斗场景实例 ID。</param>
/// <param name="InitialBattleNodeId">初始分配的战斗节点标识。</param>
/// <param name="InitialSceneKey">初始场景逻辑键。</param>
public sealed record PixiuAuthTicket(
    long PlayerId,
    long RoleId,
    long IssuedAtUnixMs,
    long ExpiresAtUnixMs,
    byte[]? Nonce = null,
    long InitialSceneId = 100001,
    string InitialBattleNodeId = "battle-1",
    string InitialSceneKey = "default:1:1");

/// <summary>
/// 零反射、100% NativeAOT 兼容的 <see cref="PixiuAuthTicket"/> 二进制编码、<c>HMAC-SHA256</c> 常量时间验签及 <c>ECDH (NIST P-256) + HKDF-SHA256</c> 前向安全会话密钥协商原语。
/// </summary>
public static class PixiuSecurityPrimitives
{
    /// <summary>票据二进制魔数 <c>"PX"</c> (<c>0x5058</c>)。</summary>
    public const ushort TicketMagic = 0x5058;

    /// <summary>票据二进制线格式版本号。</summary>
    public const byte TicketVersion = 1;

    /// <summary>最小允许的 HMAC 共享密钥字节长度（32 字节 = 256 位）。</summary>
    public const int MinHmacKeyBytes = 32;

    /// <summary>防重放随机 Nonce 固定字节长度（16 字节 = 128 位）。</summary>
    public const int NonceBytes = 16;

    /// <summary>HMAC-SHA256 认证标签长度（32 字节）。</summary>
    public const int HmacTagBytes = 32;

    /// <summary>NIST P-256 未压缩椭圆曲线公钥原始坐标 <c>(Qx || Qy)</c> 字节长度（64 字节）。</summary>
    public const int P256PublicKeyBytes = 64;

    /// <summary>会话透明 Rekey 密钥轮换随机盐值固定字节长度（16 字节 = 128 位）。</summary>
    public const int RekeySaltBytes = 16;

    private const byte FlagHasBoundEcdhKey = 0x01;
    private const byte TrailerMagic0 = 0xEC;
    private const byte TrailerMagic1 = 0x40;
    private static ReadOnlySpan<byte> HkdfInfoTag => "Pixiu-ECDH-P256-AES256GCM-v1"u8;
    private static ReadOnlySpan<byte> RekeyHkdfInfoPrefix => "Pixiu-Rekey-AES256GCM-v1"u8;

    /// <summary>
    /// 由登录鉴权服务调用：使用共享 256 位 <paramref name="hmacSecretKey"/> 对票据声明（及可选绑定的客户端临时 ECDH 公钥）执行二进制编码与 <c>HMAC-SHA256</c> 签名。
    /// </summary>
    /// <param name="hmacSecretKey">登录服与边缘网关共享的至少 32 字节高熵密钥。</param>
    /// <param name="ticket">待签发的身份与初始路由声明。</param>
    /// <param name="boundClientEcdhPublicKey">可选的客户端 64 字节 P-256 临时公钥；传入后将直接纳入 HMAC 签名保护范围，彻底阻断非 TLS 链路上的主动中间人替换公钥。</param>
    public static byte[] IssueSignedTicket(
        ReadOnlySpan<byte> hmacSecretKey,
        PixiuAuthTicket ticket,
        ReadOnlySpan<byte> boundClientEcdhPublicKey = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (hmacSecretKey.Length < MinHmacKeyBytes)
        {
            throw new ArgumentException($"HMAC secret key must be at least {MinHmacKeyBytes} bytes.", nameof(hmacSecretKey));
        }

        if (!boundClientEcdhPublicKey.IsEmpty && boundClientEcdhPublicKey.Length != P256PublicKeyBytes)
        {
            throw new ArgumentException($"Bound ECDH P-256 public key must be empty or {P256PublicKeyBytes} bytes.", nameof(boundClientEcdhPublicKey));
        }

        var battleBytes = Encoding.UTF8.GetBytes(ticket.InitialBattleNodeId ?? string.Empty);
        var sceneKeyBytes = Encoding.UTF8.GetBytes(ticket.InitialSceneKey ?? string.Empty);
        if (battleBytes.Length > byte.MaxValue || sceneKeyBytes.Length > byte.MaxValue)
        {
            throw new ArgumentException("InitialBattleNodeId and InitialSceneKey UTF-8 byte lengths must be <= 255.", nameof(ticket));
        }

        Span<byte> nonce = stackalloc byte[NonceBytes];
        if (ticket.Nonce is { Length: NonceBytes })
        {
            ticket.Nonce.CopyTo(nonce);
        }
        else
        {
            RandomNumberGenerator.Fill(nonce);
        }

        var hasBoundKey = !boundClientEcdhPublicKey.IsEmpty;
        var claimsLen = 4 + 8 + 8 + 8 + 8 + NonceBytes + 8 + 1 + battleBytes.Length + 1 + sceneKeyBytes.Length + (hasBoundKey ? P256PublicKeyBytes : 0);
        var output = new byte[claimsLen + HmacTagBytes];
        var span = output.AsSpan();

        var pos = 0;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(pos, 2), TicketMagic);
        pos += 2;
        span[pos++] = TicketVersion;
        span[pos++] = hasBoundKey ? FlagHasBoundEcdhKey : (byte)0;

        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), ticket.PlayerId);
        pos += 8;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), ticket.RoleId);
        pos += 8;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), ticket.IssuedAtUnixMs);
        pos += 8;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), ticket.ExpiresAtUnixMs);
        pos += 8;

        nonce.CopyTo(span.Slice(pos, NonceBytes));
        pos += NonceBytes;

        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), ticket.InitialSceneId);
        pos += 8;

        span[pos++] = (byte)battleBytes.Length;
        battleBytes.CopyTo(span.Slice(pos, battleBytes.Length));
        pos += battleBytes.Length;

        span[pos++] = (byte)sceneKeyBytes.Length;
        sceneKeyBytes.CopyTo(span.Slice(pos, sceneKeyBytes.Length));
        pos += sceneKeyBytes.Length;

        if (hasBoundKey)
        {
            boundClientEcdhPublicKey.CopyTo(span.Slice(pos, P256PublicKeyBytes));
            pos += P256PublicKeyBytes;
        }

        HMACSHA256.HashData(hmacSecretKey, span[..claimsLen], span.Slice(claimsLen, HmacTagBytes));
        return output;
    }

    /// <summary>
    /// 客户端辅助方法：在已签发的二进制票据尾部附加本次连接的 64 字节临时 ECDH P-256 公钥扩展块（无需客户端持有 HMAC 密钥）。
    /// </summary>
    public static byte[] AttachEphemeralEcdhPublicKey(ReadOnlySpan<byte> signedTicket, ReadOnlySpan<byte> clientEcdhPublicKey64)
    {
        if (clientEcdhPublicKey64.Length != P256PublicKeyBytes)
        {
            throw new ArgumentException($"Client ECDH public key must be {P256PublicKeyBytes} bytes.", nameof(clientEcdhPublicKey64));
        }

        var combined = new byte[signedTicket.Length + 2 + P256PublicKeyBytes];
        signedTicket.CopyTo(combined);
        combined[signedTicket.Length] = TrailerMagic0;
        combined[signedTicket.Length + 1] = TrailerMagic1;
        clientEcdhPublicKey64.CopyTo(combined.AsSpan(signedTicket.Length + 2, P256PublicKeyBytes));
        return combined;
    }

    /// <summary>
    /// 网关侧解析并常量时间校验 <c>HMAC-SHA256</c> 票据签名，同时提取可选的客户端 ECDH P-256 公钥。
    /// </summary>
    public static bool TryVerifySignedTicket(
        ReadOnlySpan<byte> hmacSecretKey,
        ReadOnlySpan<byte> authPayload,
        out PixiuAuthTicket? verifiedTicket,
        out byte[]? clientEcdhPublicKey,
        out bool isEcdhKeyHmacBound,
        out UInt128 nonceKey)
    {
        verifiedTicket = null;
        clientEcdhPublicKey = null;
        isEcdhKeyHmacBound = false;
        nonceKey = default;

        // 最小长度：头部(4) + 5个int64(40) + nonce(16) + 2个长度字节(2) + HMAC(32) = 94 字节
        if (hmacSecretKey.Length < MinHmacKeyBytes || authPayload.Length < 94)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt16BigEndian(authPayload[0..2]) != TicketMagic || authPayload[2] != TicketVersion)
        {
            return false;
        }

        var flags = authPayload[3];
        var hasBoundKey = (flags & FlagHasBoundEcdhKey) != 0;

        var pos = 4;
        var playerId = BinaryPrimitives.ReadInt64BigEndian(authPayload.Slice(pos, 8));
        pos += 8;
        var roleId = BinaryPrimitives.ReadInt64BigEndian(authPayload.Slice(pos, 8));
        pos += 8;
        var issuedMs = BinaryPrimitives.ReadInt64BigEndian(authPayload.Slice(pos, 8));
        pos += 8;
        var expiresMs = BinaryPrimitives.ReadInt64BigEndian(authPayload.Slice(pos, 8));
        pos += 8;

        var nonceSlice = authPayload.Slice(pos, NonceBytes);
        nonceKey = BinaryPrimitives.ReadUInt128BigEndian(nonceSlice);
        pos += NonceBytes;

        var sceneId = BinaryPrimitives.ReadInt64BigEndian(authPayload.Slice(pos, 8));
        pos += 8;

        if (pos >= authPayload.Length) return false;
        var battleLen = authPayload[pos++];
        if (authPayload.Length - pos < battleLen + 1) return false;
        var battleNodeId = battleLen == 0 ? string.Empty : Encoding.UTF8.GetString(authPayload.Slice(pos, battleLen));
        pos += battleLen;

        var sceneKeyLen = authPayload[pos++];
        var requiredRemaining = sceneKeyLen + (hasBoundKey ? P256PublicKeyBytes : 0) + HmacTagBytes;
        if (authPayload.Length - pos < requiredRemaining) return false;

        var sceneKey = sceneKeyLen == 0 ? string.Empty : Encoding.UTF8.GetString(authPayload.Slice(pos, sceneKeyLen));
        pos += sceneKeyLen;

        ReadOnlySpan<byte> boundKeySpan = default;
        if (hasBoundKey)
        {
            boundKeySpan = authPayload.Slice(pos, P256PublicKeyBytes);
            pos += P256PublicKeyBytes;
        }

        var claimsEnd = pos;
        var providedTag = authPayload.Slice(claimsEnd, HmacTagBytes);
        var afterTagOffset = claimsEnd + HmacTagBytes;
        var trailingBytes = authPayload.Length - afterTagOffset;

        // 仅允许无尾随字节，或精确 66 字节的 [0xEC, 0x40, P256PubKey(64B)] 临时密钥扩展尾块
        ReadOnlySpan<byte> trailerKeySpan = default;
        if (trailingBytes != 0)
        {
            if (hasBoundKey ||
                trailingBytes != 2 + P256PublicKeyBytes ||
                authPayload[afterTagOffset] != TrailerMagic0 ||
                authPayload[afterTagOffset + 1] != TrailerMagic1)
            {
                return false;
            }
            trailerKeySpan = authPayload.Slice(afterTagOffset + 2, P256PublicKeyBytes);
        }

        Span<byte> computedTag = stackalloc byte[HmacTagBytes];
        HMACSHA256.HashData(hmacSecretKey, authPayload[..claimsEnd], computedTag);
        if (!CryptographicOperations.FixedTimeEquals(computedTag, providedTag))
        {
            return false;
        }

        verifiedTicket = new PixiuAuthTicket(
            playerId,
            roleId,
            issuedMs,
            expiresMs,
            nonceSlice.ToArray(),
            sceneId,
            battleNodeId,
            sceneKey);

        if (hasBoundKey)
        {
            clientEcdhPublicKey = boundKeySpan.ToArray();
            isEcdhKeyHmacBound = true;
        }
        else if (!trailerKeySpan.IsEmpty)
        {
            clientEcdhPublicKey = trailerKeySpan.ToArray();
            isEcdhKeyHmacBound = false;
        }

        return true;
    }

    /// <summary>
    /// 创建一组新的 NIST P-256 临时密钥对，并导出 64 字节 <c>(Qx || Qy)</c> 公钥字节。
    /// </summary>
    public static ECDiffieHellman CreateEphemeralP256(out byte[] publicKey64)
    {
        var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdh.ExportParameters(includePrivateParameters: false);
        publicKey64 = new byte[P256PublicKeyBytes];
        CopyCoordinate32(p.Q.X!, publicKey64.AsSpan(0, 32));
        CopyCoordinate32(p.Q.Y!, publicKey64.AsSpan(32, 32));
        return ecdh;
    }

    /// <summary>
    /// 服务端根据客户端 P-256 临时公钥生成自身临时密钥对，并通过 <c>ECDH + HKDF-SHA256</c> 派生 256 位 <c>AES-GCM</c> 会话密钥、私有 <c>CryptoSeed</c> 与重连令牌掩码（全程零明文密钥上网）。
    /// </summary>
    public static bool TryDeriveServerSessionMaterial(
        ReadOnlySpan<byte> clientPublicKey64,
        long roleId,
        out byte[] serverPublicKey64,
        out byte[] sessionKey32,
        out uint derivedCryptoSeed,
        out byte[] reconnectTokenMask16)
    {
        serverPublicKey64 = [];
        sessionKey32 = [];
        derivedCryptoSeed = 0;
        reconnectTokenMask16 = [];

        if (clientPublicKey64.Length != P256PublicKeyBytes)
        {
            return false;
        }

        try
        {
            using var peerPub = ImportPeerPublicKeyP256(clientPublicKey64);
            using var serverEcdh = CreateEphemeralP256(out serverPublicKey64);
            var sharedSecret = serverEcdh.DeriveRawSecretAgreement(peerPub.PublicKey);
            try
            {
                ExpandHkdfMaterial(sharedSecret, roleId, clientPublicKey64, serverPublicKey64,
                    out sessionKey32, out derivedCryptoSeed, out reconnectTokenMask16);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }
        }
        catch (CryptographicException)
        {
            // 非法椭圆曲线点（不在 NIST P-256 曲线上或无穷远点）由底层密码库直接拒绝
            return false;
        }
    }

    /// <summary>
    /// 客户端使用本地持有的临时 <paramref name="clientEcdh"/> 私钥与服务端 <c>AuthRes</c> 返回的 64 字节临时公钥，派生完全一致的会话密钥与掩码。
    /// </summary>
    public static void DeriveClientSessionMaterial(
        ECDiffieHellman clientEcdh,
        ReadOnlySpan<byte> clientPublicKey64,
        ReadOnlySpan<byte> serverPublicKey64,
        long roleId,
        out byte[] sessionKey32,
        out uint derivedCryptoSeed,
        out byte[] reconnectTokenMask16)
    {
        ArgumentNullException.ThrowIfNull(clientEcdh);
        if (serverPublicKey64.Length != P256PublicKeyBytes)
        {
            throw new CryptographicException("Invalid server ECDH P-256 public key length.");
        }

        using var serverPub = ImportPeerPublicKeyP256(serverPublicKey64);
        var sharedSecret = clientEcdh.DeriveRawSecretAgreement(serverPub.PublicKey);
        try
        {
            ExpandHkdfMaterial(sharedSecret, roleId, clientPublicKey64, serverPublicKey64,
                out sessionKey32, out derivedCryptoSeed, out reconnectTokenMask16);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    /// <summary>
    /// 基于当前 256 位会话密钥、新代际号 <paramref name="nextKeyEpoch"/> 与 128 位随机盐值 <paramref name="rekeySalt16"/>，
    /// 通过 <c>HKDF-SHA256</c> 前向棘轮派生下一代 256 位 <c>AES-GCM</c> 会话密钥与非零 32 位盐值种子。
    /// </summary>
    public static void DeriveRekeySessionMaterial(
        ReadOnlySpan<byte> currentSessionKey32,
        uint currentCryptoSeed,
        uint nextKeyEpoch,
        ReadOnlySpan<byte> rekeySalt16,
        long roleId,
        out byte[] nextSessionKey32,
        out uint nextCryptoSeed)
    {
        if (currentSessionKey32.Length != AesGcmPacketCipher.KeyBytes)
        {
            throw new ArgumentException($"Current session key must be {AesGcmPacketCipher.KeyBytes} bytes.", nameof(currentSessionKey32));
        }

        if (rekeySalt16.Length != RekeySaltBytes)
        {
            throw new ArgumentException($"Rekey salt must be {RekeySaltBytes} bytes.", nameof(rekeySalt16));
        }

        if (nextKeyEpoch == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nextKeyEpoch), "Next key epoch must be greater than zero.");
        }

        Span<byte> info = stackalloc byte[RekeyHkdfInfoPrefix.Length + 8 + 4 + 4];
        RekeyHkdfInfoPrefix.CopyTo(info);
        var offset = RekeyHkdfInfoPrefix.Length;
        BinaryPrimitives.WriteInt64BigEndian(info.Slice(offset, 8), roleId);
        offset += 8;
        BinaryPrimitives.WriteUInt32BigEndian(info.Slice(offset, 4), currentCryptoSeed);
        offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(info.Slice(offset, 4), nextKeyEpoch);

        Span<byte> okm = stackalloc byte[AesGcmPacketCipher.KeyBytes + 4];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, currentSessionKey32, okm, rekeySalt16, info);
        nextSessionKey32 = okm[..AesGcmPacketCipher.KeyBytes].ToArray();
        var rawSeed = BinaryPrimitives.ReadUInt32BigEndian(okm.Slice(AesGcmPacketCipher.KeyBytes, 4));
        nextCryptoSeed = rawSeed == 0 ? 1u : rawSeed;
        CryptographicOperations.ZeroMemory(okm);
    }

    private static ReadOnlySpan<byte> ReconnectResMaskInfoPrefix => "Pixiu-ReconnectRes-Mask-v1"u8;

    /// <summary>
    /// 在断线无缝重连应答（<c>ReconnectRes</c>）场景下，使用既有 256 位 AEAD 会话密钥通过 <c>HKDF-SHA256</c>
    /// 派生 20 字节一次性掩码（前 4 字节保护 <c>restoredCryptoSeed</c>，后 16 字节保护轮换后的 <c>newReconnectToken</c>），
    /// 彻底杜绝重连应答线上明文暴露种子与重连令牌。
    /// </summary>
    /// <remarks>
    /// 仅用于兼容解析旧版 25 字节状态码 2 应答（不含密钥代际号与密钥确认标签，无法检测 Rekey 与断线交错导致的密钥错位）；
    /// v1.3.2 起网关改用 <see cref="SealReconnectResponse"/> / <see cref="TryOpenReconnectResponse"/> 的 37 字节格式。
    /// </remarks>
    public static void DeriveReconnectResponseMask(
        ReadOnlySpan<byte> sessionKey32,
        uint currentCryptoSeed,
        int newRouteVersion,
        long roleId,
        Span<byte> mask20)
    {
        if (sessionKey32.Length != AesGcmPacketCipher.KeyBytes)
        {
            throw new ArgumentException($"Session key must be {AesGcmPacketCipher.KeyBytes} bytes.", nameof(sessionKey32));
        }

        if (mask20.Length < 20)
        {
            throw new ArgumentException("Mask destination span must be at least 20 bytes.", nameof(mask20));
        }

        Span<byte> salt = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(salt[..8], roleId);
        BinaryPrimitives.WriteUInt32BigEndian(salt.Slice(8, 4), currentCryptoSeed);
        BinaryPrimitives.WriteInt32BigEndian(salt.Slice(12, 4), newRouteVersion);

        HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey32, mask20[..20], salt, ReconnectResMaskInfoPrefix);
    }

    /// <summary>传统（v1.3.1 及更早）AEAD 掩码重连应答（状态码 2）负载长度：<c>[0]=2, [1..5] routeVersion, [5..25] 掩码 seed+token</c>（共 25 字节）。</summary>
    public const int ReconnectResponseLegacyBytes = 25;

    /// <summary>
    /// 携带密钥代际号与密钥确认标签的 AEAD 掩码重连应答（状态码 2）负载长度（共 37 字节）：
    /// <c>[0]=2, [1..5] routeVersion BE, [5..25] 掩码 seed+token, [25..29] keyEpoch BE, [29..37] 8 字节密钥确认标签</c>。
    /// </summary>
    public const int ReconnectResponseSealedBytes = 37;

    /// <summary>重连应答密钥确认标签字节长度（8 字节截断 <c>HMAC-SHA256</c>）。</summary>
    public const int ReconnectKeyConfirmationTagBytes = 8;

    private const int ReconnectSealOkmBytes = 20 + 32;
    private static ReadOnlySpan<byte> ReconnectResSealInfoPrefix => "Pixiu-ReconnectRes-Seal-v2"u8;

    /// <summary>
    /// 网关侧封装 37 字节 AEAD 重连应答：调用前 <paramref name="response"/> 的 <c>[0..25]</c> 必须已写入明文
    /// <c>[status=2][routeVersion BE][restoredSeed BE][rotatedToken 16B]</c>；本方法写入 <c>[25..29] keyEpoch</c>，
    /// 以单次 <c>HKDF-SHA256</c> 输出（Salt 绑定 roleId/seed/routeVersion/keyEpoch，Info 绑定 keyEpoch）同时派生 20 字节掩码与 32 字节 MAC 子密钥，
    /// 原地掩码 <c>[5..25]</c>，并以 <c>HMAC-SHA256(macKey, response[0..29])</c> 截断 8 字节写入 <c>[29..37]</c> 作为密钥确认标签。
    /// </summary>
    /// <param name="sessionKey32">网关暂存会话所持有的 256 位 AEAD 会话密钥（与 <paramref name="keyEpoch"/> 对应）。</param>
    /// <param name="cryptoSeed">与该代际密钥配套的会话种子（即应答中恢复的种子）。</param>
    /// <param name="keyEpoch">网关暂存会话当前生效的密钥代际号。</param>
    /// <param name="roleId">恢复会话的角色 ID。</param>
    /// <param name="response">至少 <see cref="ReconnectResponseSealedBytes"/> 字节的应答缓冲。</param>
    public static void SealReconnectResponse(
        ReadOnlySpan<byte> sessionKey32,
        uint cryptoSeed,
        uint keyEpoch,
        long roleId,
        Span<byte> response)
    {
        if (sessionKey32.Length != AesGcmPacketCipher.KeyBytes)
        {
            throw new ArgumentException($"Session key must be {AesGcmPacketCipher.KeyBytes} bytes.", nameof(sessionKey32));
        }

        if (response.Length < ReconnectResponseSealedBytes)
        {
            throw new ArgumentException($"Reconnect response buffer must be at least {ReconnectResponseSealedBytes} bytes.", nameof(response));
        }

        var routeVersion = BinaryPrimitives.ReadInt32BigEndian(response.Slice(1, 4));
        BinaryPrimitives.WriteUInt32BigEndian(response.Slice(25, 4), keyEpoch);

        Span<byte> okm = stackalloc byte[ReconnectSealOkmBytes];
        DeriveReconnectSealMaterial(sessionKey32, cryptoSeed, routeVersion, keyEpoch, roleId, okm);
        for (var i = 0; i < 20; i++)
        {
            response[5 + i] ^= okm[i];
        }

        ComputeReconnectConfirmationTag(okm[20..], response[..29], response.Slice(29, ReconnectKeyConfirmationTagBytes));
        CryptographicOperations.ZeroMemory(okm);
    }

    /// <summary>
    /// 读取 37 字节 AEAD 重连应答 <c>[25..29]</c> 中网关声明的密钥代际号（供客户端在当前/上一代际密钥之间择一）。
    /// </summary>
    public static bool TryReadReconnectResponseKeyEpoch(ReadOnlySpan<byte> response, out uint keyEpoch)
    {
        keyEpoch = 0;
        if (response.Length < ReconnectResponseSealedBytes)
        {
            return false;
        }

        keyEpoch = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(25, 4));
        return true;
    }

    /// <summary>
    /// 客户端侧以选定代际的会话密钥常量时间校验 37 字节 AEAD 重连应答的密钥确认标签，校验通过后还原恢复种子与轮换后的重连令牌。
    /// </summary>
    /// <param name="sessionKey32">客户端按 <c>keyEpoch</c> 选定的 256 位会话密钥。</param>
    /// <param name="cryptoSeed">与该代际密钥配套的会话种子。</param>
    /// <param name="roleId">恢复会话的角色 ID。</param>
    /// <param name="response">完整的 <c>ReconnectRes</c> 负载（至少 <see cref="ReconnectResponseSealedBytes"/> 字节）。</param>
    /// <param name="restoredSeed">校验通过时输出网关恢复的会话种子。</param>
    /// <param name="rotatedToken16">校验通过时输出轮换后的 16 字节重连令牌。</param>
    /// <returns>标签匹配返回 <see langword="true"/>；密钥不匹配（如代际错位）或报文被篡改返回 <see langword="false"/>。</returns>
    public static bool TryOpenReconnectResponse(
        ReadOnlySpan<byte> sessionKey32,
        uint cryptoSeed,
        long roleId,
        ReadOnlySpan<byte> response,
        out uint restoredSeed,
        out byte[] rotatedToken16)
    {
        restoredSeed = 0;
        rotatedToken16 = [];
        if (sessionKey32.Length != AesGcmPacketCipher.KeyBytes || response.Length < ReconnectResponseSealedBytes)
        {
            return false;
        }

        var routeVersion = BinaryPrimitives.ReadInt32BigEndian(response.Slice(1, 4));
        var keyEpoch = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(25, 4));

        Span<byte> okm = stackalloc byte[ReconnectSealOkmBytes];
        Span<byte> expectedTag = stackalloc byte[ReconnectKeyConfirmationTagBytes];
        DeriveReconnectSealMaterial(sessionKey32, cryptoSeed, routeVersion, keyEpoch, roleId, okm);
        ComputeReconnectConfirmationTag(okm[20..], response[..29], expectedTag);
        if (!CryptographicOperations.FixedTimeEquals(expectedTag, response.Slice(29, ReconnectKeyConfirmationTagBytes)))
        {
            CryptographicOperations.ZeroMemory(okm);
            return false;
        }

        Span<byte> plain = stackalloc byte[20];
        for (var i = 0; i < 20; i++)
        {
            plain[i] = (byte)(response[5 + i] ^ okm[i]);
        }

        restoredSeed = BinaryPrimitives.ReadUInt32BigEndian(plain[..4]);
        rotatedToken16 = plain[4..20].ToArray();
        CryptographicOperations.ZeroMemory(plain);
        CryptographicOperations.ZeroMemory(okm);
        return true;
    }

    private static void DeriveReconnectSealMaterial(
        ReadOnlySpan<byte> sessionKey32,
        uint cryptoSeed,
        int routeVersion,
        uint keyEpoch,
        long roleId,
        Span<byte> okm)
    {
        // Salt 绑定 roleId(8) + seed(4) + routeVersion(4) + keyEpoch(4)；Info 再次绑定 keyEpoch，杜绝跨代际密钥混淆
        Span<byte> salt = stackalloc byte[20];
        BinaryPrimitives.WriteInt64BigEndian(salt[..8], roleId);
        BinaryPrimitives.WriteUInt32BigEndian(salt.Slice(8, 4), cryptoSeed);
        BinaryPrimitives.WriteInt32BigEndian(salt.Slice(12, 4), routeVersion);
        BinaryPrimitives.WriteUInt32BigEndian(salt.Slice(16, 4), keyEpoch);

        Span<byte> info = stackalloc byte[ReconnectResSealInfoPrefix.Length + 4];
        ReconnectResSealInfoPrefix.CopyTo(info);
        BinaryPrimitives.WriteUInt32BigEndian(info[ReconnectResSealInfoPrefix.Length..], keyEpoch);

        HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey32, okm[..ReconnectSealOkmBytes], salt, info);
    }

    private static void ComputeReconnectConfirmationTag(ReadOnlySpan<byte> macKey32, ReadOnlySpan<byte> header29, Span<byte> tag8)
    {
        Span<byte> full = stackalloc byte[HmacTagBytes];
        HMACSHA256.HashData(macKey32, header29, full);
        full[..ReconnectKeyConfirmationTagBytes].CopyTo(tag8);
        CryptographicOperations.ZeroMemory(full);
    }

    private static ECDiffieHellman ImportPeerPublicKeyP256(ReadOnlySpan<byte> publicKey64)
    {
        var ecParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = publicKey64[..32].ToArray(),
                Y = publicKey64[32..64].ToArray(),
            },
        };
        ecParams.Validate();
        var peer = ECDiffieHellman.Create();
        peer.ImportParameters(ecParams);
        return peer;
    }

    private static void ExpandHkdfMaterial(
        byte[] sharedSecret,
        long roleId,
        ReadOnlySpan<byte> clientPub64,
        ReadOnlySpan<byte> serverPub64,
        out byte[] sessionKey32,
        out uint derivedCryptoSeed,
        out byte[] reconnectTokenMask16)
    {
        // HKDF Salt 绑定双方临时公钥与 RoleId（8 + 64 + 64 = 136 字节上下文转录），杜绝跨会话参数混淆
        Span<byte> transcriptSalt = stackalloc byte[8 + P256PublicKeyBytes * 2];
        BinaryPrimitives.WriteInt64BigEndian(transcriptSalt[..8], roleId);
        clientPub64.CopyTo(transcriptSalt.Slice(8, P256PublicKeyBytes));
        serverPub64.CopyTo(transcriptSalt.Slice(8 + P256PublicKeyBytes, P256PublicKeyBytes));

        Span<byte> okm = stackalloc byte[52];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, okm, transcriptSalt, HkdfInfoTag);

        sessionKey32 = okm[..32].ToArray();
        var rawSeed = BinaryPrimitives.ReadUInt32BigEndian(okm.Slice(32, 4));
        derivedCryptoSeed = rawSeed == 0 ? 1u : rawSeed;
        reconnectTokenMask16 = okm.Slice(36, 16).ToArray();
        CryptographicOperations.ZeroMemory(okm);
    }

    private static void CopyCoordinate32(byte[] coord, Span<byte> dst32)
    {
        dst32.Clear();
        if (coord.Length >= 32)
        {
            coord.AsSpan(coord.Length - 32, 32).CopyTo(dst32);
        }
        else
        {
            coord.CopyTo(dst32[(32 - coord.Length)..]);
        }
    }
}
