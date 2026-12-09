using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json.Serialization;
using Pixiu.Config;
using Pixiu.Navigation;
using Pixiu.Protocol;
using Pixiu.Scheduling;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class SampleCombatConfig
{
    public int GlobalExpMultiplier { get; init; }
    public float CritCap { get; init; }
}

[JsonSerializable(typeof(SampleCombatConfig))]
internal sealed partial class SampleConfigJsonContext : JsonSerializerContext;

public sealed class MilestoneCSimulationInfraTests
{
    [Fact]
    public void HashedTimingWheel_MultiRound_Periodic_AndGenerationalCancelSafety()
    {
        // 16 slots * 20ms = 320ms per revolution -> 1000ms tests multi-round timers!
        var wheel = new HashedTimingWheel(tickDurationMs: 20, wheelSizePowerOfTwo: 16, initialNodeCapacity: 32);
        wheel.AdvanceTo(0);

        var firedLog = new List<long>();
        var hShort = wheel.ScheduleOnce(60, 1, id => firedLog.Add(id));
        var hCancel = wheel.ScheduleOnce(80, 2, id => firedLog.Add(id));
        var hMultiRound = wheel.ScheduleOnce(1000, 3, id => firedLog.Add(id));
        var hPeriodic = wheel.SchedulePeriodic(100, 100, 4, id => firedLog.Add(id));

        Assert.True(wheel.Cancel(hCancel));
        Assert.False(wheel.Cancel(hCancel)); // double cancel safely returns false

        // Advance to 100ms -> short (60ms) + periodic #1 (100ms) fire; cancelled (80ms) must NOT fire!
        wheel.AdvanceTo(100);
        Assert.Equal([1L, 4L], firedLog);

        // Recycle slot from hShort -> old hShort handle MUST NOT cancel new timer!
        var hReused = wheel.ScheduleOnce(100, 99, id => firedLog.Add(id));
        Assert.Equal(hShort.Index, hReused.Index);
        Assert.NotEqual(hShort.Version, hReused.Version);
        Assert.False(wheel.Cancel(hShort));

        // Advance to 200ms -> periodic #2 + reused timer (99) fire
        wheel.AdvanceTo(200);
        Assert.Contains(99L, firedLog);
        Assert.Equal(2, firedLog.Count(x => x == 4L));

        // Cancel periodic, advance to 1020ms -> multi-round (3) fires, periodic does NOT fire again
        Assert.True(wheel.Cancel(hPeriodic));
        wheel.AdvanceTo(1020);
        Assert.Contains(3L, firedLog);
        Assert.Equal(2, firedLog.Count(x => x == 4L));
        Assert.Equal(0, wheel.ActiveCount);
    }

    [Fact]
    public void GridNavigation_AStarAroundWall_SupercoverLos_AndMovementAntiCheat()
    {
        // 20x20 grid, 100 units per cell (2000x2000 world)
        var map = new GridNavMap(20, 20, cellSize: 100f);
        // Vertical wall at x=10 from y=0..14 (leaving doorway open at y=15..19)
        map.SetBlockedRect(10, 0, 10, 14, blocked: true);

        Assert.False(map.HasLineOfSightGrid(5, 5, 15, 5)); // blocked by wall
        Assert.True(map.HasLineOfSightGrid(5, 17, 15, 17)); // clear through doorway

        // A* finds valid path from (5,5) to (15,5) going around the doorway at y>=15
        var astar = new GridAStarPathfinder(map);
        var path = new List<GridPoint>();
        Assert.True(astar.FindPath(5, 5, 15, 5, path));
        Assert.True(path.Count > 10);
        Assert.Equal(new GridPoint(5, 5), path[0]);
        Assert.Equal(new GridPoint(15, 5), path[^1]);
        Assert.All(path, pt => Assert.False(map.IsBlocked(pt.X, pt.Y)));

        // Movement Anti-Cheat Validator
        var validator = new MovementAntiCheatValidator(map, speedToleranceFactor: 1.25f, jitterGraceUnits: 20f);

        // 1. Legal step: 25 units in 100ms at speed 300/s (max allowed = 30*1.25+20 = 57.5)
        var ok = validator.ValidateStep(550f, 550f, 575f, 550f, deltaMs: 100, maxMoveSpeed: 300f);
        Assert.Equal(MovementValidationStatus.Valid, ok.Status);

        // 2. Speed hack: 300 units in 100ms (10x speed!) -> rejected & rolled back!
        var speedHack = validator.ValidateStep(550f, 550f, 850f, 550f, deltaMs: 100, maxMoveSpeed: 300f);
        Assert.Equal(MovementValidationStatus.SpeedHack, speedHack.Status);
        Assert.Equal(550f, speedHack.AuthoritativeX);

        // 3. Wall clip: jumping across x=10 wall (950 -> 1150) -> rejected!
        var wallClip = validator.ValidateStep(950f, 550f, 1150f, 550f, deltaMs: 1000, maxMoveSpeed: 500f);
        Assert.Equal(MovementValidationStatus.WallClip, wallClip.Status);

        // 4. Out of bounds
        var oob = validator.ValidateStep(50f, 50f, -50f, 50f, deltaMs: 500, maxMoveSpeed: 500f);
        Assert.Equal(MovementValidationStatus.OutOfBounds, oob.Status);
    }

    private readonly record struct PingMsg(long Timestamp);

    private sealed class PingMsgCodec : IBinaryMessageCodec<PingMsg>
    {
        public PingMsg Decode(ReadOnlySpan<byte> payload) => new(BinaryPrimitives.ReadInt64BigEndian(payload));
        public int Encode(Span<byte> destination, in PingMsg message)
        {
            BinaryPrimitives.WriteInt64BigEndian(destination, message.Timestamp);
            return 8;
        }
    }

    [Fact]
    public async Task ConfigSnapshotHotReload_AndZeroReflectionStaticDispatcher()
    {
        // 1. Immutable Config Snapshot Hot-Reload (AOT JSON)
        var store = new ConfigSnapshotStore<SampleCombatConfig>(
            new SampleCombatConfig { GlobalExpMultiplier = 1, CritCap = 0.5f }, "v1");

        var oldRef = store.Current;
        ConfigVersionInfo? callbackVer = null;
        store.Reloaded += (_, v) => callbackVer = v;

        var newVer = store.ReloadFromJson(
            """{"GlobalExpMultiplier":3,"CritCap":0.75}""",
            SampleConfigJsonContext.Default.SampleCombatConfig,
            "hotfix-2");

        Assert.Equal(2, newVer.Version);
        Assert.Equal("hotfix-2", callbackVer?.Tag);
        Assert.Equal(1, oldRef.GlobalExpMultiplier); // Old tick snapshot remains untouched (tear-free!)
        Assert.Equal(3, store.Current.GlobalExpMultiplier);
        Assert.Equal(0.75f, store.Current.CritCap);

        // 2. Zero-Reflection Static Message Dispatcher
        long receivedTs = 0;
        var dispatcher = new StaticMessageDispatcher<string>()
            .Register(12001, new PingMsgCodec(), (ctx, msgId, msg) =>
            {
                receivedTs = msg.Timestamp + (long)msgId;
                return ValueTask.CompletedTask;
            })
            .Freeze();

        var buf = ArrayPool<byte>.Shared.Rent(8);
        BinaryPrimitives.WriteInt64BigEndian(buf, 999_000L);
        using var packet = new PooledPacket(12001, 42, buf, 8);

        Assert.True(dispatcher.TryDispatch("ctx", packet, out var task));
        await task;
        Assert.Equal(999_042L, receivedTs);
    }
}
