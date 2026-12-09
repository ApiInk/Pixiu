using System.Net;
using System.Net.Sockets;
using Pixiu.Transport.Connections;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Tcp;

/// <summary>
/// 内部传输层协议监听器统一契约（由 TCP、UDP 与 KCP 监听器分别实现）。
/// </summary>
internal interface ITransportListener : IAsyncDisposable
{
    /// <summary>
    /// 获取当前监听器承载的传输协议类型。
    /// </summary>
    TransportProtocol Protocol { get; }

    /// <summary>
    /// 获取套接字实际绑定的本地 IP 与端口；尚未启动时为 <see langword="null"/>。
    /// </summary>
    IPEndPoint? BoundEndPoint { get; }

    /// <summary>
    /// 绑定端口并启动后台监听循环，在新连接建立时回调 <paramref name="onConnectionAccepted"/>。
    /// </summary>
    /// <param name="onConnectionAccepted">新连接接入回调。</param>
    void Start(Func<PipeConnectionBase, ValueTask> onConnectionAccepted);

    /// <summary>
    /// 异步停止监听循环并释放底层套接字与相关资源。
    /// </summary>
    /// <returns>表示异步停止操作完成的 <see cref="ValueTask"/>。</returns>
    ValueTask StopAsync();
}

/// <summary>
/// 高性能 TCP 传输监听器，负责接收新客户端连接、应用套接字调优参数并执行最大连接数准入限制。
/// </summary>
internal sealed class TcpTransportListener : ITransportListener
{
    private readonly ListenEndpointOptions _endpointOptions;
    private readonly TransportServerOptions _serverOptions;
    private readonly TransportMetrics _metrics;
    private readonly Func<long> _nextConnectionId;
    private readonly ILogger _logger;
    private Socket? _listenSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;

    public TransportProtocol Protocol => TransportProtocol.Tcp;
    public IPEndPoint? BoundEndPoint { get; private set; }

    public TcpTransportListener(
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
        var socket = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

        if (ep.AddressFamily == AddressFamily.InterNetworkV6 && ep.Address.Equals(IPAddress.IPv6Any))
        {
            // IPv6 通配监听时开启双栈模式，同时兼容 IPv4 与 IPv6 客户端接入
            socket.DualMode = true;
        }

        socket.NoDelay = _endpointOptions.NoDelay;
        socket.ReceiveBufferSize = _serverOptions.ReceiveBufferSize;
        socket.SendBufferSize = _serverOptions.SendBufferSize;
        socket.Bind(ep);
        socket.Listen(_endpointOptions.Backlog);

        _listenSocket = socket;
        BoundEndPoint = socket.LocalEndPoint as IPEndPoint;
        _cts = new CancellationTokenSource();
        _acceptLoopTask = AcceptLoopAsync(socket, onConnectionAccepted, _cts.Token);

        _logger.LogInformation("[Transport] TCP listener started on {EndPoint} (Backlog={Backlog}, NoDelay={NoDelay})",
            BoundEndPoint, _endpointOptions.Backlog, _endpointOptions.NoDelay);
    }

    private async Task AcceptLoopAsync(
        Socket listenSocket,
        Func<PipeConnectionBase, ValueTask> onConnectionAccepted,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket clientSocket;
            try
            {
                clientSocket = await listenSocket.AcceptAsync(ct).ConfigureAwait(false);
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
                _logger.LogError(ex, "[Transport] TCP accept error.");
                continue;
            }

            if (_metrics.ActiveConnections >= _serverOptions.MaxConnections)
            {
                _logger.LogWarning("[Transport] Max connections ({Max}) reached; rejecting TCP peer {Remote}.",
                    _serverOptions.MaxConnections, clientSocket.RemoteEndPoint);
                clientSocket.Dispose();
                continue;
            }

            try
            {
                clientSocket.NoDelay = _endpointOptions.NoDelay;
                clientSocket.ReceiveBufferSize = _serverOptions.ReceiveBufferSize;
                clientSocket.SendBufferSize = _serverOptions.SendBufferSize;
            }
            catch
            {
                clientSocket.Dispose();
                continue;
            }

            var conn = new TcpPipeConnection(
                _nextConnectionId(),
                clientSocket,
                _serverOptions,
                _metrics,
                _logger);

            _ = onConnectionAccepted(conn);
        }
    }

    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        var socket = Interlocked.Exchange(ref _listenSocket, null);
        socket?.Dispose();

        var task = _acceptLoopTask;
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();
}
