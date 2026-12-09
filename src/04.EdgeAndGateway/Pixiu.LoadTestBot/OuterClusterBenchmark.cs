using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Pixiu.Gateway.Core;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Protocol;
using Pixiu.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;

namespace Pixiu.LoadTestBot;

internal static class OuterClusterBenchmark
{
    private sealed class BenchOuterHandler : IOuterPacketHandler
    {
        public ValueTask<OuterPacketResponse> HandleAsync(
            SessionAnchorState anchor,
            OuterPacketEnvelope envelope,
            IOuterGatewayPushSink pushSink,
            CancellationToken ct)
        {
            return ValueTask.FromResult(new OuterPacketResponse(true, 10501, envelope.Payload));
        }
    }

    private sealed class FixedSeed(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
    }

    public static async Task RunAsync(int concurrentPlayers = 200, int requestsPerPlayer = 100)
    {
        Console.WriteLine("=========================================================================");
        Console.WriteLine("Pixiu Orleans 10.4.2 Outer Cluster Foundation Benchmark");
        Console.WriteLine($"Path: TCP Clients ({concurrentPlayers}) -> Gateway -> InternalRpc -> Orleans 10 Silo -> Reply");
        Console.WriteLine("=========================================================================");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var siloPort = GetFreeTcpPort();
        var orleansGwPort = GetFreeTcpPort();

        var handlerRegistry = new OuterPacketHandlerRegistry()
            .Register(10500, new BenchOuterHandler());
        var settlementProcessor = new DefaultSettlementEventProcessor();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: siloPort,
                gatewayPort: orleansGwPort,
                serviceId: "PixiuOuterBench",
                clusterId: $"bench-{Guid.NewGuid():N}");
        });
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(handlerRegistry);
        builder.Services.AddSingleton<ISettlementEventProcessor>(settlementProcessor);
        builder.Services.AddSingleton(sp =>
            new OuterIngressServer(new IPEndPoint(IPAddress.Loopback, 0), sp.GetRequiredService<IGrainFactory>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());

        using var siloHost = builder.Build();
        await siloHost.StartAsync(cts.Token);

        var ingress = siloHost.Services.GetRequiredService<OuterIngressServer>();
        ingress.Start();

        try
        {
            await using var outerBridge = new OuterPlaneBridge("gw-bench");
            await outerBridge.ConnectOuterSiloAsync(ingress.BoundEndPoint!, cts.Token);

            var gwOpts = new GatewayOptions
            {
                AllowInsecureDevAuth = true, GatewayId = "gw-bench",
                OutboundShardCount = 8,
            };
            gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });

            await using var gw = new GatewayServer(gwOpts, outerForwarder: outerBridge);
            outerBridge.AttachOutbound(gw.Outbound);
            gw.Start();

            var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

            // 建连并鉴权所有压测玩家，为后续激活 SessionAnchorGrain 做准备
            var clients = new TcpClient[concurrentPlayers];
            var seeds = new uint[concurrentPlayers];
            var roleIds = new long[concurrentPlayers];

            for (var i = 0; i < concurrentPlayers; i++)
            {
                roleIds[i] = 100_000L + i;
                var c = new TcpClient { NoDelay = true };
                await c.ConnectAsync(gwEp.Address, gwEp.Port, cts.Token);
                clients[i] = c;

                var authBody = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(authBody, roleIds[i]);
                await c.GetStream().WriteAsync(EncodeSingle(GatewayProtoIds.AuthReq, 1, authBody, 0), cts.Token);
                var (_, _, res) = await ReadOneTcpAsync(c.GetStream(), 0, cts.Token);
                seeds[i] = BinaryPrimitives.ReadUInt32BigEndian(res.AsSpan(9, 4));
            }

            // 每名玩家预热 1 次请求，提前激活全部并发 SessionAnchorGrain
            var warmupTasks = new Task[concurrentPlayers];
            for (var i = 0; i < concurrentPlayers; i++)
            {
                var idx = i;
                warmupTasks[idx] = Task.Run(async () =>
                {
                    var s = clients[idx].GetStream();
                    await s.WriteAsync(EncodeSingle(10500, 1, new byte[64], seeds[idx]), cts.Token);
                    _ = await ReadOneTcpAsync(s, seeds[idx], cts.Token);
                });
            }
            await Task.WhenAll(warmupTasks);

            // --- 负载测试 1：并发客户端 -> Gateway -> InternalRpc -> Orleans 10 Grain -> 客户端全链路往返 ---
            var latencies = new ConcurrentBag<double>();
            var gc0Before = GC.CollectionCount(0);
            var gc1Before = GC.CollectionCount(1);
            var gc2Before = GC.CollectionCount(2);
            var sw = Stopwatch.StartNew();

            var workers = new Task[concurrentPlayers];
            for (var i = 0; i < concurrentPlayers; i++)
            {
                var idx = i;
                workers[idx] = Task.Run(async () =>
                {
                    var s = clients[idx].GetStream();
                    var seed = seeds[idx];
                    var payload = new byte[64];
                    for (uint r = 1; r <= requestsPerPlayer; r++)
                    {
                        var t0 = Stopwatch.GetTimestamp();
                        await s.WriteAsync(EncodeSingle(10500, r + 10, payload, seed), cts.Token);
                        _ = await ReadOneTcpAsync(s, seed, cts.Token);
                        var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        latencies.Add(ms);
                    }
                });
            }
            await Task.WhenAll(workers);
            sw.Stop();

            var gc0 = GC.CollectionCount(0) - gc0Before;
            var gc1 = GC.CollectionCount(1) - gc1Before;
            var gc2 = GC.CollectionCount(2) - gc2Before;
            var totalReqs = concurrentPlayers * requestsPerPlayer;
            var qps = totalReqs / sw.Elapsed.TotalSeconds;
            var latArr = latencies.ToArray();
            Array.Sort(latArr);

            static double Pct(double[] a, double p) => a.Length == 0 ? 0 : a[(int)Math.Clamp((a.Length - 1) * p, 0, a.Length - 1)];

            Console.WriteLine();
            Console.WriteLine($"--- [1] Outer-Plane End-to-End RPC ({concurrentPlayers} Players x {requestsPerPlayer} Reqs = {totalReqs:N0} E2E Roundtrips) ---");
            Console.WriteLine($"  End-to-End QPS   : {qps:N0} req/s | Wall={sw.Elapsed.TotalMilliseconds:F1}ms");
            Console.WriteLine($"  Latency P50/P95  : {Pct(latArr, 0.50):F2} ms / {Pct(latArr, 0.95):F2} ms");
            Console.WriteLine($"  Latency P99/Max  : {Pct(latArr, 0.99):F2} ms / {latArr[^1]:F2} ms");
            Console.WriteLine($"  GC (Gen0/1/2)    : ({gc0}/{gc1}/{gc2}) | Heap={GC.GetTotalMemory(false) / 1048576.0:F1}MB | RSS={Process.GetCurrentProcess().WorkingSet64 / 1048576.0:F1}MB");

            foreach (var c in clients) c.Dispose();

            // --- 负载测试 2：战斗 WAL 发件箱 -> Orleans 10 ISettlementConsumerGrain 批量幂等提交 ---
            const int scenes = 10;
            const int batchesPerScene = 20;
            const int batchSize = 250; // 10 场景 * 20 批次 * 250 条 = 累计 50,000 条结算事件
            var batchLats = new ConcurrentBag<double>();

            gc0Before = GC.CollectionCount(0);
            gc1Before = GC.CollectionCount(1);
            gc2Before = GC.CollectionCount(2);
            sw.Restart();

            var sceneTasks = new Task[scenes];
            for (var sc = 0; sc < scenes; sc++)
            {
                var sceneId = 200_000L + sc;
                sceneTasks[sc] = Task.Run(async () =>
                {
                    var records = new List<OuterWalRecord>(batchSize);
                    for (var b = 0; b < batchesPerScene; b++)
                    {
                        records.Clear();
                        var baseId = (sceneId * 100_000L) + b * batchSize;
                        for (var k = 0; k < batchSize; k++)
                        {
                            records.Add(new OuterWalRecord(baseId + k + 1, 1, sceneId, 1000 + k, 1, 8001 + k, 2, 90000 + k, 500, 0));
                        }

                        var t0 = Stopwatch.GetTimestamp();
                        var committed = await outerBridge.ConsumeWalSettlementBatchAsync(sceneId, records, cts.Token);
                        var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        if (committed.Length != batchSize) throw new InvalidOperationException("Commit count mismatch");
                        batchLats.Add(ms);
                    }
                });
            }
            await Task.WhenAll(sceneTasks);
            sw.Stop();

            gc0 = GC.CollectionCount(0) - gc0Before;
            gc1 = GC.CollectionCount(1) - gc1Before;
            gc2 = GC.CollectionCount(2) - gc2Before;
            var totalEvents = scenes * batchesPerScene * batchSize;
            var bArr = batchLats.ToArray();
            Array.Sort(bArr);

            Console.WriteLine();
            Console.WriteLine($"--- [2] Battle WAL -> Orleans 10 SettlementConsumerGrain ({totalEvents:N0} Events, {scenes} Scenes, Batch={batchSize}) ---");
            Console.WriteLine($"  Settlement Rate  : {totalEvents / sw.Elapsed.TotalSeconds:N0} events/s | ProcessedExactOnce={settlementProcessor.ProcessedCount:N0}");
            Console.WriteLine($"  Batch RPC P50/P99: {Pct(bArr, 0.50):F2} ms / {Pct(bArr, 0.99):F2} ms | Wall={sw.Elapsed.TotalMilliseconds:F1}ms");
            Console.WriteLine($"  GC (Gen0/1/2)    : ({gc0}/{gc1}/{gc2}) | IngressCommitted={ingress.SettlementsCommitted:N0}");
            Console.WriteLine("=========================================================================");
        }
        finally
        {
            await ingress.StopAsync();
            await siloHost.StopAsync(CancellationToken.None);
        }
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static byte[] EncodeSingle(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed)
    {
        var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, new ProtocolOptions(), out var rented);
        var copy = rented.AsSpan(0, len).ToArray();
        ArrayPool<byte>.Shared.Return(rented);
        return copy;
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Payload)> ReadOneTcpAsync(
        NetworkStream stream, uint seed, CancellationToken ct)
    {
        var header = new byte[ProtocolOptions.HeaderSize];
        await ReadExactAsync(stream, header, ct);
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var full = new byte[totalLen];
        header.CopyTo(full, 0);
        if (totalLen > ProtocolOptions.HeaderSize)
        {
            await ReadExactAsync(stream, full.AsMemory(ProtocolOptions.HeaderSize, totalLen - ProtocolOptions.HeaderSize), ct);
        }

        var filter = new GamePacketPipelineFilter(new ProtocolOptions()) { Context = new FixedSeed(seed) };
        var seq = new ReadOnlySequence<byte>(full);
        var reader = new SequenceReader<byte>(seq);
        using var pkt = filter.Filter(ref reader)!;
        return (pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray());
    }

    private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> buf, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buf.Length)
        {
            var n = await stream.ReadAsync(buf[offset..], ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }
}
