using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Pixiu.Transport.Connections;
using Pixiu.Transport.Tcp;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Udp;

/// <summary>
/// 高性能零分配 UDP 传输监听器。
/// </summary>
/// <remarks>
/// 接收循环全程复用单一 <see cref="SocketAddress"/> 与 <see cref="ArrayPool{T}"/> 缓冲区，
/// 并通过零分配值类型 <see cref="EndpointKey"/> 在并发字典中查找或懒创建虚拟 <see cref="UdpPipeConnection"/> 会话。
/// </remarks>
internal sealed class UdpTransportListener : ITransportListener
{
    private readonly ListenEndpointOptions _endpointOptions;
    private readonly TransportServerOptions _serverOptions;
    private readonly TransportMetrics _metrics;
    private readonly Func<long> _nextConnectionId;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<EndpointKey, UdpPipeConnection> _connections = new();

    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;

    public TransportProtocol Protocol => TransportProtocol.Udp;
    public IPEndPoint? BoundEndPoint { get; private set; }

    public UdpTransportListener(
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
    }

    public void Start(Func<PipeConnectionBase, ValueTask> onConnectionAccepted)
    {
        var ep = _endpointOptions.ToEndPoint();
        var socket = new Socket(ep.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = _endpointOptions.UdpReceiveBufferSize;
        socket.SendBufferSize = _endpointOptions.UdpSendBufferSize;

        if (OperatingSystem.IsWindows())
        {
            // 禁用 Windows 的 SIO_UDP_CONNRESET，防止对端返回 ICMP 端口不可达时中断服务端 UDP 接收循环
            const int SioUdpConnReset = unchecked((int)0x9800000C);
            try { socket.IOControl(SioUdpConnReset, [0], [0, 0, 0, 0]); } catch { }
        }

        socket.Bind(ep);
        _socket = socket;
        BoundEndPoint = socket.LocalEndPoint as IPEndPoint;
        _cts = new CancellationTokenSource();
        _receiveTask = ReceiveLoopAsync(socket, ep.AddressFamily, onConnectionAccepted, _cts.Token);

        _logger.LogInformation("[Transport] UDP listener started on {EndPoint}", BoundEndPoint);
    }

    private async Task ReceiveLoopAsync(
        Socket socket,
        AddressFamily family,
        Func<PipeConnectionBase, ValueTask> onConnectionAccepted,
        CancellationToken ct)
    {
        var bufferSize = Math.Clamp(_endpointOptions.MaxDatagramSize, 512, 65507);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var receiveAddress = new SocketAddress(family);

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
                    _logger.LogWarning(ex, "[Transport] UDP receive error.");
                    continue;
                }

                if (received <= 0)
                {
                    continue;
                }

                try
                {
                    var key = EndpointKey.FromSocketAddress(receiveAddress);

                    if (!_connections.TryGetValue(key, out var conn))
                    {
                        if (_metrics.ActiveConnections >= _serverOptions.MaxConnections)
                        {
                            _metrics.OnDroppedDatagram();
                            continue;
                        }

                        // 仅在首次发现新虚拟连接时克隆一次独立的 SocketAddress 供后续零分配发送复用
                        var ownedSa = new SocketAddress(receiveAddress.Family, receiveAddress.Size);
                        receiveAddress.Buffer.Span[..receiveAddress.Size].CopyTo(ownedSa.Buffer.Span);

                        conn = new UdpPipeConnection(
                            _nextConnectionId(),
                            socket,
                            key,
                            ownedSa,
                            RemoveConnection,
                            _serverOptions,
                            _metrics,
                            _logger);

                        if (_connections.TryAdd(key, conn))
                        {
                            _ = onConnectionAccepted(conn);
                        }
                        else
                        {
                            conn = _connections[key];
                        }
                    }

                    // 严格非阻塞入队（背压触发立即按 UDP 语义丢包，绝不 await FlushAsync 拖死同端口其他玩家）
                    conn.TryEnqueueDatagram(buffer.AsSpan(0, received));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Transport] UDP datagram dispatch failed; dropping datagram.");
                    _metrics.OnDroppedDatagram();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void RemoveConnection(EndpointKey key) => _connections.TryRemove(key, out _);

    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        foreach (var kv in _connections)
        {
            await kv.Value.CloseAsync(CloseReason.ServerShutdown).ConfigureAwait(false);
        }
        _connections.Clear();

        var socket = Interlocked.Exchange(ref _socket, null);
        socket?.Dispose();

        var task = _receiveTask;
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();
}
