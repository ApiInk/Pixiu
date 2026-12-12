namespace Pixiu.Battle.Core;

/// <summary>
/// 战斗服实时通信协议号及内部控制 RPC 协议号常量表。
/// </summary>
public static class BattleProtoIds
{
    // 客户端与战斗服之间的实时战斗面协议号（13000..15999）
    /// <summary>客户端上报玩家移动同步协议号。</summary>
    public const ushort PlayerMoveSync = 13001;
    /// <summary>服务端下行广播玩家/实体位置同步协议号。</summary>
    public const ushort PlayerMoveBroadcast = 13002;
    /// <summary>客户端请求释放技能协议号。</summary>
    public const ushort PlayerSkillCastReq = 13010;
    /// <summary>服务端下行广播技能释放事件协议号。</summary>
    public const ushort PlayerSkillCastBroadcast = 13011;

    /// <summary>AOI 实体进入视野通知协议号。</summary>
    public const ushort AoiPlayerEnterNotify = 13101;
    /// <summary>AOI 实体离开视野通知协议号。</summary>
    public const ushort AoiPlayerLeaveNotify = 13102;

    // 网关/外围逻辑服发往战斗服的内部控制面 RPC 协议号
    /// <summary>内部控制 RPC：玩家进入场景。</summary>
    public const ushort RpcEnterScene = 1;
    /// <summary>内部控制 RPC：玩家离开场景。</summary>
    public const ushort RpcLeaveScene = 2;
    /// <summary>内部控制 RPC：查询场景运行统计指标。</summary>
    public const ushort RpcGetSceneStats = 3;
    /// <summary>业务自定义战斗节点控制面 RPC 的最小可用编号（<c>1..100</c> 保留给框架内置控制 RPC）。</summary>
    public const ushort CustomRpcMinId = 101;
}

/// <summary>
/// 轻量级二维稀疏网格 AOI 索引，支持向调用方预分配缓冲区中零堆分配地收集视野内观察者列表。
/// </summary>
public sealed class SceneGridAoi
{
    private readonly float _cellSize;
    private readonly int _viewCellRadius;
    private readonly float _viewRadiusSq;
    private readonly Dictionary<(int, int), HashSet<long>> _cells = new();

    /// <summary>
    /// 初始化二维稀疏网格 AOI 索引。
    /// </summary>
    /// <param name="cellSize">单个网格单元边长（世界单位）。</param>
    /// <param name="viewRadius">视野检测半径（世界单位）。</param>
    public SceneGridAoi(float cellSize = 1500f, float viewRadius = 6000f)
    {
        _cellSize = cellSize;
        _viewCellRadius = (int)MathF.Ceiling(viewRadius / cellSize);
        _viewRadiusSq = viewRadius * viewRadius;
    }

    /// <summary>
    /// 将世界坐标换算为对应的离散网格坐标。
    /// </summary>
    /// <param name="x">世界坐标 X。</param>
    /// <param name="y">世界坐标 Y。</param>
    /// <returns>格子坐标元组 <c>(CellX, CellY)</c>。</returns>
    public (int CellX, int CellY) ToCell(float x, float y) =>
        ((int)MathF.Floor(x / _cellSize), (int)MathF.Floor(y / _cellSize));

    /// <summary>
    /// 将指定玩家角色加入稀疏网格，并输出其初始所属格子坐标。
    /// </summary>
    /// <param name="roleId">玩家角色 ID。</param>
    /// <param name="x">世界坐标 X。</param>
    /// <param name="y">世界坐标 Y。</param>
    /// <param name="cellX">输出所属格子 X。</param>
    /// <param name="cellY">输出所属格子 Y。</param>
    public void Add(long roleId, float x, float y, out int cellX, out int cellY)
    {
        (cellX, cellY) = ToCell(x, y);
        GetOrCreateCell(cellX, cellY).Add(roleId);
    }

    /// <summary>
    /// 更新玩家在网格中的位置；若发生跨格迁移则自动更新旧/新格子集合并回写引用坐标。
    /// </summary>
    /// <param name="roleId">玩家角色 ID。</param>
    /// <param name="cellX">当前所属格子 X 引用，跨格时自动更新。</param>
    /// <param name="cellY">当前所属格子 Y 引用，跨格时自动更新。</param>
    /// <param name="newX">新世界坐标 X。</param>
    /// <param name="newY">新世界坐标 Y。</param>
    /// <returns>若发生了跨格迁移则返回 <c>true</c>，仍在原格子内则返回 <c>false</c>。</returns>
    public bool Move(long roleId, ref int cellX, ref int cellY, float newX, float newY)
    {
        var (nx, ny) = ToCell(newX, newY);
        if (nx == cellX && ny == cellY)
        {
            return false;
        }

        Remove(roleId, cellX, cellY);
        GetOrCreateCell(nx, ny).Add(roleId);
        cellX = nx;
        cellY = ny;
        return true;
    }

    /// <summary>
    /// 将指定玩家从对应格子中摘除；若该格子变空则回收字典键以节省内存。
    /// </summary>
    /// <param name="roleId">玩家角色 ID。</param>
    /// <param name="cellX">原所属格子 X。</param>
    /// <param name="cellY">原所属格子 Y。</param>
    public void Remove(long roleId, int cellX, int cellY)
    {
        if (_cells.TryGetValue((cellX, cellY), out var set))
        {
            set.Remove(roleId);
            if (set.Count == 0)
            {
                _cells.Remove((cellX, cellY));
            }
        }
    }

    /// <summary>
    /// 扫描中心格子周边视野范围内的全部网格，将真实欧氏距离在视野半径内的玩家 ID 写入可复用输出列表。
    /// </summary>
    /// <param name="centerCellX">中心格子 X。</param>
    /// <param name="centerCellY">中心格子 Y。</param>
    /// <param name="x">中心世界坐标 X。</param>
    /// <param name="y">中心世界坐标 Y。</param>
    /// <param name="players">场景内活跃玩家字典。</param>
    /// <param name="output">接收观察者角色 ID 的可复用列表，调用时自动清空。</param>
    /// <param name="excludeRoleId">可选需要排除的角色 ID（0 表示不排除）。</param>
    public void CollectObservers(
        int centerCellX,
        int centerCellY,
        float x,
        float y,
        Dictionary<long, ScenePlayer> players,
        List<long> output,
        long excludeRoleId = 0)
    {
        output.Clear();
        for (var dx = -_viewCellRadius; dx <= _viewCellRadius; dx++)
        {
            for (var dy = -_viewCellRadius; dy <= _viewCellRadius; dy++)
            {
                if (!_cells.TryGetValue((centerCellX + dx, centerCellY + dy), out var set))
                {
                    continue;
                }

                foreach (var otherId in set)
                {
                    if (otherId == excludeRoleId) continue;
                    if (!players.TryGetValue(otherId, out var other)) continue;

                    var ddx = other.X - x;
                    var ddy = other.Y - y;
                    if (ddx * ddx + ddy * ddy <= _viewRadiusSq)
                    {
                        output.Add(otherId);
                    }
                }
            }
        }
    }

    private HashSet<long> GetOrCreateCell(int cx, int cy)
    {
        if (!_cells.TryGetValue((cx, cy), out var set))
        {
            set = [];
            _cells[(cx, cy)] = set;
        }

        return set;
    }
}

/// <summary>
/// 经典 <see cref="SceneInstance"/> 中托管的单个玩家运行时状态模型。
/// </summary>
public sealed class ScenePlayer
{
    /// <summary>获取玩家角色唯一 ID。</summary>
    public long RoleId { get; init; }
    /// <summary>获取或设置玩家当前所挂载的网关节点 ID，用于按网关聚合下行推送。</summary>
    public string GatewayNodeId { get; set; } = string.Empty;
    /// <summary>获取或设置玩家当前世界坐标 X。</summary>
    public float X { get; set; }
    /// <summary>获取或设置玩家当前世界坐标 Y。</summary>
    public float Y { get; set; }
    /// <summary>获取或设置玩家当前朝向角度。</summary>
    public float Heading { get; set; }
    /// <summary>当前所属 AOI 网格列索引 X。</summary>
    public int CellX;
    /// <summary>当前所属 AOI 网格行索引 Y。</summary>
    public int CellY;
    /// <summary>指示本帧内是否发生了位置变更并已进入待广播脏列表。</summary>
    public bool PositionDirty;
    /// <summary>最近一次移动同步请求携带的客户端消息序号。</summary>
    public uint LastMoveMessageId;
}
