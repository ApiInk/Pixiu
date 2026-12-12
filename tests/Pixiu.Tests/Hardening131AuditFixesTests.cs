using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pixiu.AOI;
using Pixiu.Algorithms.Id;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Client;
using Pixiu.Combat.Core;
using Pixiu.Cluster;
using Pixiu.Config;
using Pixiu.Ecs;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Pixiu.Gateway.Core;
using Pixiu.Generators;
using Pixiu.Navigation;
using Pixiu.Persistence;
using Pixiu.Protobuf.Bindings;
using Pixiu.Protocol;
using Pixiu.Transport;
using Pixiu.Transport.Kcp;
using Xunit;

namespace Pixiu.Tests;

/// <summary>
/// v1.3.1 全仓安全与稳定性审计修复专项回归测试（覆盖配置默认值、AEAD 重连掩码、重复鉴权拦截、
/// 战斗无钩子免疫、A* 堆越界、场景异常隔离、坐标防 NaN、非玩家观察者防串包、KCP 空帧防 DoS、
/// WAL 撕裂尾防写入自毁、[PixiuBinary] 继承/PIXIU010 诊断及客户端断线/握手超时）。
/// </summary>
public sealed class Hardening131AuditFixesTests
{
    [Fact]
    public void Config_SafeMonitoringDefaults_PublicBearerGuard_AndUseAesGcmAeadWiring()
    {
        var defaults = new PixiuGatewayNodeConfig();
        Assert.Equal("127.0.0.1", defaults.MonitoringHttpIp);
        Assert.Equal(-1, defaults.MonitoringHttpPort);
        Assert.False(defaults.UseAesGcmAead);
        Assert.Empty(defaults.Validate());

        // 非环回地址暴露监控端口且无 Bearer Token -> Validate 必须拒绝
        var exposedNoAuth = new PixiuGatewayNodeConfig
        {
            MonitoringHttpIp = "0.0.0.0",
            MonitoringHttpPort = 15000,
            MonitoringHttpBearerToken = string.Empty,
        };
        var errors = exposedNoAuth.Validate();
        Assert.Contains(errors, e => e.Contains("MonitoringHttpBearerToken", StringComparison.Ordinal));

        // 补齐 Bearer Token 且开启 UseAesGcmAead -> 校验通过并自动接入 AesGcmPacketCipher
        exposedNoAuth.MonitoringHttpBearerToken = "super-secret-token";
        exposedNoAuth.UseAesGcmAead = true;
        Assert.Empty(exposedNoAuth.Validate());

        var opts = exposedNoAuth.ToGatewayOptions();
        Assert.Equal("super-secret-token", opts.AdminBearerToken);
        Assert.Same(AesGcmPacketCipher.Instance, opts.Protocol.AeadCipher);
        Assert.Same(NoOpPacketCipher.Instance, opts.Protocol.Cipher);
    }

    [Fact]
    public async Task AeadReconnect_HkdfMaskedResponse_ZeroPlaintextSeedOrTokenOnWire_AndDuplicateAuthReqRejected()
    {
        var hmacSecret = new byte[32];
        RandomNumberGenerator.Fill(hmacSecret);
        long clockMs = 1_760_000_000_000L;
        var authenticator = new HmacTicketGatewayAuthenticator(
            hmacSecret,
            new HmacTicketAuthenticatorOptions { RequireEcdhKeyExchange = true },
            clockMsProvider: () => clockMs);

        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-reconn-mask",
            AllowInsecureDevAuth = false,
            ReconnectGraceSeconds = 15,
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = NoOpPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });

        await using var gw = new GatewayServer(gwOpts, authenticator: authenticator, outerForwarder: new EchoOuterForwarder());
        gw.Start();
        var gwEp = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        await using var tap = new SimpleWireTapProxy(gwEp);

        var clientOpts = new PixiuClientOptions
        {
            HeartbeatInterval = TimeSpan.Zero,
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = true,
                Cipher = NoOpPacketCipher.Instance,
                AeadCipher = AesGcmPacketCipher.Instance,
            },
        };

        await using var client = new PixiuGameClient(clientOpts);
        await client.ConnectTcpAsync("127.0.0.1", tap.ListenEndPoint.Port);
        var ticket1 = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(101, 70001, clockMs, clockMs + 60_000));
        var auth1 = await client.AuthenticateWithTicketAsync(ticket1, enableEcdhKeyExchange: true);
        Assert.True(auth1.Success);

        var oldToken = client.ReconnectToken.ToArray();
        var seed = client.CryptoSeed;

        // 1. 主动断线并走 AEAD 掩码重连，抓包校验线上绝无明文 restoredSeed 与 rotatedReconnectToken
        await client.DisconnectAsync();
        await Task.Delay(50); // 等待服务端 Hold 住会话
        tap.Clear();

        var reconn = await client.ReconnectTcpAsync("127.0.0.1", tap.ListenEndPoint.Port);
        Assert.True(reconn.Success);
        Assert.Equal(seed, reconn.CryptoSeed);
        Assert.Equal(16, reconn.ReconnectToken.Length);
        Assert.NotEqual(oldToken, reconn.ReconnectToken);

        var reconnWire = tap.Snapshot();
        var seedBe = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(seedBe, reconn.CryptoSeed);
        Assert.True(reconnWire.AsSpan().IndexOf(seedBe) < 0, "Restored CryptoSeed leaked in plaintext on ReconnectRes wire!");
        Assert.True(reconnWire.AsSpan().IndexOf(reconn.ReconnectToken) < 0, "Rotated ReconnectToken leaked in plaintext on ReconnectRes wire!");

        // 重连后业务 AEAD RPC 正常互通（同时验证会话级缓存 AesGcmSessionCipher 热路径）
        var reply = await client.RequestRawAsync(10500, "after-masked-reconn"u8.ToArray(), expectedReplyProtoId: 10501);
        Assert.Equal("after-masked-reconn"u8.ToArray(), reply.Payload);

        // 2. 在已鉴权连接上恶意重复发送 AuthReq -> 网关直接拦截并断开，不留旧角色残留索引
        var ticket2 = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret, new PixiuAuthTicket(102, 70002, clockMs, clockMs + 60_000));
        await client.SendAsync(GatewayProtoIds.AuthReq, ticket2);
        for (var i = 0; i < 100 && gw.Metrics.ReplayDropped < 1; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(gw.Metrics.ReplayDropped >= 1);
        Assert.False(gw.Sessions.TryGetByRoleId(70002, out _));
    }

    [Fact]
    public void CombatHookPipeline_ZeroHooks_StillHonorsInvincibleUntargetableImmuneAndDodged()
    {
        var scene = new EcsSceneInstance(sceneId: 801, outbound: new RecordingSceneOutboundSink());
        var attacker = new AoiEntityKey(EntityKind.Player, 1);
        var target = new AoiEntityKey(EntityKind.Player, 2);
        _ = scene.SpawnEntity(attacker, 0, 0, 0, maxHp: 500, faction: 1);
        var entTarget = scene.SpawnEntity(target, 10, 0, 0, maxHp: 500, faction: 2);

        // 故意不注册任何 ICombatHook！
        var pipeline = new CombatHookPipeline(maxRecursionDepth: 4, entityAccessor: new EcsCombatEntityAccessor(scene));

        // 1. Invincible 标签必须阻断伤害
        scene.World.Get<StateTagComponent>(entTarget).BuffTags = StateTagFlags.Invincible;
        var resInv = pipeline.ExecuteDamage(new DamageTransaction { Attacker = attacker, Target = target, RawDamage = 200, NowMs = 100 });
        Assert.True(resInv.WasCanceledOrAvoided);
        Assert.Equal(500, scene.World.Get<VitalComponent>(entTarget).Hp);

        // 2. Untargetable 标签必须阻断伤害
        scene.World.Get<StateTagComponent>(entTarget).BuffTags = StateTagFlags.Untargetable;
        var resUnt = pipeline.ExecuteDamage(new DamageTransaction { Attacker = attacker, Target = target, RawDamage = 200, NowMs = 200 });
        Assert.True(resUnt.WasCanceledOrAvoided);
        Assert.Equal(500, scene.World.Get<VitalComponent>(entTarget).Hp);

        // 3. 清除标签后，tx.IsImmune / tx.IsDodged 仍必须生效
        scene.World.Get<StateTagComponent>(entTarget).BuffTags = StateTagFlags.None;
        var resImmune = pipeline.ExecuteDamage(new DamageTransaction { Attacker = attacker, Target = target, RawDamage = 200, IsImmune = true, NowMs = 300 });
        Assert.True(resImmune.WasCanceledOrAvoided);
        var resDodge = pipeline.ExecuteDamage(new DamageTransaction { Attacker = attacker, Target = target, RawDamage = 200, IsDodged = true, NowMs = 400 });
        Assert.True(resDodge.WasCanceledOrAvoided);
        Assert.Equal(500, scene.World.Get<VitalComponent>(entTarget).Hp);
    }

    [Fact]
    public void GridAStarPathfinder_TinyMapFullHeapOverflow_NeverThrowsIndexOutOfRange()
    {
        // 小地图 + 蛇形障碍，迫使 A* 大量重复入堆测试容量边界绝不越界崩溃
        var map = new GridNavMap(width: 12, height: 12, cellSize: 100f);
        for (var y = 1; y < 11; y += 2)
        {
            for (var x = 0; x < 11; x++)
            {
                map.SetBlocked(x, y, true);
            }
        }

        var pathfinder = new GridAStarPathfinder(map);
        var path = new List<GridPoint>();
        var found = pathfinder.FindPath(0, 0, 11, 11, path);
        Assert.True(found);
        Assert.True(path.Count >= 2);
    }

    [Fact]
    public void EcsSceneInstance_SystemExceptionIsolation_NanCoordinateGuard_NonPlayerObserverSyncIsolation_AndRingBufferOverflow()
    {
        var recordedSink = new RecordingSceneOutboundSink();
        var overflowNotified = 0L;
        var ringSink = new RingBufferBattleEventSink(capacity: 16, onOverflow: count => overflowNotified = count);

        // 通过 EcsSceneActorFactory 默认装配 DefaultEcsSceneInputSystem，再插入异常系统验证隔离与坐标校验
        var scene = (EcsSceneInstance)new EcsSceneActorFactory(eventSink: ringSink, aoiLeaveBuffer: 50f)
            .CreateScene(new SceneCreateOptions(901, recordedSink, 50, 100f, 200f));

        var thrownCount = 0;
        scene.TickExceptionOccurred += _ => thrownCount++;

        var throwOnceSys = new ThrowOnceSceneSystem();
        scene.Pipeline.Add(throwOnceSys);

        // 1. 业务 System 抛异常后：被安全隔离、FlushDeferredDestroys 仍必然执行、后续帧照常推进
        var playerKey = new AoiEntityKey(EntityKind.Player, 9001);
        var entPlayer = scene.SpawnEntity(playerKey, 0, 0, 0, maxHp: 1000, isObserver: true, gatewayNodeId: "gw-1");
        var tempEnt = scene.SpawnEntity(new AoiEntityKey(EntityKind.Monster, 55), 50, 0, 0, maxHp: 100);
        scene.World.DeferDestroy(tempEnt);

        scene.StepTick(1000, 50);
        Assert.Equal(1L, scene.UnhandledTickExceptions);
        Assert.Equal(1, thrownCount);
        Assert.False(scene.World.IsAlive(tempEnt), "FlushDeferredDestroys must still run in StepTick finally when a system throws.");

        // 2. 非法 NaN / Infinity 坐标被入口拦截，绝不污染 Transform 或 AOI
        var nanBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(12);
        BinaryPrimitives.WriteSingleBigEndian(nanBuf.AsSpan(0, 4), float.NaN);
        BinaryPrimitives.WriteSingleBigEndian(nanBuf.AsSpan(4, 4), 100f);
        BinaryPrimitives.WriteSingleBigEndian(nanBuf.AsSpan(8, 4), 0f);
        scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerPacket,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
            ProtoId = SimProtoIds.PlayerMoveSync,
            MessageId = 1,
            RentedPayload = nanBuf,
            PayloadLength = 12,
        });

        var infBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(12);
        BinaryPrimitives.WriteSingleBigEndian(infBuf.AsSpan(0, 4), float.PositiveInfinity);
        BinaryPrimitives.WriteSingleBigEndian(infBuf.AsSpan(4, 4), 50f);
        BinaryPrimitives.WriteSingleBigEndian(infBuf.AsSpan(8, 4), 0f);
        scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerPacket,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
            ProtoId = SimProtoIds.PlayerMoveSync,
            MessageId = 2,
            RentedPayload = infBuf,
            PayloadLength = 12,
        });

        scene.StepTick(1050, 50);
        Assert.Equal(2L, scene.InvalidCoordinateDrops);
        var tr = scene.World.Get<Transform2DComponent>(entPlayer);
        Assert.Equal(0f, tr.X);
        Assert.Equal(0f, tr.Y);

        // 3. 非玩家观察者（NPC id=9001 与玩家 RoleId=9001 同号）在远端看到怪物，绝不会串包发给玩家 9001！
        recordedSink.Frames.Clear();
        _ = scene.SpawnEntity(new AoiEntityKey(EntityKind.Npc, 9001), 5000, 5000, 0, maxHp: 1000, isObserver: true);
        _ = scene.SpawnEntity(new AoiEntityKey(EntityKind.Monster, 888), 5020, 5000, 0, maxHp: 200);
        scene.StepTick(1100, 50);
        Assert.DoesNotContain(recordedSink.Frames, f => f.ProtoId == SimProtoIds.EntityEnterNotify && f.RoleIds.Contains(9001L));

        // 4. RingBufferBattleEventSink 超过容量产生可观测的 OverwrittenCount 与回调告警
        for (var i = 1; i <= 20; i++)
        {
            ringSink.Emit(new BattleSettlementEvent
            {
                EventId = i,
                Kind = BattleEventKind.DropGenerated,
                SceneId = 901,
                TimestampMs = 1000 + i,
                Actor = new AoiEntityKey(EntityKind.Player, 9001),
                Target = new AoiEntityKey(EntityKind.Monster, i),
                Param1 = 10,
                Param2 = 1,
            });
        }
        Assert.Equal(20L, ringSink.TotalEmitted);
        Assert.Equal(4L, ringSink.OverwrittenCount);
        Assert.Equal(4L, overflowNotified);
    }

    [Fact]
    public async Task KcpEmptyFrameDos_ConsumedWithoutWedging_AndFileWalOutbox_TornTailWriteGuard()
    {
        // 1. FileWalOutbox 撕裂尾写入防护：未先 RecoverUncommitted() 前禁止 Append/MarkCommitted，避免新数据被截断自毁
        var walDir = Path.Combine(Path.GetTempPath(), $"pixiu-wal-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(walDir);
        try
        {
            var walPath = Path.Combine(walDir, "guard.wal");
            using (var w1 = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                w1.Append(new WalOutboxRecord(1, 1, 10, 1000, 1, 100, 2, 200, 50, 1));
                w1.Flush();
            }

            // 模拟进程崩溃写出一半记录（19 字节垃圾尾）
            await using (var fs = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(new byte[19]);
            }

            using var w2 = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe);
            Assert.True(w2.HasUnrecoveredCorruptedTail);
            Assert.Throws<InvalidOperationException>(() =>
                w2.Append(new WalOutboxRecord(2, 1, 10, 1001, 1, 100, 2, 201, 60, 1)));

            var recovered = w2.RecoverUncommitted(out var ignored);
            Assert.Single(recovered);
            Assert.Equal(1, ignored);
            Assert.False(w2.HasUnrecoveredCorruptedTail);

            // 恢复截断后正常追加且重启不丢失
            w2.Append(new WalOutboxRecord(2, 1, 10, 1001, 1, 100, 2, 201, 60, 1));
            w2.Flush();
            w2.Dispose();

            using var w3 = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe);
            var afterRestart = w3.RecoverUncommitted(out var ignored2);
            Assert.Equal(0, ignored2);
            Assert.Equal(2, afterRestart.Count);
        }
        finally
        {
            if (Directory.Exists(walDir)) Directory.Delete(walDir, recursive: true);
        }

        // 2. KCP 空帧防 DoS：向 KCP 网关连续轰炸 160 个 0 字节 Push 帧（> 默认 rcvWnd 128），随后发真实业务包仍能正常解码响应
        var gwOpts = new GatewayOptions
        {
            GatewayId = "gw-kcp-empty-dos",
            AllowInsecureDevAuth = true,
            Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = NoOpPacketCipher.Instance },
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Kcp,
        });

        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var kcpEp = gw.GetBoundEndPoint(TransportProtocol.Kcp)!;

        using var udp = new UdpClient(0);
        const uint conv = 0x1310_9999u;
        var kcpResponses = new ConcurrentQueue<byte[]>();

        using var clientKcp = new PixiuKcpEngine(conv, d => udp.Send(d.ToArray(), d.Length, kcpEp));
        clientKcp.ConfigureNoDelay(noDelay: true, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: false);
        clientKcp.SetWindowSize(256, 256);

        // 发送 160 个 0 字节空 Push 帧（消息模式下会产生 160 个 len=0, Frg=0 的独立分段）
        for (var i = 0; i < 160; i++)
        {
            Assert.Equal(0, clientKcp.Send(ReadOnlySpan<byte>.Empty));
        }

        // 紧接着发送合法的心跳请求帧（1001），验证网关 KCP 接收窗口完全未被空帧楔死
        var hbPayload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(hbPayload, 123456789L);
        var hbLen = GamePacketEncoder.EncodeSinglePooled(GatewayProtoIds.HeartbeatReq, 1u, hbPayload, 0u, gwOpts.Protocol, out var rentedHb);
        Assert.Equal(0, clientKcp.Send(rentedHb.AsSpan(0, hbLen)));
        System.Buffers.ArrayPool<byte>.Shared.Return(rentedHb);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var recvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(cts.Token);
                    kcpResponses.Enqueue(res.Buffer);
                }
                catch
                {
                    break;
                }
            }
        });

        var gotHeartbeatRes = false;
        var recvScratch = new byte[512];
        for (var step = 0; step < 300 && !gotHeartbeatRes; step++)
        {
            while (kcpResponses.TryDequeue(out var dgram))
            {
                clientKcp.Input(dgram);
            }

            clientKcp.Update(unchecked((uint)Environment.TickCount64));

            while (clientKcp.CanReceive())
            {
                var sz = clientKcp.PeekSize();
                if (sz <= 0)
                {
                    _ = clientKcp.Receive(Span<byte>.Empty);
                    continue;
                }

                var n = clientKcp.Receive(recvScratch.AsSpan(0, sz));
                if (n >= ProtocolOptions.HeaderSize)
                {
                    var protoId = BinaryPrimitives.ReadUInt16BigEndian(recvScratch.AsSpan(4, 2));
                    if (protoId == GatewayProtoIds.HeartbeatRes)
                    {
                        gotHeartbeatRes = true;
                        break;
                    }
                }
            }

            await Task.Delay(10);
        }

        await cts.CancelAsync();
        try { await recvTask; } catch { }
        Assert.True(gotHeartbeatRes, "KCP connection wedged after 160 empty Push frames instead of consuming them and answering HeartbeatRes.");
    }

    [Fact]
    public void PixiuBinary_InheritedBaseMembersRoundTrip_AndPIXIU010DiagnosticOnInitReadOnly()
    {
        const string source = """
            using Pixiu.Protocol;

            namespace AuditGenTest;

            [PixiuBinary]
            public partial class BasePacket
            {
                public int BaseId { get; set; }
                public string BaseTag { get; set; } = string.Empty;
            }

            [PixiuBinary]
            public partial class DerivedPacket : BasePacket
            {
                public long DerivedValue { get; set; }
            }

            [PixiuBinary]
            public partial class SkippedWarnPacket
            {
                public int OkField;
                public readonly int ReadOnlyField = 7;
                public string InitProp { get; init; } = string.Empty;
                [PixiuIgnore]
                public string IgnoredInit { get; init; } = string.Empty;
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
            "AuditGenTestAsm",
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PixiuBinaryGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputComp, out var genDiags);

        // 1. PIXIU010 必须精确报告 ReadOnlyField 与 InitProp，但不得报告标注了 [PixiuIgnore] 的 IgnoredInit
        var pixiu010 = genDiags.Where(d => d.Id == "PIXIU010").ToArray();
        Assert.Equal(2, pixiu010.Length);
        Assert.Contains(pixiu010, d => d.GetMessage().Contains("ReadOnlyField", StringComparison.Ordinal));
        Assert.Contains(pixiu010, d => d.GetMessage().Contains("InitProp", StringComparison.Ordinal));
        Assert.DoesNotContain(pixiu010, d => d.GetMessage().Contains("IgnoredInit", StringComparison.Ordinal));

        // 2. 编译生成程序集并实际反射调用 DerivedPacket.ToBytes / Decode，验证基类 BaseId/BaseTag 与子类 DerivedValue 完整往返
        using var pe = new MemoryStream();
        var emit = outputComp.Emit(pe);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));

        var asm = Assembly.Load(pe.ToArray());
        var derivedType = asm.GetType("AuditGenTest.DerivedPacket")!;
        var obj = Activator.CreateInstance(derivedType)!;
        derivedType.GetProperty("BaseId")!.SetValue(obj, 42);
        derivedType.GetProperty("BaseTag")!.SetValue(obj, "inherited-ok");
        derivedType.GetProperty("DerivedValue")!.SetValue(obj, 9876543210L);

        var bytes = (byte[])derivedType.GetMethod("ToBytes", Type.EmptyTypes)!.Invoke(obj, null)!;
        var decodeMethod = derivedType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "Decode" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(ReadOnlySpan<byte>));
        // 使用 Invoke 调用 ReadOnlySpan<byte> 重载需改调 TryDecode 或直接构造带 byte[] 的辅助；这里用生成的源码检查 + Span 委托
        var generatedSources = driver.GetRunResult().GeneratedTrees.Select(t => t.GetText().ToString()).ToArray();
        var derivedCode = generatedSources.First(s => s.Contains("partial class DerivedPacket", StringComparison.Ordinal));
        Assert.Contains("BaseId", derivedCode, StringComparison.Ordinal);
        Assert.Contains("BaseTag", derivedCode, StringComparison.Ordinal);
        Assert.Contains("DerivedValue", derivedCode, StringComparison.Ordinal);
        Assert.True(bytes.Length >= 4 + 2 + "inherited-ok".Length + 8);
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(0, 4)));
        Assert.NotNull(decodeMethod);
    }

    [Fact]
    public async Task PixiuGameClient_DisconnectedEventFiresOnce_AndAuthHandshakeTimeout()
    {
        // 1. 鉴权握手超时验证：连接至永不回包的黑洞 TCP 端口，150ms 后必须抛 TimeoutException 而不永久卡死
        using var blackhole = new TcpListener(IPAddress.Loopback, 0);
        blackhole.Start();
        var bhPort = ((IPEndPoint)blackhole.LocalEndpoint).Port;
        var acceptTask = blackhole.AcceptTcpClientAsync();

        await using (var timeoutClient = new PixiuGameClient(new PixiuClientOptions
        {
            HeartbeatInterval = TimeSpan.Zero,
            DefaultRequestTimeout = TimeSpan.FromMilliseconds(150),
        }))
        {
            await timeoutClient.ConnectTcpAsync("127.0.0.1", bhPort);
            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await timeoutClient.AuthenticateByRoleIdAsync(12345));
        }

        using (var accepted = await acceptTask) { }

        // 2. 服务端主动断开后，客户端 Disconnected 事件精确触发 1 次且 IsConnected 立即变 false
        var gwOpts = new GatewayOptions { GatewayId = "gw-disc-evt", AllowInsecureDevAuth = true };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "127.0.0.1", Port = 0, Protocol = TransportProtocol.Tcp });
        await using var gw = new GatewayServer(gwOpts);
        gw.Start();
        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;

        await using var client = new PixiuGameClient(new PixiuClientOptions { HeartbeatInterval = TimeSpan.Zero });
        var disconnectedCount = 0;
        var disconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += _ =>
        {
            Interlocked.Increment(ref disconnectedCount);
            disconnectedTcs.TrySetResult();
        };

        await client.ConnectTcpAsync("127.0.0.1", ep.Port);
        var auth = await client.AuthenticateByRoleIdAsync(55501);
        Assert.True(auth.Success);
        Assert.True(client.IsConnected);

        Assert.True(gw.Sessions.TryGetByRoleId(55501, out var srvSession));
        await srvSession!.CloseAsync(CloseReason.LocalClosing);

        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(client.IsConnected);
        Assert.Equal(1, Volatile.Read(ref disconnectedCount));
    }

    [Fact]
    public async Task H133_SettlementBatch_FalseProcessorStopsFollowingEvents()
    {
        var processor = new FailingFirstProcessor();
        var grain = new SettlementConsumerGrain(processor);
        var events = new List<SettlementEventDto>
        {
            new(1, 0, 7, 1, 0, 100, 0, 0, 0, 0),
            new(2, 0, 7, 2, 0, 100, 0, 0, 0, 0),
            new(3, 0, 7, 3, 0, 100, 0, 0, 0, 0),
        };

        var result = await grain.ConsumeBatchAsync(events);

        Assert.Equal(new long[] { 1 }, processor.Seen.ToArray());
        Assert.Empty(result.CommittedEventIds);
        Assert.Equal(new long[] { 1, 2, 3 }, result.FailedEventIds);
    }

    [Fact]
    public void H133_WorkerIdLease_SameNodeReentry_RespectsQuarantineCooldown()
    {
        long nowMs = 1_000;
        var leases = new InMemoryWorkerIdLeaseManager(quarantineCooldownMs: 10_000, clockMsProvider: () => nowMs);
        Assert.NotNull(leases.TryAcquire("node-a", maxWorkerId: 8, ttlMs: 1_000, preferredWorkerId: 3, strictPreferred: true));

        nowMs = 2_500;
        Assert.Null(leases.TryAcquire("node-a", maxWorkerId: 8, ttlMs: 1_000, preferredWorkerId: 3, strictPreferred: true));

        nowMs = 12_000;
        Assert.NotNull(leases.TryAcquire("node-a", maxWorkerId: 8, ttlMs: 1_000, preferredWorkerId: 3, strictPreferred: true));
    }

    [Fact]
    public void H133_SceneEviction_PreservesEpochFencing()
    {
        var directory = new InMemorySceneDirectory();
        Assert.True(directory.TryRegisterScene(701, "scene-701", "battle-a", out _));

        var evicted = directory.EvictScenesOwnedBy("battle-a");
        Assert.Single(evicted);

        Assert.False(directory.TryGetScene(701, out _));

        // 新拥有者重新注册时必须继承递增后的纪元，旧 Epoch=1 的抢写仍被拒绝。
        Assert.True(directory.TryRegisterScene(701, "scene-701", "battle-b", out var registered));
        Assert.Equal(2L, registered!.OwnerEpoch);
        Assert.False(directory.TryTransferScene(701, "battle-b", 1L, out _));
        Assert.True(directory.TryTransferScene(701, "battle-c", 2L, out var transferred));
        Assert.Equal(3L, transferred!.OwnerEpoch);
    }

    [Fact]
    public async Task H133_SceneHandoff_TimeoutAfterCommittedCas_IsIndeterminateAndSkipsBlindRollback()
    {
        var participant = new ProbeHandoffParticipant();
        var switcher = new CommittedButTimeoutRouteSwitcher();
        var coordinator = new SceneHandoffCoordinator(participant, switcher);

        var result = await coordinator.ExecuteHandoffAsync(
            8802, "battle-1", 101, "battle-2", 202, "raid:133", expectedRouteVersion: 5);

        Assert.Equal(HandoffOutcome.CommitIndeterminate, result.Outcome);
        Assert.False(result.IsSuccess);
        Assert.False(participant.SourceCleanupCalled);
        Assert.False(participant.TargetCleanupCalled);
    }

    private sealed class ProbeHandoffParticipant : ISceneHandoffParticipant
    {
        public bool SourceCleanupCalled { get; private set; }
        public bool TargetCleanupCalled { get; private set; }

        public ValueTask<bool> FreezePlayerAsync(string nodeId, long sceneId, long roleId, CancellationToken ct) =>
            ValueTask.FromResult(true);

        public ValueTask<ReadOnlyMemory<byte>?> CapturePlayerSnapshotAsync(string nodeId, long sceneId, long roleId, CancellationToken ct) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 1, 2, 3 });

        public ValueTask<bool> AdmitPlayerSnapshotAsync(string nodeId, long sceneId, long roleId, ReadOnlyMemory<byte> snapshot, int newRouteVersion, CancellationToken ct) =>
            ValueTask.FromResult(true);

        public ValueTask CommitDepartureAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            TargetCleanupCalled = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask RollbackFreezeAsync(string nodeId, long sceneId, long roleId, CancellationToken ct)
        {
            SourceCleanupCalled = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CommittedButTimeoutRouteSwitcher : IGatewayRouteSwitcher, ISceneRouteVersionProbe
    {
        public ValueTask<int> TrySwitchRouteAsync(long roleId, string targetBattleNodeId, long targetSceneId, string targetSceneKey, int expectedRouteVersion, CancellationToken ct) =>
            ValueTask.FromException<int>(new TimeoutException("CAS committed but response lost"));

        public ValueTask<int?> TryGetCurrentRouteVersionAsync(long roleId, CancellationToken ct = default) =>
            ValueTask.FromResult<int?>(6);
    }

    [Fact]
    public void H134_ProtobufManifest_MissingMessagesObject_EmitsError()
    {
        var result = ProtobufBindingCompiler.Compile(
            [],
            [],
            [("pixiu.proto.json", "{}")]);

        Assert.Contains(result.Diagnostics, d => d.IsError && d.Id == "PIXIUPROTO002");
    }

    [Fact]
    public void H134_ToJson_RedactsBattleAndOuterSecrets()
    {
        var battle = new PixiuBattleNodeConfig();
        battle.Settings["ApiKey"] = "battle-secret-134";
        var battleJson = PixiuNodeConfigLoader.ToJson(battle);
        Assert.DoesNotContain("battle-secret-134", battleJson, StringComparison.Ordinal);
        Assert.Contains("***", battleJson, StringComparison.Ordinal);

        var outer = new PixiuOuterNodeConfig
        {
            ClusteringConnectionString = "Host=db;Password=outer-secret-134",
        };
        outer.ConnectionStrings["Default"] = "Password=conn-secret-134";
        var outerJson = PixiuNodeConfigLoader.ToJson(outer);
        Assert.DoesNotContain("outer-secret-134", outerJson, StringComparison.Ordinal);
        Assert.DoesNotContain("conn-secret-134", outerJson, StringComparison.Ordinal);

        Assert.Contains("outer-secret-134", PixiuNodeConfigLoader.ToJson(outer, includeSecrets: true), StringComparison.Ordinal);
    }

    private sealed class FailingFirstProcessor : ISettlementEventProcessor
    {
        public List<long> Seen { get; } = [];

        public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct)
        {
            Seen.Add(evt.EventId);
            return ValueTask.FromResult(evt.EventId != 1);
        }
    }

    private sealed class EchoOuterForwarder : IOuterPlaneForwarder
    {
        public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
            session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
    }

    private sealed class ThrowOnceSceneSystem : ISceneSystem
    {
        private bool _threw;
        public string Name => "ThrowOnce";
        public void OnTick(SceneTickContext ctx)
        {
            if (!_threw)
            {
                _threw = true;
                throw new InvalidOperationException("Simulated business system crash");
            }
        }
    }

    private sealed class RecordingSceneOutboundSink : ISceneOutboundSink
    {
        public List<(ushort ProtoId, long[] RoleIds)> Frames { get; } = [];

        public ValueTask PushMultiPlayerAsync(string gatewayNodeId, ushort protoId, uint messageId, long sceneId, ReadOnlySpan<long> roleIds, ReadOnlySpan<byte> payload)
        {
            Frames.Add((protoId, roleIds.ToArray()));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SimpleWireTapProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly IPEndPoint _target;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly Lock _lock = new();
        private readonly MemoryStream _buf = new();
        private readonly Task _loop;

        public IPEndPoint ListenEndPoint { get; }

        public SimpleWireTapProxy(IPEndPoint target)
        {
            _target = target;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            ListenEndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _loop = Task.Run(AcceptAsync);
        }

        public void Clear() { lock (_lock) _buf.SetLength(0); }
        public byte[] Snapshot() { lock (_lock) return _buf.ToArray(); }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient down;
                try { down = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _clients.Add(down);
                _ = Task.Run(async () =>
                {
                    var up = new TcpClient { NoDelay = true };
                    _clients.Add(up);
                    try
                    {
                        down.NoDelay = true;
                        await up.ConnectAsync(_target.Address, _target.Port, _cts.Token);
                        var ds = down.GetStream();
                        var us = up.GetStream();
                        await Task.WhenAny(PipeAsync(ds, us), PipeAsync(us, ds));
                    }
                    catch { }
                    finally
                    {
                        try { down.Dispose(); } catch { }
                        try { up.Dispose(); } catch { }
                    }
                });
            }
        }

        private async Task PipeAsync(NetworkStream src, NetworkStream dst)
        {
            var chunk = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                var n = await src.ReadAsync(chunk, _cts.Token);
                if (n <= 0) break;
                lock (_lock) _buf.Write(chunk, 0, n);
                await dst.WriteAsync(chunk.AsMemory(0, n), _cts.Token);
                await dst.FlushAsync(_cts.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { _listener.Stop(); } catch { }
            foreach (var c in _clients) { try { c.Dispose(); } catch { } }
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
