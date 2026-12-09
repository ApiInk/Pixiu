using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pixiu.Transport;

/// <summary>
/// 缓存行填充的原子计数器（占 128 字节，字段偏移 64 字节），用于在高并发多核写入下彻底避免跨核 MESI 缓存行伪共享（False Sharing）。
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct PaddedCounter
{
    [FieldOffset(64)]
    public long Value;
}

/// <summary>
/// 零分配、无锁的分桶延迟直方图（微秒精度），用于实时统计业务处理的 P50/P95/P99 与最大延迟。
/// </summary>
/// <remarks>
/// 内部使用 16 个指数递增分桶，覆盖从 &lt;50µs 到 &gt;1s 的延迟区间。
/// 记录路径完全无堆分配、无锁竞争，适合在热路径高频采样；快照采集时在栈上（<c>stackalloc</c>）完成重置与分位数估算。
/// </remarks>
public sealed class LockFreeLatencyHistogram
{
    // 分桶上界（微秒）：50µs、100µs、200µs、400µs、800µs、1.5ms、3ms、6ms、12ms、25ms、50ms、100ms、250ms、500ms、1s、+∞
    private static readonly double[] UpperBoundsUs =
    [
        50, 100, 200, 400, 800, 1_500, 3_000, 6_000,
        12_000, 25_000, 50_000, 100_000, 250_000, 500_000, 1_000_000, double.PositiveInfinity
    ];

    private readonly long[] _buckets = new long[UpperBoundsUs.Length];
    private long _count;
    private long _sumUs;
    private long _maxUs;

    /// <summary>
    /// 记录以 <see cref="Stopwatch"/> 计时周期（Ticks）表示的耗时样本。
    /// </summary>
    /// <param name="elapsedStopwatchTicks">由 <see cref="Stopwatch.GetTimestamp"/> 差值计算得到的计时周期数。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordTicks(long elapsedStopwatchTicks)
    {
        var us = (long)(elapsedStopwatchTicks * 1_000_000.0 / Stopwatch.Frequency);
        RecordMicroseconds(us);
    }

    /// <summary>
    /// 记录以微秒（µs）为单位的耗时样本；线程安全且零堆分配。
    /// </summary>
    /// <param name="us">耗时微秒数；小于 0 的值将被自动归零。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordMicroseconds(long us)
    {
        if (us < 0) us = 0;

        var idx = us switch
        {
            <= 50 => 0,
            <= 100 => 1,
            <= 200 => 2,
            <= 400 => 3,
            <= 800 => 4,
            <= 1_500 => 5,
            <= 3_000 => 6,
            <= 6_000 => 7,
            <= 12_000 => 8,
            <= 25_000 => 9,
            <= 50_000 => 10,
            <= 100_000 => 11,
            <= 250_000 => 12,
            <= 500_000 => 13,
            <= 1_000_000 => 14,
            _ => 15,
        };

        Interlocked.Increment(ref _buckets[idx]);
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _sumUs, us);

        // 无锁原子更新最大值（CAS 自旋）
        var curMax = Volatile.Read(ref _maxUs);
        while (us > curMax)
        {
            var prev = Interlocked.CompareExchange(ref _maxUs, us, curMax);
            if (prev == curMax) break;
            curMax = prev;
        }
    }

    /// <summary>
    /// 采集当前时间窗口的直方图快照并原子清零所有分桶（通常由可观测性采样器每秒调用一次）。
    /// </summary>
    /// <returns>包含当前采样周期内样本数、均值、P50/P95/P99 与最大耗时的 <see cref="LatencySnapshot"/>；若无样本则返回默认值。</returns>
    public LatencySnapshot CaptureAndReset()
    {
        Span<long> local = stackalloc long[UpperBoundsUs.Length];
        long total = 0;
        for (var i = 0; i < _buckets.Length; i++)
        {
            var v = Interlocked.Exchange(ref _buckets[i], 0);
            local[i] = v;
            total += v;
        }

        var count = Interlocked.Exchange(ref _count, 0);
        var sumUs = Interlocked.Exchange(ref _sumUs, 0);
        var maxUs = Interlocked.Exchange(ref _maxUs, 0);

        if (total == 0)
        {
            return default;
        }

        return new LatencySnapshot(
            SampleCount: count,
            AvgMs: (sumUs / (double)Math.Max(1, count)) / 1000.0,
            P50Ms: EstimatePercentileMs(local, total, 0.50, maxUs),
            P95Ms: EstimatePercentileMs(local, total, 0.95, maxUs),
            P99Ms: EstimatePercentileMs(local, total, 0.99, maxUs),
            MaxMs: maxUs / 1000.0);
    }

    private static double EstimatePercentileMs(ReadOnlySpan<long> buckets, long total, double quantile, long maxUs)
    {
        var target = (long)Math.Ceiling(total * quantile);
        long acc = 0;
        for (var i = 0; i < buckets.Length; i++)
        {
            acc += buckets[i];
            if (acc >= target)
            {
                var upper = UpperBoundsUs[i];
                if (double.IsPositiveInfinity(upper))
                {
                    return maxUs / 1000.0;
                }

                return Math.Min(upper, maxUs) / 1000.0;
            }
        }

        return maxUs / 1000.0;
    }
}

/// <summary>
/// 延迟直方图单个时间窗口的只读统计快照（单位：毫秒）。
/// </summary>
/// <param name="SampleCount">窗口内采集到的样本总数。</param>
/// <param name="AvgMs">平均耗时（毫秒）。</param>
/// <param name="P50Ms">估算的 50 分位（中位数）耗时（毫秒）。</param>
/// <param name="P95Ms">估算的 95 分位耗时（毫秒）。</param>
/// <param name="P99Ms">估算的 99 分位耗时（毫秒）。</param>
/// <param name="MaxMs">窗口内观测到的最大单次耗时（毫秒）。</param>
public readonly record struct LatencySnapshot(
    long SampleCount,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs);

/// <summary>
/// 按单一协议（TCP / UDP / KCP）隔离的缓存行填充原子计数器组。
/// </summary>
/// <remarks>
/// 内部每个计数器均独占 128 字节填充块，确保高并发下多线程同时更新连接数、包量与字节数时不产生缓存行争用。
/// </remarks>
public sealed class ProtocolCounters
{
    private PaddedCounter _activeConnections;
    private PaddedCounter _peakConnections;
    private PaddedCounter _totalAccepted;
    private PaddedCounter _totalClosed;
    private PaddedCounter _totalPacketsReceived;
    private PaddedCounter _totalPacketsSent;
    private PaddedCounter _totalBytesReceived;
    private PaddedCounter _totalBytesSent;

    /// <summary>
    /// 获取该协议当前的活跃连接数。
    /// </summary>
    public long ActiveConnections => Volatile.Read(ref _activeConnections.Value);

    /// <summary>
    /// 获取该协议的历史峰值活跃连接数。
    /// </summary>
    public long PeakConnections => Volatile.Read(ref _peakConnections.Value);

    /// <summary>
    /// 获取该协议累计接受的连接总数。
    /// </summary>
    public long TotalAccepted => Volatile.Read(ref _totalAccepted.Value);

    /// <summary>
    /// 获取该协议累计关闭的连接总数。
    /// </summary>
    public long TotalClosed => Volatile.Read(ref _totalClosed.Value);

    /// <summary>
    /// 获取该协议累计接收的数据包总数。
    /// </summary>
    public long TotalPacketsReceived => Volatile.Read(ref _totalPacketsReceived.Value);

    /// <summary>
    /// 获取该协议累计发送的数据包总数。
    /// </summary>
    public long TotalPacketsSent => Volatile.Read(ref _totalPacketsSent.Value);

    /// <summary>
    /// 获取该协议累计接收的字节总数。
    /// </summary>
    public long TotalBytesReceived => Volatile.Read(ref _totalBytesReceived.Value);

    /// <summary>
    /// 获取该协议累计发送的字节总数。
    /// </summary>
    public long TotalBytesSent => Volatile.Read(ref _totalBytesSent.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnAccepted()
    {
        var active = Interlocked.Increment(ref _activeConnections.Value);
        Interlocked.Increment(ref _totalAccepted.Value);

        var peak = Volatile.Read(ref _peakConnections.Value);
        while (active > peak)
        {
            var prev = Interlocked.CompareExchange(ref _peakConnections.Value, active, peak);
            if (prev == peak) break;
            peak = prev;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnClosed()
    {
        Interlocked.Decrement(ref _activeConnections.Value);
        Interlocked.Increment(ref _totalClosed.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnPacketReceived() => Interlocked.Increment(ref _totalPacketsReceived.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnPacketSent() => Interlocked.Increment(ref _totalPacketsSent.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddBytesReceived(long bytes) => Interlocked.Add(ref _totalBytesReceived.Value, bytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddBytesSent(long bytes) => Interlocked.Add(ref _totalBytesSent.Value, bytes);

    /// <summary>
    /// 生成当前协议计数器的只读快照。
    /// </summary>
    /// <param name="protocol">快照标注的传输协议枚举值。</param>
    /// <returns>不可变的 <see cref="ProtocolCountersSnapshot"/> 实例。</returns>
    public ProtocolCountersSnapshot Snapshot(TransportProtocol protocol) => new(
        protocol.ToString(),
        ActiveConnections,
        PeakConnections,
        TotalAccepted,
        TotalClosed,
        TotalPacketsReceived,
        TotalPacketsSent,
        TotalBytesReceived,
        TotalBytesSent);
}

/// <summary>
/// 单一传输协议（TCP / UDP / KCP）的监控计数只读快照。
/// </summary>
/// <param name="Protocol">协议名称（如 <c>"Tcp"</c>、<c>"Udp"</c>、<c>"Kcp"</c>）。</param>
/// <param name="ActiveConnections">当前活跃连接数。</param>
/// <param name="PeakConnections">历史峰值连接数。</param>
/// <param name="TotalAccepted">累计建立的连接总数。</param>
/// <param name="TotalClosed">累计关闭的连接总数。</param>
/// <param name="TotalPacketsReceived">累计接收的数据包数。</param>
/// <param name="TotalPacketsSent">累计发送的数据包数。</param>
/// <param name="TotalBytesReceived">累计接收字节数。</param>
/// <param name="TotalBytesSent">累计发送字节数。</param>
public readonly record struct ProtocolCountersSnapshot(
    string Protocol,
    long ActiveConnections,
    long PeakConnections,
    long TotalAccepted,
    long TotalClosed,
    long TotalPacketsReceived,
    long TotalPacketsSent,
    long TotalBytesReceived,
    long TotalBytesSent);
