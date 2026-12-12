using System.Buffers.Binary;
using System.Net;
using System.Text;
using Orleans;
using Orleans.Runtime;
using Pixiu.Battle.Core;
using Pixiu.Gateway.Core;
using Pixiu.InternalRpc;
using Pixiu.Outer.Grains;
using Xunit;

namespace Pixiu.Tests.Cluster;

public sealed class CustomControlRpcTests
{
    [Fact]
    public async Task BattlePlaneBridge_AndBattleNodeServer_CustomControlRpc_ExactFallbackExceptionAndReservedIdGuard()
    {
        await using var battle = new BattleNodeServer("battle-custom-1", new IPEndPoint(IPAddress.Loopback, 0));

        // 1. 保留号段保护：1..100 保留给框架内置控制 RPC，禁止覆盖或误调
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            battle.RegisterCustomRpcHandler(BattleProtoIds.RpcEnterScene, static (_, _) => ValueTask.FromResult(CustomInternalRpcResult.Ok())));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            battle.RegisterCustomRpcHandler(100, static (_, _) => ValueTask.FromResult(CustomInternalRpcResult.Ok())));

        // 2. 注册 101、120 精确处理器、119 异常处理器及兜底处理器
        battle.RegisterCustomRpcHandler(101, (req, _) =>
        {
            var reply = Encoding.UTF8.GetBytes($"exact-101:{req.PeerNodeId}:{req.RoleId}:{req.SceneId}:{Encoding.UTF8.GetString(req.Payload.Span)}");
            return ValueTask.FromResult(CustomInternalRpcResult.Ok(reply));
        });

        battle.RegisterCustomRpcHandler(120, (req, _) =>
        {
            var val = BinaryPrimitives.ReadInt32BigEndian(req.Payload.Span);
            var outBuf = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(outBuf, val * 2);
            return ValueTask.FromResult(CustomInternalRpcResult.Ok(outBuf));
        });

        battle.RegisterCustomRpcHandler(119, static (_, _) => throw new InvalidOperationException("Simulated custom RPC fault"));

        battle.SetFallbackCustomRpcHandler((req, _) =>
        {
            var reply = Encoding.UTF8.GetBytes($"fallback-{req.RpcId}:{req.RoleId}");
            return ValueTask.FromResult(CustomInternalRpcResult.Ok(reply));
        });

        battle.Start();

        await using var bridge = new BattlePlaneBridge("gw-custom-1");
        await bridge.ConnectBattleNodeAsync("battle-custom-1", battle.BoundEndPoint!);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await bridge.CallCustomRpcAsync("battle-custom-1", 100, 1, 1, ReadOnlyMemory<byte>.Empty));

        // 内置进场 RPC 不受任何影响
        Assert.True(await bridge.EnterSceneAsync("battle-custom-1", sceneId: 5001, roleId: 9001, x: 10, y: 20, heading: 0));

        // 精确命中 101 & 120
        var res101 = await bridge.CallCustomRpcAsync("battle-custom-1", 101, roleId: 9001, sceneId: 5001, "gm-kick"u8.ToArray());
        Assert.True(res101.Success);
        Assert.Equal("exact-101:gw-custom-1:9001:5001:gm-kick", Encoding.UTF8.GetString(res101.Payload.Span));

        var req120 = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(req120, 21);
        var res120 = await bridge.CallCustomRpcAsync("battle-custom-1", 120, roleId: 0, sceneId: 5001, req120);
        Assert.True(res120.Success);
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(res120.Payload.Span));

        // 未注册的 115 命中兜底处理器
        var resFallback = await bridge.CallCustomRpcAsync("battle-custom-1", 115, roleId: 777, sceneId: 5001, ReadOnlyMemory<byte>.Empty);
        Assert.True(resFallback.Success);
        Assert.Equal("fallback-115:777", Encoding.UTF8.GetString(resFallback.Payload.Span));

        // 119 抛出未捕获异常 -> 安全返回 Success=false 且不打断底层 TCP 长连接
        var resFault = await bridge.CallCustomRpcAsync("battle-custom-1", 119, roleId: 9001, sceneId: 5001, ReadOnlyMemory<byte>.Empty);
        Assert.False(resFault.Success);

        // 长连接依然健康，后续 101 调用照常成功
        var resAfterFault = await bridge.CallCustomRpcAsync("battle-custom-1", 101, roleId: 9002, sceneId: 5001, "still-alive"u8.ToArray());
        Assert.True(resAfterFault.Success);
        Assert.Equal("exact-101:gw-custom-1:9002:5001:still-alive", Encoding.UTF8.GetString(resAfterFault.Payload.Span));

        // 注销 120 并清除兜底处理器后，未命中编号返回失败
        Assert.True(battle.UnregisterCustomRpcHandler(120));
        battle.SetFallbackCustomRpcHandler(null);
        var resUnregistered = await bridge.CallCustomRpcAsync("battle-custom-1", 120, roleId: 0, sceneId: 5001, req120);
        Assert.False(resUnregistered.Success);
    }

    [Fact]
    public async Task OuterPlaneBridge_AndOuterIngressServer_CustomControlRpc_ExactFallbackAndReservedIdGuard()
    {
        await using var ingress = new OuterIngressServer(
            new IPEndPoint(IPAddress.Loopback, 0),
            new StubGrainFactory(),
            siloNodeId: "outer-custom-1",
            enableClusterDirectoryRegistration: false);

        // 1. 保留号段保护：1..999 保留给框架内置 OuterRpcIds
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ingress.RegisterCustomRpcHandler(101, static (_, _) => ValueTask.FromResult(CustomInternalRpcResult.Ok())));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ingress.RegisterCustomRpcHandler(999, static (_, _) => ValueTask.FromResult(CustomInternalRpcResult.Ok())));

        ingress.RegisterCustomRpcHandler(1001, (req, _) =>
        {
            var reply = Encoding.UTF8.GetBytes($"outer-1001:{req.PeerNodeId}:{req.RoleId}:{req.SceneId}:{Encoding.UTF8.GetString(req.Payload.Span)}");
            return ValueTask.FromResult(CustomInternalRpcResult.Ok(reply));
        });

        ingress.RegisterCustomRpcHandler(1099, static (_, _) => throw new InvalidOperationException("Simulated outer RPC error"));

        ingress.SetFallbackCustomRpcHandler((req, _) =>
        {
            var reply = Encoding.UTF8.GetBytes($"outer-fallback-{req.RpcId}:{req.SceneId}");
            return ValueTask.FromResult(CustomInternalRpcResult.Ok(reply));
        });

        ingress.Start();

        await using var bridge = new OuterPlaneBridge("battle-node-custom");
        await bridge.ConnectOuterSiloAsync(ingress.BoundEndPoint!, "outer-custom-1");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await bridge.CallCustomRpcAsync(999, 1, 1, ReadOnlyMemory<byte>.Empty));

        var res1001 = await bridge.CallCustomRpcAsync(1001, roleId: 88001, sceneId: 3001, "reload-table"u8.ToArray());
        Assert.True(res1001.Success);
        Assert.Equal("outer-1001:battle-node-custom:88001:3001:reload-table", Encoding.UTF8.GetString(res1001.Payload.Span));

        var resFallback = await bridge.CallCustomRpcAsync(1050, roleId: 0, sceneId: 3009, ReadOnlyMemory<byte>.Empty);
        Assert.True(resFallback.Success);
        Assert.Equal("outer-fallback-1050:3009", Encoding.UTF8.GetString(resFallback.Payload.Span));

        var resFault = await bridge.CallCustomRpcAsync(1099, roleId: 88001, sceneId: 3001, ReadOnlyMemory<byte>.Empty);
        Assert.False(resFault.Success);

        // 连接依然存活
        var resAfter = await bridge.CallCustomRpcAsync(1001, roleId: 88002, sceneId: 3001, "ok"u8.ToArray());
        Assert.True(resAfter.Success);
        Assert.Equal("outer-1001:battle-node-custom:88002:3001:ok", Encoding.UTF8.GetString(resAfter.Payload.Span));
    }

    private sealed class StubGrainFactory : IGrainFactory
    {
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidKey =>
            throw new NotSupportedException();
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerKey =>
            throw new NotSupportedException();
        public TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithStringKey =>
            throw new NotSupportedException();
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidCompoundKey =>
            throw new NotSupportedException();
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerCompoundKey =>
            throw new NotSupportedException();
        public TGrainObserverInterface CreateObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver =>
            throw new NotSupportedException();
        public void DeleteObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver =>
            throw new NotSupportedException();
        public IAddressable GetGrain(GrainId grainId) => throw new NotSupportedException();
        public IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType) => throw new NotSupportedException();
        public TGrainInterface GetGrain<TGrainInterface>(GrainId grainId) where TGrainInterface : IAddressable => throw new NotSupportedException();
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey) => throw new NotSupportedException();
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey) => throw new NotSupportedException();
        public IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey) => throw new NotSupportedException();
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey, string keyExtension) => throw new NotSupportedException();
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey, string keyExtension) => throw new NotSupportedException();
        public IAddressable GetGrain(Type grainInterfaceType, IdSpan grainPrimaryKey) => throw new NotSupportedException();
        public IAddressable GetGrain(Type grainInterfaceType, IdSpan grainPrimaryKey, string grainClassNamePrefix) => throw new NotSupportedException();
    }
}
