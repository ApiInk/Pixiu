using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Generators;
using Pixiu.InternalRpc;
using Pixiu.Navigation;
using Pixiu.Protocol;
using Xunit;

namespace Pixiu.Tests;

/// <summary>
/// v1.3.2 战斗服、外围入口与源生成器审计修复回归测试（覆盖 H2 广播异常回收、M8 单系统异常隔离与熔断、
/// M9 自定义 RPC 非阻塞分发与 RpcGetSceneStats、M10 真实时间间隔反作弊与纠偏、A* 堆自动扩容、
/// CombatHookPipeline 免疫/闪避钩子语义、RingBufferBattleEventSink 告警节流及 PixiuBinaryGenerator 隐藏成员与基类 PIXIU010）。
/// </summary>
public sealed class Hardening132BattleTests
{
    [Fact]
    public void H2_SyncBroadcastSystem_ThrowingSink_StillRecyclesTiersAndDoesNotReplayStaleArena()
    {
        var sink = new FlakyOutboundSink(throwOnFirstCall: true);
        var scene = new EcsSceneInstance(
            sceneId: 13201,
            outbound: sink,
            eventSink: new RingBufferBattleEventSink(64));

        var p1 = new AoiEntityKey(EntityKind.Player, 1001);
        var p2 = new AoiEntityKey(EntityKind.Player, 1002);
        scene.SpawnEntity(p1, 0, 0, 0, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-1");
        scene.SpawnEntity(p2, 10, 0, 0, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-1");

        // 第 1 帧：OutboundSink 首次调用抛出异常 -> 广播系统必须记录 DispatchFaults 且在 finally 中回收桶，绝不重复发送同一帧
        scene.StepTick(1000, 33);
        Assert.Equal(1L, scene.BroadcastSystem.DispatchFaults);
        var attemptsAfterTick1 = sink.TotalAttempts;
        Assert.True(attemptsAfterTick1 >= 1);

        // 第 2 帧：无新脏数据 -> 不得重放第 1 帧残留的 Arena 脏载荷
        scene.StepTick(1033, 33);
        Assert.Equal(attemptsAfterTick1, sink.TotalAttempts);
    }

    [Fact]
    public void M8_EcsSceneInstance_PerSystemIsolation_CircuitBreaker_AndMetricsExposure()
    {
        var scene = new EcsSceneInstance(
            sceneId: 13202,
            outbound: new FlakyOutboundSink(throwOnFirstCall: false),
            eventSink: new RingBufferBattleEventSink(64));

        scene.Pipeline.MaxConsecutiveFailures = 2;

        var badSystem = new AlwaysThrowingSystem("BrokenAiSystem");
        var goodSystem = new CountingSystem("HealthyAfterSystem");
        scene.Pipeline.Add(badSystem);
        scene.Pipeline.Add(goodSystem);

        var faults = new List<SceneSystemFault>();
        scene.SystemTickFaulted += f => faults.Add(f);

        // 第 1、2 帧：badSystem 抛异常被隔离，goodSystem 仍正常执行；第 2 帧触发熔断禁用 badSystem
        scene.StepTick(1000, 33);
        scene.StepTick(1033, 33);
        Assert.Equal(2, goodSystem.TickCount);
        Assert.Equal(2, badSystem.AttemptCount);
        Assert.True(scene.Pipeline.IsSystemDisabled(badSystem));
        Assert.Equal(2, faults.Count);
        Assert.All(faults, f => Assert.Equal("BrokenAiSystem", f.SystemName));
        Assert.True(faults[1].SystemDisabled);

        // 第 3 帧：badSystem 已被熔断跳过，不再继续抛异常，goodSystem 继续运行
        scene.StepTick(1066, 33);
        Assert.Equal(3, goodSystem.TickCount);
        Assert.Equal(2, badSystem.AttemptCount);

        var metrics = scene.GetMetrics();
        Assert.Equal(2L, metrics.UnhandledTickExceptions);
        Assert.Equal(1, metrics.DisabledSystems);
    }

    [Fact]
    public void H133_CircuitBreaker_AutoRecoversAfterCooldown()
    {
        var scene = new EcsSceneInstance(
            sceneId: 13301,
            outbound: new FlakyOutboundSink(throwOnFirstCall: false),
            eventSink: new RingBufferBattleEventSink(64));
        scene.Pipeline.MaxConsecutiveFailures = 2;
        scene.Pipeline.AutoRecoveryAfterMs = 1_000;

        var badSystem = new AlwaysThrowingSystem("RecoveringSystem");
        scene.Pipeline.Add(badSystem);

        scene.StepTick(1000, 33);
        scene.StepTick(1033, 33);
        Assert.True(scene.Pipeline.IsSystemDisabled(badSystem));
        Assert.Equal(2, badSystem.AttemptCount);

        // 超过冷却窗口后必须自动解除禁用并重试，避免结算/投递系统永久静默。
        scene.StepTick(2100, 33);
        Assert.False(scene.Pipeline.IsSystemDisabled(badSystem));
        Assert.Equal(3, badSystem.AttemptCount);
        Assert.Equal(0, scene.Pipeline.DisabledSystemCount);
    }

    [Fact]
    public async Task M9_BattleNodeServer_CustomRpcIsNonBlocking_AndRpcGetSceneStatsWorks()
    {
        await using var battle = new BattleNodeServer("battle-132-test", new IPEndPoint(IPAddress.Loopback, 0));
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        battle.RegisterCustomRpcHandler(201, async (req, ct) =>
        {
            slowStarted.TrySetResult();
            await releaseSlow.Task.WaitAsync(ct);
            return CustomInternalRpcResult.Ok(new byte[] { 0xAA });
        });
        battle.RegisterCustomRpcHandler(202, (req, ct) =>
            ValueTask.FromResult(CustomInternalRpcResult.Ok(new byte[] { 0xBB })));

        battle.Start();
        Assert.NotNull(battle.BoundEndPoint);

        await using var client = new InternalRpcClient("gw-132-test", battle.BoundEndPoint!, (_, _) => ValueTask.CompletedTask);
        await client.ConnectAsync();
        var conn = client.Connection!;

        // 1. 慢自定义 RPC 不得阻塞同一连接上的后续快 RPC
        var slowTask = conn.CallRpcAsync(201, roleId: 1, sceneId: 0, ReadOnlyMemory<byte>.Empty, timeoutMs: 5000).AsTask();
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        using var fastRes = await conn.CallRpcAsync(202, roleId: 1, sceneId: 0, ReadOnlyMemory<byte>.Empty, timeoutMs: 3000);
        Assert.Equal(1, fastRes.Flags);
        Assert.Equal((byte)0xBB, fastRes.PayloadSpan[0]);

        releaseSlow.TrySetResult();
        using var slowRes = await slowTask;
        Assert.Equal(1, slowRes.Flags);
        Assert.Equal((byte)0xAA, slowRes.PayloadSpan[0]);

        // 2. 内置 RpcGetSceneStats：先进入一个场景，再查询单场景统计与节点汇总
        var enterPayload = new byte[12];
        BinaryPrimitives.WriteSingleBigEndian(enterPayload.AsSpan(0, 4), 10f);
        BinaryPrimitives.WriteSingleBigEndian(enterPayload.AsSpan(4, 4), 20f);
        BinaryPrimitives.WriteSingleBigEndian(enterPayload.AsSpan(8, 4), 0f);
        using (var enterRes = await conn.CallRpcAsync(BattleProtoIds.RpcEnterScene, roleId: 8001, sceneId: 77, enterPayload, timeoutMs: 3000))
        {
            Assert.Equal(1, enterRes.Flags);
        }

        await Task.Delay(80); // 让场景 Tick 消费进场输入

        using var sceneStatsRes = await conn.CallRpcAsync(BattleProtoIds.RpcGetSceneStats, roleId: 0, sceneId: 77, ReadOnlyMemory<byte>.Empty, timeoutMs: 3000);
        Assert.Equal(1, sceneStatsRes.Flags);
        Assert.True(BattleSceneStatsCodec.TryDecodeScene(sceneStatsRes.PayloadSpan, out var sceneStats));
        Assert.Equal(77L, sceneStats.SceneId);
        Assert.Equal(1, sceneStats.PlayerCount);

        using var nodeStatsRes = await conn.CallRpcAsync(BattleProtoIds.RpcGetSceneStats, roleId: 0, sceneId: 0, ReadOnlyMemory<byte>.Empty, timeoutMs: 3000);
        Assert.Equal(1, nodeStatsRes.Flags);
        Assert.True(BattleSceneStatsCodec.TryDecodeNode(nodeStatsRes.PayloadSpan, out var nodeSummary));
        Assert.Equal(1, nodeSummary.SceneCount);
        Assert.Equal(1, nodeSummary.TotalPlayers);
        Assert.False(nodeSummary.IsDraining);
    }

    [Fact]
    public void M10_AntiCheat_RejectsNaN_UsesRealElapsedTime_SupportsSpeedBuff_AndSendsCorrection()
    {
        var map = new GridNavMap(width: 100, height: 100, cellSize: 10f);
        var validator = new MovementAntiCheatValidator(map);

        // 1. 公共 API ValidateStep 自身必须拒绝 NaN / Infinity
        Assert.Equal(
            MovementValidationStatus.InvalidCoordinate,
            validator.ValidateStep(0f, 0f, float.NaN, 10f, 100, 380f).Status);
        Assert.Equal(
            MovementValidationStatus.InvalidCoordinate,
            validator.ValidateStep(0f, 0f, float.PositiveInfinity, 10f, 100, 380f).Status);

        // 2. 场景内使用真实移动时间间隔：每 150ms 移动 50 单位（速度 380/s，合法预算 ~65）不得误判 SpeedHack
        var sink = new RecordingOutboundSink();
        var scene = (EcsSceneInstance)new EcsSceneActorFactory(eventSink: new RingBufferBattleEventSink(64))
            .CreateScene(new SceneCreateOptions(13203, sink, 33, 100f, 500f));
        scene.AntiCheatValidator = validator;

        var key = new AoiEntityKey(EntityKind.Player, 9001);
        var ent = scene.SpawnEntity(key, 100f, 100f, 0f, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-1");
        scene.StepTick(1000, 33);

        var x1 = 150f;
        var y1 = 100f;
        var st1 = scene.ValidateClientMove(ent, ref x1, ref y1, nowMs: 1150);
        Assert.Equal(MovementValidationStatus.Valid, st1);

        // 3. 加速 Buff 场景：SetEntityMoveSpeed 生效后高位移同样合法
        Assert.True(scene.SetEntityMoveSpeed(key, 800f));
        var x2 = 220f;
        var y2 = 100f;
        var st2 = scene.ValidateClientMove(ent, ref x2, ref y2, nowMs: 1250);
        Assert.Equal(MovementValidationStatus.Valid, st2);

        // 3b. 低频上报（1.5s）必须按真实间隔放宽预算：280 单位 / 1.5s 远低于 380/s，不得误判。
        Assert.True(scene.SetEntityMoveSpeed(key, 380f));
        var x3 = 500f;
        var y3 = 100f;
        var st3 = scene.ValidateClientMove(ent, ref x3, ref y3, nowMs: 2750);
        Assert.Equal(MovementValidationStatus.Valid, st3);

        // 4. 明显瞬移触发 SpeedHack 并向移动者本人发送权威位置纠偏包（EntityPositionCorrectNotify）
        var cheatBuf = ArrayPool<byte>.Shared.Rent(12);
        BinaryPrimitives.WriteSingleBigEndian(cheatBuf.AsSpan(0, 4), 900f);
        BinaryPrimitives.WriteSingleBigEndian(cheatBuf.AsSpan(4, 4), 900f);
        BinaryPrimitives.WriteSingleBigEndian(cheatBuf.AsSpan(8, 4), 0f);
        scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerPacket,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
            ProtoId = SimProtoIds.PlayerMoveSync,
            MessageId = 77,
            RentedPayload = cheatBuf,
            PayloadLength = 12,
        });
        scene.StepTick(1300, 33);

        Assert.Contains(sink.Frames, f =>
            f.ProtoId == SimProtoIds.EntityPositionCorrectNotify && f.RoleIds.Contains(9001L));
    }

    [Fact]
    public void AStar_SmallMapWithManyLazyPushes_GrowsHeapWithoutDroppingNodes()
    {
        // 16x16 蛇形迷宫，强制 A* 在小网格上触发大量绕路与重复松弛压堆
        var map = new GridNavMap(width: 16, height: 16, cellSize: 1f);
        for (var y = 1; y < 15; y += 2)
        {
            var gapX = ((y / 2) % 2 == 0) ? 14 : 1;
            for (var x = 0; x < 16; x++)
            {
                if (x != gapX)
                {
                    map.SetBlocked(x, y, true);
                }
            }
        }

        var finder = new GridAStarPathfinder(map);
        var path = new List<GridPoint>();
        var found = finder.FindPath(0, 0, 15, 15, path);
        Assert.True(found);
        Assert.True(path.Count > 10);
    }

    [Fact]
    public void CombatHookPipeline_PreFlaggedImmuneStillRunsBeforeDamageHooks_AndDealsZeroWhenNotCleared()
    {
        var scene = new EcsSceneInstance(sceneId: 13204, outbound: new RecordingOutboundSink());
        var attacker = new AoiEntityKey(EntityKind.Player, 1);
        var target = new AoiEntityKey(EntityKind.Monster, 2);
        _ = scene.SpawnEntity(attacker, 0, 0, 0, maxHp: 500, faction: 1);
        var entTarget = scene.SpawnEntity(target, 10, 0, 0, maxHp: 1000, faction: 2);

        var pipeline = new CombatHookPipeline(maxRecursionDepth: 4, entityAccessor: new EcsCombatEntityAccessor(scene));
        var hookCalled = 0;
        var clearImmune = false;

        pipeline.RegisterHook(new DelegateCombatHook((ref BeforeDamageContext before) =>
        {
            hookCalled++;
            if (clearImmune)
            {
                before.IsImmune = false;
            }
        }));

        var res1 = pipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = attacker,
            Target = target,
            RawDamage = 500,
            IsImmune = true,
            NowMs = 1000,
        });
        Assert.Equal(1, hookCalled);
        Assert.True(res1.WasCanceledOrAvoided);
        Assert.Equal(1000, scene.World.Get<VitalComponent>(entTarget).Hp);

        // 真伤/穿透钩子可清除 IsImmune 标志使伤害正常生效
        clearImmune = true;
        var res2 = pipeline.ExecuteDamage(new DamageTransaction
        {
            Attacker = attacker,
            Target = target,
            RawDamage = 500,
            IsImmune = true,
            NowMs = 1050,
        });
        Assert.Equal(2, hookCalled);
        Assert.False(res2.WasCanceledOrAvoided);
        Assert.Equal(500, scene.World.Get<VitalComponent>(entTarget).Hp);
    }

    [Fact]
    public void RingBufferBattleEventSink_ThrottlesOverflowCallback_AndIsolatesCallbackExceptions()
    {
        var calls = 0;
        var sink = new RingBufferBattleEventSink(
            capacity: 16,
            onOverflow: _ =>
            {
                calls++;
                throw new InvalidOperationException("callback boom");
            });

        for (var i = 1; i <= 32; i++)
        {
            sink.Emit(new BattleSettlementEvent
            {
                EventId = i,
                Kind = BattleEventKind.DropGenerated,
                SceneId = 1,
                TimestampMs = 1000 + i,
                Actor = new AoiEntityKey(EntityKind.Player, 1),
                Target = new AoiEntityKey(EntityKind.Monster, i),
                Param1 = 1,
                Param2 = 1,
            });
        }

        Assert.Equal(16L, sink.OverwrittenCount);
        Assert.Equal(5, calls); // 2 的幂次节流（1, 2, 4, 8, 16），避免高负载刷屏
        Assert.Equal(5L, sink.OverflowNotifications);
        Assert.Equal(5L, sink.OverflowCallbackFaults);
    }

    [Fact]
    public void PixiuBinaryGenerator_NewHiddenMembersBothSerialize_AndBasePIXIU010CoversInitAndGetOnlyAutoProp()
    {
        const string source = """
            using Pixiu.Protocol;

            namespace Gen132Test;

            [PixiuBinary]
            public partial class BaseDto
            {
                public int Value { get; set; }
                public int BaseInit { get; init; }
                public int BaseGetOnlyAuto { get; }
                public int ComputedOnly => Value + 1;
            }

            [PixiuBinary]
            public partial class DerivedDto : BaseDto
            {
                public new string Value { get; set; } = string.Empty;
                public int Extra { get; set; }
            }
            """;

        var coreAssembly = typeof(PixiuBinaryAttribute).Assembly;
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Concat([MetadataReference.CreateFromFile(coreAssembly.Location)])
            .Distinct()
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "Gen132TestAsm",
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PixiuBinaryGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputComp, out var genDiags);

        // 1. BaseDto 与 DerivedDto 均应对 BaseInit 与 BaseGetOnlyAuto 报告 PIXIU010，但绝不对计算属性 ComputedOnly 报错
        var pixiu010 = genDiags.Where(d => d.Id == "PIXIU010").ToArray();
        Assert.Contains(pixiu010, d => d.GetMessage().Contains("DerivedDto", StringComparison.Ordinal) && d.GetMessage().Contains("BaseInit", StringComparison.Ordinal));
        Assert.Contains(pixiu010, d => d.GetMessage().Contains("DerivedDto", StringComparison.Ordinal) && d.GetMessage().Contains("BaseGetOnlyAuto", StringComparison.Ordinal));
        Assert.DoesNotContain(pixiu010, d => d.GetMessage().Contains("ComputedOnly", StringComparison.Ordinal));

        // 2. 编译通过并验证 DerivedDto 同时序列化了 BaseDto.Value (int) 与 DerivedDto.Value (string)
        using var pe = new MemoryStream();
        var emit = outputComp.Emit(pe);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));

        var asm = Assembly.Load(pe.ToArray());
        var baseType = asm.GetType("Gen132Test.BaseDto")!;
        var derivedType = asm.GetType("Gen132Test.DerivedDto")!;
        var obj = Activator.CreateInstance(derivedType)!;
        baseType.GetProperty("Value")!.SetValue(obj, 0x11223344);
        derivedType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!.SetValue(obj, "shadowed");
        derivedType.GetProperty("Extra")!.SetValue(obj, 99);

        var bytes = (byte[])derivedType.GetMethod("ToBytes", Type.EmptyTypes)!.Invoke(obj, null)!;
        // 线格式：[BaseDto.Value: 4B][DerivedDto.Value: 2B len + 8B utf8][Extra: 4B] = 18B
        Assert.Equal(18, bytes.Length);
        Assert.Equal(0x11223344, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(0, 4)));
        Assert.Equal((ushort)8, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4, 2)));
        Assert.Equal(99, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(14, 4)));
    }

    [Fact]
    public void H134_DeterministicRandomNextInt_WideRangeStaysInsideBounds()
    {
        var rng = new DeterministicRandom(1337);
        for (var i = 0; i < 64; i++)
        {
            var value = rng.NextInt(-2_000_000_000, 2_000_000_000);
            Assert.InRange(value, -2_000_000_000, 1_999_999_999);
        }
    }

    [Fact]
    public void H134_SpawnEntity_DuplicateKeyRejected()
    {
        var scene = new EcsSceneInstance(
            sceneId: 13402,
            outbound: new FlakyOutboundSink(throwOnFirstCall: false),
            eventSink: new RingBufferBattleEventSink(64));
        var key = new AoiEntityKey(EntityKind.Player, 13402);
        scene.SpawnEntity(key, 0f, 0f, 0f, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-134");

        Assert.Throws<InvalidOperationException>(() =>
            scene.SpawnEntity(key, 10f, 10f, 0f, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-134"));
    }

    private sealed class FlakyOutboundSink(bool throwOnFirstCall) : ISceneOutboundSink
    {
        private int _attempts;
        public int TotalAttempts => Volatile.Read(ref _attempts);

        public ValueTask PushMultiPlayerAsync(string gatewayNodeId, ushort protoId, uint messageId, long sceneId, ReadOnlySpan<long> roleIds, ReadOnlySpan<byte> payload)
        {
            var n = Interlocked.Increment(ref _attempts);
            if (throwOnFirstCall && n == 1)
            {
                throw new IOException("Simulated outbound sink failure");
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingOutboundSink : ISceneOutboundSink
    {
        public List<(ushort ProtoId, long[] RoleIds)> Frames { get; } = [];

        public ValueTask PushMultiPlayerAsync(string gatewayNodeId, ushort protoId, uint messageId, long sceneId, ReadOnlySpan<long> roleIds, ReadOnlySpan<byte> payload)
        {
            Frames.Add((protoId, roleIds.ToArray()));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AlwaysThrowingSystem(string name) : ISceneSystem
    {
        public string Name { get; } = name;
        public int AttemptCount { get; private set; }
        public void OnTick(SceneTickContext ctx)
        {
            AttemptCount++;
            throw new InvalidOperationException("Simulated deterministic system fault");
        }
    }

    private sealed class CountingSystem(string name) : ISceneSystem
    {
        public string Name { get; } = name;
        public int TickCount { get; private set; }
        public void OnTick(SceneTickContext ctx) => TickCount++;
    }

    private delegate void BeforeDamageRefAction(ref BeforeDamageContext ctx);

    private sealed class DelegateCombatHook(BeforeDamageRefAction onBefore) : ICombatHook
    {
        public int Priority => 0;
        public void OnBeforeDamage(CombatHookPipeline pipeline, ref BeforeDamageContext ctx) => onBefore(ref ctx);
    }
}
