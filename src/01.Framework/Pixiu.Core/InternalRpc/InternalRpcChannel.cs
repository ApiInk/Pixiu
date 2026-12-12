using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Pixiu.InternalRpc;

/// <summary>
/// 面向网关 ↔ 战斗服及外围业务服 ↔ 战斗服的全双工多路复用二进制 TCP 内部连接。
/// </summary>
/// <remarks>
/// 基于 <see cref="Pipe"/> 与 <see cref="ArrayPool{T}.Shared"/> 实现零额外堆分配的高吞吐帧收发：
/// <list type="bullet">
/// <item><description>支持单向业务帧转发与多目标共享负载批量广播推包。</description></item>
/// <item><description>支持基于单调自增 <c>MessageId</c> 关联的异步请求-响应（RPC）调用与超时清理。</description></item>
/// <item><description>内置 Ping/Pong 心跳自动应答与往返延迟（RTT）测量。</description></item>
/// </list>
/// </remarks>
public sealed class InternalRpcConnection : IAsyncDisposable
{
    private readonly struct OutboundSendItem(byte[] buffer, int length)
    {
        public readonly byte[] Buffer = buffer;
        public readonly int Length = length;
    }

    private Socket? _socket;
    private readonly Pipe _inputPipe;
    private readonly Channel<OutboundSendItem> _sendChannel;
    private readonly int _sendTimeoutMs;
    private readonly Task _sendLoopTask;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<PooledInternalFrame>> _pendingRpcs = new();
    private readonly CancellationTokenSource _cts = new();
    private uint _rpcSeq;
    private int _closed;
    private int _disposed;

    private long _framesSent;
    private long _framesDropped;
    private long _sendTimeouts;
    private long _framesReceived;
    private long _bytesSent;
    private long _bytesReceived;
    private long _lastActivityTs = Stopwatch.GetTimestamp();
    private double _lastRttMs;

    /// <summary>
    /// 获取对端通过 <see cref="InternalFrameKind.NodeHandshake"/> 帧上报的节点 ID。
    /// </summary>
    public string PeerNodeId { get; internal set; } = string.Empty;

    /// <summary>
    /// 获取远端 TCP 终结点地址。
    /// </summary>
    public EndPoint? RemoteEndPoint { get; }

    /// <summary>
    /// 获取当前连接是否已关闭。
    /// </summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    /// 获取累计发送的内部 RPC 帧总数。
    /// </summary>
    public long FramesSent => Volatile.Read(ref _framesSent);

    /// <summary>
    /// 获取因发送有界队列满载而被非阻塞丢弃的帧总数。
    /// </summary>
    public long FramesDropped => Volatile.Read(ref _framesDropped);

    /// <summary>
    /// 获取底层套接字发生发送超时的累计次数。
    /// </summary>
    public long SendTimeouts => Volatile.Read(ref _sendTimeouts);

    /// <summary>
    /// 获取当前在连接发送队列中等待写出的待发送帧数量。
    /// </summary>
    public int QueuedSendFrames => _sendChannel.Reader.Count;

    /// <summary>
    /// 获取累计接收的内部 RPC 帧总数。
    /// </summary>
    public long FramesReceived => Volatile.Read(ref _framesReceived);

    /// <summary>
    /// 获取累计发送的字节总数。
    /// </summary>
    public long BytesSent => Volatile.Read(ref _bytesSent);

    /// <summary>
    /// 获取累计接收的字节总数。
    /// </summary>
    public long BytesReceived => Volatile.Read(ref _bytesReceived);

    /// <summary>
    /// 获取最近一次收到有效帧时的 <see cref="Stopwatch"/> 时间戳，用于检测半开连接与心跳超时。
    /// </summary>
    public long LastActivityTimestamp => Volatile.Read(ref _lastActivityTs);

    /// <summary>
    /// 获取最近一次心跳 Ping/Pong 测得的链路往返延迟（毫秒）。
    /// </summary>
    public double LastRttMs => Volatile.Read(ref _lastRttMs);

    internal InternalRpcConnection(Socket socket, int sendChannelCapacity = 4096, int sendTimeoutMs = 5_000)
    {
        _socket = socket;
        RemoteEndPoint = socket.RemoteEndPoint;
        _sendTimeoutMs = sendTimeoutMs;
        _inputPipe = new Pipe(new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            pauseWriterThreshold: 4 * 1024 * 1024,
            resumeWriterThreshold: 2 * 1024 * 1024,
            minimumSegmentSize: 64 * 1024,
            useSynchronizationContext: false));

        _sendChannel = Channel.CreateBounded<OutboundSendItem>(new BoundedChannelOptions(Math.Max(16, sendChannelCapacity))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _sendLoopTask = RunSendLoopAsync(_cts.Token);
    }

    internal async Task RunAsync(Func<InternalRpcConnection, PooledInternalFrame, ValueTask> onFrame)
    {
        var fillTask = FillPipeLoopAsync(_cts.Token);
        try
        {
            var reader = _inputPipe.Reader;
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;

                if (!buffer.IsEmpty)
                {
                    var remaining = buffer;
                    try
                    {
                        while (InternalFrameCodec.TryDecode(ref remaining, out var frame) && frame is not null)
                        {
                            Interlocked.Increment(ref _framesReceived);
                            Volatile.Write(ref _lastActivityTs, Stopwatch.GetTimestamp());

                            if (frame.Kind == InternalFrameKind.Heartbeat)
                            {
                                if (frame.Flags == 0)
                                {
                                    // 收到 Ping 心跳帧时，原样回显时间戳负载并回复 Pong（flags=1）
                                    await SendFrameAsync(InternalFrameKind.Heartbeat, 0, frame.MessageId, 0, 0, frame.PayloadSpan, flags: 1, ct)
                                        .ConfigureAwait(false);
                                }
                                else if (frame.PayloadLength >= 8)
                                {
                                    var sentTs = BinaryPrimitives.ReadInt64BigEndian(frame.PayloadSpan[..8]);
                                    var rttMs = (Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency;
                                    Volatile.Write(ref _lastRttMs, rttMs);
                                }

                                frame.Dispose();
                            }
                            else if (frame.Kind == InternalFrameKind.RpcResponse &&
                                _pendingRpcs.TryRemove(frame.MessageId, out var tcs))
                            {
                                if (!tcs.TrySetResult(frame))
                                {
                                    frame.Dispose();
                                }
                            }
                            else if (frame.Kind == InternalFrameKind.NodeHandshake)
                            {
                                PeerNodeId = Encoding.UTF8.GetString(frame.PayloadSpan);
                                await onFrame(this, frame).ConfigureAwait(false);
                            }
                            else if (frame.Kind == InternalFrameKind.RpcResponse)
                            {
                                // 超时后到达的孤儿响应不得误入业务回调；池化帧必须在此归还。
                                frame.Dispose();
                            }
                            else
                            {
                                await onFrame(this, frame).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        reader.AdvanceTo(remaining.Start, buffer.End);
                    }
                }

                if (result.IsCompleted || result.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭取消
        }
        catch
        {
            // 对端异常断开连接
        }
        finally
        {
            Close();
            try { await fillTask.ConfigureAwait(false); } catch { }
            try { await _inputPipe.Reader.CompleteAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task FillPipeLoopAsync(CancellationToken ct)
    {
        var socket = _socket;
        if (socket is null) return;

        var writer = _inputPipe.Writer;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var mem = writer.GetMemory(64 * 1024);
                var n = await socket.ReceiveAsync(mem, SocketFlags.None, ct).ConfigureAwait(false);
                if (n <= 0) break;

                Interlocked.Add(ref _bytesReceived, n);
                writer.Advance(n);

                var flush = await writer.FlushAsync(ct).ConfigureAwait(false);
                if (flush.IsCompleted || flush.IsCanceled) break;
            }
        }
        catch
        {
            // 对端断开或接收异常
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 非阻塞地将单帧内部 RPC 消息写入连接独立有界发送队列；队列满载或连接关闭时立即归还池化缓冲并返回 <see langword="false"/>。
    /// </summary>
    public bool TrySendFrame(
        InternalFrameKind kind,
        ushort protoId,
        uint messageId,
        long roleId,
        long sceneId,
        ReadOnlySpan<byte> payload,
        byte flags = 0,
        CancellationToken ct = default,
        long traceId = 0)
    {
        if (IsClosed || ct.IsCancellationRequested) return false;

        var len = InternalFrameCodec.EncodeSinglePooled(kind, flags, protoId, messageId, roleId, sceneId, payload, out var rented, traceId);
        return TryEnqueueSendBuffer(rented, len, isMultiPlayerPush: false);
    }

    /// <summary>
    /// 异步发送一条单帧内部 RPC 消息，底层通过每连接有界非阻塞发送队列写出并在发送后自动归还池化缓冲。
    /// </summary>
    /// <param name="kind">内部帧类型。</param>
    /// <param name="protoId">业务协议号。</param>
    /// <param name="messageId">消息序号或 RPC 关联 ID。</param>
    /// <param name="roleId">关联角色 ID。</param>
    /// <param name="sceneId">关联场景 ID。</param>
    /// <param name="payload">待发送的二进制负载切片。</param>
    /// <param name="flags">可选扩展标志位，默认为 0。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <param name="traceId">可选的 64 位跨节点分布式追踪 ID（未携带时为 0）。</param>
    /// <returns>表示入队完成的已结束 <see cref="ValueTask"/>。</returns>
    public ValueTask SendFrameAsync(
        InternalFrameKind kind,
        ushort protoId,
        uint messageId,
        long roleId,
        long sceneId,
        ReadOnlySpan<byte> payload,
        byte flags = 0,
        CancellationToken ct = default,
        long traceId = 0)
    {
        _ = TrySendFrame(kind, protoId, messageId, roleId, sceneId, payload, flags, ct, traceId);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 非阻塞地将多目标共享负载批量推送帧写入连接独立有界发送队列；队列满载或连接关闭时立即归还池化缓冲并返回 <see langword="false"/>。
    /// </summary>
    /// <remarks>
    /// 仅「发送队列满载」导致的丢弃计入 <see cref="DroppedMultiPlayerPushCount"/>；目标列表为空、令牌已取消或连接已关闭均不计为背压丢帧。
    /// </remarks>
    public bool TrySendMultiPlayerPush(
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlySpan<long> targetRoleIds,
        ReadOnlySpan<byte> sharedPayload,
        CancellationToken ct = default)
    {
        if (IsClosed || targetRoleIds.IsEmpty || ct.IsCancellationRequested) return false;

        var len = InternalFrameCodec.EncodeMultiPlayerPushPooled(protoId, messageId, sceneId, targetRoleIds, sharedPayload, out var rented);
        return TryEnqueueSendBuffer(rented, len, isMultiPlayerPush: true);
    }

    private long _droppedMultiPlayerPushCount;

    /// <summary>获取因内部 RPC 发送队列满载而被丢弃的多玩家组播帧累计次数（同步 <see cref="TrySendMultiPlayerPush"/> 与异步 <see cref="SendMultiPlayerPushAsync"/> 均覆盖，供监控告警与背压观测）。</summary>
    public long DroppedMultiPlayerPushCount => Volatile.Read(ref _droppedMultiPlayerPushCount);

    /// <summary>
    /// 异步发送多目标共享负载的批量推送帧，由网关侧拆包后分发给所有目标角色。
    /// </summary>
    /// <param name="protoId">广播业务协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="sceneId">来源场景 ID。</param>
    /// <param name="targetRoleIds">目标角色 ID 列表。</param>
    /// <param name="sharedPayload">所有目标共享的业务负载字节切片。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>表示非阻塞入队完成的 <see cref="ValueTask"/>。</returns>
    public ValueTask SendMultiPlayerPushAsync(
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlySpan<long> targetRoleIds,
        ReadOnlySpan<byte> sharedPayload,
        CancellationToken ct = default)
    {
        // 丢帧计数统一由 TryEnqueueSendBuffer 在队列满载时执行，此处不再重复累加
        _ = TrySendMultiPlayerPush(protoId, messageId, sceneId, targetRoleIds, sharedPayload, ct);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 发起一次关联请求-响应的异步内部 RPC 调用，并等待对端返回对应关联 ID 的响应帧。
    /// </summary>
    /// <param name="protoId">RPC 业务协议号。</param>
    /// <param name="roleId">关联角色 ID。</param>
    /// <param name="sceneId">关联场景 ID。</param>
    /// <param name="payload">请求负载数据。</param>
    /// <param name="timeoutMs">调用超时时间（毫秒），默认 5000 毫秒。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <param name="traceId">可选的 64 位跨节点分布式追踪 ID（未携带时为 0）。</param>
    /// <returns>对端返回的池化响应帧；调用方使用完毕后必须调用 <see cref="PooledInternalFrame.Dispose"/> 归还缓冲区。</returns>
    public async ValueTask<PooledInternalFrame> CallRpcAsync(
        ushort protoId,
        long roleId,
        long sceneId,
        ReadOnlyMemory<byte> payload,
        int timeoutMs = 5_000,
        CancellationToken ct = default,
        long traceId = 0)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);

        var corrId = Interlocked.Increment(ref _rpcSeq);
        var tcs = new TaskCompletionSource<PooledInternalFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[corrId] = tcs;

        try
        {
            if (!TrySendFrame(InternalFrameKind.RpcRequest, protoId, corrId, roleId, sceneId, payload.Span, 0, ct, traceId))
            {
                throw new InvalidOperationException($"InternalRpc outbound send queue is full or connection is closed (protoId={protoId}).");
            }

            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch
        {
            _pendingRpcs.TryRemove(corrId, out _);
            throw;
        }
    }

    private bool TryEnqueueSendBuffer(byte[] rented, int len, bool isMultiPlayerPush)
    {
        if (!IsClosed && _sendChannel.Writer.TryWrite(new OutboundSendItem(rented, len)))
        {
            return true;
        }

        ArrayPool<byte>.Shared.Return(rented);
        Interlocked.Increment(ref _framesDropped);

        // 仅「连接仍存活但有界发送队列满载」才是真实的组播背压丢帧（Close() 先置位 _closed 再完结通道，关闭竞态不会误计）
        if (isMultiPlayerPush && !IsClosed)
        {
            Interlocked.Increment(ref _droppedMultiPlayerPushCount);
        }

        return false;
    }

    private async Task RunSendLoopAsync(CancellationToken ct)
    {
        var reader = _sendChannel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    var returnBuffer = true;
                    try
                    {
                        var socket = _socket;
                        if (socket is null || IsClosed)
                        {
                            return;
                        }

                        var off = 0;
                        while (off < item.Length)
                        {
                            var sendVt = socket.SendAsync(item.Buffer.AsMemory(off, item.Length - off), SocketFlags.None, ct);
                            int sent;
                            if (sendVt.IsCompletedSuccessfully)
                            {
                                sent = sendVt.Result;
                            }
                            else
                            {
                                var sendTask = sendVt.AsTask();
                                try
                                {
                                    sent = _sendTimeoutMs > 0
                                        ? await sendTask.WaitAsync(TimeSpan.FromMilliseconds(_sendTimeoutMs), ct).ConfigureAwait(false)
                                        : await sendTask.ConfigureAwait(false);
                                }
                                catch (TimeoutException)
                                {
                                    Interlocked.Increment(ref _sendTimeouts);
                                    Close();
                                    returnBuffer = await DrainInFlightSendAsync(sendTask).ConfigureAwait(false);
                                    return;
                                }
                                catch (OperationCanceledException)
                                {
                                    // 并发 Close() 取消等待时必须等待套接字撤回在途异步发送，严禁提前归还 ArrayPool 引发 UAF
                                    Close();
                                    returnBuffer = await DrainInFlightSendAsync(sendTask).ConfigureAwait(false);
                                    return;
                                }
                            }

                            if (sent <= 0)
                            {
                                throw new SocketException((int)SocketError.ConnectionReset);
                            }

                            off += sent;
                        }

                        Interlocked.Increment(ref _framesSent);
                        Interlocked.Add(ref _bytesSent, item.Length);
                    }
                    finally
                    {
                        if (returnBuffer)
                        {
                            ArrayPool<byte>.Shared.Return(item.Buffer);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭取消
        }
        catch
        {
            // 发送异常时触发连接关闭
            Close();
        }
        finally
        {
            _sendChannel.Writer.TryComplete();
            while (reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
        }
    }

    /// <summary>
    /// 立即关闭底层 TCP 套接字并取消所有在途等待中的 RPC 调用（幂等操作）。
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        _sendChannel.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }

        foreach (var kv in _pendingRpcs)
        {
            if (_pendingRpcs.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }

        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket is not null)
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch { }
            socket.Dispose();
        }
    }

    private static async Task<bool> DrainInFlightSendAsync(Task<int> sendTask)
    {
        if (sendTask.IsCompleted)
        {
            _ = sendTask.Exception;
            return true;
        }

        try
        {
            await sendTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _ = sendTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 异步释放连接及其持有的发送协程、同步原语和底层套接字资源。
    /// </summary>
    /// <returns>表示释放完成的任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Close();
        try
        {
            await _sendLoopTask.ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}

/// <summary>
/// 高性能 NativeAOT 兼容的集群内部 RPC 服务端（通常部署于战斗服 Battle Server 与外围业务服 Outer Silo）。
/// </summary>
/// <remarks>
/// 接受来自网关或其他节点的长连接，基于 <see cref="InternalFrameKind.NodeHandshake"/> 自动维护 <c>NodeId → Connection</c> 路由映射，并在断连时安全清理。
/// </remarks>
public sealed class InternalRpcServer : IAsyncDisposable
{
    private readonly IPEndPoint _listenEp;
    private readonly Func<InternalRpcConnection, PooledInternalFrame, ValueTask> _onFrame;
    private readonly int _sendChannelCapacity;
    private readonly int _sendTimeoutMs;
    private readonly Action<InternalRpcConnection>? _onPeerClosed;
    private readonly ConcurrentDictionary<string, InternalRpcConnection> _peersByNodeId = new();
    private readonly ConcurrentDictionary<InternalRpcConnection, byte> _allConnections = new();
    private Socket? _listenSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    /// <summary>
    /// 获取服务端启动后实际绑定的本地监听终结点（支持传入端口 0 由操作系统动态分配）。
    /// </summary>
    public IPEndPoint? BoundEndPoint { get; private set; }

    /// <summary>
    /// 初始化内部 RPC 服务端实例。
    /// </summary>
    /// <param name="listenEp">监听的本地 IP 与端口。</param>
    /// <param name="onFrame">收到业务帧或握手帧时的异步回调处理委托。</param>
    public InternalRpcServer(
        IPEndPoint listenEp,
        Func<InternalRpcConnection, PooledInternalFrame, ValueTask> onFrame)
        : this(listenEp, onFrame, sendChannelCapacity: 4096, sendTimeoutMs: 5_000, onPeerClosed: null)
    {
    }

    /// <summary>
    /// 初始化内部 RPC 服务端实例并显式指定每连接发送队列容量、发送超时阈值与断连回调。
    /// </summary>
    public InternalRpcServer(
        IPEndPoint listenEp,
        Func<InternalRpcConnection, PooledInternalFrame, ValueTask> onFrame,
        int sendChannelCapacity,
        int sendTimeoutMs = 5_000,
        Action<InternalRpcConnection>? onPeerClosed = null)
    {
        _listenEp = listenEp;
        _onFrame = onFrame;
        _sendChannelCapacity = Math.Max(16, sendChannelCapacity);
        _sendTimeoutMs = sendTimeoutMs;
        _onPeerClosed = onPeerClosed;
    }

    /// <summary>
    /// 绑定端口并启动异步连接监听循环（启用 <c>TCP_NODELAY</c> 与 256 KB 收发缓冲区）。
    /// </summary>
    public void Start()
    {
        var socket = new Socket(_listenEp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = 256 * 1024,
            SendBufferSize = 256 * 1024,
        };
        socket.Bind(_listenEp);
        socket.Listen(512);

        _listenSocket = socket;
        BoundEndPoint = socket.LocalEndPoint as IPEndPoint;
        _cts = new CancellationTokenSource();
        _acceptTask = AcceptLoopAsync(socket, _cts.Token);
    }

    /// <summary>
    /// 按对端节点 ID 查找已建立并完成握手的活跃内部连接。
    /// </summary>
    /// <param name="nodeId">对端节点 ID。</param>
    /// <param name="connection">若找到则输出对应连接实例，否则为 <see langword="null"/>。</param>
    /// <returns>若存在活跃连接返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public bool TryGetPeer(string nodeId, out InternalRpcConnection? connection) =>
        _peersByNodeId.TryGetValue(nodeId, out connection);

    private async Task AcceptLoopAsync(Socket listenSocket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listenSocket.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            client.NoDelay = true;
            client.ReceiveBufferSize = 256 * 1024;
            client.SendBufferSize = 256 * 1024;

            var conn = new InternalRpcConnection(client, _sendChannelCapacity, _sendTimeoutMs);
            _allConnections.TryAdd(conn, 0);
            _ = RunPeerAsync(conn);
        }
    }

    private async Task RunPeerAsync(InternalRpcConnection conn)
    {
        try
        {
            await conn.RunAsync(async (c, frame) =>
            {
                if (frame.Kind == InternalFrameKind.NodeHandshake && !string.IsNullOrEmpty(c.PeerNodeId))
                {
                    _peersByNodeId[c.PeerNodeId] = c;
                }

                await _onFrame(c, frame).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            _allConnections.TryRemove(conn, out _);
            if (!string.IsNullOrEmpty(conn.PeerNodeId) &&
                _peersByNodeId.TryGetValue(conn.PeerNodeId, out var cur) &&
                ReferenceEquals(cur, conn))
            {
                _peersByNodeId.TryRemove(conn.PeerNodeId, out _);
            }

            await conn.DisposeAsync().ConfigureAwait(false);
            _onPeerClosed?.Invoke(conn);
        }
    }

    /// <summary>
    /// 优雅停止监听套接字并关闭释放所有已接入的对端连接。
    /// </summary>
    /// <returns>表示服务端停止完成的异步任务。</returns>
    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null) { try { cts.Cancel(); } catch { } }

        var sock = Interlocked.Exchange(ref _listenSocket, null);
        sock?.Dispose();

        if (_acceptTask is not null) { try { await _acceptTask.ConfigureAwait(false); } catch { } }

        foreach (var kv in _allConnections)
        {
            await kv.Key.DisposeAsync().ConfigureAwait(false);
        }
        _allConnections.Clear();
        _peersByNodeId.Clear();
        cts?.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => StopAsync();
}

/// <summary>
/// 高性能、高韧性的 NativeAOT 兼容内部 RPC 客户端（用于网关 ↔ 战斗服 / 外围业务服节点间通信）。
/// </summary>
/// <remarks>
/// 内置后台监管循环（Supervisor），提供以下可靠性机制：
/// <list type="bullet">
/// <item><description>定时发送携带高精度时间戳的 Ping 心跳帧并计算 RTT 延迟。</description></item>
/// <item><description>基于 <see cref="InternalRpcConnection.LastActivityTimestamp"/> 检测静默半开 TCP 连接并主动断开重连。</description></item>
/// <item><description>支持指数退避（Exponential Backoff）自动重连，每次重连成功后自动重发 <see cref="InternalFrameKind.NodeHandshake"/> 握手帧并触发重连回调。</description></item>
/// </list>
/// </remarks>
public sealed class InternalRpcClient : IAsyncDisposable
{
    private readonly string _localNodeId;
    private readonly IPEndPoint _remoteEp;
    private readonly Func<InternalRpcConnection, PooledInternalFrame, ValueTask> _onFrame;
    private readonly bool _autoReconnect;
    private readonly int _heartbeatIntervalMs;
    private readonly int _heartbeatTimeoutMs;
    private readonly int _initialReconnectDelayMs;
    private readonly int _maxReconnectDelayMs;
    private readonly Action<InternalRpcConnection>? _onReconnected;
    private readonly int _sendChannelCapacity;
    private readonly int _sendTimeoutMs;
    private readonly CancellationTokenSource _clientCts = new();

    private InternalRpcConnection? _connection;
    private Task? _runTask;
    private Task? _supervisorTask;
    private int _reconnectCount;
    private uint _pingSeq;

    /// <summary>
    /// 获取当前持有的活跃内部连接实例；未连接或已释放时可能为 <see langword="null"/>。
    /// </summary>
    public InternalRpcConnection? Connection => Volatile.Read(ref _connection);

    /// <summary>
    /// 获取当前客户端是否处于已连接且未关闭的可用状态。
    /// </summary>
    public bool IsConnected => Volatile.Read(ref _connection) is { IsClosed: false };

    /// <summary>
    /// 获取自启动以来累计触发并成功完成的自动重连次数。
    /// </summary>
    public int ReconnectCount => Volatile.Read(ref _reconnectCount);

    /// <summary>
    /// 初始化内部 RPC 客户端实例。
    /// </summary>
    /// <param name="localNodeId">本节点唯一标识，建连后将通过握手帧发送给远端服务端。</param>
    /// <param name="remoteEp">目标内部 RPC 服务端终结点。</param>
    /// <param name="onFrame">收到对端内部帧时的异步处理回调。</param>
    /// <param name="autoReconnect">断连或超时后是否启用指数退避自动重连，默认为 <see langword="true"/>。</param>
    /// <param name="heartbeatIntervalMs">心跳 Ping 发送间隔（毫秒，自动钳制在 100–60000 之间），默认 2000 毫秒。</param>
    /// <param name="heartbeatTimeoutMs">连接静默超时断开阈值（毫秒，至少为心跳间隔的 2 倍），默认 6000 毫秒。</param>
    /// <param name="initialReconnectDelayMs">首次自动重连初始退避延迟（毫秒，自动钳制在 20–5000 之间），默认 100 毫秒。</param>
    /// <param name="maxReconnectDelayMs">指数退避重连的最大延迟上限（毫秒），默认 5000 毫秒。</param>
    /// <param name="onReconnected">每次自动重连并重新握手成功后触发的可选回调。</param>
    public InternalRpcClient(
        string localNodeId,
        IPEndPoint remoteEp,
        Func<InternalRpcConnection, PooledInternalFrame, ValueTask> onFrame,
        bool autoReconnect = true,
        int heartbeatIntervalMs = 2000,
        int heartbeatTimeoutMs = 6000,
        int initialReconnectDelayMs = 100,
        int maxReconnectDelayMs = 5000,
        Action<InternalRpcConnection>? onReconnected = null)
        : this(
            localNodeId,
            remoteEp,
            onFrame,
            autoReconnect,
            heartbeatIntervalMs,
            heartbeatTimeoutMs,
            initialReconnectDelayMs,
            maxReconnectDelayMs,
            onReconnected,
            sendChannelCapacity: 4096,
            sendTimeoutMs: 5_000)
    {
    }

    /// <summary>
    /// 初始化内部 RPC 客户端实例并显式配置每连接有界发送队列容量与发送超时阈值。
    /// </summary>
    public InternalRpcClient(
        string localNodeId,
        IPEndPoint remoteEp,
        Func<InternalRpcConnection, PooledInternalFrame, ValueTask> onFrame,
        bool autoReconnect,
        int heartbeatIntervalMs,
        int heartbeatTimeoutMs,
        int initialReconnectDelayMs,
        int maxReconnectDelayMs,
        Action<InternalRpcConnection>? onReconnected,
        int sendChannelCapacity,
        int sendTimeoutMs = 5_000)
    {
        _localNodeId = localNodeId;
        _remoteEp = remoteEp;
        _onFrame = onFrame;
        _autoReconnect = autoReconnect;
        _heartbeatIntervalMs = Math.Clamp(heartbeatIntervalMs, 100, 60_000);
        _heartbeatTimeoutMs = Math.Max(_heartbeatIntervalMs * 2, heartbeatTimeoutMs);
        _initialReconnectDelayMs = Math.Clamp(initialReconnectDelayMs, 20, 5_000);
        _maxReconnectDelayMs = Math.Max(_initialReconnectDelayMs, maxReconnectDelayMs);
        _onReconnected = onReconnected;
        _sendChannelCapacity = Math.Max(16, sendChannelCapacity);
        _sendTimeoutMs = sendTimeoutMs;
    }

    /// <summary>
    /// 建立初始 TCP 连接、发送节点握手帧并启动后台心跳与自动重连监管任务。
    /// </summary>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>表示建连与握手完成的异步任务。</returns>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await ConnectOnceAsync(ct).ConfigureAwait(false);
        _supervisorTask ??= RunSupervisorAsync(_clientCts.Token);
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        var socket = new Socket(_remoteEp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = 256 * 1024,
            SendBufferSize = 256 * 1024,
        };

        try
        {
            await socket.ConnectAsync(_remoteEp, ct).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var conn = new InternalRpcConnection(socket, _sendChannelCapacity, _sendTimeoutMs);
        var old = Interlocked.Exchange(ref _connection, conn);
        if (old is not null)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }

        _runTask = conn.RunAsync(_onFrame);

        var idBytes = Encoding.UTF8.GetBytes(_localNodeId);
        await conn.SendFrameAsync(InternalFrameKind.NodeHandshake, 0, 0, 0, 0, idBytes, 0, ct).ConfigureAwait(false);
    }

    private async Task RunSupervisorAsync(CancellationToken ct)
    {
        var pingBuf = new byte[8];
        var delayMs = _initialReconnectDelayMs;
        var timeoutTicks = (long)(_heartbeatTimeoutMs * 0.001 * Stopwatch.Frequency);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var conn = Volatile.Read(ref _connection);
                if (conn is { IsClosed: false })
                {
                    delayMs = _initialReconnectDelayMs;
                    var idleTicks = Stopwatch.GetTimestamp() - conn.LastActivityTimestamp;
                    if (idleTicks > timeoutTicks)
                    {
                        conn.Close();
                    }
                    else
                    {
                        BinaryPrimitives.WriteInt64BigEndian(pingBuf, Stopwatch.GetTimestamp());
                        var seq = Interlocked.Increment(ref _pingSeq);
                        await conn.SendFrameAsync(InternalFrameKind.Heartbeat, 0, seq, 0, 0, pingBuf, flags: 0, ct)
                            .ConfigureAwait(false);
                        await Task.Delay(_heartbeatIntervalMs, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (!_autoReconnect) break;

                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    try
                    {
                        await ConnectOnceAsync(ct).ConfigureAwait(false);
                        Interlocked.Increment(ref _reconnectCount);
                        delayMs = _initialReconnectDelayMs;
                        var restored = Volatile.Read(ref _connection);
                        if (restored is not null) _onReconnected?.Invoke(restored);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        delayMs = Math.Min(_maxReconnectDelayMs, delayMs * 2);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常释放取消
        }
    }

    /// <summary>
    /// 停止后台心跳监管与重连循环，并异步关闭释放底层连接资源。
    /// </summary>
    /// <returns>表示释放完成的异步任务。</returns>
    public async ValueTask DisposeAsync()
    {
        try { _clientCts.Cancel(); } catch { }

        var conn = Interlocked.Exchange(ref _connection, null);
        if (conn is not null)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }

        if (_supervisorTask is not null)
        {
            try { await _supervisorTask.ConfigureAwait(false); } catch { }
        }

        if (_runTask is not null)
        {
            try { await _runTask.ConfigureAwait(false); } catch { }
        }

        _clientCts.Dispose();
    }
}
