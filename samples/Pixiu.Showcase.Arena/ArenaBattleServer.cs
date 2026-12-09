using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;
using Pixiu.InternalRpc;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;

namespace Pixiu.Showcase.Arena;

/// <summary>
/// 战斗服输入包分发上下文（供 <c>[PixiuHandler]</c> 源生成器零反射派发）。
/// </summary>
public readonly record struct ArenaPacketContext(long RoleId);

/// <summary>
/// 声明式战斗协议处理器：由 <c>Pixiu.Generators</c> 1.1.0 自动识别 <c>[PixiuBinary]</c> 并展开零反射 <c>Decode(PayloadSpan)</c> 派发。
/// </summary>
public sealed class ArenaCommandHandlers(ArenaBattleServer world)
{
    [PixiuHandler(ArenaProtoIds.MoveReq)]
    public ValueTask OnMoveAsync(ArenaPacketContext ctx, ArenaMoveReq req)
    {
        world.ApplyMoveInput(ctx.RoleId, req.MoveX, req.MoveY, req.Heading);
        return ValueTask.CompletedTask;
    }

    [PixiuHandler(ArenaProtoIds.SkillReq)]
    public ValueTask OnSkillAsync(ArenaPacketContext ctx, ArenaSkillReq req)
    {
        world.ApplySkillInput(ctx.RoleId, req.SkillKind, req.DirX, req.DirY);
        return ValueTask.CompletedTask;
    }

    [PixiuHandler(ArenaProtoIds.SetBotCountReq)]
    public ValueTask OnSetBotCountAsync(ArenaPacketContext ctx, ArenaSetBotCountReq req)
    {
        world.ApplySetBotCount(req.BotCount);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 20Hz 权威实时竞技场战斗服：通过真实 <see cref="InternalRpcServer"/> 与 <see cref="Pixiu.Gateway.Core.GatewayServer"/> 互联，
/// 完整演示双环滞回 <see cref="DualRingGridAoi"/>（含 Enter/Leave 波纹事件）、<see cref="Sector2D"/> + <see cref="Obb2D"/> 零 GC 几何判定
/// 与 <c>[PixiuBinary]</c> 零反射源生成分发。
/// </summary>
public sealed class ArenaBattleServer : IAsyncDisposable
{
    public const float WorldWidth = 1600f;
    public const float WorldHeight = 1000f;
    public const float AoiCellSize = 80f;
    public const float AoiEnterRadius = 230f;
    public const float AoiLeaveBuffer = 55f; // 外环半径 = 285，双环滞回清晰可见
    public const float SectorRadius = 160f;
    public const float SectorHalfAngle = MathF.PI / 4f; // 90° 扇形
    public const float ObbLength = 250f;
    public const float ObbWidth = 66f;
    public const float EntityHitRadius = 15f;
    public const int TickIntervalMs = 50; // 20Hz

    private sealed class ActorState
    {
        public long Id;
        public EntityKind Kind;
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float InputX;
        public float InputY;
        public float KnockX;
        public float KnockY;
        public float Heading;
        public int Hp = 100;
        public int MaxHp = 100;
        public int Kills;
        public int SkillCooldownTicks;
        public int HitFlashTicks;
        public int AiTurnTimer;
        public int AiSkillTimer;
        public float AiSpeed;
        public string GatewayNodeId = string.Empty;
        public long SceneId = 100001;
        public readonly Dictionary<AoiEntityKey, int> FreshEnterTicks = new(32);
        public readonly List<ActiveRipple> Ripples = new(32);
    }

    private sealed class ActiveSkillFx
    {
        public long CasterId;
        public byte SkillKind; // 0=Sector2D, 1=Obb2D
        public float X;
        public float Y;
        public float Angle;
        public float Param1;
        public float Param2;
        public byte AgeTicks;
    }

    private sealed class ActiveHitBeam
    {
        public float FromX;
        public float FromY;
        public float ToX;
        public float ToY;
        public byte SkillKind;
        public byte AgeTicks;
    }

    private sealed class ActiveRipple
    {
        public float X;
        public float Y;
        public byte Kind; // 0=Enter(绿), 1=Leave(红)
        public byte AgeTicks;
    }

    private sealed class ActiveDamage
    {
        public float X;
        public float Y;
        public short Amount;
        public byte IsCrit;
        public byte AgeTicks;
    }

    private readonly InternalRpcServer _rpcServer;
    private readonly StaticMessageDispatcher<ArenaPacketContext> _dispatcher;
    private readonly DualRingGridAoi _aoi = new(AoiCellSize, AoiEnterRadius, AoiLeaveBuffer);
    private readonly AoiDiff _aoiDiff = new();

    private readonly Dictionary<long, ActorState> _players = new(64);
    private readonly Dictionary<long, ActorState> _bots = new(640);
    private readonly List<long> _botIds = new(640);
    private readonly List<ActiveSkillFx> _skills = new(96);
    private readonly List<ActiveHitBeam> _hitBeams = new(192);
    private readonly List<ActiveDamage> _damages = new(192);
    private readonly List<AoiEntityKey> _visibleScratch = new(384);
    private readonly List<AoiEntityKey> _queryScratch = new(128);
    private readonly ArenaSnapshotPush _reusableSnapshot = new();

    private readonly ConcurrentQueue<Action> _inbox = new();
    private readonly Random _rng = new(20260718);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private uint _tick;
    private long _nextBotId = 900_001;
    private long _geoChecksTotal;
    private int _targetBotCount;
    private double _ewmaTickMs;
    private double _windowMaxTickMs;
    private int _windowTickCount;

    /// <summary>内部 RPC 实际绑定端点。</summary>
    public IPEndPoint? BoundEndPoint => _rpcServer.BoundEndPoint;

    public ArenaBattleServer(IPEndPoint listenEp, int initialBots = 150)
    {
        _targetBotCount = Math.Clamp(initialBots, 10, 600);
        _rpcServer = new InternalRpcServer(listenEp, OnInternalFrameAsync);

        var handlers = new ArenaCommandHandlers(this);
        _dispatcher = new StaticMessageDispatcher<ArenaPacketContext>()
            .RegisterGeneratedHandlers(handlers)
            .Freeze();
    }

    /// <summary>启动内部 RPC 监听与 20Hz 权威模拟循环。</summary>
    public void Start()
    {
        _rpcServer.Start();
        SyncBotPopulation();

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => SimulationLoopAsync(_cts.Token));
    }

    /// <summary>由网关在玩家鉴权成功或无感重连时同步绑定玩家状态（重连时原位置与击杀数 100% 保留）。</summary>
    public void EnqueuePlayerJoin(long roleId, string gatewayNodeId, long sceneId)
    {
        _inbox.Enqueue(() =>
        {
            if (_players.TryGetValue(roleId, out var existing))
            {
                existing.GatewayNodeId = gatewayNodeId;
                existing.SceneId = sceneId;
                return;
            }

            var x = WorldWidth * 0.5f + (_rng.NextSingle() - 0.5f) * 160f;
            var y = WorldHeight * 0.5f + (_rng.NextSingle() - 0.5f) * 120f;
            var player = new ActorState
            {
                Id = roleId,
                Kind = EntityKind.Player,
                X = x,
                Y = y,
                Heading = 0f,
                Hp = 200,
                MaxHp = 200,
                GatewayNodeId = gatewayNodeId,
                SceneId = sceneId,
            };

            _players[roleId] = player;
            _aoiDiff.Clear();
            _aoi.AddEntity(new AoiEntityKey(EntityKind.Player, roleId), x, y, isObserver: true, _aoiDiff);
            RecordAoiEvents(_aoiDiff);
        });
    }

    /// <summary>由网关在宽限期真正过期时清理离线玩家。</summary>
    public void EnqueuePlayerLeave(long roleId)
    {
        _inbox.Enqueue(() =>
        {
            if (_players.Remove(roleId))
            {
                _aoiDiff.Clear();
                _aoi.RemoveEntity(new AoiEntityKey(EntityKind.Player, roleId), _aoiDiff);
            }
        });
    }

    internal void ApplyMoveInput(long roleId, float moveX, float moveY, float heading)
    {
        if (!_players.TryGetValue(roleId, out var p)) return;
        var v = new Vec2(moveX, moveY);
        if (v.LengthSquared > 1f) v = v.Normalized();
        p.InputX = v.X;
        p.InputY = v.Y;
        if (!float.IsNaN(heading) && !float.IsInfinity(heading))
        {
            p.Heading = heading;
        }
    }

    internal void ApplySkillInput(long roleId, byte skillKind, float dirX, float dirY)
    {
        if (!_players.TryGetValue(roleId, out var caster)) return;
        if (caster.SkillCooldownTicks > 0) return;

        caster.SkillCooldownTicks = skillKind == 1 ? 6 : 4;
        ExecuteGeometrySkill(caster, skillKind, dirX, dirY);
    }

    internal void ApplySetBotCount(int count)
    {
        _targetBotCount = Math.Clamp(count, 10, 600);
        SyncBotPopulation();
    }

    private void ExecuteGeometrySkill(ActorState caster, byte skillKind, float dirX, float dirY)
    {
        var dir = new Vec2(dirX, dirY);
        if (dir.LengthSquared <= 1e-6f)
        {
            dir = Vec2.FromAngle(caster.Heading);
        }
        else
        {
            dir = dir.Normalized();
            caster.Heading = MathF.Atan2(dir.Y, dir.X);
        }

        var origin = new Vec2(caster.X, caster.Y);
        var angle = MathF.Atan2(dir.Y, dir.X);
        var isObb = skillKind == 1;

        var queryRadius = (isObb ? ObbLength : SectorRadius) + EntityHitRadius + 16f;
        Sector2D sector = default;
        Obb2D obb = default;

        if (isObb)
        {
            obb = Obb2D.FromOriginForward(origin, dir, ObbLength, ObbWidth);
            if (_skills.Count < 80)
            {
                _skills.Add(new ActiveSkillFx
                {
                    CasterId = caster.Id,
                    SkillKind = 1,
                    X = caster.X,
                    Y = caster.Y,
                    Angle = angle,
                    Param1 = ObbLength,
                    Param2 = ObbWidth,
                    AgeTicks = 0,
                });
            }
        }
        else
        {
            sector = new Sector2D(origin, dir, SectorRadius, SectorHalfAngle);
            if (_skills.Count < 80)
            {
                _skills.Add(new ActiveSkillFx
                {
                    CasterId = caster.Id,
                    SkillKind = 0,
                    X = caster.X,
                    Y = caster.Y,
                    Angle = angle,
                    Param1 = SectorRadius,
                    Param2 = SectorHalfAngle,
                    AgeTicks = 0,
                });
            }
        }

        // 先经 DualRingGridAoi 半径初筛，再用 Geometry2D Sector2D / Obb2D 精确零 GC 数学判定
        _aoi.QueryInRadius(caster.X, caster.Y, queryRadius, filterKind: null, _queryScratch);

        short dmg = isObb ? (short)55 : (short)35;
        for (var i = 0; i < _queryScratch.Count; i++)
        {
            var targetKey = _queryScratch[i];
            if (targetKey.Kind == caster.Kind && targetKey.Id == caster.Id) continue;

            // AI 机器人互殴时不击飞/击杀真人玩家，保证开发者在 300/500 高密度压测下始终拥有丝滑稳定的操控体验
            if (caster.Kind == EntityKind.Monster && targetKey.Kind == EntityKind.Player) continue;

            ActorState? target = targetKey.Kind == EntityKind.Player
                ? (_players.TryGetValue(targetKey.Id, out var tp) ? tp : null)
                : (_bots.TryGetValue(targetKey.Id, out var tb) ? tb : null);

            if (target is null) continue;

            _geoChecksTotal++;
            var hitCircle = new Circle2D(new Vec2(target.X, target.Y), EntityHitRadius);
            var hit = isObb ? obb.IntersectsCircle(hitCircle) : sector.IntersectsCircle(hitCircle);
            if (!hit) continue;

            target.Hp -= dmg;
            target.HitFlashTicks = 5;

            var pushDir = new Vec2(target.X - caster.X, target.Y - caster.Y);
            pushDir = pushDir.LengthSquared > 1e-4f ? pushDir.Normalized() : dir;
            // 玩家技能给予利落击退反馈，AI 互殴采用克制小幅击退防止满屏乱飞
            var knockForce = caster.Kind == EntityKind.Player
                ? (isObb ? 200f : 140f)
                : (isObb ? 75f : 55f);
            target.KnockX += pushDir.X * knockForce;
            target.KnockY += pushDir.Y * knockForce;

            // 记录可靠 TCP 命中光束与伤害飘字（仅玩家或少量高密度混战展示，避免爆帧）
            if (_hitBeams.Count < 120 && (caster.Kind == EntityKind.Player || _hitBeams.Count < 40))
            {
                _hitBeams.Add(new ActiveHitBeam
                {
                    FromX = caster.X,
                    FromY = caster.Y,
                    ToX = target.X,
                    ToY = target.Y,
                    SkillKind = skillKind,
                    AgeTicks = 0,
                });
            }

            if (_damages.Count < 140)
            {
                _damages.Add(new ActiveDamage
                {
                    X = target.X,
                    Y = target.Y - 14f,
                    Amount = dmg,
                    IsCrit = (byte)(isObb ? 1 : 0),
                    AgeTicks = 0,
                });
            }

            if (target.Hp <= 0)
            {
                caster.Kills++;
                RespawnActor(target);
            }
        }
    }

    private ValueTask OnInternalFrameAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        try
        {
            if (frame.Kind == InternalFrameKind.ForwardPlayerPacket)
            {
                var roleId = frame.RoleId;
                var protoId = frame.ProtoId;
                var msgId = frame.MessageId;
                var len = frame.PayloadLength;
                byte[]? rented = null;
                if (len > 0)
                {
                    rented = ArrayPool<byte>.Shared.Rent(len);
                    frame.PayloadSpan.CopyTo(rented);
                }

                _inbox.Enqueue(() =>
                {
                    using var pkt = new PooledPacket(protoId, msgId, rented, len);
                    var ctx = new ArenaPacketContext(roleId);
                    if (_dispatcher.TryDispatch(ctx, pkt, out var vt) && !vt.IsCompletedSuccessfully)
                    {
                        _ = vt.AsTask();
                    }
                });
            }
        }
        finally
        {
            frame.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task SimulationLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickIntervalMs));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var t0 = Stopwatch.GetTimestamp();
            try
            {
                StepWorld();
            }
            catch
            {
                // 保持演示循环健壮不退出
            }

            var elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            _ewmaTickMs = _ewmaTickMs <= 0.0001 ? elapsedMs : (_ewmaTickMs * 0.88 + elapsedMs * 0.12);
            if (elapsedMs > _windowMaxTickMs) _windowMaxTickMs = elapsedMs;
            if (++_windowTickCount >= 40)
            {
                _windowTickCount = 0;
                _windowMaxTickMs = elapsedMs;
            }
        }
    }

    private void StepWorld()
    {
        _tick++;
        const float dt = TickIntervalMs / 1000f;

        while (_inbox.TryDequeue(out var act))
        {
            act();
        }

        _aoiDiff.Clear();

        foreach (var p in _players.Values)
        {
            if (p.SkillCooldownTicks > 0) p.SkillCooldownTicks--;
            if (p.HitFlashTicks > 0) p.HitFlashTicks--;
            DecayFreshMarksAndRipples(p);

            const float playerSpeed = 245f;
            var vx = p.InputX * playerSpeed + p.KnockX;
            var vy = p.InputY * playerSpeed + p.KnockY;
            p.KnockX *= 0.72f;
            p.KnockY *= 0.72f;

            p.X = Math.Clamp(p.X + vx * dt, 24f, WorldWidth - 24f);
            p.Y = Math.Clamp(p.Y + vy * dt, 24f, WorldHeight - 24f);
            _aoi.UpdatePosition(new AoiEntityKey(EntityKind.Player, p.Id), p.X, p.Y, _aoiDiff);
        }

        // 高密度场景下（>= 300 实体），AI 周期释放少量 Sector2D / Obb2D 技能用于持续压测 Geometry2D 判定与特效同步
        var botFrenzy = _botIds.Count >= 300;
        var botSkillBudget = botFrenzy ? 2 : 0;

        for (var i = 0; i < _botIds.Count; i++)
        {
            if (!_bots.TryGetValue(_botIds[i], out var bot)) continue;
            if (bot.HitFlashTicks > 0) bot.HitFlashTicks--;

            if (--bot.AiTurnTimer <= 0)
            {
                bot.AiTurnTimer = _rng.Next(25, 85);
                var angle = _rng.NextSingle() * MathF.Tau;
                bot.AiSpeed = 58f + _rng.NextSingle() * 78f;
                bot.Vx = MathF.Cos(angle) * bot.AiSpeed;
                bot.Vy = MathF.Sin(angle) * bot.AiSpeed;
                bot.Heading = angle;
            }

            var nx = bot.X + (bot.Vx + bot.KnockX) * dt;
            var ny = bot.Y + (bot.Vy + bot.KnockY) * dt;
            bot.KnockX *= 0.72f;
            bot.KnockY *= 0.72f;

            if (nx < 24f || nx > WorldWidth - 24f)
            {
                bot.Vx = -bot.Vx;
                bot.Heading = MathF.Atan2(bot.Vy, bot.Vx);
                nx = Math.Clamp(nx, 24f, WorldWidth - 24f);
            }

            if (ny < 24f || ny > WorldHeight - 24f)
            {
                bot.Vy = -bot.Vy;
                bot.Heading = MathF.Atan2(bot.Vy, bot.Vx);
                ny = Math.Clamp(ny, 24f, WorldHeight - 24f);
            }

            bot.X = nx;
            bot.Y = ny;
            _aoi.UpdatePosition(new AoiEntityKey(EntityKind.Monster, bot.Id), bot.X, bot.Y, _aoiDiff);

            if (botSkillBudget > 0 && --bot.AiSkillTimer <= 0)
            {
                bot.AiSkillTimer = _rng.Next(50, 140);
                botSkillBudget--;
                var kind = (byte)(_rng.Next(3) == 0 ? 1 : 0);
                var dir = Vec2.FromAngle(bot.Heading);
                ExecuteGeometrySkill(bot, kind, dir.X, dir.Y);
            }
        }

        RecordAoiEvents(_aoiDiff);

        for (var i = _skills.Count - 1; i >= 0; i--)
        {
            if (++_skills[i].AgeTicks > 8) _skills.RemoveAt(i);
        }

        for (var i = _hitBeams.Count - 1; i >= 0; i--)
        {
            if (++_hitBeams[i].AgeTicks > 8) _hitBeams.RemoveAt(i);
        }

        for (var i = _damages.Count - 1; i >= 0; i--)
        {
            if (++_damages[i].AgeTicks > 14) _damages.RemoveAt(i);
        }

        if (_players.Count == 0) return;

        var totalEntities = _players.Count + _bots.Count;
        var aoiEnterDelta = _aoiDiff.Enters.Count;
        var aoiLeaveDelta = _aoiDiff.Leaves.Count;
        var leaveR = _aoi.LeaveRadius;
        var fxCutoffSq = (leaveR + 220f) * (leaveR + 220f);

        foreach (var player in _players.Values)
        {
            if (!_rpcServer.TryGetPeer(player.GatewayNodeId, out var gwConn) || gwConn is null || gwConn.IsClosed)
            {
                continue;
            }

            _aoi.CopyVisibleTargetsOf(player.Id, _visibleScratch);

            var snap = _reusableSnapshot;
            snap.ServerTick = _tick;
            snap.WorldWidth = WorldWidth;
            snap.WorldHeight = WorldHeight;
            snap.EnterRadius = AoiEnterRadius;
            snap.LeaveRadius = leaveR;
            snap.SelfX = player.X;
            snap.SelfY = player.Y;
            snap.SelfHeading = player.Heading;
            snap.SelfHp = player.Hp;
            snap.SelfMaxHp = player.MaxHp;
            snap.SelfKills = player.Kills;
            snap.TotalEntities = totalEntities;
            snap.VisibleCount = _visibleScratch.Count;
            snap.AoiEnterDelta = aoiEnterDelta;
            snap.AoiLeaveDelta = aoiLeaveDelta;
            snap.BattleTickAvgMs = (float)_ewmaTickMs;
            snap.BattleTickMaxMs = (float)_windowMaxTickMs;
            snap.GeoChecksTotal = _geoChecksTotal;

            snap.VisibleEntities.Clear();
            for (var i = 0; i < _visibleScratch.Count; i++)
            {
                var k = _visibleScratch[i];
                ActorState? actor = k.Kind == EntityKind.Player
                    ? (_players.TryGetValue(k.Id, out var op) ? op : null)
                    : (_bots.TryGetValue(k.Id, out var ob) ? ob : null);
                if (actor is null) continue;

                snap.VisibleEntities.Add(new ArenaEntityDto
                {
                    Id = actor.Id,
                    Kind = (byte)(actor.Kind == EntityKind.Player ? 1 : 2),
                    X = actor.X,
                    Y = actor.Y,
                    Heading = actor.Heading,
                    Hp = (short)Math.Clamp(actor.Hp, 0, short.MaxValue),
                    MaxHp = (short)Math.Clamp(actor.MaxHp, 1, short.MaxValue),
                    HitFlash = (byte)Math.Clamp(actor.HitFlashTicks, 0, 255),
                    NewlyEntered = (byte)(player.FreshEnterTicks.ContainsKey(k) ? 1 : 0),
                });
            }

            snap.Skills.Clear();
            for (var i = 0; i < _skills.Count; i++)
            {
                var s = _skills[i];
                var dx = s.X - player.X;
                var dy = s.Y - player.Y;
                if (dx * dx + dy * dy <= fxCutoffSq)
                {
                    snap.Skills.Add(new ArenaSkillFxDto
                    {
                        CasterId = s.CasterId,
                        SkillKind = s.SkillKind,
                        X = s.X,
                        Y = s.Y,
                        Angle = s.Angle,
                        Param1 = s.Param1,
                        Param2 = s.Param2,
                        AgeTicks = s.AgeTicks,
                    });
                }
            }

            snap.HitBeams.Clear();
            for (var i = 0; i < _hitBeams.Count; i++)
            {
                var b = _hitBeams[i];
                var dx = b.FromX - player.X;
                var dy = b.FromY - player.Y;
                if (dx * dx + dy * dy <= fxCutoffSq)
                {
                    snap.HitBeams.Add(new ArenaHitBeamDto
                    {
                        FromX = b.FromX,
                        FromY = b.FromY,
                        ToX = b.ToX,
                        ToY = b.ToY,
                        SkillKind = b.SkillKind,
                        AgeTicks = b.AgeTicks,
                    });
                }
            }

            snap.AoiRipples.Clear();
            for (var i = 0; i < player.Ripples.Count; i++)
            {
                var r = player.Ripples[i];
                snap.AoiRipples.Add(new ArenaAoiRippleDto
                {
                    X = r.X,
                    Y = r.Y,
                    Kind = r.Kind,
                    AgeTicks = r.AgeTicks,
                });
            }

            snap.Damages.Clear();
            for (var i = 0; i < _damages.Count; i++)
            {
                var d = _damages[i];
                var dx = d.X - player.X;
                var dy = d.Y - player.Y;
                if (dx * dx + dy * dy <= fxCutoffSq)
                {
                    snap.Damages.Add(new ArenaDamageFxDto
                    {
                        X = d.X,
                        Y = d.Y,
                        Amount = d.Amount,
                        IsCrit = d.IsCrit,
                        AgeTicks = d.AgeTicks,
                    });
                }
            }

            var size = snap.GetEncodedSize();
            var buf = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var written = snap.Encode(buf.AsSpan(0, size));
                var sendTask = gwConn.SendFrameAsync(
                    InternalFrameKind.PushSinglePlayer,
                    ArenaProtoIds.SnapshotPush,
                    _tick,
                    player.Id,
                    player.SceneId,
                    buf.AsSpan(0, written));
                if (!sendTask.IsCompletedSuccessfully)
                {
                    _ = sendTask.AsTask();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private void SyncBotPopulation()
    {
        _aoiDiff.Clear();
        while (_bots.Count < _targetBotCount)
        {
            var id = _nextBotId++;
            var x = 40f + _rng.NextSingle() * (WorldWidth - 80f);
            var y = 40f + _rng.NextSingle() * (WorldHeight - 80f);
            var angle = _rng.NextSingle() * MathF.Tau;
            var speed = 58f + _rng.NextSingle() * 78f;
            var bot = new ActorState
            {
                Id = id,
                Kind = EntityKind.Monster,
                X = x,
                Y = y,
                Vx = MathF.Cos(angle) * speed,
                Vy = MathF.Sin(angle) * speed,
                Heading = angle,
                AiSpeed = speed,
                AiTurnTimer = _rng.Next(15, 75),
                AiSkillTimer = _rng.Next(20, 120),
                Hp = 100,
                MaxHp = 100,
            };

            _bots[id] = bot;
            _botIds.Add(id);
            _aoi.AddEntity(new AoiEntityKey(EntityKind.Monster, id), x, y, isObserver: false, _aoiDiff);
        }

        while (_bots.Count > _targetBotCount && _botIds.Count > 0)
        {
            var lastIdx = _botIds.Count - 1;
            var id = _botIds[lastIdx];
            _botIds.RemoveAt(lastIdx);
            if (_bots.Remove(id))
            {
                _aoi.RemoveEntity(new AoiEntityKey(EntityKind.Monster, id), _aoiDiff);
            }
        }

        RecordAoiEvents(_aoiDiff);
    }

    private void RespawnActor(ActorState actor)
    {
        actor.Hp = actor.MaxHp;
        actor.KnockX = 0f;
        actor.KnockY = 0f;
        actor.X = 60f + _rng.NextSingle() * (WorldWidth - 120f);
        actor.Y = 60f + _rng.NextSingle() * (WorldHeight - 120f);
        _aoiDiff.Clear();
        _aoi.UpdatePosition(new AoiEntityKey(actor.Kind, actor.Id), actor.X, actor.Y, _aoiDiff);
        RecordAoiEvents(_aoiDiff);
    }

    private void RecordAoiEvents(AoiDiff diff)
    {
        for (var i = 0; i < diff.Enters.Count; i++)
        {
            var ev = diff.Enters[i];
            if (ev.ObserverKind != EntityKind.Player || !_players.TryGetValue(ev.ObserverId, out var observer)) continue;
            observer.FreshEnterTicks[ev.Target] = 10;
            if (TryGetActorPosition(ev.Target, out var tx, out var ty) && observer.Ripples.Count < 48)
            {
                observer.Ripples.Add(new ActiveRipple { X = tx, Y = ty, Kind = 0, AgeTicks = 0 });
            }
        }

        for (var i = 0; i < diff.Leaves.Count; i++)
        {
            var ev = diff.Leaves[i];
            if (ev.ObserverKind != EntityKind.Player || !_players.TryGetValue(ev.ObserverId, out var observer)) continue;
            if (TryGetActorPosition(ev.Target, out var tx, out var ty) && observer.Ripples.Count < 48)
            {
                observer.Ripples.Add(new ActiveRipple { X = tx, Y = ty, Kind = 1, AgeTicks = 0 });
            }
        }
    }

    private bool TryGetActorPosition(AoiEntityKey key, out float x, out float y)
    {
        if (key.Kind == EntityKind.Player && _players.TryGetValue(key.Id, out var p))
        {
            x = p.X; y = p.Y; return true;
        }

        if (_bots.TryGetValue(key.Id, out var b))
        {
            x = b.X; y = b.Y; return true;
        }

        x = 0; y = 0; return false;
    }

    private static void DecayFreshMarksAndRipples(ActorState player)
    {
        if (player.FreshEnterTicks.Count > 0)
        {
            List<AoiEntityKey>? toRemove = null;
            foreach (var kv in player.FreshEnterTicks)
            {
                if (kv.Value <= 1)
                {
                    toRemove ??= [];
                    toRemove.Add(kv.Key);
                }
                else
                {
                    player.FreshEnterTicks[kv.Key] = kv.Value - 1;
                }
            }

            if (toRemove is not null)
            {
                for (var i = 0; i < toRemove.Count; i++)
                {
                    player.FreshEnterTicks.Remove(toRemove[i]);
                }
            }
        }

        for (var i = player.Ripples.Count - 1; i >= 0; i--)
        {
            if (++player.Ripples[i].AgeTicks > 10)
            {
                player.Ripples.RemoveAt(i);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch { /* ignore */ }
            }
            _cts.Dispose();
        }

        await _rpcServer.DisposeAsync().ConfigureAwait(false);
    }
}
