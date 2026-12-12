using System.Runtime.CompilerServices;
using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;
using Pixiu.Battle.Core.Ecs;

namespace Pixiu.Combat.Core;

/// <summary>
/// 基于调用方栈切片（<c>stackalloc AoiEntityKey[N]</c>）的零堆分配瞬时防重击去重集，
/// 适用于十字交叉激光、多子框复合挥砍等“单次结算内同一目标不可被重复扣血”的场景。
/// </summary>
public ref struct ValueHitDeduplicator
{
    private readonly Span<AoiEntityKey> _seen;
    private int _count;

    /// <summary>获取当前已记录的不重复受击目标数量。</summary>
    public readonly int Count => _count;

    /// <summary>
    /// 使用外部提供的栈或数组切片构造瞬时去重集。
    /// </summary>
    public ValueHitDeduplicator(Span<AoiEntityKey> backingBuffer)
    {
        _seen = backingBuffer;
        _count = 0;
    }

    /// <summary>
    /// 检查指定目标是否尚未被记录；若首次出现则写入缓冲区并返回 <c>true</c>，若已存在（或缓冲区已满且重复）则返回 <c>false</c>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMarkHit(AoiEntityKey target)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_seen[i] == target) return false;
        }

        if (_count < _seen.Length)
        {
            _seen[_count++] = target;
            return true;
        }

        return false;
    }

    /// <summary>判断指定目标是否已被记录为命中过。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool HasHit(AoiEntityKey target)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_seen[i] == target) return true;
        }
        return false;
    }

    /// <summary>重置去重集游标。</summary>
    public void Clear() => _count = 0;
}

/// <summary>
/// 可池化复用的带时间戳防重击去重记录器（稳态零 GC），同时覆盖“单次生命周期绝对去重”与“按目标独立受击冷却间隔（如旋风斩/火墙每 500ms 命中同一目标一次）”。
/// </summary>
public sealed class HitDeduplicator
{
    private struct Record
    {
        public AoiEntityKey Target;
        public long LastHitMs;
    }

    private Record[] _records;
    private int _count;

    /// <summary>获取当前已追踪的目标条目数。</summary>
    public int Count => _count;

    /// <summary>
    /// 初始化去重记录器（默认 <c>initialCapacity = 0</c> 保持空数组零分配，高频弹道池可传入预热容量以消除首次扩张分配）。
    /// </summary>
    public HitDeduplicator(int initialCapacity = 0)
    {
        _records = initialCapacity > 0 ? new Record[initialCapacity] : [];
    }

    /// <summary>
    /// 尝试记录对 <paramref name="target"/> 的一次命中。
    /// </summary>
    /// <param name="target">受击目标实体主键。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <param name="rehitIntervalMs">对同一目标允许再次生效的最小间隔毫秒数；小于等于 0 表示整个生命周期内绝不允许重复命中同一目标。</param>
    /// <returns>若允许本次命中生效并已更新记录则返回 <c>true</c>；若因去重或冷却未到被拦截则返回 <c>false</c>。</returns>
    public bool TryRecordHit(AoiEntityKey target, long nowMs, int rehitIntervalMs = 0)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_records[i].Target != target) continue;

            if (rehitIntervalMs <= 0)
            {
                return false;
            }

            if (nowMs - _records[i].LastHitMs < rehitIntervalMs)
            {
                return false;
            }

            _records[i].LastHitMs = nowMs;
            return true;
        }

        if (_records.Length == 0)
        {
            _records = new Record[8];
        }
        else if (_count == _records.Length)
        {
            Array.Resize(ref _records, _records.Length * 2);
        }

        _records[_count++] = new Record { Target = target, LastHitMs = nowMs };
        return true;
    }

    /// <summary>
    /// 清空全部受击记录（保留底层数组容量供下次复用，零 GC）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear() => _count = 0;
}

/// <summary>
/// 投射物与地面区域实体的运动与判定原型枚举。
/// </summary>
public enum ProjectileArchetype : byte
{
    /// <summary>沿固定方向匀速直线飞行的弹道（采用连续胶囊体扫掠防高速穿模，并按精确碰撞时间 <c>hitT</c> 顺序穿透）。</summary>
    Linear = 0,

    /// <summary>锁定单体目标实时追踪飞行的必中/制导弹道。</summary>
    Homing = 1,

    /// <summary>飞至最大射程顶点后自动折返飞回施法者的回旋镖弹道（支持折返时清空去重集实现往返双段伤害）。</summary>
    Boomerang = 2,

    /// <summary>地面法阵、持续毒圈或延迟爆发陷阱/陨石（支持预警延迟 <c>InitialDelayMs</c>、单次爆发或周期脉动 <c>TickIntervalMs</c>）。</summary>
    GroundZone = 3,
}

/// <summary>
/// 追踪型弹道（<see cref="ProjectileArchetype.Homing"/>）在锁定目标死亡、不可选中或脱离场景时的回退策略。
/// </summary>
public enum HomingLostPolicy : byte
{
    /// <summary>立即消散销毁。</summary>
    Despawn = 0,

    /// <summary>沿丢失前最后一帧的飞行朝向自动转为匀速直线弹道继续飞行至最大射程。</summary>
    ContinueLinear = 1,
}

/// <summary>
/// 投射物或法阵生命周期结束的原因枚举。
/// </summary>
public enum ProjectileDespawnReason : byte
{
    /// <summary>达到最大有效穿透目标数上限（例如单体火球命中首个敌人后爆炸销毁）。</summary>
    MaxPierceReached = 1,

    /// <summary>飞行距离达到最大射程上限。</summary>
    MaxDistanceReached = 2,

    /// <summary>存在时长到期自然消散（或单次延迟爆发法阵结算完毕）。</summary>
    Expired = 3,

    /// <summary>追踪目标失效且策略为 <see cref="HomingLostPolicy.Despawn"/>。</summary>
    TargetLost = 4,

    /// <summary>回旋镖成功折返飞回施法者手中。</summary>
    ReturnedToCaster = 5,

    /// <summary>由业务层主动调用 <see cref="ProjectileArena.TryDespawn"/> 移除。</summary>
    ExplicitDespawn = 6,
}

/// <summary>
/// 代际安全的投射物/法阵槽位句柄，防止槽位池复用后旧引用误删新弹道。
/// </summary>
/// <param name="Index">槽位数组索引。</param>
/// <param name="Version">单调递增的槽位代际版本号（有效句柄版本号恒大于 0）。</param>
public readonly record struct ProjectileHandle(int Index, int Version)
{
    /// <summary>表示无效空句柄。</summary>
    public static readonly ProjectileHandle Null = new(0, 0);

    /// <summary>指示当前句柄是否为空句柄。</summary>
    public bool IsNull => Version == 0;
}

/// <summary>
/// 创建投射物或地面法阵的完整参数规约（纯值类型结构体，零堆分配）。
/// </summary>
public readonly struct ProjectileSpawnSpec
{
    /// <summary>关联的技能或投射物配置 ID。</summary>
    public required int SkillId { get; init; }

    /// <summary>运动与判定原型。</summary>
    public ProjectileArchetype Archetype { get; init; } = ProjectileArchetype.Linear;

    /// <summary>施法者实体主键。</summary>
    public required AoiEntityKey Caster { get; init; }

    /// <summary>施法者阵营编号。</summary>
    public int CasterFaction { get; init; }

    /// <summary>出生世界坐标。</summary>
    public required Vec2 Origin { get; init; }

    /// <summary>初始飞行或法阵朝向向量（内部自动归一化）。</summary>
    public Vec2 Direction { get; init; } = Vec2.UnitX;

    /// <summary>飞行移动速度（世界单位/秒；静态地面法阵设为 0，移动飓风法阵可设为正数）。</summary>
    public float Speed { get; init; }

    /// <summary>弹道碰撞半径，或圆形/环形地面法阵的外半径（世界单位）。</summary>
    public float Radius { get; init; } = 24f;

    /// <summary>环形地面法阵的内圈安全半径，或矩形地面法阵（<see cref="TargetAreaKind.Obb"/>）的宽度（世界单位）。</summary>
    public float SecondaryDimension { get; init; }

    /// <summary>矩形地面法阵的长度，或扇形地面法阵的半张角弧度。</summary>
    public float TertiaryDimension { get; init; }

    /// <summary>地面法阵的几何形状（仅 <see cref="ProjectileArchetype.GroundZone"/> 使用，默认 <see cref="TargetAreaKind.Circle"/>）。</summary>
    public TargetAreaKind ZoneShape { get; init; } = TargetAreaKind.Circle;

    /// <summary>最大飞行距离（世界单位，适用于 <see cref="ProjectileArchetype.Linear"/> 与 <see cref="ProjectileArchetype.Boomerang"/>；小于等于 0 表示仅受 <see cref="DurationMs"/> 限制）。</summary>
    public float MaxDistance { get; init; } = 1200f;

    /// <summary>最长存活时长（毫秒，默认 5000ms）。</summary>
    public int DurationMs { get; init; } = 5000;

    /// <summary>最大可命中/穿透目标总次数（小于等于 0 表示无限穿透 AOE；设为 1 表示单体弹道命中首个目标即销毁）。</summary>
    public int MaxPierceCount { get; init; } = 1;

    /// <summary>对同一目标允许再次造成命中的最小时间间隔（毫秒；0 表示整个生命周期对同一目标仅命中 1 次）。</summary>
    public int RehitIntervalMs { get; init; }

    /// <summary>回旋镖折返顶点时是否清空已命中记录（默认 <c>true</c>，允许飞出与飞回各命中同一目标 1 次）。</summary>
    public bool ResetHitsOnBoomerangReturn { get; init; } = true;

    /// <summary>追踪型弹道锁定的目标主键（仅 <see cref="ProjectileArchetype.Homing"/> 使用）。</summary>
    public AoiEntityKey HomingTarget { get; init; }

    /// <summary>追踪目标丢失时的回退策略。</summary>
    public HomingLostPolicy HomingLostPolicy { get; init; } = HomingLostPolicy.Despawn;

    /// <summary>地面法阵首次生效前的预警延迟毫秒数（例如 800ms 红圈预警后陨石落地；默认 0）。</summary>
    public int InitialDelayMs { get; init; }

    /// <summary>地面法阵周期脉动判定间隔毫秒数（0 表示在 <see cref="InitialDelayMs"/> 到期后仅单次爆发结算并立即销毁）。</summary>
    public int TickIntervalMs { get; init; }

    /// <summary>阵营关系过滤（默认 <see cref="TargetRelation.Hostile"/>）。</summary>
    public TargetRelation TargetRelation { get; init; } = TargetRelation.Hostile;

    /// <summary>允许命中的实体类别掩码（默认 <see cref="EntityKindMask.Combatants"/>）。</summary>
    public EntityKindMask AllowedKinds { get; init; } = EntityKindMask.Combatants;

    /// <summary>排除的目标状态标签掩码（默认排除死亡与不可选中）。</summary>
    public StateTagFlags ExcludedTags { get; init; } = StateTagFlags.Dead | StateTagFlags.Untargetable;

    /// <summary>粗筛外扩的最大目标体型半径余量（世界单位，默认 64f）。</summary>
    public float MaxTargetBodyRadiusPadding { get; init; } = 64f;

    /// <summary>单次法阵脉动或单帧扫掠最多命中的目标上限（默认 16，裁剪至 1..64）。</summary>
    public int MaxTargetsPerStep { get; init; } = 16;

    /// <summary>业务自定义透传载荷参数（如技能等级、伤害倍率或子投射物代数）。</summary>
    public long UserPayload { get; init; }

    /// <summary>构造带默认安全参数的投射物生成规约。</summary>
    public ProjectileSpawnSpec()
    {
    }
}

/// <summary>
/// 投射物/法阵回调上下文只读快照。
/// </summary>
public readonly struct ProjectileSnapshot
{
    /// <summary>获取当前投射物的代际句柄。</summary>
    public ProjectileHandle Handle { get; init; }
    /// <summary>获取关联的技能 ID。</summary>
    public int SkillId { get; init; }
    /// <summary>获取运动与判定原型。</summary>
    public ProjectileArchetype Archetype { get; init; }
    /// <summary>获取施法者实体主键。</summary>
    public AoiEntityKey Caster { get; init; }
    /// <summary>获取施法者阵营编号。</summary>
    public int CasterFaction { get; init; }
    /// <summary>获取当前世界坐标（碰撞回调中为精确碰撞点或当前位置）。</summary>
    public Vec2 Position { get; init; }
    /// <summary>获取当前飞行或朝向单位向量。</summary>
    public Vec2 Direction { get; init; }
    /// <summary>获取本投射物自出生以来累计已触发的有效命中总次数（含本次）。</summary>
    public int TotalHitCount { get; init; }
    /// <summary>获取回旋镖当前是否处于折返归途阶段。</summary>
    public bool IsReturning { get; init; }
    /// <summary>获取业务自定义透传参数。</summary>
    public long UserPayload { get; init; }
}

/// <summary>
/// 投射物与地面法阵命中及消散事件回调接口。
/// </summary>
public interface IProjectileCallbacks
{
    /// <summary>
    /// 当投射物碰撞命中或地面法阵脉动命中一个合法目标时触发。
    /// </summary>
    /// <param name="projectile">投射物当前状态快照。</param>
    /// <param name="target">受击目标实体主键。</param>
    /// <param name="targetPosition">受击目标当前世界坐标。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    void OnProjectileHit(in ProjectileSnapshot projectile, AoiEntityKey target, Vec2 targetPosition, long nowMs);

    /// <summary>
    /// 当投射物或地面法阵生命周期结束并从槽位池回收时触发（例如火球落地生成二段爆炸或通知客户端销毁特效）。
    /// </summary>
    /// <param name="projectile">消散瞬间的投射物状态快照。</param>
    /// <param name="reason">消散原因。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    void OnProjectileDespawned(in ProjectileSnapshot projectile, ProjectileDespawnReason reason, long nowMs) { }
}

/// <summary>
/// 零 GC 结构体槽位池驱动的投射物（直线防穿模扫掠、追踪弹、回旋镖）与地面法阵（预警陨石、周期持续火墙/治疗圈）仿真器。
/// </summary>
/// <remarks>
/// 关键工程保证：
/// <list type="bullet">
/// <item><description><b>连续扫掠防穿模（Anti-Tunneling）</b>：直线与回旋弹道每帧采用 <see cref="Capsule2D"/> 连续线段扫掠检测，并按 <see cref="Segment2D.IntersectsCircle"/> 精确碰撞时间 <c>hitT</c> 由前向后排序结算，确保高速单体弹道必中排在最前面的前排肉盾而绝不穿透到后排；</description></item>
/// <item><description><b>回调重入安全</b>：允许在 <see cref="IProjectileCallbacks.OnProjectileHit"/> 或 <see cref="IProjectileCallbacks.OnProjectileDespawned"/> 内直接调用 <see cref="Spawn"/> 分裂生成子投射物（如散射火球）或调用 <see cref="TryDespawn"/>，内部采用代际版本号与帧出生栅栏保护，绝不发生同帧无限分裂或数组越界；</description></item>
/// <item><description><b>稳态零堆分配</b>：槽位结构体数组与每槽专属 <see cref="HitDeduplicator"/> 原地复用，结合 <c>stackalloc</c> 空间选怪缓冲区实现稳态 0 字节 GC。</description></item>
/// </list>
/// </remarks>
public sealed class ProjectileArena
{
    private const int StackHitBufferSize = 64;

    private struct Slot
    {
        public bool Alive;
        public int Version;
        public long SpawnStepNumber;
        public ProjectileSpawnSpec Spec;
        public Vec2 Position;
        public Vec2 Direction;
        public float DistanceTraveled;
        public long SpawnMs;
        public long ExpireMs;
        public long NextZoneTickMs;
        public int TotalHits;
        public bool IsReturning;
        public bool ConvertedToLinear;
        public HitDeduplicator? Deduplicator;
    }

    private readonly struct SweptImpact
    {
        public readonly AoiEntityKey Target;
        public readonly Vec2 TargetPos;
        public readonly float HitT;
        public readonly float DistSq;

        public SweptImpact(AoiEntityKey target, Vec2 targetPos, float hitT, float distSq)
        {
            Target = target;
            TargetPos = targetPos;
            HitT = hitT;
            DistSq = distSq;
        }
    }

    private Slot[] _slots;
    private readonly Stack<int> _freeIndices;
    private int _highWaterMark;
    private int _activeCount;
    private long _stepCounter;

    /// <summary>获取当前场内活跃的投射物与地面法阵总数。</summary>
    public int ActiveCount => _activeCount;

    /// <summary>
    /// 初始化投射物与法阵槽位池。
    /// </summary>
    /// <param name="initialCapacity">初始预分配槽位容量（最小为 16，超限时自动倍增扩容）。</param>
    /// <param name="prewarmDeduplicatorCapacity">可选预热的每槽去重器初始容量（大于 0 时在构造期一次性预分配各槽 <see cref="HitDeduplicator"/>，消除运行期洪峰首次触达新水位时的惰性分配）。</param>
    public ProjectileArena(int initialCapacity = 128, int prewarmDeduplicatorCapacity = 0)
    {
        var cap = Math.Max(16, initialCapacity);
        _slots = new Slot[cap];
        _freeIndices = new Stack<int>(cap / 2);

        if (prewarmDeduplicatorCapacity > 0)
        {
            for (var i = 0; i < cap; i++)
            {
                _slots[i].Deduplicator = new HitDeduplicator(prewarmDeduplicatorCapacity);
            }
        }
    }

    /// <summary>
    /// 在槽位池中零分配生成一个新的投射物或地面法阵实例。
    /// </summary>
    /// <param name="spec">生成规约参数。</param>
    /// <param name="nowMs">当前仿真时间戳（毫秒）。</param>
    /// <returns>指向该实例的代际安全句柄。</returns>
    public ProjectileHandle Spawn(in ProjectileSpawnSpec spec, long nowMs)
    {
        int idx;
        if (_freeIndices.Count > 0)
        {
            idx = _freeIndices.Pop();
        }
        else
        {
            idx = _highWaterMark++;
            if (idx >= _slots.Length)
            {
                Array.Resize(ref _slots, _slots.Length * 2);
            }
        }

        ref var s = ref _slots[idx];
        var nextVer = s.Version + 1;
        if (nextVer <= 0) nextVer = 1;

        s.Deduplicator ??= new HitDeduplicator();
        s.Deduplicator.Clear();

        s.Alive = true;
        s.Version = nextVer;
        s.SpawnStepNumber = _stepCounter;
        s.Spec = spec;
        s.Position = spec.Origin;
        s.Direction = spec.Direction.Normalized();
        s.DistanceTraveled = 0f;
        s.SpawnMs = nowMs;
        s.ExpireMs = spec.DurationMs > 0 ? nowMs + spec.DurationMs : long.MaxValue;
        s.NextZoneTickMs = nowMs + Math.Max(0, spec.InitialDelayMs);
        s.TotalHits = 0;
        s.IsReturning = false;
        s.ConvertedToLinear = false;

        _activeCount++;
        return new ProjectileHandle(idx, nextVer);
    }

    /// <summary>
    /// O(1) 校验指定句柄对应的投射物是否仍然存活。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(ProjectileHandle handle)
    {
        var idx = handle.Index;
        return !handle.IsNull &&
               (uint)idx < (uint)_highWaterMark &&
               _slots[idx].Alive &&
               _slots[idx].Version == handle.Version;
    }

    /// <summary>
    /// 尝试读取活跃投射物/法阵的当前状态快照。
    /// </summary>
    public bool TryGetSnapshot(ProjectileHandle handle, out ProjectileSnapshot snapshot)
    {
        if (!IsAlive(handle))
        {
            snapshot = default;
            return false;
        }

        snapshot = BuildSnapshot(handle.Index, in _slots[handle.Index], _slots[handle.Index].Position);
        return true;
    }

    /// <summary>
    /// 主动销毁并回收指定句柄对应的投射物或法阵。
    /// </summary>
    public bool TryDespawn(ProjectileHandle handle, long nowMs = 0, IProjectileCallbacks? callbacks = null)
    {
        if (!IsAlive(handle)) return false;
        DespawnSlot(handle.Index, ProjectileDespawnReason.ExplicitDespawn, nowMs, callbacks);
        return true;
    }

    /// <summary>
    /// 清空全部活跃投射物并归还所有槽位（不触发消散回调，常用于场景重置）。
    /// </summary>
    public void Clear()
    {
        _freeIndices.Clear();
        for (var i = _highWaterMark - 1; i >= 0; i--)
        {
            if (_slots[i].Alive)
            {
                _slots[i].Alive = false;
                _slots[i].Deduplicator?.Clear();
            }
            _freeIndices.Push(i);
        }

        _activeCount = 0;
    }

    /// <summary>
    /// 在 <see cref="EcsSceneInstance"/> 上推进一帧全部投射物与地面法阵的运动、碰撞与脉动结算。
    /// </summary>
    public void StepScene(
        EcsSceneInstance scene,
        long nowMs,
        float deltaSeconds,
        IProjectileCallbacks callbacks,
        float defaultBodyRadius = 0f)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var inspector = new EcsTargetInspector(scene, defaultBodyRadius);
        Step(nowMs, deltaSeconds, scene.Aoi, ref inspector, callbacks);
    }

    /// <summary>
    /// 推进一帧全部活跃投射物与地面法阵的状态机与几何碰撞结算（稳态 0 字节堆分配）。
    /// </summary>
    public void Step<TInspector>(
        long nowMs,
        float deltaSeconds,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        ArgumentNullException.ThrowIfNull(aoi);
        ArgumentNullException.ThrowIfNull(callbacks);
        if (_activeCount == 0) return;

        var currentStep = ++_stepCounter;
        var dt = MathF.Max(0f, deltaSeconds);
        var bound = _highWaterMark;

        for (var i = 0; i < bound; i++)
        {
            if (i >= _slots.Length || !_slots[i].Alive) continue;
            // 同帧内由回调分裂新生成的子投射物留到下一帧开始推进，避免同帧级联分裂失控
            if (_slots[i].SpawnStepNumber == currentStep) continue;

            var version = _slots[i].Version;
            var archetype = _slots[i].Spec.Archetype;
            if (_slots[i].ConvertedToLinear)
            {
                archetype = ProjectileArchetype.Linear;
            }

            switch (archetype)
            {
                case ProjectileArchetype.Linear:
                    StepLinearSlot(i, version, nowMs, dt, aoi, ref inspector, callbacks);
                    break;

                case ProjectileArchetype.Homing:
                    StepHomingSlot(i, version, nowMs, dt, aoi, ref inspector, callbacks);
                    break;

                case ProjectileArchetype.Boomerang:
                    StepBoomerangSlot(i, version, nowMs, dt, aoi, ref inspector, callbacks);
                    break;

                case ProjectileArchetype.GroundZone:
                    StepGroundZoneSlot(i, version, nowMs, dt, aoi, ref inspector, callbacks);
                    break;
            }
        }
    }

    private void StepLinearSlot<TInspector>(
        int idx,
        int version,
        long nowMs,
        float dt,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        ref var slot = ref _slots[idx];
        var spec = slot.Spec;
        var prevPos = slot.Position;
        var dir = slot.Direction;

        var stepDist = MathF.Max(0f, spec.Speed * dt);
        var hitMaxDist = false;
        if (spec.MaxDistance > 0f && slot.DistanceTraveled + stepDist >= spec.MaxDistance)
        {
            stepDist = MathF.Max(0f, spec.MaxDistance - slot.DistanceTraveled);
            hitMaxDist = true;
        }

        var nextPos = prevPos + dir * stepDist;
        slot.Position = nextPos;
        slot.DistanceTraveled += stepDist;

        // 执行连续胶囊体扫掠命中并按精确碰撞时间 hitT 顺序触发
        if (!SweepSegmentHits(idx, version, prevPos, nextPos, nowMs, aoi, ref inspector, callbacks))
        {
            return; // 已因达到穿透上限或在回调中提前销毁
        }

        if (hitMaxDist)
        {
            DespawnSlot(idx, ProjectileDespawnReason.MaxDistanceReached, nowMs, callbacks);
            return;
        }

        if (nowMs >= _slots[idx].ExpireMs)
        {
            DespawnSlot(idx, ProjectileDespawnReason.Expired, nowMs, callbacks);
        }
    }

    private void StepHomingSlot<TInspector>(
        int idx,
        int version,
        long nowMs,
        float dt,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        var spec = _slots[idx].Spec;
        var targetKey = spec.HomingTarget;

        var targetValid = targetKey.Kind != EntityKind.Unknown &&
                          aoi.TryGetPosition(targetKey, out var tx, out var ty) &&
                          inspector.TryInspect(targetKey, out var targetInfo) &&
                          (targetInfo.StateTags & spec.ExcludedTags) == 0;

        if (!targetValid)
        {
            if (spec.HomingLostPolicy == HomingLostPolicy.ContinueLinear)
            {
                _slots[idx].ConvertedToLinear = true;
                StepLinearSlot(idx, version, nowMs, dt, aoi, ref inspector, callbacks);
            }
            else
            {
                DespawnSlot(idx, ProjectileDespawnReason.TargetLost, nowMs, callbacks);
            }
            return;
        }

        // 重新读取坐标与元数据用于追踪推进
        aoi.TryGetPosition(targetKey, out var targetX, out var targetY);
        inspector.TryInspect(targetKey, out var info);
        var targetPos = new Vec2(targetX, targetY);
        var prevPos = _slots[idx].Position;
        var toTarget = targetPos - prevPos;
        var dist = toTarget.Length;
        var hitThreshold = MathF.Max(0f, spec.Radius + info.BodyRadius);
        var stepDist = MathF.Max(0f, spec.Speed * dt);

        if (dist <= hitThreshold + stepDist)
        {
            var dir = dist > 1e-6f ? toTarget * (1f / dist) : _slots[idx].Direction;
            _slots[idx].Direction = dir;
            _slots[idx].Position = targetPos;
            _slots[idx].TotalHits++;
            var snap = BuildSnapshot(idx, in _slots[idx], targetPos);
            callbacks.OnProjectileHit(in snap, targetKey, targetPos, nowMs);

            if (!IsSlotStillSame(idx, version)) return;
            DespawnSlot(idx, ProjectileDespawnReason.MaxPierceReached, nowMs, callbacks);
            return;
        }

        var moveDir = toTarget * (1f / dist);
        _slots[idx].Direction = moveDir;
        _slots[idx].Position = prevPos + moveDir * stepDist;
        _slots[idx].DistanceTraveled += stepDist;

        if (nowMs >= _slots[idx].ExpireMs)
        {
            DespawnSlot(idx, ProjectileDespawnReason.Expired, nowMs, callbacks);
        }
    }

    private void StepBoomerangSlot<TInspector>(
        int idx,
        int version,
        long nowMs,
        float dt,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        var spec = _slots[idx].Spec;
        var prevPos = _slots[idx].Position;
        var stepDist = MathF.Max(0f, spec.Speed * dt);

        if (!_slots[idx].IsReturning)
        {
            var maxOut = MathF.Max(1f, spec.MaxDistance);
            var turnAround = false;
            if (_slots[idx].DistanceTraveled + stepDist >= maxOut)
            {
                stepDist = MathF.Max(0f, maxOut - _slots[idx].DistanceTraveled);
                turnAround = true;
            }

            var nextPos = prevPos + _slots[idx].Direction * stepDist;
            _slots[idx].Position = nextPos;
            _slots[idx].DistanceTraveled += stepDist;

            if (!SweepSegmentHits(idx, version, prevPos, nextPos, nowMs, aoi, ref inspector, callbacks))
            {
                return;
            }

            if (turnAround)
            {
                _slots[idx].IsReturning = true;
                if (spec.ResetHitsOnBoomerangReturn)
                {
                    _slots[idx].Deduplicator!.Clear();
                }
            }
        }
        else
        {
            // 折返阶段：追踪施法者实时坐标飞回
            if (!aoi.TryGetPosition(spec.Caster, out var cx, out var cy))
            {
                DespawnSlot(idx, ProjectileDespawnReason.TargetLost, nowMs, callbacks);
                return;
            }

            var casterPos = new Vec2(cx, cy);
            var toCaster = casterPos - prevPos;
            var dist = toCaster.Length;
            var catchRadius = MathF.Max(8f, spec.Radius);

            Vec2 nextPos;
            bool caught;
            if (dist <= catchRadius + stepDist)
            {
                nextPos = casterPos;
                caught = true;
                if (dist > 1e-6f) _slots[idx].Direction = toCaster * (1f / dist);
            }
            else
            {
                var returnDir = toCaster * (1f / dist);
                _slots[idx].Direction = returnDir;
                nextPos = prevPos + returnDir * stepDist;
                caught = false;
            }

            _slots[idx].Position = nextPos;
            if (!SweepSegmentHits(idx, version, prevPos, nextPos, nowMs, aoi, ref inspector, callbacks))
            {
                return;
            }

            if (caught)
            {
                DespawnSlot(idx, ProjectileDespawnReason.ReturnedToCaster, nowMs, callbacks);
                return;
            }
        }

        if (IsSlotStillSame(idx, version) && nowMs >= _slots[idx].ExpireMs)
        {
            DespawnSlot(idx, ProjectileDespawnReason.Expired, nowMs, callbacks);
        }
    }

    private void StepGroundZoneSlot<TInspector>(
        int idx,
        int version,
        long nowMs,
        float dt,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        var spec = _slots[idx].Spec;
        if (spec.Speed > 0f && dt > 0f)
        {
            _slots[idx].Position = _slots[idx].Position + _slots[idx].Direction * (spec.Speed * dt);
        }

        // 在到期时刻（含最后一跳）结算所有已到达的法阵脉动
        var tickLimit = Math.Min(nowMs, _slots[idx].ExpireMs);
        const int maxCatchUpPulses = 64;
        var catchUpBudget = maxCatchUpPulses;
        while (_slots[idx].NextZoneTickMs <= tickLimit && catchUpBudget-- > 0)
        {
            var pulseMs = _slots[idx].NextZoneTickMs;
            if (spec.TickIntervalMs > 0)
            {
                _slots[idx].NextZoneTickMs += spec.TickIntervalMs;
            }
            else
            {
                _slots[idx].NextZoneTickMs = long.MaxValue;
            }

            if (!ExecuteZonePulse(idx, version, pulseMs, aoi, ref inspector, callbacks))
            {
                return; // 已因达到总穿透命中数或在回调中被销毁
            }

            // 单次延迟爆发型法阵（如预警陨石/地雷，TickIntervalMs <= 0）爆发一次后立即功成身退
            if (spec.TickIntervalMs <= 0)
            {
                DespawnSlot(idx, ProjectileDespawnReason.Expired, nowMs, callbacks);
                return;
            }
        }

        if (IsSlotStillSame(idx, version) &&
            _slots[idx].NextZoneTickMs <= tickLimit &&
            spec.TickIntervalMs > 0)
        {
            _slots[idx].NextZoneTickMs = tickLimit + spec.TickIntervalMs;
        }

        if (IsSlotStillSame(idx, version) && nowMs >= _slots[idx].ExpireMs)
        {
            DespawnSlot(idx, ProjectileDespawnReason.Expired, nowMs, callbacks);
        }
    }

    private bool ExecuteZonePulse<TInspector>(
        int idx,
        int version,
        long pulseMs,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        var spec = _slots[idx].Spec;
        var pos = _slots[idx].Position;
        var dir = _slots[idx].Direction;

        var area = spec.ZoneShape switch
        {
            TargetAreaKind.Ring => TargetArea.FromRing(pos, spec.SecondaryDimension, spec.Radius),
            TargetAreaKind.Obb => TargetArea.FromObb(new Obb2D(
                pos,
                dir,
                MathF.Max(1f, spec.TertiaryDimension * 0.5f),
                MathF.Max(1f, spec.SecondaryDimension * 0.5f))),
            TargetAreaKind.Sector => TargetArea.FromSector(
                pos,
                dir,
                spec.Radius,
                spec.TertiaryDimension > 0f ? spec.TertiaryDimension : MathF.PI * 0.25f),
            _ => TargetArea.FromCircle(pos, spec.Radius),
        };

        var filter = new TargetFilter
        {
            Caster = spec.Caster,
            CasterFaction = spec.CasterFaction,
            Relation = spec.TargetRelation,
            AllowedKinds = spec.AllowedKinds,
            ExcludedTags = spec.ExcludedTags,
            SortMode = TargetSortMode.NearestFirst,
            MaxBodyRadiusPadding = spec.MaxTargetBodyRadiusPadding,
        };

        var cap = Math.Clamp(spec.MaxTargetsPerStep, 1, StackHitBufferSize);
        Span<TargetHit> hits = stackalloc TargetHit[cap];
        var count = SpatialTargetQuery.Query(aoi, in area, in filter, ref inspector, hits);

        for (var h = 0; h < count; h++)
        {
            var target = hits[h];
            // GroundZone 若配置了 RehitIntervalMs > 0 则受间隔节流；若为 0 则每次脉动独立结算（法阵自身已由 TickIntervalMs 节流）
            if (spec.RehitIntervalMs > 0 &&
                !_slots[idx].Deduplicator!.TryRecordHit(target.Key, pulseMs, spec.RehitIntervalMs))
            {
                continue;
            }

            _slots[idx].TotalHits++;
            var snap = BuildSnapshot(idx, in _slots[idx], pos);
            callbacks.OnProjectileHit(in snap, target.Key, target.Position, pulseMs);

            if (!IsSlotStillSame(idx, version))
            {
                return false;
            }

            if (spec.MaxPierceCount > 0 && _slots[idx].TotalHits >= spec.MaxPierceCount)
            {
                DespawnSlot(idx, ProjectileDespawnReason.MaxPierceReached, pulseMs, callbacks);
                return false;
            }
        }

        return true;
    }

    private bool SweepSegmentHits<TInspector>(
        int idx,
        int version,
        Vec2 prevPos,
        Vec2 nextPos,
        long nowMs,
        DualRingGridAoi aoi,
        ref TInspector inspector,
        IProjectileCallbacks callbacks)
        where TInspector : struct, ITargetCandidateInspector
    {
        var spec = _slots[idx].Spec;
        var area = TargetArea.FromCapsule(prevPos, nextPos, spec.Radius);
        var filter = new TargetFilter
        {
            Caster = spec.Caster,
            CasterFaction = spec.CasterFaction,
            Relation = spec.TargetRelation,
            AllowedKinds = spec.AllowedKinds,
            ExcludedTags = spec.ExcludedTags,
            SortMode = TargetSortMode.NearestFirst,
            MaxBodyRadiusPadding = spec.MaxTargetBodyRadiusPadding,
        };

        var cap = Math.Clamp(spec.MaxTargetsPerStep, 1, StackHitBufferSize);
        Span<TargetHit> candidates = stackalloc TargetHit[cap];
        var count = SpatialTargetQuery.Query(aoi, in area, in filter, ref inspector, candidates);
        if (count == 0) return true;

        // 计算每个候选目标在扫掠线段上的精确首次碰撞时间 hitT ∈ [0, 1]，按碰撞先后顺序排序
        var seg = new Segment2D(prevPos, nextPos);
        var segVec = nextPos - prevPos;
        var segLenSq = segVec.LengthSquared;
        Span<SweptImpact> impacts = stackalloc SweptImpact[count];
        var impactCount = 0;

        for (var c = 0; c < count; c++)
        {
            var cand = candidates[c];
            var bodyR = inspector.TryInspect(cand.Key, out var info) ? info.BodyRadius : 0f;
            var expanded = new Circle2D(cand.Position, MathF.Max(0f, spec.Radius + bodyR));
            if (!seg.IntersectsCircle(expanded, out var hitT))
            {
                hitT = segLenSq > 1e-12f
                    ? Math.Clamp(Vec2.Dot(cand.Position - prevPos, segVec) / segLenSq, 0f, 1f)
                    : 0f;
            }

            // 原地按 (hitT, DistanceSq) 升序插入
            var impact = new SweptImpact(cand.Key, cand.Position, hitT, cand.DistanceSq);
            var pos = impactCount++;
            while (pos > 0 && (impact.HitT < impacts[pos - 1].HitT ||
                   (MathF.Abs(impact.HitT - impacts[pos - 1].HitT) <= 1e-5f && impact.DistSq < impacts[pos - 1].DistSq)))
            {
                impacts[pos] = impacts[pos - 1];
                pos--;
            }
            impacts[pos] = impact;
        }

        var delta = nextPos - prevPos;
        for (var k = 0; k < impactCount; k++)
        {
            var imp = impacts[k];
            if (!_slots[idx].Deduplicator!.TryRecordHit(imp.Target, nowMs, spec.RehitIntervalMs))
            {
                continue;
            }

            var impactPoint = prevPos + delta * imp.HitT;
            _slots[idx].TotalHits++;

            if (spec.MaxPierceCount > 0 && _slots[idx].TotalHits >= spec.MaxPierceCount)
            {
                // 已达最大穿透上限：将弹道最终坐标定格在精确碰撞点
                _slots[idx].Position = impactPoint;
            }

            var snap = BuildSnapshot(idx, in _slots[idx], impactPoint);
            callbacks.OnProjectileHit(in snap, imp.Target, imp.TargetPos, nowMs);

            if (!IsSlotStillSame(idx, version))
            {
                return false;
            }

            if (spec.MaxPierceCount > 0 && _slots[idx].TotalHits >= spec.MaxPierceCount)
            {
                DespawnSlot(idx, ProjectileDespawnReason.MaxPierceReached, nowMs, callbacks);
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSlotStillSame(int idx, int expectedVersion) =>
        (uint)idx < (uint)_slots.Length && _slots[idx].Alive && _slots[idx].Version == expectedVersion;

    private void DespawnSlot(int idx, ProjectileDespawnReason reason, long nowMs, IProjectileCallbacks? callbacks)
    {
        if (!_slots[idx].Alive) return;

        var snap = BuildSnapshot(idx, in _slots[idx], _slots[idx].Position);
        _slots[idx].Alive = false;
        _slots[idx].Deduplicator?.Clear();
        _activeCount--;
        _freeIndices.Push(idx);

        callbacks?.OnProjectileDespawned(in snap, reason, nowMs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ProjectileSnapshot BuildSnapshot(int idx, in Slot slot, Vec2 position) =>
        new()
        {
            Handle = new ProjectileHandle(idx, slot.Version),
            SkillId = slot.Spec.SkillId,
            Archetype = slot.ConvertedToLinear ? ProjectileArchetype.Linear : slot.Spec.Archetype,
            Caster = slot.Spec.Caster,
            CasterFaction = slot.Spec.CasterFaction,
            Position = position,
            Direction = slot.Direction,
            TotalHitCount = slot.TotalHits,
            IsReturning = slot.IsReturning,
            UserPayload = slot.Spec.UserPayload,
        };
}
