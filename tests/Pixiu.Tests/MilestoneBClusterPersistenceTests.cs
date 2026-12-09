using System.Net;
using Pixiu.Cluster;
using Pixiu.InternalRpc;
using Pixiu.Persistence;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class MilestoneBClusterPersistenceTests
{
    [Fact]
    public async Task InternalRpc_HeartbeatAndAutoReconnect_RecoversCleanlyAfterServerRestart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        static async ValueTask EchoHandler(InternalRpcConnection conn, PooledInternalFrame frame)
        {
            using (frame)
            {
                if (frame.Kind == InternalFrameKind.RpcRequest)
                {
                    await conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId, frame.MessageId, frame.RoleId, frame.SceneId, frame.PayloadSpan, flags: 1);
                }
            }
        }

        // 1. Start server #1 on ephemeral port
        var server1 = new InternalRpcServer(new IPEndPoint(IPAddress.Loopback, 0), EchoHandler);
        server1.Start();
        var ep = server1.BoundEndPoint!;

        var reconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new InternalRpcClient(
            "gw-resilient",
            ep,
            (_, f) => { f.Dispose(); return ValueTask.CompletedTask; },
            autoReconnect: true,
            heartbeatIntervalMs: 100,
            heartbeatTimeoutMs: 400,
            initialReconnectDelayMs: 50,
            maxReconnectDelayMs: 200,
            onReconnected: _ => reconnectedTcs.TrySetResult(true));

        await client.ConnectAsync(cts.Token);

        // Wait for at least 1 heartbeat Pong RTT sample
        for (var i = 0; i < 20 && (client.Connection?.LastRttMs ?? 0) <= 0; i++)
        {
            await Task.Delay(30, cts.Token);
        }
        Assert.True(client.Connection!.LastRttMs > 0);

        // 2. Kill server #1 (simulating Battle node crash/restart) and start server #2 on same endpoint
        await server1.DisposeAsync();
        await using var server2 = new InternalRpcServer(ep, EchoHandler);
        server2.Start();

        // 3. Client MUST auto-reconnect with exponential backoff and execute RPC seamlessly!
        Assert.True(await reconnectedTcs.Task.WaitAsync(cts.Token));
        Assert.True(client.ReconnectCount >= 1);
        Assert.True(client.IsConnected);

        using var reply = await client.Connection!.CallRpcAsync(99, 1001, 2001, new byte[] { 7, 8, 9 }, 2000, cts.Token);
        Assert.Equal((byte)1, reply.Flags);
        Assert.Equal(new byte[] { 7, 8, 9 }, reply.PayloadSpan.ToArray());
    }

    private sealed class MockHandoffEnv(bool failTargetAdmit) : ISceneHandoffParticipant, IGatewayRouteSwitcher
    {
        public bool SourceFrozen { get; private set; }
        public bool SourceDeparted { get; private set; }
        public bool TargetAdmitted { get; private set; }
        public int CurrentRouteVersion { get; set; } = 1;

        public ValueTask<bool> FreezePlayerAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            SourceFrozen = true;
            return ValueTask.FromResult(true);
        }

        public ValueTask<ReadOnlyMemory<byte>?> CapturePlayerSnapshotAsync(string nodeId, long sceneId, long roleId, CancellationToken ct) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 1, 2, 3, 4 });

        public ValueTask<bool> AdmitPlayerSnapshotAsync(string nodeId, long sceneId, long roleId, ReadOnlyMemory<byte> snapshot, int newRouteVersion, CancellationToken ct)
        {
            if (failTargetAdmit) return ValueTask.FromResult(false);
            TargetAdmitted = true;
            return ValueTask.FromResult(true);
        }

        public ValueTask CommitDepartureAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            SourceDeparted = true;
            SourceFrozen = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask RollbackFreezeAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            SourceFrozen = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> TrySwitchRouteAsync(long roleId, string targetBattleNodeId, long targetSceneId, string targetSceneKey, int expectedRouteVersion, CancellationToken ct)
        {
            if (CurrentRouteVersion != expectedRouteVersion) return ValueTask.FromResult(-1);
            CurrentRouteVersion++;
            return ValueTask.FromResult(CurrentRouteVersion);
        }
    }

    [Fact]
    public async Task Cluster_NodeRegistryLeastLoaded_SceneEpochCas_AndSceneHandoffRollback()
    {
        var registry = new InMemoryNodeRegistry();
        var now = 100_000L;
        registry.UpsertHeartbeat(new ClusterNodeInfo("battle-1", ClusterNodeRole.Battle, "10.0.0.1", 21001, ClusterNodeStatus.Healthy, 65.0, 12.0, 1500, 3, now));
        registry.UpsertHeartbeat(new ClusterNodeInfo("battle-2", ClusterNodeRole.Battle, "10.0.0.2", 21001, ClusterNodeStatus.Healthy, 18.0, 3.0, 400, 1, now));
        registry.UpsertHeartbeat(new ClusterNodeInfo("battle-3", ClusterNodeRole.Battle, "10.0.0.3", 21001, ClusterNodeStatus.Draining, 2.0, 1.0, 0, 0, now));

        // Least loaded skips Draining battle-3 and selects battle-2 over overloaded battle-1
        var best = registry.SelectLeastLoadedNode(ClusterNodeRole.Battle);
        Assert.NotNull(best);
        Assert.Equal("battle-2", best!.NodeId);

        // Stale node eviction
        var evicted = registry.EvictStaleNodes(now + 20_000, staleTimeoutMs: 10_000);
        Assert.Equal(3, evicted.Count);

        // SceneDirectory CAS epoch fencing
        var dir = new InMemorySceneDirectory();
        Assert.True(dir.TryRegisterScene(1001, "map:1:1", "battle-1", out var entry));
        Assert.Equal(1, entry!.OwnerEpoch);
        Assert.False(dir.TryTransferScene(1001, "battle-2", expectedEpoch: 99, out _)); // stale epoch rejected
        Assert.True(dir.TryTransferScene(1001, "battle-2", expectedEpoch: 1, out var moved));
        Assert.Equal(2, moved!.OwnerEpoch);
        Assert.Equal("battle-2", moved.BattleNodeId);

        // SceneHandoff happy path
        var okEnv = new MockHandoffEnv(failTargetAdmit: false);
        var coordOk = new SceneHandoffCoordinator(okEnv, okEnv);
        var okRes = await coordOk.ExecuteHandoffAsync(9001, "battle-1", 1001, "battle-2", 1002, "map:2:1", expectedRouteVersion: 1);
        Assert.True(okRes.IsSuccess);
        Assert.Equal(2, okRes.NewRouteVersion);
        Assert.True(okEnv.TargetAdmitted);
        Assert.True(okEnv.SourceDeparted);
        Assert.False(okEnv.SourceFrozen);

        // SceneHandoff rollback on target rejection -> source MUST be unfrozen!
        var failEnv = new MockHandoffEnv(failTargetAdmit: true);
        var coordFail = new SceneHandoffCoordinator(failEnv, failEnv);
        var failRes = await coordFail.ExecuteHandoffAsync(9001, "battle-1", 1001, "battle-2", 1002, "map:2:1", expectedRouteVersion: 1);
        Assert.Equal(HandoffOutcome.TargetAdmitFailed, failRes.Outcome);
        Assert.False(failEnv.SourceFrozen);
    }

    private sealed class MockBatchBackend : IBatchStorageBackend<long, string>
    {
        public int Calls { get; private set; }
        public Dictionary<long, (string State, long Version)> Persisted { get; } = new();
        public int FailFirstNCalls { get; set; }

        public ValueTask<StorageWriteStatus[]> SaveBatchAsync(
            IReadOnlyList<VersionedMutation<long, string>> batch,
            CancellationToken ct)
        {
            Calls++;
            var statuses = new StorageWriteStatus[batch.Count];
            if (Calls <= FailFirstNCalls)
            {
                Array.Fill(statuses, StorageWriteStatus.TransientError);
                return ValueTask.FromResult(statuses);
            }

            for (var i = 0; i < batch.Count; i++)
            {
                Persisted[batch[i].Key] = (batch[i].Snapshot, batch[i].Version);
                statuses[i] = StorageWriteStatus.Ok;
            }
            return ValueTask.FromResult(statuses);
        }
    }

    [Fact]
    public async Task Persistence_WriteBehindCoalescing_FencingCas_AndWalTornTailRecovery()
    {
        // 1. Write-Behind dirty coalescing + fencing guard + transient retry + graceful drain
        var backend = new MockBatchBackend { FailFirstNCalls = 1 };
        await using var store = new WriteBehindStore<long, string>(backend, flushIntervalMs: 5000, maxRetries: 3);

        for (var v = 1; v <= 50; v++)
        {
            Assert.True(store.MarkDirty(1001, $"state-v{v}", version: v, fencingEpoch: 2));
        }
        // Stale fencing epoch MUST be rejected in-memory!
        Assert.False(store.MarkDirty(1001, "stale-split-brain", version: 999, fencingEpoch: 1));

        await store.FlushNowAsync(); // Call #1 -> transient error -> re-queued for retry
        Assert.Equal(1, store.GetMetrics().TotalRetries);
        await store.DrainAsync();    // Call #2 -> succeeds!

        var m = store.GetMetrics();
        Assert.Equal(0, m.PendingDirtyCount);
        Assert.Equal(49, m.TotalCoalescedOverwrites);
        Assert.Equal(1, m.TotalItemsPersisted);
        Assert.Equal(("state-v50", 50L), backend.Persisted[1001]);

        // 2. Crash-Safe Binary WAL Outbox + Torn Tail Recovery + Exact-Once IdempotencyLedger
        var tempWal = Path.Combine(Path.GetTempPath(), $"pixiu_wal_test_{Guid.NewGuid():N}.wal");
        try
        {
            using (var wal = new FileWalOutbox(tempWal, fsyncOnWrite: false))
            {
                for (long id = 1; id <= 10; id++)
                {
                    wal.Append(new WalOutboxRecord(id, 1, 2001, 1000 + id, 1, 9001, 2, 50000 + id, 100, 0));
                }
                for (long id = 1; id <= 4; id++)
                {
                    wal.MarkCommitted(id);
                }
                wal.Flush();
            }

            // Simulate power-loss torn tail write (19 corrupted garbage bytes at EOF)
            await using (var fs = new FileStream(tempWal, FileMode.Append, FileAccess.Write))
            {
                fs.Write(new byte[] { 0x41, 0x58, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 });
            }

            using (var recoveredWal = new FileWalOutbox(tempWal))
            {
                var uncommitted = recoveredWal.RecoverUncommitted(out var tornIgnored);
                Assert.Equal(1, tornIgnored);
                Assert.Equal(6, uncommitted.Count);
                Assert.Equal(new long[] { 5, 6, 7, 8, 9, 10 }, uncommitted.Select(r => r.EventId).ToArray());

                // Exact-once idempotency replay check
                var ledger = new IdempotencyLedger(capacity: 128);
                var processedFirstPass = uncommitted.Count(r => ledger.TryMarkProcessed(r.EventId));
                var processedSecondPass = uncommitted.Count(r => ledger.TryMarkProcessed(r.EventId));
                Assert.Equal(6, processedFirstPass);
                Assert.Equal(0, processedSecondPass);
            }
        }
        finally
        {
            if (File.Exists(tempWal)) File.Delete(tempWal);
        }
    }
}
