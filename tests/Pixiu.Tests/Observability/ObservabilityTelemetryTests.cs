using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Pixiu.Observability;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Tests.Observability;

public sealed class ObservabilityTelemetryTests
{
    [Fact]
    public void TraceContext_EmitsOpenTelemetryActivityWhenListenerAttached_AndZeroAllocWhenDetached()
    {
        // 1. 无监听器时：跳过 Activity 分配；同一 traceId 嵌套重入跳过 ExecutionContext 写时拷贝（严格 0 字节分配）
        using (var outerScope = PixiuTraceContext.BeginScope(42L))
        {
            Assert.Null(outerScope.Activity);
            for (var i = 0; i < 16; i++)
            {
                using var warm = PixiuTraceContext.BeginScope(42L);
            }

            var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++)
            {
                using var reentrant = PixiuTraceContext.BeginScope(42L);
                if (reentrant.Activity is not null || PixiuTraceContext.CurrentTraceId != 42L)
                {
                    throw new InvalidOperationException("Expected null Activity and preserved TraceId.");
                }
            }
            var afterBytes = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, afterBytes - beforeBytes);
        }
        Assert.Equal(0L, PixiuTraceContext.CurrentTraceId);

        // 2. 挂载标准 ActivityListener 后：自动桥接产生 W3C Activity 与慢调用事件
        var captured = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == PixiuTelemetry.ActivitySourceName && src.Version == PixiuTelemetry.Version,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = act => captured.Add(act),
        };
        ActivitySource.AddActivityListener(listener);

        var traceId = PixiuTraceContext.NextTraceId();
        var slowMonitor = new SlowCallMonitor(thresholdMs: 5.0);

        using (var scope = PixiuTraceContext.BeginScope(traceId, "Gateway.HandlePacket", ActivityKind.Server))
        {
            Assert.NotNull(scope.Activity);
            Assert.Equal(traceId, scope.Activity!.GetTagItem("pixiu.trace_id"));

            var triggered = slowMonitor.ObserveMs(12.5, "GatewayPacket", targetId: 1001, actorId: 8888L);
            Assert.True(triggered);
        }

        Assert.Contains(captured, a =>
            a.OperationName == "Gateway.HandlePacket" &&
            Equals(a.GetTagItem("pixiu.trace_id"), traceId) &&
            a.Events.Any(e => e.Name == "pixiu.slow_call"));
    }

    [Fact]
    public async Task NetworkMetricsSampler_ExposesStandardDotNetMeterWithNodeTags()
    {
        var transport = new TransportMetrics();
        await using var sampler = new NetworkMetricsSampler(
            nodeId: "gw-otel-01",
            transport: transport,
            nodeType: "Gateway",
            extraProvider: () => new ExtraGatewayCounters
            {
                AuthenticatedRoles = 7,
                UnauthDropped = 3,
                OutboundBackpressureDrops = 5,
            });
        sampler.SampleNow();

        var observations = new ConcurrentDictionary<string, (double Value, Dictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == PixiuTelemetry.NetworkMeterName &&
                instrument.Meter.Version == PixiuTelemetry.Version)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((inst, measurement, tags, _) =>
        {
            var tagMap = new Dictionary<string, object?>();
            foreach (var kv in tags) tagMap[kv.Key] = kv.Value;
            if (tagMap.TryGetValue("node.id", out var id) && Equals(id, "gw-otel-01"))
            {
                observations[inst.Name] = (measurement, tagMap);
            }
        });
        meterListener.SetMeasurementEventCallback<double>((inst, measurement, tags, _) =>
        {
            var tagMap = new Dictionary<string, object?>();
            foreach (var kv in tags) tagMap[kv.Key] = kv.Value;
            if (tagMap.TryGetValue("node.id", out var id) && Equals(id, "gw-otel-01"))
            {
                observations[inst.Name] = (measurement, tagMap);
            }
        });

        meterListener.Start();
        meterListener.RecordObservableInstruments();

        Assert.True(observations.TryGetValue("pixiu_authenticated_roles", out var authRoles));
        Assert.Equal(7.0, authRoles.Value);
        Assert.Equal("Gateway", authRoles.Tags["node.type"]);

        Assert.True(observations.TryGetValue("pixiu_unauth_drops_total", out var unauthDrops));
        Assert.Equal(3.0, unauthDrops.Value);

        Assert.True(observations.TryGetValue("pixiu_outbound_backpressure_drops_total", out var bpDrops));
        Assert.Equal(5.0, bpDrops.Value);
    }
}
