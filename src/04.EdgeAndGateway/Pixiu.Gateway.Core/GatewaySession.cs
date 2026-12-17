using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 网关客户端会话对象，承载鉴权身份、加解密上下文、双面路由元数据，以及可选的双通道（Dual-Channel）不可靠 UDP 副通道。
/// </summary>
/// <remarks>
/// 通过双通道卸载机制，可将高频状态快照（<see cref="OutboundPriority.Normal"/>/<see cref="OutboundPriority.Low"/>）分流至独立的不可靠 UDP 副通道发送，
/// 使关键消息（<see cref="OutboundPriority.Critical"/>）独占 TCP/KCP 可靠主通道，从而彻底消除传输层队头阻塞（HOL Blocking）。
/// 对象支持连接池复用，<see cref="Reset"/> 会严格清空所有字段以杜绝跨玩家状态泄漏。
/// </remarks>
public sealed class GatewaySession : TransportSession, ISessionCryptoContext
{
    /// <summary>
    /// 服务端主动推送（<c>messageId == 0</c>）下行序号的最高位标志（Bit 31 = <c>0x8000_0000</c>）。
    /// 将客户端关联请求序号空间（<c>1..0x7FFF_FFFF</c>）与服务端主动推送序号空间（<c>0x8000_0001..0xFFFF_FFFF</c>）在密码学上彻底隔离，
    /// 杜绝同一 <c>ProtoId</c> 下 RPC 回包与主动推送发生 AES-GCM Nonce 撞号。
    /// </summary>
    public const uint ServerPushSequenceFlag = 0x8000_0000u;

    /// <summary>
    /// AEAD 模式下每代际密钥独立维护的“最近已使用显式 messageId”防 Nonce 复用守卫容量（环形缓冲，按 <c>(ProtoId, MessageId)</c> 去重）。
    /// </summary>
    public const int ExplicitMessageIdGuardCapacity = 256;

    /// <summary>
    /// 与单把会话密钥一一绑定的下行 Nonce 序号空间：31 位主动推送序号游标 + 最近显式 messageId 守卫。
    /// 密钥与其计数器作为同一原子单元切换：持有旧状态的并发发送方只会继续递增旧计数器，新密钥从自身计数器起步，
    /// 彻底消除 Rekey 提交与并发发包交错导致的 AES-GCM Nonce 复用竞态。
    /// </summary>
    private sealed class OutboundNonceSpace(uint initialSequence)
    {
        /// <summary>主动推送序号游标（仅通过 <see cref="Interlocked"/> / <see cref="Volatile"/> 访问）。</summary>
        public uint Sequence = initialSequence;

        private readonly Lock _guardLock = new();
        private ulong[]? _recentExplicit;
        private int _recentCount;

        /// <summary>
        /// 登记一次显式 <c>(protoId, messageId)</c> 下行使用；若该组合已在最近 <see cref="ExplicitMessageIdGuardCapacity"/> 次内用过则返回 <see langword="false"/>。
        /// 缓冲按需懒分配，查重使用向量化线性扫描，避免每会话常驻哈希集合的内存开销。
        /// </summary>
        public bool TryRegisterExplicit(ushort protoId, uint messageId)
        {
            var key = ((ulong)protoId << 32) | messageId;
            lock (_guardLock)
            {
                _recentExplicit ??= new ulong[ExplicitMessageIdGuardCapacity];
                if (_recentExplicit.AsSpan(0, _recentCount).Contains(key))
                {
                    return false;
                }

                // 一旦窗口用尽，后续显式值一律改派为服务端推送序号；绝不淘汰旧记录后复用同一 Nonce。
                if (_recentCount >= ExplicitMessageIdGuardCapacity)
                {
                    return false;
                }

                _recentExplicit[_recentCount++] = key;
                return true;
            }
        }
    }

    private sealed class SessionCryptoState(byte[] key, uint seed, uint epoch, OutboundNonceSpace nonceSpace)
    {
        public byte[] Key { get; } = key;
        public uint Seed { get; } = seed;
        public uint Epoch { get; } = epoch;
        public OutboundNonceSpace NonceSpace { get; } = nonceSpace;

        // 设计说明：切换代际后不主动 Dispose 旧状态的 AesGcmSessionCipher——并发发送方或解码器可能仍持有旧状态引用并正在使用该句柄，
        // 提前释放会引发 ObjectDisposedException 或原生句柄用后释放；旧状态不再被引用后，底层 AesGcm 的 SafeHandle 由终结器安全回收。
        public AesGcmSessionCipher? CachedAesGcm { get; } =
            key.Length == AesGcmPacketCipher.KeyBytes ? new AesGcmSessionCipher(key) : null;

        /// <summary>为每个会话创建独立的初始空状态（绝不通过静态单例共享可变计数器）。</summary>
        public static SessionCryptoState CreateInitial() => new([], 0u, 0u, new OutboundNonceSpace(0u));

        /// <summary>替换种子/密钥/代际元数据但沿用同一序号空间（计数器绝不回退，保守杜绝 Nonce 复用）。</summary>
        public SessionCryptoState With(byte[] newKey, uint newSeed, uint newEpoch) => new(newKey, newSeed, newEpoch, NonceSpace);
    }

    private readonly ProtocolOptions _protocolOptions;
    private readonly uint _aeadRekeyThreshold;
    private readonly uint _aeadHardSequenceLimit;
    private readonly Action<GatewaySession>? _onRekeyThresholdReached;
    private readonly Action<GatewaySession>? _onHardSequenceLimitReached;
    private readonly Lock _rekeyLock = new();
    private readonly Lock _replayLock = new();
    private GatewaySession? _unreliableChannel;
    private volatile SessionCryptoState _activeCrypto = SessionCryptoState.CreateInitial();
    private volatile SessionCryptoState? _pendingCrypto;
    private byte[] _reconnectToken = [];
    private TokenBucket? _rateBucket;
    private long _currentSceneId;
    private string _currentSceneKey = string.Empty;
    private string _battleNodeId = string.Empty;
    private long _explicitMessageIdReassignments;
    private int _rekeyInFlight;
    private volatile bool _lastPacketUsedPendingKey;

    /// <summary>
    /// 上行 64 位防重放滑动窗口。热路径必须经由 <see cref="TryAcceptInbound"/> 访问（统一路由至主通道窗口并加锁），
    /// 直接字段访问仅用于尚未并发收包的初始化或测试诊断。
    /// </summary>
    internal ReplayWindow64 ReplayWindow;

    /// <summary>Rekey 过渡期使用新代际密钥验收的独立防重放窗口；提交时提升为当前窗口，避免代际序号从 1 重启时被旧窗口误杀。</summary>
    private ReplayWindow64 _pendingReplayWindow;

    /// <summary>单会话重放拦截诊断日志限频状态（前 5 次必打，之后每 5 秒最多采样 1 条，严防恶意重放洪水打爆日志）。</summary>
    private int _replayLogBurstCount;
    private long _replayLogLastUtcMs;
    private long _replayLogSuppressedCount;
    private const int ReplayLogBurstLimit = 5;
    private const long ReplayLogIntervalMs = 5_000;

    internal bool UsedPendingKeyForLastPacket => _lastPacketUsedPendingKey;

    /// <summary>服务端下行 31 位主动推送序号游标（实际线上发送时附加 <see cref="ServerPushSequenceFlag"/>），归属当前生效密钥的序号空间，在副通道上与主通道共享。</summary>
    internal uint OutboundSequence
    {
        get => Volatile.Read(ref CryptoOwner._activeCrypto.NonceSpace.Sequence);
        set => Volatile.Write(ref CryptoOwner._activeCrypto.NonceSpace.Sequence, value & 0x7FFF_FFFFu);
    }

    /// <summary>
    /// AEAD 模式下显式 messageId 下行因侵占服务端推送域（Bit 31）或与最近已用 <c>(ProtoId, MessageId)</c> 重复，
    /// 而被自动改派为新服务端推送序号的累计次数（以主通道会话为统计归属）。
    /// </summary>
    public long ExplicitMessageIdReassignments => Interlocked.Read(ref _explicitMessageIdReassignments);

    /// <summary>显式 messageId 被改派时的可选回调（由网关注入以累加 <see cref="GatewayMetrics.ExplicitMessageIdReassigned"/>）。</summary>
    internal Action<GatewaySession>? OnExplicitMessageIdReassigned { get; init; }

    private GatewaySession CryptoOwner => IsSideChannel && PrimarySession is { } primary ? primary : this;

    /// <summary>已鉴权账号或玩家的全局唯一标识。</summary>
    public long PlayerId { get; set; }

    /// <summary>已鉴权角色的全局唯一标识。</summary>
    public long RoleId { get; set; }

    /// <summary>当前生效的会话密钥代际号（初始鉴权后为 1，每次透明 Rekey 递增 1）。</summary>
    public uint KeyEpoch
    {
        get => _activeCrypto.Epoch;
        internal set
        {
            lock (_rekeyLock)
            {
                var cur = _activeCrypto;
                _activeCrypto = cur.With(cur.Key, cur.Seed, value);
            }
        }
    }

    /// <summary>当前会话用于流加密或 AEAD Nonce 派生的 32 位随机种子。</summary>
    public uint CryptoSeed
    {
        get => _activeCrypto.Seed;
        set
        {
            lock (_rekeyLock)
            {
                var cur = _activeCrypto;
                _activeCrypto = cur.With(cur.Key, value, cur.Epoch == 0 && value != 0 ? 1u : cur.Epoch);
            }
        }
    }

    /// <summary>当前会话级 AEAD 密钥的只读字节切片视图。</summary>
    public ReadOnlySpan<byte> SessionKey => _activeCrypto.Key;

    /// <summary>当前会话是否已激活 AEAD 认证加密。</summary>
    public bool IsAeadActive => _protocolOptions.AeadCipher is not null && _activeCrypto.Key.Length > 0;

    /// <inheritdoc />
    uint ISessionCryptoContext.SecondaryCryptoSeed => _pendingCrypto?.Seed ?? 0u;

    /// <inheritdoc />
    ReadOnlySpan<byte> ISessionCryptoContext.SecondarySessionKey =>
        _pendingCrypto is { } pending ? pending.Key : ReadOnlySpan<byte>.Empty;

    /// <inheritdoc />
    AesGcmSessionCipher? ISessionCryptoContext.PrimaryAeadSessionCipher => _activeCrypto.CachedAesGcm;

    /// <inheritdoc />
    AesGcmSessionCipher? ISessionCryptoContext.SecondaryAeadSessionCipher => _pendingCrypto?.CachedAesGcm;

    /// <inheritdoc />
    void ISessionCryptoContext.OnDecryptedWithPrimaryKey(ushort protoId, uint messageId) =>
        _lastPacketUsedPendingKey = false;

    /// <inheritdoc />
    void ISessionCryptoContext.OnDecryptedWithSecondaryKey(ushort protoId, uint messageId) =>
        _lastPacketUsedPendingKey = true;

    /// <summary>当前会话级 AEAD 密钥字节数组（为空数组时回退至默认种子加密）。</summary>
    public byte[] SessionKeyBytes
    {
        get => _activeCrypto.Key;
        set
        {
            var nextKey = value ?? [];
            lock (_rekeyLock)
            {
                var cur = _activeCrypto;
                _activeCrypto = cur.With(nextKey, cur.Seed, cur.Epoch == 0 && nextKey.Length > 0 ? 1u : cur.Epoch);
            }
        }
    }

    internal void SetActiveCrypto(byte[] key, uint seed, uint epoch)
    {
        lock (_rekeyLock)
        {
            // 新鉴权/断线恢复建立独立序号空间（继承当前游标值保持单调，并清空显式 messageId 守卫）；恢复场景由调用方随后按暂存快照覆写 OutboundSequence
            var carried = Volatile.Read(ref _activeCrypto.NonceSpace.Sequence);
            _activeCrypto = new SessionCryptoState(key ?? [], seed, epoch, new OutboundNonceSpace(carried));
            _pendingCrypto = null;
            Volatile.Write(ref _rekeyInFlight, 0);
            _lastPacketUsedPendingKey = false;
        }
    }

    internal bool TryBeginRekey(out uint nextEpoch, out byte[] rekeySalt16)
    {
        nextEpoch = 0;
        rekeySalt16 = [];

        var owner = IsSideChannel && PrimarySession is { } primary ? primary : this;
        var cur = owner._activeCrypto;
        if (_protocolOptions.AeadCipher is null || cur.Key.Length != AesGcmPacketCipher.KeyBytes || !owner.IsAuthenticated || !owner.IsConnected)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref owner._rekeyInFlight, 1, 0) != 0)
        {
            return false;
        }

        lock (owner._rekeyLock)
        {
            cur = owner._activeCrypto;
            if (cur.Key.Length != AesGcmPacketCipher.KeyBytes)
            {
                Volatile.Write(ref owner._rekeyInFlight, 0);
                return false;
            }

            nextEpoch = cur.Epoch == 0 ? 2u : checked(cur.Epoch + 1u);
            rekeySalt16 = new byte[PixiuSecurityPrimitives.RekeySaltBytes];
            RandomNumberGenerator.Fill(rekeySalt16);

            PixiuSecurityPrimitives.DeriveRekeySessionMaterial(
                cur.Key,
                cur.Seed,
                nextEpoch,
                rekeySalt16,
                owner.RoleId,
                out var nextKey,
                out var nextSeed);

            var pendingState = new SessionCryptoState(nextKey, nextSeed, nextEpoch, new OutboundNonceSpace(0u));
            owner._pendingCrypto = pendingState;
            owner._lastPacketUsedPendingKey = false;
            lock (owner._replayLock)
            {
                owner._pendingReplayWindow = default;
            }

            if (Volatile.Read(ref owner._unreliableChannel) is { } side)
            {
                side._pendingCrypto = pendingState;
            }

            return true;
        }
    }

    internal void AbortPendingRekey()
    {
        var owner = IsSideChannel && PrimarySession is { } primary ? primary : this;
        lock (owner._rekeyLock)
        {
            owner._pendingCrypto = null;
            owner._lastPacketUsedPendingKey = false;
            lock (owner._replayLock)
            {
                owner._pendingReplayWindow = default;
            }
            if (Volatile.Read(ref owner._unreliableChannel) is { } side)
            {
                side._pendingCrypto = null;
            }
            Volatile.Write(ref owner._rekeyInFlight, 0);
        }
    }

    internal bool TryCommitPendingRekey(uint ackedEpoch, uint ackMessageId)
    {
        var owner = IsSideChannel && PrimarySession is { } primary ? primary : this;
        if (!owner._lastPacketUsedPendingKey)
        {
            return false;
        }

        lock (owner._rekeyLock)
        {
            var pending = owner._pendingCrypto;
            if (pending is null || pending.Key.Length != AesGcmPacketCipher.KeyBytes || pending.Epoch != ackedEpoch)
            {
                return false;
            }

            // 新代际状态自带独立序号空间（推送游标从 0 起步、显式 messageId 守卫为空），仍持有旧状态的并发发送方只会递增旧计数器
            owner._activeCrypto = pending;
            owner._pendingCrypto = null;
            owner._lastPacketUsedPendingKey = false;
            lock (owner._replayLock)
            {
                // 不能整体 Reset：过渡期已用新代际密钥验收的序号（1..K）必须继承，否则可被原样重放。
                var committedWindow = owner._pendingReplayWindow;
                if (ackMessageId != 0)
                {
                    committedWindow.TryAccept(ackMessageId);
                }
                owner.ReplayWindow = committedWindow;
                owner._pendingReplayWindow = default;
            }

            if (Volatile.Read(ref owner._unreliableChannel) is { } side)
            {
                side._activeCrypto = pending;
                side._pendingCrypto = null;
            }

            Volatile.Write(ref owner._rekeyInFlight, 0);
            return true;
        }
    }

    /// <summary>
    /// 线程安全地对上行消息序号执行 64 位滑动窗口防重放判定。
    /// 副通道与主通道共享同一密钥、种子与方向域，因此一律路由至主通道（Owner）的唯一窗口并加锁，
    /// 杜绝同一 <c>(ProtoId, MessageId)</c> 在两条通道上各自被接受一次（跨通道重放与 Nonce 复用）。
    /// </summary>
    /// <param name="messageId">上行帧携带的消息序号。</param>
    /// <param name="usedPendingKey">该帧是否由 Rekey 过渡期的待生效密钥解密；为 <see langword="true"/> 时写入独立的新代际窗口。</param>
    /// <returns>序号首次出现且未跌出窗口返回 <see langword="true"/>；重放、过旧或为 0 返回 <see langword="false"/>。</returns>
    internal bool TryAcceptInbound(uint messageId, bool usedPendingKey = false)
    {
        var owner = CryptoOwner;
        lock (owner._replayLock)
        {
            var window = usedPendingKey ? owner._pendingReplayWindow : owner.ReplayWindow;
            if (!window.TryAccept(messageId)) return false;
            if (usedPendingKey) owner._pendingReplayWindow = window;
            else owner.ReplayWindow = window;
            return true;
        }
    }

    /// <summary>在防重放锁内取得主通道上行滑动窗口的一致性快照（用于断线暂存）。</summary>
    internal ReplayWindow64 SnapshotReplayWindow()
    {
        var owner = CryptoOwner;
        lock (owner._replayLock)
        {
            return owner.ReplayWindow;
        }
    }

    /// <summary>
    /// 在防重放锁内获取单会话限频日志采样槽位与当前滑动窗口高水位序号（前 5 次全量记录，之后每 5 秒最多采样 1 条并附带期间抑制条数）。
    /// </summary>
    /// <param name="usedPendingKey">是否读取 Rekey 过渡期新代际窗口高水位。</param>
    /// <param name="windowMaxSeq">输出当前滑动窗口已接受的最大合法序号。</param>
    /// <param name="suppressedCount">输出自上一条已打印日志以来被限频抑制的同类拦截条数。</param>
    /// <returns>允许本次打印诊断日志返回 <see langword="true"/>；被限频抑制返回 <see langword="false"/>。</returns>
    internal bool TryAcquireReplayLogSlot(bool usedPendingKey, out ulong windowMaxSeq, out long suppressedCount)
    {
        var owner = CryptoOwner;
        var nowMs = Environment.TickCount64;
        lock (owner._replayLock)
        {
            windowMaxSeq = usedPendingKey ? owner._pendingReplayWindow.MaxSequence : owner.ReplayWindow.MaxSequence;
            if (owner._replayLogBurstCount < ReplayLogBurstLimit
                || nowMs - owner._replayLogLastUtcMs >= ReplayLogIntervalMs)
            {
                if (owner._replayLogBurstCount < ReplayLogBurstLimit)
                {
                    owner._replayLogBurstCount++;
                }
                owner._replayLogLastUtcMs = nowMs;
                suppressedCount = owner._replayLogSuppressedCount;
                owner._replayLogSuppressedCount = 0;
                return true;
            }

            owner._replayLogSuppressedCount++;
            suppressedCount = 0;
            return false;
        }
    }

    /// <summary>在防重放锁内还原主通道上行滑动窗口（用于断线重连恢复）。</summary>
    internal void RestoreReplayWindow(ReplayWindow64 window)
    {
        var owner = CryptoOwner;
        lock (owner._replayLock)
        {
            owner.ReplayWindow = window;
        }
    }

    /// <summary>鉴权通过后下发的 128 位断线无缝重连令牌。</summary>
    public byte[] ReconnectToken
    {
        get => _reconnectToken;
        set => _reconnectToken = value ?? [];
    }

    /// <summary>指示该会话是否已通过网关鉴权或断线重连恢复校验。</summary>
    public bool IsAuthenticated { get; set; }

    /// <summary>用于实时战斗转发热路径的数值型场景实例 ID（副通道实时委托读取主通道，消除切图过时问题）。</summary>
    public long CurrentSceneId
    {
        get => IsSideChannel && PrimarySession is { } primary ? primary.CurrentSceneId : _currentSceneId;
        set
        {
            if (IsSideChannel && PrimarySession is { } primary)
            {
                primary.CurrentSceneId = value;
            }
            else
            {
                _currentSceneId = value;
            }
        }
    }

    /// <summary>由服务端权威分配的当前逻辑或实例场景键（副通道实时委托读取主通道，消除切图过时问题）。</summary>
    public string CurrentSceneKey
    {
        get => IsSideChannel && PrimarySession is { } primary ? primary.CurrentSceneKey : _currentSceneKey;
        set
        {
            if (IsSideChannel && PrimarySession is { } primary)
            {
                primary.CurrentSceneKey = value ?? string.Empty;
            }
            else
            {
                _currentSceneKey = value ?? string.Empty;
            }
        }
    }

    /// <summary>用于实时战斗数据包直连转发的目标战斗服节点 ID（副通道实时委托读取主通道，消除切图过时问题）。</summary>
    public string BattleNodeId
    {
        get => IsSideChannel && PrimarySession is { } primary ? primary.BattleNodeId : _battleNodeId;
        set
        {
            if (IsSideChannel && PrimarySession is { } primary)
            {
                primary.BattleNodeId = value ?? string.Empty;
            }
            else
            {
                _battleNodeId = value ?? string.Empty;
            }
        }
    }

    /// <summary>单调递增的路由纪元版本号，每次切图或无缝重连时递增以防范乱序旧包。</summary>
    public int RouteVersion { get; set; }

    /// <summary>指示当前会话是否为挂载在 TCP/KCP 主通道之上的辅助不可靠 UDP 副通道。</summary>
    public bool IsSideChannel { get; internal set; }

    /// <summary>当 <see cref="IsSideChannel"/> 为 <see langword="true"/> 时，指向其所属的可靠主通道会话。</summary>
    public GatewaySession? PrimarySession { get; internal set; }

    /// <summary>当前主会话已绑定的不可靠 UDP 副通道，用于卸载 Normal/Low 优先级下行流量。</summary>
    public GatewaySession? UnreliableChannel => Volatile.Read(ref _unreliableChannel);

    /// <summary>指示当前主会话是否已挂载且处于活跃连接状态的不可靠 UDP 副通道。</summary>
    public bool HasActiveUnreliableChannel => Volatile.Read(ref _unreliableChannel) is { IsConnected: true };

    /// <summary>
    /// 初始化网关客户端会话实例。
    /// </summary>
    /// <param name="protocolOptions">协议编解码与加密配置项。</param>
    /// <param name="maxPacketsPerSec">单会话持续上行包速率限制（0 表示不限流）。</param>
    /// <param name="burstPackets">启用限流时的令牌桶突发容量（默认 100）。</param>
    /// <param name="aeadRekeyThreshold">启用 AEAD 加密时触发自动透明 Rekey 的 31 位序号软阈值（0 表示禁用自动触发）。</param>
    /// <param name="aeadHardSequenceLimit">启用 AEAD 加密时拒绝 Nonce 回绕的 31 位序号硬上限围栏。</param>
    /// <param name="onRekeyThresholdReached">下行主动推送序号越过软阈值时的回调。</param>
    /// <param name="onHardSequenceLimitReached">下行主动推送序号触及硬上限围栏时的熔断回调。</param>
    public GatewaySession(
        ProtocolOptions protocolOptions,
        double maxPacketsPerSec = 0,
        double burstPackets = 100,
        uint aeadRekeyThreshold = 0x7000_0000u,
        uint aeadHardSequenceLimit = 0x7FFF_FFF0u,
        Action<GatewaySession>? onRekeyThresholdReached = null,
        Action<GatewaySession>? onHardSequenceLimitReached = null)
    {
        _protocolOptions = protocolOptions;
        _aeadRekeyThreshold = aeadRekeyThreshold;
        _aeadHardSequenceLimit = aeadHardSequenceLimit == 0 ? 0x7FFF_FFF0u : Math.Min(aeadHardSequenceLimit, 0x7FFF_FFFFu);
        _onRekeyThresholdReached = onRekeyThresholdReached;
        _onHardSequenceLimitReached = onHardSequenceLimitReached;
        if (maxPacketsPerSec > 0)
        {
            _rateBucket = new TokenBucket(burstPackets, maxPacketsPerSec);
        }
    }

    /// <summary>
    /// 在热路径上尝试消耗一次会话级限流令牌；若未配置限流器则直接放行。
    /// </summary>
    /// <returns>允许处理该包返回 <see langword="true"/>；超限应丢弃返回 <see langword="false"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryConsumeRateLimit() => _rateBucket is null || _rateBucket.TryConsume();

    /// <summary>
    /// 将已完成握手鉴权的 UDP 副通道原子挂载到当前可靠主通道会话，并同步身份、密钥与路由元数据。
    /// </summary>
    /// <param name="udpSideChannel">待绑定的不可靠 UDP 副通道会话。</param>
    /// <returns>若此前已挂载其他旧副通道则返回该旧会话以便调用方优雅关闭；否则返回 <see langword="null"/>。</returns>
    public GatewaySession? AttachUnreliableChannel(GatewaySession udpSideChannel)
    {
        udpSideChannel.IsSideChannel = true;
        udpSideChannel.PrimarySession = this;
        udpSideChannel.PlayerId = PlayerId;
        udpSideChannel.RoleId = RoleId;
        lock (_rekeyLock)
        {
            udpSideChannel._activeCrypto = _activeCrypto;
            udpSideChannel._pendingCrypto = _pendingCrypto;
        }
        udpSideChannel.IsAuthenticated = true;

        var previous = Interlocked.Exchange(ref _unreliableChannel, udpSideChannel);
        if (ReferenceEquals(previous, udpSideChannel))
        {
            return null;
        }

        return previous;
    }

    /// <summary>
    /// 原子解绑当前挂载的不可靠 UDP 副通道。
    /// </summary>
    /// <param name="expected">可选的预期副通道实例；若不为 <see langword="null"/>，仅当当前挂载对象与之引用相同时才执行 CAS 解绑。</param>
    /// <returns>实际被解绑的副通道会话实例；若未匹配或原本为空则返回 <see langword="null"/>。</returns>
    public GatewaySession? DetachUnreliableChannel(GatewaySession? expected = null)
    {
        if (expected is null)
        {
            return Interlocked.Exchange(ref _unreliableChannel, null);
        }

        var prev = Interlocked.CompareExchange(ref _unreliableChannel, null, expected);
        return ReferenceEquals(prev, expected) ? prev : null;
    }

    /// <summary>
    /// 根据下行消息优先级解析最优发送通道，实现双通道动态分流：
    /// <see cref="OutboundPriority.Critical"/> 始终走可靠主连接（TCP/KCP）；
    /// <see cref="OutboundPriority.Normal"/> 与 <see cref="OutboundPriority.Low"/> 在 UDP 副通道可用时自动卸载至副通道，否则平滑回退主连接。
    /// </summary>
    /// <param name="priority">当前待发送批次的 QoS 优先级。</param>
    /// <param name="offloadedToSideChannel">输出是否成功卸载到不可靠 UDP 副通道。</param>
    /// <returns>最终用于实际写入 Socket 的目标网关会话。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GatewaySession ResolveOutboundChannel(OutboundPriority priority, out bool offloadedToSideChannel)
    {
        if (priority != OutboundPriority.Critical)
        {
            var udp = Volatile.Read(ref _unreliableChannel);
            if (udp is { IsConnected: true })
            {
                offloadedToSideChannel = true;
                return udp;
            }
        }

        offloadedToSideChannel = false;
        return this;
    }

    /// <summary>
    /// 零反射编码并异步发送已标注 <see cref="PixiuMessageAttribute"/> 的强类型协议消息（自动提取编译期注册的 <c>ProtoId</c> 与编码器）。
    /// </summary>
    public ValueTask SendPacketAsync<TMessage>(
        in TMessage message,
        uint messageId = 0,
        CancellationToken cancellationToken = default)
    {
        var payload = PixiuPacketSerializer<TMessage>.Encode(in message, out var protoId);
        return SendPacketAsync(protoId, messageId, payload.AsSpan(), cancellationToken);
    }

    /// <summary>
    /// 编码并异步发送单个游戏协议包（使用 <see cref="ArrayPool{T}"/> 池化缓冲并在发送完成后自动归还）。
    /// </summary>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读内存。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示异步发送完成的任务。</returns>
    public ValueTask SendPacketAsync(
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) =>
        SendPacketAsync(protoId, messageId, payload.Span, cancellationToken);

    internal uint AllocateOutboundSequence() => AllocateOutboundSequence(CryptoOwner._activeCrypto);

    private uint AllocateOutboundSequence(SessionCryptoState crypto)
    {
        var owner = CryptoOwner;
        var isAead = _protocolOptions.AeadCipher is not null && crypto.Key.Length > 0;
        // 计数器归属于调用方已捕获的密钥状态：密钥与序号永远成对使用，Rekey 提交不会把新密钥的序号泄漏给旧密钥（反之亦然）
        var seq = Interlocked.Increment(ref crypto.NonceSpace.Sequence);

        if (isAead)
        {
            if (seq >= owner._aeadHardSequenceLimit || seq >= ServerPushSequenceFlag || seq == 0)
            {
                owner._onHardSequenceLimitReached?.Invoke(owner);
                throw new InvalidOperationException(
                    $"AEAD outbound sequence hard limit ({owner._aeadHardSequenceLimit}) reached before session rekey completed; refusing to wrap Nonce.");
            }

            if (owner._aeadRekeyThreshold > 0 &&
                seq >= owner._aeadRekeyThreshold &&
                Volatile.Read(ref owner._rekeyInFlight) == 0 &&
                ReferenceEquals(crypto, owner._activeCrypto))
            {
                owner._onRekeyThresholdReached?.Invoke(owner);
            }

            return ServerPushSequenceFlag | seq;
        }

        var low = seq & 0x7FFF_FFFFu;
        if (low == 0)
        {
            low = 1u;
        }
        return ServerPushSequenceFlag | low;
    }

    /// <summary>
    /// 解析下行帧最终上线的 messageId（与 AEAD Nonce 一一对应）：
    /// <c>0</c> 分配服务端主动推送序号；AEAD 模式下显式 messageId 若侵占推送域（Bit 31）或与最近已用 <c>(ProtoId, MessageId)</c> 重复，
    /// 则改派为新的推送序号并累加改派计数，确保同一密钥下任何 Nonce 至多使用一次。
    /// </summary>
    /// <summary>
    /// 按当前生效密钥状态解析下行帧最终上线的 messageId（规则同 <see cref="SendPacketAsync(ushort, uint, ReadOnlySpan{byte}, CancellationToken)"/>）。
    /// </summary>
    /// <remarks>
    /// 显式 messageId 契约（AEAD 模式）：业务层仅应以客户端请求序号（<c>1..0x7FFF_FFFF</c>）作为关联应答的显式 messageId，
    /// 且同一请求在同一 ProtoId 下至多应答一次；Bit 31 置位的显式值或同一密钥下最近 <see cref="ExplicitMessageIdGuardCapacity"/> 次内重复的
    /// <c>(ProtoId, MessageId)</c> 将被改派为新的服务端推送序号（客户端将其视为主动推送而非 RPC 应答），守卫随 Rekey 提交自动重置。
    /// </remarks>
    internal uint ResolveOutboundMessageId(ushort protoId, uint messageId) =>
        ResolveOutboundMessageId(CryptoOwner._activeCrypto, protoId, messageId);

    private uint ResolveOutboundMessageId(SessionCryptoState crypto, ushort protoId, uint messageId)
    {
        if (messageId == 0)
        {
            return AllocateOutboundSequence(crypto);
        }

        if (_protocolOptions.AeadCipher is null || crypto.Key.Length == 0)
        {
            return messageId;
        }

        if ((messageId & ServerPushSequenceFlag) == 0 && crypto.NonceSpace.TryRegisterExplicit(protoId, messageId))
        {
            return messageId;
        }

        var owner = CryptoOwner;
        Interlocked.Increment(ref owner._explicitMessageIdReassignments);
        owner.OnExplicitMessageIdReassigned?.Invoke(owner);
        return AllocateOutboundSequence(crypto);
    }

    /// <summary>
    /// 编码并异步发送单个游戏协议包（基于 <see cref="ReadOnlySpan{T}"/> 避免调用侧多余堆分配）。
    /// </summary>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读字节切片。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示异步发送完成的任务。</returns>
    /// <remarks>
    /// <paramref name="messageId"/> 为 0 时自动分配服务端主动推送序号（Bit 31 置位）。AEAD 模式下显式 messageId 仅应为客户端请求序号（<c>1..0x7FFF_FFFF</c>），
    /// 且同一 <c>(ProtoId, MessageId)</c> 在同一密钥代际内至多下发一次：Bit 31 置位或与最近 <see cref="ExplicitMessageIdGuardCapacity"/> 次重复的显式值
    /// 会被自动改派为新的推送序号（计入 <see cref="ExplicitMessageIdReassignments"/>），以杜绝 AES-GCM Nonce 复用。
    /// </remarks>
    public ValueTask SendPacketAsync(
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected || cancellationToken.IsCancellationRequested)
        {
            return ValueTask.CompletedTask;
        }

        var crypto = _activeCrypto;
        // 所有未显式携带序号的服务端主动推送（messageId == 0）注入 MSB=1 的单调递增非零序号（0x8000_0001..0xFFFF_FFFF），
        // 与客户端关联请求序号（1..0x7FFF_FFFF）密码学域彻底隔离，同时显式标记 S→C（0x4159）方向域，杜绝 AES-256-GCM Nonce 冲突；
        // 序号与密钥取自同一个已捕获的状态对象，并发 Rekey 提交无法在二者之间插入
        var effectiveMsgId = ResolveOutboundMessageId(crypto, protoId, messageId);
        int len;
        byte[] rented;
        if (crypto.CachedAesGcm is not null && _protocolOptions.FrameCodec is DefaultGamePacketFrameCodec)
        {
            len = GamePacketEncoder.EncodeSinglePooled(
                protoId,
                effectiveMsgId,
                payload,
                crypto.Seed,
                _protocolOptions,
                out rented,
                crypto.Key,
                PacketDirection.ServerToClient,
                crypto.CachedAesGcm);
        }
        else
        {
            len = _protocolOptions.FrameCodec.EncodeSinglePooled(
                protoId,
                effectiveMsgId,
                payload,
                crypto.Seed,
                _protocolOptions,
                out rented,
                crypto.Key,
                PacketDirection.ServerToClient);
        }

        return SendPooledAndReturnAsync(rented, len, cancellationToken);
    }

    /// <summary>
    /// 强制以明文（<c>CryptoSeed = 0</c>、空 AEAD 密钥）编码并发送握手控制应答（如 <c>AuthRes</c> / <c>ReconnectRes</c>），
    /// 允许网关在将握手应答写入网卡前就预先完成会话加密状态激活与 <see cref="SessionRegistry"/> 角色绑定，彻底消除客户端首包竞态窗口。
    /// </summary>
    internal ValueTask SendPlaintextControlPacketAsync(
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected || cancellationToken.IsCancellationRequested)
        {
            return ValueTask.CompletedTask;
        }

        var effectiveMsgId = messageId != 0 ? messageId : AllocateOutboundSequence();
        var len = _protocolOptions.FrameCodec.EncodeSinglePooled(
            protoId,
            effectiveMsgId,
            payload,
            0u,
            _protocolOptions,
            out var rented,
            ReadOnlySpan<byte>.Empty,
            PacketDirection.ServerToClient);

        return SendPooledAndReturnAsync(rented, len, cancellationToken);
    }

    private async ValueTask SendPooledAndReturnAsync(byte[] rented, int len, CancellationToken ct)
    {
        if (len <= 0)
        {
            if (rented.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        var skipPoolReturn = false;
        try
        {
            await SendAsync(rented.AsMemory(0, len), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 若底层 SendAsync 因未完成排空而抛出超时，严禁提前归还 ArrayPool 以免触发 UAF
            skipPoolReturn = true;
            throw;
        }
        catch (OperationCanceledException)
        {
            skipPoolReturn = true;
            throw;
        }
        finally
        {
            if (!skipPoolReturn && rented.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// 将多个同优先级下行帧连续编码进单个池化缓冲区并通过一次 Socket 系统调用批量发送。
    /// </summary>
    /// <param name="frames">已按协议 MTU 上限切分好的待发送帧批次。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次实际写入传输层的线上总字节数；若会话已断开或批次为空则返回 0。</returns>
    public async ValueTask<int> SendBatchAsync(
        ReadOnlyMemory<OutboundFrame> frames,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected || frames.IsEmpty || cancellationToken.IsCancellationRequested)
        {
            return 0;
        }

        var frameSpan = frames.Span;
        var crypto = _activeCrypto;
        var isAead = _protocolOptions.AeadCipher is not null && crypto.Key.Length > 0;
        var useCachedAead = crypto.CachedAesGcm is not null && _protocolOptions.FrameCodec is DefaultGamePacketFrameCodec;
        byte[] rented;
        int len;
        OutboundFrame[]? patched = null;
        try
        {
            // 仅在需要时（存在 messageId == 0 的推送帧，或 AEAD 模式下显式 messageId 被改派）才租用补丁数组，常见路径零拷贝；
            // 所有序号均取自与密钥同源的 crypto 状态，杜绝 Rekey 并发提交导致的 Nonce 复用
            for (var i = 0; i < frameSpan.Length; i++)
            {
                var f = frameSpan[i];
                if (f.MessageId != 0 && !isAead)
                {
                    continue;
                }

                var effective = ResolveOutboundMessageId(crypto, f.ProtoId, f.MessageId);
                if (effective == f.MessageId)
                {
                    continue;
                }

                if (patched is null)
                {
                    patched = ArrayPool<OutboundFrame>.Shared.Rent(frameSpan.Length);
                    frameSpan.CopyTo(patched);
                }

                patched[i] = new OutboundFrame(f.ProtoId, effective, f.Payload);
            }

            ReadOnlySpan<OutboundFrame> encodeSpan = patched is null ? frameSpan : patched.AsSpan(0, frameSpan.Length);
            len = useCachedAead
                ? GamePacketEncoder.EncodeBatchPooled(encodeSpan, crypto.Seed, _protocolOptions, out rented, crypto.Key, PacketDirection.ServerToClient, crypto.CachedAesGcm)
                : _protocolOptions.FrameCodec.EncodeBatchPooled(encodeSpan, crypto.Seed, _protocolOptions, out rented, crypto.Key, PacketDirection.ServerToClient);
        }
        finally
        {
            if (patched is not null)
            {
                ArrayPool<OutboundFrame>.Shared.Return(patched, clearArray: true);
            }
        }

        if (len == 0)
        {
            if (rented.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return 0;
        }

        var skipPoolReturn = false;
        try
        {
            await SendAsync(rented.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
            return CloseReason is CloseReason.SendTimeout or CloseReason.BackpressureExceeded ? 0 : len;
        }
        catch (TimeoutException)
        {
            // 若底层发送超时或被取消且尚未确认排空，禁止提前归还 ArrayPool 防止 UAF
            skipPoolReturn = true;
            throw;
        }
        catch (OperationCanceledException)
        {
            skipPoolReturn = true;
            throw;
        }
        finally
        {
            if (!skipPoolReturn && rented.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// 彻底重置会话的全部业务、加密、防重放、限流、路由及双通道引用字段，确保对象池回收复用时零脏数据残留。
    /// </summary>
    public override void Reset()
    {
        PlayerId = 0;
        RoleId = 0;
        _activeCrypto = SessionCryptoState.CreateInitial();
        _pendingCrypto = null;
        _reconnectToken = [];
        Interlocked.Exchange(ref _explicitMessageIdReassignments, 0);
        Volatile.Write(ref _rekeyInFlight, 0);
        _lastPacketUsedPendingKey = false;
        lock (_replayLock)
        {
            ReplayWindow.Reset();
            _pendingReplayWindow = default;
            _replayLogBurstCount = 0;
            _replayLogLastUtcMs = 0;
            _replayLogSuppressedCount = 0;
        }
        _rateBucket?.Reset();
        IsAuthenticated = false;
        _currentSceneId = 0;
        _currentSceneKey = string.Empty;
        _battleNodeId = string.Empty;
        RouteVersion = 0;
        IsSideChannel = false;
        PrimarySession = null;
        Interlocked.Exchange(ref _unreliableChannel, null);
        base.Reset();
    }
}
