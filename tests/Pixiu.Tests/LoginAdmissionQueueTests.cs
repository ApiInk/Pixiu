using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 网关边缘开服登录削峰、优先级有序排队、断线重连绿色通道与监控指标端到端集成测试。
/// </summary>
public sealed class LoginAdmissionQueueTests
{
    private sealed class CountingAuthenticator : IGatewayAuthenticator
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        public ValueTask<AuthResult> AuthenticateAsync(GatewaySession session, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var roleId = payload.Length >= 8
                ? BinaryPrimitives.ReadInt64BigEndian(payload.Span[..8])
                : session.SessionId;
            return ValueTask.FromResult(new AuthResult(true, roleId, roleId, (uint)(1000 + roleId), "novice:1:1", "battle-1", 1001));
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] MakeAuthPayload(long roleId)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, roleId);
        return buf;
    }

    private static (LoginQueueState State, int Position, int Total, int EstWaitSec) ParseQueuePush(byte[] payload)
    {
        Assert.Equal(13, payload.Length);
        return (
            (LoginQueueState)payload[0],
            BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4)),
            BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4)),
            BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4)));
    }

    private static async Task<RawTestPacket> ReceiveUntilProtoAsync(TcpTestClient client, ushort targetProtoId, CancellationToken ct)
    {
        while (true)
        {
            var pkt = await client.ReceiveAsync(ct);
            if (pkt.ProtoId == targetProtoId) return pkt;
        }
    }

    [Fact]
    public async Task LoginQueue_CapacityCap_PriorityJump_Cancel_FullReject_AndMetrics()
    {
        var metricsPort = GetFreeTcpPort();
        var authCounter = new CountingAuthenticator();
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-queue-test",
            MonitoringHttpIp = "127.0.0.1",
            MonitoringHttpPort = metricsPort,
            MetricsSampleIntervalMs = 5000,
            MaxOnlineRoles = 2,
            MaxAdmissionsPerSecond = 0, // 仅测容量上限与优先级排队
            MaxLoginQueueSize = 3,
            QueueStatusPushIntervalMs = 150,
            ReconnectGraceSeconds = 0,
            QueuePriorityResolver = (_, payload) =>
            {
                var roleId = payload.Length >= 8 ? BinaryPrimitives.ReadInt64BigEndian(payload.Span[..8]) : 0;
                return roleId == 9999 ? 10 : 0; // VIP/GM 优先通道
            },
            Transport = new TransportServerOptions { MaxConnections = 200, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(opts, authenticator: authCounter);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 1. 前 2 名玩家直接放行进服（不触发排队）
        await using var c1 = new TcpTestClient(opts.Protocol);
        await c1.ConnectAsync(ep);
        Assert.True((await c1.AuthenticateAsync(1001)).Ok);

        await using var c2 = new TcpTestClient(opts.Protocol);
        await c2.ConnectAsync(ep);
        Assert.True((await c2.AuthenticateAsync(1002)).Ok);
        Assert.Equal(2, authCounter.CallCount);

        // 2. 第 3、4、5 名玩家入队（其中 9999 为高优先级，应插队至第 1 位）
        await using var c3 = new TcpTestClient(opts.Protocol);
        await c3.ConnectAsync(ep);
        await c3.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(1003));
        var q3 = ParseQueuePush((await c3.ReceiveAsync(cts.Token)).Payload);
        Assert.Equal(LoginQueueState.Queued, q3.State);
        Assert.Equal(1, q3.Position);
        Assert.Equal(1, q3.Total);

        await using var c4 = new TcpTestClient(opts.Protocol);
        await c4.ConnectAsync(ep);
        await c4.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(1004));
        var q4 = ParseQueuePush((await c4.ReceiveAsync(cts.Token)).Payload);
        Assert.Equal(LoginQueueState.Queued, q4.State);
        Assert.Equal(2, q4.Position);

        await using var cVip = new TcpTestClient(opts.Protocol);
        await cVip.ConnectAsync(ep);
        await cVip.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(9999));
        var qVip = ParseQueuePush((await cVip.ReceiveAsync(cts.Token)).Payload);
        Assert.Equal(LoginQueueState.Queued, qVip.State);
        Assert.Equal(1, qVip.Position); // 高优先级插队至首位！
        Assert.Equal(3, qVip.Total);

        // 关键验证：排队阶段绝不触发业务鉴权器（0 DB / 0 Grain 消耗）
        Assert.Equal(2, authCounter.CallCount);

        // 3. 第 6 名玩家超出 MaxLoginQueueSize=3 -> 收到 FullRejected 并被拒
        await using var cFull = new TcpTestClient(opts.Protocol);
        await cFull.ConnectAsync(ep);
        await cFull.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(1006));
        var qFull = ParseQueuePush((await cFull.ReceiveAsync(cts.Token)).Payload);
        Assert.Equal(LoginQueueState.FullRejected, qFull.State);
        Assert.Equal(1, gw.Metrics.LoginQueueRejectedFull);

        // 4. 校验监控 HTTP 快照与 Prometheus 队列指标
        gw.MetricsSampler.SampleNow();
        using var http = new HttpClient();
        var json = await http.GetStringAsync($"http://127.0.0.1:{metricsPort}/api/metrics/snapshot", cts.Token);
        using var doc = JsonDocument.Parse(json);
        var latest = doc.RootElement.GetProperty("latest");
        Assert.Equal(3, latest.GetProperty("loginQueueLength").GetInt64());
        Assert.Equal(1, latest.GetProperty("loginQueueRejectedTotal").GetInt64());

        var prom = await http.GetStringAsync($"http://127.0.0.1:{metricsPort}/metrics", cts.Token);
        Assert.Contains("pixiu_gateway_login_queue_length{node=\"gw-queue-test\"} 3", prom);

        // 5. c4 主动取消排队 -> 立即离队
        await c4.SendAsync(GatewayProtoIds.QueueCancelReq, 2, ReadOnlySpan<byte>.Empty);
        var cancelPush = await ReceiveUntilProtoAsync(c4, GatewayProtoIds.QueueStatusPush, cts.Token);
        // 可能在取消前恰好收到周期状态推送，直到收到 Cancelled 状态
        while (ParseQueuePush(cancelPush.Payload).State != LoginQueueState.Cancelled)
        {
            cancelPush = await ReceiveUntilProtoAsync(c4, GatewayProtoIds.QueueStatusPush, cts.Token);
        }
        Assert.Equal(2, gw.LoginAdmission!.QueuedCount);

        // 6. c1 下线 -> VIP(9999) 优先被唤醒进服
        await c1.DisposeAsync();
        var vipAuth = await ReceiveUntilProtoAsync(cVip, GatewayProtoIds.AuthRes, cts.Token);
        Assert.Equal((byte)1, vipAuth.Payload[0]);
        Assert.Equal(9999L, BinaryPrimitives.ReadInt64BigEndian(vipAuth.Payload.AsSpan(1, 8)));

        // 7. c2 下线 -> 普通玩家 1003 紧接着被唤醒进服
        await c2.DisposeAsync();
        var c3Auth = await ReceiveUntilProtoAsync(c3, GatewayProtoIds.AuthRes, cts.Token);
        Assert.Equal((byte)1, c3Auth.Payload[0]);
        Assert.Equal(1003L, BinaryPrimitives.ReadInt64BigEndian(c3Auth.Payload.AsSpan(1, 8)));

        Assert.Equal(0, gw.LoginAdmission.QueuedCount);
        Assert.Equal(2, gw.Metrics.LoginQueueAdmitted);
        Assert.Equal(4, authCounter.CallCount);
    }

    [Fact]
    public async Task LoginQueue_SmoothLaunchSurgeRate_AndReconnectGreenLaneBypass()
    {
        // 1. 开服 0 人在线时 12 人并发洪峰，按 20 人/秒匀速滴灌（突发=2）平滑放行
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-surge-drip",
            MaxOnlineRoles = 100,
            MaxAdmissionsPerSecond = 20.0,
            AdmissionBurst = 2.0,
            MaxLoginQueueSize = 500,
            QueueStatusPushIntervalMs = 500,
            Transport = new TransportServerOptions { MaxConnections = 500, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(opts);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        const int surgeCount = 12;
        var clients = new TcpTestClient[surgeCount];
        for (var i = 0; i < surgeCount; i++)
        {
            clients[i] = new TcpTestClient(opts.Protocol);
            await clients[i].ConnectAsync(ep);
        }

        var sw = Stopwatch.StartNew();
        var loginTasks = Enumerable.Range(0, surgeCount).Select(async i =>
        {
            var c = clients[i];
            await c.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(5000 + i));
            var res = await ReceiveUntilProtoAsync(c, GatewayProtoIds.AuthRes, cts.Token);
            Assert.Equal((byte)1, res.Payload[0]);
        }).ToArray();

        await Task.WhenAll(loginTasks);
        sw.Stop();

        // 突发 2 人立即放行，其余 10 人按 20/s 需约 ~450-550ms 平滑放行，绝非 1ms 瞬间洪峰打穿
        Assert.True(sw.ElapsedMilliseconds >= 350, $"Expected smooth rate limiting >= 350ms, actual {sw.ElapsedMilliseconds}ms");
        Assert.Equal(surgeCount, gw.Sessions.AuthenticatedRoleCount);
        Assert.True(gw.Metrics.LoginQueueAdmitted >= surgeCount - 3);

        foreach (var c in clients) await c.DisposeAsync();

        // 2. 满员排队期间，宽限期内断线重连（ReconnectReq）必须走绿色通道免排队直接恢复
        var reconnOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-reconn-greenlane",
            MaxOnlineRoles = 1,
            ReconnectGraceSeconds = 15.0,
            MaxLoginQueueSize = 50,
            Transport = new TransportServerOptions { MaxConnections = 100, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        reconnOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw2 = new GatewayServer(reconnOpts);
        gw2.Start();
        var ep2 = gw2.GetBoundEndPoint(TransportProtocol.Tcp)!;

        // 玩家 7001 进服并保存重连令牌
        var p1 = new TcpTestClient(reconnOpts.Protocol);
        await p1.ConnectAsync(ep2);
        await p1.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(7001));
        var authPkt = await p1.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.AuthRes, authPkt.ProtoId);
        var token = authPkt.Payload.AsSpan(13, SessionHoldManager.TokenLength).ToArray();

        // 玩家 7002 触发满员进入排队
        await using var p2 = new TcpTestClient(reconnOpts.Protocol);
        await p2.ConnectAsync(ep2);
        await p2.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(7002));
        var p2Push = ParseQueuePush((await p2.ReceiveAsync(cts.Token)).Payload);
        Assert.Equal(LoginQueueState.Queued, p2Push.State);

        // 7001 模拟网络闪断，随后通过新连接携带 ReconnectReq 重连（即使 p2 随后顶位使服满员，重连依然绿色直通）
        await p1.DisposeAsync();
        for (var i = 0; i < 200 && (gw2.SessionHold?.ActiveHeldCount ?? 0) < 1; i++)
        {
            await Task.Delay(10, cts.Token);
        }
        Assert.True(gw2.SessionHold is { ActiveHeldCount: >= 1 });

        await using var p1Resume = new TcpTestClient(reconnOpts.Protocol);
        await p1Resume.ConnectAsync(ep2);
        var reconnReq = new byte[8 + SessionHoldManager.TokenLength];
        BinaryPrimitives.WriteInt64BigEndian(reconnReq.AsSpan(0, 8), 7001);
        token.CopyTo(reconnReq.AsSpan(8));
        await p1Resume.SendAsync(GatewayProtoIds.ReconnectReq, 2, reconnReq);

        var reconnRes = await p1Resume.ReceiveAsync(cts.Token);
        Assert.Equal(GatewayProtoIds.ReconnectRes, reconnRes.ProtoId);
        Assert.Equal((byte)1, reconnRes.Payload[0]);
        for (var i = 0; i < 200 && gw2.Metrics.SessionResumes < 1; i++)
        {
            await Task.Delay(10, cts.Token);
        }
        Assert.Equal(1, gw2.Metrics.SessionResumes);
    }

    [Fact]
    public async Task LoginQueue_LaunchDaySurge250ConcurrentClients_SmoothDripAndAutoBackfill()
    {
        var authCounter = new CountingAuthenticator();
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-launch-surge",
            MaxOnlineRoles = 150,
            MaxAdmissionsPerSecond = 250.0,
            AdmissionBurst = 10.0,
            MaxLoginQueueSize = 300,
            QueueStatusPushIntervalMs = 250,
            ReconnectGraceSeconds = 0,
            Transport = new TransportServerOptions { MaxConnections = 500, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(opts, authenticator: authCounter);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // 250 名玩家同时涌入：前 150 名按 250/s 平滑放行进服，其余 100 名稳居边缘队列不触碰后端鉴权
        const int totalClients = 250;
        var clients = new TcpTestClient[totalClients];
        var sw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, totalClients), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, ct) =>
        {
            var c = new TcpTestClient(opts.Protocol);
            await c.ConnectAsync(ep);
            clients[i] = c;
            await c.SendAsync(GatewayProtoIds.AuthReq, 1, MakeAuthPayload(10_000 + i));
        });

        // 等待前 150 人全部平滑放行完毕
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((gw.Sessions.AuthenticatedRoleCount < 150 || gw.LoginAdmission!.QueuedCount < 100) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }
        sw.Stop();

        Assert.Equal(150, gw.Sessions.AuthenticatedRoleCount);
        Assert.True(
            gw.LoginAdmission!.QueuedCount == 100,
            $"Online={gw.Sessions.AuthenticatedRoleCount}, Queued={gw.LoginAdmission.QueuedCount}, " +
            $"ActiveConns={gw.TransportMetrics.ActiveConnections}, Accepted={gw.TransportMetrics.TotalAccepted}, Closed={gw.TransportMetrics.TotalClosed}, " +
            $"AuthCalls={authCounter.CallCount}, LocalHandled={gw.Metrics.LocalHandled}, " +
            $"Admitted={gw.Metrics.LoginQueueAdmitted}, Cancelled={gw.Metrics.LoginQueueCancelled}, Rejected={gw.Metrics.LoginQueueRejectedFull}, " +
            $"CrcDrop={gw.Metrics.CrcMismatchDropped}, RateDrop={gw.Metrics.RateLimitedDropped}");
        Assert.Equal(150, authCounter.CallCount); // 排队的 100 人零 DB/后端鉴权开销！
        Assert.True(sw.ElapsedMilliseconds >= 400, $"Expected smooth rate drip >= 400ms, got {sw.ElapsedMilliseconds}ms");

        // 模拟在线玩家批量下线 50 人 -> 队列自动补位 50 人进服，队列剩余 50 人
        var closedOnline = 0;
        for (var i = 0; i < totalClients && closedOnline < 50; i++)
        {
            if (gw.Sessions.TryGetByRoleId(10_000 + i, out _))
            {
                await clients[i].DisposeAsync();
                closedOnline++;
            }
        }

        deadline = DateTime.UtcNow.AddSeconds(5);
        while ((gw.LoginAdmission.QueuedCount > 50 || gw.Sessions.AuthenticatedRoleCount < 150) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }

        Assert.Equal(150, gw.Sessions.AuthenticatedRoleCount);
        Assert.Equal(50, gw.LoginAdmission.QueuedCount);
        Assert.Equal(200, authCounter.CallCount);

        foreach (var c in clients)
        {
            try { await c.DisposeAsync(); } catch { }
        }
    }
}
