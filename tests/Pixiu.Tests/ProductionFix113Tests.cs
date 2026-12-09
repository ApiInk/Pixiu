using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Hosting;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Gateway.Core;
using Pixiu.InternalRpc;
using Pixiu.Observability;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Persistence;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;
using GatewayOpts = Pixiu.Gateway.Core.GatewayOptions;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.1.3 补丁版本中围绕玩家资产安全、刷盘语义、网关会话生命周期与组件双释放幂等性的回归测试。
/// </summary>
public sealed class ProductionFix113Tests
{
    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ①：WriteBehindStore.DrainAsync 重试耗尽恢复 / 死信兜底 + 释放保护
    // ════════════════════════════════════════════════════════════════════════

    private sealed class FlakyAssetBackend(int failCount) : IBatchStorageBackend<long, string>
    {
        private int _calls;
        public Dictionary<long, (string State, long Version)> Persisted { get; } = new();
        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<StorageWriteStatus[]> SaveBatchAsync(
            IReadOnlyList<VersionedMutation<long, string>> batch,
            CancellationToken ct)
        {
            var callIndex = Interlocked.Increment(ref _calls);
            var statuses = new StorageWriteStatus[batch.Count];
            if (callIndex <= failCount)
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
    public async Task Fix1_WriteBehindStore_DrainAsync_ExhaustsAllRetriesToRecoverOrEscalateDeadLetter()
    {
        // A. 前 3 次均返回 TransientError（maxRetries=3 共允许尝试 4 次），旧实现会在第 1 轮后误中断 DrainAsync；
        //    新实现必须跑完重试并在第 4 次彻底落盘。
        var recoveringBackend = new FlakyAssetBackend(failCount: 3);
        var deadLettersA = new ConcurrentQueue<VersionedMutation<long, string>>();
        await using var recoveringStore = new WriteBehindStore<long, string>(
            recoveringBackend,
            flushIntervalMs: 5000,
            maxRetries: 3,
            onDeadLetter: (m, _) => deadLettersA.Enqueue(m));

        Assert.True(recoveringStore.MarkDirty(1001, "gold:9999", version: 7, fencingEpoch: 1));
        await recoveringStore.DrainAsync();

        var metricsA = recoveringStore.GetMetrics();
        Assert.Equal(0, metricsA.PendingDirtyCount);
        Assert.Equal(1, metricsA.TotalItemsPersisted);
        Assert.Equal(3, metricsA.TotalRetries);
        Assert.Equal(0, metricsA.TotalDeadLetters);
        Assert.Empty(deadLettersA);
        Assert.Equal(("gold:9999", 7L), recoveringBackend.Persisted[1001]);

        await recoveringStore.DisposeAsync();
        await recoveringStore.DisposeAsync(); // 幂等二次释放
        Assert.False(recoveringStore.MarkDirty(1001, "post-dispose", version: 8, fencingEpoch: 1));

        // B. 若持久失败超过 maxRetries，DrainAsync 必须将未落盘资产升级投递至死信回调，禁止静默丢弃在 _dirty 中。
        var permanentFailBackend = new FlakyAssetBackend(failCount: 100);
        var deadLettersB = new ConcurrentQueue<(VersionedMutation<long, string> Item, StorageWriteStatus Status)>();
        var failingStore = new WriteBehindStore<long, string>(
            permanentFailBackend,
            flushIntervalMs: 5000,
            maxRetries: 2,
            onDeadLetter: (m, s) => deadLettersB.Enqueue((m, s)));

        Assert.True(failingStore.MarkDirty(2002, "diamond:500", version: 3, fencingEpoch: 1));
        await failingStore.DrainAsync();

        var metricsB = failingStore.GetMetrics();
        Assert.Equal(0, metricsB.PendingDirtyCount);
        Assert.Equal(0, metricsB.TotalItemsPersisted);
        Assert.Equal(2, metricsB.TotalRetries);
        Assert.Equal(1, metricsB.TotalDeadLetters);
        Assert.Single(deadLettersB);
        Assert.True(deadLettersB.TryDequeue(out var dl));
        Assert.Equal(2002L, dl.Item.Key);
        Assert.Equal("diamond:500", dl.Item.Snapshot);

        await failingStore.DisposeAsync();
        await failingStore.DisposeAsync();
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ②：FileWalOutbox 断电/关闭物理刷盘、尾部截断落盘与幂等销毁
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix2_FileWalOutbox_TornTailFlush_IdempotentDispose_AndPostDisposeGuard()
    {
        var tempWal = Path.Combine(Path.GetTempPath(), $"pixiu_wal_113_{Guid.NewGuid():N}.wal");
        try
        {
            using (var wal = new FileWalOutbox(tempWal, fsyncOnWrite: false))
            {
                wal.Append(new WalOutboxRecord(11, 1, 501, 1000, 1, 901, 2, 7001, 100, 1));
                wal.Append(new WalOutboxRecord(12, 1, 501, 1001, 1, 901, 2, 7002, 200, 2));
                wal.MarkCommitted(11);
                // 不手动 Flush，测试 Dispose() 幂等调用及物理刷盘完整性
                wal.Dispose();
                wal.Dispose();

                Assert.Throws<ObjectDisposedException>(() => wal.Flush());
                Assert.Throws<ObjectDisposedException>(() => wal.MarkCommitted(12));
                Assert.Throws<ObjectDisposedException>(() => wal.RecoverUncommitted(out _));
            }

            // 模拟尾部掉电半写坏字节
            await using (var fs = new FileStream(tempWal, FileMode.Append, FileAccess.Write))
            {
                fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4, 5 });
            }

            using (var recovery1 = new FileWalOutbox(tempWal, fsyncOnWrite: true))
            {
                var uncommitted1 = recovery1.RecoverUncommitted(out var torn1);
                Assert.Equal(1, torn1);
                Assert.Single(uncommitted1);
                Assert.Equal(12L, uncommitted1[0].EventId);
            }

            // 再次打开恢复：上一步截断应已刷新到磁盘 EOF，不得再报损坏记录
            using (var recovery2 = new FileWalOutbox(tempWal, fsyncOnWrite: true))
            {
                var uncommitted2 = recovery2.RecoverUncommitted(out var torn2);
                Assert.Equal(0, torn2);
                Assert.Single(uncommitted2);
                Assert.Equal(12L, uncommitted2[0].EventId);
            }
        }
        finally
        {
            if (File.Exists(tempWal)) File.Delete(tempWal);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ③：FileAuditLogSink.FlushAsync 写入协程异常快速失败不死锁 + 双释放安全
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix3_FileAuditLogSink_FlushAsync_ThrowsOnWriterFaultAndDisposeIsIdempotent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu_audit_113_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 利用不存在的嵌套子目录前缀触发后台 WriterLoopAsync 文件创建失败
            await using var faultySink = new FileAuditLogSink(
                directory: tempDir,
                filePrefix: Path.Combine("nonexistent_subdir", "audit"),
                flushIntervalMs: 20);

            Assert.True(faultySink.TryWrite(new AuditRecord(
                TimestampUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                NodeId: "gw-test",
                Category: "Asset",
                Action: "GrantGold",
                RoleId: 8888,
                DeltaValue: 100)));

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<DirectoryNotFoundException>(
                () => faultySink.FlushAsync(timeoutCts.Token).AsTask());

            await faultySink.DisposeAsync();
            await faultySink.DisposeAsync(); // 二次释放不得抛 ObjectDisposedException
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ④：GatewayServer 断线宽限期自动巡检触发过期回调 + 顶号并发竞态防护
    // ════════════════════════════════════════════════════════════════════════

    private sealed class ExpiryTrackingLifecycleObserver : ISessionLifecycleObserver
    {
        public TaskCompletionSource<HeldSessionRecord> ExpiredTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<long> ExpiredRoleIds { get; } = new();

        public ValueTask OnSessionResumedAsync(GatewaySession resumedSession, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask OnHeldSessionExpiredAsync(HeldSessionRecord expiredRecord, CancellationToken ct)
        {
            ExpiredRoleIds.Enqueue(expiredRecord.RoleId);
            if (expiredRecord.RoleId == 7101)
            {
                ExpiredTcs.TrySetResult(expiredRecord);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class EmptyAeadContext : ISessionCryptoContext
    {
        public uint CryptoSeed => 0;
        public ReadOnlySpan<byte> SessionKey => [];
    }

    private static byte[] EncodeGatewayPacket(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed)
    {
        var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, new ProtocolOptions(), out var rented);
        var copy = rented.AsSpan(0, len).ToArray();
        ArrayPool<byte>.Shared.Return(rented);
        return copy;
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Payload)> ReadGatewayPacketAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var header = new byte[ProtocolOptions.HeaderSize];
        await ReadExactStreamAsync(stream, header, ct);
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var full = new byte[totalLen];
        header.CopyTo(full, 0);
        if (totalLen > ProtocolOptions.HeaderSize)
        {
            await ReadExactStreamAsync(stream, full.AsMemory(ProtocolOptions.HeaderSize, totalLen - ProtocolOptions.HeaderSize), ct);
        }

        var filter = new GamePacketPipelineFilter(new ProtocolOptions())
        {
            Context = new EmptyAeadContext(),
        };
        var seq = new ReadOnlySequence<byte>(full);
        var reader = new SequenceReader<byte>(seq);
        using var pkt = filter.Filter(ref reader)!;
        return (pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray());
    }

    private static async Task ReadExactStreamAsync(NetworkStream stream, Memory<byte> dst, CancellationToken ct)
    {
        var off = 0;
        while (off < dst.Length)
        {
            var n = await stream.ReadAsync(dst[off..], ct);
            if (n == 0) throw new EndOfStreamException();
            off += n;
        }
    }

    [Fact]
    public async Task Fix4_GatewayServer_HoldExpirySweepTriggersObserver_AndReLoginNeverTriggersFalseExpiry()
    {
        var observer = new ExpiryTrackingLifecycleObserver();
        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-hold-sweep",
            ReconnectGraceSeconds = 0.25,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Protocol = TransportProtocol.Tcp,
            Ip = "127.0.0.1",
            Port = 0,
        });

        await using var gw = new GatewayServer(gwOpts, lifecycleObserver: observer);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        // A. 7101 登录后意外断线且不再重连 -> 网关后台巡检必须自动清理 SessionHold 并回调 OnHeldSessionExpiredAsync
        using (var c1 = new TcpClient { NoDelay = true })
        {
            await c1.ConnectAsync(ep.Address, ep.Port, cts.Token);
            var s1 = c1.GetStream();
            var auth = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(auth, 7101);
            await s1.WriteAsync(EncodeGatewayPacket(GatewayProtoIds.AuthReq, 1, auth, 0), cts.Token);
            var (_, _, res) = await ReadGatewayPacketAsync(s1, cts.Token);
            Assert.Equal(29, res.Length);
        }

        var expiredRecord = await observer.ExpiredTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(7101L, expiredRecord.RoleId);
        Assert.Equal(0, gw.SessionHold!.ActiveHeldCount);

        // B. 7102 同号顶号登录并发关闭旧连接 -> 新连接保持在线，旧连接不得将 7102 放入宽限期或误触发过期登出回调
        using var oldClient = new TcpClient { NoDelay = true };
        await oldClient.ConnectAsync(ep.Address, ep.Port, cts.Token);
        var oldStream = oldClient.GetStream();
        var authOld = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(authOld, 7102);
        await oldStream.WriteAsync(EncodeGatewayPacket(GatewayProtoIds.AuthReq, 1, authOld, 0), cts.Token);
        _ = await ReadGatewayPacketAsync(oldStream, cts.Token);

        using var newClient = new TcpClient { NoDelay = true };
        await newClient.ConnectAsync(ep.Address, ep.Port, cts.Token);
        var newStream = newClient.GetStream();
        await newStream.WriteAsync(EncodeGatewayPacket(GatewayProtoIds.AuthReq, 1, authOld, 0), cts.Token);
        _ = await ReadGatewayPacketAsync(newStream, cts.Token);
        oldClient.Close();

        await Task.Delay(500, cts.Token);
        Assert.True(gw.Sessions.TryGetByRoleId(7102, out var active) && active is { IsConnected: true });
        Assert.DoesNotContain(7102L, observer.ExpiredRoleIds);

        // C. DrainAndStopAsync + StopAsync + DisposeAsync 幂等无异常
        await gw.DrainAndStopAsync(TimeSpan.FromMilliseconds(200));
        await gw.StopAsync();
        await gw.DisposeAsync();
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ⑤：SettlementConsumerGrain 单笔抛异常时保留前置已提交 ID + 空批保护
    // ════════════════════════════════════════════════════════════════════════

    private sealed class PartialFailingSettlementProcessor : ISettlementEventProcessor
    {
        public bool FailOnEvent3 { get; set; } = true;
        public ConcurrentBag<long> AppliedEvents { get; } = [];

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct)
        {
            if (evt.EventId == 103 && FailOnEvent3)
            {
                throw new InvalidOperationException("Simulated transient DB blip on event 103.");
            }

            AppliedEvents.Add(evt.EventId);
            return ValueTask.FromResult(true);
        }
    }

    [Fact]
    public async Task Fix5_SettlementConsumerGrain_PreservesEarlierCommittedIdsWhenLaterEventThrows()
    {
        var siloPort = GetFreeTcpPort();
        var gwPort = GetFreeTcpPort();
        var processor = new PartialFailingSettlementProcessor();

        using var host = new HostBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: siloPort, gatewayPort: gwPort, clusterId: "fix113-settle", serviceId: "fix113-svc");
                silo.ConfigureServices(services => services.AddSingleton<ISettlementEventProcessor>(processor));
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var grain = grains.GetGrain<ISettlementConsumerGrain>(9100);

            var empty = await grain.ConsumeBatchAsync([]);
            Assert.Empty(empty.CommittedEventIds);
            Assert.Empty(empty.FailedEventIds);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var batch = new List<SettlementEventDto>
            {
                new(101, 1, 1, now, 1, 1, 2, 1, 10, 0),
                new(102, 1, 1, now, 1, 1, 2, 2, 20, 0),
                new(103, 1, 1, now, 1, 1, 2, 3, 30, 0),
                new(104, 1, 1, now, 1, 1, 2, 4, 40, 0),
            };

            // 103 抛出异常后，必须停批保持因果顺序，同时返回前置已落库的 [101, 102]，严禁丢失 WAL 提交确认！
            var firstResult = await grain.ConsumeBatchAsync(batch);
            Assert.Equal([101L, 102L], firstResult.CommittedEventIds);
            Assert.Equal([103L, 104L], firstResult.FailedEventIds);

            // DB 恢复后重放全批：101/102 由热缓存幂等识别为重复并确认，103/104 完成落库
            processor.FailOnEvent3 = false;
            var replayResult = await grain.ConsumeBatchAsync(batch);
            Assert.Equal([101L, 102L, 103L, 104L], replayResult.CommittedEventIds);
            Assert.Equal([101L, 102L], replayResult.DuplicateEventIds);
            Assert.Empty(replayResult.FailedEventIds);
            Assert.Equal([101L, 102L, 103L, 104L], processor.AppliedEvents.OrderBy(x => x).ToArray());
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ⑥ & ⑦：OuterPlaneBridge 截断防护 + 组件双释放 + 经典场景残留 pooled 回收
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Fix6_OuterBridge_TruncatedOrNegativeWalAckPayload_DoesNotSynthesizeZeroEventIds()
    {
        var replyMode = 0; // 0 = truncated (declared 10, only 1 item), 1 = negative count
        await using var fakeOuter = new InternalRpcServer(
            new IPEndPoint(IPAddress.Loopback, 0),
            async (conn, frame) =>
            {
                using (frame)
                {
                    if (frame.Kind == InternalFrameKind.RpcRequest && frame.ProtoId == 107)
                    {
                        byte[] reply;
                        if (Volatile.Read(ref replyMode) == 0)
                        {
                            reply = new byte[12];
                            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(0, 4), 10);
                            BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(4, 8), 555L);
                        }
                        else
                        {
                            reply = new byte[4];
                            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(0, 4), -5);
                        }

                        await conn.SendFrameAsync(
                            InternalFrameKind.RpcResponse,
                            frame.ProtoId,
                            frame.MessageId,
                            frame.RoleId,
                            frame.SceneId,
                            reply,
                            flags: 1);
                    }
                }
            });
        fakeOuter.Start();

        await using var bridge = new OuterPlaneBridge("battle-node-113");
        await bridge.ConnectOuterSiloAsync(fakeOuter.BoundEndPoint!);

        var records = new OuterWalRecord[]
        {
            new(555L, 1, 3001, 123456, 1, 10, 2, 20, 100, 1),
        };

        var acked1 = await bridge.ConsumeWalSettlementBatchAsync(3001, records);
        Assert.Equal([555L], acked1); // 绝不能构造长度为 10、末尾含 9 个 0L 的伪造确认数组

        Volatile.Write(ref replyMode, 1);
        var acked2 = await bridge.ConsumeWalSettlementBatchAsync(3001, records);
        Assert.Empty(acked2);

        await bridge.DisposeAsync();
        await bridge.DisposeAsync();
    }

    [Fact]
    public async Task Fix7_BattleAndGatewayComponents_DoubleDisposeAndLeftoverSceneBuffers_Safe()
    {
        var ep = new IPEndPoint(IPAddress.Loopback, 0);
        var battle = new BattleNodeServer("battle-dbl-dispose", ep, tickIntervalMs: 50, NullLogger.Instance);
        battle.Start();

        var classicScene = battle.GetOrCreateScene(4001);
        var ecsFactory = new EcsSceneActorFactory();
        var battleEcs = new BattleNodeServer("battle-ecs-dispose", ep, tickIntervalMs: 50, NullLogger.Instance, ecsFactory);
        battleEcs.Start();
        var ecsScene = battleEcs.GetOrCreateSceneActor(4002);

        // 在未消耗的离线场景中也测试残余 RentedPayload 的独立回收与二次 DisposeAsync 安全性
        await using var unstartedClassic = new SceneInstance(4003, battle);
        var rented = ArrayPool<byte>.Shared.Rent(64);
        Assert.True(unstartedClassic.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerPacket,
            RoleId = 1,
            GatewayNodeId = "gw-1",
            ProtoId = 13001,
            MessageId = 1,
            RentedPayload = rented,
            PayloadLength = 16,
        }));
        await unstartedClassic.DisposeAsync();
        await unstartedClassic.DisposeAsync();

        await classicScene.DisposeAsync();
        await ecsScene.DisposeAsync();
        await battle.StopAsync();
        await battle.DisposeAsync();
        await battleEcs.StopAsync();
        await battleEcs.DisposeAsync();

        var dispatcher = new ShardedOutboundDispatcher(new SessionRegistry(), new GatewayOpts(), NullLogger.Instance);
        await dispatcher.DisposeAsync();
        await dispatcher.DisposeAsync();

        var sampler = new NetworkMetricsSampler("gw-113", new TransportMetrics());
        sampler.Start();
        await sampler.DisposeAsync();
        await sampler.DisposeAsync();
    }
}
