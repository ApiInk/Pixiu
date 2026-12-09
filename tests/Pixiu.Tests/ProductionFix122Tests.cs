using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Pixiu.Gateway.Core;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Persistence;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.2.2 版本中的修复与新增基座能力：
/// 1) <see cref="SegmentedWalOutbox"/> 疏散跨段切段不重入且封口强制刷盘；
/// 2) <see cref="WalOutboxRelay"/> 崩溃恢复、按场景分批、令牌桶限速、部分提交重试与指数退避；
/// 3) <see cref="IOnlineRoleTracker"/> 零激活在线追踪与 <see cref="ISettlementEventProcessor"/> <c>isActorOnline</c> 透传。
/// </summary>
public sealed class ProductionFix122Tests
{
    private static WalOutboxRecord MakeRec(long eventId, long sceneId = 2001, long actorId = 9001) =>
        new(eventId, Kind: 1, SceneId: sceneId, TimestampMs: 1_700_000_000_000L + eventId,
            ActorKind: 1, ActorId: actorId, TargetKind: 2, TargetId: 50000 + eventId, Param1: 777, Param2: eventId);

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pixiu_122_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Fix: SegmentedWalOutbox 跨段疏散防递归重入 & 封口段 fsync
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void SegmentedWalOutbox_EvacuationCrossingRolloverBoundary_DoesNotRecurseOrDuplicate()
    {
        var dir = CreateTempDir("evac_rollover");
        try
        {
            // 每段容量 4 条记录；留足滞留上限以避免测试前置阶段提前触发自动疏散，精确定格到 Compact 时刻触发跨段切段
            using (var wal = new SegmentedWalOutbox(
                dir,
                filePrefix: "evac",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4,
                maxRetainedStaleSealedSegments: 4,
                fsyncOnWrite: false))
            {
                // 段 1 写入 4 条，仅提交事件 4（滚入段 2，段 1 保留 3 条滞留事件：1, 2, 3）
                for (long id = 1; id <= 4; id++) wal.Append(MakeRec(id));
                wal.MarkCommitted(4);

                // 段 2 写满后全量提交（滚入段 3：[C5,C6,C7] 并写满 8；段 2 自动秒删）
                for (long id = 5; id <= 7; id++) wal.Append(MakeRec(id));
                wal.MarkCommitted(5);
                wal.MarkCommitted(6);
                wal.MarkCommitted(7);
                wal.Append(MakeRec(8));

                // 写入 9、10 滚入活动段 4（此时段 4 恰好已占用 2/4 槽位，剩 2 个空槽）
                wal.Append(MakeRec(9));
                wal.Append(MakeRec(10));

                // 强制压缩：搬迁段 1（3 条：1,2,3）+ 段 3（1 条：8），在搬第 1,2 条进段 4 后恰在第 3 条触发切段 RollToNextSegmentLocked！
                var evacuatedBefore = wal.EvacuatedRecordCount;
                wal.Compact(force: true);
                var evacuatedDelta = wal.EvacuatedRecordCount - evacuatedBefore;

                // 精确等于实际搬迁条数（1,2,3,8 共 4 条），绝无递归重入导致的双倍重复计数！
                // 共 6 条未提交记录分布在每段上限 4 条的模型下，理论最小段数为 ceil(6/4) = 2 段（段 4: [9,10,1,2], 段 5: [3,8]）
                Assert.Equal(4, evacuatedDelta);
                Assert.Equal(2, wal.SegmentCount);
            }

            using (var reopened = new SegmentedWalOutbox(
                dir,
                filePrefix: "evac",
                segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4))
            {
                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(new long[] { 1, 2, 3, 8, 9, 10 }, recovered.Select(r => r.EventId).Order().ToArray());
                Assert.Equal(6, recovered.Count);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  建议 1: WalOutboxRelay 恢复 + 限速 + 部分提交退避重试 + 实时发送
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task WalOutboxRelay_RecoveryRateLimitPartialRetryAndLivePublish_WorksEndToEnd()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dir = CreateTempDir("relay_pump");
        try
        {
            // 1. 构造宕机遗留现场：两个场景共 12 条未提交记录 + 尾部 15 字节撕裂
            using (var seedWal = new SegmentedWalOutbox(dir, segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4))
            {
                for (long i = 1; i <= 8; i++) seedWal.Append(MakeRec(i, sceneId: 1001));
                for (long i = 9; i <= 12; i++) seedWal.Append(MakeRec(i, sceneId: 1002));
                seedWal.Flush(true);
            }

            var activeSegPath = Directory.GetFiles(dir, "wal-*.wal").Order().Last();
            await using (var fs = new FileStream(activeSegPath, FileMode.Append, FileAccess.Write))
            {
                fs.Write(new byte[] { 0x41, 0x58, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 });
            }

            using var wal = new SegmentedWalOutbox(dir, segmentMaxBytes: SegmentedWalOutbox.RecordSize * 4);
            var deliveredOrder = new ConcurrentQueue<(long SceneId, long EventId)>();
            var attemptCounter = 0;
            var partialSimulated = 0;

            await using var relay = new WalOutboxRelay(
                wal,
                (sceneId, batch, _) =>
                {
                    var attempt = Interlocked.Increment(ref attemptCounter);
                    if (attempt == 1)
                    {
                        throw new IOException("Simulated transient outer silo disconnect");
                    }

                    // 挑选首次 >= 2 条的多条批次，仅确认第 1 条成功以触发部分提交退避重试
                    if (attempt > 1 && batch.Count >= 2 && Interlocked.CompareExchange(ref partialSimulated, 1, 0) == 0)
                    {
                        deliveredOrder.Enqueue((sceneId, batch[0].EventId));
                        return ValueTask.FromResult(new[] { batch[0].EventId });
                    }

                    var ids = new long[batch.Count];
                    for (var i = 0; i < batch.Count; i++)
                    {
                        ids[i] = batch[i].EventId;
                        deliveredOrder.Enqueue((sceneId, batch[i].EventId));
                    }
                    return ValueTask.FromResult(ids);
                },
                new WalOutboxRelayOptions
                {
                    MaxBatchSize = 3,
                    MaxEventsPerSecond = 40, // 限速防雪崩
                    BurstCapacity = 3,
                    InitialBackoffMs = 30,
                    MaxBackoffMs = 150,
                });

            var sw = Stopwatch.StartNew();
            relay.Start();
            Assert.Equal(12, relay.TotalRecovered);
            Assert.Equal(1, relay.RecoveredCorruptedTailRecords);

            // 追加 2 条运行时实时结算事件
            relay.Publish(MakeRec(13, sceneId: 1001));
            relay.Publish(MakeRec(14, sceneId: 1002));

            Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(10), cts.Token));
            sw.Stop();

            // 14 条在 Burst=3 + 30 ev/s + 两次退避下必然耗费至少 ~250ms，而非无节制瞬发冲击
            Assert.True(sw.ElapsedMilliseconds >= 200);

            var metrics = relay.GetMetrics();
            Assert.Equal(0, metrics.PendingCount);
            Assert.Equal(14, metrics.TotalEventsCommitted);
            Assert.True(metrics.TotalFailures >= 2);
            Assert.Equal(0, metrics.ConsecutiveFailures);
            Assert.Equal(0, wal.PendingUncommittedCount);

            // 校验每个场景内所有事件的投递顺序严格 FIFO 零乱序且零重复
            var scene1001 = deliveredOrder.Where(x => x.SceneId == 1001).Select(x => x.EventId).ToArray();
            var scene1002 = deliveredOrder.Where(x => x.SceneId == 1002).Select(x => x.EventId).ToArray();
            Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 13 }, scene1001);
            Assert.Equal(new long[] { 9, 10, 11, 12, 14 }, scene1002);

            await relay.StopAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  建议 2: IOnlineRoleTracker + Orleans 结算处理器 isActorOnline 透传
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void InMemoryOnlineRoleTracker_GatewayGuardAndGatewayOfflineBulkClear_Safe()
    {
        var tracker = new InMemoryOnlineRoleTracker();
        tracker.MarkOnline(101, "gw-1");
        tracker.MarkOnline(102, "gw-1");
        tracker.MarkOnline(201, "gw-2");
        Assert.Equal(3, tracker.OnlineCount);
        Assert.True(tracker.IsOnline(101));
        Assert.True(tracker.TryGetGatewayNodeId(101, out var gw) && gw == "gw-1");

        // 模拟顶号重连到 gw-2 后，旧网关 gw-1 的迟到退登绝不可误删新在线态
        tracker.MarkOnline(101, "gw-2");
        tracker.MarkOffline(101, "gw-1");
        Assert.True(tracker.IsOnline(101));
        Assert.True(tracker.TryGetGatewayNodeId(101, out gw) && gw == "gw-2");

        // gw-1 断连仅清理挂载在 gw-1 的 102，保留 gw-2 的 101 与 201
        var cleaned = tracker.MarkGatewayOffline("gw-1");
        Assert.Equal(1, cleaned);
        Assert.False(tracker.IsOnline(102));
        Assert.True(tracker.IsOnline(101));
        Assert.True(tracker.IsOnline(201));

        tracker.MarkOffline(101, "gw-2");
        tracker.MarkOffline(201);
        Assert.Equal(0, tracker.OnlineCount);
    }

    private sealed class OnlineAwareSettlementProcessor : ISettlementEventProcessor
    {
        public readonly ConcurrentQueue<(long EventId, long ActorId, bool IsActorOnline)> Recorded = new();

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct) =>
            ProcessAsync(evt, isActorOnline: false, ct);

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, bool isActorOnline, CancellationToken ct)
        {
            Recorded.Enqueue((evt.EventId, evt.ActorId, isActorOnline));
            return ValueTask.FromResult(true);
        }
    }

    private sealed class LegacyTwoArgSettlementProcessor : ISettlementEventProcessor
    {
        public int CallCount;
        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct)
        {
            Interlocked.Increment(ref CallCount);
            return ValueTask.FromResult(true);
        }
    }

    [Fact]
    public async Task EndToEnd_OuterIngressAndRelay_PropagatesZeroActivationOnlineHint()
    {
        // 验证向后兼容性：仅实现双参 ProcessAsync 的老版本业务实现可直接经默认接口路由工作
        ISettlementEventProcessor legacy = new LegacyTwoArgSettlementProcessor();
        Assert.True(await legacy.ProcessAsync(
            new SettlementEventDto(1, 1, 1, 1, 1, 99, 2, 1, 1, 1),
            isActorOnline: true,
            CancellationToken.None));
        Assert.Equal(1, ((LegacyTwoArgSettlementProcessor)legacy).CallCount);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var tracker = new InMemoryOnlineRoleTracker();
        var processor = new OnlineAwareSettlementProcessor();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: GetFreeTcpPort(),
                gatewayPort: GetFreeTcpPort(),
                serviceId: "PixiuOnlineHintTest",
                clusterId: $"online-{Guid.NewGuid():N}");
        });
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(new OuterPacketHandlerRegistry());
        builder.Services.AddSingleton<IOnlineRoleTracker>(tracker);
        builder.Services.AddSingleton<ISettlementEventProcessor>(processor);
        builder.Services.AddSingleton(sp => new OuterIngressServer(
            new IPEndPoint(IPAddress.Loopback, 0),
            sp.GetRequiredService<IGrainFactory>(),
            siloNodeId: "outer-1",
            enableClusterDirectoryRegistration: false,
            onlineRoleTracker: sp.GetService<IOnlineRoleTracker>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());

        using var host = builder.Build();
        await host.StartAsync(cts.Token);

        var ingress = host.Services.GetRequiredService<OuterIngressServer>();
        ingress.Start();

        var dir = CreateTempDir("end_to_end_hint");
        try
        {
            await using var bridge = new OuterPlaneBridge("gw-test");
            await bridge.ConnectOuterSiloAsync(ingress.BoundEndPoint!, "outer-1", cts.Token);

            // 1. 绑定玩家 9001 在线；玩家 9002 始终未登录（离线）
            var bind = await bridge.BindSessionAsync(9001, "battle-1", 3001, "Arena", cts.Token);
            Assert.True(bind.Accepted);
            Assert.True(tracker.IsOnline(9001));
            Assert.False(tracker.IsOnline(9002));

            // 2. 通过 WalOutboxRelay + OuterPlaneBridge 直连投递两条 WAL 结算事件
            using var wal = new SegmentedWalOutbox(dir);
            await using var relay = new WalOutboxRelay(
                wal,
                (sceneId, batch, token) => bridge.ConsumeWalSettlementBatchAsync(sceneId, batch, token),
                new WalOutboxRelayOptions { MaxBatchSize = 16, MaxEventsPerSecond = 0 });

            relay.Start();
            relay.Publish(MakeRec(eventId: 5001, sceneId: 3001, actorId: 9001));
            relay.Publish(MakeRec(eventId: 5002, sceneId: 3001, actorId: 9002));
            Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(10), cts.Token));

            // 3. 玩家 9001 下线后，再投递一条 9001 的迟到战斗结算事件
            Assert.True(await bridge.UnbindSessionAsync(9001, cts.Token));
            Assert.False(tracker.IsOnline(9001));
            Assert.Equal(0, tracker.OnlineCount);

            relay.Publish(MakeRec(eventId: 5003, sceneId: 3001, actorId: 9001));
            Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(10), cts.Token));

            var results = processor.Recorded.ToDictionary(x => x.EventId);
            Assert.True(results[5001].IsActorOnline);  // 在线触发即时弹窗通知分支
            Assert.False(results[5002].IsActorOnline); // 离线走邮件/离线补偿分支
            Assert.False(results[5003].IsActorOnline); // 解绑后实时感知已离线
        }
        finally
        {
            await ingress.StopAsync();
            await host.StopAsync(CancellationToken.None);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
