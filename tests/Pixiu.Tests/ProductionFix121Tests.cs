using Pixiu.Persistence;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.2.1 补丁版本中 WAL 日志生命周期管理（<see cref="IWalOutbox"/>、单文件原子压缩 <see cref="FileWalOutbox"/>
/// 以及分段滚动 + 毒丸疏散 <see cref="SegmentedWalOutbox"/>）的崩溃安全与空间回收测试。
/// </summary>
public sealed class ProductionFix121Tests
{
    private static WalOutboxRecord MakeRec(long eventId, long param1 = 100, long param2 = 1) =>
        new(eventId, Kind: 1, SceneId: 2001, TimestampMs: 1_700_000_000_000L + eventId,
            ActorKind: 1, ActorId: 9001, TargetKind: 2, TargetId: 50000 + eventId, Param1: param1, Param2: param2);

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pixiu_121_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  方案 B：FileWalOutbox 原地原子压缩
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void FileWalOutbox_AutoCompaction_ReclaimsCommittedSpaceAndPreservesOrderAcrossRestart()
    {
        var dir = CreateTempDir("file_auto_compact");
        var walPath = Path.Combine(dir, "outbox.wal");
        try
        {
            using (var wal = new FileWalOutbox(
                walPath,
                fsyncOnWrite: false,
                autoCompactThresholdBytes: FileWalOutbox.RecordSize * 20,
                minReclaimableRatio: 0.70))
            {
                // 追加 20 条，提交前 18 条（总记录数达到阈值 20+ 且死记录占比 > 70%）
                for (long id = 1; id <= 20; id++)
                {
                    wal.Append(MakeRec(id, param1: 777, param2: id * 10));
                }

                for (long id = 1; id <= 18; id++)
                {
                    wal.MarkCommitted(id);
                }

                Assert.True(wal.CompactCount >= 1);
                Assert.True(wal.CompactedBytesReclaimed > 0);
                Assert.Equal(2, wal.PendingUncommittedCount);
                Assert.False(File.Exists(walPath + ".tmp"));
                // 自动压缩期间已显著瘦身（远小于未压缩的 38 * 68 字节）
                Assert.True(new FileInfo(walPath).Length < 30L * FileWalOutbox.RecordSize);

                // 压缩后再追加 1 条未提交事件 21，并主动 force 压缩验证最终紧致体积
                wal.Append(MakeRec(21, param1: 888, param2: 210));
                wal.Compact(force: true);
                wal.Flush(flushToDisk: true);
            }

            // 磁盘物理体积精确收敛为 3 条未提交记录（19, 20, 21）
            Assert.Equal(3L * FileWalOutbox.RecordSize, new FileInfo(walPath).Length);

            using (var reopened = new FileWalOutbox(walPath))
            {
                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(new long[] { 19, 20, 21 }, recovered.Select(r => r.EventId).ToArray());
                Assert.Equal(190, recovered[0].Param2);
                Assert.Equal(210, recovered[2].Param2);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileWalOutbox_DualThreshold_PreventsThrashingWhenAllRecordsAreUncommitted()
    {
        var dir = CreateTempDir("file_dual_threshold");
        var walPath = Path.Combine(dir, "outbox.wal");
        try
        {
            using var wal = new FileWalOutbox(
                walPath,
                fsyncOnWrite: false,
                autoCompactThresholdBytes: FileWalOutbox.RecordSize * 5,
                minReclaimableRatio: 0.70);

            for (long id = 1; id <= 10; id++)
            {
                wal.Append(MakeRec(id));
            }
            // 仅提交 1 条：未提交仍占 9/11，不应无意义触发压缩
            wal.MarkCommitted(1);
            Assert.Equal(0, wal.CompactCount);
            Assert.Equal(9, wal.PendingUncommittedCount);

            // 显式 force 压缩应只将 11 条记录浓缩为 9 条，回收 2 * 68 字节
            var reclaimed = wal.Compact(force: true);
            Assert.Equal(2L * FileWalOutbox.RecordSize, reclaimed);
            Assert.Equal(1, wal.CompactCount);

            // 再次 force 压缩因已无死记录且无尾损坏应返回 0，避免空转 IO
            Assert.Equal(0, wal.Compact(force: true));
            Assert.Equal(1, wal.CompactCount);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileWalOutbox_CrashedOrphanTmpAndTornTail_PreservesRecoverTornCount()
    {
        var dir = CreateTempDir("file_orphan_tmp");
        var walPath = Path.Combine(dir, "outbox.wal");
        try
        {
            using (var wal = new FileWalOutbox(walPath))
            {
                wal.Append(MakeRec(1));
                wal.Append(MakeRec(2));
                wal.Append(MakeRec(3));
                wal.MarkCommitted(1);
                wal.Flush();
            }

            // 模拟上次压缩写入了一半的孤儿 .tmp 与主文件尾部 19 字节撕裂
            File.WriteAllBytes(walPath + ".tmp", new byte[] { 1, 2, 3, 4, 5 });
            using (var fs = new FileStream(walPath, FileMode.Append, FileAccess.Write))
            {
                fs.Write(new byte[] { 0x41, 0x58, 9, 9, 9, 9, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 });
            }

            using (var reopened = new FileWalOutbox(walPath))
            {
                Assert.False(File.Exists(walPath + ".tmp"));
                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(1, torn);
                Assert.Equal(new long[] { 2, 3 }, recovered.Select(r => r.EventId).ToArray());

                var reclaimed = reopened.Compact(force: true);
                Assert.Equal(2L * FileWalOutbox.RecordSize, reclaimed);
                Assert.Equal(2L * FileWalOutbox.RecordSize, new FileInfo(walPath).Length);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  方案 A：SegmentedWalOutbox 分段滚动 + 瞬时删段 + 滞留毒丸疏散
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void SegmentedWalOutbox_RolloverAndSealedCommit_ImmediatelyDeletesOldSegments()
    {
        var dir = CreateTempDir("seg_roll_delete");
        try
        {
            using (var wal = new SegmentedWalOutbox(
                dir,
                filePrefix: "game",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4,
                maxRetainedStaleSealedSegments: 4))
            {
                // 写入 10 条横跨第 1、2、3 段
                for (long id = 1; id <= 10; id++)
                {
                    wal.Append(MakeRec(id));
                }

                Assert.True(wal.ActiveSegmentId >= 3);
                Assert.True(File.Exists(Path.Combine(dir, "game-000001.wal")));

                // 提交第 1 段的全部事件（1..4）-> 第 1 段立刻从磁盘 unlink
                for (long id = 1; id <= 4; id++)
                {
                    wal.MarkCommitted(id);
                }

                Assert.False(File.Exists(Path.Combine(dir, "game-000001.wal")));
                Assert.True(wal.DeletedSegmentCount >= 1);
                Assert.True(wal.CompactedBytesReclaimed >= 4L * SegmentedWalOutbox.RecordSize);
                Assert.Equal(6, wal.PendingUncommittedCount);
            }

            // 重启恢复仅扫剩余分段，按严格追加顺序返回 5..10
            using (var recoveredWal = new SegmentedWalOutbox(
                dir,
                filePrefix: "game",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4))
            {
                var uncommitted = recoveredWal.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(new long[] { 5, 6, 7, 8, 9, 10 }, uncommitted.Select(r => r.EventId).ToArray());
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SegmentedWalOutbox_StuckPoisonEventInOldestSegment_EvacuatedDurablyBeforeUnlink()
    {
        var dir = CreateTempDir("seg_poison_evac");
        try
        {
            using (var wal = new SegmentedWalOutbox(
                dir,
                filePrefix: "battle",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4,
                maxRetainedStaleSealedSegments: 2))
            {
                // 第 1 段包含一条长期卡死未提交的毒丸事件 1，以及正常事件 2..4
                wal.Append(MakeRec(1, param1: 999999));
                wal.Append(MakeRec(2));
                wal.Append(MakeRec(3));
                wal.Append(MakeRec(4));
                wal.MarkCommitted(2);
                wal.MarkCommitted(3);
                wal.MarkCommitted(4);

                // 后续产生多段活跃流量，且每段故意留 1 条较晚未提交记录，制造超过 maxRetainedStaleSealedSegments(2) 的封口旧段
                for (long batch = 1; batch <= 6; batch++)
                {
                    long b = batch * 100;
                    wal.Append(MakeRec(b + 1));
                    wal.Append(MakeRec(b + 2));
                    wal.Append(MakeRec(b + 3));
                    wal.Append(MakeRec(b + 4));
                    wal.MarkCommitted(b + 2);
                    wal.MarkCommitted(b + 3);
                    wal.MarkCommitted(b + 4);
                }

                // 第 1 段虽仍包含未提交的事件 1，但已超龄被安全搬迁至活跃新段后再 unlink
                Assert.False(File.Exists(Path.Combine(dir, "battle-000001.wal")));
                Assert.True(wal.EvacuatedRecordCount >= 1);
                Assert.True(wal.SegmentCount <= 4); // 最多保留 1 个活动段 + <= maxRetained 个封口段
            }

            // 重启恢复后毒丸事件 1 与所有滞留未提交事件 100% 保留零丢失（搬迁至尾段的毒丸载荷完好无损）
            using (var reopened = new SegmentedWalOutbox(
                dir,
                filePrefix: "battle",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4,
                maxRetainedStaleSealedSegments: 2))
            {
                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(
                    new long[] { 1, 101, 201, 301, 401, 501, 601 },
                    recovered.Select(r => r.EventId).Order().ToArray());
                Assert.Equal(999999, recovered.Single(r => r.EventId == 1).Param1);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SegmentedWalOutbox_CrashMidEvacuationWithTornTail_DeduplicatesAndTruncatesCleanly()
    {
        var dir = CreateTempDir("seg_crash_evac");
        try
        {
            var seg1 = Path.Combine(dir, "wal-000001.wal");
            var seg2 = Path.Combine(dir, "wal-000002.wal");

            // 段 1 仅包含 Append(10)、Append(11)
            using (var f1 = new FileWalOutbox(seg1))
            {
                f1.Append(MakeRec(10, param1: 42));
                f1.Append(MakeRec(11));
                f1.Flush(true);
            }

            // 模拟迁移了 10、提交了 11 到段 2，但在删除段 1 前宕机并留下 15 字节撕裂尾
            using (var f2 = new FileWalOutbox(seg2))
            {
                f2.MarkCommitted(11);
                f2.Append(MakeRec(10, param1: 42));
                f2.Flush(true);
            }
            using (var fs = new FileStream(seg2, FileMode.Append, FileAccess.Write))
            {
                fs.Write(new byte[] { 0x41, 0x58, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 });
            }

            using var wal = new SegmentedWalOutbox(dir, maxRetainedStaleSealedSegments: 2);
            var uncommitted = wal.RecoverUncommitted(out var torn);

            Assert.Equal(1, torn);
            Assert.Single(uncommitted);
            Assert.Equal(10, uncommitted[0].EventId);
            Assert.Equal(42, uncommitted[0].Param1);
            // 段 1 内的唯一未提交记录已在段 2 落盘且 11 已提交，恢复期顺手回收孤儿空段 1
            Assert.False(File.Exists(seg1));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IWalOutbox_BothImplementations_RespectDisposeGuardAndForceCompact()
    {
        var dir = CreateTempDir("poly_interface");
        try
        {
            var singlePath = Path.Combine(dir, "single.wal");
            var segDir = Path.Combine(dir, "segmented");

            IWalOutbox[] instances =
            [
                new FileWalOutbox(singlePath),
                new SegmentedWalOutbox(segDir, segmentMaxBytes: SegmentedWalOutbox.RecordSize * 2)
            ];

            foreach (var wal in instances)
            {
                wal.Append(MakeRec(1));
                wal.Append(MakeRec(2));
                wal.Append(MakeRec(3));
                wal.MarkCommitted(1);
                wal.MarkCommitted(2);

                Assert.Equal(3, wal.AppendedCount);
                Assert.Equal(2, wal.CommittedCount);
                Assert.Equal(1, wal.PendingUncommittedCount);

                Assert.True(wal.Compact(force: true) > 0);
                Assert.Equal(1, wal.PendingUncommittedCount);

                var left = wal.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Single(left);
                Assert.Equal(3, left[0].EventId);

                wal.Dispose();
                wal.Dispose(); // 二次释放幂等
                Assert.Throws<ObjectDisposedException>(() => wal.Append(MakeRec(4)));
                Assert.Throws<ObjectDisposedException>(() => wal.MarkCommitted(3));
                Assert.Throws<ObjectDisposedException>(() => wal.Compact());
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
