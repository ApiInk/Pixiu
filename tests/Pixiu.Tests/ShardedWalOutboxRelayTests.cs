using System.Collections.Concurrent;
using Pixiu.Persistence;
using Xunit;

namespace Pixiu.Tests;

public sealed class ShardedWalOutboxRelayTests
{
    private sealed class InstrumentedMemoryWal : IWalOutbox
    {
        private readonly Lock _lock = new();
        private readonly List<WalOutboxRecord> _uncommitted = new();
        private long _appended;
        private long _committed;
        private int _recoverCalls;
        private int _flushToDiskCalls;
        private int _markCommittedBatchCalls;
        private bool _disposed;

        public InstrumentedMemoryWal(WalDurabilityMode mode = WalDurabilityMode.GroupCommit)
        {
            DurabilityMode = mode;
        }

        public WalDurabilityMode DurabilityMode { get; }
        public long AppendedCount => Volatile.Read(ref _appended);
        public long CommittedCount => Volatile.Read(ref _committed);
        public int PendingUncommittedCount { get { lock (_lock) return _uncommitted.Count; } }
        public int RecoverCalls => Volatile.Read(ref _recoverCalls);
        public int FlushToDiskCalls => Volatile.Read(ref _flushToDiskCalls);
        public int MarkCommittedBatchCalls => Volatile.Read(ref _markCommittedBatchCalls);
        public bool IsDisposed => Volatile.Read(ref _disposed);

        public void SeedUncommitted(WalOutboxRecord rec)
        {
            lock (_lock)
            {
                _uncommitted.Add(rec);
                _appended++;
            }
        }

        public void Append(in WalOutboxRecord rec)
        {
            lock (_lock)
            {
                _uncommitted.Add(rec);
                Interlocked.Increment(ref _appended);
            }
        }

        public void MarkCommitted(long eventId)
        {
            lock (_lock)
            {
                _uncommitted.RemoveAll(r => r.EventId == eventId);
                Interlocked.Increment(ref _committed);
            }
        }

        public void MarkCommittedBatch(ReadOnlySpan<long> eventIds, out int committedCount)
        {
            Interlocked.Increment(ref _markCommittedBatchCalls);
            committedCount = 0;
            lock (_lock)
            {
                for (var i = 0; i < eventIds.Length; i++)
                {
                    var id = eventIds[i];
                    _uncommitted.RemoveAll(r => r.EventId == id);
                    Interlocked.Increment(ref _committed);
                    committedCount = i + 1;
                }
            }
        }

        public void Flush(bool flushToDisk = false)
        {
            if (flushToDisk)
            {
                Interlocked.Increment(ref _flushToDiskCalls);
            }
        }

        public List<WalOutboxRecord> RecoverUncommitted(out int corruptedTailRecordsIgnored)
        {
            Interlocked.Increment(ref _recoverCalls);
            corruptedTailRecordsIgnored = 0;
            lock (_lock)
            {
                return new List<WalOutboxRecord>(_uncommitted);
            }
        }

        public long Compact(bool force = false) => 0;

        public void Dispose()
        {
            Volatile.Write(ref _disposed, true);
        }
    }

    private static WalOutboxRecord MakeRecord(long eventId, long sceneId, long actorId = 1) =>
        new(eventId, Kind: 1, SceneId: sceneId, TimestampMs: 1_700_000_000_000L + eventId,
            ActorKind: 1, ActorId: actorId, TargetKind: 2, TargetId: 99, Param1: 10, Param2: 20);

    [Fact]
    public async Task MultiShard_DeliversConcurrentlyWithoutHeadOfLineBlocking()
    {
        using var wal = new InstrumentedMemoryWal(WalDurabilityMode.ProcessCrashSafe);
        var stalledSceneEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStalledScene = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherScenesCommitted = 0;
        var allOtherDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var relay = new WalOutboxRelay(
            wal,
            async (key, batch, ct) =>
            {
                if (key == 100) // shard 100 % 8 == 4
                {
                    stalledSceneEntered.TrySetResult();
                    await releaseStalledScene.Task.WaitAsync(ct);
                }
                else
                {
                    if (Interlocked.Add(ref otherScenesCommitted, batch.Count) >= 7)
                    {
                        allOtherDone.TrySetResult();
                    }
                }

                var ids = new long[batch.Count];
                for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].EventId;
                return ids;
            },
            new WalOutboxRelayOptions
            {
                DeliveryShardCount = 8,
                MaxEventsPerSecond = 0,
                MaxBatchSize = 64,
            });

        relay.Start();
        Assert.Equal(8, relay.DeliveryShardCount);

        // 先投放阻塞分片（scene 100）
        relay.Publish(MakeRecord(1, sceneId: 100));
        await stalledSceneEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 再投放另外 7 个不同分片（scene 101..107）
        for (var i = 1; i <= 7; i++)
        {
            relay.Publish(MakeRecord(10 + i, sceneId: 100 + i));
        }

        // 即使 scene 100 仍阻塞，另外 7 个分片必须并发完成投递
        await allOtherDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(7, Volatile.Read(ref otherScenesCommitted));
        Assert.Equal(1, relay.PendingCount);

        // 放行 scene 100，全部排空
        releaseStalledScene.TrySetResult();
        Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, relay.PendingCount);
        Assert.Equal(8, relay.TotalEventsCommitted);
        Assert.Equal(1, wal.RecoverCalls);
    }

    [Fact]
    public async Task MultiShard_CustomShardKeySelector_PreservesStrictFifoOnRetry()
    {
        using var wal = new InstrumentedMemoryWal(WalDurabilityMode.ProcessCrashSafe);
        var deliveredByActor = new ConcurrentDictionary<long, List<long>>();
        var failOnceForActor1 = 1;

        await using var relay = new WalOutboxRelay(
            wal,
            (shardKey, batch, _) =>
            {
                if (shardKey == 1 && Interlocked.Exchange(ref failOnceForActor1, 0) == 1)
                {
                    throw new InvalidOperationException("transient downstream error on actor 1");
                }

                var list = deliveredByActor.GetOrAdd(shardKey, _ => new List<long>());
                var ids = new long[batch.Count];
                lock (list)
                {
                    for (var i = 0; i < batch.Count; i++)
                    {
                        list.Add(batch[i].EventId);
                        ids[i] = batch[i].EventId;
                    }
                }
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions
            {
                DeliveryShardCount = 4,
                ShardKeySelector = static r => r.ActorId,
                MaxBatchSize = 2,
                MaxEventsPerSecond = 0,
                InitialBackoffMs = 15,
                MaxBackoffMs = 50,
            });

        relay.Start();

        long nextId = 1;
        for (var round = 0; round < 10; round++)
        {
            for (long actor = 1; actor <= 8; actor++)
            {
                // 故意让 SceneId 每次变化，验证按 ActorId 保序而非 SceneId
                relay.Publish(MakeRecord(nextId++, sceneId: 1000 + round, actorId: actor));
            }
        }

        Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(80, relay.TotalEventsCommitted);
        Assert.Equal(1, relay.TotalFailures);
        Assert.Equal(0, relay.ConsecutiveFailures);

        for (long actor = 1; actor <= 8; actor++)
        {
            Assert.True(deliveredByActor.TryGetValue(actor, out var ids));
            Assert.Equal(10, ids.Count);
            for (var i = 1; i < ids.Count; i++)
            {
                Assert.True(ids[i] > ids[i - 1], $"Actor {actor} out-of-order: {ids[i - 1]} -> {ids[i]}");
            }
        }
    }

    [Fact]
    public async Task MultiShard_RecoversOnceAndRoutesToShards()
    {
        using var wal = new InstrumentedMemoryWal(WalDurabilityMode.ProcessCrashSafe);
        for (var i = 1; i <= 32; i++)
        {
            wal.SeedUncommitted(MakeRecord(i, sceneId: 2000 + (i % 8)));
        }

        await using var relay = new WalOutboxRelay(
            wal,
            (_, batch, _) =>
            {
                var ids = new long[batch.Count];
                for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].EventId;
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions
            {
                DeliveryShardCount = 8,
                MaxEventsPerSecond = 0,
            });

        relay.Start();
        Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, wal.RecoverCalls);
        Assert.Equal(32, relay.TotalRecovered);
        Assert.Equal(32, relay.TotalEventsCommitted);
        Assert.Equal(0, relay.PendingCount);

        var shardMetrics = relay.GetShardMetrics();
        Assert.Equal(8, shardMetrics.Length);
        long shardCommittedSum = 0;
        foreach (var sm in shardMetrics)
        {
            Assert.Equal(0, sm.PendingCount);
            Assert.True(sm.TotalEventsCommitted > 0);
            shardCommittedSum += sm.TotalEventsCommitted;
        }
        Assert.Equal(32, shardCommittedSum);
    }

    [Fact]
    public async Task GroupCommitFsyncOwner_ExternalSkipsPerBatchFsync_WhileAutoPerformsFsync()
    {
        // 1. External: 即使底层 WAL 是 GroupCommit，Relay 也不应触发每批 fsync
        using var walExternal = new InstrumentedMemoryWal(WalDurabilityMode.GroupCommit);
        await using (var relayExternal = new WalOutboxRelay(
            walExternal,
            (_, batch, _) =>
            {
                var ids = new long[batch.Count];
                for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].EventId;
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions
            {
                DeliveryShardCount = 4,
                GroupCommitFsyncOwner = WalGroupCommitFsyncOwner.External,
                MaxEventsPerSecond = 0,
            }))
        {
            relayExternal.Start();
            for (var i = 1; i <= 16; i++)
            {
                relayExternal.Publish(MakeRecord(i, sceneId: 100 + i));
            }

            Assert.True(await relayExternal.DrainAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, walExternal.FlushToDiskCalls);
            Assert.True(walExternal.MarkCommittedBatchCalls > 0);
        }

        // 2. Auto: GroupCommit 模式下保持向后兼容，自动执行每批前后 fsync
        using var walAuto = new InstrumentedMemoryWal(WalDurabilityMode.GroupCommit);
        await using (var relayAuto = new WalOutboxRelay(
            walAuto,
            (_, batch, _) =>
            {
                var ids = new long[batch.Count];
                for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].EventId;
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions
            {
                DeliveryShardCount = 2,
                GroupCommitFsyncOwner = WalGroupCommitFsyncOwner.Auto,
                MaxEventsPerSecond = 0,
            }))
        {
            relayAuto.Start();
            relayAuto.Publish(MakeRecord(1, sceneId: 1));
            Assert.True(await relayAuto.DrainAsync(TimeSpan.FromSeconds(5)));
            Assert.True(walAuto.FlushToDiskCalls >= 2);
        }
    }

    [Fact]
    public async Task SegmentedWalOutbox_MarkCommittedBatch_WithShardedRelayAndDisposeWal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu-sharded-wal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var wal = new SegmentedWalOutbox(
                tempDir,
                WalDurabilityMode.GroupCommit,
                filePrefix: "sharded",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 16);

            await using (var relay = new WalOutboxRelay(
                wal,
                (_, batch, _) =>
                {
                    var ids = new long[batch.Count];
                    for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].EventId;
                    return ValueTask.FromResult(ids);
                },
                new WalOutboxRelayOptions
                {
                    DeliveryShardCount = 4,
                    GroupCommitFsyncOwner = WalGroupCommitFsyncOwner.External,
                    DisposeWalOnDispose = true,
                    MaxBatchSize = 32,
                    MaxEventsPerSecond = 0,
                }))
            {
                relay.Start();
                var batch = new WalOutboxRecord[120];
                for (var i = 0; i < batch.Length; i++)
                {
                    batch[i] = MakeRecord(i + 1, sceneId: 3000 + (i % 8));
                    wal.Append(in batch[i]);
                }
                wal.Flush(flushToDisk: true);
                relay.EnqueueBatch(batch);

                Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(120, relay.TotalEventsCommitted);
                Assert.Equal(0, wal.PendingUncommittedCount);
                Assert.True(wal.DeletedSegmentCount > 0, "Old sealed segments should be reclaimed after MarkCommittedBatch.");
            }

            // 验证 DisposeWalOnDispose=true 已释放 WAL，且重新打开后无未提交残留
            using var reopened = new SegmentedWalOutbox(tempDir, WalDurabilityMode.GroupCommit, filePrefix: "sharded");
            var remaining = reopened.RecoverUncommitted(out var corruptedTail);
            Assert.Empty(remaining);
            Assert.Equal(0, corruptedTail);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
