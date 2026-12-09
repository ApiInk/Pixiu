using System.Security.Cryptography;
using Pixiu.Protocol;

namespace Pixiu.Gateway.Core;

/// <summary>
/// <see cref="HmacTicketGatewayAuthenticator"/> 的安全校验策略配置。
/// </summary>
public sealed class HmacTicketAuthenticatorOptions
{
    /// <summary>允许的签发时间向未来偏移的时钟偏斜上限（默认 30,000ms）。</summary>
    public long MaxClockSkewMs { get; init; } = 30_000;

    /// <summary>允许的单张票据最大有效寿命上限（默认 5 分钟 = 300,000ms），防止签发端误签超长有效期票据。</summary>
    public long MaxTicketLifetimeMs { get; init; } = 300_000;

    /// <summary>进程内一次性票据 <c>Nonce</c> 防重放滑动缓存容量（默认 131,072）。</summary>
    public int ReplayNonceCacheCapacity { get; init; } = 131_072;

    /// <summary>
    /// 是否强制要求客户端必须携带临时 ECDH P-256 公钥以完成前向安全会话密钥派生（启用 <see cref="AesGcmPacketCipher"/> 的公网生产环境建议设为 <see langword="true"/>）。
    /// </summary>
    public bool RequireEcdhKeyExchange { get; init; }

    /// <summary>
    /// 当携带 ECDH 公钥时，是否强制要求该公钥已在登录服签发阶段纳入 <c>HMAC-SHA256</c> 签名保护范围（在未叠加 TLS/WSS 的裸 TCP/KCP 公网链路上建议开启以抵御主动中间人）。
    /// </summary>
    public bool RequireHmacBoundEcdhKey { get; init; }
}

/// <summary>
/// 生产级零反射 <c>HMAC-SHA256</c> 签名票据 + 一次性 <c>Nonce</c> 防重放 + <c>ECDH (NIST P-256) + HKDF-SHA256</c> 前向安全会话密钥协商网关鉴权器。
/// </summary>
public sealed class HmacTicketGatewayAuthenticator : IGatewayAuthenticator
{
    private readonly byte[] _hmacSecretKey;
    private readonly HmacTicketAuthenticatorOptions _options;
    private readonly Func<long> _clockMs;

    private readonly Lock _nonceLock = new();
    private readonly UInt128[] _nonceRing;
    private readonly HashSet<UInt128> _seenNonces;
    private int _nonceCursor;
    private int _nonceCount;

    private long _acceptedCount;
    private long _rejectedInvalidSignatureCount;
    private long _rejectedExpiredCount;
    private long _rejectedReplayCount;
    private long _rejectedPolicyCount;

    /// <summary>累计验签并放行成功的登录次数。</summary>
    public long AcceptedCount => Volatile.Read(ref _acceptedCount);

    /// <summary>因签名篡改、格式非法或椭圆曲线公钥无效而被拒绝的累计次数。</summary>
    public long RejectedInvalidSignatureCount => Volatile.Read(ref _rejectedInvalidSignatureCount);

    /// <summary>因票据过期或时间戳超出偏斜窗口而被拒绝的累计次数。</summary>
    public long RejectedExpiredCount => Volatile.Read(ref _rejectedExpiredCount);

    /// <summary>因同一票据 <c>Nonce</c> 重复提交（重放攻击）而被拒绝的累计次数。</summary>
    public long RejectedReplayCount => Volatile.Read(ref _rejectedReplayCount);

    /// <summary>因违反强制 ECDH 密钥交换策略而被拒绝的累计次数。</summary>
    public long RejectedPolicyCount => Volatile.Read(ref _rejectedPolicyCount);

    /// <summary>
    /// 初始化 <c>HMAC-SHA256</c> 生产级票据鉴权器。
    /// </summary>
    /// <param name="hmacSecretKey">与登录鉴权服务共享的至少 32 字节（256 位）高熵密钥。</param>
    /// <param name="options">可选的有效期、防重放窗口与强制 ECDH 策略。</param>
    /// <param name="clockMsProvider">可选毫秒时钟源（供单元测试确定性验证过期边界）。</param>
    public HmacTicketGatewayAuthenticator(
        ReadOnlySpan<byte> hmacSecretKey,
        HmacTicketAuthenticatorOptions? options = null,
        Func<long>? clockMsProvider = null)
    {
        if (hmacSecretKey.Length < PixiuSecurityPrimitives.MinHmacKeyBytes)
        {
            throw new ArgumentException(
                $"HMAC secret key must be at least {PixiuSecurityPrimitives.MinHmacKeyBytes} bytes (256 bits).",
                nameof(hmacSecretKey));
        }

        _hmacSecretKey = hmacSecretKey.ToArray();
        _options = options ?? new HmacTicketAuthenticatorOptions();
        _clockMs = clockMsProvider ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var cap = Math.Max(64, _options.ReplayNonceCacheCapacity);
        _nonceRing = new UInt128[cap];
        _seenNonces = new HashSet<UInt128>(cap);
    }

    /// <inheritdoc />
    public ValueTask<AuthResult> AuthenticateAsync(GatewaySession session, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!PixiuSecurityPrimitives.TryVerifySignedTicket(
                _hmacSecretKey,
                payload.Span,
                out var ticket,
                out var clientEcdhPub,
                out var isHmacBound,
                out var nonceKey) ||
            ticket is null ||
            ticket.RoleId <= 0)
        {
            Interlocked.Increment(ref _rejectedInvalidSignatureCount);
            return ValueTask.FromResult(FailedResult());
        }

        var now = _clockMs();
        if (now >= ticket.ExpiresAtUnixMs ||
            ticket.IssuedAtUnixMs > now + _options.MaxClockSkewMs ||
            (ticket.ExpiresAtUnixMs - ticket.IssuedAtUnixMs) > _options.MaxTicketLifetimeMs)
        {
            Interlocked.Increment(ref _rejectedExpiredCount);
            return ValueTask.FromResult(FailedResult());
        }

        if (_options.RequireEcdhKeyExchange && clientEcdhPub is null)
        {
            Interlocked.Increment(ref _rejectedPolicyCount);
            return ValueTask.FromResult(FailedResult());
        }

        if (_options.RequireHmacBoundEcdhKey && clientEcdhPub is not null && !isHmacBound)
        {
            Interlocked.Increment(ref _rejectedPolicyCount);
            return ValueTask.FromResult(FailedResult());
        }

        byte[]? derivedSessionKey = null;
        byte[]? serverPubKey = null;
        byte[]? tokenMask = null;
        uint cryptoSeed;

        if (clientEcdhPub is not null)
        {
            if (!PixiuSecurityPrimitives.TryDeriveServerSessionMaterial(
                    clientEcdhPub,
                    ticket.RoleId,
                    out var sPub,
                    out var sKey,
                    out var dSeed,
                    out var rMask))
            {
                Interlocked.Increment(ref _rejectedInvalidSignatureCount);
                return ValueTask.FromResult(FailedResult());
            }

            serverPubKey = sPub;
            derivedSessionKey = sKey;
            cryptoSeed = dSeed;
            tokenMask = rMask;
        }
        else
        {
            Span<byte> randSeed = stackalloc byte[4];
            RandomNumberGenerator.Fill(randSeed);
            cryptoSeed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(randSeed) | 1u;
        }

        // 所有密码学与有效期校验全部通过后再核销一次性 Nonce（防止畸形垃圾包污染重放窗口）
        if (!TryConsumeNonce(nonceKey))
        {
            if (derivedSessionKey is not null) CryptographicOperations.ZeroMemory(derivedSessionKey);
            Interlocked.Increment(ref _rejectedReplayCount);
            return ValueTask.FromResult(FailedResult());
        }

        Interlocked.Increment(ref _acceptedCount);
        return ValueTask.FromResult(new AuthResult(
            Success: true,
            PlayerId: ticket.PlayerId,
            RoleId: ticket.RoleId,
            CryptoSeed: cryptoSeed,
            InitialSceneKey: ticket.InitialSceneKey,
            InitialBattleNodeId: ticket.InitialBattleNodeId,
            InitialSceneId: ticket.InitialSceneId,
            SessionKey: derivedSessionKey,
            ServerEphemeralPublicKey: serverPubKey,
            ReconnectTokenMask: tokenMask));
    }

    private bool TryConsumeNonce(UInt128 nonce)
    {
        if (nonce == default)
        {
            return false;
        }

        lock (_nonceLock)
        {
            if (!_seenNonces.Add(nonce))
            {
                return false;
            }

            if (_nonceCount == _nonceRing.Length)
            {
                var evicted = _nonceRing[_nonceCursor];
                _seenNonces.Remove(evicted);
            }
            else
            {
                _nonceCount++;
            }

            _nonceRing[_nonceCursor] = nonce;
            _nonceCursor = (_nonceCursor + 1) % _nonceRing.Length;
            return true;
        }
    }

    private static AuthResult FailedResult() => new(false, 0, 0, 0);
}
