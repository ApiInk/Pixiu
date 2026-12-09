using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.Geometry;

/// <summary>
/// 零 GC、值类型二维向量原语（用于服务端技能范围判定、移动碰撞与射线相交计算，无任何客户端引擎依赖）。
/// </summary>
public readonly record struct Vec2(float X, float Y)
{
    /// <summary>零向量 <c>(0, 0)</c>。</summary>
    public static Vec2 Zero => new(0f, 0f);

    /// <summary>X 轴正方向单位向量 <c>(1, 0)</c>。</summary>
    public static Vec2 UnitX => new(1f, 0f);

    /// <summary>Y 轴正方向单位向量 <c>(0, 1)</c>。</summary>
    public static Vec2 UnitY => new(0f, 1f);

    /// <summary>向量长度的平方（避免不必要开方，优先用于距离比较）。</summary>
    public float LengthSquared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => X * X + Y * Y;
    }

    /// <summary>向量欧几里得长度。</summary>
    public float Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => MathF.Sqrt(X * X + Y * Y);
    }

    /// <summary>返回归一化后的单位向量；零向量安全返回 <see cref="UnitX"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vec2 Normalized()
    {
        var lenSq = LengthSquared;
        if (lenSq <= 1e-12f) return UnitX;
        var inv = 1f / MathF.Sqrt(lenSq);
        return new Vec2(X * inv, Y * inv);
    }

    /// <summary>返回逆时针旋转 90 度后的垂直向量 <c>(-Y, X)</c>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vec2 Perpendicular() => new(-Y, X);

    /// <summary>向量点积。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Dot(Vec2 a, Vec2 b) => a.X * b.X + a.Y * b.Y;

    /// <summary>二维向量叉积标量（<c>a.X * b.Y - a.Y * b.X</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Cross(Vec2 a, Vec2 b) => a.X * b.Y - a.Y * b.X;

    /// <summary>两点间欧氏距离的平方。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DistanceSquared(Vec2 a, Vec2 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    /// <summary>由弧度朝向角构造单位方向向量。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 FromAngle(float radians)
    {
        var (sin, cos) = MathF.SinCos(radians);
        return new Vec2(cos, sin);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 operator -(Vec2 v) => new(-v.X, -v.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 operator *(Vec2 v, float s) => new(v.X * s, v.Y * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 operator *(float s, Vec2 v) => new(v.X * s, v.Y * s);
}

/// <summary>
/// 2D 圆形区域原语（常用于实体受击半径、圆形 AOE 技能、光环范围）。
/// </summary>
public readonly record struct Circle2D(Vec2 Center, float Radius)
{
    /// <summary>判断点是否位于圆内或圆周上。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsPoint(Vec2 point) => Vec2.DistanceSquared(Center, point) <= Radius * Radius;

    /// <summary>判断两圆是否相交或相切。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Intersects(Circle2D other)
    {
        var sum = Radius + other.Radius;
        return Vec2.DistanceSquared(Center, other.Center) <= sum * sum;
    }
}

/// <summary>
/// 2D 轴对齐包围盒（AABB），常用于粗筛选、地图安全区与刷怪矩形区域。
/// </summary>
public readonly record struct Aabb2D(Vec2 Min, Vec2 Max)
{
    /// <summary>判断点是否在包围盒内。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsPoint(Vec2 p) =>
        p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y;

    /// <summary>判断两个 AABB 是否相交。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Intersects(Aabb2D other) =>
        Min.X <= other.Max.X && Max.X >= other.Min.X &&
        Min.Y <= other.Max.Y && Max.Y >= other.Min.Y;

    /// <summary>判断 AABB 与圆是否相交（用于圆形受击体与矩形障碍/安全区判定）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IntersectsCircle(Circle2D circle)
    {
        var closestX = Math.Clamp(circle.Center.X, Min.X, Max.X);
        var closestY = Math.Clamp(circle.Center.Y, Min.Y, Max.Y);
        var dx = circle.Center.X - closestX;
        var dy = circle.Center.Y - closestY;
        return dx * dx + dy * dy <= circle.Radius * circle.Radius;
    }
}

/// <summary>
/// 2D 线段与射线几何原语，支持点到线段最近点、线段-线段求交与线段-圆碰撞时间 <c>t</c> 计算。
/// </summary>
public readonly record struct Segment2D(Vec2 Start, Vec2 End)
{
    /// <summary>求空间点 <paramref name="point"/> 到线段上的最近点。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vec2 ClosestPoint(Vec2 point)
    {
        var ab = End - Start;
        var lenSq = ab.LengthSquared;
        if (lenSq <= 1e-12f) return Start;
        var t = Math.Clamp(Vec2.Dot(point - Start, ab) / lenSq, 0f, 1f);
        return Start + ab * t;
    }

    /// <summary>计算点到线段的最短距离平方。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float DistanceSquaredToPoint(Vec2 point) => Vec2.DistanceSquared(ClosestPoint(point), point);

    /// <summary>
    /// 检测线段与圆是否相交，并输出首次命中归一化参数 <paramref name="hitT"/>（<c>0.0 ~ 1.0</c>，用于弹道命中检测）。
    /// </summary>
    public bool IntersectsCircle(Circle2D circle, out float hitT)
    {
        var d = End - Start;
        var f = Start - circle.Center;
        var a = Vec2.Dot(d, d);
        var rSq = circle.Radius * circle.Radius;

        if (a <= 1e-12f)
        {
            hitT = 0f;
            return f.LengthSquared <= rSq;
        }

        // 起点已在圆内
        if (f.LengthSquared <= rSq)
        {
            hitT = 0f;
            return true;
        }

        var b = 2f * Vec2.Dot(f, d);
        var c = Vec2.Dot(f, f) - rSq;
        var disc = b * b - 4f * a * c;
        if (disc < 0f)
        {
            hitT = 0f;
            return false;
        }

        var sqrtDisc = MathF.Sqrt(disc);
        var t1 = (-b - sqrtDisc) / (2f * a);
        if (t1 is >= 0f and <= 1f)
        {
            hitT = t1;
            return true;
        }

        var t2 = (-b + sqrtDisc) / (2f * a);
        if (t2 is >= 0f and <= 1f)
        {
            hitT = t2;
            return true;
        }

        hitT = 0f;
        return false;
    }

    /// <summary>检测两条线段是否相交，并输出精确交点坐标。</summary>
    public bool IntersectsSegment(Segment2D other, out Vec2 intersection)
    {
        var r = End - Start;
        var s = other.End - other.Start;
        var denom = Vec2.Cross(r, s);
        var qp = other.Start - Start;

        if (MathF.Abs(denom) <= 1e-8f)
        {
            intersection = default;
            return false;
        }

        var t = Vec2.Cross(qp, s) / denom;
        var u = Vec2.Cross(qp, r) / denom;
        if (t is >= 0f and <= 1f && u is >= 0f and <= 1f)
        {
            intersection = Start + r * t;
            return true;
        }

        intersection = default;
        return false;
    }
}

/// <summary>
/// 2D 扇形（技能锥形 AOE）原语，支持点命中与精确圆形受击体相交判定（包含边缘射线擦边命中）。
/// </summary>
public readonly struct Sector2D
{
    /// <summary>扇形顶点（施法者位置）。</summary>
    public Vec2 Origin { get; }

    /// <summary>归一化后的扇形中心朝向单位向量。</summary>
    public Vec2 Direction { get; }

    /// <summary>扇形半径（技能射程）。</summary>
    public float Radius { get; }

    /// <summary>半张角弧度值（例如 90 度扇形的半张角为 <c>PI / 4</c>）。</summary>
    public float HalfAngleRadians { get; }

    private readonly float _cosHalfAngle;
    private readonly float _sinHalfAngle;

    /// <summary>
    /// 构造 2D 扇形区域（自动归一化朝向向量并预计算三角函数常量）。
    /// </summary>
    /// <param name="origin">扇形原点。</param>
    /// <param name="direction">扇形朝向向量。</param>
    /// <param name="radius">扇形半径。</param>
    /// <param name="halfAngleRadians">半张角（弧度，<c>0 ~ PI</c>）。</param>
    public Sector2D(Vec2 origin, Vec2 direction, float radius, float halfAngleRadians)
    {
        Origin = origin;
        Direction = direction.Normalized();
        Radius = MathF.Max(0f, radius);
        HalfAngleRadians = Math.Clamp(halfAngleRadians, 0f, MathF.PI);
        (_sinHalfAngle, _cosHalfAngle) = MathF.SinCos(HalfAngleRadians);
    }

    /// <summary>判断单个点是否落在扇形区域内。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsPoint(Vec2 point)
    {
        var rel = point - Origin;
        var distSq = rel.LengthSquared;
        if (distSq > Radius * Radius) return false;
        if (distSq <= 1e-10f) return true;

        var dot = Vec2.Dot(rel, Direction);
        if (_cosHalfAngle >= 0f)
        {
            return dot >= 0f && dot * dot >= distSq * _cosHalfAngle * _cosHalfAngle;
        }

        // 钝角扇形（张角 > 180 度）：点积为正必命中，点积为负时比较夹角余弦
        return dot >= 0f || dot * dot <= distSq * _cosHalfAngle * _cosHalfAngle;
    }

    /// <summary>
    /// 精确判断圆形受击体是否与扇形相交（解决仅检测圆心导致的大体型 Boss 擦边漏判问题）。
    /// </summary>
    public bool IntersectsCircle(Circle2D target)
    {
        var rel = target.Center - Origin;
        var maxDist = Radius + target.Radius;
        var distSq = rel.LengthSquared;
        if (distSq > maxDist * maxDist) return false;

        // 1. 目标圆直接包住扇形顶点
        if (distSq <= target.Radius * target.Radius) return true;

        // 2. 目标圆心落在扇形角度区间内（半径已由 distSq <= (R+r)^2 满足）
        var dot = Vec2.Dot(rel, Direction);
        var inAngle = _cosHalfAngle >= 0f
            ? (dot >= 0f && dot * dot >= distSq * _cosHalfAngle * _cosHalfAngle)
            : (dot >= 0f || dot * dot <= distSq * _cosHalfAngle * _cosHalfAngle);
        if (inAngle) return true;

        // 3. 检测目标圆是否与扇形左右两条边界线段相交
        var leftDir = new Vec2(
            Direction.X * _cosHalfAngle - Direction.Y * _sinHalfAngle,
            Direction.X * _sinHalfAngle + Direction.Y * _cosHalfAngle);
        var rightDir = new Vec2(
            Direction.X * _cosHalfAngle + Direction.Y * _sinHalfAngle,
            -Direction.X * _sinHalfAngle + Direction.Y * _cosHalfAngle);

        var leftEdge = new Segment2D(Origin, Origin + leftDir * Radius);
        if (leftEdge.DistanceSquaredToPoint(target.Center) <= target.Radius * target.Radius) return true;

        var rightEdge = new Segment2D(Origin, Origin + rightDir * Radius);
        return rightEdge.DistanceSquaredToPoint(target.Center) <= target.Radius * target.Radius;
    }
}

/// <summary>
/// 2D 定向包围盒（OBB，Oriented Bounding Box），常用于直线激光、矩形冲锋、剑气刀光等带朝向的矩形技能判定。
/// </summary>
public readonly struct Obb2D
{
    /// <summary>矩形几何中心点。</summary>
    public Vec2 Center { get; }

    /// <summary>局部 X 轴单位方向向量（沿长度方向）。</summary>
    public Vec2 AxisX { get; }

    /// <summary>局部 Y 轴单位方向向量（沿宽度方向，垂直于 <see cref="AxisX"/>）。</summary>
    public Vec2 AxisY { get; }

    /// <summary>沿 <see cref="AxisX"/> 方向的半长。</summary>
    public float HalfLength { get; }

    /// <summary>沿 <see cref="AxisY"/> 方向的半宽。</summary>
    public float HalfWidth { get; }

    /// <summary>
    /// 通过中心点、朝向向量、半长与半宽构造 OBB。
    /// </summary>
    public Obb2D(Vec2 center, Vec2 forwardDirection, float halfLength, float halfWidth)
    {
        Center = center;
        AxisX = forwardDirection.Normalized();
        AxisY = AxisX.Perpendicular();
        HalfLength = MathF.Max(0f, halfLength);
        HalfWidth = MathF.Max(0f, halfWidth);
    }

    /// <summary>
    /// 快捷构造“从施法者脚下向前延伸的矩形技能框”（如宽 <paramref name="width"/>、长 <paramref name="length"/> 的光束）。
    /// </summary>
    public static Obb2D FromOriginForward(Vec2 origin, Vec2 forwardDirection, float length, float width)
    {
        var dir = forwardDirection.Normalized();
        return new Obb2D(origin + dir * (length * 0.5f), dir, length * 0.5f, width * 0.5f);
    }

    /// <summary>判断点是否落在 OBB 内部。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsPoint(Vec2 point)
    {
        var d = point - Center;
        var lx = Vec2.Dot(d, AxisX);
        var ly = Vec2.Dot(d, AxisY);
        return MathF.Abs(lx) <= HalfLength && MathF.Abs(ly) <= HalfWidth;
    }

    /// <summary>判断圆形受击体是否与 OBB 相交（转换至 OBB 局部坐标系后按最近点判定）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IntersectsCircle(Circle2D circle)
    {
        var d = circle.Center - Center;
        var lx = Vec2.Dot(d, AxisX);
        var ly = Vec2.Dot(d, AxisY);
        var clampedX = Math.Clamp(lx, -HalfLength, HalfLength);
        var clampedY = Math.Clamp(ly, -HalfWidth, HalfWidth);
        var dx = lx - clampedX;
        var dy = ly - clampedY;
        return dx * dx + dy * dy <= circle.Radius * circle.Radius;
    }

    /// <summary>基于分离轴定理（SAT）判断两个 OBB 是否相交。</summary>
    public bool IntersectsObb(Obb2D other)
    {
        var t = other.Center - Center;
        return !IsSeparatingAxis(AxisX, t, other)
            && !IsSeparatingAxis(AxisY, t, other)
            && !IsSeparatingAxis(other.AxisX, t, other)
            && !IsSeparatingAxis(other.AxisY, t, other);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSeparatingAxis(Vec2 axis, Vec2 centerDelta, Obb2D other)
    {
        var projDist = MathF.Abs(Vec2.Dot(centerDelta, axis));
        var rA = HalfLength * MathF.Abs(Vec2.Dot(AxisX, axis)) + HalfWidth * MathF.Abs(Vec2.Dot(AxisY, axis));
        var rB = other.HalfLength * MathF.Abs(Vec2.Dot(other.AxisX, axis)) + other.HalfWidth * MathF.Abs(Vec2.Dot(other.AxisY, axis));
        return projDist > rA + rB;
    }
}

/// <summary>
/// 2D 胶囊体（移动扫掠体 / 冲锋路径命中框），定义为一条线段向外膨胀指定半径形成的区域。
/// </summary>
public readonly record struct Capsule2D(Vec2 Start, Vec2 End, float Radius)
{
    /// <summary>判断点是否位于胶囊体内部。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsPoint(Vec2 point) =>
        new Segment2D(Start, End).DistanceSquaredToPoint(point) <= Radius * Radius;

    /// <summary>判断圆形受击体是否与胶囊体相交（高速冲锋/子弹防穿模检测首选）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IntersectsCircle(Circle2D circle)
    {
        var sum = Radius + circle.Radius;
        return new Segment2D(Start, End).DistanceSquaredToPoint(circle.Center) <= sum * sum;
    }
}

/// <summary>
/// 2D 任意简单多边形几何判定工具（零 GC，接收栈或数组切片顶点），常用于主城安全区、公会领地、Boss 房间边界判定。
/// </summary>
public static class Polygon2D
{
    /// <summary>
    /// 使用奇偶射线法（Ray-Casting）判断点 <paramref name="point"/> 是否位于简单多边形内部（支持凹多边形）。
    /// </summary>
    public static bool ContainsPoint(ReadOnlySpan<Vec2> vertices, Vec2 point)
    {
        var n = vertices.Length;
        if (n < 3) return false;

        var inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var vi = vertices[i];
            var vj = vertices[j];

            var crossesY = (vi.Y > point.Y) != (vj.Y > point.Y);
            if (crossesY)
            {
                var intersectX = (vj.X - vi.X) * (point.Y - vi.Y) / (vj.Y - vi.Y) + vi.X;
                if (point.X < intersectX)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }
}
