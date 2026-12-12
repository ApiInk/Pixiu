using System.Runtime.CompilerServices;

namespace Pixiu.Navigation;

/// <summary>
/// 二维导航网格上的离散格子坐标点。
/// </summary>
/// <param name="X">网格列索引 X。</param>
/// <param name="Y">网格行索引 Y。</param>
public readonly record struct GridPoint(int X, int Y);

/// <summary>
/// 紧凑位压缩二维可行走导航网格（1024×1024 地图仅占用 128 KB 内存），内置零分配 Supercover 视线射线检测（LOS）以支撑技能遮挡判定与穿墙反外挂。
/// </summary>
public sealed class GridNavMap
{
    private readonly ulong[] _blockedBits;

    /// <summary>获取导航网格宽度（格子列数）。</summary>
    public int Width { get; }
    /// <summary>获取导航网格高度（格子行数）。</summary>
    public int Height { get; }
    /// <summary>获取单个导航格子的世界单位边长。</summary>
    public float CellSize { get; }
    /// <summary>获取网格原点 (0, 0) 对应的世界坐标 X。</summary>
    public float OriginX { get; }
    /// <summary>获取网格原点 (0, 0) 对应的世界坐标 Y。</summary>
    public float OriginY { get; }

    /// <summary>
    /// 初始化位压缩二维导航网格，默认所有格子均为可行走状态。
    /// </summary>
    /// <param name="width">网格列数（必须大于 0）。</param>
    /// <param name="height">网格行数（必须大于 0）。</param>
    /// <param name="cellSize">单格世界尺寸（必须大于 0）。</param>
    /// <param name="originX">网格左下角原点的世界坐标 X。</param>
    /// <param name="originY">网格左下角原点的世界坐标 Y。</param>
    public GridNavMap(int width, int height, float cellSize = 100f, float originX = 0f, float originY = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellSize);

        Width = width;
        Height = height;
        CellSize = cellSize;
        OriginX = originX;
        OriginY = originY;

        var totalCells = width * height;
        _blockedBits = new ulong[(totalCells + 63) / 64];
    }

    /// <summary>
    /// 检查指定网格坐标是否位于地图有效边界内。
    /// </summary>
    /// <param name="gx">网格 X 坐标。</param>
    /// <param name="gy">网格 Y 坐标。</param>
    /// <returns>处于 <c>[0, Width)</c> 且 <c>[0, Height)</c> 范围内时返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool InBounds(int gx, int gy) => (uint)gx < (uint)Width && (uint)gy < (uint)Height;

    /// <summary>
    /// O(1) 位运算查询指定网格坐标是否为阻挡（越界坐标一律视为阻挡）。
    /// </summary>
    /// <param name="gx">网格 X 坐标。</param>
    /// <param name="gy">网格 Y 坐标。</param>
    /// <returns>若该格为阻挡或越界则返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBlocked(int gx, int gy)
    {
        if (!InBounds(gx, gy)) return true;
        var bit = gy * Width + gx;
        return (_blockedBits[bit >> 6] & (1UL << (bit & 63))) != 0;
    }

    /// <summary>
    /// 设置单个网格的阻挡标记（忽略越界坐标）。
    /// </summary>
    /// <param name="gx">网格 X 坐标。</param>
    /// <param name="gy">网格 Y 坐标。</param>
    /// <param name="blocked">为 <c>true</c> 设为阻挡，为 <c>false</c> 设为可行走。</param>
    public void SetBlocked(int gx, int gy, bool blocked = true)
    {
        if (!InBounds(gx, gy)) return;
        var bit = gy * Width + gx;
        var word = bit >> 6;
        var mask = 1UL << (bit & 63);
        if (blocked) _blockedBits[word] |= mask;
        else _blockedBits[word] &= ~mask;
    }

    /// <summary>
    /// 批量设置闭区间矩形区域内所有网格的阻挡状态（自动裁剪到地图有效边界内）。
    /// </summary>
    /// <param name="x0">矩形一角网格 X。</param>
    /// <param name="y0">矩形一角网格 Y。</param>
    /// <param name="x1">矩形对角网格 X。</param>
    /// <param name="y1">矩形对角网格 Y。</param>
    /// <param name="blocked">为 <c>true</c> 设为阻挡，为 <c>false</c> 设为可行走。</param>
    public void SetBlockedRect(int x0, int y0, int x1, int y1, bool blocked = true)
    {
        var minX = Math.Clamp(Math.Min(x0, x1), 0, Width - 1);
        var maxX = Math.Clamp(Math.Max(x0, x1), 0, Width - 1);
        var minY = Math.Clamp(Math.Min(y0, y1), 0, Height - 1);
        var maxY = Math.Clamp(Math.Max(y0, y1), 0, Height - 1);
        for (var y = minY; y <= maxY; y++)
            for (var x = minX; x <= maxX; x++)
                SetBlocked(x, y, blocked);
    }

    /// <summary>
    /// 将连续世界坐标映射到对应的离散网格坐标。
    /// </summary>
    /// <param name="wx">世界坐标 X。</param>
    /// <param name="wy">世界坐标 Y。</param>
    /// <returns>对应的网格坐标元组 <c>(Gx, Gy)</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (int Gx, int Gy) WorldToGrid(float wx, float wy) =>
        ((int)MathF.Floor((wx - OriginX) / CellSize), (int)MathF.Floor((wy - OriginY) / CellSize));

    /// <summary>
    /// 将离散网格坐标转换为该格子中心点的世界坐标。
    /// </summary>
    /// <param name="gx">网格 X 坐标。</param>
    /// <param name="gy">网格 Y 坐标。</param>
    /// <returns>格子中心点世界坐标元组 <c>(Wx, Wy)</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (float Wx, float Wy) GridToWorldCenter(int gx, int gy) =>
        (OriginX + (gx + 0.5f) * CellSize, OriginY + (gy + 0.5f) * CellSize);

    /// <summary>
    /// 零堆分配的 Supercover 网格视线射线检测，校验世界坐标线段 <c>(wx0, wy0) -&gt; (wx1, wy1)</c> 所穿过的每一个格子是否无阻挡。
    /// </summary>
    /// <param name="wx0">起点世界坐标 X。</param>
    /// <param name="wy0">起点世界坐标 Y。</param>
    /// <param name="wx1">终点世界坐标 X。</param>
    /// <param name="wy1">终点世界坐标 Y。</param>
    /// <returns>若起终点及沿线全部覆盖格子（含对角拐角两侧正交邻格）均无阻挡则返回 <c>true</c>。</returns>
    /// <remarks>
    /// 采用 Supercover 步进策略，可防止斜向射线从 1 格宽的薄墙对角缝隙中“擦角穿过”。
    /// </remarks>
    public bool HasLineOfSightWorld(float wx0, float wy0, float wx1, float wy1)
    {
        var (gx0, gy0) = WorldToGrid(wx0, wy0);
        var (gx1, gy1) = WorldToGrid(wx1, wy1);
        return HasLineOfSightGrid(gx0, gy0, gx1, gy1);
    }

    /// <summary>
    /// 在网格坐标系下执行零堆分配的 Supercover 视线射线检测。
    /// </summary>
    /// <param name="x0">起点网格 X。</param>
    /// <param name="y0">起点网格 Y。</param>
    /// <param name="x1">终点网格 X。</param>
    /// <param name="y1">终点网格 Y。</param>
    /// <returns>沿线无任何阻挡则返回 <c>true</c>。</returns>
    public bool HasLineOfSightGrid(int x0, int y0, int x1, int y1)
    {
        if (IsBlocked(x0, y0) || IsBlocked(x1, y1)) return false;

        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx - dy;

        var cx = x0;
        var cy = y0;

        while (cx != x1 || cy != y1)
        {
            var e2 = err * 2;
            var stepX = e2 > -dy;
            var stepY = e2 < dx;

            if (stepX && stepY)
            {
                // Supercover 防擦角穿墙：发生对角步进时必须同时检查两个正交邻格是否均无阻挡
                if (IsBlocked(cx + sx, cy) || IsBlocked(cx, cy + sy)) return false;
            }

            if (stepX) { err -= dy; cx += sx; }
            if (stepY) { err += dx; cy += sy; }

            if (IsBlocked(cx, cy)) return false;
        }

        return true;
    }
}

/// <summary>
/// 零 GC、代际时间戳驱动的八方向 A* 网格寻路器，内置数组二叉最小堆与防对角切墙角保护。
/// </summary>
/// <remarks>
/// 由单个场景实例单线程独占：每次寻路前仅需 O(1) 递增内部代际戳（<c>++_stamp</c>）即可逻辑清空 Open/Closed 集合，
/// 无需 <c>Array.Clear</c> 也无任何托管堆分配，适合高频怪物 AI 追击寻路。
/// </remarks>
public sealed class GridAStarPathfinder
{
    private const int StraightCost = 10;
    private const int DiagonalCost = 14;

    private readonly GridNavMap _map;
    private readonly int _width;
    private readonly int _height;
    private readonly int[] _gScore;
    private readonly int[] _cameFrom;
    private readonly int[] _openStamp;
    private readonly int[] _closedStamp;
    // 惰性删除（lazy decrease-key）策略下同一节点最多可被重复入堆 8 次，堆容量不足时自动倍增扩容（稳态下不再分配）
    private int[] _heapNode;
    private int[] _heapF;
    private int _heapCount;
    private int _stamp;

    private static readonly (int Dx, int Dy, int Cost)[] Dirs =
    [
        (1, 0, StraightCost), (-1, 0, StraightCost), (0, 1, StraightCost), (0, -1, StraightCost),
        (1, 1, DiagonalCost), (1, -1, DiagonalCost), (-1, 1, DiagonalCost), (-1, -1, DiagonalCost),
    ];

    /// <summary>
    /// 基于指定导航网格初始化 A* 寻路器并预分配全部工作缓冲区。
    /// </summary>
    /// <param name="map">底层二维阻挡导航地图。</param>
    public GridAStarPathfinder(GridNavMap map)
    {
        _map = map;
        _width = map.Width;
        _height = map.Height;
        var n = _width * _height;
        _gScore = new int[n];
        _cameFrom = new int[n];
        _openStamp = new int[n];
        _closedStamp = new int[n];
        _heapNode = new int[n];
        _heapF = new int[n];
    }

    /// <summary>
    /// 使用 Octile 启发式函数计算从起点网格到目标网格的最短路径，并将路径点按“起点 -&gt; 终点”顺序写入可复用输出列表。
    /// </summary>
    /// <param name="startX">起点网格 X。</param>
    /// <param name="startY">起点网格 Y。</param>
    /// <param name="goalX">终点网格 X。</param>
    /// <param name="goalY">终点网格 Y。</param>
    /// <param name="outputPath">接收结果路径的可复用列表，调用时会自动清空。</param>
    /// <param name="maxExpansions">最大扩展节点预算上限，用于防止目标不可达时在超大地图上耗尽单帧 CPU 时间片。</param>
    /// <returns>成功找到路径时返回 <c>true</c>；若起终点阻挡、不可达或超出扩展预算则返回 <c>false</c>。</returns>
    public bool FindPath(int startX, int startY, int goalX, int goalY, List<GridPoint> outputPath, int maxExpansions = 4096)
    {
        outputPath.Clear();
        if (_map.IsBlocked(startX, startY) || _map.IsBlocked(goalX, goalY)) return false;

        if (startX == goalX && startY == goalY)
        {
            outputPath.Add(new GridPoint(goalX, goalY));
            return true;
        }

        // 通过递增代际时间戳实现 O(1) 零成本重置 Open/Closed 状态表
        if (++_stamp == int.MaxValue)
        {
            Array.Clear(_openStamp);
            Array.Clear(_closedStamp);
            _stamp = 1;
        }

        _heapCount = 0;
        var startIdx = startY * _width + startX;
        var goalIdx = goalY * _width + goalX;

        _openStamp[startIdx] = _stamp;
        _gScore[startIdx] = 0;
        _cameFrom[startIdx] = -1;
        HeapPush(startIdx, OctileHeuristic(startX, startY, goalX, goalY));

        var expanded = 0;
        while (_heapCount > 0 && expanded < maxExpansions)
        {
            var cur = HeapPop();
            if (cur == goalIdx)
            {
                ReconstructPath(goalIdx, outputPath);
                return true;
            }

            if (_closedStamp[cur] == _stamp) continue;
            _closedStamp[cur] = _stamp;
            expanded++;

            var cx = cur % _width;
            var cy = cur / _width;
            var curG = _gScore[cur];

            for (var d = 0; d < 8; d++)
            {
                var (dx, dy, stepCost) = Dirs[d];
                var nx = cx + dx;
                var ny = cy + dy;
                if (_map.IsBlocked(nx, ny)) continue;

                // 禁止沿实体墙角斜向切角穿透
                if (dx != 0 && dy != 0 && (_map.IsBlocked(cx + dx, cy) || _map.IsBlocked(cx, cy + dy)))
                {
                    continue;
                }

                var nIdx = ny * _width + nx;
                if (_closedStamp[nIdx] == _stamp) continue;

                var tentativeG = curG + stepCost;
                if (_openStamp[nIdx] != _stamp || tentativeG < _gScore[nIdx])
                {
                    _openStamp[nIdx] = _stamp;
                    _gScore[nIdx] = tentativeG;
                    _cameFrom[nIdx] = cur;
                    HeapPush(nIdx, tentativeG + OctileHeuristic(nx, ny, goalX, goalY));
                }
            }
        }

        return false;
    }

    private void ReconstructPath(int goalIdx, List<GridPoint> output)
    {
        var cur = goalIdx;
        while (cur >= 0)
        {
            output.Add(new GridPoint(cur % _width, cur / _width));
            cur = _cameFrom[cur];
        }
        output.Reverse();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OctileHeuristic(int x0, int y0, int x1, int y1)
    {
        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        return StraightCost * (dx + dy) + (DiagonalCost - 2 * StraightCost) * Math.Min(dx, dy);
    }

    private void HeapPush(int node, int f)
    {
        if (_heapCount >= _heapNode.Length)
        {
            // 绝不丢弃已标记 Open 且已更新 gScore 的节点（否则会产生虚假的“无路径”），改为倍增扩容
            var newLen = Math.Max(16, _heapNode.Length * 2);
            Array.Resize(ref _heapNode, newLen);
            Array.Resize(ref _heapF, newLen);
        }

        var i = _heapCount++;
        _heapNode[i] = node;
        _heapF[i] = f;
        while (i > 0)
        {
            var p = (i - 1) >> 1;
            if (_heapF[p] <= _heapF[i]) break;
            (_heapNode[p], _heapNode[i]) = (_heapNode[i], _heapNode[p]);
            (_heapF[p], _heapF[i]) = (_heapF[i], _heapF[p]);
            i = p;
        }
    }

    private int HeapPop()
    {
        var top = _heapNode[0];
        var last = --_heapCount;
        if (last > 0)
        {
            _heapNode[0] = _heapNode[last];
            _heapF[0] = _heapF[last];
            var i = 0;
            while (true)
            {
                var l = (i << 1) + 1;
                if (l >= last) break;
                var r = l + 1;
                var smallest = (r < last && _heapF[r] < _heapF[l]) ? r : l;
                if (_heapF[i] <= _heapF[smallest]) break;
                (_heapNode[i], _heapNode[smallest]) = (_heapNode[smallest], _heapNode[i]);
                (_heapF[i], _heapF[smallest]) = (_heapF[smallest], _heapF[i]);
                i = smallest;
            }
        }
        return top;
    }
}

/// <summary>
/// 服务端权威移动反外挂校验的状态码枚举。
/// </summary>
public enum MovementValidationStatus : byte
{
    /// <summary>位移合法，已接受目标坐标。</summary>
    Valid = 0,
    /// <summary>目标坐标超出地图有效边界。</summary>
    OutOfBounds = 1,
    /// <summary>目标格为阻挡或移动线段穿过墙体障碍（穿墙/瞬移穿障）。</summary>
    WallClip = 2,
    /// <summary>单位时间位移距离超过允许速度上限（加速挂/非法瞬移）。</summary>
    SpeedHack = 3,
    /// <summary>坐标非有限数值（<c>NaN</c>/<c>Infinity</c>），一律拒绝（v1.3.2 新增）。</summary>
    InvalidCoordinate = 4,
}

/// <summary>
/// 单步移动反外挂校验的权威裁决结果。
/// </summary>
/// <param name="Status">校验状态码。</param>
/// <param name="AuthoritativeX">服务端裁决后的权威世界坐标 X（校验失败时回滚为合法旧坐标）。</param>
/// <param name="AuthoritativeY">服务端裁决后的权威世界坐标 Y（校验失败时回滚为合法旧坐标）。</param>
public readonly record struct MovementValidationResult(
    MovementValidationStatus Status,
    float AuthoritativeX,
    float AuthoritativeY);

/// <summary>
/// 服务端权威移动反外挂校验器。
/// </summary>
/// <param name="map">用于边界、阻挡与视线校验的导航网格地图。</param>
/// <param name="speedToleranceFactor">速度宽容倍率（默认 <c>1.25f</c>），用于吸收网络抖动与客户端步进误差。</param>
/// <param name="jitterGraceUnits">固定位移宽容偏移（世界单位，默认 <c>25f</c>），防止极小时间片下的误判拉回。</param>
/// <remarks>
/// 按顺序执行三道防线：
/// <list type="number">
/// <item><description>拒绝越界坐标与落入阻挡格的目标位置；</description></item>
/// <item><description>通过零分配 Supercover 射线检测拒绝穿墙移动或隔墙瞬移；</description></item>
/// <item><description>拒绝位移超过 <c>maxMoveSpeed * deltaSec * speedToleranceFactor + jitterGraceUnits</c> 的加速外挂行为。</description></item>
/// </list>
/// </remarks>
public sealed class MovementAntiCheatValidator(
    GridNavMap map,
    float speedToleranceFactor = 1.25f,
    float jitterGraceUnits = 25f)
{
    /// <summary>获取校验器使用的导航网格地图（同时作为场景坐标边界来源）。</summary>
    public GridNavMap Map => map;

    /// <summary>
    /// 判断世界坐标是否为有限数值且位于导航网格有效边界内。
    /// </summary>
    /// <param name="x">世界坐标 X。</param>
    /// <param name="y">世界坐标 Y。</param>
    /// <returns>坐标有限且落在网格范围内时返回 <c>true</c>。</returns>
    public bool IsInBounds(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return false;
        var (gx, gy) = map.WorldToGrid(x, y);
        return map.InBounds(gx, gy);
    }

    /// <summary>
    /// 将有限世界坐标钳制到导航网格有效边界内（上界向内收缩 0.01 格）；非有限坐标输出网格 (0, 0) 格中心。
    /// </summary>
    /// <param name="x">待钳制的世界坐标 X。</param>
    /// <param name="y">待钳制的世界坐标 Y。</param>
    /// <returns>钳制后的世界坐标元组。</returns>
    public (float X, float Y) ClampToBounds(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            return map.GridToWorldCenter(0, 0);
        }

        // 上界向内收缩 0.01 格，避免浮点舍入导致 WorldToGrid 恰好落在 Width/Height 越界格
        var maxX = MathF.Max(map.OriginX, map.OriginX + (map.Width - 0.01f) * map.CellSize);
        var maxY = MathF.Max(map.OriginY, map.OriginY + (map.Height - 0.01f) * map.CellSize);
        return (Math.Clamp(x, map.OriginX, maxX), Math.Clamp(y, map.OriginY, maxY));
    }

    /// <summary>
    /// 校验客户端上报的单步位移是否合法，并返回服务端权威坐标（非法时回退至上一合法坐标）。
    /// </summary>
    /// <param name="prevX">上一合法帧的世界坐标 X。</param>
    /// <param name="prevY">上一合法帧的世界坐标 Y。</param>
    /// <param name="nextX">客户端请求的新世界坐标 X。</param>
    /// <param name="nextY">客户端请求的新世界坐标 Y。</param>
    /// <param name="deltaMs">距上次校验经过的时间间隔（毫秒）。</param>
    /// <param name="maxMoveSpeed">角色当前权威最大移动速度（世界单位/秒）。</param>
    /// <returns>包含校验状态与服务端权威坐标的结果结构体。</returns>
    /// <remarks>
    /// 任何非有限坐标（<c>NaN</c>/<c>Infinity</c>）均返回 <see cref="MovementValidationStatus.InvalidCoordinate"/>；
    /// 若连上一合法坐标本身也非有限，权威坐标将回退为钳制到边界内的有限点（见 <see cref="ClampToBounds"/>），绝不输出 NaN。
    /// 非有限或负数的 <paramref name="maxMoveSpeed"/> 按 0 处理（仅允许 <c>jitterGraceUnits</c> 范围内的微小位移）。
    /// </remarks>
    public MovementValidationResult ValidateStep(
        float prevX,
        float prevY,
        float nextX,
        float nextY,
        int deltaMs,
        float maxMoveSpeed)
    {
        if (!float.IsFinite(prevX) || !float.IsFinite(prevY))
        {
            var (cx, cy) = ClampToBounds(nextX, nextY);
            return new MovementValidationResult(MovementValidationStatus.InvalidCoordinate, cx, cy);
        }

        if (!float.IsFinite(nextX) || !float.IsFinite(nextY))
        {
            return new MovementValidationResult(MovementValidationStatus.InvalidCoordinate, prevX, prevY);
        }

        if (!float.IsFinite(maxMoveSpeed) || maxMoveSpeed < 0f)
        {
            maxMoveSpeed = 0f;
        }

        var (gx, gy) = map.WorldToGrid(nextX, nextY);
        if (!map.InBounds(gx, gy))
        {
            return new MovementValidationResult(MovementValidationStatus.OutOfBounds, prevX, prevY);
        }

        if (map.IsBlocked(gx, gy) || !map.HasLineOfSightWorld(prevX, prevY, nextX, nextY))
        {
            return new MovementValidationResult(MovementValidationStatus.WallClip, prevX, prevY);
        }

        var dx = nextX - prevX;
        var dy = nextY - prevY;
        var dist = MathF.Sqrt(dx * dx + dy * dy);
        var maxAllowed = Math.Max(0.001f, deltaMs * 0.001f) * maxMoveSpeed * speedToleranceFactor + jitterGraceUnits;

        if (dist > maxAllowed)
        {
            return new MovementValidationResult(MovementValidationStatus.SpeedHack, prevX, prevY);
        }

        return new MovementValidationResult(MovementValidationStatus.Valid, nextX, nextY);
    }
}
