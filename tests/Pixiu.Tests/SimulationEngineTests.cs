using System.Buffers;
using System.Buffers.Binary;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;
using Pixiu.Ecs;
using Pixiu.Sample.GenericMmo;
using Pixiu.Sync;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class SimulationEngineTests
{
    private struct PosComp { public int X; public int Y; }

    [Fact]
    public void Ecs_GenerationalSafety_SwapRemove_AndDeferredDestroy()
    {
        var world = new EcsWorld(16);
        var e1 = world.CreateEntity(externalId: 1001);
        var e2 = world.CreateEntity(externalId: 1002);
        var e3 = world.CreateEntity(externalId: 1003);

        world.Set(e1, new PosComp { X = 1, Y = 10 });
        world.Set(e2, new PosComp { X = 2, Y = 20 });
        world.Set(e3, new PosComp { X = 3, Y = 30 });

        Assert.Equal(3, world.AliveCount);
        Assert.True(world.TryGetByExternalId(1002, out var resolved) && resolved == e2);

        // Destroy middle entity e2 -> dense swap-remove moves e3 into slot 1
        Assert.True(world.DestroyImmediate(e2, externalId: 1002));
        Assert.False(world.IsAlive(e2));
        Assert.False(world.Has<PosComp>(e2));
        Assert.False(world.TryGetByExternalId(1002, out _));

        // Dense pool integrity check
        var pool = world.GetPool<PosComp>();
        Assert.Equal(2, pool.Count);
        Assert.Equal(1, pool.Get(e1).X);
        Assert.Equal(3, pool.Get(e3).X);

        // Recycle slot -> new entity gets same Index but incremented Version
        var e4 = world.CreateEntity();
        Assert.Equal(e2.Index, e4.Index);
        Assert.NotEqual(e2.Version, e4.Version);
        Assert.True(world.IsAlive(e4));
        Assert.False(world.IsAlive(e2)); // stale handle MUST remain dead!
        Assert.False(pool.Has(e2));

        // Deferred destroy safe during iteration
        world.Set(e4, new PosComp { X = 4, Y = 40 });
        foreach (var e in pool.Entities)
        {
            if (e == e1 || e == e4) world.DeferDestroy(e);
        }

        Assert.Equal(3, world.AliveCount);
        var flushed = world.FlushDeferredDestroys();
        Assert.Equal(2, flushed);
        Assert.Equal(1, world.AliveCount);
        Assert.True(world.IsAlive(e3));
    }

    [Fact]
    public void Aoi_DualRingHysteresis_Hiding_AndRadiusQuery()
    {
        var aoi = new DualRingGridAoi(cellSize: 500f, enterRadius: 1000f, leaveBuffer: 200f);
        var diff = new AoiDiff();

        var p1 = new AoiEntityKey(EntityKind.Player, 1);
        var p2 = new AoiEntityKey(EntityKind.Player, 2);
        var m1 = new AoiEntityKey(EntityKind.Monster, 1); // same numeric ID as p1, different Kind!

        aoi.AddEntity(p1, 0f, 0f, isObserver: true, diff);
        Assert.Empty(diff.Enters);

        diff.Clear();
        aoi.AddEntity(p2, 900f, 0f, isObserver: true, diff);
        Assert.Equal(2, diff.Enters.Count); // mutual visibility
        Assert.True(aoi.AreMutuallyVisible(1, 2));

        // Move p2 into buffer zone (1100 > enter 1000, <= leave 1200) -> NO leave jitter!
        diff.Clear();
        aoi.UpdatePosition(p2, 1100f, 0f, diff);
        Assert.Empty(diff.Leaves);
        Assert.Empty(diff.Enters);
        Assert.True(aoi.AreMutuallyVisible(1, 2));

        // Move p2 beyond leave radius (1250 > 1200) -> mutual leave!
        diff.Clear();
        aoi.UpdatePosition(p2, 1250f, 0f, diff);
        Assert.Equal(2, diff.Leaves.Count);
        Assert.False(aoi.AreMutuallyVisible(1, 2));

        // Move p2 back into buffer zone (1100 > enter 1000) -> still NOT entered (hysteresis!)
        diff.Clear();
        aoi.UpdatePosition(p2, 1100f, 0f, diff);
        Assert.Empty(diff.Enters);

        // Move p2 inside enter radius (950 <= 1000) -> enters again!
        diff.Clear();
        aoi.UpdatePosition(p2, 950f, 0f, diff);
        Assert.Equal(2, diff.Enters.Count);

        // Hide p2 (e.g., stealth): p1 receives Leave(p2), while p2 still sees p1!
        diff.Clear();
        aoi.SetHidden(p2, hidden: true, diff);
        Assert.Single(diff.Leaves);
        Assert.Equal(1, diff.Leaves[0].ObserverId);
        Assert.Equal(p2, diff.Leaves[0].Target);

        var p2Vis = new List<AoiEntityKey>();
        aoi.CopyVisibleTargetsOf(2, p2Vis);
        Assert.Contains(p1, p2Vis);

        // Monster with same numeric ID=1 must not collide with Player ID=1
        diff.Clear();
        aoi.AddEntity(m1, 300f, 0f, isObserver: false, diff);
        var query = new List<AoiEntityKey>();
        aoi.QueryInRadius(0f, 0f, 500f, EntityKind.Monster, query);
        Assert.Single(query);
        Assert.Equal(m1, query[0]);
    }

    private sealed class RecordingSyncTarget : ISyncFlushTarget
    {
        public List<(long ObserverId, SyncTier Tier, SyncFrame Frame)> Frames { get; } = [];

        public void EmitFrame(long observerRoleId, SyncTier tier, in SyncFrame frame) =>
            Frames.Add((observerRoleId, tier, frame));
    }

    private sealed class StaticResyncProvider(List<SyncFrame> upserts) : IResyncSnapshotProvider
    {
        public void BuildResyncFrames(long observerRoleId, List<SyncFrame> output) => output.AddRange(upserts);
    }

    [Fact]
    public void Sync_ThreeTier_Merge_CausalityFilter_TransientDrop_AndResync()
    {
        var upserts = new List<SyncFrame> { new(SimProtoIds.EntityEnterNotify, 0, new byte[8]) };
        var engine = new SceneSyncEngine(
            sceneId: 100,
            options: new SceneSyncOptions
            {
                MaxStateFramesPerObserver = 3,
                MaxStateBytesPerObserver = 4096,
                MaxTransientFramesPerObserver = 2,
            },
            resyncProvider: new StaticResyncProvider(upserts));

        var m1 = new AoiEntityKey(EntityKind.Monster, 10);
        var m2 = new AoiEntityKey(EntityKind.Monster, 20);
        var target = new RecordingSyncTarget();

        // 1. Move followed by Stop on m1 (SyncDomain.Position) -> Stop overwrites Move
        engine.EnqueueSnapshot(1, m1, SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 1, new byte[] { 1 });
        engine.EnqueueSnapshot(1, m1, SyncDomain.Position, SimProtoIds.EntityStopSnapshot, 2, new byte[] { 2 });

        // 2. Move on m2 BEFORE Die/Leave (isDestroy=true) -> stale Move MUST be skipped!
        engine.EnqueueSnapshot(1, m2, SyncDomain.Position, SimProtoIds.EntityMoveSnapshot, 3, new byte[] { 3 });
        engine.EnqueueState(1, m2, SimProtoIds.EntityDieNotify, 4, new byte[] { 4 }, isDestroy: true);

        // 3. 3 Transients enqueued when cap=2 -> 2 emitted, 1 dropped!
        engine.EnqueueTransient(1, SimProtoIds.DamageFloatNotify, 5, new byte[] { 5 });
        engine.EnqueueTransient(1, SimProtoIds.DamageFloatNotify, 6, new byte[] { 6 });
        engine.EnqueueTransient(1, SimProtoIds.DamageFloatNotify, 7, new byte[] { 7 });

        engine.FlushAll(target);

        var metrics = engine.GetMetrics();
        Assert.Equal(1, metrics.SnapshotFramesMergedOverwrites);
        Assert.Equal(1, metrics.SnapshotFramesStaleCausalitySkipped);
        Assert.Equal(1, metrics.SnapshotFramesEmitted);
        Assert.Equal(2, metrics.TransientFramesEmitted);
        Assert.Equal(1, metrics.TransientFramesDropped);

        // Verify strict flush order: State(Die m2) -> Snapshot(Stop m1) -> Transient(5, 6)
        Assert.Equal(4, target.Frames.Count);
        Assert.Equal(SimProtoIds.EntityDieNotify, target.Frames[0].Frame.ProtoId);
        Assert.Equal(SimProtoIds.EntityStopSnapshot, target.Frames[1].Frame.ProtoId);
        Assert.Equal((byte)2, target.Frames[1].Frame.Payload.Span[0]);
        Assert.Equal(5u, target.Frames[2].Frame.MessageId);
        Assert.Equal(6u, target.Frames[3].Frame.MessageId);

        // 4. Overflow Tier-1 State cap (>3 frames) -> convergent SceneResyncBegin -> upsert -> SceneResyncEnd
        target.Frames.Clear();
        for (var i = 0; i < 4; i++)
        {
            engine.EnqueueState(1, new AoiEntityKey(EntityKind.Monster, 100 + i), SimProtoIds.EntityEnterNotify, 0, new byte[8]);
        }

        engine.FlushAll(target);
        Assert.Equal(1, engine.GetMetrics().ResyncsTriggered);
        Assert.Equal(3, target.Frames.Count);
        Assert.Equal(SyncProtocolIds.SceneResyncBeginNotify, target.Frames[0].Frame.ProtoId);
        Assert.Equal(SimProtoIds.EntityEnterNotify, target.Frames[1].Frame.ProtoId);
        Assert.Equal(SyncProtocolIds.SceneResyncEndNotify, target.Frames[2].Frame.ProtoId);
    }

    private sealed class CountingBuffCallback : IBuffTickCallback
    {
        public int TickCount { get; private set; }
        public int TotalDotDamage { get; private set; }
        public int ExpiredCount { get; private set; }

        public void OnBuffTick(AoiEntityKey target, in BuffInstance buff)
        {
            TickCount++;
            TotalDotDamage += buff.Definition.TickValue * buff.Stacks;
        }

        public void OnBuffExpired(AoiEntityKey target, in BuffInstance buff) => ExpiredCount++;
    }

    [Fact]
    public void CombatCore_BuffStackingMutexDot_ThreatHysteresis_AndOwnershipTransfer()
    {
        var p1 = new AoiEntityKey(EntityKind.Player, 1);
        var p2 = new AoiEntityKey(EntityKind.Player, 2);
        var mob = new AoiEntityKey(EntityKind.Monster, 100);

        // 1. Buff stacking + DoT ticks + Mutex priority + Attr recalculation
        var buffs = new BuffContainer();
        var attrs = new AttrTable();
        attrs.SetBase(GenericAttrIds.Attack, 100);

        buffs.Apply(p1, GenericMmoBuffs.PoisonDot, nowMs: 0);
        buffs.Apply(p1, GenericMmoBuffs.PoisonDot, nowMs: 100); // 2 stacks
        buffs.Apply(p1, GenericMmoBuffs.BattleFury, nowMs: 100); // +20% ATK
        buffs.ApplyModifiersTo(attrs);
        Assert.Equal(120, attrs.GetFinal(GenericAttrIds.Attack));

        // Mutex group 10: higher priority replaces lower, lower priority rejected
        var strongStun = new BuffDefinition
        {
            BuffId = 9001,
            Category = BuffCategory.Control,
            MutexGroup = 10,
            Priority = 5,
            DurationMs = 2000,
            GrantedTags = StateTagFlags.Stunned,
        };
        Assert.True(buffs.Apply(p1, GenericMmoBuffs.ConcussStun, nowMs: 100)); // prio 1
        Assert.True(buffs.Apply(p1, strongStun, nowMs: 200));                  // prio 5 replaces prio 1
        Assert.False(buffs.Apply(p1, GenericMmoBuffs.ConcussStun, nowMs: 300)); // prio 1 rejected
        Assert.True((buffs.ActiveTags & StateTagFlags.Stunned) != 0);

        var cb = new CountingBuffCallback();
        buffs.Tick(mob, nowMs: 2500, cb); // DoT ticks at 1000ms and 2000ms (2 stacks * 20 = 40 each -> 80) + strongStun expires at 2200ms
        Assert.Equal(2, cb.TickCount);
        Assert.Equal(80, cb.TotalDotDamage);
        Assert.Equal(1, cb.ExpiredCount);
        Assert.True((buffs.ActiveTags & StateTagFlags.Stunned) == 0);

        // Dispel positive buffs
        Assert.Equal(1, buffs.DispelByCategory(BuffCategory.Positive));
        buffs.ApplyModifiersTo(attrs);
        Assert.Equal(100, attrs.GetFinal(GenericAttrIds.Attack));

        // 2. ThreatTable: 1.2x hysteresis + first-hit ownership timeout transfer
        var threat = new ThreatTable();
        threat.AddThreat(p1, 100, nowMs: 1000);
        threat.AddThreat(p2, 115, nowMs: 1200); // 115 <= 100 * 1.2 -> p1 stays target!
        Assert.Equal(p1, threat.EvaluateTarget(p1, 1.2f, _ => true));

        threat.AddThreat(p2, 10, nowMs: 1300); // 125 > 120 -> p2 pulls aggro!
        Assert.Equal(p2, threat.EvaluateTarget(p1, 1.2f, _ => true));

        // First-hit owner is still p1 within 5000ms timeout
        Assert.Equal(p1, threat.ResolveLootOwner(nowMs: 4000, ownerTimeoutMs: 5000, _ => true));
        // After timeout (7000 - 1000 > 5000), ownership transfers to highest threat (p2)!
        Assert.Equal(p2, threat.ResolveLootOwner(nowMs: 7000, ownerTimeoutMs: 5000, _ => true));

        // 3. DeterministicRandom reproducibility
        var r1 = new DeterministicRandom(42);
        var r2 = new DeterministicRandom(42);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(r1.NextInt(0, 10000), r2.NextInt(0, 10000));
        }

        // 4. Re-entrancy safety: OnBuffTick clears BuffContainer (lethal DoT kills target) while other buffs exist
        var reentrantBuffs = new BuffContainer();
        reentrantBuffs.Apply(p1, GenericMmoBuffs.BattleFury, nowMs: 0);
        reentrantBuffs.Apply(p1, GenericMmoBuffs.PoisonDot, nowMs: 0);
        var lethalCb = new ClearingOnTickCallback(reentrantBuffs);
        reentrantBuffs.Tick(mob, nowMs: 1500, lethalCb);
        Assert.Equal(1, lethalCb.Ticks);
        Assert.Equal(0, reentrantBuffs.Count);
    }

    private sealed class ClearingOnTickCallback(BuffContainer container) : IBuffTickCallback
    {
        public int Ticks { get; private set; }
        public void OnBuffTick(AoiEntityKey target, in BuffInstance buff)
        {
            Ticks++;
            container.Clear();
        }
        public void OnBuffExpired(AoiEntityKey target, in BuffInstance buff) { }
    }

    private sealed class CapturingOutboundSink : ISceneOutboundSink
    {
        public List<(string GwId, ushort ProtoId, long[] RoleIds, byte[] Payload)> Sent { get; } = [];

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload)
        {
            Sent.Add((gatewayNodeId, protoId, roleIds.ToArray(), payload.ToArray()));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task EcsScene_EndToEnd_Combat_DotKill_Respawn_AndAreaFreeze()
    {
        var outbound = new CapturingOutboundSink();
        var eventSink = new RingBufferBattleEventSink(64);
        var handle = GenericMmoSceneBuilder.Create(
            sceneId: 7001,
            outbound: outbound,
            random: new DeterministicRandom(12345),
            eventSink: eventSink);

        await using var _ = handle.Scene;

        long nextMobId = 50_000;
        var area = GenericMmoSceneBuilder.AddSpawnAreaWithMonsters(
            handle,
            areaId: 1,
            centerX: 1000f,
            centerY: 1000f,
            monsterCount: 1,
            ref nextMobId,
            spawnRadius: 10f,
            activationRadius: 2000f,
            monsterHp: 180,
            monsterAtk: 30,
            monsterDef: 5,
            respawnDelayMs: 2000,
            startActive: false);

        var monsterEntity = area.Monsters[0];
        var monsterKey = handle.Scene.World.Get<EntityIdentityComponent>(monsterEntity).Key;

        // Area starts frozen -> 0 active AI evaluated
        handle.Scene.StepTick(nowMs: 100, deltaMs: 50);
        Assert.False(area.IsActive);
        Assert.Equal(0, handle.MonsterAiSystem.LastActiveAiEvaluated);

        // Player enters near SpawnArea -> area wakes up, player sees monster Enter
        handle.Scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerEnter,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
            X = 1150f,
            Y = 1000f,
        });

        handle.Scene.StepTick(nowMs: 350, deltaMs: 50);
        Assert.True(area.IsActive);
        Assert.Equal(1, handle.MonsterAiSystem.LastActiveAiEvaluated);
        Assert.Contains(outbound.Sent, s => s.ProtoId == SimProtoIds.EntityEnterNotify && s.RoleIds.Contains(9001));

        // Player casts Skill 2 (burst + Poison DoT) on monster
        var skillPayload = ArrayPool<byte>.Shared.Rent(16);
        BinaryPrimitives.WriteInt32BigEndian(skillPayload.AsSpan(0, 4), 2);
        skillPayload[4] = (byte)EntityKind.Monster;
        BinaryPrimitives.WriteInt64BigEndian(skillPayload.AsSpan(5, 8), monsterKey.Id);

        handle.Scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerPacket,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
            ProtoId = SimProtoIds.PlayerSkillCastReq,
            RentedPayload = skillPayload,
            PayloadLength = 13,
        });

        // Step simulation forward 5 seconds at 20Hz -> DoT ticks finish off monster, then monster respawns after 2s!
        var sawMonsterDeath = false;
        var sawMonsterRespawn = false;
        for (long t = 400; t <= 6000; t += 50)
        {
            handle.Scene.StepTick(t, 50);

            if (!sawMonsterDeath && handle.Scene.World.Get<StateTagComponent>(monsterEntity).IsDead)
            {
                sawMonsterDeath = true;
            }
            else if (sawMonsterDeath && !handle.Scene.World.Get<StateTagComponent>(monsterEntity).IsDead)
            {
                sawMonsterRespawn = true;
                break;
            }
        }

        Assert.True(sawMonsterDeath, "Monster should have been killed by skill + Poison DoT");
        Assert.True(sawMonsterRespawn, "Monster should have respawned in place after RespawnDelayMs");
        Assert.Contains(outbound.Sent, s => s.ProtoId == SimProtoIds.EntityDieNotify);
        Assert.Contains(outbound.Sent, s => s.ProtoId == SimProtoIds.DamageFloatNotify);

        // Verify settlement event recorded Player 9001 as loot owner
        var events = eventSink.SnapshotRecent(16);
        Assert.Contains(events, e =>
            e.Kind == BattleEventKind.EntityKilled &&
            e.Actor == new AoiEntityKey(EntityKind.Player, 9001) &&
            e.Target == monsterKey);

        // Player leaves -> after FreezeGraceMs (3000ms), SpawnArea freezes back to 0 CPU!
        handle.Scene.TryEnqueueInput(new SceneInput
        {
            Kind = SceneInputKind.PlayerLeave,
            RoleId = 9001,
            GatewayNodeId = "gw-1",
        });

        for (long t = 6050; t <= 10_000; t += 50)
        {
            handle.Scene.StepTick(t, 50);
        }

        Assert.False(area.IsActive);
        Assert.Equal(0, handle.MonsterAiSystem.LastActiveAiEvaluated);
    }
}
