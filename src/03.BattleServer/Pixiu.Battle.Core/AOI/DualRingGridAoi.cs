using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pixiu.AOI;

/// <summary>
/// AOI 空间索引中的实体类别枚举，用于与实体 ID 组合形成全局唯一标识。
/// </summary>
public enum EntityKind : byte
{
    /// <summary>未知或未初始化的实体类别。</summary>
    Unknown = 0,
    /// <summary>玩家角色实体。</summary>
    Player = 1,
    /// <summary>怪物实体。</summary>
    Monster = 2,
    /// <summary>非玩家角色（NPC）实体。</summary>
    Npc = 3,
    /// <summary>摆摊/商店实体。</summary>
    Stall = 4,
    /// <summary>地面掉落物实体。</summary>
    Drop = 5,
    /// <summary>投射物/弹道实体。</summary>
    Projectile = 6,
    /// <summary>建筑或场景障碍物实体。</summary>
    Structure = 7,
}

/// <summary>
/// 场景内全局无歧义的实体复合主键，由实体类别与实体 ID 组成，可避免玩家 ID 与怪物/NPC ID 发生冲突。
/// </summary>
/// <param name="Kind">实体类别。</param>
/// <param name="Id">实体在其类别内的唯一标识符。</param>
public readonly record struct AoiEntityKey(EntityKind Kind, long Id);

/// <summary>
/// 表示单次 AOI 可见性变更事件（目标实体进入或离开某观察者的视野），完整保留观察者的 <see cref="AoiEntityKey"/>（支持玩家、NPC、召唤物、观战视角等任意类型观察者）。
/// </summary>
/// <param name="Observer">观察者实体复合主键。</param>
/// <param name="Target">发生视野变更的目标实体主键。</param>
public readonly record struct AoiEvent(AoiEntityKey Observer, AoiEntityKey Target)
{
    /// <summary>观察者在其类别内的数值唯一标识符（兼容旧版直接读取玩家 <c>RoleId</c> 的调用方）。</summary>
    public long ObserverId => Observer.Id;

    /// <summary>观察者的实体类别。</summary>
    public EntityKind ObserverKind => Observer.Kind;

    /// <summary>
    /// 以玩家角色观察者身份构造视野变更事件的便捷重载。
    /// </summary>
    /// <param name="observerId">玩家观察者角色 ID。</param>
    /// <param name="target">目标实体复合主键。</param>
    public AoiEvent(long observerId, AoiEntityKey target)
        : this(new AoiEntityKey(EntityKind.Player, observerId), target)
    {
    }
}

/// <summary>
/// 零分配空间网格候选实体访问器契约，配合泛型值类型特化（支持 <c>ref struct</c>）实现 0 字节堆分配的范围检索与过滤。
/// </summary>
public interface IAoiSpatialVisitor
{
    /// <summary>
    /// 访问一个落在查询包围盒内的候选可见实体。
    /// </summary>
    /// <param name="key">候选实体复合主键。</param>
    /// <param name="x">候选实体当前世界坐标 X。</param>
    /// <param name="y">候选实体当前世界坐标 Y。</param>
    /// <returns>返回 <c>true</c> 继续扫描后续候选实体；返回 <c>false</c> 立即提前终止本次扫描。</returns>
    bool Visit(AoiEntityKey key, float x, float y);
}

/// <summary>
/// 可复用的 AOI 视野变更暂存容器，用于承载单次空间更新产生的进入视野（Enter）与离开视野（Leave）事件列表。
/// </summary>
/// <remarks>
/// 建议按场景实例预分配并复用该对象，在每次更新前调用 <see cref="Clear"/>，以消除高频 Tick 中的堆内存分配。
/// </remarks>
public sealed class AoiDiff
{
    /// <summary>获取本次更新中新进入观察者视野的事件列表。</summary>
    public List<AoiEvent> Enters { get; } = new(64);
    /// <summary>获取本次更新中离开观察者视野的事件列表。</summary>
    public List<AoiEvent> Leaves { get; } = new(64);

    /// <summary>
    /// 清空进入与离开事件列表以便在下一个 Tick 复用，不释放底层数组容量。
    /// </summary>
    public void Clear()
    {
        Enters.Clear();
        Leaves.Clear();
    }
}

/// <summary>
/// 通用双环滞回稀疏网格 AOI 引擎（零反射、完全兼容 NativeAOT、单场景实例单线程无锁运行）。
/// </summary>
/// <remarks>
/// 核心设计特性：
/// <list type="bullet">
/// <item><description><b>双环滞回（Dual-Ring Hysteresis）</b>：内环判定进入视野（距离 &lt;= <see cref="EnterRadius"/>），外环判定离开视野（距离 &gt; <see cref="EnterRadius"/> + 离开缓冲距离），彻底消除实体在视野边界反复抖动导致的 Enter/Leave 广播风暴。</description></item>
/// <item><description><b>全实体类别观察者 + 稠密槽位双向索引</b>：内部采用连续槽位数组 <c>_slots</c> + O(1) 尾部交换网格桶替代嵌套字典哈希查找，完整支持玩家、NPC、宠物、怪物警戒、观战镜头等任意 <see cref="EntityKind"/> 作为观察者且绝不发生 ID 冲突，显著降低 <c>mapSpread=0</c> 极限同屏密度下的遍历开销。</description></item>
/// <item><description><b>稀疏哈希网格</b>：仅对存在实体的网格单元分配紧凑槽位列表，超大地图零空洞内存浪费，并支持隐身/隐藏态（观察者自身仍可见他人，但对他人不可见）。</description></item>
/// </list>
/// </remarks>
public sealed class DualRingGridAoi
{
    private sealed class AoiNode
    {
        public int Slot;
        public AoiEntityKey Key;
        public float X;
        public float Y;
        public int CellX;
        public int CellY;
        public int EntityCellIndex = -1;
        public int ObserverCellIndex = -1;
        public bool IsObserver;
        public bool IsHiddenFromOthers;
        public HashSet<int>? VisibleTargetSlots; // 仅当 IsObserver 为 true 时非空
        public HashSet<int> SeenByObserverSlots { get; } = [];
    }

    private readonly float _cellSize;
    private readonly float _enterRadius;
    private readonly float _enterRadiusSq;
    private readonly float _leaveRadiusSq;
    private readonly int _scanCellRadius;

    private AoiNode?[] _slots = new AoiNode?[1024];
    private int _nextSlot;
    private readonly Stack<int> _freeSlots = new(128);
    private readonly Stack<AoiNode> _nodePool = new(128);

    private readonly Dictionary<AoiEntityKey, int> _keyToSlot = new(1024);
    private readonly Dictionary<(int, int), List<int>> _entityGrid = new(256);
    private readonly Dictionary<(int, int), List<int>> _observerGrid = new(256);

    // 可复用的临时移除缓冲区，避免每帧位置更新产生临时集合分配
    private readonly List<int> _targetSlotScratch = new(64);
    private readonly List<int> _observerSlotScratch = new(64);

    /// <summary>获取稀疏空间网格的单个格子边长（世界单位）。</summary>
    public float CellSize => _cellSize;
    /// <summary>获取进入视野的内环半径（世界单位）。</summary>
    public float EnterRadius => _enterRadius;
    /// <summary>获取离开视野的外环半径（等于进入半径加滞回缓冲距离，世界单位）。</summary>
    public float LeaveRadius => MathF.Sqrt(_leaveRadiusSq);
    /// <summary>获取当前已注册到 AOI 索引中的实体总数。</summary>
    public int EntityCount => _keyToSlot.Count;

    /// <summary>
    /// 初始化双环滞回稀疏网格 AOI 实例。
    /// </summary>
    /// <param name="cellSize">网格单元边长（必须大于 0），建议设为进入半径的 1/4 左右以平衡扫描格子数与桶内实体数。</param>
    /// <param name="enterRadius">进入视野的内环判定半径（必须大于 0）。</param>
    /// <param name="leaveBuffer">外环滞回缓冲距离（不得为负），实体离开视野需超出 <c>enterRadius + leaveBuffer</c>。</param>
    public DualRingGridAoi(float cellSize = 1500f, float enterRadius = 6000f, float leaveBuffer = 1000f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(enterRadius);
        ArgumentOutOfRangeException.ThrowIfNegative(leaveBuffer);

        _cellSize = cellSize;
        _enterRadius = enterRadius;
        _enterRadiusSq = enterRadius * enterRadius;
        var leaveR = enterRadius + leaveBuffer;
        _leaveRadiusSq = leaveR * leaveR;
        _scanCellRadius = (int)MathF.Ceiling(enterRadius / cellSize);
    }

    /// <summary>
    /// 将世界坐标转换为稀疏网格的离散格子坐标。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (int CellX, int CellY) ToCell(float x, float y) =>
        ((int)MathF.Floor(x / _cellSize), (int)MathF.Floor(y / _cellSize));

    /// <summary>
    /// 向 AOI 索引中添加新实体并计算初始双向视野关系；若实体已存在则自动退化为位置更新。
    /// </summary>
    /// <param name="key">实体复合主键。</param>
    /// <param name="x">初始世界坐标 X。</param>
    /// <param name="y">初始世界坐标 Y。</param>
    /// <param name="isObserver">该实体是否具备观察者身份（支持玩家角色、NPC、宠物、观战镜头等任意 <see cref="EntityKind"/>）。</param>
    /// <param name="diff">用于接收本次操作产生的进入/离开视野事件的暂存容器。</param>
    /// <param name="hiddenFromOthers">是否对其他观察者隐藏（如隐身状态）；为 <c>true</c> 时不会触发他人的进入视野事件。</param>
    public void AddEntity(
        AoiEntityKey key,
        float x,
        float y,
        bool isObserver,
        AoiDiff diff,
        bool hiddenFromOthers = false)
    {
        if (_keyToSlot.ContainsKey(key))
        {
            UpdatePosition(key, x, y, diff);
            return;
        }

        var slot = AllocateSlot();
        var (cx, cy) = ToCell(x, y);
        var node = _nodePool.Count > 0 ? _nodePool.Pop() : new AoiNode();
        node.Slot = slot;
        node.Key = key;
        node.X = x;
        node.Y = y;
        node.CellX = cx;
        node.CellY = cy;
        node.EntityCellIndex = -1;
        node.ObserverCellIndex = -1;
        node.IsObserver = isObserver;
        node.IsHiddenFromOthers = hiddenFromOthers;
        if (isObserver)
        {
            node.VisibleTargetSlots ??= [];
            node.VisibleTargetSlots.Clear();
        }
        else
        {
            node.VisibleTargetSlots?.Clear();
        }
        node.SeenByObserverSlots.Clear();

        _slots[slot] = node;
        _keyToSlot[key] = slot;

        if (!hiddenFromOthers)
        {
            AddToEntityCell(cx, cy, node);
        }

        if (isObserver)
        {
            AddToObserverCell(cx, cy, node);
            ScanEnterForObserver(node, diff);
        }

        if (!hiddenFromOthers)
        {
            ScanObserversForEntity(node, diff);
        }
    }

    /// <summary>
    /// 更新实体的世界坐标，按需迁移所属稀疏网格，并依据双环滞回规则计算观察者与被观察者的双向视野增量。
    /// </summary>
    public void UpdatePosition(AoiEntityKey key, float newX, float newY, AoiDiff diff)
    {
        if (!_keyToSlot.TryGetValue(key, out var slot))
        {
            return;
        }

        var node = _slots[slot]!;
        var oldCx = node.CellX;
        var oldCy = node.CellY;
        var (newCx, newCy) = ToCell(newX, newY);

        node.X = newX;
        node.Y = newY;

        if (newCx != oldCx || newCy != oldCy)
        {
            if (!node.IsHiddenFromOthers)
            {
                RemoveFromEntityCell(oldCx, oldCy, node);
                AddToEntityCell(newCx, newCy, node);
            }

            if (node.IsObserver)
            {
                RemoveFromObserverCell(oldCx, oldCy, node);
                AddToObserverCell(newCx, newCy, node);
            }

            node.CellX = newCx;
            node.CellY = newCy;
        }

        var slots = _slots;

        // 1. 若当前节点是观察者：基于外环检测离开视野的目标，再基于内环扫描新进入视野的目标
        if (node.IsObserver && node.VisibleTargetSlots is not null)
        {
            _targetSlotScratch.Clear();
            foreach (var targetSlot in node.VisibleTargetSlots)
            {
                var target = slots[targetSlot];
                if (target is null ||
                    target.IsHiddenFromOthers ||
                    DistSq(node.X, node.Y, target.X, target.Y) > _leaveRadiusSq)
                {
                    _targetSlotScratch.Add(targetSlot);
                }
            }

            for (var i = 0; i < _targetSlotScratch.Count; i++)
            {
                var tSlot = _targetSlotScratch[i];
                node.VisibleTargetSlots.Remove(tSlot);
                var target = slots[tSlot];
                if (target is not null)
                {
                    target.SeenByObserverSlots.Remove(slot);
                    diff.Leaves.Add(new AoiEvent(node.Key, target.Key));
                }
            }

            ScanEnterForObserver(node, diff);
        }

        // 2. 若当前节点对他人可见：基于外环检查已有观察者是否脱离视野，再基于内环扫描附近新观察者
        if (!node.IsHiddenFromOthers)
        {
            _observerSlotScratch.Clear();
            foreach (var obsSlot in node.SeenByObserverSlots)
            {
                var obs = slots[obsSlot];
                if (obs is null || DistSq(node.X, node.Y, obs.X, obs.Y) > _leaveRadiusSq)
                {
                    _observerSlotScratch.Add(obsSlot);
                }
            }

            for (var i = 0; i < _observerSlotScratch.Count; i++)
            {
                var obsSlot = _observerSlotScratch[i];
                node.SeenByObserverSlots.Remove(obsSlot);
                var obs = slots[obsSlot];
                if (obs is not null)
                {
                    obs.VisibleTargetSlots?.Remove(slot);
                    diff.Leaves.Add(new AoiEvent(obs.Key, key));
                }
            }

            ScanObserversForEntity(node, diff);
        }
    }

    /// <summary>
    /// 从 AOI 索引中彻底移除实体，解除其所有双向可见性引用，并向所有当前可见它的观察者发出离开视野事件。
    /// </summary>
    public void RemoveEntity(AoiEntityKey key, AoiDiff diff)
    {
        if (!_keyToSlot.Remove(key, out var slot))
        {
            return;
        }

        var slots = _slots;
        var node = slots[slot]!;
        slots[slot] = null;

        if (!node.IsHiddenFromOthers)
        {
            RemoveFromEntityCell(node.CellX, node.CellY, node);
        }

        if (node.IsObserver)
        {
            RemoveFromObserverCell(node.CellX, node.CellY, node);
            if (node.VisibleTargetSlots is not null)
            {
                foreach (var targetSlot in node.VisibleTargetSlots)
                {
                    slots[targetSlot]?.SeenByObserverSlots.Remove(slot);
                }
                node.VisibleTargetSlots.Clear();
            }
        }

        foreach (var obsSlot in node.SeenByObserverSlots)
        {
            var obs = slots[obsSlot];
            if (obs is not null)
            {
                obs.VisibleTargetSlots?.Remove(slot);
                diff.Leaves.Add(new AoiEvent(obs.Key, key));
            }
        }

        node.SeenByObserverSlots.Clear();
        _freeSlots.Push(slot);
        _nodePool.Push(node);
    }

    /// <summary>
    /// 动态切换实体的隐藏状态（如进入/解除隐身、GM 隐身或摆摊隐藏）。
    /// </summary>
    public void SetHidden(AoiEntityKey key, bool hidden, AoiDiff diff)
    {
        if (!_keyToSlot.TryGetValue(key, out var slot))
        {
            return;
        }

        var node = _slots[slot]!;
        if (node.IsHiddenFromOthers == hidden)
        {
            return;
        }

        node.IsHiddenFromOthers = hidden;
        if (hidden)
        {
            RemoveFromEntityCell(node.CellX, node.CellY, node);
            var slots = _slots;
            foreach (var obsSlot in node.SeenByObserverSlots)
            {
                var obs = slots[obsSlot];
                if (obs is not null)
                {
                    obs.VisibleTargetSlots?.Remove(slot);
                    diff.Leaves.Add(new AoiEvent(obs.Key, key));
                }
            }
            node.SeenByObserverSlots.Clear();
        }
        else
        {
            AddToEntityCell(node.CellX, node.CellY, node);
            ScanObserversForEntity(node, diff);
        }
    }

    /// <summary>
    /// 以 O(观察者数量) 的复杂度快速拷贝当前可见指定实体的全部<b>玩家角色</b>观察者 ID，常用于移动、血量与技能释放下行网络广播。
    /// </summary>
    /// <remarks>
    /// 若场景中同时注册了非玩家观察者（如警戒 NPC 或观战探针），本方法会自动过滤仅输出 <see cref="EntityKind.Player"/> 的 <c>RoleId</c>，
    /// 防止非玩家实体 ID 混入网关下行角色推送列表；如需获取包含非玩家观察者在内的完整复合主键列表，请调用 <see cref="CopyObserverKeysOf"/>。
    /// </remarks>
    public void CopyObserversOf(AoiEntityKey entityKey, List<long> output, bool includeSelfIfPlayer = false)
    {
        output.Clear();
        if (!_keyToSlot.TryGetValue(entityKey, out var slot))
        {
            return;
        }

        var slots = _slots;
        var node = slots[slot]!;
        foreach (var obsSlot in node.SeenByObserverSlots)
        {
            var obs = slots[obsSlot];
            if (obs is not null && obs.Key.Kind == EntityKind.Player)
            {
                output.Add(obs.Key.Id);
            }
        }

        if (includeSelfIfPlayer && entityKey.Kind == EntityKind.Player && node.IsObserver)
        {
            output.Add(entityKey.Id);
        }
    }

    /// <summary>
    /// 以 O(观察者数量) 复杂度拷贝当前可见指定实体的全部观察者复合主键（涵盖玩家、NPC、宠物、观战镜头等所有类别观察者）。
    /// </summary>
    public void CopyObserverKeysOf(AoiEntityKey entityKey, List<AoiEntityKey> output, bool includeSelfIfObserver = false)
    {
        output.Clear();
        if (!_keyToSlot.TryGetValue(entityKey, out var slot))
        {
            return;
        }

        var slots = _slots;
        var node = slots[slot]!;
        foreach (var obsSlot in node.SeenByObserverSlots)
        {
            var obs = slots[obsSlot];
            if (obs is not null)
            {
                output.Add(obs.Key);
            }
        }

        if (includeSelfIfObserver && node.IsObserver)
        {
            output.Add(entityKey);
        }
    }

    /// <summary>
    /// 拷贝指定玩家观察者当前视野内的全部实体主键列表，常用于 <c>SceneResyncBegin/End</c> 全量收敛重同步时的状态覆盖重建。
    /// </summary>
    public void CopyVisibleTargetsOf(long observerRoleId, List<AoiEntityKey> output) =>
        CopyVisibleTargetsOf(new AoiEntityKey(EntityKind.Player, observerRoleId), output);

    /// <summary>
    /// 拷贝任意类别观察者（玩家、NPC、宠物、观战镜头等）当前视野内的全部实体主键列表。
    /// </summary>
    public void CopyVisibleTargetsOf(AoiEntityKey observerKey, List<AoiEntityKey> output)
    {
        output.Clear();
        if (!_keyToSlot.TryGetValue(observerKey, out var slot))
        {
            return;
        }

        var slots = _slots;
        var node = slots[slot]!;
        if (node.VisibleTargetSlots is null)
        {
            return;
        }

        foreach (var targetSlot in node.VisibleTargetSlots)
        {
            var target = slots[targetSlot];
            if (target is not null)
            {
                output.Add(target.Key);
            }
        }
    }

    /// <summary>
    /// 检查两位玩家角色是否处于双向互见状态（例如面对面交易、切磋或交互前的服务端合法性校验）。
    /// </summary>
    public bool AreMutuallyVisible(long roleIdA, long roleIdB) =>
        AreMutuallyVisible(new AoiEntityKey(EntityKind.Player, roleIdA), new AoiEntityKey(EntityKind.Player, roleIdB));

    /// <summary>
    /// 检查任意两个观察者实体是否处于双向互见状态。
    /// </summary>
    public bool AreMutuallyVisible(AoiEntityKey keyA, AoiEntityKey keyB)
    {
        if (!_keyToSlot.TryGetValue(keyA, out var slotA) || !_keyToSlot.TryGetValue(keyB, out var slotB))
        {
            return false;
        }

        var a = _slots[slotA];
        var b = _slots[slotB];
        return a?.VisibleTargetSlots is not null &&
               b?.VisibleTargetSlots is not null &&
               a.VisibleTargetSlots.Contains(slotB) &&
               b.VisibleTargetSlots.Contains(slotA);
    }

    /// <summary>
    /// 执行二维圆形空间范围查询，检索指定圆心和半径内的所有可见实体（常用于怪物索敌、范围 AOE 技能判定及附近队伍搜索）。
    /// </summary>
    public void QueryInRadius(float x, float y, float radius, EntityKind? filterKind, List<AoiEntityKey> output)
    {
        output.Clear();
        var (cx, cy) = ToCell(x, y);
        var cellR = (int)MathF.Ceiling(radius / _cellSize);
        var rSq = radius * radius;
        var slots = _slots;

        for (var dx = -cellR; dx <= cellR; dx++)
        {
            for (var dy = -cellR; dy <= cellR; dy++)
            {
                if (!_entityGrid.TryGetValue((cx + dx, cy + dy), out var cell)) continue;
                var span = CollectionsMarshal.AsSpan(cell);
                for (var i = 0; i < span.Length; i++)
                {
                    var n = slots[span[i]];
                    if (n is null) continue;
                    if (filterKind.HasValue && n.Key.Kind != filterKind.Value) continue;
                    if (DistSq(x, y, n.X, n.Y) <= rSq)
                    {
                        output.Add(n.Key);
                    }
                }
            }
        }
    }

    /// <summary>
    /// O(1) 查询已注册到 AOI 索引中实体的最新世界坐标与隐藏标记。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPosition(AoiEntityKey key, out float x, out float y, out bool isHiddenFromOthers)
    {
        if (_keyToSlot.TryGetValue(key, out var slot))
        {
            var node = _slots[slot]!;
            x = node.X;
            y = node.Y;
            isHiddenFromOthers = node.IsHiddenFromOthers;
            return true;
        }

        x = 0f;
        y = 0f;
        isHiddenFromOthers = false;
        return false;
    }

    /// <summary>
    /// O(1) 查询已注册到 AOI 索引中实体的最新世界坐标。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPosition(AoiEntityKey key, out float x, out float y) =>
        TryGetPosition(key, out x, out y, out _);

    /// <summary>
    /// 在指定的轴对齐包围盒（AABB）覆盖的稀疏网格内执行零分配枚举，对每个坐标精确落在 <c>[minX..maxX, minY..maxY]</c> 内的可见实体调用值类型访问器。
    /// </summary>
    public void ForEachInBox<TVisitor>(float minX, float minY, float maxX, float maxY, ref TVisitor visitor)
        where TVisitor : struct, IAoiSpatialVisitor, allows ref struct
    {
        if (maxX < minX || maxY < minY) return;

        var (minCx, minCy) = ToCell(minX, minY);
        var (maxCx, maxCy) = ToCell(maxX, maxY);
        var slots = _slots;

        for (var cx = minCx; cx <= maxCx; cx++)
        {
            for (var cy = minCy; cy <= maxCy; cy++)
            {
                if (!_entityGrid.TryGetValue((cx, cy), out var cell)) continue;
                var span = CollectionsMarshal.AsSpan(cell);
                for (var i = 0; i < span.Length; i++)
                {
                    var n = slots[span[i]];
                    if (n is null) continue;
                    if (n.X < minX || n.X > maxX || n.Y < minY || n.Y > maxY) continue;
                    if (!visitor.Visit(n.Key, n.X, n.Y))
                    {
                        return;
                    }
                }
            }
        }
    }

    private int AllocateSlot()
    {
        if (_freeSlots.Count > 0)
        {
            return _freeSlots.Pop();
        }

        var slot = _nextSlot++;
        if (slot >= _slots.Length)
        {
            Array.Resize(ref _slots, _slots.Length * 2);
        }
        return slot;
    }

    private void ScanEnterForObserver(AoiNode observer, AoiDiff diff)
    {
        var visible = observer.VisibleTargetSlots!;
        var obsSlot = observer.Slot;
        var cx = observer.CellX;
        var cy = observer.CellY;
        var slots = _slots;

        for (var dx = -_scanCellRadius; dx <= _scanCellRadius; dx++)
        {
            for (var dy = -_scanCellRadius; dy <= _scanCellRadius; dy++)
            {
                if (!_entityGrid.TryGetValue((cx + dx, cy + dy), out var cell)) continue;
                var span = CollectionsMarshal.AsSpan(cell);
                for (var i = 0; i < span.Length; i++)
                {
                    var targetSlot = span[i];
                    if (targetSlot == obsSlot) continue;
                    if (visible.Contains(targetSlot)) continue;

                    var target = slots[targetSlot];
                    if (target is null || target.IsHiddenFromOthers) continue;

                    if (DistSq(observer.X, observer.Y, target.X, target.Y) <= _enterRadiusSq)
                    {
                        visible.Add(targetSlot);
                        target.SeenByObserverSlots.Add(obsSlot);
                        diff.Enters.Add(new AoiEvent(observer.Key, target.Key));
                    }
                }
            }
        }
    }

    private void ScanObserversForEntity(AoiNode entity, AoiDiff diff)
    {
        var entitySlot = entity.Slot;
        var cx = entity.CellX;
        var cy = entity.CellY;
        var slots = _slots;

        for (var dx = -_scanCellRadius; dx <= _scanCellRadius; dx++)
        {
            for (var dy = -_scanCellRadius; dy <= _scanCellRadius; dy++)
            {
                if (!_observerGrid.TryGetValue((cx + dx, cy + dy), out var obsCell)) continue;
                var span = CollectionsMarshal.AsSpan(obsCell);
                for (var i = 0; i < span.Length; i++)
                {
                    var obsSlot = span[i];
                    if (obsSlot == entitySlot) continue;
                    if (entity.SeenByObserverSlots.Contains(obsSlot)) continue;

                    var obs = slots[obsSlot];
                    if (obs?.VisibleTargetSlots is null) continue;

                    if (DistSq(entity.X, entity.Y, obs.X, obs.Y) <= _enterRadiusSq)
                    {
                        obs.VisibleTargetSlots.Add(entitySlot);
                        entity.SeenByObserverSlots.Add(obsSlot);
                        diff.Enters.Add(new AoiEvent(obs.Key, entity.Key));
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DistSq(float x1, float y1, float x2, float y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    private void AddToEntityCell(int cx, int cy, AoiNode node)
    {
        if (!_entityGrid.TryGetValue((cx, cy), out var list))
        {
            list = new List<int>(8);
            _entityGrid[(cx, cy)] = list;
        }
        node.EntityCellIndex = list.Count;
        list.Add(node.Slot);
    }

    private void RemoveFromEntityCell(int cx, int cy, AoiNode node)
    {
        var idx = node.EntityCellIndex;
        if (idx < 0 || !_entityGrid.TryGetValue((cx, cy), out var list)) return;

        var lastIdx = list.Count - 1;
        if (idx < lastIdx)
        {
            var movedSlot = list[lastIdx];
            list[idx] = movedSlot;
            if (_slots[movedSlot] is { } movedNode)
            {
                movedNode.EntityCellIndex = idx;
            }
        }
        list.RemoveAt(lastIdx);
        node.EntityCellIndex = -1;

        if (list.Count == 0)
        {
            _entityGrid.Remove((cx, cy));
        }
    }

    private void AddToObserverCell(int cx, int cy, AoiNode node)
    {
        if (!_observerGrid.TryGetValue((cx, cy), out var list))
        {
            list = new List<int>(4);
            _observerGrid[(cx, cy)] = list;
        }
        node.ObserverCellIndex = list.Count;
        list.Add(node.Slot);
    }

    private void RemoveFromObserverCell(int cx, int cy, AoiNode node)
    {
        var idx = node.ObserverCellIndex;
        if (idx < 0 || !_observerGrid.TryGetValue((cx, cy), out var list)) return;

        var lastIdx = list.Count - 1;
        if (idx < lastIdx)
        {
            var movedSlot = list[lastIdx];
            list[idx] = movedSlot;
            if (_slots[movedSlot] is { } movedNode)
            {
                movedNode.ObserverCellIndex = idx;
            }
        }
        list.RemoveAt(lastIdx);
        node.ObserverCellIndex = -1;

        if (list.Count == 0)
        {
            _observerGrid.Remove((cx, cy));
        }
    }
}
