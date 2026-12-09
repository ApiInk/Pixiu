using System.Text.Json;
using Pixiu.Gateway.Core;
using Pixiu.Observability;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class ObservabilityIntegrationTests
{
    private sealed class EchoForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
    {
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    [Fact]
    public async Task MonitoringHttpEndpoints_ExposeLivePerProtocolThroughputConcurrencyLatencyAndPrometheus()
    {
        var opts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-obs",
            MonitoringHttpIp = "127.0.0.1",
            MonitoringHttpPort = 0, // ephemeral port
            MetricsSampleIntervalMs = 5000,
            MetricsHistorySeconds = 60,
            Transport = new TransportServerOptions { MaxConnections = 1000, IdleTimeoutSeconds = 30 },
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance },
        };

        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Udp });
        opts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Kcp });

        var fwd = new EchoForwarder();
        await using var gw = new GatewayServer(opts, battleForwarder: fwd, outerForwarder: fwd);
        gw.Start();

        Assert.NotNull(gw.MonitoringEndPoint);
        var baseUrl = $"http://127.0.0.1:{gw.MonitoringEndPoint!.Port}";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Connect 1 TCP + 1 UDP + 1 KCP client and send traffic
        await using var tcp = new TcpTestClient(opts.Protocol);
        await tcp.ConnectAsync(gw.GetBoundEndPoint(TransportProtocol.Tcp)!);
        Assert.True((await tcp.AuthenticateAsync(101)).Ok);

        await using var udp = new UdpTestClient(gw.GetBoundEndPoint(TransportProtocol.Udp)!, opts.Protocol);
        Assert.True((await udp.AuthenticateAsync(102)).Ok);

        await using var kcp = new KcpTestClient(gw.GetBoundEndPoint(TransportProtocol.Kcp)!, conv: 303, opts.Protocol);
        Assert.True((await kcp.AuthenticateAsync(103, ct: cts.Token)).Ok);

        for (uint i = 1; i <= 10; i++)
        {
            await tcp.SendAsync(13001, i + 10, "tcp-ping"u8);
            _ = await tcp.ReceiveAsync(cts.Token);

            await udp.SendAsync(13001, i + 10, "udp-ping"u8);
            _ = await udp.ReceiveAsync(cts.Token);

            await kcp.SendAsync(13001, i + 10, "kcp-ping"u8);
            _ = await kcp.ReceiveAsync(cts.Token);
        }

        // Trigger a fresh sample so rates & history are populated immediately
        gw.MetricsSampler.SampleNow();

        using var http = new HttpClient();

        // 1. /health
        var healthRes = await http.GetAsync($"{baseUrl}/health", cts.Token);
        Assert.True(healthRes.IsSuccessStatusCode);
        Assert.True(healthRes.Headers.Contains("Access-Control-Allow-Origin"));
        var healthJson = await healthRes.Content.ReadAsStringAsync(cts.Token);
        var health = JsonSerializer.Deserialize(healthJson, ObservabilityJsonContext.Default.HealthResponse);
        Assert.NotNull(health);
        Assert.Equal("healthy", health!.Status);
        Assert.Equal("gw-obs", health.NodeId);

        // 2. /api/metrics/snapshot
        var snapJson = await http.GetStringAsync($"{baseUrl}/api/metrics/snapshot", cts.Token);
        var snap = JsonSerializer.Deserialize(snapJson, ObservabilityJsonContext.Default.NodeMetricsSnapshot);
        Assert.NotNull(snap);
        Assert.Equal("gw-obs", snap!.NodeId);
        Assert.Equal(3, snap.Latest.ActiveConnections);
        Assert.Equal(1, snap.Latest.TcpConnections);
        Assert.Equal(1, snap.Latest.UdpConnections);
        Assert.Equal(1, snap.Latest.KcpConnections);
        Assert.Equal(3, snap.Latest.AuthenticatedRoles);
        Assert.True(snap.TotalPacketsReceived >= 33); // 3 auth + 30 pings
        Assert.True(snap.Latest.RxPacketsPerSec > 0);
        Assert.True(snap.Latest.RxBytesPerSec > 0);
        Assert.True(snap.Latest.PeakInFlightConcurrency >= 1);
        Assert.True(snap.Latest.ManagedHeapMb > 0);

        // 3. /api/metrics/history
        var histJson = await http.GetStringAsync($"{baseUrl}/api/metrics/history?seconds=10", cts.Token);
        var hist = JsonSerializer.Deserialize(histJson, ObservabilityJsonContext.Default.MetricsHistoryResponse);
        Assert.NotNull(hist);
        Assert.True(hist!.Count >= 2);

        // 4. /metrics (Prometheus text format)
        var prom = await http.GetStringAsync($"{baseUrl}/metrics", cts.Token);
        Assert.Contains("pixiu_active_connections{node=\"gw-obs\"} 3", prom);
        Assert.Contains("pixiu_protocol_active_connections{node=\"gw-obs\",protocol=\"tcp\"} 1", prom);
        Assert.Contains("pixiu_protocol_active_connections{node=\"gw-obs\",protocol=\"udp\"} 1", prom);
        Assert.Contains("pixiu_protocol_active_connections{node=\"gw-obs\",protocol=\"kcp\"} 1", prom);
        Assert.Contains("pixiu_rx_packets_per_second{node=\"gw-obs\"}", prom);
        Assert.Contains("pixiu_handler_latency_p99_ms{node=\"gw-obs\"}", prom);
        Assert.Contains("pixiu_outbound_max_shard_saturation_percent{node=\"gw-obs\"}", prom);
    }
}
