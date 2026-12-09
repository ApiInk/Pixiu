using System.Diagnostics;
using System.Runtime;
using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Combat.Core;

namespace Pixiu.Battle.Host;

/// <summary>
/// 1.3.0 GAS-Lite 四大原语全链路 NativeAOT 零 GC 压测基准（<c>--mode gas-bench</c>）：
/// 500 名玩家 + 1,000 只怪物在单场景 20Hz 下并发运转：
/// <see cref="AbilityTimelineRunner"/> 多充能施法时间轴 + <see cref="SpatialTargetQuery"/> 扇形/光束零分配空间选怪 +
/// <see cref="ProjectileArena"/> 连续胶囊体扫掠弹道与地面法阵 + <see cref="CombatHookPipeline"/>（含护盾抵扣、吸血与击杀刷新充能）。
/// </summary>
internal static class GasLiteBenchmark
{
    private sealed class NullSink : ISceneOutboundSink
    {
        public static readonly NullSink Instance = new();

        public ValueTask PushMultiPlayerAsync(
            string gatewayNodeId,
            ushort protoId,
            uint messageId,
            long sceneId,
            ReadOnlySpan<long> roleIds,
            ReadOnlySpan<byte> payload) => ValueTask.CompletedTask;
    }

    private sealed class BenchCombatHook(EcsSceneInstance scene, int primarySkillId) : ICombatHook
    {
        public int Priority => 100;
        public long TotalKills;
        public long TotalLifestealHeals;

        public void OnAfterDamage(CombatHookPipeline pipeline, in AfterDamageContext ctx)
        {
            if (ctx.HpLost >= 10 && (ctx.Flags & DamageFlags.Direct) != 0)
            {
                TotalLifestealHeals++;
                pipeline.ExecuteHeal(new HealTransaction
                {
                    Healer = ctx.Attacker,
                    Target = ctx.Attacker,
                    SkillId = ctx.SkillId,
                    RawHeal = ctx.HpLost / 5,
                    NowMs = ctx.NowMs,
                });
            }
        }

        public void OnKill(CombatHookPipeline pipeline, in KillContext ctx)
        {
            TotalKills++;
            var killer = scene.ResolveEntity(ctx.Killer);
            if (!killer.IsNull && scene.World.Has<CombatProfileComponent>(killer))
            {
                scene.World.Get<CombatProfileComponent>(killer).ChargeCooldowns.GrantCharges(primarySkillId, ctx.NowMs, 1);
            }

            // 怪物原地满血复活并重新挂上定时护盾，维持 1,000 活跃目标恒定高密度压力
            var victim = scene.ResolveEntity(ctx.Victim);
            if (!victim.IsNull)
            {
                ref var vital = ref scene.World.Get<VitalComponent>(victim);
                vital.Hp = vital.MaxHp;
                scene.World.Get<StateTagComponent>(victim).BaseTags &= ~StateTagFlags.Dead;
                scene.World.Get<CombatProfileComponent>(victim).Shields.AddShield(1, ctx.Victim, amount: 80, ctx.NowMs, durationMs: 4000);
            }
        }
    }

    private sealed class BenchOrchestrator(
        EcsSceneInstance scene,
        ProjectileArena projectiles,
        CombatHookPipeline hooks) : IAbilityLifecycleCallbacks, IProjectileCallbacks
    {
        public long AbilityHits;
        public long SpatialTargetsFound;
        public long ProjectileImpacts;

        public void OnAbilityHit(in AbilityCastSnapshot cast, int hitIndex)
        {
            AbilityHits++;
            if (!scene.Aoi.TryGetPosition(cast.Caster, out var cx, out var cy)) return;
            var origin = new Vec2(cx, cy);
            var dir = cast.Target.AimDirection;

            if (hitIndex == 0)
            {
                var area = TargetArea.FromSector(origin, dir, radius: 320f, halfAngleRadians: MathF.PI * 0.25f);
                var filter = new TargetFilter
                {
                    Caster = cast.Caster,
                    CasterFaction = 1,
                    Relation = TargetRelation.Hostile,
                    SortMode = TargetSortMode.NearestFirst,
                };

                Span<TargetHit> hits = stackalloc TargetHit[6];
                var count = SpatialTargetQuery.QueryScene(scene, in area, in filter, hits, defaultBodyRadius: 18f);
                SpatialTargetsFound += count;

                for (var i = 0; i < count; i++)
                {
                    hooks.ExecuteDamage(new DamageTransaction
                    {
                        Attacker = cast.Caster,
                        Target = hits[i].Key,
                        SkillId = cast.Definition.AbilityId,
                        RawDamage = 95,
                        IsCrit = (i & 1) == 0,
                        NowMs = cast.TriggerMs,
                    });
                }
            }
            else
            {
                projectiles.Spawn(new ProjectileSpawnSpec
                {
                    SkillId = cast.Definition.AbilityId,
                    Archetype = ProjectileArchetype.Linear,
                    Caster = cast.Caster,
                    CasterFaction = 1,
                    Origin = origin,
                    Direction = dir,
                    Speed = 1800f,
                    Radius = 18f,
                    MaxDistance = 550f,
                    MaxPierceCount = 3,
                }, cast.TriggerMs);
            }
        }

        public void OnProjectileHit(in ProjectileSnapshot projectile, AoiEntityKey target, Vec2 targetPosition, long nowMs)
        {
            ProjectileImpacts++;
            hooks.ExecuteDamage(new DamageTransaction
            {
                Attacker = projectile.Caster,
                Target = target,
                SkillId = projectile.SkillId,
                RawDamage = 110,
                NowMs = nowMs,
            });
        }
    }

    public static async Task RunAsync(int playerCount, int monsterCount, int warmupTicks, int measureTicks)
    {
        Console.WriteLine("======================================================================");
        Console.WriteLine("Pixiu 1.3.0 NativeAOT GAS-Lite Zero-GC Benchmark");
        Console.WriteLine($"Players={playerCount} | Monsters={monsterCount} | Warmup={warmupTicks} | Measure={measureTicks} (20Hz)");
        Console.WriteLine("======================================================================");

        var rng = new DeterministicRandom(20261208);
        await using var scene = new EcsSceneInstance(
            sceneId: 300001,
            outbound: NullSink.Instance,
            tickIntervalMs: 50,
            aoiCellSize: 400f,
            aoiEnterRadius: 1600f,
            aoiLeaveBuffer: 300f,
            random: rng);

        const int comboAbilityId = 1001;
        var comboDef = new AbilityDefinition
        {
            AbilityId = comboAbilityId,
            CooldownMs = 600,
            MaxCharges = 2,
            WindupMs = 50,
            HitOffsetsMs = [0, 100],
            RecoveryMs = 50,
        };

        var projectiles = new ProjectileArena(initialCapacity: 512, prewarmDeduplicatorCapacity: 8);
        var accessor = new EcsCombatEntityAccessor(scene);
        var hooks = new CombatHookPipeline(maxRecursionDepth: 4, entityAccessor: accessor);
        var benchHook = new BenchCombatHook(scene, comboAbilityId);
        hooks.RegisterHook(benchHook);
        var orchestrator = new BenchOrchestrator(scene, projectiles, hooks);

        var players = new (AoiEntityKey Key, Pixiu.Ecs.Entity Entity, Vec2 Aim)[playerCount];
        for (var p = 0; p < playerCount; p++)
        {
            var angle = rng.NextSingle() * MathF.Tau;
            var px = 2000f + (p % 25) * 160f;
            var py = 2000f + (p / 25) * 160f;
            var key = new AoiEntityKey(EntityKind.Player, 10_001 + p);
            var ent = scene.SpawnEntity(key, px, py, angle, maxHp: 5000, faction: 1, isObserver: false);
            scene.World.Get<VitalComponent>(ent).Hp = 3500;
            scene.World.Get<CombatProfileComponent>(ent).ChargeCooldowns.Configure(comboAbilityId, maxCharges: 2, rechargeMs: 600);
            players[p] = (key, ent, Vec2.FromAngle(angle));
        }

        for (var m = 0; m < monsterCount; m++)
        {
            var mx = 1900f + (m % 40) * 105f;
            var my = 1900f + (m / 40) * 135f;
            var mKey = new AoiEntityKey(EntityKind.Monster, 100_001 + m);
            var mEnt = scene.SpawnEntity(mKey, mx, my, 0f, maxHp: 320, faction: 2, isObserver: false);
            scene.World.Get<CombatProfileComponent>(mEnt).Shields.AddShield(1, mKey, amount: 80, nowMs: 0, durationMs: 8000);
        }

        var profilePool = scene.World.GetPool<CombatProfileComponent>();
        var statePool = scene.World.GetPool<StateTagComponent>();
        long simNowMs = 1000;

        void StepOneFrame(int tickIndex)
        {
            simNowMs += 50;
            // 每帧分批让 1/4 玩家尝试发起新连招，全量推进全部 500 名玩家的施法时间轴与全场弹道池
            for (var p = 0; p < players.Length; p++)
            {
                var (pKey, pEnt, aim) = players[p];
                var prof = profilePool.Get(pEnt);
                var tags = statePool.Get(pEnt).Combined;

                if ((p + tickIndex) % 4 == 0 && !prof.AbilityTimeline.IsBusy)
                {
                    var rotatedAim = Vec2.FromAngle((tickIndex * 0.15f) + (p * 0.3f));
                    prof.AbilityTimeline.TryStartCast(
                        pKey,
                        comboDef,
                        AbilityTargetSpec.FromDirection(rotatedAim),
                        simNowMs,
                        tags,
                        prof.ChargeCooldowns,
                        orchestrator);
                }

                prof.AbilityTimeline.Tick(simNowMs, tags, isMoving: false, prof.ChargeCooldowns, orchestrator);
            }

            projectiles.StepScene(scene, simNowMs, deltaSeconds: 0.05f, orchestrator, defaultBodyRadius: 18f);
        }

        for (var w = 0; w < warmupTicks; w++)
        {
            StepOneFrame(w);
        }

        var samplesMs = new double[measureTicks];
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var gen0Before = GC.CollectionCount(0);
        var gen1Before = GC.CollectionCount(1);
        var gen2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();

        for (var t = 0; t < measureTicks; t++)
        {
            var t0 = Stopwatch.GetTimestamp();
            StepOneFrame(warmupTicks + t);
            samplesMs[t] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var gen0 = GC.CollectionCount(0) - gen0Before;
        var gen1 = GC.CollectionCount(1) - gen1Before;
        var gen2 = GC.CollectionCount(2) - gen2Before;
        var allocPerTick = (allocAfter - allocBefore) / (double)Math.Max(1, measureTicks);

        Array.Sort(samplesMs);
        var avgMs = samplesMs.Average();
        var p50Ms = samplesMs[(int)(measureTicks * 0.50)];
        var p95Ms = samplesMs[(int)(measureTicks * 0.95)];
        var p99Ms = samplesMs[Math.Min(measureTicks - 1, (int)(measureTicks * 0.99))];
        var maxMs = samplesMs[^1];

        Console.WriteLine($"[GAS-BENCH] Avg={avgMs:F3}ms | P50={p50Ms:F3}ms | P95={p95Ms:F3}ms | P99={p99Ms:F3}ms | Max={maxMs:F3}ms");
        Console.WriteLine($"[GAS-BENCH] AllocPerTick={allocPerTick:F2} B/tick | GC=({gen0}/{gen1}/{gen2}) | ActiveProjectiles={projectiles.ActiveCount}");
        Console.WriteLine($"[GAS-BENCH] AbilityHits={orchestrator.AbilityHits:N0} | SpatialHits={orchestrator.SpatialTargetsFound:N0} | ProjectileImpacts={orchestrator.ProjectileImpacts:N0} | Lifesteals={benchHook.TotalLifestealHeals:N0} | Kills={benchHook.TotalKills:N0}");
    }
}
