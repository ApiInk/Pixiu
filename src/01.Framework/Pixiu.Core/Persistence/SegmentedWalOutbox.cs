using System.Buffers;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace Pixiu.Persistence;

/// <summary>
/// 支持自动滚动分段（Segmented Rollover）、无用户态缓冲直写、POSIX 目录 <c>fsync</c>、已提交旧段秒级 <c>unlink</c> 删除与超龄毒丸未提交记录自动疏散的高吞吐崩溃安全 WAL 发件箱。
/// </summary>
public sealed class SegmentedWalOutbox : IWalOutbox
{
    /// <summary>单条 WAL 二进制记录的固定字节长度（68 字节）。</summary>
    public const int RecordSize = WalRecordBinaryCodec.RecordSize;

    /// <summary>默认单段最大字节数阈值（32 MB）。</summary>
    public const long DefaultSegmentMaxBytes = 32L * 1024 * 1024;

    /// <summary>默认允许保留在活动段之前的未清空封口旧段数量上限（4 段，超过后自动触发毒丸/滞留事件疏散）。</summary>
    public const int DefaultMaxRetainedStaleSealedSegments = 4;

    private sealed class SegmentState(long segmentId, string filePath)
    {
        public long SegmentId { get; } = segmentId;
        public string FilePath { get; } = filePath;
        public HashSet<long> PendingEventIds { get; } = new();
        public long ByteLength { get; set; }
    }

    private readonly string _directory;
    private readonly string _filePrefix;
    private readonly long _segmentMaxBytes;
    private readonly int _maxRetainedStaleSealedSegments;
    private readonly WalDurabilityMode _durabilityMode;
    private readonly bool _fsyncOnWrite;
    private readonly Lock _writeLock = new();
    private readonly byte[] _scratch = new byte[RecordSize];
    private readonly SortedDictionary<long, SegmentState> _segments = new();
    private readonly Dictionary<long, (long SegmentId, long OrderSeq, WalOutboxRecord Record)> _uncommitted = new();

    private SafeFileHandle _activeHandle;
    private long _activeSegmentId;
    private long _activeBytes;
    private long _nextOrderSeq;
    private long _appendedCount;
    private long _committedCount;
    private long _deletedSegmentCount;
    private long _evacuatedRecordCount;
    private long _compactedBytesReclaimed;
    private int _midFileCorruptedRecords;
    private bool _hasUnrecoveredCorruptedTail;
    private bool _disposed;

    /// <summary>指示启动扫描是否发现尚未经 <see cref="RecoverUncommitted"/> 截断自愈的撕裂尾部。</summary>
    public bool HasUnrecoveredCorruptedTail
    {
        get
        {
            lock (_writeLock) return _hasUnrecoveredCorruptedTail;
        }
    }

    /// <inheritdoc />
    public int MidFileCorruptedRecordsSkipped
    {
        get
        {
            lock (_writeLock)
            {
                return _midFileCorruptedRecords;
            }
        }
    }

    /// <summary>获取分段 WAL 文件所在的根目录路径。</summary>
    public string DirectoryPath => _directory;

    /// <inheritdoc />
    public WalDurabilityMode DurabilityMode => _durabilityMode;

    /// <summary>获取当前正在写入的活动段编号（从 1 开始单调递增）。</summary>
    public long ActiveSegmentId
    {
        get
        {
            lock (_writeLock)
            {
                return _activeSegmentId;
            }
        }
    }

    /// <summary>获取当前磁盘上存在的分段文件总数（包含活动段与尚存未提交记录的封口旧段）。</summary>
    public int SegmentCount
    {
        get
        {
            lock (_writeLock)
            {
                return _segments.Count;
            }
        }
    }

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

    /// <summary>获取累计安全删除的已提交封口旧段文件数。</summary>
    public long DeletedSegmentCount => Volatile.Read(ref _deletedSegmentCount);

    /// <summary>获取因旧段滞留过久而被安全疏散迁移至新段的未提交事件条数。</summary>
    public long EvacuatedRecordCount => Volatile.Read(ref _evacuatedRecordCount);

    /// <summary>获取累计通过删除旧段回收的磁盘总字节数。</summary>
    public long CompactedBytesReclaimed => Volatile.Read(ref _compactedBytesReclaimed);

    /// <summary>
    /// 打开或创建一个支持自动分段滚动与滞留疏散的崩溃安全 WAL 发件箱目录（向后兼容布尔构造）。
    /// </summary>
    public SegmentedWalOutbox(
        string directory,
        string filePrefix = "wal",
        long segmentMaxBytes = DefaultSegmentMaxBytes,
        int maxRetainedStaleSealedSegments = DefaultMaxRetainedStaleSealedSegments,
        bool fsyncOnWrite = false)
        : this(
            directory,
            fsyncOnWrite ? WalDurabilityMode.FsyncEveryWrite : WalDurabilityMode.ProcessCrashSafe,
            filePrefix,
            segmentMaxBytes,
            maxRetainedStaleSealedSegments)
    {
    }

    /// <summary>
    /// 按显式 <see cref="WalDurabilityMode"/> 打开或创建一个分段 WAL 发件箱目录。
    /// </summary>
    public SegmentedWalOutbox(
        string directory,
        WalDurabilityMode durabilityMode,
        string filePrefix = "wal",
        long segmentMaxBytes = DefaultSegmentMaxBytes,
        int maxRetainedStaleSealedSegments = DefaultMaxRetainedStaleSealedSegments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentMaxBytes, RecordSize);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedStaleSealedSegments);

        _directory = Path.GetFullPath(directory);
        _filePrefix = filePrefix;
        _segmentMaxBytes = segmentMaxBytes;
        _maxRetainedStaleSealedSegments = maxRetainedStaleSealedSegments;
        _durabilityMode = durabilityMode;
        _fsyncOnWrite = durabilityMode == WalDurabilityMode.FsyncEveryWrite;

        Directory.CreateDirectory(_directory);

        DiscoverSegmentsLocked();
        if (_segments.Count == 0)
        {
            _activeSegmentId = 1;
            var segPath = BuildSegmentPath(1);
            var seg = new SegmentState(1, segPath);
            _segments[1] = seg;
            _activeHandle = WalRecordBinaryCodec.OpenUnbufferedHandle(segPath);
            _activeBytes = RandomAccess.GetLength(_activeHandle);
            seg.ByteLength = _activeBytes;
            PosixDirectorySync.TrySyncDirectory(_directory);
        }
        else
        {
            long maxId = 0;
            foreach (var key in _segments.Keys)
            {
                maxId = key;
            }
            _activeSegmentId = maxId;
            var activePath = _segments[maxId].FilePath;
            _activeHandle = WalRecordBinaryCodec.OpenUnbufferedHandle(activePath);
            _activeBytes = RandomAccess.GetLength(_activeHandle);
            _segments[maxId].ByteLength = _activeBytes;

            // 启动期非破坏性扫描所有分段以建立内存索引；潜在尾部撕裂必须先 RecoverUncommitted 才能继续写入，
            // 否则会在半条记录之后错位追加，导致后续全部合法记录不可恢复。
            ScanAllSegmentsLocked(
                truncateCorruptedTails: false,
                deleteEmptySealed: false,
                out var corruptedTailRecordsIgnored);
            _hasUnrecoveredCorruptedTail = corruptedTailRecordsIgnored > 0;
            _activeBytes = RandomAccess.GetLength(_activeHandle);
            _segments[_activeSegmentId].ByteLength = _activeBytes;
        }
    }

    private void EnsureNoUnrecoveredCorruptedTailLocked()
    {
        if (_hasUnrecoveredCorruptedTail)
        {
            throw new InvalidOperationException(
                "Segmented WAL contains an unrecovered torn tail; call RecoverUncommitted() before writing or compacting.");
        }
    }

    /// <inheritdoc />
    public void Append(in WalOutboxRecord rec)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureNoUnrecoveredCorruptedTailLocked();
            if (_activeBytes >= _segmentMaxBytes)
            {
                RollToNextSegmentLocked();
            }

            WalRecordBinaryCodec.EncodeRecord(_scratch, WalRecordBinaryCodec.TypeAppend, in rec);
            RandomAccess.Write(_activeHandle, _scratch, _activeBytes);
            _activeBytes += RecordSize;
            _segments[_activeSegmentId].ByteLength = _activeBytes;
            if (_fsyncOnWrite)
            {
                RandomAccess.FlushToDisk(_activeHandle);
            }

            AttachUncommittedToActiveLocked(in rec);
            Interlocked.Increment(ref _appendedCount);
        }
    }

    /// <inheritdoc />
    public void MarkCommitted(long eventId)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureNoUnrecoveredCorruptedTailLocked();
            if (_activeBytes >= _segmentMaxBytes)
            {
                RollToNextSegmentLocked();
            }

            var commitRec = new WalOutboxRecord(eventId, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            WalRecordBinaryCodec.EncodeRecord(_scratch, WalRecordBinaryCodec.TypeCommit, in commitRec);
            RandomAccess.Write(_activeHandle, _scratch, _activeBytes);
            _activeBytes += RecordSize;
            _segments[_activeSegmentId].ByteLength = _activeBytes;
            if (_fsyncOnWrite)
            {
                RandomAccess.FlushToDisk(_activeHandle);
            }

            Interlocked.Increment(ref _committedCount);

            if (_uncommitted.Remove(eventId, out var entry))
            {
                if (_segments.TryGetValue(entry.SegmentId, out var seg))
                {
                    seg.PendingEventIds.Remove(eventId);
                    if (entry.SegmentId != _activeSegmentId && seg.PendingEventIds.Count == 0)
                    {
                        // 提交检查点所在的活动段必须先落稳，才能删除仍持有该事件 append 的旧段。
                        if (!_fsyncOnWrite) RandomAccess.FlushToDisk(_activeHandle);
                        DeleteSealedSegmentLocked(entry.SegmentId, syncDir: true);
                    }
                }
            }

            EvacuateStaleSealedSegmentsLocked(forceAllSealed: false);
        }
    }

    /// <inheritdoc />
    public void MarkCommittedBatch(ReadOnlySpan<long> eventIds, out int committedCount)
    {
        committedCount = 0;
        if (eventIds.IsEmpty)
        {
            return;
        }

        if (eventIds.Length == 1)
        {
            MarkCommitted(eventIds[0]);
            committedCount = 1;
            return;
        }

        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureNoUnrecoveredCorruptedTailLocked();

            var maxChunkRecords = Math.Min(eventIds.Length, 256);
            var rented = ArrayPool<byte>.Shared.Rent(maxChunkRecords * RecordSize);
            List<long>? sealedToDelete = null;
            try
            {
                var idx = 0;
                while (idx < eventIds.Length)
                {
                    if (_activeBytes >= _segmentMaxBytes)
                    {
                        RollToNextSegmentLocked();
                    }

                    var remainingInSeg = (int)Math.Max(1, (_segmentMaxBytes - _activeBytes + RecordSize - 1) / RecordSize);
                    var chunkCount = Math.Min(eventIds.Length - idx, Math.Min(maxChunkRecords, remainingInSeg));

                    for (var j = 0; j < chunkCount; j++)
                    {
                        var commitRec = new WalOutboxRecord(eventIds[idx + j], 0, 0, 0, 0, 0, 0, 0, 0, 0);
                        WalRecordBinaryCodec.EncodeRecord(
                            rented.AsSpan(j * RecordSize, RecordSize),
                            WalRecordBinaryCodec.TypeCommit,
                            in commitRec);
                    }

                    var bytesToWrite = chunkCount * RecordSize;
                    RandomAccess.Write(_activeHandle, rented.AsSpan(0, bytesToWrite), _activeBytes);
                    _activeBytes += bytesToWrite;
                    _segments[_activeSegmentId].ByteLength = _activeBytes;
                    if (_fsyncOnWrite)
                    {
                        RandomAccess.FlushToDisk(_activeHandle);
                    }

                    Interlocked.Add(ref _committedCount, chunkCount);

                    for (var j = 0; j < chunkCount; j++)
                    {
                        var eventId = eventIds[idx + j];
                        if (_uncommitted.Remove(eventId, out var entry) &&
                            _segments.TryGetValue(entry.SegmentId, out var seg))
                        {
                            seg.PendingEventIds.Remove(eventId);
                            if (entry.SegmentId != _activeSegmentId && seg.PendingEventIds.Count == 0)
                            {
                                sealedToDelete ??= new List<long>();
                                sealedToDelete.Add(entry.SegmentId);
                            }
                        }
                    }

                    idx += chunkCount;
                    committedCount = idx;
                }

                if (sealedToDelete is { Count: > 0 })
                {
                    // 提交检查点所在的活动段必须先落稳，才能删除仍持有旧 append 的封口段。
                    if (!_fsyncOnWrite)
                    {
                        RandomAccess.FlushToDisk(_activeHandle);
                    }

                    var deletedAny = false;
                    for (var i = 0; i < sealedToDelete.Count; i++)
                    {
                        var segId = sealedToDelete[i];
                        if (_segments.TryGetValue(segId, out var seg) &&
                            segId != _activeSegmentId &&
                            seg.PendingEventIds.Count == 0)
                        {
                            DeleteSealedSegmentLocked(segId, syncDir: false);
                            deletedAny = true;
                        }
                    }

                    if (deletedAny)
                    {
                        PosixDirectorySync.TrySyncDirectory(_directory);
                    }
                }

                EvacuateStaleSealedSegmentsLocked(forceAllSealed: false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <inheritdoc />
    public void Flush(bool flushToDisk = false)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!flushToDisk) return;

            // GroupCommit 屏障必须覆盖所有可能仍被重投的事件：活动段 + 任何仍持有未提交记录的封口旧段。
            RandomAccess.FlushToDisk(_activeHandle);
            foreach (var seg in _segments.Values)
            {
                if (seg.SegmentId == _activeSegmentId || seg.PendingEventIds.Count == 0) continue;
                using var handle = WalRecordBinaryCodec.OpenUnbufferedHandle(seg.FilePath);
                RandomAccess.FlushToDisk(handle);
            }
        }
    }

    /// <inheritdoc />
    public List<WalOutboxRecord> RecoverUncommitted(out int corruptedTailRecordsIgnored)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var records = ScanAllSegmentsLocked(
                truncateCorruptedTails: true,
                deleteEmptySealed: true,
                out corruptedTailRecordsIgnored);
            _hasUnrecoveredCorruptedTail = false;
            return records;
        }
    }

    /// <inheritdoc />
    public long Compact(bool force = false)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureNoUnrecoveredCorruptedTailLocked();
            if (_fsyncOnWrite)
            {
                RandomAccess.FlushToDisk(_activeHandle);
            }
            return EvacuateStaleSealedSegmentsLocked(forceAllSealed: force);
        }
    }

    private void DiscoverSegmentsLocked()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, $"{_filePrefix}-*.wal", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (TryParseSegmentId(fileName, _filePrefix, out var segId))
            {
                _segments[segId] = new SegmentState(segId, path)
                {
                    ByteLength = new FileInfo(path).Length
                };
            }
        }
    }

    private string BuildSegmentPath(long segmentId) =>
        Path.Combine(_directory, $"{_filePrefix}-{segmentId:D6}.wal");

    private static bool TryParseSegmentId(string fileName, string prefix, out long segmentId)
    {
        segmentId = 0;
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(".wal", StringComparison.Ordinal))
        {
            return false;
        }

        var dashIndex = prefix.Length;
        if (fileName.Length <= dashIndex + 5 || fileName[dashIndex] != '-')
        {
            return false;
        }

        var span = fileName.AsSpan(dashIndex + 1, fileName.Length - dashIndex - 5);
        return long.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out segmentId) && segmentId > 0;
    }

    private void AttachUncommittedToActiveLocked(in WalOutboxRecord rec)
    {
        var activeSeg = _segments[_activeSegmentId];
        if (_uncommitted.TryGetValue(rec.EventId, out var existing))
        {
            var prevSegId = existing.SegmentId;
            if (prevSegId != _activeSegmentId && _segments.TryGetValue(prevSegId, out var prevSeg))
            {
                prevSeg.PendingEventIds.Remove(rec.EventId);
                if (prevSeg.PendingEventIds.Count == 0)
                {
                    // 新副本尚未落稳前不得删除旧段，否则掉电后两份副本同时丢失。
                    if (!_fsyncOnWrite) RandomAccess.FlushToDisk(_activeHandle);
                    DeleteSealedSegmentLocked(prevSegId, syncDir: true);
                }
            }

            _uncommitted[rec.EventId] = (_activeSegmentId, existing.OrderSeq, rec);
        }
        else
        {
            _uncommitted[rec.EventId] = (_activeSegmentId, ++_nextOrderSeq, rec);
        }

        activeSeg.PendingEventIds.Add(rec.EventId);
    }

    private void RollToNextSegmentLocked(bool runEvacuation = true, bool forceFsyncSealed = false)
    {
        var sealedSegId = _activeSegmentId;
        var sealedSeg = _segments[sealedSegId];

        if (forceFsyncSealed || _fsyncOnWrite)
        {
            RandomAccess.FlushToDisk(_activeHandle);
        }
        _activeHandle.Dispose();
        sealedSeg.ByteLength = new FileInfo(sealedSeg.FilePath).Length;

        var nextId = sealedSegId + 1;
        var nextPath = BuildSegmentPath(nextId);
        var nextSeg = new SegmentState(nextId, nextPath);
        _segments[nextId] = nextSeg;

        _activeSegmentId = nextId;
        _activeHandle = WalRecordBinaryCodec.OpenUnbufferedHandle(nextPath);
        _activeBytes = RandomAccess.GetLength(_activeHandle);
        nextSeg.ByteLength = _activeBytes;

        if (sealedSeg.PendingEventIds.Count == 0)
        {
            DeleteSealedSegmentLocked(sealedSegId, syncDir: false);
        }

        PosixDirectorySync.TrySyncDirectory(_directory);

        if (runEvacuation)
        {
            EvacuateStaleSealedSegmentsLocked(forceAllSealed: false);
        }
    }

    private long DeleteSealedSegmentLocked(long segmentId, bool syncDir)
    {
        if (segmentId == _activeSegmentId || !_segments.Remove(segmentId, out var seg))
        {
            return 0;
        }

        long reclaimed = seg.ByteLength;
        if (File.Exists(seg.FilePath))
        {
            reclaimed = new FileInfo(seg.FilePath).Length;
            File.Delete(seg.FilePath);
            if (syncDir)
            {
                PosixDirectorySync.TrySyncDirectory(_directory);
            }
        }

        Interlocked.Increment(ref _deletedSegmentCount);
        Interlocked.Add(ref _compactedBytesReclaimed, reclaimed);
        return reclaimed;
    }

    private long EvacuateStaleSealedSegmentsLocked(bool forceAllSealed)
    {
        long reclaimedTotal = 0;
        var deletedAny = false;

        // 1. 优先秒删所有已彻底提交完毕的空封口旧段（零写入开销）
        var emptySealed = new List<long>();
        foreach (var kv in _segments)
        {
            if (kv.Key != _activeSegmentId && kv.Value.PendingEventIds.Count == 0)
            {
                emptySealed.Add(kv.Key);
            }
        }
        for (var i = 0; i < emptySealed.Count; i++)
        {
            var r = DeleteSealedSegmentLocked(emptySealed[i], syncDir: false);
            if (r > 0) deletedAny = true;
            reclaimedTotal += r;
        }

        // 2. 若剩余仍携有极少数未提交记录的封口旧段超过留存上限（或 force），先搬迁再 fsync 后安全删段
        var sealedCount = _segments.Count - 1;
        var excess = forceAllSealed
            ? sealedCount
            : Math.Max(0, sealedCount - _maxRetainedStaleSealedSegments);
        if (excess <= 0)
        {
            if (deletedAny) PosixDirectorySync.TrySyncDirectory(_directory);
            return reclaimedTotal;
        }

        var candidates = new List<long>(excess);
        foreach (var kv in _segments)
        {
            if (kv.Key == _activeSegmentId) continue;
            candidates.Add(kv.Key);
            if (candidates.Count >= excess) break;
        }

        Span<byte> buf = stackalloc byte[RecordSize];
        for (var i = 0; i < candidates.Count; i++)
        {
            var oldSegId = candidates[i];
            if (oldSegId == _activeSegmentId || !_segments.TryGetValue(oldSegId, out var oldSeg))
            {
                continue;
            }

            if (oldSeg.PendingEventIds.Count > 0)
            {
                if (!forceAllSealed && (long)oldSeg.PendingEventIds.Count * RecordSize >= _segmentMaxBytes)
                {
                    continue;
                }

                var toMove = new List<(long OrderSeq, WalOutboxRecord Record)>(oldSeg.PendingEventIds.Count);
                foreach (var eventId in oldSeg.PendingEventIds)
                {
                    if (_uncommitted.TryGetValue(eventId, out var info))
                    {
                        toMove.Add((info.OrderSeq, info.Record));
                    }
                }
                toMove.Sort(static (a, b) => a.OrderSeq.CompareTo(b.OrderSeq));

                for (var j = 0; j < toMove.Count; j++)
                {
                    if (_activeBytes >= _segmentMaxBytes)
                    {
                        RollToNextSegmentLocked(runEvacuation: false, forceFsyncSealed: true);
                    }

                    var item = toMove[j].Record;
                    WalRecordBinaryCodec.EncodeRecord(buf, WalRecordBinaryCodec.TypeAppend, in item);
                    RandomAccess.Write(_activeHandle, buf, _activeBytes);
                    _activeBytes += RecordSize;
                    _segments[_activeSegmentId].ByteLength = _activeBytes;

                    _uncommitted[item.EventId] = (_activeSegmentId, toMove[j].OrderSeq, item);
                    _segments[_activeSegmentId].PendingEventIds.Add(item.EventId);
                    oldSeg.PendingEventIds.Remove(item.EventId);
                    Interlocked.Increment(ref _evacuatedRecordCount);
                }

                // 关键崩溃安全屏障：必须先将迁移到新段的事件强刷物理盘，然后才允许删除旧段！
                RandomAccess.FlushToDisk(_activeHandle);
            }

            var reclaimed = DeleteSealedSegmentLocked(oldSegId, syncDir: false);
            if (reclaimed > 0) deletedAny = true;
            reclaimedTotal += reclaimed;
        }

        if (deletedAny)
        {
            PosixDirectorySync.TrySyncDirectory(_directory);
        }

        return reclaimedTotal;
    }

    private List<WalOutboxRecord> ScanAllSegmentsLocked(
        bool truncateCorruptedTails,
        bool deleteEmptySealed,
        out int corruptedTailRecordsIgnored)
    {
        _uncommitted.Clear();
        _nextOrderSeq = 0;
        corruptedTailRecordsIgnored = 0;
        var midFileCorrupted = 0;

        foreach (var kv in _segments)
        {
            kv.Value.PendingEventIds.Clear();
        }

        var segmentIds = new List<long>(_segments.Keys);

        for (var i = 0; i < segmentIds.Count; i++)
        {
            var segId = segmentIds[i];
            var seg = _segments[segId];
            var isActive = segId == _activeSegmentId;

            if (isActive)
            {
                ScanSingleHandle(
                    _activeHandle,
                    segId,
                    truncateCorruptedTails,
                    ref corruptedTailRecordsIgnored,
                    ref midFileCorrupted);
                _activeBytes = RandomAccess.GetLength(_activeHandle);
                seg.ByteLength = _activeBytes;
            }
            else if (File.Exists(seg.FilePath))
            {
                using var h = File.OpenHandle(
                    seg.FilePath,
                    FileMode.Open,
                    truncateCorruptedTails ? FileAccess.ReadWrite : FileAccess.Read,
                    FileShare.ReadWrite,
                    FileOptions.SequentialScan);
                ScanSingleHandle(
                    h,
                    segId,
                    truncateCorruptedTails,
                    ref corruptedTailRecordsIgnored,
                    ref midFileCorrupted);
                seg.ByteLength = RandomAccess.GetLength(h);
            }
        }

        _midFileCorruptedRecords = midFileCorrupted;

        if (deleteEmptySealed)
        {
            var deletedAny = false;
            for (var i = 0; i < segmentIds.Count; i++)
            {
                var segId = segmentIds[i];
                if (segId != _activeSegmentId &&
                    _segments.TryGetValue(segId, out var seg) &&
                    seg.PendingEventIds.Count == 0)
                {
                    if (DeleteSealedSegmentLocked(segId, syncDir: false) > 0)
                    {
                        deletedAny = true;
                    }
                }
            }

            if (deletedAny)
            {
                PosixDirectorySync.TrySyncDirectory(_directory);
            }
        }

        var sorted = new List<(long OrderSeq, WalOutboxRecord Record)>(_uncommitted.Count);
        foreach (var kv in _uncommitted)
        {
            sorted.Add((kv.Value.OrderSeq, kv.Value.Record));
        }
        sorted.Sort(static (a, b) => a.OrderSeq.CompareTo(b.OrderSeq));

        var result = new List<WalOutboxRecord>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            result.Add(sorted[i].Record);
        }
        return result;
    }

    private void ScanSingleHandle(
        SafeFileHandle handle,
        long segId,
        bool truncateCorruptedTail,
        ref int corruptedTailRecordsIgnored,
        ref int midFileCorruptedRecords)
    {
        Span<byte> buf = stackalloc byte[RecordSize];
        Span<byte> probeBuf = stackalloc byte[RecordSize];
        long validOffset = 0;
        var fileLength = RandomAccess.GetLength(handle);
        long probedValidOffset = -1;

        while (true)
        {
            var read = WalRecordBinaryCodec.ReadExactAt(handle, buf, validOffset);
            if (read == 0) break;
            if (read < RecordSize)
            {
                corruptedTailRecordsIgnored++;
                break;
            }

            if (!WalRecordBinaryCodec.TryDecodeRecord(buf, out var recType, out var rec))
            {
                // 中部损坏（其后仍有校验通过的记录）：跳过损坏槽位并继续扫描，绝不截断其后的有效未投递记录
                if (validOffset < probedValidOffset ||
                    WalRecordBinaryCodec.TryFindNextValidRecord(handle, validOffset + RecordSize, fileLength, probeBuf, out probedValidOffset))
                {
                    midFileCorruptedRecords++;
                    validOffset += RecordSize;
                    continue;
                }

                corruptedTailRecordsIgnored++;
                break;
            }

            validOffset += RecordSize;
            if (recType == WalRecordBinaryCodec.TypeAppend)
            {
                if (_uncommitted.TryGetValue(rec.EventId, out var prev))
                {
                    if (prev.SegmentId != segId && _segments.TryGetValue(prev.SegmentId, out var prevSeg))
                    {
                        prevSeg.PendingEventIds.Remove(rec.EventId);
                    }
                    _uncommitted[rec.EventId] = (segId, prev.OrderSeq, rec);
                }
                else
                {
                    _uncommitted[rec.EventId] = (segId, ++_nextOrderSeq, rec);
                }

                _segments[segId].PendingEventIds.Add(rec.EventId);
            }
            else if (recType == WalRecordBinaryCodec.TypeCommit)
            {
                if (_uncommitted.Remove(rec.EventId, out var committedEntry) &&
                    _segments.TryGetValue(committedEntry.SegmentId, out var ownerSeg))
                {
                    ownerSeg.PendingEventIds.Remove(rec.EventId);
                }
            }
        }

        var len = RandomAccess.GetLength(handle);
        if (truncateCorruptedTail && len > validOffset)
        {
            RandomAccess.SetLength(handle, validOffset);
            RandomAccess.FlushToDisk(handle);
        }
    }

    /// <summary>
    /// 同步落盘并关闭底层活动段文件句柄。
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
                RandomAccess.FlushToDisk(_activeHandle);
            }
            catch
            {
            }
            _activeHandle.Dispose();
        }
    }
}
