using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Hosting;
using Pixiu.Algorithms.Id;
using Pixiu.AOI;
using Pixiu.Cluster;
using Pixiu.Config;
using Pixiu.InternalRpc;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Xunit;

namespace Pixiu.Tests.Cluster;

/// <summary>
/// 进程内确定性 TCP 混沌故障注入代理（对标 Toxiproxy 核心能力，无需外部守护进程即可在 <c>dotnet test</c> 中精确注入黑洞分区、半开断流与高抖动延迟）。
/// </summary>
internal sealed class DeterministicTcpChaosProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _upstream;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<TcpClient> _openSockets = [];
    private readonly Task _acceptLoop;

    private volatile bool _blackholePartitioned;
    private int _injectedLatencyMs;

    public IPEndPoint ProxyEndPoint { get; }

    public DeterministicTcpChaosProxy(IPEndPoint upstream)
    {
        _upstream = upstream;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ProxyEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>开启或恢复黑洞网络分区（为 true 时丢弃全部转发字节而不发送 FIN/RST，模拟真实交换机黑洞挂起；或可选强制切断现存连接）。</summary>
    public void SetPartition(bool partitioned, bool severActiveSockets = false)
    {
        _blackholePartitioned = partitioned;
        if (severActiveSockets)
        {
            foreach (var sock in _openSockets)
            {
                try { sock.Client.Close(0); } catch { }
                try { sock.Dispose(); } catch { }
            }
        }
    }

    public void SetLatencyMs(int latencyMs) => Volatile.Write(ref _injectedLatencyMs, Math.Max(0, latencyMs));

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient down;
            try
            {
                down = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            if (_blackholePartitioned)
            {
                // 分区期间接受连接但不转发（模拟 SYN 后黑洞超时）或直接丢弃
                _openSockets.Add(down);
                continue;
            }

            _ = Task.Run(() => PumpBidirectionalAsync(down, ct), ct);
        }
    }

    private async Task PumpBidirectionalAsync(TcpClient down, CancellationToken ct)
    {
        _openSockets.Add(down);
        var up = new TcpClient();
        _openSockets.Add(up);
        try
        {
            down.NoDelay = true;
            await up.ConnectAsync(_upstream.Address, _upstream.Port, ct).ConfigureAwait(false);
            up.NoDelay = true;

            var upStream = up.GetStream();
            var downStream = down.GetStream();

            var t1 = PumpOneWayAsync(downStream, upStream, ct);
            var t2 = PumpOneWayAsync(upStream, downStream, ct);
            await Task.WhenAny(t1, t2).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            try { down.Dispose(); } catch { }
            try { up.Dispose(); } catch { }
        }
    }

    private async Task PumpOneWayAsync(NetworkStream src, NetworkStream dst, CancellationToken ct)
    {
        var buf = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            var n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;

            if (_blackholePartitioned)
            {
                // 黑洞模式：吞掉数据包不向对端转发，模拟半开分区挂起
                continue;
            }

            var delay = Volatile.Read(ref _injectedLatencyMs);
            if (delay > 0)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            if (_blackholePartitioned) continue;
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener.Stop(); } catch { }
        foreach (var sock in _openSockets)
        {
            try { sock.Dispose(); } catch { }
        }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}

public sealed class ClusterChaosAndAoiTests
{
    [Fact]
    public void DualRingGridAoi_NonPlayerObservers_OverlappingIds_AndMapSpreadZeroZeroGcSteadyState()
    {
        var aoi = new DualRingGridAoi(cellSize: 500f, enterRadius: 1000f, leaveBuffer: 200f);
        var diff = new AoiDiff();

        // 同一数值 Id = 1 同时用于 Player、Npc（哨兵观察者）和 Monster（精英警戒观察者），验证绝无键冲突
        var player1 = new AoiEntityKey(EntityKind.Player, 1);
        var npcSentinel1 = new AoiEntityKey(EntityKind.Npc, 1);
        var monsterBoss1 = new AoiEntityKey(EntityKind.Monster, 1);
        var dropLoot1 = new AoiEntityKey(EntityKind.Drop, 1);

        aoi.AddEntity(player1, 0f, 0f, isObserver: true, diff);
        diff.Clear();

        aoi.AddEntity(npcSentinel1, 300f, 0f, isObserver: true, diff);
        // 双向互见：Player(1) 看见 Npc(1)，且 Npc(1) 作为非玩家观察者同样收到看见 Player(1) 的 Enter 事件！
        Assert.Equal(2, diff.Enters.Count);
        Assert.Contains(diff.Enters, e => e.Observer == player1 && e.Target == npcSentinel1);
        Assert.Contains(diff.Enters, e => e.Observer == npcSentinel1 && e.Target == player1 && e.ObserverKind == EntityKind.Npc);
        Assert.True(aoi.AreMutuallyVisible(player1, npcSentinel1));

        diff.Clear();
        aoi.AddEntity(monsterBoss1, 400f, 0f, isObserver: true, diff);
        aoi.AddEntity(dropLoot1, 200f, 0f, isObserver: false, diff);

        // 验证非玩家观察者可独立拷贝其视野列表
        var npcVisible = new List<AoiEntityKey>();
        aoi.CopyVisibleTargetsOf(npcSentinel1, npcVisible);
        Assert.Equal(3, npcVisible.Count);
        Assert.Contains(player1, npcVisible);
        Assert.Contains(monsterBoss1, npcVisible);
        Assert.Contains(dropLoot1, npcVisible);

        // 验证 CopyObserversOf 仅输出玩家 RoleId（防止 Npc/Monster 的 Id=1 混入网关玩家推送列表），而 CopyObserverKeysOf 输出完整观察者复合键
        var playerObserversOnly = new List<long>();
        aoi.CopyObserversOf(dropLoot1, playerObserversOnly);
        Assert.Single(playerObserversOnly);
        Assert.Equal(1L, playerObserversOnly[0]);

        var allObserverKeys = new List<AoiEntityKey>();
        aoi.CopyObserverKeysOf(dropLoot1, allObserverKeys);
        Assert.Equal(3, allObserverKeys.Count);
        Assert.Contains(player1, allObserverKeys);
        Assert.Contains(npcSentinel1, allObserverKeys);
        Assert.Contains(monsterBoss1, allObserverKeys);

        // 验证隐身与移出外环时，非玩家观察者同样准确收到 Leave 事件（含正确的 ObserverKind）
        diff.Clear();
        aoi.SetHidden(player1, hidden: true, diff);
        Assert.Equal(2, diff.Leaves.Count);
        Assert.Contains(diff.Leaves, e => e.Observer == npcSentinel1 && e.Target == player1);
        Assert.Contains(diff.Leaves, e => e.Observer == monsterBoss1 && e.Target == player1);

        diff.Clear();
        aoi.SetHidden(player1, hidden: false, diff);
        Assert.Equal(2, diff.Enters.Count);

        diff.Clear();
        aoi.UpdatePosition(dropLoot1, 5000f, 5000f, diff);
        Assert.Equal(3, diff.Leaves.Count);
        Assert.Contains(diff.Leaves, e => e.Observer == player1 && e.Target == dropLoot1);
        Assert.Contains(diff.Leaves, e => e.Observer == npcSentinel1 && e.Target == dropLoot1);
        Assert.Contains(diff.Leaves, e => e.Observer == monsterBoss1 && e.Target == dropLoot1);

        // mapSpread = 0 极限高密度同屏（150 个全量观察者重叠在同一网格单元内反复微移）稳态 0 GC 验证
        var denseAoi = new DualRingGridAoi(cellSize: 1500f, enterRadius: 6000f, leaveBuffer: 1000f);
        var denseDiff = new AoiDiff();
        const int denseCount = 150;
        for (var i = 1; i <= denseCount; i++)
        {
            var kind = (i % 3) == 0 ? EntityKind.Npc : EntityKind.Player;
            denseAoi.AddEntity(new AoiEntityKey(kind, i), 0f, 0f, isObserver: true, denseDiff);
            denseDiff.Clear();
        }

        // 热身一轮
        for (var i = 1; i <= denseCount; i++)
        {
            var kind = (i % 3) == 0 ? EntityKind.Npc : EntityKind.Player;
            denseAoi.UpdatePosition(new AoiEntityKey(kind, i), 5f, 5f, denseDiff);
        }

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i <= denseCount; i++)
        {
            var kind = (i % 3) == 0 ? EntityKind.Npc : EntityKind.Player;
            denseAoi.UpdatePosition(new AoiEntityKey(kind, i), 10f, 10f, denseDiff);
        }
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);
    }

    [Fact]
    public async Task SceneHandoffCoordinator_FivePhaseFaultInjectionMatrix_NeverClonesOrCorruptsCommitPoint()
    {
        // 场景 A: Phase 3 (Admit) 已在目标服建好实体，Phase 4 (TrySwitchRouteAsync) 网关网络超时抛异常
        // 期望：目标服预建实体必须被 CommitDepartureAsync 清除，源服解冻，绝不出现双服同时存在该玩家的“克隆人”漏洞！
        var harnessA = new HandoffFaultHarness(initialNode: "battle-1", initialScene: 101, initialRouteVer: 5)
        {
            ThrowOnRouteSwitch = true,
        };
        var coordA = new SceneHandoffCoordinator(harnessA, harnessA);
        var resA = await coordA.ExecuteHandoffAsync(8801, "battle-1", 101, "battle-2", 202, "raid:2", expectedRouteVersion: 5);

        Assert.False(resA.IsSuccess);
        Assert.Equal(HandoffOutcome.RouteSwitchConflict, resA.Outcome);
        Assert.True(harnessA.HasActiveUnfrozenPlayer("battle-1", 101, 8801));
        Assert.False(harnessA.HasAnyPlayerEntity("battle-2", 202, 8801)); // 目标预建实体已被干净撤销！
        Assert.Equal(1, harnessA.CountTotalEntitiesAcrossCluster(8801));

        // 场景 B: Phase 4 (TrySwitchRouteAsync) 网关 CAS 路由切换已成功达成提交点 (v5 -> v6)，
        // 紧接着 Phase 5 源战斗节点因网络分区/宕机导致 CommitDepartureAsync 抛出 TimeoutException！
        // 期望：协调器必须返回 Succeeded (v6)，触发孤儿清理告警回调，且绝对不能调用 RollbackFreezeAsync 解冻源节点旧实体！
        long reportedOrphanRole = 0;
        string? reportedOrphanNode = null;
        var harnessB = new HandoffFaultHarness(initialNode: "battle-1", initialScene: 101, initialRouteVer: 5)
        {
            ThrowOnSourceCommitDeparture = true,
        };
        var coordB = new SceneHandoffCoordinator(
            harnessB,
            harnessB,
            onPostCommitCleanupFailed: (rId, nodeId, _, _) =>
            {
                reportedOrphanRole = rId;
                reportedOrphanNode = nodeId;
            });

        var resB = await coordB.ExecuteHandoffAsync(8801, "battle-1", 101, "battle-2", 202, "raid:2", expectedRouteVersion: 5);
        Assert.True(resB.IsSuccess);
        Assert.Equal(6, resB.NewRouteVersion);
        Assert.Equal(1L, coordB.PostCommitCleanupFailures);
        Assert.Equal(8801L, reportedOrphanRole);
        Assert.Equal("battle-1", reportedOrphanNode);
        Assert.Equal(0, harnessB.RollbackFreezeCalls); // 绝对禁止解冻源节点旧实体！
        Assert.True(harnessB.HasActiveUnfrozenPlayer("battle-2", 202, 8801));
        Assert.True(harnessB.IsPlayerFrozenOnNode("battle-1", 101, 8801)); // 源节点残留仍处于冻结隔离态，无法接受任何输入或变更资产

        // 场景 C: 两个并发切服请求同时闯入 Phase 4 竞争同一 expectedRouteVersion=10 -> 严格只有一个成功，败者目标服预建实体被自动清理
        var phase4Barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivedAtPhase4 = 0;
        var harnessC = new HandoffFaultHarness(
            initialNode: "battle-1",
            initialScene: 101,
            initialRouteVer: 10,
            allowConcurrentFreezeForRaceTest: true,
            beforeRouteSwitchHook: async () =>
            {
                if (Interlocked.Increment(ref arrivedAtPhase4) >= 2)
                {
                    phase4Barrier.TrySetResult();
                }
                await phase4Barrier.Task.WaitAsync(TimeSpan.FromSeconds(3));
            });
        var coordC = new SceneHandoffCoordinator(harnessC, harnessC);
        var t1 = Task.Run(() => coordC.ExecuteHandoffAsync(9901, "battle-1", 101, "battle-2", 202, "map:2", expectedRouteVersion: 10).AsTask());
        var t2 = Task.Run(() => coordC.ExecuteHandoffAsync(9901, "battle-1", 101, "battle-3", 303, "map:3", expectedRouteVersion: 10).AsTask());
        var outcomes = await Task.WhenAll(t1, t2);

        Assert.Equal(1, outcomes.Count(o => o.IsSuccess));
        Assert.Equal(1, outcomes.Count(o => o.Outcome == HandoffOutcome.RouteSwitchConflict));
        Assert.Equal(1, harnessC.CountTotalEntitiesAcrossCluster(9901));
    }

    [Fact]
    public async Task SnowflakeWorkerIdLease_ConflictDetection_PartitionFencing_AndQuarantineCooldownZeroCollisions()
    {
        long simulatedNowMs = 1_750_000_000_000L;
        // 设定 10,000ms 失联隔离冷却窗口（大于 MaxClockBackwardMs 5000 + MaxLogicalBorrowMs 1000）
        var leaseMgr = new InMemoryWorkerIdLeaseManager(quarantineCooldownMs: 10_000, clockMsProvider: () => Interlocked.Read(ref simulatedNowMs));

        // 1. 静态指定 WorkerId=7 启动冲突检测（strictPreferred: true）
        await using var genNodeA = await LeasedSnowflakeIdGenerator.AcquireAsync(
            leaseMgr,
            nodeId: "battle-node-a",
            ttlMs: 5_000,
            autoRenew: false,
            preferredWorkerId: 7,
            strictPreferred: true,
            clockMsProvider: () => Interlocked.Read(ref simulatedNowMs));
        Assert.Equal(7, genNodeA.WorkerId);

        // 另一节点配置了相同静态 WorkerId=7 时，启动立即抛异常拒绝，彻底消灭手工配置撞号隐患
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LeasedSnowflakeIdGenerator.AcquireAsync(
                leaseMgr,
                nodeId: "battle-node-b-misconfigured",
                ttlMs: 5_000,
                autoRenew: false,
                preferredWorkerId: 7,
                strictPreferred: true,
                clockMsProvider: () => Interlocked.Read(ref simulatedNowMs)));

        // 2. 自动分配模式下所有节点获得互不冲突的 WorkerId，并发生成 20,000 个 ID 零重复
        await using var genAuto1 = await LeasedSnowflakeIdGenerator.AcquireAsync(
            leaseMgr, "auto-node-1", SnowflakeOptions.CreateJsSafe53(0), ttlMs: 5_000, autoRenew: false,
            clockMsProvider: () => Interlocked.Read(ref simulatedNowMs));
        await using var genAuto2 = await LeasedSnowflakeIdGenerator.AcquireAsync(
            leaseMgr, "auto-node-2", SnowflakeOptions.CreateJsSafe53(0), ttlMs: 5_000, autoRenew: false,
            clockMsProvider: () => Interlocked.Read(ref simulatedNowMs));
        Assert.NotEqual(genNodeA.WorkerId, genAuto1.WorkerId);
        Assert.NotEqual(genAuto1.WorkerId, genAuto2.WorkerId);

        var seenIds = new HashSet<long>(25_000);
        for (var i = 0; i < 10_000; i++)
        {
            Assert.True(seenIds.Add(genNodeA.NextId()));
            Assert.True(seenIds.Add(genAuto1.NextId()));
        }

        // 3. 模拟 battle-node-a 发生网络分区导致租约到期（推进时钟 +6,000ms > ttl 5,000ms）
        Interlocked.Add(ref simulatedNowMs, 6_000);

        // 分区中的 battle-node-a 本地试图继续发号时，无锁围栏立即熔断抛出 InvalidOperationException！
        Assert.Throws<InvalidOperationException>(() => genNodeA.NextId());

        // 4. 此时刚过期 1,000ms（仍在 10,000ms 隔离冷却期内）：即使池中只剩 WorkerId=7，新节点 battle-node-c 也绝不能提前拿到槽位 7！
        var singleSlotLease = await leaseMgr.TryAcquireLeaseAsync("battle-node-c", maxWorkerId: 7, ttlMs: 5_000, preferredWorkerId: 7, strictPreferred: true);
        Assert.Null(singleSlotLease);

        // 5. 推进时钟越过 10,000ms 冷却隔离窗口后，槽位 7 安全解封复用，且旧节点迟到的旧 Epoch 续租被永久拒绝
        Interlocked.Add(ref simulatedNowMs, 10_000);
        var takeoverGen = await LeasedSnowflakeIdGenerator.AcquireAsync(
            leaseMgr, "battle-node-c", ttlMs: 5_000, autoRenew: false, preferredWorkerId: 7, strictPreferred: true,
            clockMsProvider: () => Interlocked.Read(ref simulatedNowMs));
        await using (takeoverGen)
        {
            Assert.Equal(7, takeoverGen.WorkerId);
            Assert.False(await genNodeA.TryRenewOnceAsync());
            for (var i = 0; i < 5_000; i++)
            {
                Assert.True(seenIds.Add(takeoverGen.NextId()));
            }
        }
    }

    [Fact]
    public async Task MultiSiloOrleansCluster_TcpPartitionChaos_SiloKillFailover_EpochFencing_AndCrossSiloOnlineFallback()
    {
        // 启动真实 2-Silo Orleans 集群 + 两个独立 OuterIngressServer + 确定性 TCP 混沌代理
        var clusterId = $"pixiu-chaos-{Guid.NewGuid():N}";
        var p1SiloPort = GetFreeTcpPort();
        var p1GwPort = GetFreeTcpPort();
        var p1IngressPort = GetFreeTcpPort();

        var p2SiloPort = GetFreeTcpPort();
        var p2GwPort = GetFreeTcpPort();
        var p2IngressPort = GetFreeTcpPort();

        var onlineRecordedByProcessor = new ConcurrentQueue<(long EventId, bool IsOnline)>();
        var silo1Tracker = new InMemoryOnlineRoleTracker();
        var silo2Tracker = new InMemoryOnlineRoleTracker();
        var sharedDirectoryStore = new InMemoryClusterDirectoryStateStore();

        using var silo1 = BuildChaosSiloHost(
            clusterId, "silo-1", p1SiloPort, p1GwPort, primaryPort: p1SiloPort, p1IngressPort,
            silo1Tracker, onlineRecordedByProcessor, sharedDirectoryStore);
        await silo1.StartAsync();

        using var silo2 = BuildChaosSiloHost(
            clusterId, "silo-2", p2SiloPort, p2GwPort, primaryPort: p1SiloPort, p2IngressPort,
            silo2Tracker, onlineRecordedByProcessor, sharedDirectoryStore);
        await silo2.StartAsync();

        var grainFactory1 = silo1.Services.GetRequiredService<Orleans.IGrainFactory>();
        var grainFactory2 = silo2.Services.GetRequiredService<Orleans.IGrainFactory>();

        // 1. 跨 Silo 雪花 WorkerId 租约全局唯一分配验证（分别从 Silo-1 与 Silo-2 申请）
        var leaseProvider1 = new OrleansWorkerIdLeaseProvider(grainFactory1);
        var leaseProvider2 = new OrleansWorkerIdLeaseProvider(grainFactory2);
        await using var snow1 = await LeasedSnowflakeIdGenerator.AcquireAsync(leaseProvider1, "silo-worker-1", ttlMs: 15_000, autoRenew: false);
        await using var snow2 = await LeasedSnowflakeIdGenerator.AcquireAsync(leaseProvider2, "silo-worker-2", ttlMs: 15_000, autoRenew: false);
        Assert.NotEqual(snow1.WorkerId, snow2.WorkerId);
        Assert.NotEqual(snow1.NextId(), snow2.NextId());

        // 2. OwnerEpoch 分布式脑裂围栏验证：Battle-A 注册场景 (Epoch=1) -> 分区失联 -> Battle-B 经 CAS 接管 (Epoch=2) -> Battle-A 恢复后携带旧 Epoch=1 抢写被拒绝
        var dirFromSilo1 = grainFactory1.GetGrain<IClusterDirectoryGrain>(0);
        var dirFromSilo2 = grainFactory2.GetGrain<IClusterDirectoryGrain>(0);

        var initialRoute = await dirFromSilo1.TryRegisterSceneAsync(sceneId: 5001, sceneKey: "world_boss:1", battleNodeId: "battle-a");
        Assert.NotNull(initialRoute);
        Assert.Equal(1L, initialRoute!.OwnerEpoch);

        var transferred = await dirFromSilo2.TryTransferSceneAsync(sceneId: 5001, newBattleNodeId: "battle-b", expectedEpoch: 1L);
        Assert.NotNull(transferred);
        Assert.Equal("battle-b", transferred!.BattleNodeId);
        Assert.Equal(2L, transferred.OwnerEpoch);

        // 分区恢复后的旧节点 battle-a 仍持旧 expectedEpoch=1 试图覆盖路由 -> 严格 CAS 失败返回 null！
        var staleSplitBrainAttempt = await dirFromSilo1.TryTransferSceneAsync(sceneId: 5001, newBattleNodeId: "battle-a", expectedEpoch: 1L);
        Assert.Null(staleSplitBrainAttempt);
        var authoritative = await dirFromSilo2.GetSceneRouteAsync(5001);
        Assert.Equal("battle-b", authoritative!.BattleNodeId);
        Assert.Equal(2L, authoritative.OwnerEpoch);

        // 3. 多 Silo 本地 InMemoryOnlineRoleTracker 未命中时的跨 Silo SessionAnchor 二次核验验证
        // 在 Silo-1 上登记角色 77701 在线，但故意清空 Silo-2 的本地 Tracker 模拟跨 Silo 激活未命中
        var anchor = grainFactory1.GetGrain<ISessionAnchorGrain>(77701);
        var bindRes = await anchor.BindOnlineAsync("gw-edge-1", "battle-b", 5001, "world_boss:1");
        Assert.True(bindRes.Accepted);
        silo1Tracker.MarkOffline(77701);
        silo2Tracker.MarkOffline(77701);
        Assert.False(silo1Tracker.IsOnline(77701));
        Assert.False(silo2Tracker.IsOnline(77701));

        // 触发结算消费（开启了 VerifyViaSessionAnchorOnLocalMiss = true）：即使两台 Silo 本地内存表均为空，也能跨 Grain 查证到 77701 在线并回填缓存
        var consumer = grainFactory2.GetGrain<ISettlementConsumerGrain>(5001);
        var batchRes = await consumer.ConsumeBatchAsync(
        [
            new SettlementEventDto(910001, 1, 5001, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1, 77701, 2, 100, 50, 0),
        ]);
        Assert.Single(batchRes.CommittedEventIds);
        Assert.True(onlineRecordedByProcessor.TryDequeue(out var recorded));
        Assert.Equal(910001L, recorded.EventId);
        Assert.True(recorded.IsOnline);

        await dirFromSilo1.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
            "battle-b", (byte)ClusterNodeRole.Battle, "127.0.0.1", 19100, (byte)ClusterNodeStatus.Healthy,
            12.5, 0.45, 50, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        // 4. 真实 TCP 混沌代理黑洞分区 + Silo-2 故障停机切换验证：
        // 网关 RPC 客户端经由 DeterministicTcpChaosProxy 连接 Silo-2 的 OuterIngressServer；
        // 注入 TCP 黑洞分区并杀死 Silo-2 后，切换重连至存活的 Silo-1，集群目录与业务 RPC 继续正常服务
        await using var chaosProxyToSilo2 = new DeterministicTcpChaosProxy(new IPEndPoint(IPAddress.Loopback, p2IngressPort));
        var rpcViaProxy = new InternalRpcClient(
            "gw-chaos-probe",
            chaosProxyToSilo2.ProxyEndPoint,
            static (_, f) =>
            {
                f.Dispose();
                return ValueTask.CompletedTask;
            },
            autoReconnect: false);
        await rpcViaProxy.ConnectAsync();

        // 分区前经代理向 Silo-2 发送选点 RPC 正常返回
        using (var okReply = await rpcViaProxy.Connection!.CallRpcAsync(
                   OuterRpcIds.SelectBestBattleNode,
                   0,
                   0,
                   new byte[] { (byte)ClusterNodeRole.Battle },
                   timeoutMs: 3000))
        {
            Assert.True(okReply.PayloadLength >= 1);
        }

        // 注入黑洞分区：丢弃全部 TCP 流量，验证客户端在超时预算内确定性抛出 TimeoutException 而非无限挂死
        chaosProxyToSilo2.SetPartition(partitioned: true, severActiveSockets: false);
        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            using var _ = await rpcViaProxy.Connection!.CallRpcAsync(
                OuterRpcIds.SelectBestBattleNode,
                0,
                0,
                new byte[] { (byte)ClusterNodeRole.Battle },
                timeoutMs: 350);
        });
        await rpcViaProxy.DisposeAsync();

        // 模拟 Silo-2 节点故障下线
        await silo2.StopAsync();

        // 网关故障转移重连至存活的 Primary Silo-1 OuterIngressServer，验证会话绑定与集群状态立即可用
        await using var failoverRpcToSilo1 = new InternalRpcClient(
            "gw-chaos-probe",
            new IPEndPoint(IPAddress.Loopback, p1IngressPort),
            static (_, f) =>
            {
                f.Dispose();
                return ValueTask.CompletedTask;
            },
            autoReconnect: false);
        await failoverRpcToSilo1.ConnectAsync();

        var rebindAnchor = await grainFactory1.GetGrain<ISessionAnchorGrain>(77702)
            .BindOnlineAsync("gw-edge-1", "battle-b", 5001, "world_boss:1");
        Assert.True(rebindAnchor.Accepted);

        var survivingRoute = await grainFactory1.GetGrain<IClusterDirectoryGrain>(0).GetSceneRouteAsync(5001);
        Assert.NotNull(survivingRoute);
        Assert.Equal("battle-b", survivingRoute!.BattleNodeId);
        Assert.Equal(2L, survivingRoute.OwnerEpoch);

        // 故障切换后在存活 Silo-1 上新申请雪花 WorkerId 租约，验证即便原目录 Grain 曾驻留于已下线的 Silo-2，已分配的 WorkerId 与 LeaseEpoch 仍不丢失、零撞号
        await using var snow3AfterFailover = await LeasedSnowflakeIdGenerator.AcquireAsync(leaseProvider1, "silo-worker-3", ttlMs: 15_000, autoRenew: false);
        Assert.NotEqual(snow1.WorkerId, snow3AfterFailover.WorkerId);
        Assert.NotEqual(snow2.WorkerId, snow3AfterFailover.WorkerId);

        await silo1.StopAsync();
    }

    private static IHost BuildChaosSiloHost(
        string clusterId,
        string siloNodeId,
        int siloPort,
        int orleansGwPort,
        int primaryPort,
        int ingressPort,
        InMemoryOnlineRoleTracker tracker,
        ConcurrentQueue<(long EventId, bool IsOnline)> settlementLog,
        IClusterDirectoryStateStore directoryStore)
    {
        var cfg = new PixiuOuterNodeConfig
        {
            NodeId = siloNodeId,
            ClusterId = clusterId,
            ServiceId = "pixiu-chaos-svc",
            BindIp = "127.0.0.1",
            AdvertisedIp = "127.0.0.1",
            SiloPort = siloPort,
            OrleansGatewayPort = orleansGwPort,
            ClusteringProvider = "Development",
            PrimarySiloHost = "127.0.0.1",
            PrimarySiloPort = primaryPort,
        };

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(cfg);
        builder.Services.AddSingleton<IOnlineRoleTracker>(tracker);
        builder.Services.AddSingleton<IClusterDirectoryStateStore>(directoryStore);
        builder.Services.AddSingleton(new SettlementConsumerOptions { VerifyViaSessionAnchorOnLocalMiss = true });
        builder.Services.AddSingleton(new ClusterDirectoryOptions
        {
            EvictionSweepInterval = TimeSpan.FromSeconds(30),
            StaleNodeTimeout = TimeSpan.FromSeconds(60),
        });
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(new OuterPacketHandlerRegistry());
        builder.Services.AddSingleton<ISettlementEventProcessor>(new RecordingOnlineSettlementProcessor(settlementLog));
        builder.Services.AddSingleton<OuterIngressServer>(sp => new OuterIngressServer(
            new IPEndPoint(IPAddress.Loopback, ingressPort),
            sp.GetRequiredService<Orleans.IGrainFactory>(),
            siloNodeId: siloNodeId,
            advertisedHost: "127.0.0.1",
            onlineRoleTracker: sp.GetRequiredService<IOnlineRoleTracker>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());
        builder.Services.AddHostedService<OuterIngressHostedService>();

        builder.UseOrleans(silo =>
        {
            silo.ConfigurePixiuClustering(cfg);
            silo.Configure<ClusterMembershipOptions>(o =>
            {
                o.NumMissedProbesLimit = 2;
                o.ProbeTimeout = TimeSpan.FromMilliseconds(500);
                o.TableRefreshTimeout = TimeSpan.FromSeconds(1);
                o.DeathVoteExpirationTimeout = TimeSpan.FromSeconds(2);
                o.DefunctSiloExpiration = TimeSpan.FromSeconds(5);
            });
        });

        return builder.Build();
    }

    private sealed class RecordingOnlineSettlementProcessor(
        ConcurrentQueue<(long EventId, bool IsOnline)> log) : ISettlementEventProcessor
    {
        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct) =>
            ProcessAsync(evt, false, ct);

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, bool isActorOnline, CancellationToken ct)
        {
            log.Enqueue((evt.EventId, isActorOnline));
            return ValueTask.FromResult(true);
        }
    }

    private sealed class OuterIngressHostedService(OuterIngressServer server) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            server.Start();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken) => await server.DisposeAsync();
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class HandoffFaultHarness : ISceneHandoffParticipant, IGatewayRouteSwitcher
    {
        private readonly object _lock = new();
        private readonly Dictionary<(string Node, long Scene, long Role), bool> _entitiesFrozenState = new();
        private readonly bool _allowConcurrentFreeze;
        private readonly Func<Task>? _beforeRouteSwitchHook;
        private string _activeGatewayNode;
        private long _activeGatewayScene;
        private int _routeVersion;

        public bool ThrowOnRouteSwitch { get; init; }
        public bool ThrowOnSourceCommitDeparture { get; init; }
        public int RollbackFreezeCalls { get; private set; }

        public HandoffFaultHarness(
            string initialNode,
            long initialScene,
            int initialRouteVer,
            bool allowConcurrentFreezeForRaceTest = false,
            Func<Task>? beforeRouteSwitchHook = null)
        {
            _activeGatewayNode = initialNode;
            _activeGatewayScene = initialScene;
            _routeVersion = initialRouteVer;
            _allowConcurrentFreeze = allowConcurrentFreezeForRaceTest;
            _beforeRouteSwitchHook = beforeRouteSwitchHook;
            _entitiesFrozenState[(initialNode, initialScene, 8801)] = false;
            _entitiesFrozenState[(initialNode, initialScene, 9901)] = false;
        }

        public bool HasActiveUnfrozenPlayer(string node, long scene, long role)
        {
            lock (_lock) return _entitiesFrozenState.TryGetValue((node, scene, role), out var frozen) && !frozen;
        }

        public bool IsPlayerFrozenOnNode(string node, long scene, long role)
        {
            lock (_lock) return _entitiesFrozenState.TryGetValue((node, scene, role), out var frozen) && frozen;
        }

        public bool HasAnyPlayerEntity(string node, long scene, long role)
        {
            lock (_lock) return _entitiesFrozenState.ContainsKey((node, scene, role));
        }

        public int CountTotalEntitiesAcrossCluster(long role)
        {
            lock (_lock) return _entitiesFrozenState.Keys.Count(k => k.Role == role);
        }

        public ValueTask<bool> FreezePlayerAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            lock (_lock)
            {
                if (!_entitiesFrozenState.TryGetValue((nodeId, sceneId, roleId), out var frozen)) return ValueTask.FromResult(false);
                if (frozen && !_allowConcurrentFreeze) return ValueTask.FromResult(false);
                _entitiesFrozenState[(nodeId, sceneId, roleId)] = true;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask<ReadOnlyMemory<byte>?> CapturePlayerSnapshotAsync(string nodeId, long sceneId, long roleId, CancellationToken ct) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 1, 2, 3, 4 });

        public ValueTask<bool> AdmitPlayerSnapshotAsync(string nodeId, long sceneId, long roleId, ReadOnlyMemory<byte> snapshot, int newRouteVersion, CancellationToken ct)
        {
            lock (_lock)
            {
                _entitiesFrozenState[(nodeId, sceneId, roleId)] = false;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask CommitDepartureAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            if (ThrowOnSourceCommitDeparture && nodeId == _activeGatewayNode)
            {
                // 注意：当 Phase 4 切换成功后 _activeGatewayNode 已变为 targetNodeId，因此判断源节点名称
            }
            if (ThrowOnSourceCommitDeparture && nodeId == "battle-1")
            {
                throw new TimeoutException("Simulated source node network partition after route commit!");
            }

            lock (_lock)
            {
                _entitiesFrozenState.Remove((nodeId, sceneId, roleId));
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask RollbackFreezeAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            lock (_lock)
            {
                RollbackFreezeCalls++;
                if (_entitiesFrozenState.ContainsKey((nodeId, sceneId, roleId)))
                {
                    _entitiesFrozenState[(nodeId, sceneId, roleId)] = false;
                }
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask<int> TrySwitchRouteAsync(long roleId, string targetBattleNodeId, long targetSceneId, string targetSceneKey, int expectedRouteVersion, CancellationToken ct)
        {
            if (_beforeRouteSwitchHook is not null)
            {
                await _beforeRouteSwitchHook().ConfigureAwait(false);
            }

            if (ThrowOnRouteSwitch)
            {
                throw new TimeoutException("Simulated gateway route switch RPC timeout!");
            }

            lock (_lock)
            {
                if (_routeVersion != expectedRouteVersion)
                {
                    return -1;
                }

                _routeVersion++;
                _activeGatewayNode = targetBattleNodeId;
                _activeGatewayScene = targetSceneId;
                return _routeVersion;
            }
        }
    }
}
