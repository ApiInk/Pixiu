using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Id;

/// <summary>
/// 雪花 ID（Snowflake）生成器配置选项，支持标准 64 位与前端 JS 53 位安全整数两种位宽布局。
/// </summary>
public sealed class SnowflakeOptions
{
    /// <summary>
    /// 默认自定义纪元起点（UTC 2025-01-01 00:00:00.000 的 Unix 毫秒时间戳）。
    /// </summary>
    public const long DefaultEpochMs = 1735689600000L;

    /// <summary>
    /// 当前节点全局唯一机器/工作进程标识（必须在 <c>[0, (1 &lt;&lt; WorkerIdBits) - 1]</c> 范围内）。
    /// </summary>
    public int WorkerId { get; init; }

    /// <summary>
    /// 自定义时间纪元起点（Unix 毫秒时间戳），默认为 2025-01-01 UTC。
    /// </summary>
    public long EpochMs { get; init; } = DefaultEpochMs;

    /// <summary>
    /// 时间戳差值占用位宽（标准 64 位为 41 位 ≈ 69.7 年；JS 53 位安全模式为 40 位 ≈ 34.8 年）。
    /// </summary>
    public int TimestampBits { get; init; } = 41;

    /// <summary>
    /// 节点 WorkerId 占用位宽（标准模式 10 位支持 1024 节点；JS 53 位安全模式 6 位支持 64 节点）。
    /// </summary>
    public int WorkerIdBits { get; init; } = 10;

    /// <summary>
    /// 同毫秒内自增序列占用位宽（标准模式 12 位 = 4096/ms；JS 53 位安全模式 7 位 = 128/ms）。
    /// </summary>
    public int SequenceBits { get; init; } = 12;

    /// <summary>
    /// 允许平滑容忍的最大时钟回拨幅度（毫秒，默认 5000ms）。
    /// 低于该阈值时通过逻辑单调时钟平滑过渡，绝不生成重复 ID；超过该阈值则立即抛异常熔断。
    /// </summary>
    public long MaxClockBackwardMs { get; init; } = 5_000;

    /// <summary>
    /// 突发流量导致单毫秒序列耗尽时，允许向未来借用的最大逻辑毫秒窗口（毫秒，默认 1000ms）。
    /// 允许逻辑借位可使突发 QPS 轻松突破千万级而不阻塞调用线程；设为 0 则退回自旋等待下一真实毫秒。
    /// </summary>
    public long MaxLogicalBorrowMs { get; init; } = 1_000;

    /// <summary>
    /// 创建标准 64 位有符号正整数布局配置（41 位时间戳 + 10 位节点号 + 12 位序列号 = 63 位，单节点峰值 409.6 万/s）。
    /// </summary>
    /// <param name="workerId">节点编号（0..1023）。</param>
    /// <param name="epochMs">自定义时间纪元（毫秒）。</param>
    public static SnowflakeOptions CreateStandard64(int workerId, long epochMs = DefaultEpochMs) => new()
    {
        WorkerId = workerId,
        EpochMs = epochMs,
        TimestampBits = 41,
        WorkerIdBits = 10,
        SequenceBits = 12,
    };

    /// <summary>
    /// 创建兼容 JavaScript / TypeScript <c>Number.MAX_SAFE_INTEGER</c>（2^53 - 1）的 53 位安全布局配置，
    /// 适用于 H5、微信/抖音小游戏等经由 WebSocket/JSON 通信且不希望前端引入 BigInt 转换的场景。
    /// </summary>
    /// <remarks>
    /// 位宽布局：40 位时间戳（可用约 34.8 年）+ 6 位节点号（0..63）+ 7 位序列号（128/ms = 12.8 万/s/节点），总计严格 53 位。
    /// </remarks>
    /// <param name="workerId">节点编号（0..63）。</param>
    /// <param name="epochMs">自定义时间纪元（毫秒）。</param>
    public static SnowflakeOptions CreateJsSafe53(int workerId, long epochMs = DefaultEpochMs) => new()
    {
        WorkerId = workerId,
        EpochMs = epochMs,
        TimestampBits = 40,
        WorkerIdBits = 6,
        SequenceBits = 7,
    };
}

/// <summary>
/// 雪花 ID 反解析后的组成字段快照。
/// </summary>
/// <param name="TimestampUnixMs">生成该 ID 时对应的 Unix 毫秒时间戳。</param>
/// <param name="WorkerId">生成该 ID 的节点编号。</param>
/// <param name="Sequence">同毫秒内的递增序列号。</param>
public readonly record struct SnowflakeIdParts(long TimestampUnixMs, int WorkerId, int Sequence);

/// <summary>
/// 无锁 CAS 高性能分布式雪花 ID 生成器（零锁、零 GC、100% NativeAOT）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>将逻辑毫秒差值与序列号打包在单个 64 位原子状态变量中，通过 <see cref="Interlocked.CompareExchange(ref long, long, long)"/> 实现完全无锁并发。</item>
///   <item>内置时钟回拨保护：NTP 小幅回拨自动沿逻辑单调时钟平滑递进，大幅异常回拨立即抛出异常熔断，杜绝 ID 碰撞。</item>
///   <item>同时支持 64 位标准模式（角色/道具/订单 ID）与 53 位 JS 安全整数模式（小游戏/WebSocket 前端直通）。</item>
/// </list>
/// </remarks>
public sealed class SnowflakeIdGenerator
{
    private readonly long _epochMs;
    private readonly int _workerId;
    private readonly int _workerIdBits;
    private readonly int _sequenceBits;
    private readonly int _timestampShift;
    private readonly long _maxTimestamp;
    private readonly long _sequenceMask;
    private readonly long _workerMask;
    private readonly long _shiftedWorkerId;
    private readonly long _maxClockBackwardMs;
    private readonly long _maxLogicalBorrowMs;
    private readonly Func<long> _clockMsProvider;

    // 打包的逻辑时钟状态：(logicalTimestampDelta << _sequenceBits) | sequence
    private long _state;

    /// <summary>当前生成器绑定的节点编号。</summary>
    public int WorkerId => _workerId;

    /// <summary>当前配置总有效位宽（标准 64 位模式为 63，JS 安全模式为 53）。</summary>
    public int TotalBits { get; }

    /// <summary>
    /// 使用指定配置与可选自定义时钟源初始化雪花 ID 生成器。
    /// </summary>
    /// <param name="options">雪花位宽与时钟保护配置。</param>
    /// <param name="clockMsProvider">可选的 Unix 毫秒时钟源（默认使用 <see cref="DateTimeOffset.UtcNow"/>；单测中可注入可控时钟模拟回拨）。</param>
    public SnowflakeIdGenerator(SnowflakeOptions options, Func<long>? clockMsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var totalBits = options.TimestampBits + options.WorkerIdBits + options.SequenceBits;
        if (options.TimestampBits < 20 || options.WorkerIdBits < 1 || options.SequenceBits < 1 || totalBits > 63)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                $"Invalid bit allocation: Timestamp({options.TimestampBits}) + Worker({options.WorkerIdBits}) + Sequence({options.SequenceBits}) = {totalBits} must be <= 63.");
        }

        var maxWorkerId = (1 << options.WorkerIdBits) - 1;
        if (options.WorkerId < 0 || options.WorkerId > maxWorkerId)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                $"WorkerId {options.WorkerId} out of range [0, {maxWorkerId}].");
        }

        _epochMs = options.EpochMs;
        _workerId = options.WorkerId;
        _workerIdBits = options.WorkerIdBits;
        _sequenceBits = options.SequenceBits;
        _timestampShift = options.WorkerIdBits + options.SequenceBits;
        _maxTimestamp = (1L << options.TimestampBits) - 1L;
        _sequenceMask = (1L << options.SequenceBits) - 1L;
        _workerMask = (1L << options.WorkerIdBits) - 1L;
        _shiftedWorkerId = (long)options.WorkerId << options.SequenceBits;
        _maxClockBackwardMs = Math.Max(0, options.MaxClockBackwardMs);
        _maxLogicalBorrowMs = Math.Max(0, options.MaxLogicalBorrowMs);
        _clockMsProvider = clockMsProvider ?? DefaultClockMs;
        TotalBits = totalBits;
        _state = -1L;
    }

    /// <summary>
    /// 快捷构造标准 64 位雪花 ID 生成器（支持 1024 节点，单节点 409.6 万/s）。
    /// </summary>
    public SnowflakeIdGenerator(int workerId, long epochMs = SnowflakeOptions.DefaultEpochMs)
        : this(SnowflakeOptions.CreateStandard64(workerId, epochMs))
    {
    }

    /// <summary>
    /// 线程安全、无锁生成下一个全局唯一且单调递增的雪花 ID。
    /// </summary>
    /// <returns>严格正数且趋势递增的唯一 ID。</returns>
    /// <exception cref="InvalidOperationException">当系统时钟发生超过容忍阈值的严重回拨或时间戳位宽溢出时抛出。</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long NextId()
    {
        var spin = new SpinWait();

        while (true)
        {
            var current = Volatile.Read(ref _state);
            var nowDelta = _clockMsProvider() - _epochMs;
            if (nowDelta < 0)
            {
                throw new InvalidOperationException($"System clock ({nowDelta + _epochMs}ms) is earlier than configured epoch ({_epochMs}ms).");
            }

            long nextTs;
            long nextSeq;

            if (current < 0)
            {
                nextTs = nowDelta;
                nextSeq = 0;
            }
            else
            {
                var lastTs = current >> _sequenceBits;
                var lastSeq = current & _sequenceMask;

                if (nowDelta > lastTs)
                {
                    nextTs = nowDelta;
                    nextSeq = 0;
                }
                else
                {
                    // 排除合法的逻辑借位后才是真实物理回拨幅度；任一配置阈值被突破都必须熔断。
                    var logicalDriftMs = Math.Max(0, lastTs - nowDelta);
                    var physicalDriftMs = Math.Max(0, logicalDriftMs - _maxLogicalBorrowMs);
                    if (physicalDriftMs > _maxClockBackwardMs)
                    {
                        throw new InvalidOperationException(
                            $"Clock moved backwards by {physicalDriftMs}ms (after logical borrow allowance), exceeding MaxClockBackwardMs ({_maxClockBackwardMs}ms).");
                    }

                    nextSeq = (lastSeq + 1) & _sequenceMask;
                    if (nextSeq == 0)
                    {
                        // 同毫秒序列耗尽：允许在借位预算内平滑推进逻辑毫秒，否则自旋等待真实时钟追上
                        if (logicalDriftMs >= _maxLogicalBorrowMs)
                        {
                            spin.SpinOnce();
                            continue;
                        }
                        nextTs = lastTs + 1;
                    }
                    else
                    {
                        nextTs = lastTs;
                    }
                }
            }

            if (nextTs > _maxTimestamp)
            {
                throw new InvalidOperationException($"Snowflake timestamp overflowed {TotalBits - _workerIdBits - _sequenceBits} bits.");
            }

            var nextState = (nextTs << _sequenceBits) | nextSeq;
            if (Interlocked.CompareExchange(ref _state, nextState, current) == current)
            {
                return (nextTs << _timestampShift) | _shiftedWorkerId | nextSeq;
            }

            spin.SpinOnce();
        }
    }

    /// <summary>
    /// 批量生成一批连续唯一 ID 并写入目标切片（零堆分配），适合批量建怪、批量发放道具实例等场景。
    /// </summary>
    /// <param name="destination">接收生成结果的目标切片。</param>
    public void NextIds(Span<long> destination)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = NextId();
        }
    }

    /// <summary>
    /// 将本生成器产生的雪花 ID 反解析为原始时间戳、节点编号与毫秒内序列号。
    /// </summary>
    /// <param name="id">待解析的雪花 ID。</param>
    /// <returns>反解析后的组成字段快照。</returns>
    public SnowflakeIdParts Parse(long id)
    {
        var tsDelta = id >> _timestampShift;
        var worker = (int)((id >> _sequenceBits) & _workerMask);
        var seq = (int)(id & _sequenceMask);
        return new SnowflakeIdParts(tsDelta + _epochMs, worker, seq);
    }

    private static long DefaultClockMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
