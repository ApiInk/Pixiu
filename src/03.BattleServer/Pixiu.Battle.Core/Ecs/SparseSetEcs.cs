using System.Runtime.CompilerServices;

namespace Pixiu.Ecs;

/// <summary>
/// 带代际版本号的 64 位 ECS 实体句柄：低 32 位存储槽位索引（<see cref="Index"/>），高 32 位存储代际版本号（<see cref="Version"/>）。
/// </summary>
/// <remarks>
/// 当已销毁实体的槽位索引被后续新实体回收复用时，代际版本号会递增，从而在 O(1) 时间内彻底杜绝悬空引用误操作。
/// </remarks>
public readonly struct Entity : IEquatable<Entity>
{
    /// <summary>表示空实体/无效实体的哨兵常量（原始值恒为 0）。</summary>
    public static readonly Entity Null;

    /// <summary>打包后的 64 位原始句柄值（高 32 位版本号，低 32 位槽位索引）。</summary>
    public readonly ulong Raw;

    /// <summary>获取实体在世界数组中的槽位索引（低 32 位）。</summary>
    public int Index => (int)(Raw & 0xFFFFFFFFUL);
    /// <summary>获取实体的代际版本号（高 32 位）。</summary>
    public int Version => (int)(Raw >> 32);
    /// <summary>指示当前句柄是否为空实体（<see cref="Null"/>）。</summary>
    public bool IsNull => Raw == 0;

    /// <summary>
    /// 使用指定槽位索引与代际版本号构造实体句柄。
    /// </summary>
    /// <param name="index">实体槽位索引。</param>
    /// <param name="version">实体代际版本号。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity(int index, int version)
    {
        Raw = ((ulong)(uint)version << 32) | (uint)index;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Entity other) => Raw == other.Raw;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Entity e && e.Raw == Raw;
    /// <inheritdoc />
    public override int GetHashCode() => Raw.GetHashCode();
    /// <summary>判断两个实体句柄是否指向同一代际的同一实体。</summary>
    public static bool operator ==(Entity left, Entity right) => left.Raw == right.Raw;
    /// <summary>判断两个实体句柄是否不相等。</summary>
    public static bool operator !=(Entity left, Entity right) => left.Raw != right.Raw;
    /// <inheritdoc />
    public override string ToString() => IsNull ? "Entity(Null)" : $"Entity({Index}:v{Version})";
}

/// <summary>
/// 编译期泛型静态字段驱动的组件类型 ID 分配器（零反射，100% 兼容 NativeAOT）。
/// </summary>
internal static class ComponentTypeRegistry
{
    private static int _nextId;
    public static int AllocateId() => Interlocked.Increment(ref _nextId) - 1;
}

internal static class ComponentTypeId<T>
{
    public static readonly int Id = ComponentTypeRegistry.AllocateId();
}

internal interface IComponentPool
{
    int Count { get; }
    bool RemoveByIndex(int entityIndex);
    void Clear();
}

/// <summary>
/// 高性能 Sparse-Set（稀疏集）组件存储池，为单一组件类型 <typeparamref name="T"/> 提供极速遍历与 O(1) 随机增删查改。
/// </summary>
/// <typeparam name="T">存储的组件类型，同时支持高频非托管结构体与低频托管引用对象。</typeparam>
/// <remarks>
/// 内存布局与算法设计：
/// <list type="bullet">
/// <item><description><b>紧密数组（Dense）</b>：<c>T[]</c> 与 <c>Entity[]</c> 一一对齐连续排列，支持通过 <see cref="Values"/> 与 <see cref="Entities"/> 以 CPU 缓存友好的 <c>Span&lt;T&gt;</c> 线性扫表。</description></item>
/// <item><description><b>稀疏索引数组（Sparse）</b>：以实体槽位索引直查紧密数组下标，使 <see cref="Has"/> / <see cref="Get"/> / <see cref="Set"/> / <see cref="Remove"/> 均为 O(1) 复杂度；删除时采用尾部交换（Swap-with-Last），无须 Archetype Chunk 搬迁。</description></item>
/// </list>
/// </remarks>
public sealed class ComponentPool<T> : IComponentPool
{
    private const int EmptySlot = -1;

    private int[] _sparse;
    private Entity[] _denseEntities;
    private T[] _denseValues;
    private int _count;

    /// <summary>获取当前池中存储的活跃组件数量。</summary>
    public int Count => _count;

    /// <summary>获取持有该组件的全部实体的只读连续切片，与 <see cref="Values"/> 按下标严格一一对应。</summary>
    public ReadOnlySpan<Entity> Entities => _denseEntities.AsSpan(0, _count);

    /// <summary>获取组件数据的可变连续切片，与 <see cref="Entities"/> 按下标 1:1 对齐，适合在热循环中直接零拷贝遍历修改。</summary>
    public Span<T> Values => _denseValues.AsSpan(0, _count);

    /// <summary>
    /// 初始化 Sparse-Set 组件池并预分配稀疏数组与紧密数组初始容量。
    /// </summary>
    /// <param name="initialSparseCapacity">稀疏索引数组初始长度。</param>
    /// <param name="initialDenseCapacity">紧密数据数组初始长度。</param>
    public ComponentPool(int initialSparseCapacity = 1024, int initialDenseCapacity = 256)
    {
        _sparse = new int[initialSparseCapacity];
        Array.Fill(_sparse, EmptySlot);
        _denseEntities = new Entity[initialDenseCapacity];
        _denseValues = new T[initialDenseCapacity];
    }

    /// <summary>
    /// O(1) 判断指定代际实体是否持有当前组件。
    /// </summary>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>若实体持有该组件且版本号匹配则返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(Entity entity)
    {
        var idx = entity.Index;
        if ((uint)idx >= (uint)_sparse.Length) return false;
        var denseIdx = _sparse[idx];
        return denseIdx >= 0 && _denseEntities[denseIdx] == entity;
    }

    /// <summary>
    /// O(1) 获取指定实体组件数据的可变引用；若实体未挂载该组件则抛出 <see cref="KeyNotFoundException"/>。
    /// </summary>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>紧密数组中对应组件元素的可变引用。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T Get(Entity entity)
    {
        var idx = entity.Index;
        var denseIdx = _sparse[idx];
        if ((uint)denseIdx >= (uint)_count || _denseEntities[denseIdx] != entity)
        {
            throw new KeyNotFoundException($"Entity {entity} does not have component {typeof(T).Name}.");
        }

        return ref _denseValues[denseIdx];
    }

    /// <summary>
    /// O(1) 尝试读取指定实体的组件副本。
    /// </summary>
    /// <param name="entity">目标实体句柄。</param>
    /// <param name="value">存在时输出组件值，否则输出类型默认值。</param>
    /// <returns>实体持有该组件时返回 <c>true</c>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(Entity entity, out T value)
    {
        var idx = entity.Index;
        if ((uint)idx < (uint)_sparse.Length)
        {
            var denseIdx = _sparse[idx];
            if (denseIdx >= 0 && _denseEntities[denseIdx] == entity)
            {
                value = _denseValues[denseIdx];
                return true;
            }
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// O(1) 为指定实体设置组件值；若已存在则原地覆盖，否则追加至紧密数组末尾并建立稀疏映射。
    /// </summary>
    /// <param name="entity">目标实体句柄。</param>
    /// <param name="value">待写入的组件值。</param>
    /// <returns>紧密数组中该组件元素的可变引用。</returns>
    public ref T Set(Entity entity, in T value)
    {
        var idx = entity.Index;
        EnsureSparseCapacity(idx + 1);

        var denseIdx = _sparse[idx];
        if (denseIdx >= 0 && _denseEntities[denseIdx] == entity)
        {
            _denseValues[denseIdx] = value;
            return ref _denseValues[denseIdx];
        }

        EnsureDenseCapacity(_count + 1);
        denseIdx = _count++;
        _sparse[idx] = denseIdx;
        _denseEntities[denseIdx] = entity;
        _denseValues[denseIdx] = value;
        return ref _denseValues[denseIdx];
    }

    /// <summary>
    /// O(1) 移除指定代际实体的组件，底层通过末尾元素交换（Swap-with-Last）保持紧密数组无空洞。
    /// </summary>
    /// <param name="entity">目标实体句柄。</param>
    /// <returns>若原本存在该组件并成功移除则返回 <c>true</c>。</returns>
    public bool Remove(Entity entity)
    {
        var idx = entity.Index;
        if ((uint)idx >= (uint)_sparse.Length) return false;
        var denseIdx = _sparse[idx];
        if (denseIdx < 0 || _denseEntities[denseIdx] != entity) return false;

        RemoveDenseAt(idx, denseIdx);
        return true;
    }

    /// <summary>
    /// 按实体槽位索引直接移除组件（供 <see cref="EcsWorld"/> 销毁实体时批量清理各组件池调用）。
    /// </summary>
    /// <param name="entityIndex">实体槽位索引。</param>
    /// <returns>若该槽位原本存在组件并成功移除则返回 <c>true</c>。</returns>
    public bool RemoveByIndex(int entityIndex)
    {
        if ((uint)entityIndex >= (uint)_sparse.Length) return false;
        var denseIdx = _sparse[entityIndex];
        if (denseIdx < 0) return false;

        RemoveDenseAt(entityIndex, denseIdx);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveDenseAt(int entityIndex, int denseIdx)
    {
        var lastDenseIdx = --_count;
        if (denseIdx != lastDenseIdx)
        {
            var movedEntity = _denseEntities[lastDenseIdx];
            _denseEntities[denseIdx] = movedEntity;
            _denseValues[denseIdx] = _denseValues[lastDenseIdx];
            _sparse[movedEntity.Index] = denseIdx;
        }

        _denseEntities[lastDenseIdx] = Entity.Null;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _denseValues[lastDenseIdx] = default!;
        }

        _sparse[entityIndex] = EmptySlot;
    }

    /// <summary>
    /// 清空当前组件池的全部数据与稀疏映射（对于包含引用的类型自动清空引用以避免 GC 滞留）。
    /// </summary>
    public void Clear()
    {
        for (var i = 0; i < _count; i++)
        {
            _sparse[_denseEntities[i].Index] = EmptySlot;
        }

        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(_denseValues, 0, _count);
        }

        Array.Clear(_denseEntities, 0, _count);
        _count = 0;
    }

    private void EnsureSparseCapacity(int required)
    {
        if (required <= _sparse.Length) return;
        var oldLen = _sparse.Length;
        var newLen = Math.Max(required, oldLen * 2);
        Array.Resize(ref _sparse, newLen);
        Array.Fill(_sparse, EmptySlot, oldLen, newLen - oldLen);
    }

    private void EnsureDenseCapacity(int required)
    {
        if (required <= _denseValues.Length) return;
        var newLen = Math.Max(required, _denseValues.Length * 2);
        Array.Resize(ref _denseEntities, newLen);
        Array.Resize(ref _denseValues, newLen);
    }
}
