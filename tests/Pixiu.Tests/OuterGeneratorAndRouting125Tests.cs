using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pixiu.Client;
using Pixiu.Gateway.Core;
using Pixiu.Generators;
using Pixiu.Observability;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Tests;

// ════════════════════════════════════════════════════════════════════════════
//  1.2.5 Outer 源生成强类型协议测试消息集（号段 18501..18519）
// ════════════════════════════════════════════════════════════════════════════

[PixiuBinary]
[PixiuMessage(18501, RoutePlane.OuterBusiness)]
public partial struct OuterShopBuyReq
{
    public int ItemId;
    public int Quantity;
}

[PixiuBinary]
[PixiuMessage(18502, RoutePlane.OuterBusiness)]
public partial struct OuterShopBuyRes
{
    public bool Ok;
    public int RemainingGold;
    public string TraceHex;
    public string Note;
}

[PixiuBinary]
[PixiuMessage(18503, RoutePlane.OuterBusiness)]
public partial struct OuterWalletNoticePush
{
    public int DeltaGold;
}

[PixiuBinary]
[PixiuMessage(18504, RoutePlane.OuterBusiness)]
public partial struct OuterOptionalPingReq
{
    public bool WantReply;
    public int Echo;
}

[PixiuBinary]
[PixiuMessage(18505, RoutePlane.OuterBusiness)]
public partial struct OuterOptionalPingRes
{
    public int Echo;
}

[PixiuBinary]
[PixiuMessage(18506, RoutePlane.OuterBusiness)]
public partial struct OuterManualReplyReq
{
    public string Tag;
}

[PixiuBinary]
[PixiuMessage(18508, RoutePlane.OuterBusiness)]
public partial struct OuterSilentNoReplyReq
{
    public int Nonce;
}

// 供生成路由表与自定义号段覆盖测试（14501/14502 默认落在内置 13000..15999 BattleRealtime，通过生成路由表自动切到 OuterBusiness）
[PixiuBinary]
[PixiuMessage(14501, RoutePlane.OuterBusiness)]
public partial struct CustomRangeOuterEchoReq
{
    public int Seq;
    public string Text;
}

[PixiuBinary]
[PixiuMessage(14502, RoutePlane.OuterBusiness)]
public partial struct CustomRangeOuterEchoRes
{
    public long RoleId;
    public int Seq;
    public string EchoText;
    public long ServerTraceId;
}

public sealed class OuterUnitGeneratedHandlers
{
    public int LastSilentNonce;

    // 模式 1：强类型 ValueTask<TResponse> 自动提取 18502 回包协议号并零反射编码，同时主动推送 18503
    [PixiuHandler]
    public async ValueTask<OuterShopBuyRes> OnShopBuy(OuterPacketContext ctx, OuterShopBuyReq req)
    {
        var cost = req.Quantity * 25;
        await ctx.PushToSelfAsync(new OuterWalletNoticePush { DeltaGold = -cost }).ConfigureAwait(false);
        return new OuterShopBuyRes
        {
            Ok = true,
            RemainingGold = 1000 - cost,
            TraceHex = PixiuTraceContext.CurrentTraceId.ToString("x16"),
            Note = $"role={ctx.RoleId};item={req.ItemId}",
        };
    }

    // 模式 1 变体：Task<Nullable<TStruct>> 返回 null 时自动转换为 HandledNoReply
    [PixiuHandler]
    public Task<OuterOptionalPingRes?> OnOptionalPing(OuterPacketContext ctx, OuterOptionalPingReq req)
    {
        if (!req.WantReply)
        {
            return Task.FromResult<OuterOptionalPingRes?>(null);
        }

        return Task.FromResult<OuterOptionalPingRes?>(new OuterOptionalPingRes { Echo = req.Echo + 1 });
    }

    // 模式 2：ValueTask + ctx.SetReply<TRes> 灵活控制回包
    [PixiuHandler]
    public ValueTask OnManualReply(OuterPacketContext ctx, OuterManualReplyReq req)
    {
        if (req.Tag == "suppress")
        {
            ctx.SuppressReply();
            return ValueTask.CompletedTask;
        }

        ctx.SetReply(new OuterShopBuyRes
        {
            Ok = true,
            RemainingGold = 777,
            TraceHex = ctx.TraceId.ToString("x16"),
            Note = $"manual:{req.Tag}",
        });
        return ValueTask.CompletedTask;
    }

    // 原始信封模式：显式指定 protoId + (OuterPacketContext, OuterPacketEnvelope) -> ValueTask<OuterPacketResponse>
    [PixiuHandler(18507)]
    public ValueTask<OuterPacketResponse> OnRawEnvelope(OuterPacketContext ctx, OuterPacketEnvelope env)
    {
        return ValueTask.FromResult(new OuterPacketResponse(true, 18507, env.Payload));
    }

    // 单向无回包请求（供客户端 RequestAsync 超时与无回包路径测试）
    [PixiuHandler]
    public ValueTask OnSilentNoReply(OuterPacketContext ctx, OuterSilentNoReplyReq req)
    {
        Interlocked.Exchange(ref LastSilentNonce, req.Nonce);
        return ValueTask.CompletedTask;
    }
}

// 自定义业务 TContext（实现 IOuterReplyContext，验证同步/异步 contextFactory 桥接重载）
public sealed class CustomDomainOuterContext(OuterPacketContext inner, string tenantTag) : IOuterReplyContext
{
    public OuterPacketContext Inner { get; } = inner;
    public string TenantTag { get; } = tenantTag;

    public OuterPacketResponse BuildOuterResponse() => Inner.BuildOuterResponse();
}

public sealed class CustomContextOuterHandlers
{
    [PixiuHandler]
    public ValueTask<OuterShopBuyRes> OnBuy(CustomDomainOuterContext ctx, OuterShopBuyReq req)
    {
        return ValueTask.FromResult(new OuterShopBuyRes
        {
            Ok = true,
            RemainingGold = 500 - req.Quantity,
            TraceHex = ctx.Inner.TraceId.ToString("x16"),
            Note = $"{ctx.TenantTag}:{ctx.Inner.RoleId}:{req.ItemId}",
        });
    }

    [PixiuHandler]
    public ValueTask OnManual(CustomDomainOuterContext ctx, OuterManualReplyReq req)
    {
        ctx.Inner.SetReply(new OuterShopBuyRes
        {
            Ok = true,
            RemainingGold = 888,
            TraceHex = "0",
            Note = $"{ctx.TenantTag}:{req.Tag}",
        });
        return ValueTask.CompletedTask;
    }
}

// 供 Orleans 10 Silo DI 自动注入测试的有状态依赖与 Handler
public sealed class OuterEchoDomainService
{
    private int _invocations;
    public int Invocations => Volatile.Read(ref _invocations);

    public string Format(string prefix, string text)
    {
        var n = Interlocked.Increment(ref _invocations);
        return $"{prefix}#{n}:{text}";
    }
}

public sealed class OuterE2EShopHandlers(OuterEchoDomainService domain)
{
    [PixiuHandler]
    public async ValueTask<CustomRangeOuterEchoRes> OnCustomRangeEcho(OuterPacketContext ctx, CustomRangeOuterEchoReq req)
    {
        // 模拟乱序并发下的异步 Grain IO 交错，严格验证客户端 RequestAsync 基于 MessageId 精确配对
        await Task.Delay((req.Seq % 5) + 1, ctx.CancellationToken).ConfigureAwait(false);
        return new CustomRangeOuterEchoRes
        {
            RoleId = ctx.RoleId,
            Seq = req.Seq,
            EchoText = domain.Format("outer-di", req.Text),
            ServerTraceId = PixiuTraceContext.CurrentTraceId,
        };
    }

    [PixiuHandler]
    public ValueTask OnSilent(OuterPacketContext ctx, OuterSilentNoReplyReq req) => ValueTask.CompletedTask;
}

public sealed class OuterGeneratorAndRouting125Tests
{
    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static SessionAnchorState MakeAnchor(long roleId, string gatewayId = "gw-unit") =>
        new(roleId, IsOnline: true, gatewayId, "battle-1", SceneId: 101, "arena", RouteVersion: 1, LastActiveUnixMs: 0);

    private static OuterPacketEnvelope MakeEnv(
        long roleId,
        ushort protoId,
        uint msgId,
        byte[] payload,
        long traceId = 0,
        string gatewayId = "gw-unit") =>
        new(roleId, gatewayId, protoId, msgId, SceneId: 101, payload, traceId);

    private sealed class RecordingPushSink : IOuterGatewayPushSink
    {
        public readonly ConcurrentQueue<(string GatewayId, long RoleId, ushort ProtoId, uint MsgId, byte[] Payload)> Pushes = new();

        public ValueTask PushSinglePlayerAsync(
            string gatewayNodeId,
            long roleId,
            ushort protoId,
            uint messageId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct = default)
        {
            Pushes.Enqueue((gatewayNodeId, roleId, protoId, messageId, payload.ToArray()));
            return ValueTask.CompletedTask;
        }

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ReadOnlyMemory<long> roleIds,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlyMemory<byte> sharedPayload,
            CancellationToken ct = default)
        {
            var span = roleIds.Span;
            for (var i = 0; i < span.Length; i++)
            {
                Pushes.Enqueue((gatewayNodeId, span[i], protoId, messageId, sharedPayload.ToArray()));
            }
            return ValueTask.CompletedTask;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  1. 源生成双模式回包 + 对称零反射编码器 + 强类型 Push 推送
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task OuterGeneratedHandlers_DualReplyModes_AndSymmetricPush_WorkZeroReflection()
    {
        // 验证对称序列化器对 [PixiuBinary]、[MemoryPackable]、[MessagePackObject] 均已完成编译期自动注册
        PixiuGeneratedProtocol.EnsureInitialized();
        Assert.Equal((ushort)18501, PixiuPacketSerializer<OuterShopBuyReq>.ProtoId);
        Assert.Equal((ushort)16902, PixiuPacketSerializer<SampleMemoryPackPacket>.ProtoId);
        Assert.Equal((ushort)16903, PixiuPacketSerializer<SampleMessagePackPacket>.ProtoId);

        var memBytes = PixiuGeneratedProtocol.EncodeToBytes(new SampleMemoryPackPacket { ItemId = 77, Count = 3 });
        var memDecoded = PixiuGeneratedProtocol.Decode<SampleMemoryPackPacket>(memBytes);
        Assert.Equal(77, memDecoded.ItemId);
        Assert.Equal(3, memDecoded.Count);

        var msgBytes = PixiuGeneratedProtocol.EncodeToBytes(new SampleMessagePackPacket { GuildId = 99887766L });
        var msgDecoded = PixiuGeneratedProtocol.Decode<SampleMessagePackPacket>(msgBytes);
        Assert.Equal(99887766L, msgDecoded.GuildId);

        var registry = new OuterPacketHandlerRegistry();
        var handlers = new OuterUnitGeneratedHandlers();
        registry.RegisterGeneratedOuterHandlers(handlers);

        var anchor = MakeAnchor(roleId: 10086);
        var sink = new RecordingPushSink();

        // (a) 模式 1：强类型 ValueTask<OuterShopBuyRes> + PushToSelfAsync<OuterWalletNoticePush>
        var buyReqBytes = PixiuGeneratedProtocol.EncodeToBytes(new OuterShopBuyReq { ItemId = 501, Quantity = 4 });
        var buyEnv = MakeEnv(10086, 18501, 42, buyReqBytes, traceId: 0x0BCDEF0123456789L);
        var buyResp = await registry.DispatchAsync(anchor, buyEnv, sink, CancellationToken.None);

        Assert.True(buyResp.Handled);
        Assert.Equal((ushort)18502, buyResp.ReplyProtoId);

        var decodedBuy = PixiuGeneratedProtocol.Decode<OuterShopBuyRes>(buyResp.ReplyPayload);
        Assert.True(decodedBuy.Ok);
        Assert.Equal(900, decodedBuy.RemainingGold);
        Assert.Equal("0bcdef0123456789", decodedBuy.TraceHex);
        Assert.Equal("role=10086;item=501", decodedBuy.Note);

        Assert.True(sink.Pushes.TryDequeue(out var pushed));
        Assert.Equal((ushort)18503, pushed.ProtoId);
        var walletPush = PixiuGeneratedProtocol.Decode<OuterWalletNoticePush>(pushed.Payload);
        Assert.Equal(-100, walletPush.DeltaGold);

        // (b) Task<OuterOptionalPingRes?>：返回 null => HandledNoReply；返回非空 => 18505
        var noReplyEnv = MakeEnv(
            10086, 18504, 43,
            PixiuGeneratedProtocol.EncodeToBytes(new OuterOptionalPingReq { WantReply = false, Echo = 9 }));
        var noReplyResp = await registry.DispatchAsync(anchor, noReplyEnv, sink, CancellationToken.None);
        Assert.True(noReplyResp.Handled);
        Assert.Equal((ushort)0, noReplyResp.ReplyProtoId);

        var withReplyEnv = MakeEnv(
            10086, 18504, 44,
            PixiuGeneratedProtocol.EncodeToBytes(new OuterOptionalPingReq { WantReply = true, Echo = 9 }));
        var withReplyResp = await registry.DispatchAsync(anchor, withReplyEnv, sink, CancellationToken.None);
        Assert.Equal((ushort)18505, withReplyResp.ReplyProtoId);
        Assert.Equal(10, PixiuGeneratedProtocol.Decode<OuterOptionalPingRes>(withReplyResp.ReplyPayload).Echo);

        // (c) 模式 2：ctx.SetReply<T> 与 ctx.SuppressReply()
        var manualEnv = MakeEnv(
            10086, 18506, 45,
            PixiuGeneratedProtocol.EncodeToBytes(new OuterManualReplyReq { Tag = "vip" }),
            traceId: 0x55L);
        var manualResp = await registry.DispatchAsync(anchor, manualEnv, sink, CancellationToken.None);
        Assert.Equal((ushort)18502, manualResp.ReplyProtoId);
        Assert.Equal("manual:vip", PixiuGeneratedProtocol.Decode<OuterShopBuyRes>(manualResp.ReplyPayload).Note);

        var suppressedEnv = MakeEnv(
            10086, 18506, 46,
            PixiuGeneratedProtocol.EncodeToBytes(new OuterManualReplyReq { Tag = "suppress" }));
        var suppressedResp = await registry.DispatchAsync(anchor, suppressedEnv, sink, CancellationToken.None);
        Assert.Equal((ushort)0, suppressedResp.ReplyProtoId);

        // (d) 原始 OuterPacketEnvelope 签名
        var rawResp = await registry.DispatchAsync(
            anchor,
            MakeEnv(10086, 18507, 47, new byte[] { 9, 8, 7 }),
            sink,
            CancellationToken.None);
        Assert.Equal((ushort)18507, rawResp.ReplyProtoId);
        Assert.Equal(new byte[] { 9, 8, 7 }, rawResp.ReplyPayload);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  2. 自定义业务 TContext 同步 / 异步工厂桥接重载
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task CustomOuterContext_SyncAndAsyncFactory_BridgesBusinessContextToOuterRegistry()
    {
        var handlers = new CustomContextOuterHandlers();
        var anchor = MakeAnchor(roleId: 7001, gatewayId: "gw-1");
        var sink = new RecordingPushSink();

        // 同步工厂重载
        var syncRegistry = new OuterPacketHandlerRegistry();
        syncRegistry.RegisterGeneratedOuterHandlers(
            handlers,
            outerCtx => new CustomDomainOuterContext(outerCtx, "tenant-sync"));

        var resp1 = await syncRegistry.DispatchAsync(
            anchor,
            MakeEnv(7001, 18501, 1, PixiuGeneratedProtocol.EncodeToBytes(new OuterShopBuyReq { ItemId = 9, Quantity = 2 }), gatewayId: "gw-1"),
            sink,
            CancellationToken.None);
        Assert.Equal("tenant-sync:7001:9", PixiuGeneratedProtocol.Decode<OuterShopBuyRes>(resp1.ReplyPayload).Note);

        // 异步工厂重载
        var asyncRegistry = new OuterPacketHandlerRegistry();
        asyncRegistry.RegisterGeneratedOuterHandlers(
            handlers,
            async (outerCtx, _) =>
            {
                await Task.Yield();
                return new CustomDomainOuterContext(outerCtx, "tenant-async");
            });

        var resp2 = await asyncRegistry.DispatchAsync(
            anchor,
            MakeEnv(7001, 18506, 2, PixiuGeneratedProtocol.EncodeToBytes(new OuterManualReplyReq { Tag = "ok" }), gatewayId: "gw-1"),
            sink,
            CancellationToken.None);
        Assert.Equal("tenant-async:ok", PixiuGeneratedProtocol.Decode<OuterShopBuyRes>(resp2.ReplyPayload).Note);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  3. Outer AOP 拦截管道（洋葱模型 + 异常转错误包）与跨 Silo TraceId 自动恢复
    // ════════════════════════════════════════════════════════════════════════

    private sealed class OrderRecordingFilter(string name, List<string> timeline) : IOuterPacketFilter
    {
        public async ValueTask<OuterPacketResponse> InvokeAsync(
            OuterPacketContext context,
            OuterPacketFilterNext next)
        {
            timeline.Add($"{name}:before:{PixiuTraceContext.CurrentTraceId:x}");
            context.Items[name] = true;
            try
            {
                var res = await next(context).ConfigureAwait(false);
                timeline.Add($"{name}:after:{res.ReplyProtoId}");
                return res;
            }
            catch (InvalidOperationException ex) when (name == "F1")
            {
                timeline.Add($"{name}:caught:{ex.Message}");
                return new OuterPacketResponse(
                    Handled: true,
                    ReplyProtoId: 18502,
                    ReplyPayload: PixiuGeneratedProtocol.EncodeToBytes(new OuterShopBuyRes
                    {
                        Ok = false,
                        RemainingGold = 0,
                        TraceHex = PixiuTraceContext.CurrentTraceId.ToString("x"),
                        Note = $"error:{ex.Message}",
                    }));
            }
        }
    }

    [Fact]
    public async Task OuterFilterPipeline_OnionOrder_ExceptionShortCircuit_AndCrossSiloTraceIdRestoration()
    {
        var timeline = new List<string>();
        var registry = new OuterPacketHandlerRegistry();
        registry.AddFilter(new OrderRecordingFilter("F1", timeline));
        registry.AddFilter(new OrderRecordingFilter("F2", timeline));

        registry.Register(18590, new DelegateOuterPacketHandler(ctx =>
        {
            // 验证拦截器与终端 Handler 共享同一个 OuterPacketContext 实例且 TraceId 已恢复
            Assert.True(ctx.Items.ContainsKey("F1") && ctx.Items.ContainsKey("F2"));
            timeline.Add($"handler:{PixiuTraceContext.CurrentTraceId:x}");
            ctx.SetReply(new OuterShopBuyRes { Ok = true, RemainingGold = 1, TraceHex = "ok", Note = "done" });
            return ValueTask.FromResult(ctx.BuildOuterResponse());
        }));

        registry.Register(18591, new DelegateOuterPacketHandler(_ =>
            throw new InvalidOperationException("insufficient_currency")));

        var anchor = MakeAnchor(888, "gw-1");
        var sink = new RecordingPushSink();

        using (PixiuTraceContext.BeginScope(0x1111L))
        {
            var okResp = await registry.DispatchAsync(
                anchor,
                MakeEnv(888, 18590, 10, [], traceId: 0x0AFEBABEL, gatewayId: "gw-1"),
                sink,
                CancellationToken.None);

            Assert.Equal((ushort)18502, okResp.ReplyProtoId);
            Assert.Equal(0x1111L, PixiuTraceContext.CurrentTraceId); // 退出后严格还原外层 TraceId
        }

        Assert.Equal(
            new[]
            {
                "F1:before:afebabe",
                "F2:before:afebabe",
                "handler:afebabe",
                "F2:after:18502",
                "F1:after:18502",
            },
            timeline);

        // 验证外层 Filter 捕获业务异常并统一转换为客户端可解析错误包
        timeline.Clear();
        var errResp = await registry.DispatchAsync(
            anchor,
            MakeEnv(888, 18591, 11, [], traceId: 0xDEADL, gatewayId: "gw-1"),
            sink,
            CancellationToken.None);
        Assert.Equal((ushort)18502, errResp.ReplyProtoId);
        var decodedErr = PixiuGeneratedProtocol.Decode<OuterShopBuyRes>(errResp.ReplyPayload);
        Assert.False(decodedErr.Ok);
        Assert.Equal("error:insufficient_currency", decodedErr.Note);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  4. ProtoRouteTable 自定义号段、多模块 Merge 冲突检测与 GatewayOptions 集成
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ProtoRouteTable_RangeOverrides_MultiModuleMerge_AndGatewayOptionsIntegration()
    {
        // 默认内置规则下 14500 属于 BattleRealtime (13000..15999)，5500 属于 Unknown (< 10000)
        var defaultTable = new ProtoRouteTable();
        Assert.Equal(RoutePlane.BattleRealtime, defaultTable.Resolve(14500).Plane);
        Assert.Equal(RoutePlane.Unknown, defaultTable.Resolve(5500).Plane);

        // 使用生成路由表并叠加业务自定义号段（覆盖内置 13000..15999 与 5000..5999）与单点覆盖
        var generatedWithRanges = PixiuGeneratedProtocol.CreateRouteTable(
            overrides: [new ProtoRouteRule(14200, RoutePlane.GatewayLocal, RequiresAuth: false)],
            rangeOverrides:
            [
                new ProtoRouteRangeRule(13000, 15999, RoutePlane.OuterBusiness, RequiresAuth: true),
                new ProtoRouteRangeRule(14000, 14499, RoutePlane.BattleRealtime, RequiresAuth: true),
                new ProtoRouteRangeRule(5000, 5999, RoutePlane.OuterBusiness, RequiresAuth: true),
            ]);

        // 优先级校验：显式单点 (14200) > 后注册号段 (14000..14499) > 先注册号段 (13000..15999) > 内置默认
        Assert.Equal(RoutePlane.GatewayLocal, generatedWithRanges.Resolve(14200).Plane);
        Assert.False(generatedWithRanges.Resolve(14200).RequiresAuth);
        Assert.Equal(RoutePlane.BattleRealtime, generatedWithRanges.Resolve(14100).Plane);
        Assert.Equal(RoutePlane.OuterBusiness, generatedWithRanges.Resolve(14500).Plane);
        Assert.Equal(RoutePlane.OuterBusiness, generatedWithRanges.Resolve(5500).Plane);
        Assert.Equal(RoutePlane.OuterBusiness, generatedWithRanges.Resolve(18501).Plane);

        // 多模块 Merge 校验：不相交或完全一致允许合并；同协议号配置不一致在 throwOnConflict=true 时抛异常
        var moduleA = new ProtoRouteTable([new ProtoRouteRule(21001, RoutePlane.OuterBusiness, true)]);
        var moduleB = new ProtoRouteTable([new ProtoRouteRule(21002, RoutePlane.OuterBusiness, true)]);
        var merged = ProtoRouteTable.Merge(throwOnConflict: true, generatedWithRanges, moduleA, moduleB);
        Assert.Equal(RoutePlane.OuterBusiness, merged.Resolve(21001).Plane);
        Assert.Equal(RoutePlane.OuterBusiness, merged.Resolve(21002).Plane);

        var conflictingModule = new ProtoRouteTable([new ProtoRouteRule(21001, RoutePlane.BattleRealtime, true)]);
        Assert.Throws<InvalidOperationException>(() =>
            ProtoRouteTable.Merge(throwOnConflict: true, merged, conflictingModule));

        var overridden = merged.MergeWith(conflictingModule); // throwOnConflict 默认为 false，允许显式后覆盖前
        Assert.Equal(RoutePlane.BattleRealtime, overridden.Resolve(21001).Plane);

        // 验证 GatewayOptions.RouteTable 直接驱动 GatewayServer
        var gw = new GatewayServer(new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-route-opt",
            RouteTable = merged,
        });
        Assert.Same(merged, gw.RouteTable);
        Assert.Equal(RoutePlane.OuterBusiness, gw.RouteTable.Resolve(14500).Plane);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  5. 全链路 E2E：PixiuGameClient.RequestAsync (32 并发) <-> Gateway <-> Orleans 10 Silo DI
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task EndToEnd_ClientRequestAsync_Gateway_OuterOrleansSilo_DI_AndConcurrent32Rpc()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var outerRpcPort = GetFreeTcpPort();
        var siloPort = GetFreeTcpPort();
        var orleansGwPort = GetFreeTcpPort();

        // 1. 使用真实 OuterHostBootstrap 启动 Orleans 10 Silo，验证生成的 Add{Handler}OuterHandlers() DI 扩展自动装配
        using var outerHost = OuterHostBootstrap.BuildHost(
            args:
            [
                "--NodeId", "outer-125-e2e",
                "--ClusterId", $"cluster-125-{Guid.NewGuid():N}",
                "--BindIp", "127.0.0.1",
                "--AdvertisedIp", "127.0.0.1",
                "--RpcPort", outerRpcPort.ToString(),
                "--SiloPort", siloPort.ToString(),
                "--OrleansGatewayPort", orleansGwPort.ToString(),
                "--ClusteringProvider", "Development",
            ],
            configureServices: (builder, _) =>
            {
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                builder.Services.AddSingleton<OuterEchoDomainService>();
                builder.Services.AddOuterE2EShopHandlersOuterHandlers();
            });

        await outerHost.StartAsync(cts.Token);
        var ingress = outerHost.Services.GetRequiredService<OuterIngressServer>();

        await using var outerBridge = new OuterPlaneBridge("gw-125-e2e");
        var gwOptions = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-125-e2e",
            MonitoringHttpPort = -1,
            ReconnectGraceSeconds = 0,
            // 14501 默认在内置 13000..15999 BattleRealtime 区间，通过生成路由表自动精准路由至 OuterBusiness！
            RouteTable = PixiuGeneratedProtocol.CreateRouteTable(),
        };
        gwOptions.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Tcp,
        });

        await using var gateway = new GatewayServer(gwOptions, outerForwarder: outerBridge);
        outerBridge.AttachOutbound(gateway.Outbound);
        gateway.Start();
        await outerBridge.ConnectOuterSiloAsync(ingress.BoundEndPoint!, "outer-125-e2e", cts.Token);

        var gwTcpPort = gateway.GetBoundEndPoint(TransportProtocol.Tcp)!.Port;

        try
        {
            await using var client = new PixiuGameClient(new PixiuClientOptions
            {
                HeartbeatInterval = TimeSpan.Zero,
                DefaultRequestTimeout = TimeSpan.FromSeconds(8),
            });

            await client.ConnectTcpAsync("127.0.0.1", gwTcpPort, cts.Token);
            var auth = await client.AuthenticateByRoleIdAsync(556677L, cts.Token);
            Assert.True(auth.Success);

            // 2. 并发打满 32 个乱序异步 RPC（服务端按 Seq%5 交错延迟），验证 MessageId 100% 精确关联无串包
            const int concurrency = 32;
            var tasks = new Task<CustomRangeOuterEchoRes>[concurrency];
            for (var i = 0; i < concurrency; i++)
            {
                var seq = i + 1;
                tasks[i] = client.RequestAsync<CustomRangeOuterEchoReq, CustomRangeOuterEchoRes>(
                    new CustomRangeOuterEchoReq { Seq = seq, Text = $"payload-{seq}" },
                    ct: cts.Token);
            }

            var responses = await Task.WhenAll(tasks);
            for (var i = 0; i < concurrency; i++)
            {
                var expectedSeq = i + 1;
                Assert.Equal(556677L, responses[i].RoleId);
                Assert.Equal(expectedSeq, responses[i].Seq);
                Assert.EndsWith($":payload-{expectedSeq}", responses[i].EchoText);
                Assert.NotEqual(0L, responses[i].ServerTraceId); // 验证网关生成的 TraceId 已跨越 InternalRpc 恢复到 Silo Grain 上下文
            }

            var domainSvc = outerHost.Services.GetRequiredService<OuterEchoDomainService>();
            Assert.Equal(concurrency, domainSvc.Invocations);

            // 3. 验证单向无回包消息在调用 RequestAsync 时按预期触发 TimeoutException 且自动清理挂起表
            await Assert.ThrowsAsync<TimeoutException>(() =>
                client.RequestAsync<OuterSilentNoReplyReq, CustomRangeOuterEchoRes>(
                    new OuterSilentNoReplyReq { Nonce = 99 },
                    timeout: TimeSpan.FromMilliseconds(180),
                    ct: cts.Token));
        }
        finally
        {
            await outerHost.StopAsync(CancellationToken.None);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  6. Roslyn 编译期诊断（PIXIU007 / PIXIU008）与纯 AOT 零 Orleans 条件裁剪测试
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void RoslynDiagnostics_PIXIU007_PIXIU008_AndZeroOrleansConditionalCompilation()
    {
        // (a) 当引用了 Pixiu.Outer.Abstractions 时：触发 PIXIU007（回包无 [PixiuMessage]）与 PIXIU008（BattleRealtime 绑到 OuterPacketContext）
        const string badSource = """
            using System.Threading.Tasks;
            using Pixiu.Outer.Abstractions;
            using Pixiu.Protocol;

            namespace DemoBad;

            public sealed class UnannotatedReply
            {
                public byte[] ToBytes() => [];
                public static UnannotatedReply Decode(System.ReadOnlySpan<byte> s) => new();
            }

            [PixiuMessage(19001, RoutePlane.OuterBusiness)]
            public sealed class ValidReq
            {
                public byte[] ToBytes() => [];
                public static ValidReq Decode(System.ReadOnlySpan<byte> s) => new();
            }

            [PixiuMessage(3001, RoutePlane.BattleRealtime)]
            public sealed class MisroutedBattleReq
            {
                public byte[] ToBytes() => [];
                public static MisroutedBattleReq Decode(System.ReadOnlySpan<byte> s) => new();
            }

            public sealed class BadOuterHandlers
            {
                [PixiuHandler]
                public ValueTask<UnannotatedReply> OnMissingReplyAttr(OuterPacketContext ctx, ValidReq req) =>
                    ValueTask.FromResult(new UnannotatedReply());

                [PixiuHandler]
                public ValueTask OnMisroutedPlane(OuterPacketContext ctx, MisroutedBattleReq req) =>
                    ValueTask.CompletedTask;
            }
            """;

        var withOuterComp = CreateTestCompilation(badSource, includeOuterAbstractions: true);
        CSharpGeneratorDriver.Create(new PixiuProtocolGenerator())
            .RunGeneratorsAndUpdateCompilation(withOuterComp, out _, out var diagsWithOuter);

        Assert.Contains(diagsWithOuter, d => d.Id == "PIXIU007" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diagsWithOuter, d => d.Id == "PIXIU008" && d.Severity == DiagnosticSeverity.Warning);

        // (b) 当工程未引用 Pixiu.Outer.Abstractions（例如纯 NativeAOT Gateway/Battle/Client 工程）时：
        //     绝不生成 PixiuOuterHandlerBindings.g.cs，且生成代码 100% 零报错编译通过！
        const string pureAotSource = """
            using System.Threading.Tasks;
            using Pixiu.Protocol;

            namespace DemoPureAot;

            [PixiuMessage(3101, RoutePlane.BattleRealtime)]
            public sealed class PureMoveReq
            {
                public byte[] ToBytes() => [1, 2];
                public static PureMoveReq Decode(System.ReadOnlySpan<byte> s) => new();
            }

            public sealed class PureBattleCtx { }

            public sealed class PureBattleHandlers
            {
                [PixiuHandler]
                public ValueTask OnMove(PureBattleCtx ctx, PureMoveReq req) => ValueTask.CompletedTask;
            }
            """;

        var pureAotComp = CreateTestCompilation(pureAotSource, includeOuterAbstractions: false);
        var runResult = CSharpGeneratorDriver.Create(new PixiuProtocolGenerator())
            .RunGeneratorsAndUpdateCompilation(pureAotComp, out var updatedPureComp, out var pureGenDiags)
            .GetRunResult();

        Assert.Empty(pureGenDiags);
        var generatedHintNames = runResult.GeneratedTrees.Select(t => Path.GetFileName(t.FilePath)).ToArray();
        Assert.Contains("PixiuProtocolRegistry.g.cs", generatedHintNames);
        Assert.Contains("PixiuHandlerBindings.g.cs", generatedHintNames);
        Assert.DoesNotContain("PixiuOuterHandlerBindings.g.cs", generatedHintNames);

        var compileErrors = updatedPureComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.Empty(compileErrors);
    }

    private static CSharpCompilation CreateTestCompilation(string source, bool includeOuterAbstractions)
    {
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var refs = new List<MetadataReference>();
        foreach (var asmPath in trustedAssemblies)
        {
            var fileName = Path.GetFileName(asmPath);
            if (fileName.StartsWith("System.", StringComparison.Ordinal) ||
                fileName is "mscorlib.dll" or "netstandard.dll")
            {
                refs.Add(MetadataReference.CreateFromFile(asmPath));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(PixiuMessageAttribute).Assembly.Location));
        if (includeOuterAbstractions)
        {
            refs.Add(MetadataReference.CreateFromFile(typeof(IOuterPacketHandlerRegistry).Assembly.Location));
        }

        return CSharpCompilation.Create(
            assemblyName: "GeneratorDiagTestAsm",
            syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
