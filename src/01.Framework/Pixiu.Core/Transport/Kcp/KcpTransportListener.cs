using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Pixiu.Transport.Connections;
using Pixiu.Transport.Tcp;
using Pixiu.Transport.Udp;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Kcp;

/// <summary>
/// 构建在 UDP 套接字之上的高性能零分配 KCP 传输监听器。
/// </summary>
/// <remarks>
/// 接收循环复用单一 <see cref="ArrayPool{T}"/> 缓冲区与 <see cref="SocketAddress"/>，按零分配值类型键
/// <see cref="KcpEndpointKey"/>（或在启用 <see cref="KcpTransportOptions.AllowNatMigration"/> 时仅按 <c>Conv</c>）路由数据报，
/// 并通过集中式分片调度器 <see cref="KcpTickScheduler"/> 统一驱动全部活跃 KCP 会话。
/// </remarks>
internal sealed class KcpTransportListener : ITransportListener
{
    private readonly ListenEndpointOptions _endpointOptions;
    private readonly TransportServerOptions _serverOptions;
    private readonly TransportMetrics _metrics;
    private readonly Func<long> _nextConnectionId;
    private readonly ILogger _logger;
    private readonly KcpTickScheduler _tickScheduler;
    private readonly ConcurrentDictionary<KcpEndpointKey, KcpPipeConnection> _connections = new();
    private readonly ConcurrentDictionary<uint, KcpPipeConnection> _convConnections = new();

    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;

    public TransportProtocol Protocol => TransportProtocol.Kcp;
    public IPEndPoint? BoundEndPoint { get; private set; }

    public KcpTransportListener(
        ListenEndpointOptions endpointOptions,
        TransportServerOptions serverOptions,
        TransportMetrics metrics,
        Func<long> nextConnectionId,
        ILogger logger)
    {
        _endpointOptions = endpointOptions;
        _serverOptions = serverOptions;
        _metrics = metrics;
        _nextConnectionId = nextConnectionId;
        _logger = logger;

        var kcp = endpointOptions.Kcp;
        _tickScheduler = new KcpTickScheduler(kcp.TickShards, kcp.IntervalMs, logger);
    }

    public void Start(Func<PipeConnectionBase, ValueTask> onConnectionAccepted)
    {
        var ep = _endpointOptions.ToEndPoint();
        var socket = new Socket(ep.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = _endpointOptions.UdpReceiveBufferSize;
        socket.SendBufferSize = _endpointOptions.UdpSendBufferSize;

        if (OperatingSystem.IsWindows())
        {
            // 屏蔽 Windows 下对端返回 ICMP Port Unreachable 时导致的 SIO_UDP_CONNRESET（10054）异常，防止接收循环被单个异常客户端打断
            const int SioUdpConnReset = unchecked((int)0x9800000C);
            try { socket.IOControl(SioUdpConnReset, [0], [0, 0, 0, 0]); } catch { }
        }

        socket.Bind(ep);
        _socket = socket;
        BoundEndPoint = socket.LocalEndPoint as IPEndPoint;
        _cts = new CancellationTokenSource();
        _receiveTask = ReceiveLoopAsync(socket, ep.AddressFamily, onConnectionAccepted, _cts.Token);

        _logger.LogInformation("[Transport] KCP listener started on {EndPoint} (Interval={Interval}ms, Shards={Shards}, NatMigration={Nat})",
            BoundEndPoint, _endpointOptions.Kcp.IntervalMs, _endpointOptions.Kcp.TickShards, _endpointOptions.Kcp.AllowNatMigration);
    }

    private async Task ReceiveLoopAsync(
        Socket socket,
        AddressFamily family,
        Func<PipeConnectionBase, ValueTask> onConnectionAccepted,
        CancellationToken ct)
    {
        var bufferSize = Math.Clamp(_endpointOptions.MaxDatagramSize, 1500, 65507);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var receiveAddress = new SocketAddress(family);
        var allowNatMigration = _endpointOptions.Kcp.AllowNatMigration;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int received;
                try
                {
                    received = await socket.ReceiveFromAsync(buffer.AsMemory(0, bufferSize), SocketFlags.None, receiveAddress, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException se) when (se.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Transport] KCP receive error.");
                    continue;
                }

                // 丢弃长度不足 24 字节（KCP 固定包头大小）的畸形或噪声数据报
                if (received < PixiuKcpEngine.HeaderSize)
                {
                    _metrics.OnDroppedDatagram();
                    continue;
                }

                try
                {
                    var datagram = buffer.AsSpan(0, received);
                    var conv = BinaryPrimitives.ReadUInt32LittleEndian(datagram);
                    var epKey = EndpointKey.FromSocketAddress(receiveAddress);

                    KcpPipeConnection? conn;
                    if (allowNatMigration)
                    {
                        if (_convConnections.TryGetValue(conv, out conn))
                        {
                            // 仅先暂存候选新端点，待连接验证收到合法解密/通过完整性校验的业务包后才正式提交迁移，
                            // 杜绝伪造 4 字节 conv 零成本劫持连接与切换后每包重复分配 SocketAddress
                            if (!conn.CurrentEndpointKey.Equals(epKey))
                            {
                                conn.StageMigrationCandidate(epKey, receiveAddress);
                            }
                        }
                        else
                        {
                            conn = TryCreateConnection(socket, epKey, receiveAddress, conv, onConnectionAccepted, allowNatMigration: true);
                            if (conn is null)
                            {
                                continue;
                            }
                        }
                    }
                    else
                    {
                        var key = new KcpEndpointKey(epKey, conv);
                        if (!_connections.TryGetValue(key, out conn))
                        {
                            conn = TryCreateConnection(socket, epKey, receiveAddress, conv, onConnectionAccepted, allowNatMigration: false);
                            if (conn is null)
                            {
                                continue;
                            }
                        }
                    }

                    // 迁移候选端点在业务包验证前不得注入 KCP 控制帧（ACK/UNA/WINS）：
                    // 仅凭 4 字节 conv 的攻击者否则可错误释放真实发送窗口中的未确认载荷。
                    if (!conn.CurrentEndpointKey.Equals(epKey) && datagram[4] != PixiuKcpEngine.CmdPush)
                    {
                        _metrics.OnDroppedDatagram();
                        continue;
                    }

                    // 严格非阻塞注入 KCP，绝不 await FlushAsync 拖死同端口其他连接
                    conn.InputDatagram(datagram);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Transport] KCP datagram dispatch failed; dropping datagram.");
                    _metrics.OnDroppedDatagram();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private KcpPipeConnection? TryCreateConnection(
        Socket socket,
        EndpointKey epKey,
        SocketAddress receiveAddress,
        uint conv,
        Func<PipeConnectionBase, ValueTask> onConnectionAccepted,
        bool allowNatMigration)
    {
        if (_metrics.ActiveConnections >= _serverOptions.MaxConnections)
        {
            _metrics.OnDroppedDatagram();
            return null;
        }

        var ownedSa = new SocketAddress(receiveAddress.Family, receiveAddress.Size);
        receiveAddress.Buffer.Span[..receiveAddress.Size].CopyTo(ownedSa.Buffer.Span);

        var conn = new KcpPipeConnection(
            _nextConnectionId(),
            socket,
            epKey,
            ownedSa,
            conv,
            _endpointOptions.Kcp,
            RemoveConnection,
            _serverOptions,
            _metrics,
            _logger);

        bool added;
        if (allowNatMigration)
        {
            added = _convConnections.TryAdd(conv, conn);
            if (!added)
            {
                return _convConnections.TryGetValue(conv, out var existing) ? existing : null;
            }
        }
        else
        {
            var key = new KcpEndpointKey(epKey, conv);
            added = _connections.TryAdd(key, conn);
            if (!added)
            {
                return _connections.TryGetValue(key, out var existing) ? existing : null;
            }
        }

        _tickScheduler.Register(conn);
        _ = onConnectionAccepted(conn);
        return conn;
    }

    private void RemoveConnection(KcpPipeConnection conn)
    {
        _tickScheduler.Unregister(conn.ConnectionId);
        if (_endpointOptions.Kcp.AllowNatMigration)
        {
            _convConnections.TryRemove(conn.Conv, out _);
        }
        else
        {
            _connections.TryRemove(new KcpEndpointKey(conn.InitialEndpointKey, conn.Conv), out _);
        }
    }

    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        // 先停 socket 并等待接收循环彻底退出，避免它在关停窗口内新建并注册连接；
        // 之后再关闭全部连接并 Dispose 调度器，杜绝僵尸连接。
        var socket = Interlocked.Exchange(ref _socket, null);
        socket?.Dispose();

        var task = _receiveTask;
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        foreach (var kv in _connections)
        {
            await kv.Value.CloseAsync(CloseReason.ServerShutdown).ConfigureAwait(false);
        }
        foreach (var kv in _convConnections)
        {
            await kv.Value.CloseAsync(CloseReason.ServerShutdown).ConfigureAwait(false);
        }
        _connections.Clear();
        _convConnections.Clear();

        await _tickScheduler.DisposeAsync().ConfigureAwait(false);
        cts?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();
}
