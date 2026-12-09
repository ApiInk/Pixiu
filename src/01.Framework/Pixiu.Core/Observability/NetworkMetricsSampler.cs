using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Pixiu.Transport;

namespace Pixiu.Observability;

/// <summary>
/// 实时 1 秒粒度网络与进程运行时指标采样器（100% NativeAOT 兼容）。
/// </summary>
/// <remarks>
/// 聚合传输层计数器、网关扩展遥测以及 .NET 进程运行时指标，提供三种标准输出渠道：
/// <list type="number">
/// <item><description>固定容量环形时序缓冲区（默认保留 300 秒 = 5 分钟），支持实时监控大盘零延迟拉取历史曲线。</description></item>
/// <item><description>标准 .NET <see cref="Meter"/>（名称为 <c>"Pixiu.Network"</c>），原生兼容 <c>dotnet-counters</c> 与 OpenTelemetry。</description></item>
/// <item><description>标准 Prometheus 0.0.4 文本格式导出器（<see cref="FormatPrometheus"/>）。</description></item>
/// </list>
/// </remarks>
public sealed class NetworkMetricsSampler : IAsyncDisposable
{
    private readonly string _nodeId;
    private readonly string _nodeType;
    private readonly TransportMetrics _transport;
    private readonly Func<ExtraGatewayCounters>? _extraProvider;
    private readonly Func<Dictionary<string, double>?>? _customMetricsProvider;
    private readonly Func<bool>? _healthProvider;
    private readonly int _sampleIntervalMs;
    private readonly MetricsPoint[] _ringBuffer;
    private readonly Lock _ringLock = new();
    private readonly Lock _sampleLock = new();
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Meter _meter;
    private readonly CancellationTokenSource _cts = new();

    private int _ringHead;
    private int _ringCount;
    private Task? _sampleTask;
    private int _disposed;

    // 上一次采样基线快照，用于计算差分速率与增量
    private TransportMetricsSnapshot _prevTransport;
    private TimeSpan _prevCpuTime;
    private long _prevSampleTs;
    private int _prevGen0;
    private int _prevGen1;
    private int _prevGen2;
    private long _prevOutboundBatches;
    private long _prevOutboundDispatched;
    private long _prevOutboundWireBytes;
    private double _peakRxPerSec;
    private volatile NodeMetricsSnapshot _latestSnapshot;

    /// <summary>
    /// 获取最近一次采样生成的只读节点指标快照（无锁 volatile 读取）。
    /// </summary>
    public NodeMetricsSnapshot LatestSnapshot => _latestSnapshot;

    /// <summary>
    /// 初始化网络与运行时指标采样器，并自动注册标准 <see cref="Meter"/> 可观测仪表。
    /// </summary>
    /// <param name="nodeId">当前节点唯一 ID。</param>
    /// <param name="transport">底层传输层指标收集器实例。</param>
    /// <param name="nodeType">节点角色类型标签，默认为 <c>"Gateway"</c>。</param>
    /// <param name="extraProvider">可选的网关/应用层扩展计数器回调提供器。</param>
    /// <param name="customMetricsProvider">可选的业务自定义键值对指标回调提供器。</param>
    /// <param name="healthProvider">可选的节点健康状态探测回调；未提供时默认返回健康。</param>
    /// <param name="historySeconds">环形缓冲区保留的历史采样点上限（自动钳制在 10–3600 之间），默认 300。</param>
    /// <param name="sampleIntervalMs">周期采样时间间隔（毫秒，自动钳制在 100–60000 之间），默认 1000 毫秒。</param>
    public NetworkMetricsSampler(
        string nodeId,
        TransportMetrics transport,
        string nodeType = "Gateway",
        Func<ExtraGatewayCounters>? extraProvider = null,
        Func<Dictionary<string, double>?>? customMetricsProvider = null,
        Func<bool>? healthProvider = null,
        int historySeconds = 300,
        int sampleIntervalMs = 1000)
    {
        _nodeId = nodeId;
        _nodeType = nodeType;
        _transport = transport;
        _extraProvider = extraProvider;
        _customMetricsProvider = customMetricsProvider;
        _healthProvider = healthProvider;
        _sampleIntervalMs = Math.Clamp(sampleIntervalMs, 100, 60_000);
        _ringBuffer = new MetricsPoint[Math.Clamp(historySeconds, 10, 3600)];

        _prevTransport = transport.Snapshot();
        _prevCpuTime = _process.TotalProcessorTime;
        _prevSampleTs = Stopwatch.GetTimestamp();
        _prevGen0 = GC.CollectionCount(0);
        _prevGen1 = GC.CollectionCount(1);
        _prevGen2 = GC.CollectionCount(2);

        _latestSnapshot = new NodeMetricsSnapshot
        {
            NodeId = _nodeId,
            NodeType = _nodeType,
            Healthy = true,
            ProcessorCount = Environment.ProcessorCount,
        };

        // 注册标准 .NET System.Diagnostics.Metrics 指标仪表（兼容 dotnet-counters 与 OpenTelemetry）
        var baseTags = new[]
        {
            new KeyValuePair<string, object?>("node.id", _nodeId),
            new KeyValuePair<string, object?>("node.type", _nodeType),
        };
        _meter = new Meter(PixiuTelemetry.NetworkMeterName, PixiuTelemetry.Version);
        _meter.CreateObservableGauge("pixiu_active_connections", () => new Measurement<long>(_transport.ActiveConnections, baseTags), description: "Current active connections");
        _meter.CreateObservableGauge("pixiu_authenticated_roles", () => new Measurement<long>(_latestSnapshot.Latest.AuthenticatedRoles, baseTags), description: "Current authenticated online roles");
        _meter.CreateObservableGauge("pixiu_inflight_concurrency", () => new Measurement<long>(_transport.InFlightHandlers, baseTags), description: "Current in-flight packet handlers");
        _meter.CreateObservableGauge("pixiu_rx_packets_per_sec", () => new Measurement<double>(_latestSnapshot.Latest.RxPacketsPerSec, baseTags), description: "Inbound packets per second");
        _meter.CreateObservableGauge("pixiu_tx_packets_per_sec", () => new Measurement<double>(_latestSnapshot.Latest.TxPacketsPerSec, baseTags), description: "Outbound packets per second");
        _meter.CreateObservableGauge("pixiu_rx_bytes_per_sec", () => new Measurement<double>(_latestSnapshot.Latest.RxBytesPerSec, baseTags), description: "Inbound bytes per second");
        _meter.CreateObservableGauge("pixiu_tx_bytes_per_sec", () => new Measurement<double>(_latestSnapshot.Latest.TxBytesPerSec, baseTags), description: "Outbound bytes per second");
        _meter.CreateObservableGauge("pixiu_handler_latency_p99_ms", () => new Measurement<double>(_latestSnapshot.Latest.LatencyP99Ms, baseTags), description: "P99 handler latency in ms");
        _meter.CreateObservableCounter("pixiu_packets_received_total", () => new Measurement<long>(_transport.TotalPacketsReceived, baseTags));
        _meter.CreateObservableCounter("pixiu_packets_sent_total", () => new Measurement<long>(_transport.TotalPacketsSent, baseTags));
        _meter.CreateObservableCounter("pixiu_outbound_backpressure_drops_total", () => new Measurement<long>(_latestSnapshot.Latest.OutboundBackpressureDropsTotal, baseTags));
        _meter.CreateObservableCounter("pixiu_crc_mismatch_drops_total", () => new Measurement<long>(_latestSnapshot.Latest.CrcMismatchDropsTotal, baseTags));
        _meter.CreateObservableCounter("pixiu_unauth_drops_total", () => new Measurement<long>(_latestSnapshot.Latest.UnauthDropsTotal, baseTags));
    }

    /// <summary>
    /// 立即执行一次首帧采样并启动后台周期性采样循环。
    /// </summary>
    public void Start()
    {
        SampleNow();
        _sampleTask = RunLoopAsync(_cts.Token);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_sampleIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                SampleNow();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机取消
        }
    }

    /// <summary>
    /// 强制立即计算一次指标差分采样，更新 <see cref="LatestSnapshot"/> 并将新数据点追加到历史环形缓冲区。
    /// </summary>
    /// <returns>本次采样生成的最新 <see cref="NodeMetricsSnapshot"/>。</returns>
    public NodeMetricsSnapshot SampleNow()
    {
        lock (_sampleLock)
        {
            return SampleNowCore();
        }
    }

    private NodeMetricsSnapshot SampleNowCore()
    {
        var nowTs = Stopwatch.GetTimestamp();
        var elapsedSec = Math.Max(0.001, (nowTs - _prevSampleTs) / (double)Stopwatch.Frequency);
        var cur = _transport.Snapshot();
        var latency = _transport.HandlerLatency.CaptureAndReset();
        var extra = _extraProvider is not null ? _extraProvider() : default;

        var rxPerSec = Math.Max(0, cur.TotalPacketsReceived - _prevTransport.TotalPacketsReceived) / elapsedSec;
        var txPerSec = Math.Max(0, cur.TotalPacketsSent - _prevTransport.TotalPacketsSent) / elapsedSec;
        var rxBps = Math.Max(0, cur.TotalBytesReceived - _prevTransport.TotalBytesReceived) / elapsedSec;
        var txBps = Math.Max(0, cur.TotalBytesSent - _prevTransport.TotalBytesSent) / elapsedSec;
        var acceptsPerSec = Math.Max(0, cur.TotalAccepted - _prevTransport.TotalAccepted) / elapsedSec;
        var closesPerSec = Math.Max(0, cur.TotalClosed - _prevTransport.TotalClosed) / elapsedSec;

        var tcpRxPerSec = Math.Max(0, cur.Tcp.TotalPacketsReceived - _prevTransport.Tcp.TotalPacketsReceived) / elapsedSec;
        var udpRxPerSec = Math.Max(0, cur.Udp.TotalPacketsReceived - _prevTransport.Udp.TotalPacketsReceived) / elapsedSec;
        var kcpRxPerSec = Math.Max(0, cur.Kcp.TotalPacketsReceived - _prevTransport.Kcp.TotalPacketsReceived) / elapsedSec;
        var wsRxPerSec = Math.Max(0, cur.WebSocket.TotalPacketsReceived - _prevTransport.WebSocket.TotalPacketsReceived) / elapsedSec;

        if (rxPerSec > _peakRxPerSec) _peakRxPerSec = rxPerSec;

        var curCpu = _process.TotalProcessorTime;
        var cpuCoresUsed = Math.Max(0, (curCpu - _prevCpuTime).TotalSeconds / elapsedSec);
        var cpuPct = (cpuCoresUsed / Environment.ProcessorCount) * 100.0;

        var g0 = GC.CollectionCount(0);
        var g1 = GC.CollectionCount(1);
        var g2 = GC.CollectionCount(2);
        var gcInfo = GC.GetGCMemoryInfo();

        var deltaBatches = Math.Max(0, extra.OutboundSocketBatches - _prevOutboundBatches);
        var deltaDispatched = Math.Max(0, extra.OutboundDispatchedFrames - _prevOutboundDispatched);
        var deltaWireBytes = Math.Max(0, extra.OutboundBatchWireBytes - _prevOutboundWireBytes);
        var avgBatchBytes = deltaBatches > 0 ? deltaWireBytes / (double)deltaBatches : 0.0;
        var avgFramesPerBatch = deltaBatches > 0 ? deltaDispatched / (double)deltaBatches : 0.0;

        var point = new MetricsPoint
        {
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ActiveConnections = cur.ActiveConnections,
            PeakConnections = cur.PeakConnections,
            TcpConnections = cur.Tcp.ActiveConnections,
            UdpConnections = cur.Udp.ActiveConnections,
            KcpConnections = cur.Kcp.ActiveConnections,
            WebSocketConnections = cur.WebSocket.ActiveConnections,
            AuthenticatedRoles = extra.AuthenticatedRoles,
            InFlightConcurrency = cur.InFlightHandlers,
            PeakInFlightConcurrency = cur.PeakInFlightHandlers,
            AcceptsPerSec = Math.Round(acceptsPerSec, 2),
            ClosesPerSec = Math.Round(closesPerSec, 2),
            RxPacketsPerSec = Math.Round(rxPerSec, 2),
            TxPacketsPerSec = Math.Round(txPerSec, 2),
            PeakRxPacketsPerSec = Math.Round(_peakRxPerSec, 2),
            RxBytesPerSec = Math.Round(rxBps, 2),
            TxBytesPerSec = Math.Round(txBps, 2),
            TcpRxPerSec = Math.Round(tcpRxPerSec, 2),
            UdpRxPerSec = Math.Round(udpRxPerSec, 2),
            KcpRxPerSec = Math.Round(kcpRxPerSec, 2),
            WebSocketRxPerSec = Math.Round(wsRxPerSec, 2),
            LatencyAvgMs = Math.Round(latency.AvgMs, 3),
            LatencyP50Ms = Math.Round(latency.P50Ms, 3),
            LatencyP95Ms = Math.Round(latency.P95Ms, 3),
            LatencyP99Ms = Math.Round(latency.P99Ms, 3),
            LatencyMaxMs = Math.Round(latency.MaxMs, 3),
            CpuCoresUsed = Math.Round(cpuCoresUsed, 3),
            CpuPercent = Math.Round(cpuPct, 2),
            ManagedHeapMb = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 2),
            WorkingSetMb = Math.Round(_process.WorkingSet64 / 1048576.0, 2),
            GcGen0Delta = g0 - _prevGen0,
            GcGen1Delta = g1 - _prevGen1,
            GcGen2Delta = g2 - _prevGen2,
            GcPausePct = Math.Round(gcInfo.PauseTimePercentage, 2),
            ThreadPoolThreads = ThreadPool.ThreadCount,
            ThreadPoolPendingItems = ThreadPool.PendingWorkItemCount,
            ProtocolErrorsTotal = cur.TotalProtocolErrors,
            CrcMismatchDropsTotal = extra.CrcMismatchDropped,
            UnauthDropsTotal = extra.UnauthDropped,
            SendTimeoutsTotal = cur.TotalSendTimeouts,
            OutboundBackpressureDropsTotal = extra.OutboundBackpressureDrops,
            OutboundMaxShardSaturationPct = Math.Round(extra.OutboundMaxShardSaturationPct, 2),
            OutboundAvgBatchBytes = Math.Round(avgBatchBytes, 1),
            OutboundAvgFramesPerBatch = Math.Round(avgFramesPerBatch, 2),
            OutboundMtuSplitsTotal = extra.OutboundMtuSplits,
            OutboundPriorityShedLowTotal = extra.OutboundPriorityShedLow,
            OutboundPriorityShedNormalTotal = extra.OutboundPriorityShedNormal,
            OutboundDualChannelOffloadedTotal = extra.OutboundDualChannelOffloaded,
            OutboundCoalesceWindowMs = Math.Round(extra.OutboundCoalesceWindowMs, 2),
            RateLimitedDropsTotal = extra.RateLimitedDropped,
            ReplayDropsTotal = extra.ReplayDropped,
            ActiveHeldSessions = extra.ActiveHeldSessions,
            SessionResumesTotal = extra.SessionResumes,
            LoginQueueLength = extra.LoginQueueLength,
            LoginQueueAdmittedTotal = extra.LoginQueueAdmitted,
            LoginQueueRejectedTotal = extra.LoginQueueRejected,
        };

        lock (_ringLock)
        {
            _ringBuffer[_ringHead] = point;
            _ringHead = (_ringHead + 1) % _ringBuffer.Length;
            if (_ringCount < _ringBuffer.Length) _ringCount++;
        }

        _prevTransport = cur;
        _prevCpuTime = curCpu;
        _prevSampleTs = nowTs;
        _prevGen0 = g0;
        _prevGen1 = g1;
        _prevGen2 = g2;
        _prevOutboundBatches = extra.OutboundSocketBatches;
        _prevOutboundDispatched = extra.OutboundDispatchedFrames;
        _prevOutboundWireBytes = extra.OutboundBatchWireBytes;

        var snapshot = new NodeMetricsSnapshot
        {
            NodeId = _nodeId,
            NodeType = _nodeType,
            Healthy = _healthProvider?.Invoke() ?? true,
            UptimeSeconds = Math.Round((nowTs - _startTimestamp) / (double)Stopwatch.Frequency, 1),
            ProcessorCount = Environment.ProcessorCount,
            Latest = point,
            TotalAcceptedConnections = cur.TotalAccepted,
            TotalClosedConnections = cur.TotalClosed,
            TotalPacketsReceived = cur.TotalPacketsReceived,
            TotalPacketsSent = cur.TotalPacketsSent,
            TotalBytesReceived = cur.TotalBytesReceived,
            TotalBytesSent = cur.TotalBytesSent,
            LocalHandledTotal = extra.LocalHandled,
            BattleForwardedTotal = extra.BattleForwarded,
            OuterForwardedTotal = extra.OuterForwarded,
            ExtraMetrics = _customMetricsProvider?.Invoke(),
        };

        _latestSnapshot = snapshot;
        return snapshot;
    }

    /// <summary>
    /// 从环形缓冲区中按时间正序提取最近指定数量的历史时序采样点。
    /// </summary>
    /// <param name="maxPoints">请求返回的最大采样点个数（将自动钳制在 1 与缓冲区容量之间），默认 60。</param>
    /// <returns>包含节点 ID 与历史采样点列表的 <see cref="MetricsHistoryResponse"/>。</returns>
    public MetricsHistoryResponse GetHistory(int maxPoints = 60)
    {
        maxPoints = Math.Clamp(maxPoints, 1, _ringBuffer.Length);
        var list = new List<MetricsPoint>(maxPoints);

        lock (_ringLock)
        {
            var count = Math.Min(_ringCount, maxPoints);
            var start = (_ringHead - count + _ringBuffer.Length) % _ringBuffer.Length;
            for (var i = 0; i < count; i++)
            {
                list.Add(_ringBuffer[(start + i) % _ringBuffer.Length]);
            }
        }

        return new MetricsHistoryResponse
        {
            NodeId = _nodeId,
            Count = list.Count,
            Points = list,
        };
    }

    /// <summary>
    /// 将当前最新节点指标格式化为标准 Prometheus 文本暴露格式（version 0.0.4）。
    /// </summary>
    /// <returns>包含所有 Gauge 与 Counter 指标定义的 Prometheus 文本内容。</returns>
    public string FormatPrometheus()
    {
        var s = _latestSnapshot;
        var p = s.Latest;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(2048);

        void Gauge(string name, string help, double val, string? labels = null)
        {
            if (labels is null)
            {
                sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
                sb.Append("# TYPE ").Append(name).AppendLine(" gauge");
                sb.Append(name).Append("{node=\"").Append(s.NodeId).Append("\"} ").AppendLine(val.ToString("G", inv));
            }
            else
            {
                sb.Append(name).Append("{node=\"").Append(s.NodeId).Append("\",").Append(labels).Append("} ").AppendLine(val.ToString("G", inv));
            }
        }

        void Counter(string name, string help, long val)
        {
            sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
            sb.Append("# TYPE ").Append(name).AppendLine(" counter");
            sb.Append(name).Append("{node=\"").Append(s.NodeId).Append("\"} ").AppendLine(val.ToString(inv));
        }

        Gauge("pixiu_active_connections", "Current active client connections", p.ActiveConnections);
        sb.AppendLine("# HELP pixiu_protocol_active_connections Active connections by transport protocol");
        sb.AppendLine("# TYPE pixiu_protocol_active_connections gauge");
        Gauge("pixiu_protocol_active_connections", "", p.TcpConnections, "protocol=\"tcp\"");
        Gauge("pixiu_protocol_active_connections", "", p.UdpConnections, "protocol=\"udp\"");
        Gauge("pixiu_protocol_active_connections", "", p.KcpConnections, "protocol=\"kcp\"");
        Gauge("pixiu_protocol_active_connections", "", p.WebSocketConnections, "protocol=\"ws\"");

        Gauge("pixiu_authenticated_roles", "Authenticated online roles", p.AuthenticatedRoles);
        Gauge("pixiu_inflight_concurrency", "Current in-flight concurrent packet handlers", p.InFlightConcurrency);
        Gauge("pixiu_rx_packets_per_second", "Inbound packet throughput (QPS)", p.RxPacketsPerSec);
        Gauge("pixiu_tx_packets_per_second", "Outbound packet throughput (packets/s)", p.TxPacketsPerSec);
        Gauge("pixiu_rx_bytes_per_second", "Inbound bandwidth (bytes/s)", p.RxBytesPerSec);
        Gauge("pixiu_tx_bytes_per_second", "Outbound bandwidth (bytes/s)", p.TxBytesPerSec);
        Gauge("pixiu_handler_latency_p50_ms", "P50 packet handler latency (ms)", p.LatencyP50Ms);
        Gauge("pixiu_handler_latency_p95_ms", "P95 packet handler latency (ms)", p.LatencyP95Ms);
        Gauge("pixiu_handler_latency_p99_ms", "P99 packet handler latency (ms)", p.LatencyP99Ms);
        Gauge("pixiu_cpu_cores_used", "Logical CPU cores consumed", p.CpuCoresUsed);
        Gauge("pixiu_managed_heap_mb", "Managed GC heap size (MB)", p.ManagedHeapMb);
        Gauge("pixiu_working_set_mb", "Process Working Set RSS (MB)", p.WorkingSetMb);
        Gauge("pixiu_gc_pause_percent", "GC pause time percentage", p.GcPausePct);
        Gauge("pixiu_outbound_max_shard_saturation_percent", "Highest outbound shard queue saturation (%)", p.OutboundMaxShardSaturationPct);
        Gauge("pixiu_outbound_avg_batch_bytes", "Average coalesced outbound socket batch size (bytes)", p.OutboundAvgBatchBytes);
        Gauge("pixiu_outbound_avg_frames_per_batch", "Average coalesced frames per socket write", p.OutboundAvgFramesPerBatch);
        Gauge("pixiu_outbound_coalesce_window_ms", "Current adaptive outbound coalescing window (ms)", p.OutboundCoalesceWindowMs);
        Gauge("pixiu_active_held_sessions", "Disconnected sessions currently held in reconnect grace window", p.ActiveHeldSessions);
        Gauge("pixiu_gateway_login_queue_length", "Players currently waiting in edge login admission queue", p.LoginQueueLength);

        Counter("pixiu_packets_received_total", "Cumulative inbound packets", s.TotalPacketsReceived);
        Counter("pixiu_packets_sent_total", "Cumulative outbound packets", s.TotalPacketsSent);
        Counter("pixiu_bytes_received_total", "Cumulative inbound bytes", s.TotalBytesReceived);
        Counter("pixiu_bytes_sent_total", "Cumulative outbound bytes", s.TotalBytesSent);
        Counter("pixiu_protocol_errors_total", "Cumulative protocol errors", p.ProtocolErrorsTotal);
        Counter("pixiu_crc_mismatch_drops_total", "Cumulative CRC32 mismatch drops", p.CrcMismatchDropsTotal);
        Counter("pixiu_rate_limited_drops_total", "Cumulative rate-limited inbound packet drops", p.RateLimitedDropsTotal);
        Counter("pixiu_replay_drops_total", "Cumulative anti-replay sliding window drops", p.ReplayDropsTotal);
        Counter("pixiu_session_resumes_total", "Cumulative successful grace-period session resumes", p.SessionResumesTotal);
        Counter("pixiu_outbound_backpressure_drops_total", "Cumulative outbound backpressure drops", p.OutboundBackpressureDropsTotal);
        Counter("pixiu_outbound_mtu_splits_total", "Cumulative MTU/MaxBatchBytes forced splits", p.OutboundMtuSplitsTotal);
        Counter("pixiu_outbound_priority_shed_low_total", "Cumulative Low-priority backpressure shed frames", p.OutboundPriorityShedLowTotal);
        Counter("pixiu_outbound_priority_shed_normal_total", "Cumulative Normal-priority backpressure shed frames", p.OutboundPriorityShedNormalTotal);
        Counter("pixiu_outbound_dual_channel_offloaded_total", "Cumulative frames offloaded to unreliable UDP side-channel", p.OutboundDualChannelOffloadedTotal);
        Counter("pixiu_gateway_login_queue_admitted_total", "Cumulative players smoothly admitted from login queue", p.LoginQueueAdmittedTotal);
        Counter("pixiu_gateway_login_queue_rejected_total", "Cumulative login attempts rejected due to full queue", p.LoginQueueRejectedTotal);

        return sb.ToString();
    }

    /// <summary>
    /// 停止后台采样循环并释放 <see cref="Meter"/> 及取消令牌资源。
    /// </summary>
    /// <returns>表示释放完成的异步任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts.Cancel(); } catch { }
        if (_sampleTask is not null) { try { await _sampleTask.ConfigureAwait(false); } catch { } }
        _meter.Dispose();
        _cts.Dispose();
    }
}
