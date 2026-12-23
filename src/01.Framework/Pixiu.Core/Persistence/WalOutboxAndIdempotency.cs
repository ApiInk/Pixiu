using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pixiu.Persistence;

/// <summary>
/// 预写日志（WAL）的落盘持久性级别矩阵枚举，用于显式声明进程崩溃安全与物理断电安全边界。
/// </summary>
public enum WalDurabilityMode : byte
{
    /// <summary>
    /// <b>进程崩溃安全（默认高吞吐模式）</b>：每次写入绕过 .NET 用户态流缓冲，通过 <see cref="RandomAccess.Write(SafeFileHandle, ReadOnlySpan{byte}, long)"/>
    /// 直接切入操作系统内核页缓存（<c>kill -9</c> / <c>Process.Kill</c> / 进程崩溃 0 字节丢失）；物理断电时可能丢失尚未由 OS 刷盘的最近数秒页缓存尾部。
    /// </summary>
    ProcessCrashSafe = 0,

    /// <summary>
    /// <b>组提交断电安全（推荐生产平衡模式）</b>：追加热路径无缓冲直写 OS 页缓存，由 <see cref="WalOutboxRelay"/> 在每批事件跨网投递前及提交检查点后统一执行单次物理 <c>fsync</c>，
    /// 将单盘 IOPS 吞吐放大数十至上百倍的同时确保任何已对外发出的结算批次均已落稳非易失介质。
    /// </summary>
    GroupCommit = 1,

    /// <summary>
    /// <b>逐条同步断电安全（最高持久性模式）</b>：每次 <see cref="IWalOutbox.Append"/> 与 <see cref="IWalOutbox.MarkCommitted"/> 后立即调用物理磁盘 <c>fsync</c> / <c>FlushFileBuffers</c>；
    /// 只要底层磁盘控制器遵守写屏障（Write Barrier），单机突然断电亦不丢失任何已返回记录。
    /// </summary>
    FsyncEveryWrite = 2,
}

/// <summary>
/// POSIX（Linux / macOS）父目录元数据 <c>fsync</c> 辅助器：在 WAL 原子重命名（<c>rename</c>）、新建分段或删除旧段后，
/// 同步刷新父目录的目录项（dentry）至物理存储，防止断电后新文件名或删除动作在 ext4/XFS 上回退。
/// </summary>
internal static class PosixDirectorySync
{
    private const int O_RDONLY = 0;

    [DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true)]
    private static extern int PosixOpen(IntPtr pathname, int flags);

    [DllImport("libc", EntryPoint = "fsync", ExactSpelling = true, SetLastError = true)]
    private static extern int PosixFsync(int fd);

    [DllImport("libc", EntryPoint = "close", ExactSpelling = true, SetLastError = true)]
    private static extern int PosixClose(int fd);

    public static bool TrySyncDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        // Windows NTFS 的 MoveFileEx / FlushFileBuffers 已由文件系统日志保证重命名元数据有序，且不支持以 POSIX open 打开目录 fd
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        var utf8Ptr = IntPtr.Zero;
        var fd = -1;
        try
        {
            var fullDir = Path.GetFullPath(directoryPath);
            utf8Ptr = Marshal.StringToCoTaskMemUTF8(fullDir);
            fd = PosixOpen(utf8Ptr, O_RDONLY);
            if (fd < 0)
            {
                return false;
            }

            return PosixFsync(fd) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fd >= 0)
            {
                try { _ = PosixClose(fd); } catch { }
            }
            if (utf8Ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(utf8Ptr);
            }
        }
    }
}

/// <summary>
/// 预写日志（WAL）发件箱中的结构化领域事件记录，采用固定字段设计以实现零分配二进制落盘。
/// </summary>
/// <param name="EventId">全局唯一事件 ID，同时作为幂等去重与提交确认（CommitCheckpoint）的主键。</param>
/// <param name="Kind">业务事件类型编码（例如击杀掉落、货币发放、交易结算等）。</param>
/// <param name="SceneId">事件所属场景 ID。</param>
/// <param name="TimestampMs">事件发生时的 UTC 毫秒时间戳。</param>
/// <param name="ActorKind">发起方实体类型编码。</param>
/// <param name="ActorId">发起方实体 ID。</param>
/// <param name="TargetKind">目标方实体类型编码。</param>
/// <param name="TargetId">目标方实体 ID。</param>
/// <param name="Param1">通用扩展长整型参数 1（例如道具模板 ID 或货币类型）。</param>
/// <param name="Param2">通用扩展长整型参数 2（例如数量或数值增量）。</param>
public readonly record struct WalOutboxRecord(
    long EventId,
    byte Kind,
    long SceneId,
    long TimestampMs,
    byte ActorKind,
    long ActorId,
    byte TargetKind,
    long TargetId,
    long Param1,
    long Param2);

/// <summary>
/// 有界内存级 L1 幂等去重热缓存，具备 O(1) 查重性能与固定内存环形淘汰机制。
/// </summary>
/// <remarks>
/// <para>
/// 通过固定长度环形数组与 <see cref="HashSet{T}"/> 组合实现内存上限受控的去重窗口，
/// 在正常连续运行期零 DB 开销地拦截因 RPC 超时重试或短期 WAL 重放引发的重复事件投递。
/// </para>
/// <para>
/// <b>两级精确一次契约（L1 内存热缓存 + L2 数据库事务唯一约束）</b>：本类仅为<b>非持久化的进程内有界热缓存</b>（容量满后按 FIFO 淘汰旧记录，且进程/Grain 重启后会清空）；
/// 绝对不可仅凭本内存账本承担资产入账的最终幂等责任。生产业务应配合 <c>AdoNetTransactionalInbox</c> 或在业务数据库同一本地事务中对 <c>EventId</c> 建立唯一约束
/// （如 PostgreSQL <c>ON CONFLICT (event_id) DO NOTHING</c> / SQLite <c>INSERT OR IGNORE</c>）作为 L2 精确一次最终兜底。
/// </para>
/// </remarks>
public sealed class IdempotencyLedger
{
    private readonly long[] _ring;
    private readonly HashSet<long> _seen;
    private readonly Lock _lock = new();
    private int _cursor;
    private int _count;

    /// <summary>
    /// 获取当前幂等账本中正在追踪的已处理事件数量。
    /// </summary>
    public int TrackedCount
    {
        get { lock (_lock) return _seen.Count; }
    }

    /// <summary>
    /// 获取当前幂等账本环形窗口的最大保留容量。
    /// </summary>
    public int Capacity => _ring.Length;

    /// <summary>
    /// 初始化指定容量的有界幂等账本。
    /// </summary>
    /// <param name="capacity">最大保留的事件 ID 数量（最小为 64），默认 65536；达到上限后按 FIFO 环形淘汰最早记录。</param>
    public IdempotencyLedger(int capacity = 65_536)
    {
        capacity = Math.Max(64, capacity);
        _ring = new long[capacity];
        _seen = new HashSet<long>(capacity);
    }

    /// <summary>
    /// 原子检查并标记指定 <paramref name="eventId"/> 为已处理。
    /// </summary>
    public bool TryMarkProcessed(long eventId)
    {
        lock (_lock)
        {
            if (!_seen.Add(eventId))
            {
                return false;
            }

            if (_count == _ring.Length)
            {
                var evicted = _ring[_cursor];
                _seen.Remove(evicted);
            }
            else
            {
                _count++;
            }

            _ring[_cursor] = eventId;
            _cursor = (_cursor + 1) % _ring.Length;
            return true;
        }
    }

    /// <summary>
    /// 查询指定事件 ID 是否已在当前幂等窗口内被处理过（不修改账本状态）。
    /// </summary>
    public bool HasProcessed(long eventId)
    {
        lock (_lock) return _seen.Contains(eventId);
    }
}

/// <summary>
/// 预写日志（WAL）发件箱统一存储契约，定义事件追加、提交检查点、崩溃恢复与日志空间回收/压缩能力。
/// </summary>
public interface IWalOutbox : IDisposable
{
    /// <summary>获取当前 WAL 实例配置的落盘持久性级别。</summary>
    WalDurabilityMode DurabilityMode => WalDurabilityMode.ProcessCrashSafe;

    /// <summary>
    /// 获取本次运行期间累计追加的事件记录条数。
    /// </summary>
    long AppendedCount { get; }

    /// <summary>
    /// 获取本次运行期间累计写入提交检查点（CommitCheckpoint）的条数。
    /// </summary>
    long CommittedCount { get; }

    /// <summary>
    /// 获取当前仍处于未提交状态的事件记录条数（即尚未收到 CommitCheckpoint 的在途/待补偿事件数）。
    /// </summary>
    int PendingUncommittedCount { get; }

    /// <summary>
    /// 将一条领域事件编码并附加 CRC32 校验后持久化追加到 WAL。
    /// </summary>
    void Append(in WalOutboxRecord rec);

    /// <summary>
    /// 追加一条提交检查点（CommitCheckpoint）记录，标记对应 <paramref name="eventId"/> 已被下游可靠消费。
    /// </summary>
    void MarkCommitted(long eventId);

    /// <summary>
    /// 批量追加多条提交检查点（CommitCheckpoint）记录；支持单次持锁与批量直写以降低多分片并发投递下的锁竞争。
    /// </summary>
    /// <param name="eventIds">已确认提交的事件 ID 切片。</param>
    /// <param name="committedCount">已成功持久化到 WAL 的前导条数（即使中途发生 I/O 异常也准确反映已完成部分）。</param>
    void MarkCommittedBatch(ReadOnlySpan<long> eventIds, out int committedCount)
    {
        committedCount = 0;
        for (var i = 0; i < eventIds.Length; i++)
        {
            MarkCommitted(eventIds[i]);
            committedCount = i + 1;
        }
    }

    /// <summary>
    /// 刷新底层文件至操作系统内核缓存，可选强制同步落盘（<c>fsync</c>）。
    /// </summary>
    void Flush(bool flushToDisk = false);

    /// <summary>
    /// 执行崩溃恢复：逐条校验魔数与 CRC32、截断损坏尾部并按原始追加顺序返回所有未提交事件。
    /// </summary>
    List<WalOutboxRecord> RecoverUncommitted(out int corruptedTailRecordsIgnored);

    /// <summary>
    /// 执行 WAL 日志清理或原子压缩，回收已提交事件占用的磁盘空间并返回本次回收的字节数。
    /// </summary>
    long Compact(bool force = false);

    /// <summary>
    /// 获取最近一次扫描（打开或 <see cref="RecoverUncommitted"/>）在日志<b>中部</b>检测到并跳过的损坏记录槽位数。
    /// </summary>
    /// <remarks>
    /// 与可安全截断的尾部撕裂不同，中部损坏记录之后仍存在校验通过的有效记录；实现必须跳过损坏槽位并保留其后全部有效记录（绝不截断），
    /// 大于 0 时表示存储介质或文件曾遭破坏，应触发告警供运维排查。默认实现返回 0。
    /// </remarks>
    int MidFileCorruptedRecordsSkipped => 0;
}

/// <summary>
/// WAL 二进制记录编码/解码与无缓冲系统调用 I/O 共用内核（68 字节固定长度 + CRC32 完整性保护）。
/// </summary>
internal static class WalRecordBinaryCodec
{
    public const int RecordSize = 68;
    public const ushort Magic = 0x4158;
    public const byte TypeAppend = 1;
    public const byte TypeCommit = 2;

    public static void EncodeRecord(Span<byte> dst, byte recType, in WalOutboxRecord rec)
    {
        dst.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(dst[0..2], Magic);
        dst[6] = recType;
        BinaryPrimitives.WriteInt64BigEndian(dst[7..15], rec.EventId);
        dst[15] = rec.Kind;
        BinaryPrimitives.WriteInt64BigEndian(dst[16..24], rec.SceneId);
        BinaryPrimitives.WriteInt64BigEndian(dst[24..32], rec.TimestampMs);
        dst[32] = rec.ActorKind;
        BinaryPrimitives.WriteInt64BigEndian(dst[33..41], rec.ActorId);
        dst[41] = rec.TargetKind;
        BinaryPrimitives.WriteInt64BigEndian(dst[42..50], rec.TargetId);
        BinaryPrimitives.WriteInt64BigEndian(dst[50..58], rec.Param1);
        BinaryPrimitives.WriteInt64BigEndian(dst[58..66], rec.Param2);

        var crc = Crc32.HashToUInt32(dst[6..RecordSize]);
        BinaryPrimitives.WriteUInt32BigEndian(dst[2..6], crc);
    }

    public static bool TryDecodeRecord(ReadOnlySpan<byte> src, out byte recType, out WalOutboxRecord rec)
    {
        recType = 0;
        rec = default;
        if (BinaryPrimitives.ReadUInt16BigEndian(src[0..2]) != Magic) return false;

        var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(src[2..6]);
        var actualCrc = Crc32.HashToUInt32(src[6..RecordSize]);
        if (actualCrc != expectedCrc) return false;

        recType = src[6];
        rec = new WalOutboxRecord(
            EventId: BinaryPrimitives.ReadInt64BigEndian(src[7..15]),
            Kind: src[15],
            SceneId: BinaryPrimitives.ReadInt64BigEndian(src[16..24]),
            TimestampMs: BinaryPrimitives.ReadInt64BigEndian(src[24..32]),
            ActorKind: src[32],
            ActorId: BinaryPrimitives.ReadInt64BigEndian(src[33..41]),
            TargetKind: src[41],
            TargetId: BinaryPrimitives.ReadInt64BigEndian(src[42..50]),
            Param1: BinaryPrimitives.ReadInt64BigEndian(src[50..58]),
            Param2: BinaryPrimitives.ReadInt64BigEndian(src[58..66]));
        return true;
    }

    public static SafeFileHandle OpenUnbufferedHandle(string filePath) =>
        File.OpenHandle(
            filePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.SequentialScan,
            preallocationSize: 0);

    /// <summary>
    /// 从 <paramref name="startOffset"/> 起按固定记录步长向后探测，判断损坏记录之后是否仍存在校验通过的有效记录（用于区分中部损坏与尾部撕裂）。
    /// </summary>
    /// <returns>找到有效记录返回 <see langword="true"/> 并输出其偏移；否则返回 <see langword="false"/> 且 <paramref name="validRecordOffset"/> 为 -1。</returns>
    public static bool TryFindNextValidRecord(
        SafeFileHandle handle,
        long startOffset,
        long fileLength,
        Span<byte> scratch,
        out long validRecordOffset)
    {
        for (var offset = startOffset; offset + RecordSize <= fileLength; offset += RecordSize)
        {
            if (ReadExactAt(handle, scratch, offset) == RecordSize &&
                TryDecodeRecord(scratch, out _, out _))
            {
                validRecordOffset = offset;
                return true;
            }
        }

        validRecordOffset = -1;
        return false;
    }

    public static int ReadExactAt(SafeFileHandle handle, Span<byte> buf, long fileOffset)
    {
        var total = 0;
        while (total < buf.Length)
        {
            var n = RandomAccess.Read(handle, buf[total..], fileOffset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}

/// <summary>
/// 无用户态缓冲残留的纯追加（Append-Only）单文件二进制预写日志（WAL）发件箱，支持逐条 CRC32 校验、断电尾截断自愈、POSIX 父目录 <c>fsync</c> 与原地原子压缩（Compaction）。
/// </summary>
/// <remarks>
/// <para>
/// 采用 <see cref="SafeFileHandle"/> + <see cref="RandomAccess.Write(SafeFileHandle, ReadOnlySpan{byte}, long)"/> 直接向操作系统内核页缓存发起无缓冲写入，
/// 彻底消除了传统 <see cref="FileStream"/> 16 KB 用户态托管数组在遭遇 <c>SIGKILL</c> / <c>Process.Kill</c> 时截留未刷出记录的隐患。
/// </para>
/// <para>
/// 物理断电持久性取决于所选 <see cref="WalDurabilityMode"/>：
/// <see cref="WalDurabilityMode.ProcessCrashSafe"/> 保障进程强杀零丢失；
/// <see cref="WalDurabilityMode.GroupCommit"/> 配合 <see cref="WalOutboxRelay"/> 提供批次级 <c>fsync</c> 断电保护；
/// <see cref="WalDurabilityMode.FsyncEveryWrite"/> 对每条写入立即执行 <c>fsync</c>。
/// </para>
/// </remarks>
public sealed class FileWalOutbox : IWalOutbox
{
    /// <summary>
    /// 单条 WAL 二进制记录的固定字节长度（68 字节）。
    /// </summary>
    public const int RecordSize = WalRecordBinaryCodec.RecordSize;

    /// <summary>
    /// 默认自动触发原地原子压缩的文件体积阈值（32 MB）。
    /// </summary>
    public const long DefaultAutoCompactThresholdBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 默认自动触发压缩所需的死记录（已提交或重复覆盖记录）最小占比（70%）。
    /// </summary>
    public const double DefaultMinReclaimableRatio = 0.70;

    private readonly string _filePath;
    private readonly string? _parentDirectory;
    private readonly WalDurabilityMode _durabilityMode;
    private readonly bool _fsyncOnWrite;
    private readonly long _autoCompactThresholdBytes;
    private readonly double _minReclaimableRatio;
    private readonly Lock _writeLock = new();
    private readonly byte[] _scratch = new byte[RecordSize];
    private readonly Dictionary<long, (long OrderSeq, WalOutboxRecord Record)> _uncommitted = new();

    private SafeFileHandle _handle;
    private long _writeOffset;
    private long _nextOrderSeq;
    private long _recordsInCurrentFile;
    private long _appendedCount;
    private long _committedCount;
    private long _compactCount;
    private long _compactedBytesReclaimed;
    private bool _hasUnrecoveredCorruptedTail;
    private int _midFileCorruptedRecords;
    private bool _disposed;

    /// <inheritdoc />
    public int MidFileCorruptedRecordsSkipped
    {
        get
        {
            lock (_writeLock) return _midFileCorruptedRecords;
        }
    }

    /// <summary>指示打开现有 WAL 文件时是否检测到尚未经 <see cref="RecoverUncommitted"/> 截断自愈的撕裂尾部。</summary>
    public bool HasUnrecoveredCorruptedTail
    {
        get
        {
            lock (_writeLock) return _hasUnrecoveredCorruptedTail;
        }
    }

    /// <summary>获取当前 WAL 日志文件的完整磁盘路径。</summary>
    public string FilePath => _filePath;

    /// <inheritdoc />
    public WalDurabilityMode DurabilityMode => _durabilityMode;

    /// <inheritdoc />
    public long AppendedCount => Volatile.Read(ref _appendedCount);

    /// <inheritdoc />
    public long CommittedCount => Volatile.Read(ref _committedCount);

    /// <inheritdoc />
    public int PendingUncommittedCount
    {
        get
        {
            lock (_writeLock)
            {
                return _uncommitted.Count;
            }
        }
    }

    /// <summary>获取累计成功执行的原地原子压缩次数。</summary>
    public long CompactCount => Volatile.Read(ref _compactCount);

    /// <summary>获取累计通过原子压缩回收的磁盘字节数。</summary>
    public long CompactedBytesReclaimed => Volatile.Read(ref _compactedBytesReclaimed);

    /// <summary>
    /// 打开或创建指定路径的单文件 WAL 发件箱（向后兼容布尔构造：<c>false</c> = <see cref="WalDurabilityMode.ProcessCrashSafe"/>，<c>true</c> = <see cref="WalDurabilityMode.FsyncEveryWrite"/>）。
    /// </summary>
    public FileWalOutbox(string filePath, bool fsyncOnWrite = false)
        : this(
            filePath,
            fsyncOnWrite ? WalDurabilityMode.FsyncEveryWrite : WalDurabilityMode.ProcessCrashSafe,
            DefaultAutoCompactThresholdBytes,
            DefaultMinReclaimableRatio)
    {
    }

    /// <summary>
    /// 按显式 <see cref="WalDurabilityMode"/> 打开或创建单文件 WAL 发件箱。
    /// </summary>
    public FileWalOutbox(
        string filePath,
        WalDurabilityMode durabilityMode,
        long autoCompactThresholdBytes = DefaultAutoCompactThresholdBytes,
        double minReclaimableRatio = DefaultMinReclaimableRatio)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _parentDirectory = Path.GetDirectoryName(_filePath);
        _durabilityMode = durabilityMode;
        _fsyncOnWrite = durabilityMode == WalDurabilityMode.FsyncEveryWrite;
        _autoCompactThresholdBytes = autoCompactThresholdBytes;
        _minReclaimableRatio = Math.Clamp(minReclaimableRatio, 0.05, 0.99);

        if (!string.IsNullOrEmpty(_parentDirectory))
        {
            Directory.CreateDirectory(_parentDirectory);
        }

        // 若上次压缩在中途崩溃且原 WAL 文件完好，先清理遗留的无用 .tmp 文件
        var tmpPath = _filePath + ".tmp";
        if (File.Exists(_filePath) && File.Exists(tmpPath))
        {
            try { File.Delete(tmpPath); } catch { /* 清理失败不影响主文件读取 */ }
        }

        var existed = File.Exists(_filePath);
        _handle = WalRecordBinaryCodec.OpenUnbufferedHandle(_filePath);
        if (!existed)
        {
            PosixDirectorySync.TrySyncDirectory(_parentDirectory);
        }

        _writeOffset = RandomAccess.GetLength(_handle);
        if (_writeOffset > 0)
        {
            // 启动阶段非破坏性扫描现有有效记录重建内存索引，标记潜在尾部撕裂要求先调用 RecoverUncommitted() 再写入
            ScanCurrentFileLocked(truncateCorruptedTail: false, out var corruptedTail, out var validOffset);
            _hasUnrecoveredCorruptedTail = corruptedTail > 0 || _writeOffset > validOffset;
        }
    }

    /// <summary>
    /// 打开或创建指定路径的单文件 WAL 发件箱，支持自定义自动原子压缩阈值与死记录占比策略。
    /// </summary>
    public FileWalOutbox(
        string filePath,
        bool fsyncOnWrite,
        long autoCompactThresholdBytes,
        double minReclaimableRatio = DefaultMinReclaimableRatio)
        : this(
            filePath,
            fsyncOnWrite ? WalDurabilityMode.FsyncEveryWrite : WalDurabilityMode.ProcessCrashSafe,
            autoCompactThresholdBytes,
            minReclaimableRatio)
    {
    }

    /// <inheritdoc />
    public void Append(in WalOutboxRecord rec)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hasUnrecoveredCorruptedTail)
            {
                throw new InvalidOperationException(
                    "WAL file contains an unrecovered torn tail; call RecoverUncommitted() to truncate corrupted tail bytes before appending new records.");
            }
            WalRecordBinaryCodec.EncodeRecord(_scratch, WalRecordBinaryCodec.TypeAppend, in rec);
            RandomAccess.Write(_handle, _scratch, _writeOffset);
            _writeOffset += RecordSize;
            if (_fsyncOnWrite)
            {
                RandomAccess.FlushToDisk(_handle);
            }

            if (_uncommitted.TryGetValue(rec.EventId, out var existing))
            {
                _uncommitted[rec.EventId] = (existing.OrderSeq, rec);
            }
            else
            {
                _uncommitted[rec.EventId] = (++_nextOrderSeq, rec);
            }

            _recordsInCurrentFile++;
            Interlocked.Increment(ref _appendedCount);
        }
    }

    /// <inheritdoc />
    public void MarkCommitted(long eventId)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hasUnrecoveredCorruptedTail)
            {
                throw new InvalidOperationException(
                    "WAL file contains an unrecovered torn tail; call RecoverUncommitted() before committing records.");
            }
            var rec = new WalOutboxRecord(eventId, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            WalRecordBinaryCodec.EncodeRecord(_scratch, WalRecordBinaryCodec.TypeCommit, in rec);
            RandomAccess.Write(_handle, _scratch, _writeOffset);
            _writeOffset += RecordSize;
            if (_fsyncOnWrite)
            {
                RandomAccess.FlushToDisk(_handle);
            }

            _uncommitted.Remove(eventId);
            _recordsInCurrentFile++;
            Interlocked.Increment(ref _committedCount);

            if (ShouldAutoCompactLocked())
            {
                CompactLocked(force: false);
            }
        }
    }

    /// <inheritdoc />
    public void Flush(bool flushToDisk = false)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 无缓冲句柄写入已直达 OS 页缓存，仅当 flushToDisk 为 true 时触发物理介质 fsync
            if (flushToDisk)
            {
                RandomAccess.FlushToDisk(_handle);
            }
        }
    }

    /// <inheritdoc />
    public List<WalOutboxRecord> RecoverUncommitted(out int corruptedTailRecordsIgnored)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ScanCurrentFileLocked(truncateCorruptedTail: true, out corruptedTailRecordsIgnored, out _);
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// 当前文件存在尚未经 <see cref="RecoverUncommitted"/> 处理的撕裂尾部时拒绝压缩（防止静默丢弃数据）；
    /// 如确需丢弃损坏尾部，请先调用 <see cref="RecoverUncommitted"/>，或显式调用 <see cref="CompactDiscardingCorruptedTail"/> 确认数据损失。
    /// </exception>
    public long Compact(bool force = false)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hasUnrecoveredCorruptedTail)
            {
                throw new InvalidOperationException(
                    "WAL file contains an unrecovered torn tail; refusing to compact because it would silently discard data. Call RecoverUncommitted() first, or CompactDiscardingCorruptedTail() to explicitly acknowledge data loss.");
            }

            if (!force && !ShouldAutoCompactLocked())
            {
                return 0;
            }
            return CompactLocked(force);
        }
    }

    /// <summary>
    /// 运维显式确认数据损失后强制压缩：仅保留已成功解析的未提交记录，丢弃撕裂尾部及中部损坏槽位字节，并在成功后清除撕裂尾标记。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Compact"/> 不同，本方法在 <see cref="HasUnrecoveredCorruptedTail"/> 为 <see langword="true"/> 时也会执行；
    /// 调用方必须知晓损坏区域内可能存在的任何字节都将被永久丢弃。
    /// </remarks>
    /// <returns>本次压缩回收的磁盘字节数。</returns>
    public long CompactDiscardingCorruptedTail()
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_hasUnrecoveredCorruptedTail)
            {
                throw new InvalidOperationException(
                    "No acknowledged corrupted tail is present; use Compact(force: true) for normal forced compaction.");
            }

            var reclaimed = CompactLocked(force: true);
            _hasUnrecoveredCorruptedTail = false;
            return reclaimed;
        }
    }

    private bool ShouldAutoCompactLocked()
    {
        if (_autoCompactThresholdBytes <= 0 || _recordsInCurrentFile <= 0)
        {
            return false;
        }

        if (_writeOffset < _autoCompactThresholdBytes)
        {
            return false;
        }

        if (_uncommitted.Count >= _recordsInCurrentFile)
        {
            return false;
        }

        var reclaimableRatio = 1.0 - ((double)_uncommitted.Count / _recordsInCurrentFile);
        return reclaimableRatio >= _minReclaimableRatio;
    }

    private long CompactLocked(bool force)
    {
        var beforeBytes = _writeOffset;
        if (beforeBytes == 0)
        {
            return 0;
        }

        var expectedAfterBytes = (long)_uncommitted.Count * RecordSize;
        if (!force && expectedAfterBytes >= beforeBytes)
        {
            return 0;
        }

        if (force && _uncommitted.Count == _recordsInCurrentFile && beforeBytes == expectedAfterBytes)
        {
            return 0;
        }

        var surviving = new List<(long OrderSeq, WalOutboxRecord Record)>(_uncommitted.Count);
        foreach (var kv in _uncommitted)
        {
            surviving.Add(kv.Value);
        }
        surviving.Sort(static (a, b) => a.OrderSeq.CompareTo(b.OrderSeq));

        var tmpPath = _filePath + ".tmp";
        using (var tmpHandle = File.OpenHandle(
                   tmpPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None,
                   FileOptions.SequentialScan))
        {
            Span<byte> buf = stackalloc byte[RecordSize];
            long tmpOffset = 0;
            for (var i = 0; i < surviving.Count; i++)
            {
                var item = surviving[i].Record;
                WalRecordBinaryCodec.EncodeRecord(buf, WalRecordBinaryCodec.TypeAppend, in item);
                RandomAccess.Write(tmpHandle, buf, tmpOffset);
                tmpOffset += RecordSize;
            }
            RandomAccess.FlushToDisk(tmpHandle);
        }

        _handle.Dispose();
        try
        {
            MoveReplaceWithRetry(tmpPath, _filePath);
            // POSIX 断电持久性关键步骤：原子 rename 替换完成后必须对父目录执行 fsync 固化新的目录项指向
            PosixDirectorySync.TrySyncDirectory(_parentDirectory);
        }
        catch
        {
            _handle = WalRecordBinaryCodec.OpenUnbufferedHandle(_filePath);
            _writeOffset = RandomAccess.GetLength(_handle);
            throw;
        }

        _handle = WalRecordBinaryCodec.OpenUnbufferedHandle(_filePath);
        _writeOffset = RandomAccess.GetLength(_handle);
        _recordsInCurrentFile = surviving.Count;
        var reclaimed = Math.Max(0, beforeBytes - _writeOffset);
        Interlocked.Increment(ref _compactCount);
        Interlocked.Add(ref _compactedBytesReclaimed, reclaimed);
        return reclaimed;
    }

    private static void MoveReplaceWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                OperatingSystem.IsWindows() &&
                attempt < maxAttempts &&
                ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(attempt * 8);
            }
        }
    }

    private List<WalOutboxRecord> ScanCurrentFileLocked(
        bool truncateCorruptedTail,
        out int corruptedTailRecordsIgnored,
        out long validOffset)
    {
        _uncommitted.Clear();
        _nextOrderSeq = 0;
        _recordsInCurrentFile = 0;

        Span<byte> buf = stackalloc byte[RecordSize];
        Span<byte> probeBuf = stackalloc byte[RecordSize];
        corruptedTailRecordsIgnored = 0;
        validOffset = 0;
        var midFileCorrupted = 0;
        var fileLength = RandomAccess.GetLength(_handle);
        // 前向探测已确认存在的下一条有效记录偏移：在其之前的坏槽位均属中部损坏，无需重复探测（整体保持 O(n)）
        long probedValidOffset = -1;

        while (true)
        {
            var read = WalRecordBinaryCodec.ReadExactAt(_handle, buf, validOffset);
            if (read == 0) break;
            if (read < RecordSize)
            {
                corruptedTailRecordsIgnored++;
                break;
            }

            if (!WalRecordBinaryCodec.TryDecodeRecord(buf, out var recType, out var rec))
            {
                // 按记录步长向后探测：若其后仍存在校验通过的记录，则属于中部损坏——跳过该槽位继续扫描，绝不截断其后的有效未投递记录
                if (validOffset < probedValidOffset ||
                    WalRecordBinaryCodec.TryFindNextValidRecord(_handle, validOffset + RecordSize, fileLength, probeBuf, out probedValidOffset))
                {
                    midFileCorrupted++;
                    validOffset += RecordSize;
                    _recordsInCurrentFile++;
                    continue;
                }

                corruptedTailRecordsIgnored++;
                break; // 其后再无任何有效记录：确认为尾部撕裂或 CRC 校验失败，安全中止扫描
            }

            validOffset += RecordSize;
            _recordsInCurrentFile++;

            if (recType == WalRecordBinaryCodec.TypeAppend)
            {
                if (_uncommitted.TryGetValue(rec.EventId, out var existing))
                {
                    _uncommitted[rec.EventId] = (existing.OrderSeq, rec);
                }
                else
                {
                    _uncommitted[rec.EventId] = (++_nextOrderSeq, rec);
                }
            }
            else if (recType == WalRecordBinaryCodec.TypeCommit)
            {
                _uncommitted.Remove(rec.EventId);
            }
        }

        _midFileCorruptedRecords = midFileCorrupted;

        var currentLen = RandomAccess.GetLength(_handle);
        if (truncateCorruptedTail && currentLen > validOffset)
        {
            RandomAccess.SetLength(_handle, validOffset);
            RandomAccess.FlushToDisk(_handle);
            _writeOffset = validOffset;
            _hasUnrecoveredCorruptedTail = false;
        }
        else
        {
            _writeOffset = currentLen;
            if (truncateCorruptedTail)
            {
                _hasUnrecoveredCorruptedTail = false;
            }
        }

        var sorted = new List<(long OrderSeq, WalOutboxRecord Record)>(_uncommitted.Count);
        foreach (var kv in _uncommitted)
        {
            sorted.Add(kv.Value);
        }
        sorted.Sort(static (a, b) => a.OrderSeq.CompareTo(b.OrderSeq));

        var uncommitted = new List<WalOutboxRecord>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            uncommitted.Add(sorted[i].Record);
        }
        return uncommitted;
    }

    /// <summary>
    /// 同步落盘并关闭底层 WAL 文件句柄。
    /// </summary>
    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                RandomAccess.FlushToDisk(_handle);
            }
            catch
            {
            }
            _handle.Dispose();
        }
    }
}
