using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Pixiu.Transport.Connections;
using Pixiu.Transport.Kcp;
using Pixiu.Transport.Tcp;
using Pixiu.Transport.Udp;
using Pixiu.Transport.WebSocket;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Transport;

/// <summary>
/// 统一的多协议（TCP / UDP / KCP）高性能 NativeAOT 传输服务端。
/// </summary>
/// <typeparam name="TPackage">管道过滤器解码产出的强类型业务数据包类型。</typeparam>
/// <typeparam name="TSession">与每条传输连接绑定的会话类型，必须派生自 <see cref="TransportSession"/>。</typeparam>
/// <remarks>
/// 整个连接建立、拆包、业务派发与关闭流程完全零反射：通过强类型泛型委托工厂创建会话和过滤器实例，
/// 并内置定时空闲连接扫描器与实时无锁监控指标（<see cref="Metrics"/>）。
/// </remarks>
public sealed class TransportServer<TPackage, TSession> : IAsyncDisposable
    where TSession : TransportSession
{
    private readonly TransportServerOptions _options;
    private readonly Func<TSession> _sessionFactory;
    private readonly Func<IPipelineFilter<TPackage>> _filterFactory;
    private readonly Func<TSession, TPackage, ValueTask> _onPackage;
    private readonly Func<TSession, ValueTask>? _onConnected;
    private readonly Func<TSession, CloseReason, ValueTask>? _onClosed;
    private readonly ILogger _logger;

    private readonly List<ITransportListener> _listeners = [];
    private readonly ConcurrentDictionary<long, (TSession Session, PipeConnectionBase Connection)> _activeSessions = new();
    private long _connectionIdSeq;
    private CancellationTokenSource? _idleCts;
    private Task? _idleSweepTask;
    private int _started;

    /// <summary>
    /// 获取当前传输服务端的无锁实时监控指标聚合器。
    /// </summary>
    public TransportMetrics Metrics { get; } = new();

    /// <summary>
    /// 获取当前所有已启动监听器的协议类型与实际绑定网络终结点列表（在监听端口配置为 0 时可用于读取系统分配的临时端口）。
    /// </summary>
    public IReadOnlyList<(TransportProtocol Protocol, IPEndPoint? BoundEndPoint)> BoundEndpoints =>
        _listeners.Select(l => (l.Protocol, l.BoundEndPoint)).ToArray();

    /// <summary>
    /// 初始化 <see cref="TransportServer{TPackage, TSession}"/> 实例。
    /// </summary>
    /// <param name="options">传输服务端配置选项，至少应包含一个监听端点配置。</param>
    /// <param name="sessionFactory">为每条新连接创建或从池中取出 <typeparamref name="TSession"/> 实例的工厂委托。</param>
    /// <param name="filterFactory">为每条新连接创建独立 <see cref="IPipelineFilter{TPackage}"/> 实例的工厂委托。</param>
    /// <param name="onPackage">每成功解码一个数据包时触发的异步业务处理回调。</param>
    /// <param name="onConnected">可选的新会话建立完成回调。</param>
    /// <param name="onClosed">可选的会话关闭回调，附带 <see cref="CloseReason"/>。</param>
    /// <param name="logger">可选日志记录器；为 <see langword="null"/> 时使用 <see cref="NullLogger.Instance"/>。</param>
    public TransportServer(
        TransportServerOptions options,
        Func<TSession> sessionFactory,
        Func<IPipelineFilter<TPackage>> filterFactory,
        Func<TSession, TPackage, ValueTask> onPackage,
        Func<TSession, ValueTask>? onConnected = null,
        Func<TSession, CloseReason, ValueTask>? onClosed = null,
        ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _filterFactory = filterFactory ?? throw new ArgumentNullException(nameof(filterFactory));
        _onPackage = onPackage ?? throw new ArgumentNullException(nameof(onPackage));
        _onConnected = onConnected;
        _onClosed = onClosed;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// 查找指定传输协议首个已启动监听器的实际绑定终结点。
    /// </summary>
    /// <param name="protocol">目标传输协议类型。</param>
    /// <returns>若存在对应协议的监听器则返回其绑定的 <see cref="IPEndPoint"/>，否则返回 <see langword="null"/>。</returns>
    public IPEndPoint? GetBoundEndPoint(TransportProtocol protocol)
    {
        foreach (var l in _listeners)
        {
            if (l.Protocol == protocol)
            {
                return l.BoundEndPoint;
            }
        }

        return null;
    }

    /// <summary>
    /// 启动所有配置的协议监听器（TCP / UDP / KCP），并在配置了空闲超时时启动后台空闲连接清理巡检任务。
    /// </summary>
    /// <exception cref="InvalidOperationException">当服务端已启动或未配置任何监听端点时抛出。</exception>
    /// <exception cref="NotSupportedException">当监听端点配置了不受支持的传输协议时抛出。</exception>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("TransportServer is already started.");
        }

        if (_options.Listeners.Count == 0)
        {
            throw new InvalidOperationException("At least one ListenEndpointOptions must be configured.");
        }

        foreach (var ep in _options.Listeners)
        {
            ITransportListener listener = ep.Protocol switch
            {
                TransportProtocol.Tcp => new TcpTransportListener(ep, _options, Metrics, NextConnectionId, _logger),
                TransportProtocol.Udp => new UdpTransportListener(ep, _options, Metrics, NextConnectionId, _logger),
                TransportProtocol.Kcp => new KcpTransportListener(ep, _options, Metrics, NextConnectionId, _logger),
                TransportProtocol.WebSocket => new WebSocketTransportListener(ep, _options, Metrics, NextConnectionId, _logger),
                _ => throw new NotSupportedException($"Unsupported protocol: {ep.Protocol}"),
            };

            listener.Start(HandleConnectionAcceptedAsync);
            _listeners.Add(listener);
        }

        if (_options.IdleTimeoutSeconds > 0)
        {
            _idleCts = new CancellationTokenSource();
            _idleSweepTask = SweepIdleConnectionsAsync(_idleCts.Token);
        }
    }

    private long NextConnectionId() => Interlocked.Increment(ref _connectionIdSeq);

    private ValueTask HandleConnectionAcceptedAsync(PipeConnectionBase connection)
    {
        var session = _sessionFactory();
        session.Attach(connection);

        _activeSessions.TryAdd(connection.ConnectionId, (session, connection));
        Metrics.OnConnectionAccepted(connection.Protocol);

        _ = RunSessionAsync(session, connection);
        return ValueTask.CompletedTask;
    }

    private async Task RunSessionAsync(TSession session, PipeConnectionBase connection)
    {
        var filter = _filterFactory();
        try
        {
            if (_onConnected is not null)
            {
                await _onConnected(session).ConfigureAwait(false);
            }

            await connection.RunPumpAsync(session, filter, _onPackage).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Transport] Unhandled exception in session {SessionId}.", connection.ConnectionId);
        }
        finally
        {
            _activeSessions.TryRemove(connection.ConnectionId, out _);
            Metrics.OnConnectionClosed(connection.Protocol);

            if (_onClosed is not null)
            {
                try
                {
                    await _onClosed(session, connection.CloseReason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Transport] Error in OnClosed callback for session {SessionId}.", connection.ConnectionId);
                }
            }

            session.Reset();
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task SweepIdleConnectionsAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.IdleSweepIntervalSeconds));
        var idleTicks = (long)(_options.IdleTimeoutSeconds * Stopwatch.Frequency);
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = Stopwatch.GetTimestamp();
                foreach (var kv in _activeSessions)
                {
                    var conn = kv.Value.Connection;
                    if (now - conn.LastActiveTimestamp > idleTicks)
                    {
                        _logger.LogDebug("[Transport] Closing idle session {SessionId} ({Protocol}).",
                            conn.ConnectionId, conn.Protocol);
                        _ = conn.CloseAsync(CloseReason.IdleTimeout);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止退出
        }
    }

    /// <summary>
    /// 幂等、优雅地停止传输服务端：停止空闲清理任务、关闭全部协议监听器，并以 <see cref="CloseReason.ServerShutdown"/> 关闭所有活跃会话。
    /// </summary>
    /// <returns>表示异步停止操作完成的 <see cref="ValueTask"/>。</returns>
    public async ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        var idleCts = Interlocked.Exchange(ref _idleCts, null);
        if (idleCts is not null)
        {
            try { idleCts.Cancel(); } catch { }
            if (_idleSweepTask is not null)
            {
                try { await _idleSweepTask.ConfigureAwait(false); } catch { }
            }
            idleCts.Dispose();
        }

        foreach (var listener in _listeners)
        {
            await listener.StopAsync().ConfigureAwait(false);
        }
        _listeners.Clear();

        foreach (var kv in _activeSessions)
        {
            await kv.Value.Connection.CloseAsync(CloseReason.ServerShutdown).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 异步释放服务端资源，等价于调用 <see cref="StopAsync"/>。
    /// </summary>
    /// <returns>表示异步释放操作完成的 <see cref="ValueTask"/>。</returns>
    public ValueTask DisposeAsync() => StopAsync();
}
