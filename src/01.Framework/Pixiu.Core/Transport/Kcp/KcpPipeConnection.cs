using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Pixiu.Transport.Connections;
using Pixiu.Transport.Udp;

namespace Pixiu.Transport.Kcp;

/// <summary>
/// 构建在 <see cref="System.IO.Pipelines"/> 与自研洁净室零 GC <see cref="PixiuKcpEngine"/> 之上的高性能 NativeAOT KCP 连接实现。
/// </summary>
public sealed class KcpPipeConnection : PipeConnectionBase
{
    /// <summary>单条 KCP 连接允许堆积的最大未确认发送分段数默认下限（防零窗口慢连接/恶意对端撑爆网关内存）；实际生效值见 <see cref="KcpTransportOptions.MaxPendingSendSegments"/>。</summary>
    public const int DefaultMaxPendingSendPackets = 4096;

    private readonly Socket _socket;
    private readonly PixiuKcpEngine _kcp;
    private readonly Lock _kcpLock = new();
    private readonly Lock _migrationLock = new();
    private readonly Action<KcpPipeConnection> _onClosedCallback;
    private readonly int _maxPendingSendSegments;
    private readonly long _maxPendingSendBytes;
    private volatile SocketAddress _remoteSocketAddress;
    private volatile bool _drainPending;
    private EndpointKey _currentEndpointKey;
    private EndpointKey _stagedEndpointKey;
    private SocketAddress? _stagedSocketAddress;
    private bool _hasStagedMigration;
    private uint _nextUpdateMs;

    /// <summary>
    /// 获取当前 KCP 连接的会话编号（Conversation ID），由客户端与服务端约定一致。
    /// </summary>
    public uint Conv { get; }

    internal EndpointKey InitialEndpointKey { get; }

    internal EndpointKey CurrentEndpointKey
    {
        get
        {
            lock (_migrationLock)
            {
                return _currentEndpointKey;
            }
        }
    }

    /// <inheritdoc />
    public override TransportProtocol Protocol => TransportProtocol.Kcp;

    /// <summary>生效的单连接最大未确认发送分段数上限。</summary>
    internal int MaxPendingSendSegments => _maxPendingSendSegments;

    /// <summary>生效的单连接最大未确认发送载荷字节数上限。</summary>
    internal long MaxPendingSendBytes => _maxPendingSendBytes;

    /// <summary>指示是否存在因输入 Pipe 背压而暂停、尚滞留在 KCP 引擎接收队列中等待排空的数据。</summary>
    internal bool IsDrainPending => _drainPending;

    /// <summary>获取底层 KCP 状态机当前未确认的发送分段数（供监控与测试观测）。</summary>
    internal int UnacknowledgedSendSegments
    {
        get
        {
            lock (_kcpLock)
            {
                return _kcp.UnacknowledgedPacketCount;
            }
        }
    }

    internal KcpPipeConnection(
        long connectionId,
        Socket socket,
        EndpointKey endpointKey,
        SocketAddress remoteSocketAddress,
        uint conv,
        KcpTransportOptions kcpOptions,
        Action<KcpPipeConnection> onClosedCallback,
        TransportServerOptions serverOptions,
        TransportMetrics metrics,
        ILogger logger)
        : base(connectionId, serverOptions, metrics, logger)
    {
        _socket = socket;
        InitialEndpointKey = endpointKey;
        _currentEndpointKey = endpointKey;
        _remoteSocketAddress = remoteSocketAddress;
        Conv = conv;
        _onClosedCallback = onClosedCallback;
        RemoteEndPoint = endpointKey.ToIPEndPoint();
        LocalEndPoint = socket.LocalEndPoint;

        _kcp = new PixiuKcpEngine(conv, OnKcpOutput)
        {
            DeadLinkThreshold = (uint)Math.Max(1, kcpOptions.DeadLink),
        };

        _kcp.SetMtu((int)kcpOptions.Mtu);
        _kcp.SetWindowSize((int)kcpOptions.SendWindow, (int)kcpOptions.ReceiveWindow);
        _kcp.ConfigureNoDelay(
            kcpOptions.NoDelay,
            kcpOptions.NoDelayLevel,
            kcpOptions.IntervalMs,
            kcpOptions.FastResend,
            kcpOptions.NoCongestionControl,
            kcpOptions.StreamMode);
        _kcp.ConfigureRto(null, kcpOptions.MinRto, null);

        _maxPendingSendSegments = kcpOptions.ResolveMaxPendingSendSegments();
        _maxPendingSendBytes = kcpOptions.ResolveMaxPendingSendBytes(_kcp.Mss);

        var now = unchecked((uint)Environment.TickCount64);
        _kcp.Update(now);
        _nextUpdateMs = _kcp.CheckNextWakeup(now);
    }

    internal void StageMigrationCandidate(EndpointKey incomingKey, SocketAddress incoming)
    {
        lock (_migrationLock)
        {
            if (_currentEndpointKey.Equals(incomingKey) ||
                (_hasStagedMigration && _stagedEndpointKey.Equals(incomingKey)))
            {
                return;
            }

            var cloned = new SocketAddress(incoming.Family, incoming.Size);
            incoming.Buffer.Span[..incoming.Size].CopyTo(cloned.Buffer.Span);
            _stagedEndpointKey = incomingKey;
            _stagedSocketAddress = cloned;
            _hasStagedMigration = true;
        }
    }

    internal override void CommitEndpointMigration()
    {
        lock (_migrationLock)
        {
            if (!_hasStagedMigration || _stagedSocketAddress is null)
            {
                return;
            }

            _currentEndpointKey = _stagedEndpointKey;
            _remoteSocketAddress = _stagedSocketAddress;
            RemoteEndPoint = _stagedEndpointKey.ToIPEndPoint();
            _stagedSocketAddress = null;
            _hasStagedMigration = false;
        }
    }

    /// <summary>
    /// 将底层接收到的原始 UDP 数据报非阻塞注入 KCP 状态机，并在未背压且未关闭时将已重组数据排空写入 <see cref="PipeConnectionBase.InputWriter"/>。
    /// </summary>
    /// <remarks>
    /// 输入 Pipe 背压只作用于「KCP → Pipe」的排空阶段：数据报始终喂入 <see cref="PixiuKcpEngine.Input"/>，
    /// 以确保其中携带的对端 ACK / UNA / 窗口通告持续推进本端发送方向（否则消费端停顿将引发重传至死链）。
    /// 未排空的入站数据由引擎接收窗口天然限量（已就绪队列与乱序槽位均不超过 <c>rcvWnd</c> 个分段，合计约 <c>2 × rcvWnd × MSS</c> 字节），
    /// 并通过逐步收缩至 0 的通告窗口反压对端；背压解除后由 <see cref="TickKcp"/> 续排。
    /// </remarks>
    internal void InputDatagram(ReadOnlySpan<byte> datagram)
    {
        if (IsClosed || datagram.IsEmpty)
        {
            return;
        }

        Touch();
        Metrics.AddBytesReceived(TransportProtocol.Kcp, datagram.Length);

        var deadLink = false;

        lock (_kcpLock)
        {
            if (IsClosed)
            {
                return;
            }

            if (_kcp.Input(datagram) < 0)
            {
                return;
            }

            // 背压期间 DrainKcpToPipeLocked 不会向 Pipe 写入任何字节，仅标记 _drainPending 交由时钟续排
            DrainKcpToPipeLocked();

            var now = unchecked((uint)Environment.TickCount64);
            _kcp.Flush(now);
            Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(now));
            deadLink = _kcp.IsDeadLink;
        }

        if (deadLink)
        {
            _ = CloseAsync(CloseReason.IdleTimeout);
        }
    }

    /// <summary>
    /// 在未背压时将 KCP 引擎内已重组就绪的数据排空写入输入 Pipe；因背压中止且仍有可读数据时置位 <c>_drainPending</c>。
    /// </summary>
    /// <returns>本次是否从引擎接收队列消费了任何分段（可能腾出接收窗口需及时刷出窗口通告）。</returns>
    private bool DrainKcpToPipeLocked()
    {
        lock (InputWriteLock)
        {
            if (IsClosed)
            {
                _drainPending = false;
                return false;
            }

            var consumedAny = false;
            var hasOutputForPipe = false;
            var writer = InputWriter;
            while (!IsInputBackpressured && _kcp.CanReceive())
            {
                var peekSize = _kcp.PeekSize();
                if (peekSize < 0)
                {
                    break;
                }

                // 显式消费 0 字节空 Push 帧，防止恶意对端连续发空帧填满接收窗口造成连接级远程 DoS
                if (peekSize == 0)
                {
                    _ = _kcp.Receive(Span<byte>.Empty);
                    consumedAny = true;
                    continue;
                }

                var span = writer.GetSpan(peekSize);
                var received = _kcp.Receive(span[..peekSize]);
                if (received > 0)
                {
                    writer.Advance(received);
                    hasOutputForPipe = true;
                    consumedAny = true;
                }
            }

            if (hasOutputForPipe)
            {
                FlushInputNonBlockingLocked();
            }

            // 若因输入 Pipe 背压中止且引擎内仍有可读数据，标记待排空，由 TickKcp 在背压解除后续排；排空完毕则清除标记
            _drainPending = _kcp.CanReceive();
            return consumedAny;
        }
    }

    internal void TickKcp(uint nowMs)
    {
        // 无锁快速预检：未到达下次预计刷新时间，且无待排空数据（或仍处于背压、暂无法推进）时直接跳过，空闲连接绝不持锁
        var due = (int)(nowMs - Volatile.Read(ref _nextUpdateMs)) >= 0;
        if (!due && (!_drainPending || IsInputBackpressured))
        {
            return;
        }

        var deadLink = false;
        lock (_kcpLock)
        {
            if (IsClosed)
            {
                return;
            }

            // 若此前因 Pipe 输入背压暂停排空且现已解除，立即排空引擎内已 ACK 滞留数据，消除请求-响应死锁
            var drained = false;
            if (_drainPending && !IsInputBackpressured)
            {
                drained = DrainKcpToPipeLocked();
            }

            if ((int)(nowMs - Volatile.Read(ref _nextUpdateMs)) >= 0)
            {
                _kcp.Update(nowMs);
                Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(nowMs));
                deadLink = _kcp.IsDeadLink;
            }
            else if (drained)
            {
                // 续排腾出接收窗口后立即刷出 WINS 窗口通告，尽快唤醒被零窗口反压的对端
                _kcp.Flush(nowMs);
                Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(nowMs));
                deadLink = _kcp.IsDeadLink;
            }
        }

        if (deadLink)
        {
            _ = CloseAsync(CloseReason.IdleTimeout);
        }
    }

    /// <summary>
    /// 将应用层原始字节交给 KCP 状态机分片入队，并立即触发一次栈上合包刷出以降低首包发送延迟。
    /// </summary>
    /// <remarks>
    /// 入队前按 <c>ceil(len / MSS)</c> 预估本次将新增的分段数与载荷字节数，并与 <see cref="KcpTransportOptions.MaxPendingSendSegments"/> /
    /// <see cref="KcpTransportOptions.MaxPendingSendBytes"/> 比较；超限时以 <see cref="CloseReason.BackpressureExceeded"/> 关闭连接并返回失败的
    /// <see cref="ValueTask"/>（不计为发送成功）。
    /// </remarks>
    protected override ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (IsClosed || data.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        var overflowClose = false;
        var pendingSegments = 0;
        long pendingBytes = 0;
        lock (_kcpLock)
        {
            if (IsClosed)
            {
                return ValueTask.CompletedTask;
            }

            var mss = Math.Max(1, _kcp.Mss);
            var newSegments = data.Length <= mss ? 1 : (data.Length + mss - 1) / mss;
            pendingSegments = _kcp.UnacknowledgedPacketCount;
            pendingBytes = _kcp.PendingSendBytes;

            if ((long)pendingSegments + newSegments > _maxPendingSendSegments ||
                pendingBytes + data.Length > _maxPendingSendBytes)
            {
                overflowClose = true;
            }
            else
            {
                var sent = _kcp.Send(data.Span);
                if (sent < 0)
                {
                    throw new InvalidOperationException($"KCP Send failed with error code {sent}.");
                }

                var now = unchecked((uint)Environment.TickCount64);
                _kcp.Flush(now);
                Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(now));
            }
        }

        if (overflowClose)
        {
            Logger.LogWarning(
                "KCP pending send backlog exceeded on conn {ConnId} (pendingSegments={PendingSegments}/{MaxSegments}, pendingBytes={PendingBytes}/{MaxBytes}, writeBytes={WriteBytes}); closing slow connection.",
                ConnectionId, pendingSegments, _maxPendingSendSegments, pendingBytes, _maxPendingSendBytes, data.Length);
            _ = CloseAsync(CloseReason.BackpressureExceeded);
            return ValueTask.FromException(new InvalidOperationException(
                $"KCP pending send backlog exceeded on conn {ConnectionId}; connection closed with {nameof(CloseReason.BackpressureExceeded)}."));
        }

        return ValueTask.CompletedTask;
    }

    private void OnKcpOutput(ReadOnlySpan<byte> datagram)
    {
        if (IsClosed || datagram.IsEmpty)
        {
            return;
        }

        try
        {
            _socket.SendTo(datagram, SocketFlags.None, _remoteSocketAddress);
        }
        catch (SocketException)
        {
            // UDP 发送失败交由 KCP ARQ 超时/快速重传机制自动恢复
        }
        catch (ObjectDisposedException)
        {
            // 服务端关闭期间套接字已释放，安全忽略
        }
    }

    /// <summary>
    /// 立即归还底层 KCP 状态机的全部池化缓冲区，并通知监听器移除当前连接的路由映射与时钟调度注册。
    /// </summary>
    protected override void CloseUnderlying(CloseReason reason)
    {
        lock (_kcpLock)
        {
            _kcp.Dispose();
        }

        _onClosedCallback(this);
    }
}
