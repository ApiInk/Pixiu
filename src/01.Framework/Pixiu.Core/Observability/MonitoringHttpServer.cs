using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pixiu.Observability;

/// <summary>
/// 内嵌安全运维控制面 HTTP 请求对象（供 <see cref="IAdminHttpHandler"/> 零反射处理）。
/// </summary>
public readonly record struct AdminHttpRequest(
    string Method,
    string Path,
    string Query,
    string Body,
    IReadOnlyDictionary<string, string> QueryParams);

/// <summary>
/// 内嵌安全运维控制面 HTTP 响应对象。
/// </summary>
public readonly record struct AdminHttpResponse(
    int StatusCode,
    string StatusText,
    string JsonBody)
{
    /// <summary>构造 200 OK JSON 响应。</summary>
    public static AdminHttpResponse Ok(string jsonBody) => new(200, "OK", jsonBody);

    /// <summary>构造 202 Accepted JSON 响应。</summary>
    public static AdminHttpResponse Accepted(string jsonBody) => new(202, "Accepted", jsonBody);

    /// <summary>构造 400 Bad Request JSON 响应。</summary>
    public static AdminHttpResponse BadRequest(string error) => new(400, "Bad Request", $"{{\"error\":\"{EscapeJson(error)}\"}}");

    /// <summary>构造 404 Not Found JSON 响应。</summary>
    public static AdminHttpResponse NotFound(string error = "admin_endpoint_not_found") => new(404, "Not Found", $"{{\"error\":\"{EscapeJson(error)}\"}}");

    private static string EscapeJson(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

/// <summary>
/// 可插拔的安全运维控制面路由处理器（用于处理 <c>/admin/*</c> 端点）。
/// </summary>
public interface IAdminHttpHandler
{
    /// <summary>异步处理已通过 Bearer Token 鉴权的运维控制请求。</summary>
    ValueTask<AdminHttpResponse> HandleAsync(AdminHttpRequest request, CancellationToken ct);
}

/// <summary>
/// 安全运维控制面配置选项（默认关闭；生产开启时务必配置强随机 <see cref="BearerToken"/> 且建议仅内网访问）。
/// </summary>
public sealed class AdminHttpOptions
{
    /// <summary>是否启用 <c>/admin/*</c> 运维控制端点（默认 <see langword="false"/>，关闭时所有 <c>/admin/*</c> 返回 404）。</summary>
    public bool Enabled { get; set; }

    /// <summary>运维鉴权 Bearer Token（调用方需在 HTTP 头携带 <c>Authorization: Bearer &lt;token&gt;</c>，使用恒定时间比对防时序攻击）。</summary>
    public string BearerToken { get; set; } = string.Empty;

    /// <summary>运维路由处理器实例。</summary>
    public IAdminHttpHandler? Handler { get; set; }
}

/// <summary>
/// 静态内嵌页面路由条目（零反射、100% NativeAOT，可在网关内置监控端口直接托管 <c>/demo</c> 或监控面板页面而无需 Nginx）。
/// </summary>
/// <param name="ContentType">HTTP Content-Type 响应头（例如 <c>"text/html; charset=utf-8"</c>）。</param>
/// <param name="Content">响应原始字节内容。</param>
public readonly record struct StaticHttpContent(string ContentType, byte[] Content);

/// <summary>
/// 超轻量级、100% NativeAOT 兼容的内置 HTTP 监控暴露服务（无需 ASP.NET Core 依赖，亦无需 Windows URLACL 管理员注册）。
/// </summary>
/// <remarks>
/// 直接基于原生 TCP <see cref="Socket"/> 提供低开销的监控与探针端点，并自动附加 CORS 跨域响应头：
/// <list type="bullet">
/// <item><description><c>GET /health</c>：健康检查探针（健康返回 HTTP 200，排空或异常返回 HTTP 503）。</description></item>
/// <item><description><c>GET /metrics</c>：标准 Prometheus 0.0.4 文本暴露格式，可直接对接 Prometheus 与 Grafana。</description></item>
/// <item><description><c>GET /api/metrics/snapshot</c>：实时结构化 JSON 节点快照。</description></item>
/// <item><description><c>GET /api/metrics/history</c>：实时时序 JSON 数组（支持查询参数 <c>?seconds=60..300</c>），供监控图表大盘消费。</description></item>
/// </list>
/// </remarks>
public sealed class MonitoringHttpServer : IAsyncDisposable
{
    private readonly IPEndPoint _listenEp;
    private readonly NetworkMetricsSampler _sampler;
    private readonly AdminHttpOptions? _adminOptions;
    private readonly IReadOnlyDictionary<string, StaticHttpContent>? _staticRoutes;
    private readonly byte[]? _expectedAuthHeaderBytes;
    private Socket? _listenSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    /// <summary>
    /// 获取服务启动后实际绑定的本地监听地址与端口（支持端口 0 动态分配）。
    /// </summary>
    public IPEndPoint? BoundEndPoint { get; private set; }

    /// <summary>
    /// 初始化内置 HTTP 监控暴露服务实例（可选挂载受 Bearer Token 保护的 <c>/admin/*</c> 安全运维控制端点及静态内嵌页面路由）。
    /// </summary>
    /// <param name="listenEp">期望绑定的本地 HTTP 监听终结点。</param>
    /// <param name="sampler">提供实时指标快照、历史序列及 Prometheus 文本的网络指标采样器。</param>
    /// <param name="adminOptions">可选的安全运维控制面配置（为空或未启用时完全隐藏 <c>/admin/*</c> 端点）。</param>
    /// <param name="staticRoutes">可选的静态页面路由映射（如 <c>"/demo"</c> 托管内嵌可视化竞技场，无需 Nginx）。</param>
    public MonitoringHttpServer(
        IPEndPoint listenEp,
        NetworkMetricsSampler sampler,
        AdminHttpOptions? adminOptions = null,
        IReadOnlyDictionary<string, StaticHttpContent>? staticRoutes = null)
    {
        _listenEp = listenEp;
        _sampler = sampler;
        _adminOptions = adminOptions;
        _staticRoutes = staticRoutes;
        if (adminOptions is { Enabled: true } && !string.IsNullOrEmpty(adminOptions.BearerToken))
        {
            _expectedAuthHeaderBytes = Encoding.UTF8.GetBytes("Bearer " + adminOptions.BearerToken);
        }
    }

    /// <summary>
    /// 绑定本地端口并启动异步 HTTP 监控请求监听循环。
    /// </summary>
    public void Start()
    {
        var socket = new Socket(_listenEp.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        socket.Bind(_listenEp);
        socket.Listen(128);

        _listenSocket = socket;
        BoundEndPoint = socket.LocalEndPoint as IPEndPoint;
        _cts = new CancellationTokenSource();
        _acceptTask = AcceptLoopAsync(socket, _cts.Token);
    }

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

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;

                var buf = new byte[8192];
                var n = await client.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false);
                if (n <= 0) return;

                var reqText = Encoding.UTF8.GetString(buf, 0, n);
                var headerEnd = reqText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var headerBlock = headerEnd >= 0 ? reqText[..headerEnd] : reqText;
                var reqBody = headerEnd >= 0 ? reqText[(headerEnd + 4)..] : string.Empty;

                var lineEnd = headerBlock.IndexOf('\r');
                var firstLine = lineEnd > 0 ? headerBlock[..lineEnd] : headerBlock;
                var parts = firstLine.Split(' ');
                var method = parts.Length >= 1 ? parts[0] : "GET";
                var rawPath = parts.Length >= 2 ? parts[1] : "/";

                var queryIdx = rawPath.IndexOf('?');
                var path = queryIdx >= 0 ? rawPath[..queryIdx] : rawPath;
                var query = queryIdx >= 0 ? rawPath[(queryIdx + 1)..] : string.Empty;

                string statusLine;
                string contentType;
                byte[] body;

                if (path.StartsWith("/admin/", StringComparison.Ordinal))
                {
                    if (_adminOptions is not { Enabled: true, Handler: not null })
                    {
                        statusLine = "404 Not Found";
                        contentType = "application/json; charset=utf-8";
                        body = "{\"error\":\"admin_disabled\"}"u8.ToArray();
                    }
                    else if (!ValidateAdminAuthorization(headerBlock))
                    {
                        statusLine = "401 Unauthorized";
                        contentType = "application/json; charset=utf-8";
                        body = "{\"error\":\"unauthorized\"}"u8.ToArray();
                    }
                    else
                    {
                        var adminReq = new AdminHttpRequest(method, path, query, reqBody, ParseQueryDictionary(query));
                        var adminRes = await _adminOptions.Handler.HandleAsync(adminReq, ct).ConfigureAwait(false);
                        statusLine = $"{adminRes.StatusCode} {adminRes.StatusText}";
                        contentType = "application/json; charset=utf-8";
                        body = Encoding.UTF8.GetBytes(adminRes.JsonBody);
                    }
                }
                else if (_staticRoutes is not null &&
                         string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                         _staticRoutes.TryGetValue(path, out var staticEntry))
                {
                    statusLine = "200 OK";
                    contentType = staticEntry.ContentType;
                    body = staticEntry.Content;
                }
                else switch (path)
                {
                    case "/health":
                    {
                        var snap = _sampler.LatestSnapshot;
                        statusLine = snap.Healthy ? "200 OK" : "503 Service Unavailable";
                        contentType = "application/json; charset=utf-8";
                        var hr = new HealthResponse
                        {
                            Status = snap.Healthy ? "healthy" : "draining",
                            NodeId = snap.NodeId,
                            UptimeSeconds = snap.UptimeSeconds,
                        };
                        body = JsonSerializer.SerializeToUtf8Bytes(hr, ObservabilityJsonContext.Default.HealthResponse);
                        break;
                    }

                    case "/metrics":
                    {
                        statusLine = "200 OK";
                        contentType = "text/plain; version=0.0.4; charset=utf-8";
                        body = Encoding.UTF8.GetBytes(_sampler.FormatPrometheus());
                        break;
                    }

                    case "/api/metrics/snapshot":
                    {
                        statusLine = "200 OK";
                        contentType = "application/json; charset=utf-8";
                        body = JsonSerializer.SerializeToUtf8Bytes(
                            _sampler.LatestSnapshot,
                            ObservabilityJsonContext.Default.NodeMetricsSnapshot);
                        break;
                    }

                    case "/api/metrics/history":
                    {
                        var seconds = ParseSecondsQuery(query, 60);
                        statusLine = "200 OK";
                        contentType = "application/json; charset=utf-8";
                        var hist = _sampler.GetHistory(seconds);
                        body = JsonSerializer.SerializeToUtf8Bytes(
                            hist,
                            ObservabilityJsonContext.Default.MetricsHistoryResponse);
                        break;
                    }

                    default:
                    {
                        statusLine = "404 Not Found";
                        contentType = "application/json; charset=utf-8";
                        body = "{\"error\":\"not_found\",\"endpoints\":[\"/health\",\"/metrics\",\"/api/metrics/snapshot\",\"/api/metrics/history\"]}"u8.ToArray();
                        break;
                    }
                }

                var header = $"HTTP/1.1 {statusLine}\r\n" +
                             $"Content-Type: {contentType}\r\n" +
                             $"Content-Length: {body.Length}\r\n" +
                             "Access-Control-Allow-Origin: *\r\n" +
                             "Connection: close\r\n\r\n";

                var headerBytes = Encoding.ASCII.GetBytes(header);
                await client.SendAsync(headerBytes, SocketFlags.None, ct).ConfigureAwait(false);
                if (body.Length > 0)
                {
                    await client.SendAsync(body, SocketFlags.None, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // 忽略畸形或对端提前中断的 HTTP 监控请求连接
            }
        }
    }

    private bool ValidateAdminAuthorization(string headerBlock)
    {
        // 若未配置 BearerToken 且显式启用，为安全起见拒绝未配置令牌的访问
        if (_expectedAuthHeaderBytes is null || _expectedAuthHeaderBytes.Length == 0)
        {
            return false;
        }

        foreach (var line in headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) continue;
            var actual = Encoding.UTF8.GetBytes(line["Authorization:".Length..].Trim());
            return CryptographicOperations.FixedTimeEquals(actual, _expectedAuthHeaderBytes);
        }

        return false;
    }

    private static Dictionary<string, string> ParseQueryDictionary(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                var k = Uri.UnescapeDataString(part[..eq]);
                var v = Uri.UnescapeDataString(part[(eq + 1)..]);
                dict[k] = v;
            }
            else
            {
                dict[Uri.UnescapeDataString(part)] = string.Empty;
            }
        }
        return dict;
    }

    private static int ParseSecondsQuery(string query, int defaultSeconds)
    {
        if (string.IsNullOrEmpty(query)) return defaultSeconds;
        foreach (var part in query.Split('&'))
        {
            if (part.StartsWith("seconds=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(part.AsSpan(8), out var v))
            {
                return v;
            }
        }

        return defaultSeconds;
    }

    /// <summary>
    /// 停止 HTTP 监控监听套接字并等待接收循环退出。
    /// </summary>
    /// <returns>表示服务停止完成的异步任务。</returns>
    public async ValueTask StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null) { try { cts.Cancel(); } catch { } }

        var sock = Interlocked.Exchange(ref _listenSocket, null);
        sock?.Dispose();

        if (_acceptTask is not null) { try { await _acceptTask.ConfigureAwait(false); } catch { } }
        cts?.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => StopAsync();
}
