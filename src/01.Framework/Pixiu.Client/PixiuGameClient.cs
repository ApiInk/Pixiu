using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.Client;

/// <summary>
/// 通用游戏客户端 / 压测机器人配置选项（100% NativeAOT 零反射，可直接复用于 Unity 客户端或压测机器人）。
/// </summary>
public sealed class PixiuClientOptions
{
    /// <summary>协议编解码、自定义帧头（<see cref="IPacketFrameCodec"/>）、压缩与加解密配置。</summary>
    public ProtocolOptions Protocol { get; set; } = new();

    /// <summary>自动心跳保活间隔（默认 5 秒；设为 <see cref="TimeSpan.Zero"/> 表示禁用自动心跳）。</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>底层网络建连超时时间（默认 5 秒）。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>WebSocket (<c>wss://</c>) 开发环境是否忽略自签名 TLS 证书校验（默认 <see langword="false"/>，生产严禁开启）。</summary>
    public bool IgnoreTlsCertificateErrors { get; set; }

    /// <summary>客户端入站业务消息有界缓冲容量（默认 4096 帧）。</summary>
    public int InboundChannelCapacity { get; set; } = 4096;

    /// <summary><see cref="PixiuGameClient.RequestAsync{TRequest, TResponse}"/> 的默认单次请求等待应答超时时长（默认 10 秒）。</summary>
    public TimeSpan DefaultRequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>启用 AEAD 加密时的客户端出站 31 位序号硬上限围栏（默认 <c>0x7FFF_FFF0</c>），触及上限且未收到服务端 Rekey 时拒绝回绕发包。</summary>
    public uint AeadHardSequenceLimit { get; set; } = 0x7FFF_FFF0u;
}

/// <summary>
/// 登录排队实时状态推送快照（对应网关 <c>GatewayProtoIds.QueueStatusPush (1009)</c>）。
/// </summary>
/// <param name="State">排队状态码（0=排队中，1=队列爆满拒绝，2=已取消）。</param>
/// <param name="Position">当前 1-based 排队名次。</param>
/// <param name="TotalQueued">当前全服排队总人数。</param>
/// <param name="EstimatedWaitSeconds">预估等待秒数。</param>
public readonly record struct ClientQueueStatus(byte State, int Position, int TotalQueued, int EstimatedWaitSeconds);

/// <summary>
/// 网关维护或优雅停服倒计时通知（对应网关 <c>GatewayProtoIds.MaintenanceNoticePush (1011)</c>）。
/// </summary>
/// <param name="State">网关服务状态码（0=Open，1=Maintenance，2=Draining）。</param>
/// <param name="CountdownSeconds">停服倒计时秒数（0 表示立即拒接）。</param>
/// <param name="Reason">维护或停服公告文案。</param>
public readonly record struct ClientMaintenanceNotice(byte State, int CountdownSeconds, string Reason);

/// <summary>
/// 客户端接收到的解码后业务协议帧。
/// </summary>
public readonly record struct ClientInboundPacket(ushort ProtoId, uint MessageId, byte[] Payload);

/// <summary>
/// 客户端登录鉴权或断线重连执行结果。
/// </summary>
public sealed record ClientAuthResult(
    bool Success,
    long RoleId,
    uint CryptoSeed,
    byte[] ReconnectToken,
    int RouteVersion = 0,
    ClientMaintenanceNotice? MaintenanceNotice = null,
    ClientQueueStatus? RejectedQueueStatus = null);

/// <summary>
/// Pixiu 轻量级通用 C# 游戏客户端 SDK（支持 TCP 与 WebSocket/WSS，原生集成鉴权、开服排队回调、维护通知、自动心跳 RTT 与 15s 断线绿色通道无缝重连）。
/// </summary>
public sealed class PixiuGameClient : ISessionCryptoContext, IAsyncDisposable
{
    private readonly PixiuClientOptions _options;
    private readonly Channel<ClientInboundPacket> _inboundChannel;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, PendingRpcRequest> _pendingRequests = new();

    private sealed class PendingRpcRequest(ushort expectedReplyProtoId)
    {
        public ushort ExpectedReplyProtoId { get; } = expectedReplyProtoId;
        public TaskCompletionSource<ClientInboundPacket> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private TcpClient? _tcpClient;
    private NetworkStream? _tcpStream;
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _connCts;
    private Task? _recvTask;
    private Task? _heartbeatTask;

    private TaskCompletionSource<ClientAuthResult>? _pendingAuth;
    private TaskCompletionSource<ClientAuthResult>? _pendingReconnect;
    private ECDiffieHellman? _pendingAuthEcdh;
    private byte[]? _pendingAuthClientPub64;
    private bool _ownsPendingAuthEcdh;

    private sealed class ClientCryptoState(byte[] key, uint seed, uint epoch)
    {
        public static readonly ClientCryptoState Empty = new([], 0u, 0u);
        public byte[] Key { get; } = key;
        public uint Seed { get; } = seed;
        public uint Epoch { get; } = epoch;

        // 设计说明：代际切换后不主动 Dispose 旧状态的 AesGcmSessionCipher——接收循环与并发发送方可能仍持有旧状态引用，
        // 提前释放会引发用后释放；旧状态不再被引用后，底层 AesGcm 的 SafeHandle 由终结器安全回收。
        public AesGcmSessionCipher? CachedAesGcm { get; } =
            key.Length == AesGcmPacketCipher.KeyBytes ? new AesGcmSessionCipher(key) : null;
    }

    private const int PreviousKeyGracePackets = 64;
    private uint _messageSeq;
    private uint _previousMessageSeq;
    private volatile ClientCryptoState _activeCrypto = ClientCryptoState.Empty;
    private volatile ClientCryptoState _previousCrypto = ClientCryptoState.Empty;
    private int _primaryPacketsSinceRekey;
    private double _lastRttMs;
    private volatile bool _reconnectingPlainHandshake;
    private volatile bool _transportClosed = true;
    private int _disconnectNotified = 1;

    /// <summary>当前会话已协商的加密种子。</summary>
    public uint CryptoSeed
    {
        get => _activeCrypto.Seed;
        private set
        {
            var cur = _activeCrypto;
            _activeCrypto = new ClientCryptoState(cur.Key, value, cur.Epoch == 0 && value != 0 ? 1u : cur.Epoch);
        }
    }

    /// <inheritdoc />
    uint ISessionCryptoContext.CryptoSeed => _reconnectingPlainHandshake ? 0u : _activeCrypto.Seed;

    /// <summary>当前生效的会话密钥代际号（初始鉴权为 1，每次 Rekey 递增）。</summary>
    public uint KeyEpoch => _activeCrypto.Epoch;

    /// <summary>可选的 256 位 AEAD 会话密钥切片。</summary>
    public ReadOnlySpan<byte> SessionKey => _reconnectingPlainHandshake ? ReadOnlySpan<byte>.Empty : _activeCrypto.Key;

    /// <inheritdoc />
    uint ISessionCryptoContext.SecondaryCryptoSeed => _reconnectingPlainHandshake ? 0u : _previousCrypto.Seed;

    /// <inheritdoc />
    ReadOnlySpan<byte> ISessionCryptoContext.SecondarySessionKey => _reconnectingPlainHandshake ? ReadOnlySpan<byte>.Empty : _previousCrypto.Key;

    /// <inheritdoc />
    AesGcmSessionCipher? ISessionCryptoContext.PrimaryAeadSessionCipher => _reconnectingPlainHandshake ? null : _activeCrypto.CachedAesGcm;

    /// <inheritdoc />
    AesGcmSessionCipher? ISessionCryptoContext.SecondaryAeadSessionCipher => _reconnectingPlainHandshake ? null : _previousCrypto.CachedAesGcm;

    /// <inheritdoc />
    void ISessionCryptoContext.OnDecryptedWithPrimaryKey(ushort protoId, uint messageId)
    {
        if (protoId != GatewayProtoIds.RekeyNotify && _previousCrypto.Key.Length > 0)
        {
            // 保留短过渡窗口（64 帧）以容忍服务端多线程并发 SendPacketAsync 导致的极少量旧代际帧晚于新代际帧入队，
            // 过渡完成后立即清空旧密钥恢复原地零拷贝解密热路径
            if (Interlocked.Increment(ref _primaryPacketsSinceRekey) >= PreviousKeyGracePackets)
            {
                _previousCrypto = ClientCryptoState.Empty;
            }
        }
    }

    /// <summary>当会话自动完成透明密钥轮换（Rekey）并切换到新代际密钥时触发，参数为新密钥代际号。</summary>
    public event Action<uint>? SessionRekeyed;

    /// <summary>已鉴权的角色 ID。</summary>
    public long RoleId { get; private set; }

    /// <summary>最近一次鉴权下发的 16 字节断线无缝重连令牌。</summary>
    public byte[] ReconnectToken { get; private set; } = [];

    /// <summary>当前路由版本号（每次无缝重连成功后由网关递增返回）。</summary>
    public int RouteVersion { get; private set; }

    /// <summary>当底层 TCP/WebSocket 传输断开（对端主动关闭、网络故障或本地断开）时触发（每次连接严格触发一次）。</summary>
    public event Action<Exception?>? Disconnected;

    /// <summary>当前底层传输是否处于已连接状态。</summary>
    public bool IsConnected =>
        !_transportClosed &&
        ((_tcpClient is { Connected: true }) ||
         (_webSocket is { State: WebSocketState.Open }));

    /// <summary>最近一次心跳测得的往返延迟 RTT（毫秒）。</summary>
    public double LastRttMs => Volatile.Read(ref _lastRttMs);

    /// <summary>已解码的业务下行协议帧异步读取通道（不含内置心跳/排队/鉴权控制帧）。</summary>
    public ChannelReader<ClientInboundPacket> InboundPackets => _inboundChannel.Reader;

    /// <summary>当收到业务下行协议帧时触发。</summary>
    public event Action<ClientInboundPacket>? PacketReceived;

    /// <summary>当登录处于排队期并收到排位更新或爆满通知时触发。</summary>
    public event Action<ClientQueueStatus>? QueueStatusChanged;

    /// <summary>当收到网关维护拒接或停服排空倒计时通知时触发。</summary>
    public event Action<ClientMaintenanceNotice>? MaintenanceNoticeReceived;

    /// <summary>初始化通用游戏客户端实例。</summary>
    public PixiuGameClient(PixiuClientOptions? options = null)
    {
        _options = options ?? new PixiuClientOptions();
        _inboundChannel = Channel.CreateBounded<ClientInboundPacket>(
            new BoundedChannelOptions(Math.Max(64, _options.InboundChannelCapacity))
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
    }

    /// <summary>设置 256 位 AEAD 会话密钥（启用 AES-256-GCM 认证加密时使用）。</summary>
    public void SetSessionKey(byte[] sessionKey)
    {
        var key = sessionKey ?? [];
        var cur = _activeCrypto;
        _activeCrypto = new ClientCryptoState(key, cur.Seed, cur.Epoch == 0 && key.Length > 0 ? 1u : cur.Epoch);
        _previousCrypto = ClientCryptoState.Empty;
    }

    /// <summary>通过 TCP 连接到网关。</summary>
    public async Task ConnectTcpAsync(string host, int port, CancellationToken ct = default)
    {
        await DisconnectTransportOnlyAsync().ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_options.ConnectTimeout);

        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
        _tcpClient = tcp;
        _tcpStream = tcp.GetStream();
        _transportClosed = false;
        Volatile.Write(ref _disconnectNotified, 0);
        StartReceivePipeline();
    }

    /// <summary>通过 WebSocket（<c>ws://</c> 或 <c>wss://</c>）连接到网关。</summary>
    public async Task ConnectWebSocketAsync(Uri wsUri, CancellationToken ct = default)
    {
        await DisconnectTransportOnlyAsync().ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_options.ConnectTimeout);

        var ws = new ClientWebSocket();
        if (_options.IgnoreTlsCertificateErrors)
        {
#pragma warning disable CA5359 // 仅限显式开启的开发测试自签名证书跳过
            ws.Options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
#pragma warning restore CA5359
        }

        await ws.ConnectAsync(wsUri, linked.Token).ConfigureAwait(false);
        _webSocket = ws;
        _transportClosed = false;
        Volatile.Write(ref _disconnectNotified, 0);
        StartReceivePipeline();
    }

    /// <summary>
    /// 发起 <c>AuthReq</c> 登录鉴权，并自动处理排队等待（期间触发 <see cref="QueueStatusChanged"/>）与维护拒接通知。
    /// </summary>
    public async Task<ClientAuthResult> AuthenticateAsync(ReadOnlyMemory<byte> authPayload, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<ClientAuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _pendingAuth, tcs, null) is not null)
        {
            throw new InvalidOperationException("Another authentication handshake is already in flight.");
        }

        var timeout = _options.DefaultRequestTimeout > TimeSpan.Zero ? _options.DefaultRequestTimeout : TimeSpan.FromSeconds(10);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
            }
            else
            {
                tcs.TrySetException(new TimeoutException($"Authentication handshake timed out after {timeout.TotalMilliseconds:F0} ms."));
            }
        });

        try
        {
            await SendAsync(GatewayProtoIds.AuthReq, authPayload, timeoutCts.Token).ConfigureAwait(false);
            var res = await tcs.Task.ConfigureAwait(false);
            if (res.Success)
            {
                StartHeartbeatLoopIfEnabled();
            }
            return res;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingAuth, null, tcs);
        }
    }

    /// <summary>便捷重载：使用 64 位角色 ID 作为默认开发鉴权载荷发起登录（仅用于网关显式开启 <c>AllowInsecureDevAuth = true</c> 的本地测试环境）。</summary>
    public Task<ClientAuthResult> AuthenticateByRoleIdAsync(long roleId, CancellationToken ct = default)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, roleId);
        return AuthenticateAsync(payload, ct);
    }

    /// <summary>
    /// 使用由登录服务签发的 <c>HMAC-SHA256</c> 二进制身份票据发起生产级安全鉴权，默认自动执行 <c>ECDH (NIST P-256) + HKDF-SHA256</c> 前向安全密钥交换（零明文对称密钥上网，自动激活 256 位 <c>AES-GCM</c> 会话密钥）。
    /// </summary>
    /// <param name="signedTicket">登录服调用 <see cref="PixiuSecurityPrimitives.IssueSignedTicket"/> 签发的原始票据字节。</param>
    /// <param name="enableEcdhKeyExchange">是否启用临时 ECDH P-256 密钥交换（默认 <see langword="true"/>）。</param>
    /// <param name="preboundClientEcdh">若客户端临时公钥已在登录服签发阶段纳入票据 HMAC 绑定，传入对应的客户端 <see cref="ECDiffieHellman"/> 实例；为 <see langword="null"/> 时自动生成新临时密钥对并附加扩展尾块。</param>
    /// <param name="preboundClientPublicKey64">与 <paramref name="preboundClientEcdh"/> 对应的 64 字节公钥坐标。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<ClientAuthResult> AuthenticateWithTicketAsync(
        ReadOnlyMemory<byte> signedTicket,
        bool enableEcdhKeyExchange = true,
        ECDiffieHellman? preboundClientEcdh = null,
        ReadOnlyMemory<byte> preboundClientPublicKey64 = default,
        CancellationToken ct = default)
    {
        CleanupPendingEcdh();
        ReadOnlyMemory<byte> wirePayload = signedTicket;

        if (preboundClientEcdh is not null)
        {
            if (preboundClientPublicKey64.Length != PixiuSecurityPrimitives.P256PublicKeyBytes)
            {
                throw new ArgumentException("preboundClientPublicKey64 must be 64 bytes when preboundClientEcdh is supplied.", nameof(preboundClientPublicKey64));
            }
            _pendingAuthEcdh = preboundClientEcdh;
            _pendingAuthClientPub64 = preboundClientPublicKey64.ToArray();
            _ownsPendingAuthEcdh = false;
        }
        else if (enableEcdhKeyExchange)
        {
            _pendingAuthEcdh = PixiuSecurityPrimitives.CreateEphemeralP256(out var pub64);
            _pendingAuthClientPub64 = pub64;
            _ownsPendingAuthEcdh = true;
            wirePayload = PixiuSecurityPrimitives.AttachEphemeralEcdhPublicKey(signedTicket.Span, pub64);
        }

        try
        {
            return await AuthenticateAsync(wirePayload, ct).ConfigureAwait(false);
        }
        finally
        {
            CleanupPendingEcdh();
        }
    }

    private void CleanupPendingEcdh()
    {
        var ecdh = Interlocked.Exchange(ref _pendingAuthEcdh, null);
        _pendingAuthClientPub64 = null;
        if (_ownsPendingAuthEcdh && ecdh is not null)
        {
            ecdh.Dispose();
        }
        _ownsPendingAuthEcdh = false;
    }

    /// <summary>
    /// 使用上次登录保存的 16 字节 <see cref="ReconnectToken"/> 通过 TCP 执行断线宽限期绿色通道无缝重连（免排队）。
    /// </summary>
    public async Task<ClientAuthResult> ReconnectTcpAsync(string host, int port, CancellationToken ct = default)
    {
        EnsureHasReconnectToken();
        _reconnectingPlainHandshake = true;
        try
        {
            await ConnectTcpAsync(host, port, ct).ConfigureAwait(false);
            return await SendReconnectHandshakeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _reconnectingPlainHandshake = false;
        }
    }

    /// <summary>
    /// 使用上次登录保存的 16 字节 <see cref="ReconnectToken"/> 通过 WebSocket 执行断线宽限期绿色通道无缝重连（免排队）。
    /// </summary>
    public async Task<ClientAuthResult> ReconnectWebSocketAsync(Uri wsUri, CancellationToken ct = default)
    {
        EnsureHasReconnectToken();
        _reconnectingPlainHandshake = true;
        try
        {
            await ConnectWebSocketAsync(wsUri, ct).ConfigureAwait(false);
            return await SendReconnectHandshakeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _reconnectingPlainHandshake = false;
        }
    }

    /// <summary>主动发送 <c>QueueCancelReq</c> 退出登录排队队列。</summary>
    public ValueTask<uint> CancelQueueAsync(CancellationToken ct = default) =>
        SendAsync(GatewayProtoIds.QueueCancelReq, ReadOnlyMemory<byte>.Empty, ct);

    /// <summary>主动发送一次心跳探针（收到应答后自动更新 <see cref="LastRttMs"/>）。</summary>
    public ValueTask<uint> SendHeartbeatAsync(CancellationToken ct = default)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, Stopwatch.GetTimestamp());
        return SendAsync(GatewayProtoIds.HeartbeatReq, payload, ct);
    }

    /// <summary>
    /// 按配置的 <see cref="ProtocolOptions.FrameCodec"/>、压缩器与加密器编码并发送一条协议包，返回自增消息序号。
    /// </summary>
    public ValueTask<uint> SendAsync(ushort protoId, ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
        SendInternalAsync(protoId, payload, pendingSlot: null, ct);

    /// <summary>
    /// 零反射编码并发送一条已标注 <see cref="PixiuMessageAttribute"/> 的强类型消息（自动提取编译期注册的协议号与编码器），返回自增消息序号。
    /// </summary>
    public ValueTask<uint> SendAsync<TMessage>(in TMessage message, CancellationToken ct = default)
    {
        var bytes = PixiuPacketSerializer<TMessage>.Encode(in message, out var protoId);
        return SendInternalAsync(protoId, bytes, pendingSlot: null, ct);
    }

    /// <summary>
    /// 发送一条原始请求包并异步等待网关/Orleans 外围集群返回相同 <c>MessageId</c> 关联序号（及可选预期 <paramref name="expectedReplyProtoId"/>）的同步应答包。
    /// </summary>
    public async Task<ClientInboundPacket> RequestRawAsync(
        ushort requestProtoId,
        ReadOnlyMemory<byte> requestPayload,
        ushort expectedReplyProtoId = 0,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var effectiveTimeout = timeout ?? _options.DefaultRequestTimeout;
        var slot = new PendingRpcRequest(expectedReplyProtoId);
        var msgId = await SendInternalAsync(requestProtoId, requestPayload, slot, ct).ConfigureAwait(false);

        using var timeoutCts = effectiveTimeout > TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(effectiveTimeout)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
            : null;

        var waitToken = linkedCts?.Token ?? ct;
        try
        {
            return await slot.Tcs.Task.WaitAsync(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts is { IsCancellationRequested: true })
        {
            _pendingRequests.TryRemove(msgId, out _);
            throw new TimeoutException(
                $"Request protoId={requestProtoId} (msgId={msgId}) timed out after {effectiveTimeout.TotalMilliseconds:F0}ms waiting for reply protoId={expectedReplyProtoId}.");
        }
        finally
        {
            _pendingRequests.TryRemove(msgId, out _);
        }
    }

    /// <summary>
    /// 零反射发起强类型异步 RPC 风格请求：自动提取 <typeparamref name="TRequest"/> 协议号编码发送，等待关联应答并自动解码为 <typeparamref name="TResponse"/>（原生支持同一连接高并发并行调用）。
    /// </summary>
    public async Task<TResponse> RequestAsync<TRequest, TResponse>(
        TRequest request,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var reqBytes = PixiuPacketSerializer<TRequest>.Encode(in request, out var reqProtoId);
        var expectedReplyProtoId = PixiuPacketSerializer<TResponse>.IsRegistered
            ? PixiuPacketSerializer<TResponse>.ProtoId
            : (ushort)0;

        var replyPacket = await RequestRawAsync(reqProtoId, reqBytes, expectedReplyProtoId, timeout, ct).ConfigureAwait(false);
        return PixiuPacketSerializer<TResponse>.Decode(replyPacket.Payload);
    }

    private async ValueTask<uint> SendInternalAsync(
        ushort protoId,
        ReadOnlyMemory<byte> payload,
        PendingRpcRequest? pendingSlot,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(!IsConnected, this);

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        uint msgId = 0;
        byte[]? rented = null;
        try
        {
            var crypto = _reconnectingPlainHandshake ? ClientCryptoState.Empty : _activeCrypto;
            var isAead = _options.Protocol.AeadCipher is not null && crypto.Key.Length > 0;
            var limit = _options.AeadHardSequenceLimit == 0 ? 0x7FFF_FFF0u : Math.Min(_options.AeadHardSequenceLimit, 0x7FFF_FFFFu);
            var next = NextOutboundSequence(isAead);

            // 对所有发送（含即发即弃消息）跳过仍处于挂起等待的关联序号，确保任何上行帧序号绝不等于在途请求序号
            // （例如 Rekey 重置游标后旧代际尚未应答的请求），杜绝应答错配
            var skips = 0;
            while (!_pendingRequests.IsEmpty &&
                   _pendingRequests.ContainsKey(next) &&
                   (!isAead || next < limit) &&
                   skips++ <= _pendingRequests.Count)
            {
                next = NextOutboundSequence(isAead);
            }

            if (isAead && protoId != GatewayProtoIds.RekeyAck && (next >= limit || next >= 0x8000_0000u || next == 0))
            {
                throw new InvalidOperationException(
                    $"Client AEAD outbound sequence hard limit ({limit}) reached before server rekey completed; refusing to wrap Nonce.");
            }
            msgId = next;

            // 在写入底层传输流之前先行登记挂起等待槽位，100% 消除本机极速回包先于注册到达的竞态，同时确保线上帧序号严格单调有序
            if (pendingSlot is not null)
            {
                _pendingRequests[msgId] = pendingSlot;
            }

            var len = crypto.CachedAesGcm is not null && _options.Protocol.FrameCodec is DefaultGamePacketFrameCodec
                ? GamePacketEncoder.EncodeSinglePooled(
                    protoId,
                    msgId,
                    payload.Span,
                    crypto.Seed,
                    _options.Protocol,
                    out rented,
                    crypto.Key,
                    PacketDirection.ClientToServer,
                    crypto.CachedAesGcm)
                : _options.Protocol.FrameCodec.EncodeSinglePooled(
                    protoId,
                    msgId,
                    payload.Span,
                    crypto.Seed,
                    _options.Protocol,
                    out rented,
                    crypto.Key);

            if (_tcpStream is not null)
            {
                await _tcpStream.WriteAsync(rented.AsMemory(0, len), ct).ConfigureAwait(false);
            }
            else if (_webSocket is not null)
            {
                await _webSocket.SendAsync(rented.AsMemory(0, len), WebSocketMessageType.Binary, endOfMessage: true, ct)
                    .ConfigureAwait(false);
            }

            return msgId;
        }
        catch
        {
            if (pendingSlot is not null && msgId != 0)
            {
                _pendingRequests.TryRemove(msgId, out _);
            }
            throw;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            _sendLock.Release();
        }
    }

    /// <summary>断开当前底层网络连接（保留 <see cref="RoleId"/> 与 <see cref="ReconnectToken"/> 以便稍后无缝重连）。</summary>
    public Task DisconnectAsync() => DisconnectTransportOnlyAsync();

    private uint NextOutboundSequence(bool isAead)
    {
        var next = Interlocked.Increment(ref _messageSeq);
        if (isAead)
        {
            return next;
        }

        next &= 0x7FFF_FFFFu;
        if (next == 0)
        {
            next = 1u;
            Volatile.Write(ref _messageSeq, 1u);
        }

        return next;
    }

    /// <summary>
    /// 解析状态码 2 的 AEAD 掩码重连应答：37 字节新格式按 keyEpoch 在当前/上一代际密钥间择一并常量时间校验密钥确认标签；
    /// 25 字节旧格式使用当前生效密钥解掩码（兼容旧网关）。
    /// </summary>
    /// <param name="span">完整 ReconnectRes 负载。</param>
    /// <param name="routeVersion">应答携带的新路由版本号。</param>
    /// <param name="seed">输出恢复的会话种子。</param>
    /// <param name="rotatedToken">输出轮换后的重连令牌。</param>
    /// <param name="rollbackTo">若网关仍停留在 Rekey 前的旧代际，输出需要回滚到的旧密钥状态；否则为 <see langword="null"/>。</param>
    /// <returns>应答可信且解析成功返回 <see langword="true"/>；密钥代际无法匹配或标签校验失败返回 <see langword="false"/>。</returns>
    private bool TryOpenMaskedReconnectResponse(
        ReadOnlySpan<byte> span,
        int routeVersion,
        out uint seed,
        out byte[]? rotatedToken,
        out ClientCryptoState? rollbackTo)
    {
        seed = 0;
        rotatedToken = null;
        rollbackTo = null;
        var active = _activeCrypto;

        if (PixiuSecurityPrimitives.TryReadReconnectResponseKeyEpoch(span, out var gatewayEpoch))
        {
            var previous = _previousCrypto;
            ClientCryptoState? selected = null;
            if (active.Key.Length == AesGcmPacketCipher.KeyBytes && active.Epoch == gatewayEpoch)
            {
                selected = active;
            }
            else if (previous.Key.Length == AesGcmPacketCipher.KeyBytes && previous.Epoch == gatewayEpoch)
            {
                // 客户端已切换至新代际但 RekeyAck 未抵达网关即断线：网关暂存的仍是旧代际密钥
                selected = previous;
            }

            if (selected is null ||
                !PixiuSecurityPrimitives.TryOpenReconnectResponse(selected.Key, selected.Seed, RoleId, span, out seed, out var token))
            {
                seed = 0;
                return false;
            }

            rotatedToken = token;
            rollbackTo = ReferenceEquals(selected, active) ? null : selected;
            return true;
        }

        // 无 8B 密钥确认标签的 25B 应答无法区分“真正的旧版应答”与“37B 应答被截断/状态降级”，
        // 而 ReconnectRes 为明文控制帧，攻击者可任意改 status/长度。AEAD 会话必须 fail-closed。
        seed = 0;
        return false;
    }

    private void EnsureHasReconnectToken()
    {
        if (RoleId <= 0 || ReconnectToken.Length < 16)
        {
            throw new InvalidOperationException("No saved RoleId/ReconnectToken available for seamless reconnect.");
        }
    }

    private async Task<ClientAuthResult> SendReconnectHandshakeAsync(CancellationToken ct)
    {
        var req = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(0, 8), RoleId);
        ReconnectToken.AsSpan(0, 16).CopyTo(req.AsSpan(8, 16));

        var tcs = new TaskCompletionSource<ClientAuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _pendingReconnect, tcs, null) is not null)
        {
            throw new InvalidOperationException("Another reconnect handshake is already in flight.");
        }

        var timeout = _options.DefaultRequestTimeout > TimeSpan.Zero ? _options.DefaultRequestTimeout : TimeSpan.FromSeconds(10);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
            }
            else
            {
                tcs.TrySetException(new TimeoutException($"Reconnect handshake timed out after {timeout.TotalMilliseconds:F0} ms."));
            }
        });

        try
        {
            await SendAsync(GatewayProtoIds.ReconnectReq, req, timeoutCts.Token).ConfigureAwait(false);
            var res = await tcs.Task.ConfigureAwait(false);
            if (res.Success)
            {
                StartHeartbeatLoopIfEnabled();
            }
            return res;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingReconnect, null, tcs);
        }
    }

    private void StartReceivePipeline()
    {
        _connCts = new CancellationTokenSource();
        var ct = _connCts.Token;
        _recvTask = Task.Run(() => ReceiveLoopAsync(ct), CancellationToken.None);
    }

    private void StartHeartbeatLoopIfEnabled()
    {
        if (_options.HeartbeatInterval <= TimeSpan.Zero || _connCts is null || _heartbeatTask is not null) return;
        var ct = _connCts.Token;
        _heartbeatTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_options.HeartbeatInterval);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
                    if (IsConnected)
                    {
                        await SendHeartbeatAsync(ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var pipe = new Pipe();
        var fillTask = FillPipeAsync(pipe.Writer, ct);
        var filter = _options.Protocol.FrameCodec.CreateDecoder(_options.Protocol, PacketDirection.ServerToClient);
        filter.Context = this;

        Exception? disconnectError = null;
        try
        {
            var reader = pipe.Reader;
            while (!ct.IsCancellationRequested)
            {
                var readResult = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = readResult.Buffer;

                var consumed = buffer.Start;
                var examined = buffer.End;
                try
                {
                    var seqReader = new SequenceReader<byte>(buffer);
                    while (!seqReader.End)
                    {
                        var before = seqReader.Position;
                        var pkt = filter.Filter(ref seqReader);
                        if (pkt is null)
                        {
                            if (seqReader.Position.Equals(before)) break;
                            consumed = seqReader.Position;
                            continue;
                        }

                        consumed = seqReader.Position;
                        HandleDecodedPacket(pkt);
                    }
                }
                finally
                {
                    reader.AdvanceTo(consumed, examined);
                }

                if (readResult.IsCompleted) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 本地主动断开取消
        }
        catch (Exception ex)
        {
            disconnectError = ex;
        }
        finally
        {
            _transportClosed = true;
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            try { await fillTask.ConfigureAwait(false); } catch { }
            Interlocked.Exchange(ref _pendingAuth, null)?.TrySetResult(new ClientAuthResult(false, 0, 0, []));
            Interlocked.Exchange(ref _pendingReconnect, null)?.TrySetResult(new ClientAuthResult(false, RoleId, 0, ReconnectToken));
            FailAllPendingRequests(disconnectError ?? new IOException("Client transport disconnected before pending response arrived."));
            NotifyDisconnectedOnce(disconnectError);
        }
    }

    private void NotifyDisconnectedOnce(Exception? error)
    {
        if (Interlocked.Exchange(ref _disconnectNotified, 1) == 0)
        {
            try { Disconnected?.Invoke(error); } catch { }
        }
    }

    private async Task FillPipeAsync(PipeWriter writer, CancellationToken ct)
    {
        try
        {
            if (_tcpStream is not null)
            {
                while (!ct.IsCancellationRequested)
                {
                    var mem = writer.GetMemory(8192);
                    var n = await _tcpStream.ReadAsync(mem, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    writer.Advance(n);
                    var flush = await writer.FlushAsync(ct).ConfigureAwait(false);
                    if (flush.IsCompleted) break;
                }
            }
            else if (_webSocket is not null)
            {
                while (!ct.IsCancellationRequested && _webSocket.State == WebSocketState.Open)
                {
                    var mem = writer.GetMemory(8192);
                    var res = await _webSocket.ReceiveAsync(mem, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (res.Count > 0)
                    {
                        writer.Advance(res.Count);
                        var flush = await writer.FlushAsync(ct).ConfigureAwait(false);
                        if (flush.IsCompleted) break;
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    private void HandleDecodedPacket(PooledPacket pkt)
    {
        try
        {
            var span = pkt.PayloadSpan;
            switch (pkt.ProtoId)
            {
                case GatewayProtoIds.HeartbeatRes:
                    if (span.Length >= 8)
                    {
                        var sentTs = BinaryPrimitives.ReadInt64BigEndian(span[..8]);
                        var rtt = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                        if (rtt >= 0 && rtt < 60_000) Volatile.Write(ref _lastRttMs, rtt);
                    }
                    return;

                case GatewayProtoIds.AuthRes:
                {
                    var ok = span.Length >= 13 && span[0] == 1;
                    var roleId = span.Length >= 9 ? BinaryPrimitives.ReadInt64BigEndian(span.Slice(1, 8)) : 0;
                    var seed = span.Length >= 13 ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(9, 4)) : 0;
                    var token = span.Length >= 29 ? span.Slice(13, 16).ToArray() : [];

                    byte[]? derivedKey32 = null;
                    if (ok &&
                        span.Length >= 29 + PixiuSecurityPrimitives.P256PublicKeyBytes &&
                        _pendingAuthEcdh is { } clientEcdh &&
                        _pendingAuthClientPub64 is { Length: PixiuSecurityPrimitives.P256PublicKeyBytes } clientPub64)
                    {
                        var serverPub64 = span.Slice(29, PixiuSecurityPrimitives.P256PublicKeyBytes);
                        PixiuSecurityPrimitives.DeriveClientSessionMaterial(
                            clientEcdh,
                            clientPub64,
                            serverPub64,
                            roleId,
                            out derivedKey32,
                            out var derivedSeed,
                            out var tokenMask16);

                        for (var i = 0; i < token.Length; i++)
                        {
                            token[i] ^= tokenMask16[i];
                        }

                        seed = derivedSeed;
                    }

                    if (ok)
                    {
                        RoleId = roleId;
                        var effectiveKey = derivedKey32 ?? _activeCrypto.Key;
                        _previousCrypto = ClientCryptoState.Empty;
                        _activeCrypto = new ClientCryptoState(effectiveKey, seed, 1u);
                        ReconnectToken = token;
                    }

                    Interlocked.Exchange(ref _pendingAuth, null)?
                        .TrySetResult(new ClientAuthResult(ok, roleId, seed, token));
                    return;
                }

                case GatewayProtoIds.ReconnectRes:
                {
                    var statusByte = span.Length >= 1 ? span[0] : (byte)0;
                    var aeadActive = _activeCrypto.Key.Length == AesGcmPacketCipher.KeyBytes;
                    // AEAD 会话只接受带密钥确认标签的 37B 应答；明文 status=1 仅允许非 AEAD 兼容路径。
                    var ok = statusByte == 2
                        ? span.Length >= PixiuSecurityPrimitives.ReconnectResponseSealedBytes
                        : statusByte == 1 && !aeadActive && span.Length >= PixiuSecurityPrimitives.ReconnectResponseLegacyBytes;
                    var ver = span.Length >= 5 ? BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4)) : 0;
                    uint seed = 0;
                    byte[]? rotatedToken = null;
                    ClientCryptoState? rollbackTo = null;
                    if (ok)
                    {
                        if (statusByte == 2)
                        {
                            // AEAD 掩码应答：密钥代际无法匹配或密钥确认标签校验失败时直接判定重连失败，绝不采纳乱码种子/令牌
                            ok = TryOpenMaskedReconnectResponse(span, ver, out seed, out rotatedToken, out rollbackTo);
                        }
                        else
                        {
                            seed = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(5, 4));
                            if (span.Length >= 25)
                            {
                                rotatedToken = span.Slice(9, 16).ToArray();
                            }
                        }
                    }

                    _reconnectingPlainHandshake = false;
                    if (ok)
                    {
                        RouteVersion = ver;
                        if (rollbackTo is not null)
                        {
                            // 网关仍停留在 Rekey 前的旧代际：回滚至旧密钥，并恢复 Rekey 前保存的出站序号游标。
                            // 绝不能在旧密钥下从 1 重新计数：既会复用 AES-GCM Nonce，也会被网关恢复的防重放窗口拒绝
                            _activeCrypto = rollbackTo;
                            Volatile.Write(ref _messageSeq, Volatile.Read(ref _previousMessageSeq));
                        }
                        else if (statusByte != 2 || span.Length < PixiuSecurityPrimitives.ReconnectResponseSealedBytes)
                        {
                            CryptoSeed = seed;
                        }

                        // 重连成功后双方已对齐到同一代际密钥，清空过渡期旧密钥状态
                        _previousCrypto = ClientCryptoState.Empty;
                        if (rotatedToken is not null)
                        {
                            ReconnectToken = rotatedToken;
                        }
                    }

                    Interlocked.Exchange(ref _pendingReconnect, null)?
                        .TrySetResult(new ClientAuthResult(ok, RoleId, seed, ReconnectToken, RouteVersion: ver));
                    return;
                }

                case GatewayProtoIds.QueueStatusPush:
                {
                    if (span.Length >= 13)
                    {
                        var status = new ClientQueueStatus(
                            span[0],
                            BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4)),
                            BinaryPrimitives.ReadInt32BigEndian(span.Slice(5, 4)),
                            BinaryPrimitives.ReadInt32BigEndian(span.Slice(9, 4)));
                        QueueStatusChanged?.Invoke(status);
                        if (status.State is 1 or 2)
                        {
                            Interlocked.Exchange(ref _pendingAuth, null)?
                                .TrySetResult(new ClientAuthResult(false, 0, 0, [], RejectedQueueStatus: status));
                        }
                    }
                    return;
                }

                case GatewayProtoIds.MaintenanceNoticePush:
                {
                    if (span.Length >= 5)
                    {
                        var reason = span.Length > 5 ? Encoding.UTF8.GetString(span[5..]) : string.Empty;
                        var notice = new ClientMaintenanceNotice(
                            span[0],
                            BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4)),
                            reason);
                        MaintenanceNoticeReceived?.Invoke(notice);
                        Interlocked.Exchange(ref _pendingAuth, null)?
                            .TrySetResult(new ClientAuthResult(false, 0, 0, [], MaintenanceNotice: notice));
                    }
                    return;
                }

                case GatewayProtoIds.RekeyNotify:
                {
                    if (span.Length >= 4 + PixiuSecurityPrimitives.RekeySaltBytes)
                    {
                        var nextEpoch = BinaryPrimitives.ReadUInt32BigEndian(span[..4]);
                        var salt16 = span.Slice(4, PixiuSecurityPrimitives.RekeySaltBytes).ToArray();
                        _ = Task.Run(() => CompleteClientRekeyAsync(nextEpoch, salt16));
                    }
                    return;
                }

                default:
                {
                    var inbound = new ClientInboundPacket(pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray());
                    if (!_pendingRequests.IsEmpty &&
                        pkt.MessageId != 0 &&
                        _pendingRequests.TryGetValue(pkt.MessageId, out var pending) &&
                        (pending.ExpectedReplyProtoId == 0 || pending.ExpectedReplyProtoId == pkt.ProtoId) &&
                        _pendingRequests.TryRemove(pkt.MessageId, out _))
                    {
                        pending.Tcs.TrySetResult(inbound);
                        PacketReceived?.Invoke(inbound);
                        return;
                    }

                    _inboundChannel.Writer.TryWrite(inbound);
                    PacketReceived?.Invoke(inbound);
                    return;
                }
            }
        }
        finally
        {
            pkt.Dispose();
        }
    }

    private async Task CompleteClientRekeyAsync(uint nextEpoch, byte[] rekeySalt16)
    {
        var ct = _connCts?.Token ?? CancellationToken.None;
        if (!IsConnected || ct.IsCancellationRequested)
        {
            return;
        }

        var rekeyed = false;
        byte[]? rented = null;
        try
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cur = _activeCrypto;
                if (!IsConnected || nextEpoch <= cur.Epoch || cur.Key.Length != AesGcmPacketCipher.KeyBytes)
                {
                    return;
                }

                PixiuSecurityPrimitives.DeriveRekeySessionMaterial(
                    cur.Key,
                    cur.Seed,
                    nextEpoch,
                    rekeySalt16,
                    RoleId,
                    out var nextKey,
                    out var nextSeed);

                // 先保留旧代际密钥到 _previousCrypto，再原子切换到新代际 _activeCrypto，确保接收循环在过渡窗口零丢包；
                // 同时保存旧代际出站序号游标，以便 RekeyAck 未送达即断线重连时安全回滚到旧密钥而不复用 Nonce
                Volatile.Write(ref _primaryPacketsSinceRekey, 0);
                Volatile.Write(ref _previousMessageSeq, Volatile.Read(ref _messageSeq));
                _previousCrypto = cur;
                _activeCrypto = new ClientCryptoState(nextKey, nextSeed, nextEpoch);
                Volatile.Write(ref _messageSeq, 1u);

                var ackPayload = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(ackPayload, nextEpoch);

                var len = _options.Protocol.FrameCodec.EncodeSinglePooled(
                    GatewayProtoIds.RekeyAck,
                    1u,
                    ackPayload,
                    nextSeed,
                    _options.Protocol,
                    out rented,
                    nextKey);

                if (_tcpStream is not null)
                {
                    await _tcpStream.WriteAsync(rented.AsMemory(0, len), ct).ConfigureAwait(false);
                }
                else if (_webSocket is not null)
                {
                    await _webSocket.SendAsync(rented.AsMemory(0, len), WebSocketMessageType.Binary, endOfMessage: true, ct)
                        .ConfigureAwait(false);
                }

                rekeyed = true;
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                _sendLock.Release();
            }
        }
        catch
        {
            // 传输已关闭或取消
        }

        if (rekeyed)
        {
            SessionRekeyed?.Invoke(nextEpoch);
        }
    }

    private async Task DisconnectTransportOnlyAsync()
    {
        _transportClosed = true;
        var cts = Interlocked.Exchange(ref _connCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (_tcpStream is not null) { try { _tcpStream.Dispose(); } catch { } _tcpStream = null; }
        if (_tcpClient is not null) { try { _tcpClient.Dispose(); } catch { } _tcpClient = null; }
        if (_webSocket is not null) { try { _webSocket.Dispose(); } catch { } _webSocket = null; }

        var recv = Interlocked.Exchange(ref _recvTask, null);
        if (recv is not null) { try { await recv.ConfigureAwait(false); } catch { } }
        var hb = Interlocked.Exchange(ref _heartbeatTask, null);
        if (hb is not null) { try { await hb.ConfigureAwait(false); } catch { } }
        cts?.Dispose();
        FailAllPendingRequests(new IOException("Client transport disconnected."));
    }

    private void FailAllPendingRequests(Exception ex)
    {
        foreach (var kv in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kv.Key, out var slot))
            {
                slot.Tcs.TrySetException(ex);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DisconnectTransportOnlyAsync().ConfigureAwait(false);
        _inboundChannel.Writer.TryComplete();
        _sendLock.Dispose();
    }
}
