using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Pixiu.Transport.Connections;
using Pixiu.Transport.Tcp;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.WebSocket;

/// <summary>
/// 高性能纯服务端 RFC 6455 WebSocket 监听器（100% NativeAOT，支持 ws:// 与 wss://）。
/// </summary>
/// <remarks>
/// 接收 TCP 连接后在异步握手任务中完成 TLS 升级（可选）与 RFC 6455 HTTP 101 升级握手，
/// 避免慢速握手阻塞 Accept 循环；非法 HTTP 请求或超长头部将被直接丢弃并关闭，不会污染业务会话注册表。
/// </remarks>
internal sealed class WebSocketTransportListener : ITransportListener
{
    private const string Rfc6455MagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly ListenEndpointOptions _endpointOptions;
    private readonly TransportServerOptions _serverOptions;
    private readonly TransportMetrics _metrics;
    private readonly Func<long> _nextConnectionId;
    private readonly ILogger _logger;
    private Socket? _listenSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;

    public TransportProtocol Protocol => TransportProtocol.WebSocket;
    public IPEndPoint? BoundEndPoint { get; private set; }

    public WebSocketTransportListener(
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

        var scheme = _endpointOptions.WebSocket.Certificate is not null ? "wss" : "ws";
        _logger.LogInformation("[Transport] WebSocket ({Scheme}) listener started on {EndPoint} (Path={Path})",
            scheme, BoundEndPoint, string.IsNullOrEmpty(_endpointOptions.WebSocket.Path) ? "*" : _endpointOptions.WebSocket.Path);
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
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException se) when (se.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Transport] WebSocket accept error.");
                continue;
            }

            if (_metrics.ActiveConnections >= _serverOptions.MaxConnections)
            {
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

            // 在后台独立任务完成 TLS 与 HTTP Upgrade 握手，防止慢速连接阻塞主 Accept 循环
            _ = CompleteHandshakeAndAcceptAsync(clientSocket, onConnectionAccepted, ct);
        }
    }

    private async Task CompleteHandshakeAndAcceptAsync(
        Socket clientSocket,
        Func<PipeConnectionBase, ValueTask> onConnectionAccepted,
        CancellationToken serverCt)
    {
        var wsOpts = _endpointOptions.WebSocket;
        var maxHeaderBytes = Math.Clamp(wsOpts.MaxHandshakeBytes, 1024, 64 * 1024);
        var buf = ArrayPool<byte>.Shared.Rent(maxHeaderBytes);
        SslStream? sslStream = null;

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        handshakeCts.CancelAfter(Math.Clamp(wsOpts.HandshakeTimeoutMs, 500, 30_000));
        var ct = handshakeCts.Token;

        try
        {
            // 若配置了服务端证书，先执行 TLS 1.2 / 1.3 加密握手（wss://）
            if (wsOpts.Certificate is not null)
            {
                var netStream = new NetworkStream(clientSocket, ownsSocket: false);
                sslStream = new SslStream(netStream, leaveInnerStreamOpen: false);
                await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = wsOpts.Certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, ct).ConfigureAwait(false);
            }

            // 读取 HTTP/1.1 升级请求头直至出现 "\r\n\r\n" 结束符
            var totalRead = 0;
            var headerEndIdx = -1;
            while (headerEndIdx < 0)
            {
                if (totalRead >= maxHeaderBytes)
                {
                    await SendHttpErrorAsync(clientSocket, sslStream, "431 Request Header Fields Too Large", ct).ConfigureAwait(false);
                    Cleanup();
                    return;
                }

                var n = sslStream is not null
                    ? await sslStream.ReadAsync(buf.AsMemory(totalRead, maxHeaderBytes - totalRead), ct).ConfigureAwait(false)
                    : await clientSocket.ReceiveAsync(buf.AsMemory(totalRead, maxHeaderBytes - totalRead), SocketFlags.None, ct).ConfigureAwait(false);

                if (n <= 0)
                {
                    Cleanup();
                    return;
                }

                totalRead += n;
                headerEndIdx = FindHeaderEnd(buf.AsSpan(0, totalRead));
            }

            var headerText = Encoding.ASCII.GetString(buf, 0, headerEndIdx);
            if (!TryParseHandshake(headerText, wsOpts, out var secWebSocketKey, out var selectedSubProtocol))
            {
                await SendHttpErrorAsync(clientSocket, sslStream, "400 Bad Request", ct).ConfigureAwait(false);
                Cleanup();
                return;
            }

            // 计算 RFC 6455 Sec-WebSocket-Accept = Base64(SHA1(key + GUID))
            var acceptKey = ComputeAcceptKey(secWebSocketKey);
            var responseBuilder = new StringBuilder(256);
            responseBuilder.Append("HTTP/1.1 101 Switching Protocols\r\n");
            responseBuilder.Append("Upgrade: websocket\r\n");
            responseBuilder.Append("Connection: Upgrade\r\n");
            responseBuilder.Append("Sec-WebSocket-Accept: ").Append(acceptKey).Append("\r\n");
            if (!string.IsNullOrEmpty(selectedSubProtocol))
            {
                responseBuilder.Append("Sec-WebSocket-Protocol: ").Append(selectedSubProtocol).Append("\r\n");
            }
            responseBuilder.Append("\r\n");

            var respBytes = Encoding.ASCII.GetBytes(responseBuilder.ToString());
            if (sslStream is not null)
            {
                await sslStream.WriteAsync(respBytes, ct).ConfigureAwait(false);
            }
            else
            {
                await clientSocket.SendAsync(respBytes, SocketFlags.None, ct).ConfigureAwait(false);
            }

            // 保留紧跟在 "\r\n\r\n" 之后的管线化 WebSocket 帧数据，交由 WebSocketPipeConnection 首轮解析
            var payloadStart = headerEndIdx + 4;
            var leftoverLen = totalRead - payloadStart;
            byte[]? leftover = null;
            if (leftoverLen > 0)
            {
                leftover = ArrayPool<byte>.Shared.Rent(leftoverLen);
                Buffer.BlockCopy(buf, payloadStart, leftover, 0, leftoverLen);
            }

            var conn = new WebSocketPipeConnection(
                _nextConnectionId(),
                clientSocket,
                sslStream,
                leftover,
                leftoverLen,
                _serverOptions,
                _metrics,
                _logger);

            await onConnectionAccepted(conn).ConfigureAwait(false);
        }
        catch
        {
            Cleanup();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        void Cleanup()
        {
            try { sslStream?.Dispose(); } catch { }
            try { clientSocket.Dispose(); } catch { }
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static bool TryParseHandshake(
        string headerText,
        WebSocketTransportOptions opts,
        out string secWebSocketKey,
        out string selectedSubProtocol)
    {
        secWebSocketKey = string.Empty;
        selectedSubProtocol = string.Empty;

        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;

        // 请求行校验：GET <path> HTTP/1.1
        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 3 || !string.Equals(reqParts[0], "GET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(opts.Path) && opts.Path != "*")
        {
            var reqPath = reqParts[1];
            var qIdx = reqPath.IndexOf('?');
            if (qIdx >= 0) reqPath = reqPath[..qIdx];
            if (!string.Equals(reqPath, opts.Path, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var hasUpgradeWs = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;

            var name = lines[i].AsSpan(0, colon).Trim();
            var value = lines[i].AsSpan(colon + 1).Trim();

            if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) &&
                value.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            {
                hasUpgradeWs = true;
            }
            else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
            {
                secWebSocketKey = value.ToString();
            }
            else if (!string.IsNullOrEmpty(opts.SubProtocol) &&
                     name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase) &&
                     value.Contains(opts.SubProtocol, StringComparison.OrdinalIgnoreCase))
            {
                selectedSubProtocol = opts.SubProtocol;
            }
        }

        return hasUpgradeWs && !string.IsNullOrWhiteSpace(secWebSocketKey);
    }

    private static string ComputeAcceptKey(string secWebSocketKey)
    {
        var combined = secWebSocketKey + Rfc6455MagicGuid;
        var asciiBytes = Encoding.ASCII.GetBytes(combined);
        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // RFC 6455 Section 4.2.2 协议标准要求固定使用 SHA-1 计算 Sec-WebSocket-Accept
        SHA1.HashData(asciiBytes, hash);
#pragma warning restore CA5350
        return Convert.ToBase64String(hash);
    }

    private static async ValueTask SendHttpErrorAsync(Socket socket, SslStream? ssl, string status, CancellationToken ct)
    {
        try
        {
            var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            if (ssl is not null) await ssl.WriteAsync(bytes, ct).ConfigureAwait(false);
            else await socket.SendAsync(bytes, SocketFlags.None, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null) { try { cts.Cancel(); } catch { } }

        var socket = Interlocked.Exchange(ref _listenSocket, null);
        socket?.Dispose();

        var task = _acceptLoopTask;
        if (task is not null) { try { await task.ConfigureAwait(false); } catch { } }

        cts?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();
}
