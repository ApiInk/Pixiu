using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Pixiu.Observability;

/// <summary>
/// Pixiu 标准 .NET 可观测性中枢（暴露零第三方依赖的 <see cref="System.Diagnostics.ActivitySource"/> 与 <see cref="System.Diagnostics.Metrics.Meter"/> 名称常量，原生对接 <c>dotnet-counters</c>、<c>dotnet-trace</c> 与 OpenTelemetry）。
/// </summary>
public static class PixiuTelemetry
{
    /// <summary>框架分布式追踪源名称（<c>"Pixiu"</c>）。</summary>
    public const string ActivitySourceName = "Pixiu";

    /// <summary>框架网络与节点运行时指标仪表名称（<c>"Pixiu.Network"</c>）。</summary>
    public const string NetworkMeterName = "Pixiu.Network";

    /// <summary>遥测架构版本号。</summary>
    public const string Version = "1.3.2";

    /// <summary>全局共享 <see cref="System.Diagnostics.ActivitySource"/>（无监听器挂载时 <c>HasListeners()</c> 为 <see langword="false"/>，热路径严格 0 字节分配）。</summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, Version);
}

/// <summary>
/// 轻量级跨节点 64 位分布式链路追踪上下文（零堆分配、不依赖重型 OpenTelemetry SDK，当宿主挂载 <see cref="ActivityListener"/> 时自动桥接生成 W3C <see cref="Activity"/> Span）。
/// </summary>
public static class PixiuTraceContext
{
    private static readonly AsyncLocal<long> CurrentId = new();
    private static long _sequence = Random.Shared.NextInt64(1, 0xFFFF);

    /// <summary>获取当前异步执行流绑定的 64 位链路追踪 ID（未设置时为 0）。</summary>
    public static long CurrentTraceId => CurrentId.Value;

    /// <summary>
    /// 生成全局高熵单调 64 位追踪 ID（高 42 位为毫秒级相对时间戳，低 22 位为无锁原子序号，严格正数且永不为 0）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long NextTraceId()
    {
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() & 0x3FF_FFFF_FFFFL;
        var seq = Interlocked.Increment(ref _sequence) & 0x3F_FFFFL;
        var id = (ms << 22) | seq;
        return id == 0 ? 1L : id;
    }

    /// <summary>
    /// 若当前上下文尚无追踪 ID 则自动生成新 ID，否则复用现有 ID。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long EnsureTraceId()
    {
        var existing = CurrentId.Value;
        return existing != 0 ? existing : NextTraceId();
    }

    /// <summary>
    /// 开启一个异步链路追踪作用域（离开 <c>using</c> 块时自动还原外层追踪 ID；若 <see cref="PixiuTelemetry.ActivitySource"/> 存在监听器则自动同步创建并结束 <see cref="Activity"/>）。
    /// </summary>
    /// <remarks>
    /// 当未挂载任何 <see cref="ActivityListener"/> 时跳过 <see cref="Activity"/> 与标签分配；若传入的 <paramref name="traceId"/> 与当前上下文相同则连 <see cref="AsyncLocal{T}"/> 写时拷贝也一并跳过（0 字节分配）。
    /// </remarks>
    public static TraceScope BeginScope(long traceId, string? operationName = null, ActivityKind kind = ActivityKind.Server)
    {
        var prev = CurrentId.Value;
        var changed = prev != traceId;
        if (changed)
        {
            CurrentId.Value = traceId;
        }

        Activity? activity = null;
        if (PixiuTelemetry.ActivitySource.HasListeners())
        {
            activity = PixiuTelemetry.ActivitySource.StartActivity(operationName ?? "Pixiu.TraceScope", kind);
            activity?.SetTag("pixiu.trace_id", traceId);
        }
        return new TraceScope(prev, changed, activity);
    }

    /// <summary>值类型链路作用域句柄（重入同一 <c>traceId</c> 且无监听器时严格 0 字节分配）。</summary>
    public readonly struct TraceScope : IDisposable
    {
        private readonly long _previous;
        private readonly bool _changed;
        private readonly Activity? _activity;

        internal TraceScope(long previous, bool changed, Activity? activity)
        {
            _previous = previous;
            _changed = changed;
            _activity = activity;
        }

        /// <summary>获取本次作用域关联的 <see cref="System.Diagnostics.Activity"/>（未挂载监听器时为 <see langword="null"/>）。</summary>
        public Activity? Activity => _activity;

        /// <inheritdoc />
        public void Dispose()
        {
            _activity?.Dispose();
            if (_changed)
            {
                CurrentId.Value = _previous;
            }
        }
    }
}

/// <summary>
/// 慢协议 / 慢帧诊断记录结构体（仅在耗时超过阈值时构造并上报）。
/// </summary>
/// <param name="Category">分类标签（如 <c>"GatewayPacket"</c>、<c>"BattleTick"</c>、<c>"OuterGrain"</c>）。</param>
/// <param name="TargetId">目标编号（协议号 <c>ProtoId</c> 或场景 ID <c>SceneId</c>）。</param>
/// <param name="ActorId">关联角色 ID 或节点 ID 数值（无则 0）。</param>
/// <param name="TraceId">关联的 64 位跨节点链路追踪 ID。</param>
/// <param name="ElapsedMs">实际执行耗时（毫秒）。</param>
/// <param name="ThresholdMs">触发本次告警的阈值（毫秒）。</param>
public readonly record struct SlowCallRecord(
    string Category,
    long TargetId,
    long ActorId,
    long TraceId,
    double ElapsedMs,
    double ThresholdMs);

/// <summary>
/// 零热路径开销的慢包 / 慢帧诊断监视器：正常快调用零堆分配，仅超过阈值时累加统计并触发点名告警回调。
/// </summary>
public sealed class SlowCallMonitor
{
    private readonly Action<SlowCallRecord>? _onSlowCall;
    private long _totalSlowCalls;
    private long _maxElapsedMicros;

    /// <summary>慢调用判定阈值（毫秒，小于等于 0 表示禁用告警）。</summary>
    public double ThresholdMs { get; set; }

    /// <summary>累计触发慢调用告警的总次数。</summary>
    public long TotalSlowCalls => Volatile.Read(ref _totalSlowCalls);

    /// <summary>历史观测到的最长单次耗时（毫秒）。</summary>
    public double MaxElapsedMs => Volatile.Read(ref _maxElapsedMicros) / 1000.0;

    /// <summary>初始化慢调用诊断监视器。</summary>
    public SlowCallMonitor(double thresholdMs = 50.0, Action<SlowCallRecord>? onSlowCall = null)
    {
        ThresholdMs = thresholdMs;
        _onSlowCall = onSlowCall;
    }

    /// <summary>
    /// 根据起始时间戳 <see cref="Stopwatch.GetTimestamp"/> 记录本次执行耗时，若达到或超过 <see cref="ThresholdMs"/> 则触发慢调用告警。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Observe(long startTimestamp, string category, long targetId, long actorId = 0, long traceId = 0)
    {
        var threshold = ThresholdMs;
        if (threshold <= 0) return false;

        var elapsedMs = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        return ObserveMs(elapsedMs, category, targetId, actorId, traceId);
    }

    /// <summary>直接以毫秒值记录并检查是否触发慢调用告警。</summary>
    public bool ObserveMs(double elapsedMs, string category, long targetId, long actorId = 0, long traceId = 0)
    {
        var micros = (long)(elapsedMs * 1000.0);
        long prevMax;
        while (micros > (prevMax = Volatile.Read(ref _maxElapsedMicros)))
        {
            if (Interlocked.CompareExchange(ref _maxElapsedMicros, micros, prevMax) == prevMax) break;
        }

        var threshold = ThresholdMs;
        if (threshold <= 0 || elapsedMs < threshold)
        {
            return false;
        }

        Interlocked.Increment(ref _totalSlowCalls);
        var resolvedTraceId = traceId != 0 ? traceId : PixiuTraceContext.CurrentTraceId;
        if (Activity.Current is { } currentActivity)
        {
            var tags = new ActivityTagsCollection
            {
                { "pixiu.category", category },
                { "pixiu.target_id", targetId },
                { "pixiu.actor_id", actorId },
                { "pixiu.elapsed_ms", elapsedMs },
            };
            currentActivity.AddEvent(new ActivityEvent("pixiu.slow_call", tags: tags));
        }

        _onSlowCall?.Invoke(new SlowCallRecord(
            category,
            targetId,
            actorId,
            resolvedTraceId,
            elapsedMs,
            threshold));
        return true;
    }
}

/// <summary>
/// 轻量熔断器状态机枚举。
/// </summary>
public enum CircuitBreakerState : byte
{
    /// <summary>闭合正常态：所有请求放行，持续统计连续失败次数。</summary>
    Closed = 0,

    /// <summary>熔断开路态：下游疑似假死/雪崩，冷却期内直接快速失败拒绝请求。</summary>
    Open = 1,

    /// <summary>半开探测态：冷却期已过，放行有限探测请求验证下游是否恢复。</summary>
    HalfOpen = 2,
}

/// <summary>
/// 线程安全、零堆分配的轻量级服务熔断器（用于保护网关到战斗服/外围集群或外部依赖调用，防止单点假死引发雪崩）。
/// </summary>
public sealed class CircuitBreaker
{
    private readonly object _lock = new();
    private readonly int _failureThreshold;
    private readonly long _openDurationTicks;
    private readonly int _halfOpenMaxProbes;
    private readonly Func<long> _timestampProvider;

    private CircuitBreakerState _state = CircuitBreakerState.Closed;
    private int _consecutiveFailures;
    private int _halfOpenProbesInFlight;
    private long _openedUntilTimestamp;
    private long _openTripCount;
    private long _rejectedCount;

    /// <summary>当前熔断器状态（读取时自动检查开路冷却期是否已到期）。</summary>
    public CircuitBreakerState State
    {
        get
        {
            lock (_lock)
            {
                if (_state == CircuitBreakerState.Open && _timestampProvider() >= _openedUntilTimestamp)
                {
                    return CircuitBreakerState.HalfOpen;
                }
                return _state;
            }
        }
    }

    /// <summary>当前连续失败次数。</summary>
    public int ConsecutiveFailures
    {
        get { lock (_lock) return _consecutiveFailures; }
    }

    /// <summary>累计触发开路熔断的总次数。</summary>
    public long OpenTripCount => Volatile.Read(ref _openTripCount);

    /// <summary>因处于开路熔断状态被快速拒绝的累计请求数。</summary>
    public long RejectedCount => Volatile.Read(ref _rejectedCount);

    /// <summary>
    /// 初始化轻量熔断器。
    /// </summary>
    /// <param name="failureThreshold">连续失败多少次后触发开路熔断（默认 5 次）。</param>
    /// <param name="openDuration">开路熔断冷却时长（默认 10 秒）。</param>
    /// <param name="halfOpenMaxProbes">半开探测期允许放行的最大并发探测请求数（默认 1）。</param>
    /// <param name="timestampProvider">可选单调时钟提供器（默认 <see cref="Stopwatch.GetTimestamp"/>，便于单元测试精确推进时间）。</param>
    public CircuitBreaker(
        int failureThreshold = 5,
        TimeSpan? openDuration = null,
        int halfOpenMaxProbes = 1,
        Func<long>? timestampProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(failureThreshold);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(halfOpenMaxProbes);

        _failureThreshold = failureThreshold;
        var duration = openDuration ?? TimeSpan.FromSeconds(10);
        _openDurationTicks = Math.Max(1L, (long)(duration.TotalSeconds * Stopwatch.Frequency));
        _halfOpenMaxProbes = halfOpenMaxProbes;
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
    }

    /// <summary>
    /// 询问熔断器当前是否允许放行一次下游调用；若处于开路冷却期则立即返回 <see langword="false"/> 实现快速失败。
    /// </summary>
    public bool AllowRequest()
    {
        lock (_lock)
        {
            if (_state == CircuitBreakerState.Closed)
            {
                return true;
            }

            if (_state == CircuitBreakerState.Open)
            {
                if (_timestampProvider() < _openedUntilTimestamp)
                {
                    Interlocked.Increment(ref _rejectedCount);
                    return false;
                }

                // 冷却期已过，转入半开探测态并放行首笔探针
                _state = CircuitBreakerState.HalfOpen;
                _halfOpenProbesInFlight = 1;
                return true;
            }

            // HalfOpen 态限制并发探测数量，避免恢复瞬间洪峰再次打死下游
            if (_halfOpenProbesInFlight < _halfOpenMaxProbes)
            {
                _halfOpenProbesInFlight++;
                return true;
            }

            Interlocked.Increment(ref _rejectedCount);
            return false;
        }
    }

    /// <summary>记录一次下游调用成功（半开探测成功立即闭合恢复；闭合态清零连续失败计数）。</summary>
    public void RecordSuccess()
    {
        lock (_lock)
        {
            _consecutiveFailures = 0;
            _halfOpenProbesInFlight = 0;
            _state = CircuitBreakerState.Closed;
        }
    }

    /// <summary>记录一次下游调用失败（达到阈值或半开探测失败时立即切入开路熔断态）。</summary>
    public void RecordFailure()
    {
        lock (_lock)
        {
            _consecutiveFailures++;
            if (_state == CircuitBreakerState.HalfOpen || _consecutiveFailures >= _failureThreshold)
            {
                _state = CircuitBreakerState.Open;
                _halfOpenProbesInFlight = 0;
                _openedUntilTimestamp = _timestampProvider() + _openDurationTicks;
                Interlocked.Increment(ref _openTripCount);
            }
        }
    }

    /// <summary>人工强制复位熔断器回到闭合正常态。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _state = CircuitBreakerState.Closed;
            _consecutiveFailures = 0;
            _halfOpenProbesInFlight = 0;
            _openedUntilTimestamp = 0;
        }
    }
}
