using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Cluster;
using Pixiu.Config;
using Pixiu.Ecs;
using Pixiu.Gateway.Core;
using Pixiu.InternalRpc;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Persistence;
using Pixiu.Protocol;
using Pixiu.Sync;
using Pixiu.Transport;
using Pixiu.Transport.Connections;
using Xunit;
using GatewayOpts = Pixiu.Gateway.Core.GatewayOptions;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 验证 1.1.1 版本中 6 项核心 P0/P1 生产缺陷修复及工程化增强的回归测试集。
/// </summary>
public sealed class ProductionFix111Tests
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
    // 修复 ①：PipeConnectionBase + GatewaySession 发送超时 UAF 防护
    // ════════════════════════════════════════════════════════════════════════

    private sealed class ControlledSlowPipeConnection : PipeConnectionBase
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[]? SnapshotAtStart { get; private set; }
        public byte[]? SnapshotAtExit { get; private set; }

        public ControlledSlowPipeConnection(long id, TransportServerOptions options)
            : base(id, options, new TransportMetrics(), NullLogger.Instance)
        {
        }

        public override TransportProtocol Protocol => TransportProtocol.Tcp;

        protected override void CloseUnderlying(CloseReason reason)
        {
        }

        protected override async ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            SnapshotAtStart = data.ToArray();
            SendStarted.TrySetResult();

            // 故意忽略 cancellationToken，模拟内核态/底层 Socket 写操作卡顿滞后于外层超时取消
            await ReleaseSend.Task.ConfigureAwait(false);

            // 若在发送未完成时底层 ArrayPool buffer 被提前 Return 并借出覆写，此处读出的内容将被污染
            SnapshotAtExit = data.ToArray();
            SendExited.TrySetResult();
        }
    }

    [Fact]
    public async Task Fix1_PipeConnectionAndGatewaySession_SendTimeout_DoesNotReturnArrayPoolEarlyOrCorruptInFlightBuffer()
    {
        var opts = new TransportServerOptions
        {
            SendTimeoutMs = 60,
            IdleTimeoutSeconds = 30
        };
        var protoOpts = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance };

        // 场景 A：SendRawAsync 在 timeout 后的 drain 宽限期内退出，SendAsync 必须等待 rawTask 结束才返回，绝不 UAF
        var graceConn = new ControlledSlowPipeConnection(101, opts);
        var graceSession = new GatewaySession(protoOpts);
        graceSession.Attach(graceConn);

        var payloadA = Enumerable.Range(1, 128).Select(i => (byte)(i & 0xFF)).ToArray();
        var sendTaskA = graceSession.SendPacketAsync(1001, 7, (ReadOnlyMemory<byte>)payloadA).AsTask();

        await graceConn.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(120);
        Assert.False(sendTaskA.IsCompleted, "SendRawAsync 仍在运行时 PipeConnectionBase.SendAsync 不得提前返回");

        graceConn.ReleaseSend.TrySetResult();
        await sendTaskA.WaitAsync(TimeSpan.FromSeconds(5));
        await graceConn.SendExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(graceConn.SnapshotAtStart, graceConn.SnapshotAtExit);

        // 场景 B：SendRawAsync 卡死超过 DrainSendTaskAsync 宽限（500ms），触发 TimeoutException；
        // GatewaySession.SendBatchAsync 与 SendPacketAsync（SendPooledAndReturnAsync）均须抛出 TimeoutException 并跳过 ArrayPool.Return，
        // 后续 ArrayPool 同桶重借并全量覆写 0xEE 不得污染两个在途缓冲区。
        var wedgedConn = new ControlledSlowPipeConnection(102, opts);
        var wedgedSession = new GatewaySession(protoOpts);
        wedgedSession.Attach(wedgedConn);

        var wedgedConnPkt = new ControlledSlowPipeConnection(103, opts);
        var wedgedSessionPkt = new GatewaySession(protoOpts);
        wedgedSessionPkt.Attach(wedgedConnPkt);

        var payloadB = Enumerable.Range(0, 200).Select(i => (byte)(0x40 + (i % 31))).ToArray();
        var batchPayload = new OutboundFrame[1];
        batchPayload[0] = new OutboundFrame(2002, 9, payloadB);

        var batchTask = wedgedSession.SendBatchAsync(batchPayload).AsTask();
        var pktTask = wedgedSessionPkt.SendPacketAsync(2003, 10, (ReadOnlyMemory<byte>)payloadB).AsTask();
        await Task.WhenAll(
            wedgedConn.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            wedgedConnPkt.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        await Assert.ThrowsAsync<TimeoutException>(async () => await batchTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<TimeoutException>(async () => await pktTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(CloseReason.SendTimeout, wedgedSession.CloseReason);
        Assert.Equal(CloseReason.SendTimeout, wedgedSessionPkt.CloseReason);

        var rented = new List<byte[]>(64);
        for (var i = 0; i < 64; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(256);
            Array.Fill(buf, (byte)0xEE);
            rented.Add(buf);
        }
        foreach (var buf in rented) ArrayPool<byte>.Shared.Return(buf);

        wedgedConn.ReleaseSend.TrySetResult();
        wedgedConnPkt.ReleaseSend.TrySetResult();
        await Task.WhenAll(
            wedgedConn.SendExited.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            wedgedConnPkt.SendExited.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.NotNull(wedgedConn.SnapshotAtStart);
        Assert.Equal(wedgedConn.SnapshotAtStart, wedgedConn.SnapshotAtExit);
        Assert.NotNull(wedgedConnPkt.SnapshotAtStart);
        Assert.Equal(wedgedConnPkt.SnapshotAtStart, wedgedConnPkt.SnapshotAtExit);

        await graceConn.DisposeAsync();
        await wedgedConn.DisposeAsync();
        await wedgedConnPkt.DisposeAsync();
    }

    [Fact]
    public async Task Fix1_ExternalCancelAndConcurrentCloseDuringWedgedSend_PreventsEarlyArrayPoolReuse()
    {
        var opts = new TransportServerOptions
        {
            SendTimeoutMs = 0, // 禁用发送超时，专测并发 CloseAsync (!drained -> TimeoutException) 与外部取消 (OperationCanceledException)
            IdleTimeoutSeconds = 30
        };
        var protoOpts = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance };

        // 1. 并发 CloseAsync 触发 catch (Exception ex) when (IsClosed)：!drained 必须抛出 TimeoutException 阻止归还 ArrayPool
        var closedConn = new ControlledSlowPipeConnection(104, opts);
        var closedSession = new GatewaySession(protoOpts);
        closedSession.Attach(closedConn);

        using var closeCancelCts = new CancellationTokenSource();
        var payloadA = Enumerable.Range(0, 180).Select(i => (byte)(0x21 + (i % 41))).ToArray();
        var closeSendTask = closedSession.SendPacketAsync(2004, 11, (ReadOnlyMemory<byte>)payloadA, closeCancelCts.Token).AsTask();
        await closedConn.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var closeTask = closedConn.CloseAsync(CloseReason.LocalClosing).AsTask();
        await closeCancelCts.CancelAsync();

        await Assert.ThrowsAsync<TimeoutException>(async () => await closeSendTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await closeTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. 独立外部取消触发 catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !connToken.IsCancellationRequested)
        var canceledConn = new ControlledSlowPipeConnection(105, opts);
        var canceledSession = new GatewaySession(protoOpts);
        canceledSession.Attach(canceledConn);

        using var extCancelCts = new CancellationTokenSource();
        var extSendTask = canceledSession.SendPacketAsync(2005, 12, (ReadOnlyMemory<byte>)payloadA, extCancelCts.Token).AsTask();
        await canceledConn.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await extCancelCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await extSendTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // 频繁租借并覆写同尺寸 ArrayPool，验证两个尚未结束的底层发送缓冲均完好无损
        var rented = new List<byte[]>(64);
        for (var i = 0; i < 64; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(256);
            Array.Fill(buf, (byte)0xEE);
            rented.Add(buf);
        }
        foreach (var buf in rented) ArrayPool<byte>.Shared.Return(buf);

        closedConn.ReleaseSend.TrySetResult();
        canceledConn.ReleaseSend.TrySetResult();
        await Task.WhenAll(
            closedConn.SendExited.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            canceledConn.SendExited.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.NotNull(closedConn.SnapshotAtStart);
        Assert.Equal(closedConn.SnapshotAtStart, closedConn.SnapshotAtExit);
        Assert.NotNull(canceledConn.SnapshotAtStart);
        Assert.Equal(canceledConn.SnapshotAtStart, canceledConn.SnapshotAtExit);

        await closedConn.DisposeAsync();
        await canceledConn.DisposeAsync();
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ②：InternalRpcConnection 有界非阻塞发送 Channel + SendTimeout + SyncBroadcastSystem 无阻塞
    // ════════════════════════════════════════════════════════════════════════

    private sealed class SlowBlockingOutboundSink : ISceneOutboundSink
    {
        public TaskCompletionSource PushRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PushCount { get; private set; }

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload)
        {
            PushCount += roleIds.Length;
            return new ValueTask(PushRelease.Task);
        }
    }

    [Fact]
    public async Task Fix2_InternalRpcBoundedChannel_NonBlockingDrop_SendTimeout_AndNonBlockingSyncBroadcast()
    {
        // A. 验证 InternalRpcConnection 有界 Channel 在对端不读取阻塞写缓冲区时，不阻塞调用方且触发发送超时关闭
        var port = GetFreeTcpPort();
        var ep = new IPEndPoint(IPAddress.Loopback, port);
        using var listenSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listenSocket.Bind(ep);
        listenSocket.Listen(4);

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            SendBufferSize = 4096
        };
        var acceptTask = listenSocket.AcceptAsync();
        await clientSocket.ConnectAsync(ep);
        using var peerSocket = await acceptTask;
        peerSocket.ReceiveBufferSize = 4096;

        // peerSocket 故意永远不读取数据，让 Kernel TCP send window 迅速填满并挂起 SendRawFrameAsync
        await using var conn = new InternalRpcConnection(
            clientSocket,
            sendChannelCapacity: 8,
            sendTimeoutMs: 180);

        var runTask = conn.RunAsync((_, _) => ValueTask.CompletedTask);

        var bigPayload = new byte[16 * 1024];
        Array.Fill(bigPayload, (byte)0x5A);

        var dropped = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 600; i++)
        {
            if (!conn.TrySendFrame(InternalFrameKind.PushSinglePlayer, 3001, 0, 1000 + i, 1, bigPayload))
            {
                dropped++;
            }
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"TrySendFrame 不应阻塞，耗时={sw.ElapsedMilliseconds}ms");
        Assert.True(dropped > 0 || conn.FramesDropped > 0, "队列打满后应非阻塞丢帧并计数 FramesDropped");

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(conn.SendTimeouts >= 1, $"对端挂死应触发 SendTimeouts，实际={conn.SendTimeouts}");

        // B. 验证 SyncBroadcastSystem 在 ISceneOutboundSink 返回未完成 ValueTask 时不再调用 .GetAwaiter().GetResult() 死锁
        var slowSink = new SlowBlockingOutboundSink();
        var world = new EcsWorld(128);
        var aoi = new DualRingGridAoi(1500f, 6000f, 1000f);
        var sync = new SceneSyncEngine(sceneId: 201);
        var arena = new TickPayloadArena();
        var observers = new Dictionary<long, string> { [5001] = "gw-1" };
        var broadcast = new SyncBroadcastSystem(
            sceneId: 201,
            aoi: aoi,
            sync: sync,
            arena: arena,
            outbound: slowSink,
            observerGateways: observers,
            entityResolver: _ => default);

        sync.EnqueueState(5001, new AoiEntityKey(EntityKind.Monster, 1), SimProtoIds.EntityEnterNotify, 1, new byte[] { 1, 2, 3, 4 });

        var tickSw = System.Diagnostics.Stopwatch.StartNew();
        broadcast.OnTick(new SceneTickContext
        {
            SceneId = 201,
            TickNumber = 1,
            NowMs = 50,
            World = world
        });
        tickSw.Stop();

        Assert.True(tickSw.ElapsedMilliseconds < 250, $"SyncBroadcastSystem 不得同步阻塞等待 ValueTask，耗时={tickSw.ElapsedMilliseconds}ms");
        Assert.True(slowSink.PushCount >= 1);

        slowSink.PushRelease.TrySetResult();
        await Task.Delay(30);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ③：ClusterDirectoryGrain 定时驱逐僵尸节点 + Settlement DB 唯一约束契约
    // ════════════════════════════════════════════════════════════════════════

    private sealed class DbUniqueConstraintSettlementProcessor : ISettlementEventProcessor
    {
        private readonly ConcurrentDictionary<long, byte> _uniqueIndex = new();
        private int _appliedCount;
        private int _duplicateSkipCount;

        public int AppliedBusinessCount => Volatile.Read(ref _appliedCount);
        public int DuplicateIdempotentCount => Volatile.Read(ref _duplicateSkipCount);

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct)
        {
            // 模拟业务 DB 事务中的 EventId 唯一索引：首次写入成功执行业务扣减/发放；重复投递由 DB 唯一约束幂等吸收并允许推进 WAL 位点
            if (_uniqueIndex.TryAdd(evt.EventId, 1))
            {
                Interlocked.Increment(ref _appliedCount);
            }
            else
            {
                Interlocked.Increment(ref _duplicateSkipCount);
            }

            return ValueTask.FromResult(true);
        }
    }

    [Fact]
    public async Task Fix3_ClusterDirectoryGrain_TimerAutoEvictsZombieNodes_AndSettlementReliesOnDbUniqueConstraint()
    {
        var siloPort = GetFreeTcpPort();
        var gwPort = GetFreeTcpPort();
        var dbProcessor = new DbUniqueConstraintSettlementProcessor();

        using var host = new HostBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: siloPort, gatewayPort: gwPort, clusterId: "fix3-cluster", serviceId: "fix3-svc");
                silo.ConfigureServices(services =>
                {
                    services.AddSingleton(new ClusterDirectoryOptions
                    {
                        EvictionSweepInterval = TimeSpan.FromMilliseconds(50),
                        StaleNodeTimeout = TimeSpan.FromSeconds(5)
                    });
                    services.AddSingleton<ISettlementEventProcessor>(dbProcessor);
                });
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var dir = grains.GetGrain<IClusterDirectoryGrain>(0);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var staleTs = now - TimeSpan.FromSeconds(10).TotalMilliseconds;

            await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                "battle-zombie", (byte)ClusterNodeRole.Battle, "127.0.0.1", 19001,
                (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 1, (long)staleTs));
            await dir.TryRegisterSceneAsync(99001, "scene-zombie", "battle-zombie");

            await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                "battle-alive", (byte)ClusterNodeRole.Battle, "127.0.0.1", 19002,
                (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 0, now));

            await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                "silo-zombie", (byte)ClusterNodeRole.OuterSilo, "127.0.0.1", 19101,
                (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 0, (long)staleTs));
            await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                "silo-alive", (byte)ClusterNodeRole.OuterSilo, "127.0.0.1", 19102,
                (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 0, now));

            await dir.RegisterGatewayIngressAsync("gw-shared", "silo-zombie", "127.0.0.1", 19101);
            await dir.RegisterGatewayIngressAsync("gw-shared", "silo-alive", "127.0.0.1", 19102);

            for (var i = 0; i < 7; i++)
            {
                await Task.Delay(50);
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                    "battle-alive", (byte)ClusterNodeRole.Battle, "127.0.0.1", 19002,
                    (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 0, ts));
                await dir.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                    "silo-alive", (byte)ClusterNodeRole.OuterSilo, "127.0.0.1", 19102,
                    (byte)ClusterNodeStatus.Healthy, 0.1, 1.0, 0, 0, ts));
            }

            var healthyBattles = await dir.GetHealthyNodesByRoleAsync((byte)ClusterNodeRole.Battle);
            Assert.DoesNotContain(healthyBattles, n => n.NodeId == "battle-zombie");
            Assert.Contains(healthyBattles, n => n.NodeId == "battle-alive");

            var resolved = await dir.GetSceneRouteAsync(99001);
            Assert.Null(resolved);

            var gwRoutes = await dir.GetGatewayIngressRoutesAsync("gw-shared");
            Assert.DoesNotContain(gwRoutes, r => r.SiloNodeId == "silo-zombie");
            Assert.Contains(gwRoutes, r => r.SiloNodeId == "silo-alive");

            // 验证 IdempotencyLedger 明确是有界环形热缓存（capacity 最小 64，第 65 条会覆盖最旧事件 1）
            var hotCache = new IdempotencyLedger(capacity: 64);
            for (long id = 1; id <= 64; id++)
            {
                Assert.True(hotCache.TryMarkProcessed(id));
            }
            Assert.False(hotCache.TryMarkProcessed(1));
            Assert.True(hotCache.TryMarkProcessed(65)); // 环绕淘汰 eventId=1
            Assert.True(hotCache.TryMarkProcessed(1));  // 热缓存已失忆，证明不得单靠内存账本做持久化去重

            // 验证跨 Grain 实例（模拟冷启动/驱逐后缓存失效）重放同一 EventId 时，由 ISettlementEventProcessor 的 DB 唯一约束实现最终 Exact-Once
            var evt = new SettlementEventDto(
                EventId: 10001L, Kind: 1, SceneId: 9001, TimestampMs: now,
                ActorKind: 1, ActorId: 8001, TargetKind: 2, TargetId: 90001, Param1: 500, Param2: 0);

            var grain1 = grains.GetGrain<ISettlementConsumerGrain>(8001);
            var batch1 = await grain1.ConsumeBatchAsync([evt]);
            Assert.Single(batch1.CommittedEventIds);
            Assert.Empty(batch1.DuplicateEventIds);

            var grain2 = grains.GetGrain<ISettlementConsumerGrain>(8002);
            var batch2 = await grain2.ConsumeBatchAsync([evt]);
            Assert.Single(batch2.CommittedEventIds);
            Assert.Equal(1, dbProcessor.AppliedBusinessCount);
            Assert.Equal(1, dbProcessor.DuplicateIdempotentCount);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ④：OuterPlaneBridge 不可变快照 Mesh + OuterIngressServer 跨 Silo 转发 + 可插拔集群配置
    // ════════════════════════════════════════════════════════════════════════

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private sealed class CustomTestClusteringConfigurator : IOuterSiloClusteringConfigurator
    {
        public string ProviderName => "CustomInMemoryTest";
        public bool WasInvoked { get; private set; }

        public void Configure(ISiloBuilder silo, PixiuOuterNodeConfig config)
        {
            WasInvoked = true;
            silo.UseLocalhostClustering(
                siloPort: config.SiloPort,
                gatewayPort: config.OrleansGatewayPort,
                clusterId: config.ClusterId,
                serviceId: config.ServiceId);
        }
    }

    [Fact]
    public async Task Fix4_OuterPlaneBridgeMesh_CrossSiloRelayWithWarning_AndPluggableClustering()
    {
        var silo1Port = GetFreeTcpPort();
        var silo1GwPort = GetFreeTcpPort();
        var silo2Port = GetFreeTcpPort();
        var silo2GwPort = GetFreeTcpPort();
        var ingress1Port = GetFreeTcpPort();
        var ingress2Port = GetFreeTcpPort();

        var primaryEp = new IPEndPoint(IPAddress.Loopback, silo1Port);

        using var host1 = new HostBuilder()
            .UseOrleans(silo =>
            {
                silo.Configure<ClusterOptions>(o =>
                {
                    o.ClusterId = "fix4-mesh";
                    o.ServiceId = "fix4-svc";
                });
                silo.ConfigureEndpoints(IPAddress.Loopback, silo1Port, silo1GwPort);
                silo.UseDevelopmentClustering(primaryEp);
            })
            .Build();

        using var host2 = new HostBuilder()
            .UseOrleans(silo =>
            {
                silo.Configure<ClusterOptions>(o =>
                {
                    o.ClusterId = "fix4-mesh";
                    o.ServiceId = "fix4-svc";
                });
                silo.ConfigureEndpoints(IPAddress.Loopback, silo2Port, silo2GwPort);
                silo.UseDevelopmentClustering(primaryEp);
            })
            .Build();

        await host1.StartAsync();
        await host2.StartAsync();

        var logger2 = new CapturingLogger();
        var ingress1 = new OuterIngressServer(
            new IPEndPoint(IPAddress.Loopback, ingress1Port),
            host1.Services.GetRequiredService<IGrainFactory>(),
            siloNodeId: "outer-silo-1",
            advertisedHost: "127.0.0.1",
            heartbeatInterval: TimeSpan.FromMilliseconds(150));
        var ingress2 = new OuterIngressServer(
            new IPEndPoint(IPAddress.Loopback, ingress2Port),
            host2.Services.GetRequiredService<IGrainFactory>(),
            siloNodeId: "outer-silo-2",
            advertisedHost: "127.0.0.1",
            logger: logger2,
            enableClusterDirectoryRegistration: true,
            heartbeatInterval: TimeSpan.FromMilliseconds(150));

        ingress1.Start();
        ingress2.Start();

        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-alpha",
            Transport = new TransportServerOptions { MaxConnections = 256, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
            OutboundShardCount = 2
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var bridge = new OuterPlaneBridge("gw-alpha");
        await using var gateway = new GatewayServer(gwOpts, outerForwarder: bridge);
        bridge.AttachOutbound(gateway.Outbound);
        gateway.Start();

        var tcpEp = gateway.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var playerA = new TcpTestClient(gwOpts.Protocol);
        await using var playerB = new TcpTestClient(gwOpts.Protocol);

        try
        {
            await bridge.ConnectOuterSiloAsync(new IPEndPoint(IPAddress.Loopback, ingress1Port), "outer-silo-1");
            await bridge.ConnectOuterSiloAsync(new IPEndPoint(IPAddress.Loopback, ingress1Port), "outer-silo-1");
            Assert.Equal(1, bridge.ConnectedSiloCount);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var healthy = await bridge.ListHealthyOuterSilosAsync();
                if (healthy.Count >= 2)
                {
                    await bridge.SyncSiloTopologyAsync(healthy);
                    if (bridge.ConnectedSiloCount >= 2)
                    {
                        break;
                    }
                }
                await Task.Delay(50);
            }
            Assert.Equal(2, bridge.ConnectedSiloCount);

            Assert.True(await bridge.DisconnectOuterSiloAsync(new IPEndPoint(IPAddress.Loopback, ingress2Port)));
            Assert.Equal(1, bridge.ConnectedSiloCount);

            var dir = host1.Services.GetRequiredService<IGrainFactory>().GetGrain<IClusterDirectoryGrain>(0);
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var routes = await dir.GetGatewayIngressRoutesAsync("gw-alpha");
                if (routes.Length == 1 && routes[0].SiloNodeId == "outer-silo-1")
                {
                    break;
                }
                await Task.Delay(30);
            }

            await playerA.ConnectAsync(tcpEp);
            await playerB.ConnectAsync(tcpEp);
            Assert.True((await playerA.AuthenticateAsync(9001)).Ok);
            Assert.True((await playerB.AuthenticateAsync(9002)).Ok);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await ingress2.PushSinglePlayerAsync("gw-alpha", 9001, 4101, 1, Encoding.UTF8.GetBytes("hello-relay-single"), cts.Token);
            var pktA1 = await playerA.ReceiveAsync(cts.Token);
            Assert.Equal((ushort)4101, pktA1.ProtoId);
            Assert.Equal("hello-relay-single", Encoding.UTF8.GetString(pktA1.Payload));

            await ingress2.PushMultiPlayerAsync("gw-alpha", new long[] { 9001L, 9002L }, 4102, 2, 0, Encoding.UTF8.GetBytes("hello-relay-multi"), cts.Token);
            var pktA2 = await playerA.ReceiveAsync(cts.Token);
            var pktB2 = await playerB.ReceiveAsync(cts.Token);
            Assert.Equal((ushort)4102, pktA2.ProtoId);
            Assert.Equal("hello-relay-multi", Encoding.UTF8.GetString(pktA2.Payload));
            Assert.Equal((ushort)4102, pktB2.ProtoId);
            Assert.Equal("hello-relay-multi", Encoding.UTF8.GetString(pktB2.Payload));

            Assert.True(ingress2.LocalPeerMissWarnings >= 2);
            Assert.True(ingress2.CrossSiloRelaysSent >= 2);
            Assert.True(ingress1.CrossSiloRelaysDelivered >= 2);
            Assert.Contains(logger2.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("gw-alpha", StringComparison.Ordinal));

            var missingPayload = new byte[] { (byte)'x' };
            await ingress2.PushSinglePlayerAsync("gw-nonexistent", 9003, 4103, 3, missingPayload, cts.Token);
            Assert.True(ingress2.PushesDroppedGatewayNotFound >= 1);
        }
        finally
        {
            await playerB.DisposeAsync();
            await playerA.DisposeAsync();
            await gateway.DisposeAsync();
            await bridge.DisposeAsync();
            await ingress2.DisposeAsync();
            await ingress1.DisposeAsync();
            await host2.StopAsync();
            await host1.StopAsync();
        }

        // B. 验证可插拔集群配置扩展点：内置 Localhost / 自定义 IOuterSiloClusteringConfigurator / OuterHostBootstrap / 未知提供程序快速失败
        var plugin = new CustomTestClusteringConfigurator();
        var customCfg = new PixiuOuterNodeConfig
        {
            ClusteringProvider = "CustomInMemoryTest",
            SiloPort = GetFreeTcpPort(),
            OrleansGatewayPort = GetFreeTcpPort(),
            RpcPort = GetFreeTcpPort()
        };
        using var customHost = new HostBuilder()
            .UseOrleans(silo => silo.ConfigurePixiuClustering(customCfg, [plugin]))
            .Build();
        Assert.True(plugin.WasInvoked);

        var bootstrapArgs = new[]
        {
            "--ClusteringProvider=Localhost",
            $"--SiloPort={GetFreeTcpPort()}",
            $"--OrleansGatewayPort={GetFreeTcpPort()}",
            $"--RpcPort={GetFreeTcpPort()}"
        };
        using var builtOuterHost = OuterHostBootstrap.BuildHost(bootstrapArgs);
        Assert.NotNull(builtOuterHost);

        var unknownCfg = new PixiuOuterNodeConfig
        {
            ClusteringProvider = "UnsupportedClusterProvider",
            SiloPort = GetFreeTcpPort(),
            OrleansGatewayPort = GetFreeTcpPort()
        };
        Assert.Throws<InvalidOperationException>(() =>
            new HostBuilder().UseOrleans(silo => silo.ConfigurePixiuClustering(unknownCfg)).Build());
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ⑤：ShardedOutboundDispatcher 离线玩家 grouped 字典即时剔除 + 低频惰性清理
    // ════════════════════════════════════════════════════════════════════════

    private sealed class DummyClosedConnection : PipeConnectionBase
    {
        public DummyClosedConnection(long id)
            : base(id, new TransportServerOptions(), new TransportMetrics(), NullLogger.Instance)
        {
        }

        public override TransportProtocol Protocol => TransportProtocol.Tcp;

        protected override void CloseUnderlying(CloseReason reason)
        {
        }

        protected override ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Fix5_ShardedOutboundDispatcher_PrunesOfflineBuffersImmediatelyAndLazily()
    {
        var registry = new SessionRegistry();
        var protoOpts = new ProtocolOptions();
        await using var dispatcher = new ShardedOutboundDispatcher(
            registry,
            shardCount: 1,
            idleBufferPruneIntervalMs: 60);

        // 1. 直接给已离线玩家投递：派发清理后立即 Remove，TotalTrackedRoleBuffers 归零
        for (long rid = 1; rid <= 300; rid++)
        {
            dispatcher.TryEnqueue(rid, 1001, 1, new byte[] { 1, 2, 3 });
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && (dispatcher.TotalDroppedOffline < 300 || dispatcher.TotalTrackedRoleBuffers > 0))
        {
            await Task.Delay(20);
        }

        Assert.Equal(300, dispatcher.TotalDroppedOffline);
        Assert.Equal(0, dispatcher.TotalTrackedRoleBuffers);
        Assert.True(dispatcher.TotalPrunedOfflineBuffers >= 300);

        // 2. 先绑定在线会话并入队派发（保留热缓存 lanes 在 grouped 中），随后静默 Unregister 且不再发送任何帧，等待惰性清理回收
        var sessions = new List<GatewaySession>(150);
        for (long rid = 1001; rid <= 1150; rid++)
        {
            var conn = new DummyClosedConnection(rid);
            var s = new GatewaySession(protoOpts)
            {
                RoleId = rid,
                IsAuthenticated = true
            };
            s.Attach(conn);
            registry.Register(s);
            registry.BindRole(rid, s);
            sessions.Add(s);
            dispatcher.TryEnqueue(rid, 1002, 1, new byte[] { 4, 5 }, OutboundPriority.Low);
        }

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && dispatcher.TotalDispatched < 150)
        {
            await Task.Delay(20);
        }
        Assert.True(dispatcher.TotalTrackedRoleBuffers > 0, "在线玩家热缓冲条目应先保留");

        foreach (var s in sessions)
        {
            registry.Unregister(s);
        }

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && dispatcher.TotalTrackedRoleBuffers > 0)
        {
            await Task.Delay(25);
        }
        Assert.Equal(0, dispatcher.TotalTrackedRoleBuffers);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 修复 ⑥：SyncBroadcastSystem Resync 有序性 + SharedBatchKey byte[] 引用判等 + BattleNodeServer Ecs 接入
    // ════════════════════════════════════════════════════════════════════════

    private sealed class FixedSceneAuthenticator(string battleNodeId, long sceneId) : IGatewayAuthenticator
    {
        public ValueTask<AuthResult> AuthenticateAsync(
            GatewaySession session,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            var roleId = payload.Length >= 8
                ? BinaryPrimitives.ReadInt64BigEndian(payload.Span[..8])
                : session.SessionId;
            var seed = (uint)Random.Shared.Next(1, int.MaxValue);
            return ValueTask.FromResult(new AuthResult(
                true, roleId, roleId, seed, $"ecs:{sceneId}", battleNodeId, sceneId));
        }
    }

    private sealed class RecordingOutboundSink : ISceneOutboundSink
    {
        public ConcurrentQueue<(long[] Roles, ushort ProtoId, byte[] Payload)> SharedBatches { get; } = new();

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload)
        {
            SharedBatches.Enqueue((roleIds.ToArray(), protoId, payload.ToArray()));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CallbackResyncProvider(Action<long, List<SyncFrame>> callback) : IResyncSnapshotProvider
    {
        public void BuildResyncFrames(long observerRoleId, List<SyncFrame> output) => callback(observerRoleId, output);
    }

    [Fact]
    public async Task Fix6_SyncBroadcastResyncOrder_SharedBatchKeyRefEquality_AndBattleNodeServerEcsIntegration()
    {
        // A + B：通过 SceneSyncEngine.FlushAll -> SyncBroadcastSystem.OnTick 完整路径验证：
        // (1) Resync Begin -> 中间 Enter -> Resync End 不与 7001 的同数组共享帧抢跑乱序；
        // (2) 7001 与 7003 接收两个不同 byte[] 实例（同偏移/同长度/同ProtoId/同MessageId），SharedBatchKey 按 ReferenceEquals 准确拆批
        var sink = new RecordingOutboundSink();
        var world = new EcsWorld(128);
        var aoi = new DualRingGridAoi(1500f, 6000f, 1000f);
        byte[] sharedEnterBytes = [1, 2, 3, 4, 5, 6, 7, 8];

        var resyncProvider = new CallbackResyncProvider((_, output) =>
        {
            output.Add(new SyncFrame(SimProtoIds.EntityEnterNotify, 1, sharedEnterBytes));
        });
        var sync = new SceneSyncEngine(
            sceneId: 8800,
            options: new SceneSyncOptions { MaxStateFramesPerObserver = 2 },
            resyncProvider: resyncProvider);
        var arena = new TickPayloadArena();
        var observers = new Dictionary<long, string>
        {
            [7001] = "gw-1",
            [7002] = "gw-1",
            [7003] = "gw-1"
        };
        var broadcast = new SyncBroadcastSystem(8800, aoi, sync, arena, sink, observers, _ => default);

        // 先让 7001 保持在预算以内（写入 _coalesceMap）
        sync.EnqueueState(7001, new AoiEntityKey(EntityKind.Monster, 1), SimProtoIds.EntityEnterNotify, 1, sharedEnterBytes);
        // 让 7002 超过 MaxStateFramesPerObserver=2 触发全量 Resync（EmitFrame Begin -> sharedEnterBytes -> End）
        for (var i = 0; i < 3; i++)
        {
            sync.EnqueueState(7002, new AoiEntityKey(EntityKind.Monster, 2 + i), SimProtoIds.EntityEnterNotify, (uint)(2 + i), sharedEnterBytes);
        }

        // 在同一 Tick 向 7001 与 7003 投递两个相同内容长度/偏移/ProtoId/MsgId 但不同引用的 byte[] 数组
        byte[] distinctBufA = "AAAA-001"u8.ToArray();
        byte[] distinctBufB = "BBBB-002"u8.ToArray();
        sync.EnqueueSnapshot(7001, new AoiEntityKey(EntityKind.Monster, 10), SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 99, distinctBufA);
        sync.EnqueueSnapshot(7003, new AoiEntityKey(EntityKind.Monster, 10), SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 99, distinctBufA);
        sync.EnqueueSnapshot(7001, new AoiEntityKey(EntityKind.Monster, 11), SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 99, distinctBufB);
        sync.EnqueueSnapshot(7003, new AoiEntityKey(EntityKind.Monster, 11), SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 99, distinctBufB);

        broadcast.OnTick(new SceneTickContext
        {
            SceneId = 8800,
            TickNumber = 1,
            NowMs = 50,
            World = world
        });

        var sentFor7002State = sink.SharedBatches
            .Where(b => Array.IndexOf(b.Roles, 7002L) >= 0 &&
                        (b.ProtoId == SyncProtocolIds.SceneResyncBeginNotify ||
                         b.ProtoId == SimProtoIds.EntityEnterNotify ||
                         b.ProtoId == SyncProtocolIds.SceneResyncEndNotify))
            .Select(b => b.ProtoId)
            .ToList();

        Assert.Equal(
            [SyncProtocolIds.SceneResyncBeginNotify, SimProtoIds.EntityEnterNotify, SyncProtocolIds.SceneResyncEndNotify],
            sentFor7002State);

        var moveBatches = sink.SharedBatches
            .Where(b => b.ProtoId == SimProtoIds.EntityMoveSnapshot)
            .ToList();
        Assert.Equal(2, moveBatches.Count);
        Assert.Contains(moveBatches, b => b.Payload.SequenceEqual(distinctBufA) && b.Roles.SequenceEqual([7001L, 7003L]));
        Assert.Contains(moveBatches, b => b.Payload.SequenceEqual(distinctBufB) && b.Roles.SequenceEqual([7001L, 7003L]));

        // C. 端到端集成：GatewayServer + BattlePlaneBridge + BattleNodeServer(EcsSceneActorFactory) + TcpTestClient
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var battleServer = new BattleNodeServer(
            "battle-ecs-1",
            new IPEndPoint(IPAddress.Loopback, 0),
            tickIntervalMs: 50,
            logger: null,
            sceneFactory: new EcsSceneActorFactory());
        battleServer.Start();

        var gwOpts = new GatewayOpts
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-ecs-1",
            Transport = new TransportServerOptions { MaxConnections = 1000, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
            OutboundShardCount = 4
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var bridge = new BattlePlaneBridge("gw-ecs-1");
        await bridge.ConnectBattleNodeAsync("battle-ecs-1", battleServer.BoundEndPoint!, cts.Token);

        await using var gateway = new GatewayServer(
            gwOpts,
            authenticator: new FixedSceneAuthenticator("battle-ecs-1", 8801),
            battleForwarder: bridge);
        bridge.AttachOutbound(gateway.Outbound);
        gateway.Start();

        var tcpEp = gateway.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var playerA = new TcpTestClient(gwOpts.Protocol);
        await using var playerB = new TcpTestClient(gwOpts.Protocol);
        await playerA.ConnectAsync(tcpEp);
        await playerB.ConnectAsync(tcpEp);

        var authA = await playerA.AuthenticateAsync(10001);
        var authB = await playerB.AuthenticateAsync(10002);
        Assert.True(authA.Ok && authB.Ok);

        const long sceneId = 8801;
        Assert.True(await bridge.EnterSceneAsync("battle-ecs-1", sceneId, 10001, 100f, 100f, 0f, cts.Token));
        Assert.True(await bridge.EnterSceneAsync("battle-ecs-1", sceneId, 10002, 200f, 200f, 0f, cts.Token));

        Assert.True(battleServer.TryGetScene<EcsSceneInstance>(sceneId, out var ecsScene));
        Assert.NotNull(ecsScene);

        var ecsDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < ecsDeadline && ecsScene.PlayerCount < 2)
        {
            await Task.Delay(25, cts.Token);
        }
        Assert.Equal(2, ecsScene.PlayerCount);

        var movePayload = new byte[12];
        BinaryPrimitives.WriteSingleBigEndian(movePayload.AsSpan(0, 4), 150.5f);
        BinaryPrimitives.WriteSingleBigEndian(movePayload.AsSpan(4, 4), 250.25f);
        await playerA.SendAsync(BattleProtoIds.PlayerMoveSync, 77, movePayload);

        var recvAProtos = new List<ushort>();
        for (var i = 0; i < 4; i++)
        {
            var pkt = await playerA.ReceiveAsync(cts.Token);
            recvAProtos.Add(pkt.ProtoId);
            if (pkt.ProtoId == SimProtoIds.EntityMoveSnapshot) break;
        }
        Assert.Contains(SimProtoIds.EntityMoveSnapshot, recvAProtos);

        var recvBProtos = new List<ushort>();
        for (var i = 0; i < 4; i++)
        {
            var pkt = await playerB.ReceiveAsync(cts.Token);
            recvBProtos.Add(pkt.ProtoId);
            if (pkt.ProtoId == SimProtoIds.EntityMoveSnapshot) break;
        }
        Assert.Contains(SimProtoIds.EntityMoveSnapshot, recvBProtos);
    }
}
