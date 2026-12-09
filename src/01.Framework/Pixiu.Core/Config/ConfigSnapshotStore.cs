using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Pixiu.Config;

/// <summary>
/// 配置快照的版本元数据记录。
/// </summary>
/// <param name="Version">单调递增的内部版本号，初始快照为 1。</param>
/// <param name="Tag">可读的版本标签（例如 Git Commit、构建号或 <c>v1</c>）。</param>
/// <param name="LoadedUnixMs">该配置快照完成加载并生效时的 UTC 毫秒时间戳。</param>
public sealed record ConfigVersionInfo(long Version, string Tag, long LoadedUnixMs);

/// <summary>
/// 无锁、支持原子切换的不可变配置快照存储容器（100% NativeAOT 兼容，零反射）。
/// </summary>
/// <typeparam name="TSnapshot">不可变配置快照的引用类型。</typeparam>
/// <remarks>
/// <list type="bullet">
/// <item><description>高频模拟线程通过 <c>Volatile.Read</c> 在 O(1) 时间内无锁读取 <see cref="Current"/>，保证单个 Tick 内看到一致且无撕裂的配置视图。</description></item>
/// <item><description>在线热更新时通过 <c>Interlocked.Exchange</c> 原子替换整份不可变快照，无需停服或阻塞游戏主循环。</description></item>
/// <item><description>原生支持 <c>System.Text.Json</c> 源生成的 <see cref="JsonTypeInfo{T}"/>，实现 AOT 安全的 JSON / Luban 配置表加载。</description></item>
/// </list>
/// </remarks>
public sealed class ConfigSnapshotStore<TSnapshot> where TSnapshot : class
{
    private sealed class Holder(TSnapshot snapshot, ConfigVersionInfo version)
    {
        public readonly TSnapshot Snapshot = snapshot;
        public readonly ConfigVersionInfo Version = version;
    }

    private Holder _current;
    private long _versionSeq = 1;

    /// <summary>
    /// 获取当前生效的不可变配置快照（无锁 O(1) 读取）。
    /// </summary>
    public TSnapshot Current => Volatile.Read(ref _current).Snapshot;

    /// <summary>
    /// 获取当前生效配置快照对应的版本元数据。
    /// </summary>
    public ConfigVersionInfo VersionInfo => Volatile.Read(ref _current).Version;

    /// <summary>
    /// 当配置快照完成原子切换热更新后触发的通知事件。
    /// </summary>
    public event Action<TSnapshot, ConfigVersionInfo>? Reloaded;

    /// <summary>
    /// 使用初始不可变配置快照初始化配置存储容器。
    /// </summary>
    /// <param name="initialSnapshot">初始配置快照实例，不能为 <see langword="null"/>。</param>
    /// <param name="initialTag">初始版本标签，默认为 <c>"v1"</c>。</param>
    public ConfigSnapshotStore(TSnapshot initialSnapshot, string initialTag = "v1")
    {
        ArgumentNullException.ThrowIfNull(initialSnapshot);
        _current = new Holder(
            initialSnapshot,
            new ConfigVersionInfo(1, initialTag, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    /// <summary>
    /// 原子切换至新的不可变配置快照并递增版本号，随后触发 <see cref="Reloaded"/> 事件。
    /// </summary>
    /// <param name="nextSnapshot">新构建的不可变配置快照实例，不能为 <see langword="null"/>。</param>
    /// <param name="tag">可选的版本标签；若为 <see langword="null"/> 则自动生成 <c>v{Version}</c>。</param>
    /// <returns>新快照对应的 <see cref="ConfigVersionInfo"/>。</returns>
    public ConfigVersionInfo Swap(TSnapshot nextSnapshot, string? tag = null)
    {
        ArgumentNullException.ThrowIfNull(nextSnapshot);
        var ver = Interlocked.Increment(ref _versionSeq);
        var info = new ConfigVersionInfo(ver, tag ?? $"v{ver}", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Interlocked.Exchange(ref _current, new Holder(nextSnapshot, info));
        Reloaded?.Invoke(nextSnapshot, info);
        return info;
    }

    /// <summary>
    /// 使用 <c>System.Text.Json</c> 源生成元数据反序列化 JSON 字符串并原子热更新当前配置快照。
    /// </summary>
    /// <param name="json">待解析的 JSON 配置文本。</param>
    /// <param name="typeInfo">源生成的 <see cref="JsonTypeInfo{T}"/>，确保 NativeAOT 下零反射反序列化。</param>
    /// <param name="tag">可选的版本标签。</param>
    /// <returns>热更新后生效的 <see cref="ConfigVersionInfo"/>。</returns>
    public ConfigVersionInfo ReloadFromJson(string json, JsonTypeInfo<TSnapshot> typeInfo, string? tag = null)
    {
        var parsed = JsonSerializer.Deserialize(json, typeInfo)
            ?? throw new InvalidDataException($"Failed to deserialize config snapshot {typeof(TSnapshot).Name}.");
        return Swap(parsed, tag);
    }
}
