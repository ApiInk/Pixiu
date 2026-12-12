using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Pixiu.Battle.Core;
using Pixiu.Client;
using Pixiu.Gateway.Core;
using Pixiu.InternalRpc;
using Pixiu.Observability;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Protocol;
using Pixiu.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 1.0 前收官 6 大能力端到端测试：
/// 1) 安全运维控制口（AdminHttp Bearer Token + maintenance / queue-limits / session / kick）
/// 2) Orleans 全局单点定时调度协调器（IScheduledJobCoordinatorGrain）
/// 3) 慢包诊断（SlowCallMonitor）+ 轻量熔断器（CircuitBreaker）
/// 4) 网关战斗服自动服务发现（OuterPlaneBridge.ListHealthyBattleNodesAsync + BattlePlaneBridge.SyncTopologyAsync）
/// 5) 跨节点 64 位 TraceId 透传（Gateway -&gt; InternalRpc -&gt; OuterIngress -&gt; SessionAnchorGrain 与 AuditRecord）
/// 6) 通用 C# 客户端 SDK（Pixiu.Client / PixiuGameClient：TCP + WS + Brotli + 维护通知 + 断线无缝重连）
/// </summary>
public sealed class FinalSixCapabilitiesTests
{
    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task AdminHttp_BearerAuth_Maintenance_QueueLimits_SessionInspect_AndKick()
    {
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-admin-test",
            MonitoringHttpIp = "127.0.0.1",
            MonitoringHttpPort = 0,
            EnableAdminHttp = true,
            AdminBearerToken = "pixiu-prod-secret-999",
            MetricsSampleIntervalMs = 50,
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(gwOpts);
        gw.Start();

        var httpEp = gw.MonitoringEndPoint!;
        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var http = new HttpClient { BaseAddress = new Uri($"http://{httpEp.Address}:{httpEp.Port}") };

        // 1. 未携带令牌与错误令牌必须返回 401
        using (var unauth = await http.PostAsync("/admin/maintenance?enabled=true", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        }

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        using (var wrong = await http.PostAsync("/admin/maintenance?enabled=true", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // 2. 合法 Bearer Token 切维护 + 热扩排队上限 + 恢复开放
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "pixiu-prod-secret-999");
        using (var mOn = await http.PostAsync("/admin/maintenance?enabled=true&reason=OpsUpgrade", null))
        {
            Assert.Equal(HttpStatusCode.OK, mOn.StatusCode);
            Assert.Equal(GatewayServiceState.Maintenance, gw.ServiceState);
        }

        using (var qRes = await http.PostAsync("/admin/queue-limits?maxOnline=1500&admitRate=90&burst=20&maxQueue=6000", null))
        {
            Assert.Equal(HttpStatusCode.OK, qRes.StatusCode);
            Assert.NotNull(gw.LoginAdmission);
            Assert.Equal(1500, gw.LoginAdmission!.MaxOnlineRoles);
            Assert.Equal(90, gw.LoginAdmission.MaxAdmissionsPerSecond);
            Assert.Equal(6000, gw.LoginAdmission.MaxQueueSize);
        }

        using (var mOff = await http.PostAsync("/admin/maintenance?enabled=false", null))
        {
            Assert.Equal(HttpStatusCode.OK, mOff.StatusCode);
            Assert.Equal(GatewayServiceState.Open, gw.ServiceState);
        }

        // 3. 客户端上线 -> GET /admin/session 查询在线 -> POST /admin/kick 踢线
        await using var client = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
        await client.ConnectTcpAsync("127.0.0.1", tcpEp.Port);
        var auth = await client.AuthenticateByRoleIdAsync(777);
        Assert.True(auth.Success);

        var sessionJson = await http.GetStringAsync("/admin/session?roleId=777");
        Assert.Contains("\"online\":true", sessionJson, StringComparison.Ordinal);
        Assert.Contains("\"roleId\":777", sessionJson, StringComparison.Ordinal);

        using (var kickRes = await http.PostAsync("/admin/kick?roleId=777", null))
        {
            Assert.Equal(HttpStatusCode.OK, kickRes.StatusCode);
            var kickBody = await kickRes.Content.ReadAsStringAsync();
            Assert.Contains("\"kicked\":true", kickBody, StringComparison.Ordinal);
        }

        // 等待服务端关闭连接生效
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (gw.Sessions.AuthenticatedRoleCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.Equal(0, gw.Sessions.AuthenticatedRoleCount);
    }

    [Fact]
    public async Task ResilienceAndDiagnostics_CircuitBreaker_SlowCallMonitor_TraceIdFrameAndAudit()
    {
        // 1. 轻量熔断器完整状态机：Closed -> Open -> HalfOpen -> Closed
        long fakeTicks = 1_000_000;
        var breaker = new CircuitBreaker(
            failureThreshold: 3,
            openDuration: TimeSpan.FromSeconds(5),
            halfOpenMaxProbes: 1,
            timestampProvider: () => fakeTicks);

        Assert.Equal(CircuitBreakerState.Closed, breaker.State);
        Assert.True(breaker.AllowRequest());
        breaker.RecordFailure();
        breaker.RecordFailure();
        Assert.Equal(CircuitBreakerState.Closed, breaker.State);
        breaker.RecordFailure();
        Assert.Equal(CircuitBreakerState.Open, breaker.State);
        Assert.Equal(1, breaker.OpenTripCount);
        Assert.False(breaker.AllowRequest()); // 开路快速失败
        Assert.Equal(1, breaker.RejectedCount);

        // 推进 6 秒跨过冷却期 -> HalfOpen 仅允许 1 笔探针
        fakeTicks += 6 * Stopwatch.Frequency;
        Assert.Equal(CircuitBreakerState.HalfOpen, breaker.State);
        Assert.True(breaker.AllowRequest());
        Assert.False(breaker.AllowRequest()); // 第 2 笔并发探针被拦
        breaker.RecordSuccess();
        Assert.Equal(CircuitBreakerState.Closed, breaker.State);
        Assert.True(breaker.AllowRequest());

        // 2. 跨节点 64 位 TraceId 在 InternalRpc 帧中透明编解码（零破坏逻辑 Flags 与载荷）
        var traceId = PixiuTraceContext.NextTraceId();
        Assert.True(traceId > 0);
        var wireLen = InternalFrameCodec.EncodeSinglePooled(
            InternalFrameKind.ForwardPlayerPacket,
            flags: 0x05,
            protoId: 16001,
            messageId: 42,
            roleId: 9001,
            sceneId: 100001,
            payload: "hello-trace"u8,
            out var rented,
            traceId: traceId);
        try
        {
            var seq = new ReadOnlySequence<byte>(rented, 0, wireLen);
            Assert.True(InternalFrameCodec.TryDecode(ref seq, out var decoded));
            Assert.NotNull(decoded);
            using (decoded)
            {
                Assert.Equal(traceId, decoded.TraceId);
                Assert.Equal((byte)0x05, decoded.Flags);
                Assert.Equal("hello-trace", Encoding.UTF8.GetString(decoded.PayloadSpan));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        // 3. 慢包诊断监视器 + 审计日志 TraceId 字段落盘验证
        SlowCallRecord? capturedSlow = null;
        var monitor = new SlowCallMonitor(thresholdMs: 25.0, onSlowCall: r => capturedSlow = r);
        using (PixiuTraceContext.BeginScope(traceId))
        {
            Assert.False(monitor.ObserveMs(10.0, "GatewayPacket", targetId: 13001, actorId: 9001));
            Assert.True(monitor.ObserveMs(48.5, "GatewayPacket", targetId: 13001, actorId: 9001));
        }

        Assert.NotNull(capturedSlow);
        Assert.Equal(traceId, capturedSlow!.Value.TraceId);
        Assert.Equal(13001, capturedSlow.Value.TargetId);
        Assert.Equal(1, monitor.TotalSlowCalls);

        var auditDir = Path.Combine(Path.GetTempPath(), $"pixiu-trace-audit-{Guid.NewGuid():N}");
        try
        {
            await using (var sink = new FileAuditLogSink(auditDir, "trace"))
            {
                sink.TryWrite(new AuditRecord(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "gw-1", "Asset", "Buy", 9001, TraceId: traceId));
                await sink.FlushAsync();
            }

            var text = File.ReadAllText(Directory.GetFiles(auditDir, "*.jsonl")[0]);
            Assert.Contains($"\"traceId\":{traceId}", text, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(auditDir)) Directory.Delete(auditDir, recursive: true);
        }
    }

    private sealed class RecordingScheduledExecutor : IGlobalScheduledJobExecutor
    {
        public readonly ConcurrentQueue<(string JobId, string Payload)> CronFirings = new();
        public readonly ConcurrentQueue<(string ActivityId, string Prev, string Cur)> ActivityChanges = new();

        public ValueTask OnCronJobTriggeredAsync(string coordinatorKey, string jobId, long scheduledUtcMs, string payload, CancellationToken ct)
        {
            CronFirings.Enqueue((jobId, payload));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnActivityPhaseChangedAsync(string coordinatorKey, string activityId, string previousPhase, string currentPhase, long utcNowMs, CancellationToken ct)
        {
            ActivityChanges.Enqueue((activityId, previousPhase, currentPhase));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TraceCaptureOuterHandler : IOuterPacketHandler
    {
        public long LastObservedTraceId;

        public ValueTask<OuterPacketResponse> HandleAsync(SessionAnchorState anchor, OuterPacketEnvelope envelope, IOuterGatewayPushSink pushSink, CancellationToken ct)
        {
            Volatile.Write(ref LastObservedTraceId, envelope.TraceId);
            return ValueTask.FromResult(new OuterPacketResponse(true, (ushort)(envelope.ProtoId + 1), "ok"u8.ToArray()));
        }
    }

    [Fact]
    public async Task OrleansGlobalScheduler_BattleAutoDiscovery_AndEndToEndTracePropagation()
    {
        var schedulerExecutor = new RecordingScheduledExecutor();
        var traceHandler = new TraceCaptureOuterHandler();
        var registry = new OuterPacketHandlerRegistry().Register(16201, traceHandler);

        var siloPort = GetFreeTcpPort();
        var gwPort = GetFreeTcpPort();
        var clusterSuffix = Guid.NewGuid().ToString("N");

        var builder = Host.CreateApplicationBuilder();
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: siloPort,
                gatewayPort: gwPort,
                serviceId: $"PixiuFinalTest-{clusterSuffix}",
                clusterId: $"pixiu-final-{clusterSuffix}");
        });
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(registry);
        builder.Services.AddSingleton<ISettlementEventProcessor, DefaultSettlementEventProcessor>();
        builder.Services.AddSingleton<IGlobalScheduledJobExecutor>(schedulerExecutor);
        builder.Services.AddSingleton(sp => new OuterIngressServer(new IPEndPoint(IPAddress.Loopback, 0), sp.GetRequiredService<IGrainFactory>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());

        using var host = builder.Build();
        await host.StartAsync();

        var ingress = host.Services.GetRequiredService<OuterIngressServer>();
        ingress.Start();
        var grainFactory = host.Services.GetRequiredService<IGrainFactory>();

        try
        {
            // 1. Orleans 全局单点定时调度协调器：注册每秒 Cron 与限时活动，使用 GM 偏移驱动立即触发
            var coord = grainFactory.GetGrain<IScheduledJobCoordinatorGrain>("global");
            await coord.RegisterCronJobAsync(new ScheduledCronJobSpec("world-boss", "* * * * * *", "boss=9001"));
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await coord.RegisterActivityAsync(new ScheduledActivitySpec(
                ActivityId: "peak-arena-event",
                FixedStartUtcMs: nowMs + 60_000,
                FixedEndUtcMs: nowMs + 3_600_000,
                PreviewSeconds: 30));

            await coord.SetClockOffsetSecondsAsync(120); // 拨快 2 分钟直接进入活动 Active 阶段并触发 Cron
            await coord.TickNowAsync();

            var snap = await coord.GetSnapshotAsync();
            Assert.True(snap.TotalCronFirings >= 1);
            Assert.Equal("Active", snap.ActivityPhases["peak-arena-event"]);
            Assert.Contains(schedulerExecutor.CronFirings, x => x.JobId == "world-boss" && x.Payload == "boss=9001");

            // 2. 战斗服自动服务发现：启动真实 BattleNodeServer -> 上报心跳到 ClusterDirectoryGrain -> 网关增量自动建连与缩容摘除
            await using var battle = new BattleNodeServer("battle-auto-1", new IPEndPoint(IPAddress.Loopback, 0), tickIntervalMs: 50);
            battle.Start();
            var battleEp = battle.BoundEndPoint!;

            var dirGrain = grainFactory.GetGrain<IClusterDirectoryGrain>(0);
            await dirGrain.UpsertNodeHeartbeatAsync(new ClusterNodeDto(
                "battle-auto-1", Role: (byte)Pixiu.Cluster.ClusterNodeRole.Battle, Host: "127.0.0.1", Port: battleEp.Port,
                Status: (byte)Pixiu.Cluster.ClusterNodeStatus.Healthy, CpuPercent: 12, AvgTickMs: 1.5, ActiveEntities: 10, ActiveScenes: 1,
                LastHeartbeatUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            await using var outerBridge = new OuterPlaneBridge("gw-auto-1");
            await outerBridge.ConnectOuterSiloAsync(ingress.BoundEndPoint!);

            await using var battleBridge = new BattlePlaneBridge("gw-auto-1");
            var discovered = await outerBridge.ListHealthyBattleNodesAsync();
            Assert.Single(discovered);
            Assert.Equal("battle-auto-1", discovered[0].NodeId);

            var (connected, removed) = await battleBridge.SyncTopologyAsync(discovered);
            Assert.Equal(1, connected);
            Assert.Equal(0, removed);
            Assert.Contains("battle-auto-1", battleBridge.ConnectedBattleNodes);

            // 标记战斗服 Draining 后再次同步 -> 自动摘除下线连接
            await dirGrain.SetNodeStatusAsync("battle-auto-1", (byte)Pixiu.Cluster.ClusterNodeStatus.Draining);
            var afterDrain = await outerBridge.ListHealthyBattleNodesAsync();
            var (connected2, removed2) = await battleBridge.SyncTopologyAsync(afterDrain);
            Assert.Equal(0, connected2);
            Assert.Equal(1, removed2);
            Assert.Empty(battleBridge.ConnectedBattleNodes);

            // 3. 端到端跨节点 64 位 TraceId 透传：Client -> Gateway -> OuterPlaneBridge -> OuterIngressServer -> SessionAnchorGrain -> Handler
            var gwOpts = new GatewayOptions { AllowInsecureDevAuth = true, GatewayId = "gw-auto-1" };
            gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

            await using var gw = new GatewayServer(gwOpts, outerForwarder: outerBridge);
            outerBridge.AttachOutbound(gw.Outbound);
            gw.Start();

            await using var client = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
            await client.ConnectTcpAsync("127.0.0.1", gw.GetBoundEndPoint(TransportProtocol.Tcp)!.Port);
            Assert.True((await client.AuthenticateByRoleIdAsync(6001)).Success);

            await client.SendAsync(16201, "ping-outer"u8.ToArray());
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var reply = await client.InboundPackets.ReadAsync(readCts.Token);
            Assert.Equal((ushort)16202, reply.ProtoId);
            Assert.True(Volatile.Read(ref traceHandler.LastObservedTraceId) > 0);
        }
        finally
        {
            await ingress.StopAsync();
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task PixiuGameClient_TcpAndWebSocket_BrotliCompression_SeamlessReconnect_AndMaintenanceNotice()
    {
        var proto = new ProtocolOptions
        {
            ValidateCrc32 = true,
            Cipher = LcgXorPacketCipher.Instance,
            Compressor = BrotliPacketCompressor.Fastest,
            CompressionThresholdBytes = 64,
        };

        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-sdk-test",
            ReconnectGraceSeconds = 15.0,
            Protocol = proto,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.WebSocket,
            WebSocket = new WebSocketTransportOptions { Path = "/ws" },
        });

        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var tcpEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        var wsEp = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!;

        // 1. PixiuGameClient TCP + Brotli 鉴权、心跳测 RTT、大包下行推送与 15s 断线无缝重连
        await using var tcpClient = new PixiuGameClient(new PixiuClientOptions
        {
            Protocol = proto,
            HeartbeatInterval = TimeSpan.Zero,
        });
        await tcpClient.ConnectTcpAsync("127.0.0.1", tcpEp.Port);
        var auth = await tcpClient.AuthenticateByRoleIdAsync(8801);
        Assert.True(auth.Success);
        Assert.Equal(8801, auth.RoleId);
        Assert.Equal(16, auth.ReconnectToken.Length);

        await tcpClient.SendHeartbeatAsync();
        var rttDeadline = Stopwatch.StartNew();
        while (tcpClient.LastRttMs <= 0 && rttDeadline.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(10);
        }
        Assert.True(tcpClient.LastRttMs > 0, "Expected non-zero RTT measurement after HeartbeatRes roundtrip.");

        // 下发超过压缩阈值（64B）的重复载荷，验证客户端自动透明解压
        var largePush = Encoding.UTF8.GetBytes(new string('A', 512));
        Assert.True(gw.Outbound.TryEnqueue(8801, 13500, 77, largePush, OutboundPriority.Critical));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var pushed = await tcpClient.InboundPackets.ReadAsync(cts.Token);
        Assert.Equal((ushort)13500, pushed.ProtoId);
        Assert.Equal(largePush, pushed.Payload);

        // 模拟意外断线后用保存的 16 字节令牌无缝重连
        await tcpClient.DisconnectAsync();
        var holdDeadline = Stopwatch.StartNew();
        while ((gw.SessionHold?.ActiveHeldCount ?? 0) < 1 && holdDeadline.ElapsedMilliseconds < 2000)
        {
            await Task.Delay(10);
        }
        var resumed = await tcpClient.ReconnectTcpAsync("127.0.0.1", tcpEp.Port);
        Assert.True(resumed.Success);
        Assert.True(resumed.RouteVersion >= 1);

        // 2. 切换维护模式后，用 WebSocket 客户端接入应触发 MaintenanceNoticeReceived 并优雅返回失败通知
        gw.EnterMaintenance("Weekly Maintenance");
        ClientMaintenanceNotice? receivedNotice = null;
        await using var wsClient = new PixiuGameClient(new PixiuClientOptions
        {
            Protocol = proto,
            HeartbeatInterval = TimeSpan.Zero,
        });
        wsClient.MaintenanceNoticeReceived += n => receivedNotice = n;

        await wsClient.ConnectWebSocketAsync(new Uri($"ws://127.0.0.1:{wsEp.Port}/ws"));
        var wsAuth = await wsClient.AuthenticateByRoleIdAsync(8802);
        Assert.False(wsAuth.Success);
        Assert.NotNull(wsAuth.MaintenanceNotice);
        Assert.Equal("Weekly Maintenance", wsAuth.MaintenanceNotice!.Value.Reason);
        Assert.NotNull(receivedNotice);
    }
}
