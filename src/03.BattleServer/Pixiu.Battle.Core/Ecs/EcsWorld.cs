using System.Runtime.CompilerServices;

namespace Pixiu.Ecs;

/// <summary>
/// 轻量级单线程无锁 ECS 世界容器，由单个场景实例独占持有。
/// </summary>
/// <remarks>
/// 结合代际版本号实体句柄（<see cref="Entity"/>）与 O(1) Sparse-Set 组件池（<see cref="ComponentPool{T}"/>），
/// 支持 Tick 末尾延迟销毁、外部业务 ID 映射以及确定性顺序系统管线驱动。
/// </remarks>
public sealed class EcsWorld
{
    private int[] _versions;
    private bool[] _alive;
    private readonly Stack<int> _freeIndices;
    private int _nextIndex = 1; // 索引 0 保留给 Entity.Null 空句柄
    private int _aliveCount;

    private IComponentPool?[] _pools = new IComponentPool?[64];
    private readonly List<IComponentPool> _activePools = new(32);
    private readonly List<Entity> _pendingDestroy = new(64);
    private readonly Dictionary<long, Entity> _externalIdMap = new(1024);

    /// <summary>获取当前世界中存活的实体总数。</summary>
    public int AliveCount => _aliveCount;

    /// <summary>
    /// 初始化 ECS 世界并预分配实体槽位元数据数组。
    /// </summary>
    /// <param name="initialEntityCapacity">初始实体槽位容量（默认 2048，超限时自动倍增扩容）。</param>
    public EcsWorld(int initialEntityCapacity = 2048)
    {
        _versions = new int[initialEntityCapacity];
        _alive = new bool[initialEntityCapacity];
        _freeIndices = new Stack<int>(256);
    }

    /// <summary>
    /// 分配并创建一个新实体；优先复用已回收的槽位索引并携带递增后的代际版本号，避免悬空引用。
    /// </summary>
    /// <param name="externalId">可选的外部业务唯一 ID（如 RoleId/MonsterId，非 0 时自动建立反向映射）。</param>
    /// <returns>新创建的代际实体句柄。</returns>
    public Entity CreateEntity(long externalId = 0)
    {
        int index;
        int version;
        if (_freeIndices.Count > 0)
        {
            index = _freeIndices.Pop();
            version = _versions[index];
        }
        else
        {
            index = _nextIndex++;
            if (index >= _versions.Length)
            {
                var newLen = _versions.Length * 2;
                Array.Resize(ref _versions, newLen);
                Array.Resize(ref _alive, newLen);
            }

            version = 1;
            _versions[index] = version;
        }

        _alive[index] = true;
        _aliveCount++;

        var entity = new Entity(index, version);
        if (externalId != 0)
        {
            _externalIdMap[externalId] = entity;
        }

        return entity;
    }

    /// <summary>
    /// 将外部业务 ID 绑定到指定 ECS 实体，便于网络协议入口按 RoleId/EntityId 快速定位实体。
    /// </summary>
    /// <param name="externalId">非 0 的外部业务唯一 ID。</param>
    /// <param name="entity">目标 ECS 实体句柄。</param>
    public void BindExternalId(long externalId, Entity entity)
    {
        if (externalId != 0) _externalIdMap[externalId] = entity;
    }

    /// <summary>
    /// 解除外部业务 ID 与 ECS 实体的映射关系。
    /// </summary>
    /// <param name="externalId">待解绑的外部业务唯一 ID。</param>
    public void UnbindExternalId(long externalId)
    {
        if (externalId != 0) _externalIdMap.Remove(externalId);
    }

    /// <summary>
    /// 根据外部业务 ID 查询对应的存活 ECS 实体。
    /// </summary>
    /// <param name="externalId">外部业务唯一 ID。</param>
    /// <param name="entity">查询成功时输出存活的实体句柄，否则输出 <see cref="Entity.Null"/>。</param>
    /// <returns>存在对应映射且实体仍存活时返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetByExternalId(long externalId, out Entity entity)
    {
        if (_externalIdMap.TryGetValue(externalId, out entity) && IsAlive(entity))
        {
            return true;
        }

        entity = Entity.Null;
        return false;
    }

    /// <summary>
    /// O(1) 校验实体句柄是否仍处于存活状态且代际版本号一致，可彻底防范槽位复用后的悬空访问。
    /// </summary>
    /// <param name="entity">待校验的实体句柄。</param>
    /// <returns>句柄有效且实体存活时返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(Entity entity)
    {
        var idx = entity.Index;
        return (uint)idx < (uint)_alive.Length && _alive[idx] && _versions[idx] == entity.Version;
    }

    /// <summary>
    /// 将实体加入本 Tick 末尾的延迟销毁队列（在遍历组件池期间调用安全，不会破坏当前迭代索引）。
    /// </summary>
    /// <param name="entity">待延迟销毁的实体句柄。</param>
    public void DeferDestroy(Entity entity)
    {
        if (IsAlive(entity))
        {
            _pendingDestroy.Add(entity);
        }
    }

    /// <summary>
    /// 立即销毁指定实体，递增其槽位代际版本号并从全部活跃组件池中摘除其组件数据。
    /// </summary>
    /// <param name="entity">待销毁的实体句柄。</param>
    /// <param name="externalId">可选的已绑定外部业务 ID；若非 0 且仍指向该实体则同步清理映射。</param>
    /// <returns>若实体原本存活并成功销毁则返回 <c>true</c>。</returns>
    public bool DestroyImmediate(Entity entity, long externalId = 0)
    {
        if (!IsAlive(entity)) return false;

        var idx = entity.Index;
        _alive[idx] = false;
        _versions[idx]++;
        if (_versions[idx] == 0) _versions[idx] = 1; // 避免版本号回绕为 0 导致与 Entity.Null 冲突
        _aliveCount--;

        for (var i = 0; i < _activePools.Count; i++)
        {
            _activePools[i].RemoveByIndex(idx);
        }

        if (externalId != 0 && _externalIdMap.TryGetValue(externalId, out var bound) && bound == entity)
        {
            _externalIdMap.Remove(externalId);
        }

        _freeIndices.Push(idx);
        return true;
    }

    /// <summary>
    /// 在单个仿真 Tick 结束时统一执行全部延迟销毁请求，销毁前可通过回调执行 AOI 摘除等收尾逻辑。
    /// </summary>
    /// <param name="onBeforeDestroy">可选的销毁前回调，针对每个仍存活的待销毁实体调用一次。</param>
    /// <returns>本次实际销毁的实体数量。</returns>
    public int FlushDeferredDestroys(Action<Entity>? onBeforeDestroy = null)
    {
        var destroyed = 0;
        for (var i = 0; i < _pendingDestroy.Count; i++)
        {
            var e = _pendingDestroy[i];
            if (!IsAlive(e)) continue;
            onBeforeDestroy?.Invoke(e);
            if (DestroyImmediate(e)) destroyed++;
        }

        _pendingDestroy.Clear();
        return destroyed;
    }

    /// <summary>
    /// 获取或按需创建指定组件类型 <typeparamref name="T"/> 对应的 Sparse-Set 组件池。
    /// </summary>
    /// <typeparam name="T">组件类型（支持值类型结构体与引用类型）。</typeparam>
    /// <returns>类型为 <typeparamref name="T"/> 的组件池实例。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ComponentPool<T> GetPool<T>()
    {
        var id = ComponentTypeId<T>.Id;
        if (id >= _pools.Length)
        {
            Array.Resize(ref _pools, Math.Max(id + 1, _pools.Length * 2));
        }

        var pool = _pools[id];
        if (pool is null)
        {
            var typed = new ComponentPool<T>();
            _pools[id] = typed;
            _activePools.Add(typed);
            return typed;
        }

        return (ComponentPool<T>)pool;
    }

    /// <summary>
    /// 为指定实体添加或覆盖组件 <typeparamref name="T"/>，并返回底层紧凑数组中的直接引用。
    /// </summary>
    /// <typeparam name="T">组件类型。</typeparam>
    /// <param name="entity">目标实体句柄。</param>
    /// <param name="value">组件数据值。</param>
    /// <returns>组件在紧凑存储数组中的可变引用。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T Set<T>(Entity entity, in T value) => ref GetPool<T>().Set(entity, in value);

    /// <summary>
    /// 获取指定实体所拥有组件 <typeparamref name="T"/> 的直接可变引用；若实体未挂载该组件则抛出异常。
    /// </summary>
    /// <typeparam name="T">组件类型。</typeparam>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>组件数据的可变引用。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T Get<T>(Entity entity) => ref GetPool<T>().Get(entity);

    /// <summary>
    /// 尝试读取指定实体的组件值拷贝。
    /// </summary>
    /// <typeparam name="T">组件类型。</typeparam>
    /// <param name="entity">目标实体句柄。</param>
    /// <param name="value">当实体挂载该组件时输出组件值，否则输出默认值。</param>
    /// <returns>实体挂载了该组件时返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet<T>(Entity entity, out T value) => GetPool<T>().TryGet(entity, out value);

    /// <summary>
    /// O(1) 检查指定实体是否挂载了组件 <typeparamref name="T"/>。
    /// </summary>
    /// <typeparam name="T">组件类型。</typeparam>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>若拥有该组件则返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has<T>(Entity entity) => GetPool<T>().Has(entity);

    /// <summary>
    /// 从指定实体移除组件 <typeparamref name="T"/>。
    /// </summary>
    /// <typeparam name="T">组件类型。</typeparam>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>若原本存在该组件并成功移除则返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove<T>(Entity entity) => GetPool<T>().Remove(entity);
}

/// <summary>
/// 传递给每个 <see cref="ISceneSystem"/> 的确定性单帧执行上下文，封装当前帧时钟、帧步长与 ECS 世界引用。
/// </summary>
public sealed class SceneTickContext
{
    /// <summary>获取所属场景实例的唯一标识 ID。</summary>
    public long SceneId { get; init; }
    /// <summary>获取或设置当前单调递增的逻辑帧序号。</summary>
    public long TickNumber { get; set; }
    /// <summary>获取或设置当前帧对应的仿真时钟时间戳（毫秒）。</summary>
    public long NowMs { get; set; }
    /// <summary>获取或设置本次逻辑帧的时间步长（秒）。</summary>
    public float DeltaSeconds { get; set; }
    /// <summary>获取或设置本次逻辑帧的时间步长（毫秒）。</summary>
    public int DeltaMs { get; set; }
    /// <summary>获取所属场景独占的 ECS 世界实例。</summary>
    public required EcsWorld World { get; init; }
}

/// <summary>
/// 可插拔的场景逻辑系统接口，在场景实例的每个 Tick 中按注册顺序确定性执行。
/// </summary>
public interface ISceneSystem
{
    /// <summary>获取系统可读名称，用于监控剖析与诊断日志。</summary>
    string Name { get; }

    /// <summary>
    /// 在单个仿真逻辑帧内执行该系统的全部更新逻辑。
    /// </summary>
    /// <param name="ctx">当前帧执行上下文。</param>
    void OnTick(SceneTickContext ctx);
}

/// <summary>
/// 单个场景系统在逻辑帧内抛出未处理异常时的故障通知数据。
/// </summary>
/// <param name="SystemName">故障系统的可读名称（<see cref="ISceneSystem.Name"/>）。</param>
/// <param name="SystemIndex">故障系统在管线中的注册顺序下标。</param>
/// <param name="Exception">系统抛出的原始异常。</param>
/// <param name="TickNumber">发生故障的逻辑帧序号。</param>
/// <param name="ConsecutiveFailures">该系统截至本次的连续失败帧数（任一帧成功执行即归零）。</param>
/// <param name="SystemDisabled">本次故障是否触发熔断而导致该系统被自动禁用。</param>
public readonly record struct SceneSystemFault(
    string SystemName,
    int SystemIndex,
    Exception Exception,
    long TickNumber,
    int ConsecutiveFailures,
    bool SystemDisabled);

/// <summary>
/// 单个场景系统的累计健康度统计快照。
/// </summary>
/// <param name="SystemName">系统可读名称。</param>
/// <param name="TotalFaults">累计抛出未处理异常的帧数。</param>
/// <param name="ConsecutiveFailures">当前连续失败帧数。</param>
/// <param name="IsDisabled">是否已被熔断器自动禁用。</param>
public readonly record struct SceneSystemHealth(
    string SystemName,
    long TotalFaults,
    int ConsecutiveFailures,
    bool IsDisabled);

/// <summary>
/// 场景实例的有序确定性系统执行管线，按添加顺序依次驱动各 <see cref="ISceneSystem"/>。
/// </summary>
/// <remarks>
/// 每个系统独立隔离执行：单个系统抛出的异常（<see cref="OutOfMemoryException"/> 除外）会被捕获、计数并通过
/// <see cref="SystemFaulted"/> 事件上报，绝不会跳过同帧排在其后的其余系统。可选的连续失败熔断器
/// （<see cref="MaxConsecutiveFailures"/>，默认 0 = 关闭）会在某系统连续 N 帧失败后自动禁用该系统，
/// 之后可通过 <see cref="ResetSystemHealth"/> 手动恢复。
/// </remarks>
public sealed class SceneSystemPipeline
{
    private sealed class SystemSlot(ISceneSystem system)
    {
        public readonly ISceneSystem System = system;
        public long TotalFaults;
        public int ConsecutiveFailures;
        public volatile bool Disabled;
        public long DisabledAtMs;
    }

    private readonly List<ISceneSystem> _systems = new(16);
    private readonly List<SystemSlot> _slots = new(16);
    private long _totalSystemFaults;
    private int _disabledSystemCount;
    private long _faultCallbackErrors;

    /// <summary>获取当前管线中已注册系统的只读有序列表。</summary>
    public IReadOnlyList<ISceneSystem> Systems => _systems;

    /// <summary>
    /// 获取或设置单系统连续失败熔断阈值：某系统连续失败达到该帧数后将被自动禁用（默认 <c>0</c> 表示关闭熔断，系统永远继续执行）。
    /// </summary>
    public int MaxConsecutiveFailures { get; set; }

    /// <summary>
    /// 熔断系统在经过该毫秒数后自动解除禁用并重试（默认 5000ms；设为 0 表示仅允许 <see cref="ResetSystemHealth"/> 显式恢复）。
    /// 避免承担结算/投递职责的系统因瞬时故障被永久禁用后静默吞掉后续事件。
    /// </summary>
    public long AutoRecoveryAfterMs { get; set; } = 5_000;

    /// <summary>获取全部系统累计抛出并被隔离的未处理异常总次数。</summary>
    public long TotalSystemFaults => Volatile.Read(ref _totalSystemFaults);

    /// <summary>获取当前已被熔断器禁用的系统数量。</summary>
    public int DisabledSystemCount => Volatile.Read(ref _disabledSystemCount);

    /// <summary>获取 <see cref="SystemFaulted"/> 订阅者自身抛出并被忽略的异常累计次数。</summary>
    public long FaultCallbackErrors => Volatile.Read(ref _faultCallbackErrors);

    /// <summary>
    /// 当某个系统在逻辑帧内抛出未处理异常（已被隔离）时同步触发，携带系统名、异常与连续失败计数。
    /// </summary>
    /// <remarks>事件在场景单线程 Tick 内同步触发；订阅者自身抛出的异常会被忽略并计入 <see cref="FaultCallbackErrors"/>。</remarks>
    public event Action<SceneSystemFault>? SystemFaulted;

    /// <summary>
    /// 向管线末尾追加一个逻辑系统，支持链式调用编排。
    /// </summary>
    /// <param name="system">待注册的场景逻辑系统。</param>
    /// <returns>当前管线实例自身。</returns>
    public SceneSystemPipeline Add(ISceneSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        _systems.Add(system);
        _slots.Add(new SystemSlot(system));
        return this;
    }

    /// <summary>
    /// 按注册顺序执行管线中的所有系统以完成一帧仿真；每个系统独立隔离异常，已被熔断禁用的系统会被跳过。
    /// </summary>
    /// <param name="ctx">当前逻辑帧执行上下文。</param>
    public void ExecuteTick(SceneTickContext ctx)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Disabled)
            {
                if (AutoRecoveryAfterMs <= 0 || ctx.NowMs - slot.DisabledAtMs < AutoRecoveryAfterMs) continue;
                slot.Disabled = false;
                slot.ConsecutiveFailures = 0;
                Interlocked.Decrement(ref _disabledSystemCount);
            }

            try
            {
                slot.System.OnTick(ctx);
                slot.ConsecutiveFailures = 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                OnSystemFault(i, slot, ex, ctx.TickNumber, ctx.NowMs);
            }
        }
    }

    /// <summary>
    /// 清零指定系统的连续失败计数并解除熔断禁用状态。
    /// </summary>
    /// <param name="system">目标系统实例。</param>
    /// <returns>若该系统已注册在本管线中则返回 <c>true</c>。</returns>
    public bool ResetSystemHealth(ISceneSystem system)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (!ReferenceEquals(slot.System, system)) continue;

            slot.ConsecutiveFailures = 0;
            if (slot.Disabled)
            {
                slot.Disabled = false;
                Interlocked.Decrement(ref _disabledSystemCount);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// 查询指定系统当前是否已被熔断器禁用。
    /// </summary>
    /// <param name="system">目标系统实例。</param>
    /// <returns>已注册且处于禁用状态时返回 <c>true</c>。</returns>
    public bool IsSystemDisabled(ISceneSystem system)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            if (ReferenceEquals(_slots[i].System, system)) return _slots[i].Disabled;
        }

        return false;
    }

    /// <summary>
    /// 按注册顺序采集全部系统的健康度统计快照（会分配新数组，适合监控低频调用）。
    /// </summary>
    /// <returns>与 <see cref="Systems"/> 一一对应的健康度快照数组。</returns>
    public SceneSystemHealth[] GetSystemHealth()
    {
        var count = _slots.Count;
        var result = new SceneSystemHealth[count];
        for (var i = 0; i < count; i++)
        {
            var slot = _slots[i];
            result[i] = new SceneSystemHealth(
                slot.System.Name,
                Interlocked.Read(ref slot.TotalFaults),
                Volatile.Read(ref slot.ConsecutiveFailures),
                slot.Disabled);
        }

        return result;
    }

    private void OnSystemFault(int index, SystemSlot slot, Exception ex, long tickNumber, long nowMs)
    {
        Interlocked.Increment(ref slot.TotalFaults);
        Interlocked.Increment(ref _totalSystemFaults);
        var consecutive = ++slot.ConsecutiveFailures;

        var threshold = MaxConsecutiveFailures;
        var disabledNow = false;
        if (threshold > 0 && consecutive >= threshold && !slot.Disabled)
        {
            slot.Disabled = true;
            slot.DisabledAtMs = nowMs;
            disabledNow = true;
            Interlocked.Increment(ref _disabledSystemCount);
        }

        var handler = SystemFaulted;
        if (handler is null) return;

        string name;
        try
        {
            name = slot.System.Name;
        }
        catch (Exception nameEx) when (nameEx is not OutOfMemoryException)
        {
            name = "#" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        try
        {
            handler(new SceneSystemFault(name, index, ex, tickNumber, consecutive, disabledNow));
        }
        catch (Exception callbackEx) when (callbackEx is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _faultCallbackErrors);
        }
    }
}
