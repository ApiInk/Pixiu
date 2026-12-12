using System.Runtime.CompilerServices;
using Pixiu.Algorithms.Geometry;
using Pixiu.AOI;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Ecs;

namespace Pixiu.Combat.Core;

/// <summary>
/// 按位组合的 AOI 实体类别掩码，用于在空间选怪热循环中以单条位运算指令完成实体种类过滤。
/// </summary>
[Flags]
public enum EntityKindMask : ushort
{
    /// <summary>不匹配任何实体。</summary>
    None = 0,
    /// <summary>玩家角色实体。</summary>
    Player = 1 << (int)EntityKind.Player,
    /// <summary>怪物实体。</summary>
    Monster = 1 << (int)EntityKind.Monster,
    /// <summary>非玩家角色（NPC）实体。</summary>
    Npc = 1 << (int)EntityKind.Npc,
    /// <summary>摆摊/商店实体。</summary>
    Stall = 1 << (int)EntityKind.Stall,
    /// <summary>地面掉落物实体。</summary>
    Drop = 1 << (int)EntityKind.Drop,
    /// <summary>投射物/弹道实体。</summary>
    Projectile = 1 << (int)EntityKind.Projectile,
    /// <summary>建筑或场景可破坏结构实体。</summary>
    Structure = 1 << (int)EntityKind.Structure,
    /// <summary>常见可受击战斗单位集合（玩家 | 怪物 | 建筑）。</summary>
    Combatants = Player | Monster | Structure,
    /// <summary>匹配全部实体类别。</summary>
    All = 0xFFFF,
}

/// <summary>
/// 施法者与候选目标之间的阵营与身份关系过滤策略。
/// </summary>
public enum TargetRelation : byte
{
    /// <summary>仅选择敌对阵营目标（排除自身，且 <c>CandidateFaction != CasterFaction</c>）。</summary>
    Hostile = 0,

    /// <summary>选择友方阵营目标（包含施法者自身，且 <c>CandidateFaction == CasterFaction</c>）。</summary>
    FriendlyIncludeSelf = 1,

    /// <summary>选择除自身以外的友方阵营目标（排除自身，且 <c>CandidateFaction == CasterFaction</c>）。</summary>
    FriendlyExcludeSelf = 2,

    /// <summary>选择除施法者自身以外的任意阵营目标。</summary>
    AllExceptSelf = 3,

    /// <summary>选择包含施法者自身在内的任意阵营目标。</summary>
    AllIncludingSelf = 4,

    /// <summary>仅选择施法者自身。</summary>
    SelfOnly = 5,
}

/// <summary>
/// 当空间区域内候选目标数超过输出缓冲区上限（<c>MaxTargets</c>）或需要确定性优先级时的排序截断模式。
/// </summary>
public enum TargetSortMode : byte
{
    /// <summary>不排序，收集满输出 <see cref="Span{T}"/> 容量即刻提前停止网格扫描（吞吐最高）。</summary>
    Unsorted = 0,

    /// <summary>按距离 <see cref="TargetArea.ReferenceOrigin"/> 由近到远排序并精确保留最近的 <c>K</c> 个目标（顺劈、闪电链首选）。</summary>
    NearestFirst = 1,

    /// <summary>按距离 <see cref="TargetArea.ReferenceOrigin"/> 由远到近排序并保留最远的 <c>K</c> 个目标（远程狙击、切后排冲锋）。</summary>
    FarthestFirst = 2,

    /// <summary>按当前绝对生命值（<c>Hp</c>）由低到高排序（收割残血目标）。</summary>
    LowestHpFirst = 3,

    /// <summary>按当前生命值百分比（<c>Hp / MaxHp</c>）由低到高精确整数交叉相乘排序（智能群体治疗优先奶残血友军）。</summary>
    LowestHpRatioFirst = 4,
}

/// <summary>
/// 技能空间判定几何形状枚举。
/// </summary>
public enum TargetAreaKind : byte
{
    /// <summary>圆形范围（<see cref="Circle2D"/>）。</summary>
    Circle = 0,
    /// <summary>环形/甜甜圈范围（内圈安全盲区 + 外圈命中环）。</summary>
    Ring = 1,
    /// <summary>扇形/锥形范围（<see cref="Sector2D"/>）。</summary>
    Sector = 2,
    /// <summary>定向矩形包围盒（<see cref="Obb2D"/>，如激光束、刀光矩形框）。</summary>
    Obb = 3,
    /// <summary>胶囊体扫掠区域（<see cref="Capsule2D"/>，如冲锋路径或宽幅弹道）。</summary>
    Capsule = 4,
}

/// <summary>
/// 零堆分配的多态二维技能判定区域联合值类型（Tagged Union Struct），统一封装粗筛包围盒计算与圆形受击体精确相交判定。
/// </summary>
public readonly struct TargetArea
{
    /// <summary>获取当前判定区域的几何类型。</summary>
    public TargetAreaKind Kind { get; }

    /// <summary>获取用于距离排序计算（<see cref="TargetSortMode.NearestFirst"/> / <see cref="TargetSortMode.FarthestFirst"/>）的参考原点。</summary>
    public Vec2 ReferenceOrigin { get; }

    private readonly Circle2D _circle;
    private readonly float _innerRadius;
    private readonly Sector2D _sector;
    private readonly Obb2D _obb;
    private readonly Capsule2D _capsule;

    private TargetArea(
        TargetAreaKind kind,
        Vec2 referenceOrigin,
        Circle2D circle = default,
        float innerRadius = 0f,
        Sector2D sector = default,
        Obb2D obb = default,
        Capsule2D capsule = default)
    {
        Kind = kind;
        ReferenceOrigin = referenceOrigin;
        _circle = circle;
        _innerRadius = innerRadius;
        _sector = sector;
        _obb = obb;
        _capsule = capsule;
    }

    /// <summary>构造圆形技能判定区域。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromCircle(Vec2 center, float radius) =>
        new(TargetAreaKind.Circle, center, circle: new Circle2D(center, MathF.Max(0f, radius)));

    /// <summary>构造环形（甜甜圈）技能判定区域：命中距离位于 <c>[innerRadius, outerRadius]</c> 环带内的圆形受击体。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromRing(Vec2 center, float innerRadius, float outerRadius)
    {
        var inner = MathF.Max(0f, innerRadius);
        var outer = MathF.Max(inner, outerRadius);
        return new TargetArea(TargetAreaKind.Ring, center, circle: new Circle2D(center, outer), innerRadius: inner);
    }

    /// <summary>构造 2D 扇形（锥形）技能判定区域。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromSector(Vec2 origin, Vec2 direction, float radius, float halfAngleRadians) =>
        new(TargetAreaKind.Sector, origin, sector: new Sector2D(origin, direction, radius, halfAngleRadians));

    /// <summary>由已构造的 <see cref="Obb2D"/> 构造定向矩形判定区域。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromObb(in Obb2D obb, Vec2? referenceOrigin = null) =>
        new(TargetAreaKind.Obb, referenceOrigin ?? obb.Center, obb: obb);

    /// <summary>快捷构造“从施法起点沿朝向延伸的矩形激光/剑气光束”，距离排序参考点自动锚定在施法起点 <paramref name="origin"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromBeam(Vec2 origin, Vec2 forwardDirection, float length, float width) =>
        new(TargetAreaKind.Obb, origin, obb: Obb2D.FromOriginForward(origin, forwardDirection, length, width));

    /// <summary>构造胶囊体扫掠判定区域，距离排序参考点自动锚定在线段起点 <paramref name="start"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TargetArea FromCapsule(Vec2 start, Vec2 end, float radius) =>
        new(TargetAreaKind.Capsule, start, capsule: new Capsule2D(start, end, MathF.Max(0f, radius)));

    /// <summary>
    /// 计算包含目标最大可能体型半径余量 <paramref name="maxTargetBodyRadius"/> 的紧凑轴对齐包围盒（AABB），用于驱动 AOI 稀疏网格粗筛。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Aabb2D ComputeBoundingBox(float maxTargetBodyRadius = 0f)
    {
        var pad = MathF.Max(0f, maxTargetBodyRadius);
        switch (Kind)
        {
            case TargetAreaKind.Circle:
            case TargetAreaKind.Ring:
            {
                var r = _circle.Radius + pad;
                return new Aabb2D(
                    new Vec2(_circle.Center.X - r, _circle.Center.Y - r),
                    new Vec2(_circle.Center.X + r, _circle.Center.Y + r));
            }

            case TargetAreaKind.Sector:
            {
                var r = _sector.Radius + pad;
                return new Aabb2D(
                    new Vec2(_sector.Origin.X - r, _sector.Origin.Y - r),
                    new Vec2(_sector.Origin.X + r, _sector.Origin.Y + r));
            }

            case TargetAreaKind.Obb:
            {
                var extX = _obb.HalfLength * MathF.Abs(_obb.AxisX.X) + _obb.HalfWidth * MathF.Abs(_obb.AxisY.X) + pad;
                var extY = _obb.HalfLength * MathF.Abs(_obb.AxisX.Y) + _obb.HalfWidth * MathF.Abs(_obb.AxisY.Y) + pad;
                return new Aabb2D(
                    new Vec2(_obb.Center.X - extX, _obb.Center.Y - extY),
                    new Vec2(_obb.Center.X + extX, _obb.Center.Y + extY));
            }

            case TargetAreaKind.Capsule:
            {
                var r = _capsule.Radius + pad;
                var minX = MathF.Min(_capsule.Start.X, _capsule.End.X) - r;
                var minY = MathF.Min(_capsule.Start.Y, _capsule.End.Y) - r;
                var maxX = MathF.Max(_capsule.Start.X, _capsule.End.X) + r;
                var maxY = MathF.Max(_capsule.Start.Y, _capsule.End.Y) + r;
                return new Aabb2D(new Vec2(minX, minY), new Vec2(maxX, maxY));
            }

            default:
                return new Aabb2D(ReferenceOrigin, ReferenceOrigin);
        }
    }

    /// <summary>
    /// 精确判定圆心位于 <paramref name="targetPos"/>、受击半径为 <paramref name="targetBodyRadius"/> 的目标是否与当前技能区域相交。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Intersects(Vec2 targetPos, float targetBodyRadius)
    {
        var targetCircle = new Circle2D(targetPos, MathF.Max(0f, targetBodyRadius));
        switch (Kind)
        {
            case TargetAreaKind.Circle:
                return _circle.Intersects(targetCircle);

            case TargetAreaKind.Ring:
            {
                if (!_circle.Intersects(targetCircle)) return false;
                var safeInner = _innerRadius - targetCircle.Radius;
                if (safeInner <= 0f) return true;
                // 若整个目标圆完全缩在内圈盲区内部（dist + targetRadius < innerRadius），则免伤不命中
                return Vec2.DistanceSquared(_circle.Center, targetPos) >= safeInner * safeInner;
            }

            case TargetAreaKind.Sector:
                return _sector.IntersectsCircle(targetCircle);

            case TargetAreaKind.Obb:
                return _obb.IntersectsCircle(targetCircle);

            case TargetAreaKind.Capsule:
                return _capsule.IntersectsCircle(targetCircle);

            default:
                return false;
        }
    }
}

/// <summary>
/// 空间目标筛选与排序规则结构体（纯值类型，带开箱即用的安全默认掩码）。
/// </summary>
public readonly struct TargetFilter
{
    /// <summary>获取施法者或查询发起者实体主键。</summary>
    public AoiEntityKey Caster { get; init; }

    /// <summary>获取施法者所属阵营编号。</summary>
    public int CasterFaction { get; init; }

    /// <summary>获取阵营与自身关系过滤模式（默认 <see cref="TargetRelation.Hostile"/> 仅命中敌方）。</summary>
    public TargetRelation Relation { get; init; } = TargetRelation.Hostile;

    /// <summary>获取允许命中的实体类别位掩码（默认 <see cref="EntityKindMask.Combatants"/>：玩家、怪物与建筑）。</summary>
    public EntityKindMask AllowedKinds { get; init; } = EntityKindMask.Combatants;

    /// <summary>获取一旦携带即排除在外的状态位掩码（默认排除 <see cref="StateTagFlags.Dead"/> 与 <see cref="StateTagFlags.Untargetable"/>）。</summary>
    public StateTagFlags ExcludedTags { get; init; } = StateTagFlags.Dead | StateTagFlags.Untargetable;

    /// <summary>获取目标必须同时具备的状态位掩码（默认 <see cref="StateTagFlags.None"/>；例如复活技能可设为 <see cref="StateTagFlags.Dead"/>）。</summary>
    public StateTagFlags RequiredTags { get; init; } = StateTagFlags.None;

    /// <summary>获取结果排序与超限截断策略（默认 <see cref="TargetSortMode.NearestFirst"/> 优先保留最近目标）。</summary>
    public TargetSortMode SortMode { get; init; } = TargetSortMode.NearestFirst;

    /// <summary>获取粗筛 AABB 外扩的最大目标受击半径余量（世界单位，默认 64f，确保大体型 Boss 圆心在盒外但边缘擦边时绝不漏检）。</summary>
    public float MaxBodyRadiusPadding { get; init; } = 64f;

    /// <summary>构造带默认敌对战斗过滤规则的筛选器。</summary>
    public TargetFilter()
    {
    }
}

/// <summary>
/// 由 <see cref="ITargetCandidateInspector"/> 提供的候选实体战斗元数据快照。
/// </summary>
public readonly struct TargetCandidateInfo
{
    /// <summary>获取实体的圆形受击体半径（世界单位，0 表示按质点判定）。</summary>
    public float BodyRadius { get; init; }
    /// <summary>获取实体所属阵营编号。</summary>
    public int Faction { get; init; }
    /// <summary>获取实体当前生效的完整状态标签位掩码。</summary>
    public StateTagFlags StateTags { get; init; }
    /// <summary>获取实体当前生命值。</summary>
    public int Hp { get; init; }
    /// <summary>获取实体最大生命值。</summary>
    public int MaxHp { get; init; }
}

/// <summary>
/// 零装箱候选目标战斗元数据读取器契约，配合泛型结构体特化将空间几何查询与任意 ECS/OOP 实体存储解耦。
/// </summary>
public interface ITargetCandidateInspector
{
    /// <summary>
    /// 尝试读取指定候选实体的阵营、状态标签、生命值与受击半径；返回 <c>false</c> 表示该实体已销毁或不可参与战斗判定。
    /// </summary>
    bool TryInspect(AoiEntityKey key, out TargetCandidateInfo info);
}

/// <summary>
/// 可选挂载在 ECS 实体上的受击体型半径组件（未挂载时由 <see cref="EcsTargetInspector"/> 回退使用默认受击半径）。
/// </summary>
public struct BodyRadiusComponent
{
    /// <summary>实体的圆形受击碰撞半径（世界单位）。</summary>
    public float Radius;
}

/// <summary>
/// 开箱即用的 <see cref="EcsSceneInstance"/> 零分配候选目标元数据读取器（值类型结构体）。
/// </summary>
public readonly struct EcsTargetInspector : ITargetCandidateInspector
{
    private readonly EcsSceneInstance _scene;
    private readonly ComponentPool<EntityIdentityComponent> _identityPool;
    private readonly ComponentPool<StateTagComponent> _statePool;
    private readonly ComponentPool<VitalComponent> _vitalPool;
    private readonly ComponentPool<BodyRadiusComponent> _radiusPool;
    private readonly ComponentPool<CombatProfileComponent> _profilePool;
    private readonly float _defaultBodyRadius;

    /// <summary>
    /// 绑定指定 ECS 场景实例构造读取器（预先缓存各 Sparse-Set 组件池引用，使单次候选检验达到纯数组索引级速度）。
    /// </summary>
    public EcsTargetInspector(EcsSceneInstance scene, float defaultBodyRadius = 0f)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _scene = scene;
        var world = scene.World;
        _identityPool = world.GetPool<EntityIdentityComponent>();
        _statePool = world.GetPool<StateTagComponent>();
        _vitalPool = world.GetPool<VitalComponent>();
        _radiusPool = world.GetPool<BodyRadiusComponent>();
        _profilePool = world.GetPool<CombatProfileComponent>();
        _defaultBodyRadius = MathF.Max(0f, defaultBodyRadius);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryInspect(AoiEntityKey key, out TargetCandidateInfo info)
    {
        var entity = _scene.ResolveEntity(key);
        if (entity.IsNull)
        {
            info = default;
            return false;
        }

        var faction = _identityPool.Has(entity) ? _identityPool.Get(entity).Faction : 0;
        var tags = _statePool.Has(entity) ? _statePool.Get(entity).Combined : StateTagFlags.None;
        if (_profilePool.Has(entity))
        {
            tags |= _profilePool.Get(entity).AbilityTimeline.ActiveCastingTags;
        }

        int hp = 0, maxHp = 0;
        if (_vitalPool.Has(entity))
        {
            ref var vital = ref _vitalPool.Get(entity);
            hp = vital.Hp;
            maxHp = vital.MaxHp;
        }

        var radius = _radiusPool.Has(entity) ? _radiusPool.Get(entity).Radius : _defaultBodyRadius;

        info = new TargetCandidateInfo
        {
            BodyRadius = radius,
            Faction = faction,
            StateTags = tags,
            Hp = hp,
            MaxHp = maxHp,
        };
        return true;
    }
}

/// <summary>
/// 空间选怪管线的单个命中目标结果值类型。
/// </summary>
/// <param name="Key">命中的目标实体复合主键。</param>
/// <param name="Position">目标命中时刻的世界坐标。</param>
/// <param name="DistanceSq">目标坐标到 <see cref="TargetArea.ReferenceOrigin"/> 的欧氏距离平方。</param>
/// <param name="Hp">目标命中时刻的生命值快照。</param>
/// <param name="MaxHp">目标命中时刻的最大生命值快照。</param>
public readonly record struct TargetHit(
    AoiEntityKey Key,
    Vec2 Position,
    float DistanceSq,
    int Hp = 0,
    int MaxHp = 0);

/// <summary>
/// AOI 稀疏网格粗筛 + <see cref="Pixiu.Algorithms.Geometry"/> 精确几何相交 + 状态标签/阵营过滤 + Top-K 原地排序的零 GC 空间选怪管线。
/// </summary>
/// <remarks>
/// 全链路基于泛型值类型特化与调用方提供的栈/缓冲区 <see cref="Span{T}"/>（如 <c>stackalloc TargetHit[16]</c>），
/// 即使在 1000+ 同屏实体场景中筛选最近 5 个扇形命中目标，亦保证 <b>0 字节堆内存分配</b>。
/// </remarks>
public static class SpatialTargetQuery
{
    /// <summary>
    /// 判断实体类别是否包含在掩码中。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Matches(this EntityKindMask mask, EntityKind kind) =>
        ((uint)mask & (1u << (int)kind)) != 0;

    /// <summary>
    /// 在 <see cref="EcsSceneInstance"/> 场景上直接执行一行式零 GC 空间目标查询。
    /// </summary>
    /// <param name="scene">目标 ECS 场景实例。</param>
    /// <param name="area">技能二维几何判定区域。</param>
    /// <param name="filter">阵营、类别、状态标签与排序过滤规则。</param>
    /// <param name="output">接收命中目标的输出切片（切片长度即为最大返回目标数上限 <c>MaxTargets</c>）。</param>
    /// <param name="defaultBodyRadius">未挂载 <see cref="BodyRadiusComponent"/> 实体的默认受击半径。</param>
    /// <returns>实际写入 <paramref name="output"/> 的命中目标数量（<c>0 .. output.Length</c>）。</returns>
    public static int QueryScene(
        EcsSceneInstance scene,
        in TargetArea area,
        in TargetFilter filter,
        Span<TargetHit> output,
        float defaultBodyRadius = 0f)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var inspector = new EcsTargetInspector(scene, defaultBodyRadius);
        return Query(scene.Aoi, in area, in filter, ref inspector, output);
    }

    /// <summary>
    /// 在 <see cref="DualRingGridAoi"/> 上执行通用零 GC 空间目标查询。
    /// </summary>
    /// <typeparam name="TInspector">实现 <see cref="ITargetCandidateInspector"/> 的值类型读取器。</typeparam>
    /// <param name="aoi">双环稀疏网格 AOI 引擎实例。</param>
    /// <param name="area">技能二维几何判定区域。</param>
    /// <param name="filter">阵营、类别、状态标签与排序过滤规则。</param>
    /// <param name="inspector">按引用传递的实体战斗元数据读取器。</param>
    /// <param name="output">接收命中目标的输出切片（切片长度即为最大命中目标数上限 <c>MaxTargets</c>）。</param>
    /// <returns>实际写入 <paramref name="output"/> 的命中目标数量（<c>0 .. output.Length</c>）。</returns>
    public static int Query<TInspector>(
        DualRingGridAoi aoi,
        in TargetArea area,
        in TargetFilter filter,
        ref TInspector inspector,
        Span<TargetHit> output)
        where TInspector : struct, ITargetCandidateInspector
    {
        ArgumentNullException.ThrowIfNull(aoi);
        if (output.IsEmpty) return 0;

        // 特判 SelfOnly：无需扫描 AOI 网格，直接 O(1) 定位自身并执行过滤与几何校验
        if (filter.Relation == TargetRelation.SelfOnly)
        {
            if (filter.Caster.Kind == EntityKind.Unknown ||
                !aoi.TryGetPosition(filter.Caster, out var sx, out var sy))
            {
                return 0;
            }

            var visitorSelf = new SpatialQueryVisitor<TInspector>(in area, in filter, inspector, output);
            visitorSelf.TryAcceptCandidate(filter.Caster, sx, sy);
            inspector = visitorSelf.Inspector;
            return visitorSelf.Count;
        }

        var visitor = new SpatialQueryVisitor<TInspector>(in area, in filter, inspector, output);
        var bbox = area.ComputeBoundingBox(filter.MaxBodyRadiusPadding);
        aoi.ForEachInBox(bbox.Min.X, bbox.Min.Y, bbox.Max.X, bbox.Max.Y, ref visitor);

        // 若施法者自身处于隐身态（IsHiddenFromOthers == true，不在 AOI _entityGrid 中），但筛选关系明确允许包含自身，则补充检验自身一次
        if (filter.Relation is TargetRelation.FriendlyIncludeSelf or TargetRelation.AllIncludingSelf &&
            filter.Caster.Kind != EntityKind.Unknown &&
            aoi.TryGetPosition(filter.Caster, out var cx, out var cy, out var casterHidden) &&
            casterHidden &&
            visitor.Count < output.Length)
        {
            visitor.TryAcceptCandidate(filter.Caster, cx, cy);
        }

        inspector = visitor.Inspector;
        return visitor.Count;
    }

    private ref struct SpatialQueryVisitor<TInspector> : IAoiSpatialVisitor
        where TInspector : struct, ITargetCandidateInspector
    {
        private readonly TargetArea _area;
        private readonly TargetFilter _filter;
        private readonly Span<TargetHit> _output;
        public TInspector Inspector;
        public int Count;

        public SpatialQueryVisitor(
            in TargetArea area,
            in TargetFilter filter,
            in TInspector inspector,
            Span<TargetHit> output)
        {
            _area = area;
            _filter = filter;
            Inspector = inspector;
            _output = output;
            Count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Visit(AoiEntityKey key, float x, float y) => TryAcceptCandidate(key, x, y);

        public bool TryAcceptCandidate(AoiEntityKey key, float x, float y)
        {
            // 1. 实体类别位掩码 O(1) 过滤
            if (!_filter.AllowedKinds.Matches(key.Kind))
            {
                return true;
            }

            // 2. 自身包含/排除预判（免去不必要的组件查询）
            var isSelf = key == _filter.Caster;
            switch (_filter.Relation)
            {
                case TargetRelation.Hostile:
                case TargetRelation.FriendlyExcludeSelf:
                case TargetRelation.AllExceptSelf:
                    if (isSelf) return true;
                    break;
                case TargetRelation.SelfOnly:
                    if (!isSelf) return true;
                    break;
            }

            // 3. 读取目标战斗元数据（阵营、状态标签、血量、体型半径）
            if (!Inspector.TryInspect(key, out var info))
            {
                return true;
            }

            // 4. 阵营关系校验
            switch (_filter.Relation)
            {
                case TargetRelation.Hostile:
                    if (info.Faction == _filter.CasterFaction) return true;
                    break;
                case TargetRelation.FriendlyIncludeSelf:
                case TargetRelation.FriendlyExcludeSelf:
                    if (info.Faction != _filter.CasterFaction) return true;
                    break;
            }

            // 5. 状态标签排除与必选校验
            if ((info.StateTags & _filter.ExcludedTags) != 0)
            {
                return true;
            }

            if (_filter.RequiredTags != StateTagFlags.None &&
                (info.StateTags & _filter.RequiredTags) != _filter.RequiredTags)
            {
                return true;
            }

            // 6. Geometry2D 精确几何相交校验
            var pos = new Vec2(x, y);
            if (!_area.Intersects(pos, info.BodyRadius))
            {
                return true;
            }

            var distSq = Vec2.DistanceSquared(_area.ReferenceOrigin, pos);
            var hit = new TargetHit(key, pos, distSq, info.Hp, info.MaxHp);

            // 7. 写入输出切片：Unsorted 满额即停；其余排序模式执行原地有界 Top-K 插入排序
            if (_filter.SortMode == TargetSortMode.Unsorted)
            {
                _output[Count++] = hit;
                return Count < _output.Length;
            }

            InsertSortedBounded(in hit, _filter.SortMode);
            return true;
        }

        private void InsertSortedBounded(in TargetHit candidate, TargetSortMode mode)
        {
            var cap = _output.Length;
            if (Count == cap && !IsHigherPriority(in candidate, in _output[Count - 1], mode))
            {
                return;
            }

            int insertIdx;
            if (Count < cap)
            {
                insertIdx = Count;
                Count++;
            }
            else
            {
                insertIdx = cap - 1;
            }

            while (insertIdx > 0 && IsHigherPriority(in candidate, in _output[insertIdx - 1], mode))
            {
                _output[insertIdx] = _output[insertIdx - 1];
                insertIdx--;
            }

            _output[insertIdx] = candidate;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsHigherPriority(in TargetHit a, in TargetHit b, TargetSortMode mode)
        {
            switch (mode)
            {
                case TargetSortMode.NearestFirst:
                    return a.DistanceSq < b.DistanceSq;

                case TargetSortMode.FarthestFirst:
                    return a.DistanceSq > b.DistanceSq;

                case TargetSortMode.LowestHpFirst:
                    return a.Hp != b.Hp ? a.Hp < b.Hp : a.DistanceSq < b.DistanceSq;

                case TargetSortMode.LowestHpRatioFirst:
                {
                    var aMax = a.MaxHp > 0 ? a.MaxHp : 1;
                    var bMax = b.MaxHp > 0 ? b.MaxHp : 1;
                    var lhs = (long)Math.Max(0, a.Hp) * bMax;
                    var rhs = (long)Math.Max(0, b.Hp) * aMax;
                    return lhs != rhs ? lhs < rhs : a.DistanceSq < b.DistanceSq;
                }

                default:
                    return false;
            }
        }
    }
}
