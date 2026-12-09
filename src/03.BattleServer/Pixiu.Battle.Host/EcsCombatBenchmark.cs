using System.Diagnostics;
using System.Runtime;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Sample.GenericMmo;

namespace Pixiu.Battle.Host;

/// <summary>
/// 方案 A 高密度实时战斗压测基准：
/// 模拟 500 名玩家 + 1,000 只活跃怪物（外加 500 只远端冻结区怪物）在 20Hz（50ms/帧）下同场混战，
/// 精准测量单帧耗时 Avg/P50/P95/P99/Max、三级同步合并/因果过滤/网关批量聚合压缩比、GC Gen0/1/2 次数以及每帧精确分配字节数。
/// </summary>
internal static class EcsCombatBenchmark
{
    private sealed class CountingOutboundSink : ISceneOutboundSink
    {
        public long Frames;
        public long Recipients;
        public long PayloadBytes;

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload)
        {
            Frames++;
            Recipients += roleIds.Length;
            PayloadBytes += payload.Length + roleIds.Length * 8L + 28L;
            return ValueTask.CompletedTask;
        }
    }

    public static async Task RunAsync(int playerCount, int activeMonsters, int frozenMonsters, int warmupTicks, int measureTicks)
    {
        Console.WriteLine("======================================================================");
        Console.WriteLine($"Pixiu Phase 2 Generic ECS Combat Benchmark (Option A)");
        Console.WriteLine($"Players={playerCount} | ActiveMonsters={activeMonsters} | FrozenMonsters={frozenMonsters} | ServerGC={GCSettings.IsServerGC}");
        Console.WriteLine($"WarmupTicks={warmupTicks} | MeasureTicks={measureTicks} (20Hz = 50.00ms/tick budget)");
        Console.WriteLine("======================================================================");

        var sink = new CountingOutboundSink();
        var eventSink = new RingBufferBattleEventSink(8192);
        var rng = new DeterministicRandom(20261206);

        var handle = GenericMmoSceneBuilder.Create(
            sceneId: 200001,
            outbound: sink,
            tickIntervalMs: 50,
            aoiCellSize: 1500f,
            aoiEnterRadius: 4500f,
            aoiLeaveBuffer: 800f,
            eventSink: eventSink,
            random: rng);

        await using var _ = handle.Scene;
        var scene = handle.Scene;

        // 1. 创建 10 个活跃刷怪区（例如每区 100 只怪物，共 1,000 只活跃战斗怪物）
        const int activeZoneCount = 10;
        var monstersPerActiveZone = Math.Max(1, activeMonsters / activeZoneCount);
        var zoneCenters = new (float X, float Y)[activeZoneCount];
        long nextMonsterId = 1_000_000;

        for (var z = 0; z < activeZoneCount; z++)
        {
            var col = z % 5;
            var row = z / 5;
            var cx = 5000f + col * 8000f;
            var cy = 5000f + row * 8000f;
            zoneCenters[z] = (cx, cy);

            GenericMmoSceneBuilder.AddSpawnAreaWithMonsters(
                handle,
                areaId: z + 1,
                centerX: cx,
                centerY: cy,
                monsterCount: monstersPerActiveZone,
                ref nextMonsterId,
                spawnRadius: 1400f,
                activationRadius: 5500f,
                monsterHp: 900,
                monsterAtk: 42,
                monsterDef: 12,
                respawnDelayMs: 4000,
                startActive: true);
        }

        // 2. 创建 5 个远端冻结刷怪区（附近 0 玩家，用于验证无玩家冻结优化效果）
        const int frozenZoneCount = 5;
        var monstersPerFrozenZone = frozenMonsters / frozenZoneCount;
        if (monstersPerFrozenZone > 0)
        {
            for (var z = 0; z < frozenZoneCount; z++)
            {
                var cx = 100_000f + z * 10_000f;
                var cy = 100_000f;
                GenericMmoSceneBuilder.AddSpawnAreaWithMonsters(
                    handle,
                    areaId: 100 + z,
                    centerX: cx,
                    centerY: cy,
                    monsterCount: monstersPerFrozenZone,
                    ref nextMonsterId,
                    spawnRadius: 1400f,
                    activationRadius: 5500f,
                    monsterHp: 900,
                    monsterAtk: 42,
                    monsterDef: 12,
                    respawnDelayMs: 4000,
                    startActive: false);
            }
        }

        // 3. 将指定数量的玩家均匀生成到 10 个活跃交战刷怪区中
        var playerEntities = new Pixiu.Ecs.Entity[playerCount];
        var playerZones = new int[playerCount];
        var playerTargets = new AoiEntityKey[playerCount];

        for (var p = 0; p < playerCount; p++)
        {
            var zoneIdx = p % activeZoneCount;
            playerZones[p] = zoneIdx;
            var (zcx, zcy) = zoneCenters[zoneIdx];
            var angle = rng.NextSingle() * MathF.Tau;
            var dist = rng.NextSingle() * 1200f;
            var px = zcx + MathF.Cos(angle) * dist;
            var py = zcy + MathF.Sin(angle) * dist;

            var roleId = 10_001L + p;
            var gwId = (p & 1) == 0 ? "gw-1" : "gw-2";
            var entity = scene.SpawnEntity(
                new AoiEntityKey(EntityKind.Player, roleId),
                px,
                py,
                angle,
                maxHp: 5000,
                maxMp: 1000,
                moveSpeed: 380f,
                faction: 1,
                isObserver: true,
                gatewayNodeId: gwId);

            var profile = scene.World.Get<CombatProfileComponent>(entity);
            profile.Attrs.SetBase(GenericAttrIds.Attack, 130);
            profile.Attrs.SetBase(GenericAttrIds.Defense, 30);
            profile.Attrs.SetBase(GenericAttrIds.CritRateBp, 2000);
            profile.Attrs.SetBase(GenericAttrIds.CritDamageBp, 15000);
            profile.Attrs.SetBase(GenericAttrIds.DodgeRateBp, 600);

            playerEntities[p] = entity;

            // 为玩家从同区域内挑选一只初始怪物目标
            var zoneMonsters = handle.SpawnAreas[zoneIdx].Monsters;
            var targetMob = zoneMonsters[p % zoneMonsters.Count];
            playerTargets[p] = scene.World.Get<EntityIdentityComponent>(targetMob).Key;
        }

        // 首帧排空全员出生所产生的 AOI 进入视野通知
        long simNowMs = 0;
        scene.StepTick(simNowMs, 50);

        // 4. 预热逻辑帧（消除 JIT 编译与首次扩容噪声）
        for (var t = 0; t < warmupTicks; t++)
        {
            simNowMs += 50;
            DrivePlayerActions(scene, handle, playerEntities, playerZones, playerTargets, zoneCenters, t, simNowMs, rng);
            scene.StepTick(simNowMs, 50);
        }

        // 在正式采样窗口前强制执行 Full GC 以建立干净的内存基准线
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();

        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        var framesBefore = sink.Frames;
        var recipientsBefore = sink.Recipients;
        var payloadBytesBefore = sink.PayloadBytes;
        var attacksBefore = handle.CombatSystem.TotalAttacksResolved;
        var syncBefore = scene.Sync.GetMetrics();
        var eventsBefore = eventSink.TotalEmitted;

        var tickTimesMs = new double[measureTicks];
        var wallSw = Stopwatch.StartNew();

        // 5. 正式计时的战斗仿真压测采样窗口
        for (var t = 0; t < measureTicks; t++)
        {
            simNowMs += 50;
            DrivePlayerActions(scene, handle, playerEntities, playerZones, playerTargets, zoneCenters, warmupTicks + t, simNowMs, rng);
            tickTimesMs[t] = scene.StepTick(simNowMs, 50);
        }

        wallSw.Stop();

        var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        var gc0Delta = GC.CollectionCount(0) - gc0Before;
        var gc1Delta = GC.CollectionCount(1) - gc1Before;
        var gc2Delta = GC.CollectionCount(2) - gc2Before;
        var allocPerTick = (allocAfter - allocBefore) / (double)measureTicks;

        Array.Sort(tickTimesMs);
        var sumMs = 0.0;
        for (var i = 0; i < tickTimesMs.Length; i++) sumMs += tickTimesMs[i];
        var avgMs = sumMs / measureTicks;
        var p50Ms = tickTimesMs[(int)((measureTicks - 1) * 0.50)];
        var p95Ms = tickTimesMs[(int)((measureTicks - 1) * 0.95)];
        var p99Ms = tickTimesMs[(int)((measureTicks - 1) * 0.99)];
        var maxMs = tickTimesMs[^1];

        var simSec = measureTicks * 0.05; // 按 20Hz 换算的逻辑仿真秒数
        var framesDelta = sink.Frames - framesBefore;
        var recipientsDelta = sink.Recipients - recipientsBefore;
        var payloadBytesDelta = sink.PayloadBytes - payloadBytesBefore;
        var attacksDelta = handle.CombatSystem.TotalAttacksResolved - attacksBefore;
        var eventsDelta = eventSink.TotalEmitted - eventsBefore;
        var syncAfter = scene.Sync.GetMetrics();

        var stateEmitted = syncAfter.StateFramesEmitted - syncBefore.StateFramesEmitted;
        var snapEnq = syncAfter.SnapshotFramesEnqueued - syncBefore.SnapshotFramesEnqueued;
        var snapMerged = syncAfter.SnapshotFramesMergedOverwrites - syncBefore.SnapshotFramesMergedOverwrites;
        var snapStaleSkipped = syncAfter.SnapshotFramesStaleCausalitySkipped - syncBefore.SnapshotFramesStaleCausalitySkipped;
        var snapEmitted = syncAfter.SnapshotFramesEmitted - syncBefore.SnapshotFramesEmitted;
        var trEmitted = syncAfter.TransientFramesEmitted - syncBefore.TransientFramesEmitted;
        var trDropped = syncAfter.TransientFramesDropped - syncBefore.TransientFramesDropped;
        var resyncs = syncAfter.ResyncsTriggered - syncBefore.ResyncsTriggered;

        var batchCompression = framesDelta > 0 ? recipientsDelta / (double)framesDelta : 0;
        var gcInfo = GC.GetGCMemoryInfo();
        var proc = Process.GetCurrentProcess();

        Console.WriteLine();
        Console.WriteLine("--- [1] Tick Execution Latency (Budget = 50.00 ms @ 20Hz) ---");
        Console.WriteLine($"  Total Entities    : {scene.World.AliveCount} (Players={playerCount}, ActiveMobs={activeMonsters}, FrozenMobs={frozenMonsters})");
        Console.WriteLine($"  Spawn Areas       : Active={handle.SpawnSystem.ActiveAreaCount} | Frozen={handle.SpawnSystem.FrozenAreaCount} | LastTickAI={handle.MonsterAiSystem.LastActiveAiEvaluated}");
        Console.WriteLine($"  Tick Avg / P50    : {avgMs:F3} ms / {p50Ms:F3} ms  (Headroom: {(1.0 - avgMs / 50.0) * 100.0:F1}%)");
        Console.WriteLine($"  Tick P95 / P99    : {p95Ms:F3} ms / {p99Ms:F3} ms");
        Console.WriteLine($"  Tick Max          : {maxMs:F3} ms  (Total Wall={wallSw.Elapsed.TotalMilliseconds:F1}ms for {measureTicks} ticks)");

        Console.WriteLine();
        Console.WriteLine("--- [2] Combat & 3-Tier Sync Throughput (at 20Hz Simulated Rate) ---");
        Console.WriteLine($"  Attacks Resolved  : {attacksDelta:N0} ({attacksDelta / simSec:N0}/s) | Kill/Death Outbox Events: {eventsDelta:N0}");
        Console.WriteLine($"  Tier-1 State      : Emitted={stateEmitted:N0} | Resyncs={resyncs:N0}");
        Console.WriteLine($"  Tier-2 Snapshot   : Enqueued={snapEnq:N0} | MergedOverwrites={snapMerged:N0} | StaleCausalitySkipped={snapStaleSkipped:N0} | Emitted={snapEmitted:N0}");
        Console.WriteLine($"  Tier-3 Transient  : Emitted={trEmitted:N0} | CongestionDropped={trDropped:N0}");
        Console.WriteLine($"  Gateway Batching  : MultiPushFrames={framesDelta:N0} ({framesDelta / simSec:N0}/s) -> FanoutRecipients={recipientsDelta:N0} ({recipientsDelta / simSec:N0}/s)");
        Console.WriteLine($"  Batch Compression : {batchCompression:F1}x recipients/frame | Wire Outbound={payloadBytesDelta / simSec / 1048576.0:F2} MB/s");

        Console.WriteLine();
        Console.WriteLine("--- [3] GC & Memory Allocation ---");
        Console.WriteLine($"  GC Collections    : Gen0={gc0Delta} | Gen1={gc1Delta} | Gen2={gc2Delta} | Pause={gcInfo.PauseTimePercentage:F3}%");
        Console.WriteLine($"  Allocated / Tick  : {allocPerTick:N0} bytes/tick ({allocPerTick / 1024.0:F2} KB/tick)");
        Console.WriteLine($"  Managed Heap / RSS: {GC.GetTotalMemory(false) / 1048576.0:F2} MB / {proc.WorkingSet64 / 1048576.0:F2} MB");
        Console.WriteLine("======================================================================");
    }

    private static void DrivePlayerActions(
        EcsSceneInstance scene,
        GenericMmoSceneHandle handle,
        Pixiu.Ecs.Entity[] players,
        int[] playerZones,
        AoiEntityKey[] playerTargets,
        (float X, float Y)[] zoneCenters,
        int tickIndex,
        long nowMs,
        DeterministicRandom rng)
    {
        var world = scene.World;
        var trPool = world.GetPool<Transform2DComponent>();
        var tagPool = world.GetPool<StateTagComponent>();
        var vitalPool = world.GetPool<VitalComponent>();
        var idPool = world.GetPool<EntityIdentityComponent>();

        for (var p = 0; p < players.Length; p++)
        {
            var pe = players[p];
            ref var pTags = ref tagPool.Get(pe);

            // 阵亡玩家立即自动满血复活，使整个压测窗口内交战密度始终维持在 100%
            if (pTags.IsDead)
            {
                pTags.BaseTags &= ~StateTagFlags.Dead;
                ref var pv = ref vitalPool.Get(pe);
                pv.Hp = pv.MaxHp;
            }

            ref var ptr = ref trPool.Get(pe);
            var zoneIdx = playerZones[p];

            // 若当前锁定的怪物已阵亡，则从同区域内重新搜寻一只存活怪物
            var targetEntity = scene.ResolveEntity(playerTargets[p]);
            if (targetEntity.IsNull || tagPool.Get(targetEntity).IsDead)
            {
                var mobs = handle.SpawnAreas[zoneIdx].Monsters;
                var startIdx = (p + tickIndex) % mobs.Count;
                for (var k = 0; k < mobs.Count; k++)
                {
                    var cand = mobs[(startIdx + k) % mobs.Count];
                    if (!tagPool.Get(cand).IsDead)
                    {
                        targetEntity = cand;
                        playerTargets[p] = idPool.Get(cand).Key;
                        break;
                    }
                }
            }

            // 每帧 50% 的玩家向目标或区域中心环绕移动（折合单玩家 10Hz 移动频率）
            if (((p + tickIndex) & 1) == 0)
            {
                float tx, ty;
                if (!targetEntity.IsNull && !tagPool.Get(targetEntity).IsDead)
                {
                    ref var mtr = ref trPool.Get(targetEntity);
                    tx = mtr.X + (rng.NextSingle() - 0.5f) * 200f;
                    ty = mtr.Y + (rng.NextSingle() - 0.5f) * 200f;
                }
                else
                {
                    var (cx, cy) = zoneCenters[zoneIdx];
                    var ang = (tickIndex * 0.1f + p) % MathF.Tau;
                    tx = cx + MathF.Cos(ang) * 800f;
                    ty = cy + MathF.Sin(ang) * 800f;
                }

                world.Set(pe, new MoveIntentComponent
                {
                    TargetX = tx,
                    TargetY = ty,
                    Heading = MathF.Atan2(ty - ptr.Y, tx - ptr.X),
                    IsStop = (tickIndex & 7) == 7,
                    HasIntent = true,
                });
            }

            // 每帧 25% 的玩家尝试释放普攻或毒系 DoT 技能（折合 5Hz 施法尝试，受 CooldownTable 冷却控制）
            if (((p + tickIndex) & 3) == 0 && !targetEntity.IsNull && !tagPool.Get(targetEntity).IsDead)
            {
                var useDotSkill = ((p + tickIndex) & 15) == 0;
                world.Set(pe, new AttackIntentComponent
                {
                    TargetKey = playerTargets[p],
                    SkillId = useDotSkill ? 2 : 1,
                    BasePower = useDotSkill ? 35 : 12,
                    SkillMultiplierBp = useDotSkill ? 13000 : 10000,
                    Range = 600f,
                    CooldownMs = useDotSkill ? 2000 : 600,
                    ApplyBuffId = useDotSkill ? GenericMmoBuffs.PoisonDotId : 0,
                    HasIntent = true,
                });
            }
        }
    }
}
