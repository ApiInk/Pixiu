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
    private readonly Socket _socket;
    private readonly PixiuKcpEngine _kcp;
    private readonly Lock _kcpLock = new();
    private readonly Lock _migrationLock = new();
    private readonly Action<KcpPipeConnection> _onClosedCallback;
    private volatile SocketAddress _remoteSocketAddress;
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
    /// 将底层接收到的原始 UDP 数据报非阻塞注入 KCP 状态机，并在未背压且未关闭时写入 <see cref="PipeConnectionBase.InputWriter"/>。
    /// </summary>
    internal void InputDatagram(ReadOnlySpan<byte> datagram)
    {
        if (IsClosed || datagram.IsEmpty)
        {
            return;
        }

        Touch();
        Metrics.AddBytesReceived(TransportProtocol.Kcp, datagram.Length);

        if (IsInputBackpressured)
        {
            Metrics.OnDroppedDatagram();
            return;
        }

        var deadLink = false;

        lock (_kcpLock)
        {
            if (IsClosed)
            {
                return;
            }

            if (IsInputBackpressured)
            {
                Metrics.OnDroppedDatagram();
                return;
            }

            if (_kcp.Input(datagram) < 0)
            {
                return;
            }

            lock (InputWriteLock)
            {
                if (IsClosed)
                {
                    return;
                }

                var hasOutputForPipe = false;
                var writer = InputWriter;
                while (!IsInputBackpressured && _kcp.CanReceive())
                {
                    var peekSize = _kcp.PeekSize();
                    if (peekSize <= 0)
                    {
                        break;
                    }

                    var span = writer.GetSpan(peekSize);
                    var received = _kcp.Receive(span[..peekSize]);
                    if (received > 0)
                    {
                        writer.Advance(received);
                        hasOutputForPipe = true;
                    }
                }

                if (hasOutputForPipe)
                {
                    FlushInputNonBlockingLocked();
                }
            }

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

    internal void TickKcp(uint nowMs)
    {
        // 无锁快速预检：若尚未到达下次预计刷新时间则直接跳过，避免无谓争抢锁
        if ((int)(nowMs - Volatile.Read(ref _nextUpdateMs)) < 0)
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

            _kcp.Update(nowMs);
            Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(nowMs));
            deadLink = _kcp.IsDeadLink;
        }

        if (deadLink)
        {
            _ = CloseAsync(CloseReason.IdleTimeout);
        }
    }

    /// <summary>
    /// 将应用层原始字节交给 KCP 状态机分片入队，并立即触发一次栈上合包刷出以降低首包发送延迟。
    /// </summary>
    protected override ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (IsClosed || data.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        lock (_kcpLock)
        {
            if (IsClosed)
            {
                return ValueTask.CompletedTask;
            }

            var sent = _kcp.Send(data.Span);
            if (sent < 0)
            {
                throw new InvalidOperationException($"KCP Send failed with error code {sent}.");
            }

            var now = unchecked((uint)Environment.TickCount64);
            _kcp.Flush(now);
            Volatile.Write(ref _nextUpdateMs, _kcp.CheckNextWakeup(now));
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
