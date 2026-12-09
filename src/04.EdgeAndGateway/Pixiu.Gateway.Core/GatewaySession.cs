using System.Buffers;
using System.Runtime.CompilerServices;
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
    private readonly ProtocolOptions _protocolOptions;
    private GatewaySession? _unreliableChannel;
    private byte[] _sessionKey = [];
    private byte[] _reconnectToken = [];
    private TokenBucket? _rateBucket;
    private long _currentSceneId;
    private string _currentSceneKey = string.Empty;
    private string _battleNodeId = string.Empty;
    private uint _outboundSeq;
    internal ReplayWindow64 ReplayWindow;

    /// <summary>服务端下行发包序号，在副通道上与主通道共享以保障 AES-GCM Nonce 单调永不冲突。</summary>
    internal uint OutboundSequence
    {
        get => Volatile.Read(ref _outboundSeq);
        set => Volatile.Write(ref _outboundSeq, value);
    }

    /// <summary>已鉴权账号或玩家的全局唯一标识。</summary>
    public long PlayerId { get; set; }

    /// <summary>已鉴权角色的全局唯一标识。</summary>
    public long RoleId { get; set; }

    /// <summary>当前会话用于流加密或 AEAD Nonce 派生的 32 位随机种子。</summary>
    public uint CryptoSeed { get; set; }

    /// <summary>当前会话级 AEAD 密钥的只读字节切片视图。</summary>
    public ReadOnlySpan<byte> SessionKey => _sessionKey;

    /// <summary>当前会话级 AEAD 密钥字节数组（为空数组时回退至默认种子加密）。</summary>
    public byte[] SessionKeyBytes
    {
        get => _sessionKey;
        set => _sessionKey = value ?? [];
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
    public GatewaySession(ProtocolOptions protocolOptions, double maxPacketsPerSec = 0, double burstPackets = 100)
    {
        _protocolOptions = protocolOptions;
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
        udpSideChannel.CryptoSeed = CryptoSeed;
        udpSideChannel.SessionKeyBytes = _sessionKey;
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

    internal uint AllocateOutboundSequence()
    {
        var owner = IsSideChannel && PrimarySession is { } primary ? primary : this;
        uint next;
        do
        {
            next = Interlocked.Increment(ref owner._outboundSeq);
        } while (next == 0);

        return next;
    }

    /// <summary>
    /// 编码并异步发送单个游戏协议包（基于 <see cref="ReadOnlySpan{T}"/> 避免调用侧多余堆分配）。
    /// </summary>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读字节切片。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示异步发送完成的任务。</returns>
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

        // 所有未显式携带序号的服务端主动推送（messageId == 0）必须注入单调递增非零序号，
        // 同时显式标记 S→C（0x4159）方向域，杜绝 AES-256-GCM 同一会话内 Nonce 复用或双向撞 Nonce
        var effectiveMsgId = messageId != 0 ? messageId : AllocateOutboundSequence();
        var len = _protocolOptions.FrameCodec.EncodeSinglePooled(
            protoId,
            effectiveMsgId,
            payload,
            CryptoSeed,
            _protocolOptions,
            out var rented,
            _sessionKey,
            PacketDirection.ServerToClient);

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
        var hasZeroMsgId = false;
        for (var i = 0; i < frameSpan.Length; i++)
        {
            if (frameSpan[i].MessageId == 0)
            {
                hasZeroMsgId = true;
                break;
            }
        }

        byte[] rented;
        int len;
        if (!hasZeroMsgId)
        {
            len = _protocolOptions.FrameCodec.EncodeBatchPooled(
                frameSpan,
                CryptoSeed,
                _protocolOptions,
                out rented,
                _sessionKey,
                PacketDirection.ServerToClient);
        }
        else
        {
            var patched = ArrayPool<OutboundFrame>.Shared.Rent(frameSpan.Length);
            try
            {
                for (var i = 0; i < frameSpan.Length; i++)
                {
                    var f = frameSpan[i];
                    patched[i] = f.MessageId != 0
                        ? f
                        : new OutboundFrame(f.ProtoId, AllocateOutboundSequence(), f.Payload);
                }

                len = _protocolOptions.FrameCodec.EncodeBatchPooled(
                    patched.AsSpan(0, frameSpan.Length),
                    CryptoSeed,
                    _protocolOptions,
                    out rented,
                    _sessionKey,
                    PacketDirection.ServerToClient);
            }
            finally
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
            return CloseReason == CloseReason.SendTimeout ? 0 : len;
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
        CryptoSeed = 0;
        _sessionKey = [];
        _reconnectToken = [];
        _outboundSeq = 0;
        ReplayWindow.Reset();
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
