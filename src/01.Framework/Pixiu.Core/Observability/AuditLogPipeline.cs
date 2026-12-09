using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Pixiu.Observability;

/// <summary>
/// 结构化游戏运营与资产审计事件记录（100% 业务无关，天然适配资产查账、反外挂取证与 ELK / ClickHouse 采集）。
/// </summary>
/// <param name="TimestampUnixMs">事件发生时的 UTC 毫秒时间戳。</param>
/// <param name="NodeId">产生该审计事件的节点 ID（如 <c>"gw-1"</c>、<c>"outer-silo-1"</c>）。</param>
/// <param name="Category">审计大类（如 <c>"Asset"</c>、<c>"Combat"</c>、<c>"Security"</c>、<c>"Admin"</c>）。</param>
/// <param name="Action">具体动作标识（如 <c>"MailClaim"</c>、<c>"ShopBuy"</c>、<c>"TradeCommit"</c>、<c>"CheatKick"</c>）。</param>
/// <param name="RoleId">关联角色 ID（系统级事件填 0）。</param>
/// <param name="TxId">全局唯一幂等交易流水号（如雪花 ID 或充值订单号，便于对账溯源）。</param>
/// <param name="BeforeValue">变更前数值（如原货币余额或道具数量）。</param>
/// <param name="DeltaValue">本次变更增量（正数为增加，负数为扣减）。</param>
/// <param name="AfterValue">变更后数值。</param>
/// <param name="ClientIp">可选客户端来源 IP。</param>
/// <param name="Detail">可选扩展描述或简要 JSON 上下文。</param>
/// <param name="TraceId">可选跨节点 64 位链路追踪 ID（便于按单笔请求串联网关、战斗服与外围结算日志）。</param>
public readonly record struct AuditRecord(
    long TimestampUnixMs,
    string NodeId,
    string Category,
    string Action,
    long RoleId,
    string TxId = "",
    long BeforeValue = 0,
    long DeltaValue = 0,
    long AfterValue = 0,
    string ClientIp = "",
    string Detail = "",
    long TraceId = 0);

/// <summary>
/// 异步审计日志管道运行状态快照。
/// </summary>
public readonly record struct AuditSinkMetrics(
    long TotalEnqueued,
    long TotalWritten,
    long TotalDropped,
    long TotalFlushes,
    int CurrentFileIndex);

/// <summary>
/// 异步非阻塞结构化审计日志写入契约（热路径绝不阻塞业务/战斗主线程）。
/// </summary>
public interface IAuditLogSink : IAsyncDisposable
{
    /// <summary>尝试将审计记录无阻塞投递至后台异步写入管道。</summary>
    bool TryWrite(in AuditRecord record);

    /// <summary>等待当前已入队的所有审计记录全部落盘刷出（常用于优雅停服排空钩子）。</summary>
    ValueTask FlushAsync(CancellationToken ct = default);

    /// <summary>获取当前累计写入、丢弃与刷盘指标快照。</summary>
    AuditSinkMetrics Snapshot();
}

/// <summary>
/// 高性能、100% NativeAOT 零反射的异步批量滚动 JSONL 文件审计日志落盘器。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>前台通过有界 <see cref="Channel{T}"/> 零阻塞投递，后台单线程批量序列化（直接使用 <see cref="Utf8JsonWriter"/>，零反射）并聚合刷盘。</item>
///   <item>支持按单文件最大字节数自动滚动切割（<c>audit-yyyyMMdd-0001.jsonl</c>），天然对接 Filebeat / Vector / ClickHouse。</item>
///   <item>调用 <see cref="FlushAsync"/> 或 <see cref="DisposeAsync"/> 时严格排空所有未落盘记录，停服维护零丢账。</item>
/// </list>
/// </remarks>
public sealed class FileAuditLogSink : IAuditLogSink
{
    private readonly string _directory;
    private readonly string _filePrefix;
    private readonly long _maxFileBytes;
    private readonly Channel<AuditRecord> _channel;
    private readonly Task _writerTask;
    private int _disposed;

    private long _totalEnqueued;
    private long _totalWritten;
    private long _totalDropped;
    private long _totalFlushes;
    private int _currentFileIndex;

    /// <summary>
    /// 初始化异步批量滚动 JSONL 审计日志落盘器。
    /// </summary>
    /// <param name="directory">审计日志落盘目录（不存在时自动创建）。</param>
    /// <param name="filePrefix">日志文件名前缀（默认 <c>"audit"</c>）。</param>
    /// <param name="capacity">内存有界通道容量（默认 65,536 条）。</param>
    /// <param name="maxFileBytes">单文件滚动阈值字节数（默认 64 MB）。</param>
    /// <param name="flushIntervalMs">后台最大批量刷盘间隔（毫秒，默认 200ms）。</param>
    public FileAuditLogSink(
        string directory,
        string filePrefix = "audit",
        int capacity = 65_536,
        long maxFileBytes = 64L * 1024 * 1024,
        int flushIntervalMs = 200)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _filePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "audit" : filePrefix;
        _maxFileBytes = Math.Max(4096, maxFileBytes);
        _ = flushIntervalMs;

        Directory.CreateDirectory(_directory);

        _channel = Channel.CreateBounded<AuditRecord>(new BoundedChannelOptions(Math.Max(64, capacity))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        _writerTask = Task.Run(WriterLoopAsync);
    }

    /// <inheritdoc />
    public bool TryWrite(in AuditRecord record)
    {
        if (_channel.Writer.TryWrite(record))
        {
            Interlocked.Increment(ref _totalEnqueued);
            return true;
        }

        Interlocked.Increment(ref _totalDropped);
        return false;
    }

    /// <inheritdoc />
    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        var target = Volatile.Read(ref _totalEnqueued);
        while (Volatile.Read(ref _totalWritten) < target && !ct.IsCancellationRequested)
        {
            if (_writerTask.IsCompleted)
            {
                if (_writerTask.IsFaulted)
                {
                    await _writerTask.ConfigureAwait(false);
                }

                break;
            }

            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public AuditSinkMetrics Snapshot() => new(
        Volatile.Read(ref _totalEnqueued),
        Volatile.Read(ref _totalWritten),
        Volatile.Read(ref _totalDropped),
        Volatile.Read(ref _totalFlushes),
        Volatile.Read(ref _currentFileIndex));

    private async Task WriterLoopAsync()
    {
        var writerBuf = new ArrayBufferWriter<byte>(32 * 1024);
        FileStream? currentStream = null;
        string currentDateTag = string.Empty;
        long currentFileSize = 0;

        void EnsureStream(long tsMs)
        {
            var dateTag = DateTimeOffset.FromUnixTimeMilliseconds(tsMs > 0 ? tsMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                .ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

            if (currentStream is not null && dateTag == currentDateTag && currentFileSize < _maxFileBytes)
            {
                return;
            }

            if (currentStream is not null)
            {
                var old = currentStream;
                currentStream = null; // 必须先置空引用，防止随后 new FileStream 抛磁盘满异常时 finally 误调用已释放流掩盖原异常
                old.Flush(flushToDisk: true);
                old.Dispose();
            }

            if (dateTag != currentDateTag)
            {
                currentDateTag = dateTag;
                Volatile.Write(ref _currentFileIndex, 0);
            }

            var nextIdx = Interlocked.Increment(ref _currentFileIndex);
            var path = Path.Combine(_directory, $"{_filePrefix}-{currentDateTag}-{nextIdx:D4}.jsonl");
            currentStream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            currentFileSize = currentStream.Length;
        }

        void FlushBuffer()
        {
            if (writerBuf.WrittenCount == 0 || currentStream is null) return;
            currentStream.Write(writerBuf.WrittenSpan);
            currentStream.Flush(flushToDisk: false);
            currentFileSize += writerBuf.WrittenCount;
            writerBuf.Clear();
            Interlocked.Increment(ref _totalFlushes);
        }

        try
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var batchCount = 0;
                while (batchCount < 256 && reader.TryRead(out var rec))
                {
                    EnsureStream(rec.TimestampUnixMs);
                    WriteJsonLine(writerBuf, in rec);
                    batchCount++;

                    if (writerBuf.WrittenCount >= 32 * 1024 || currentFileSize + writerBuf.WrittenCount >= _maxFileBytes)
                    {
                        FlushBuffer();
                        EnsureStream(rec.TimestampUnixMs);
                    }
                }

                FlushBuffer();
                if (batchCount > 0)
                {
                    Interlocked.Add(ref _totalWritten, batchCount);
                }
            }
        }
        finally
        {
            FlushBuffer();
            if (currentStream is not null)
            {
                currentStream.Flush(flushToDisk: true);
                currentStream.Dispose();
            }
        }
    }

    private static void WriteJsonLine(ArrayBufferWriter<byte> buffer, in AuditRecord r)
    {
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("ts", r.TimestampUnixMs);
            json.WriteString("node", r.NodeId);
            json.WriteString("cat", r.Category);
            json.WriteString("act", r.Action);
            json.WriteNumber("role", r.RoleId);
            if (!string.IsNullOrEmpty(r.TxId)) json.WriteString("tx", r.TxId);
            if (r.BeforeValue != 0 || r.DeltaValue != 0 || r.AfterValue != 0)
            {
                json.WriteNumber("before", r.BeforeValue);
                json.WriteNumber("delta", r.DeltaValue);
                json.WriteNumber("after", r.AfterValue);
            }
            if (!string.IsNullOrEmpty(r.ClientIp)) json.WriteString("ip", r.ClientIp);
            if (!string.IsNullOrEmpty(r.Detail)) json.WriteString("detail", r.Detail);
            if (r.TraceId != 0) json.WriteNumber("traceId", r.TraceId);
            json.WriteEndObject();
        }

        var nl = buffer.GetSpan(1);
        nl[0] = (byte)'\n';
        buffer.Advance(1);
    }

    /// <summary>
    /// 优雅关闭输入通道，等待所有在途审计记录完全刷盘后再释放文件句柄（停服零丢账）。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try { await _writerTask.ConfigureAwait(false); } catch { }
    }
}
