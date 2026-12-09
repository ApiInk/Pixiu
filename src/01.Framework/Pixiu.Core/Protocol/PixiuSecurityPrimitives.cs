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

    private const byte FlagHasBoundEcdhKey = 0x01;
    private const byte TrailerMagic0 = 0xEC;
    private const byte TrailerMagic1 = 0x40;
    private static ReadOnlySpan<byte> HkdfInfoTag => "Pixiu-ECDH-P256-AES256GCM-v1"u8;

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
