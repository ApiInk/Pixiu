using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pixiu.Config;

/// <summary>
/// 可插拔的统一服务端配置源接口（100% NativeAOT 零反射）。
/// </summary>
/// <remarks>
/// 基座内置 JSON 文件源（<see cref="JsonFilePixiuConfigSource"/>）、环境变量源（<see cref="EnvironmentPixiuConfigSource"/>）、
/// 命令行参数源（<see cref="CommandLinePixiuConfigSource"/>）与内存源（<see cref="InMemoryPixiuConfigSource"/>）；
/// 生产环境若需接入 Nacos、Consul、Etcd 或运维数据库配置中心，业务只需实现本接口并通过 <c>extraSources</c> 注入即可，无需修改节点启动代码。
/// </remarks>
public interface IPixiuConfigSource
{
    /// <summary>配置源可读名称（用于诊断日志与排障追踪，例如 <c>"json:pixiu.gateway.json"</c>、<c>"nacos:prod"</c>）。</summary>
    string Name { get; }

    /// <summary>
    /// 加载当前配置源的全部扁平键值对快照（层级键使用冒号 <c>:</c> 分隔，例如 <c>"TcpPort"</c>、<c>"BattleNodes:0:Host"</c>、<c>"Settings:Region"</c>）。
    /// </summary>
    IReadOnlyDictionary<string, string> LoadFlatKeyValues();

    /// <summary>
    /// 可选的热变更监听订阅；当底层配置发生变化时触发 <paramref name="onChanged"/> 回调。
    /// 若该配置源不支持动态监听，返回 <see langword="null"/>。
    /// </summary>
    IDisposable? Watch(Action onChanged) => null;
}

/// <summary>
/// 基于 <see cref="JsonDocument"/> 的零反射 JSON 文件配置源（支持注释与尾逗号，支持 <see cref="FileSystemWatcher"/> 防抖热更新）。
/// </summary>
public sealed class JsonFilePixiuConfigSource : IPixiuConfigSource
{
    /// <summary>JSON 配置文件路径。</summary>
    public string FilePath { get; }

    /// <summary>文件不存在时是否允许忽略并返回空字典（默认 <see langword="true"/>）。</summary>
    public bool Optional { get; }

    /// <inheritdoc />
    public string Name => $"json:{FilePath}";

    /// <summary>初始化 JSON 文件配置源。</summary>
    public JsonFilePixiuConfigSource(string filePath, bool optional = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        Optional = optional;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> LoadFlatKeyValues()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(FilePath))
        {
            if (Optional) return result;
            throw new FileNotFoundException($"指定的节点配置文件不存在：{FilePath}", FilePath);
        }

        // 文件被编辑器或运维工具原子替换时可能短暂占用，执行极短重试
        byte[] bytes = ReadAllBytesWithRetry(FilePath);
        if (bytes.Length == 0) return result;

        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        FlattenElement(doc.RootElement, prefix: string.Empty, result);
        return result;
    }

    /// <inheritdoc />
    public IDisposable? Watch(Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        var dir = Path.GetDirectoryName(FilePath);
        var fileName = Path.GetFileName(FilePath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
        {
            return null;
        }

        return new DebouncedFileWatch(dir, fileName, onChanged);
    }

    private static byte[] ReadAllBytesWithRetry(string path)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(25);
            }
        }

        return File.ReadAllBytes(path);
    }

    private static void FlattenElement(JsonElement element, string prefix, Dictionary<string, string> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}:{prop.Name}";
                    FlattenElement(prop.Value, key, target);
                }
                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var key = $"{prefix}:{index}";
                    FlattenElement(item, key, target);
                    index++;
                }
                break;

            case JsonValueKind.String:
                target[prefix] = element.GetString() ?? string.Empty;
                break;

            case JsonValueKind.Number:
                target[prefix] = element.GetRawText();
                break;

            case JsonValueKind.True:
                target[prefix] = "true";
                break;

            case JsonValueKind.False:
                target[prefix] = "false";
                break;

            case JsonValueKind.Null:
                target[prefix] = string.Empty;
                break;
        }
    }

    private sealed class DebouncedFileWatch : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _debounceTimer;
        private readonly Action _onChanged;
        private int _disposed;

        public DebouncedFileWatch(string directory, string fileName, Action onChanged)
        {
            _onChanged = onChanged;
            _debounceTimer = new Timer(_ => InvokeSafe(), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnFsEvent;
            _watcher.Created += OnFsEvent;
            _watcher.Renamed += OnFsRenamed;
        }

        private void OnFsEvent(object sender, FileSystemEventArgs e) => ScheduleDebounce();
        private void OnFsRenamed(object sender, RenamedEventArgs e) => ScheduleDebounce();

        private void ScheduleDebounce()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _debounceTimer.Change(120, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void InvokeSafe()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _onChanged();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _debounceTimer.Dispose();
        }
    }
}

/// <summary>
/// 环境变量配置源：自动读取指定前缀（默认 <c>"PIXIU_"</c>）的环境变量，并将双下划线 <c>__</c> 映射为层级分隔符 <c>:</c>。
/// </summary>
/// <remarks>
/// 示例：<c>PIXIU_TCPPORT=20481</c>、<c>PIXIU_GATEWAY_ID=gw-2</c>、<c>PIXIU_CONNECTIONSTRINGS__POSTGRES=Host=...</c>、<c>PIXIU_SETTINGS__REGION=cn-east</c>。
/// </remarks>
public sealed class EnvironmentPixiuConfigSource : IPixiuConfigSource
{
    private readonly string _prefix;
    private readonly IDictionary? _overrideVariables;

    /// <inheritdoc />
    public string Name => $"env:{_prefix}*";

    /// <summary>初始化环境变量配置源（可选传入字典以支持单元测试隔离）。</summary>
    public EnvironmentPixiuConfigSource(string prefix = "PIXIU_", IDictionary? overrideVariables = null)
    {
        _prefix = prefix ?? string.Empty;
        _overrideVariables = overrideVariables;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> LoadFlatKeyValues()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var vars = _overrideVariables ?? Environment.GetEnvironmentVariables();

        foreach (DictionaryEntry entry in vars)
        {
            if (entry.Key is not string rawKey || entry.Value is not string val) continue;
            if (!rawKey.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var trimmed = rawKey[_prefix.Length..];
            if (string.IsNullOrEmpty(trimmed)) continue;

            var normalized = trimmed.Replace("__", ":", StringComparison.Ordinal);
            normalized = PixiuNodeConfigLoader.NormalizeAliasKey(normalized);
            result[normalized] = val;
        }

        return result;
    }
}

/// <summary>
/// 命令行参数配置源：解析 <c>--key value</c>、<c>--key=value</c> 形式并自动兼容历史常用短参数别名（如 <c>--tcp</c>、<c>--port</c>、<c>--id</c>）。
/// </summary>
public sealed class CommandLinePixiuConfigSource : IPixiuConfigSource
{
    private readonly string[] _args;

    /// <inheritdoc />
    public string Name => "cli";

    /// <summary>初始化命令行参数配置源。</summary>
    public CommandLinePixiuConfigSource(string[]? args)
    {
        _args = args ?? [];
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> LoadFlatKeyValues()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _args.Length; i++)
        {
            var token = _args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal)) continue;

            var body = token[2..];
            if (string.IsNullOrEmpty(body)) continue;

            string key;
            string value;
            var eqIdx = body.IndexOf('=');
            if (eqIdx > 0)
            {
                key = body[..eqIdx];
                value = body[(eqIdx + 1)..];
            }
            else if (i + 1 < _args.Length && !_args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                key = body;
                value = _args[++i];
            }
            else
            {
                // 无值布尔开关（如 --maintenance）默认解释为 true
                key = body;
                value = "true";
            }

            result[PixiuNodeConfigLoader.NormalizeAliasKey(key)] = value;
        }

        return result;
    }

    /// <summary>从命令行参数中提取 <c>--config &lt;path&gt;</c> 指定的配置文件路径（若未传则返回 <see langword="null"/>）。</summary>
    public static string? TryGetConfigFilePath(string[]? args)
    {
        if (args is null || args.Length == 0) return null;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                return token["--config=".Length..];
            }

            if (string.Equals(token, "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }
}

/// <summary>
/// 内存字典配置源（适合单元测试、代码覆盖或模拟远程配置中心推送热更新）。
/// </summary>
public sealed class InMemoryPixiuConfigSource : IPixiuConfigSource
{
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _values;
    private readonly List<Action> _listeners = [];

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>初始化内存配置源。</summary>
    public InMemoryPixiuConfigSource(string name = "memory", IEnumerable<KeyValuePair<string, string>>? initial = null)
    {
        Name = name;
        _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (initial is not null)
        {
            foreach (var kv in initial)
            {
                _values[PixiuNodeConfigLoader.NormalizeAliasKey(kv.Key)] = kv.Value;
            }
        }
    }

    /// <summary>写入或更新配置键值（调用 <see cref="NotifyChanged"/> 即可触发热更新监听者重新加载）。</summary>
    public InMemoryPixiuConfigSource Set(string key, string value)
    {
        lock (_lock)
        {
            _values[PixiuNodeConfigLoader.NormalizeAliasKey(key)] = value;
        }

        return this;
    }

    /// <summary>批量替换并主动广播配置变更事件，驱动 <see cref="PixiuConfigWatcher{TConfig}"/> 原子热切。</summary>
    public void NotifyChanged()
    {
        Action[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _listeners];
        }

        foreach (var cb in snapshot)
        {
            cb();
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> LoadFlatKeyValues()
    {
        lock (_lock)
        {
            return new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <inheritdoc />
    public IDisposable Watch(Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        lock (_lock)
        {
            _listeners.Add(onChanged);
        }

        return new Subscription(this, onChanged);
    }

    private void RemoveListener(Action cb)
    {
        lock (_lock)
        {
            _listeners.Remove(cb);
        }
    }

    private sealed class Subscription(InMemoryPixiuConfigSource owner, Action callback) : IDisposable
    {
        public void Dispose() => owner.RemoveListener(callback);
    }
}

/// <summary>
/// NativeAOT 零反射 <c>System.Text.Json</c> 源生成上下文，用于导出或持久化三端标准节点配置 JSON。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PixiuGatewayNodeConfig))]
[JsonSerializable(typeof(PixiuBattleNodeConfig))]
[JsonSerializable(typeof(PixiuOuterNodeConfig))]
[JsonSerializable(typeof(PixiuEndpointConfig))]
public sealed partial class PixiuNodeConfigJsonContext : JsonSerializerContext;

/// <summary>
/// 服务端节点配置分层加载器与零反射绑定器（优先级：<c>默认值 &lt; JSON 文件 &lt; 自定义外部配置源 &lt; 环境变量 &lt; CLI 命令行</c>）。
/// </summary>
public static class PixiuNodeConfigLoader
{
    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["id"] = "NodeId",
        ["node-id"] = "NodeId",
        ["gateway-id"] = "NodeId",
        ["gateway_id"] = "NodeId",
        ["zone"] = "ZoneId",
        ["zone-id"] = "ZoneId",
        ["env"] = "Environment",
        ["bind-ip"] = "BindIp",
        ["tcp"] = "TcpPort",
        ["tcp-port"] = "TcpPort",
        ["udp"] = "UdpPort",
        ["udp-port"] = "UdpPort",
        ["kcp"] = "KcpPort",
        ["kcp-port"] = "KcpPort",
        ["ws"] = "WebSocketPort",
        ["ws-port"] = "WebSocketPort",
        ["ws-path"] = "WebSocketPath",
        ["ws-tls-cert"] = "WebSocketTlsCertPath",
        ["ws-tls-password"] = "WebSocketTlsCertPassword",
        ["metrics"] = "MonitoringHttpPort",
        ["metrics-port"] = "MonitoringHttpPort",
        ["metrics-ip"] = "MonitoringHttpIp",
        ["max-online"] = "MaxOnlineRoles",
        ["max-admit-rate"] = "MaxAdmissionsPerSecond",
        ["max-queue"] = "MaxLoginQueueSize",
        ["compression"] = "CompressionAlgorithm",
        ["maintenance"] = "InitialMaintenance",
        ["maintenance-reason"] = "MaintenanceReason",
        ["audit-dir"] = "AuditLogDirectory",
        ["port"] = "RpcPort",
        ["rpc-port"] = "RpcPort",
        ["tick-ms"] = "TickIntervalMs",
        ["aoi-radius"] = "DefaultAoiViewRadius",
        ["aoi-cell"] = "DefaultAoiCellSize",
        ["stat-sec"] = "StatIntervalSeconds",
        ["wal-dir"] = "WalDirectory",
        ["silo-port"] = "SiloPort",
        ["orleans-gw-port"] = "OrleansGatewayPort",
        ["cluster-id"] = "ClusterId",
        ["service-id"] = "ServiceId",
        ["advertised-ip"] = "AdvertisedIp",
        ["clustering"] = "ClusteringProvider",
        ["clustering-provider"] = "ClusteringProvider",
        ["primary-silo-host"] = "PrimarySiloHost",
        ["primary-silo-port"] = "PrimarySiloPort",
        ["clustering-conn"] = "ClusteringConnectionString",
        ["heartbeat-sec"] = "HeartbeatIntervalSeconds",
    };

    /// <summary>将短参数别名（如 <c>tcp</c>、<c>gateway_id</c>）规范化为标准配置属性名。</summary>
    public static string NormalizeAliasKey(string rawKey)
    {
        if (KeyAliases.TryGetValue(rawKey, out var mapped))
        {
            return mapped;
        }

        // 环境变量常见下划线风格（如 MAX_ONLINE_ROLES）若去掉下划线能命中也统一处理
        var kebab = rawKey.Replace('_', '-');
        if (KeyAliases.TryGetValue(kebab, out mapped))
        {
            return mapped;
        }

        return rawKey;
    }

    /// <summary>将标准节点配置序列化为缩进友好的 JSON 文本（零反射 AOT 安全）。</summary>
    /// <remarks>
    /// 出于安全默认，敏感字段（<c>MonitoringHttpBearerToken</c>、<c>AuthHmacSecretHex</c>、<c>WebSocketTlsCertPassword</c>）非空时输出为 <c>"***"</c>，
    /// 可安全用于日志与诊断导出；若需导出可被重新加载的完整配置，请使用 <see cref="ToJson(PixiuGatewayNodeConfig, bool)"/> 并显式传入 <c>includeSecrets: true</c>。
    /// </remarks>
    public static string ToJson(PixiuGatewayNodeConfig config) => ToJson(config, includeSecrets: false);

    /// <summary>将标准网关节点配置序列化为缩进友好的 JSON 文本（零反射 AOT 安全），可显式选择是否包含敏感字段明文。</summary>
    /// <param name="config">待导出的网关节点配置。</param>
    /// <param name="includeSecrets">为 <see langword="false"/>（默认）时将非空敏感字段脱敏为 <c>"***"</c>；仅在需要完整往返加载时传入 <see langword="true"/>。</param>
    public static string ToJson(PixiuGatewayNodeConfig config, bool includeSecrets)
    {
        ArgumentNullException.ThrowIfNull(config);
        var exported = includeSecrets ? config : config.CloneWithRedactedSecrets();
        return JsonSerializer.Serialize(exported, PixiuNodeConfigJsonContext.Default.PixiuGatewayNodeConfig);
    }

    /// <summary>将标准战斗节点配置序列化为缩进友好的 JSON 文本（默认脱敏）。</summary>
    public static string ToJson(PixiuBattleNodeConfig config) => ToJson(config, includeSecrets: false);

    /// <summary>将标准战斗节点配置序列化为 JSON 文本，可选择是否包含自定义 Settings 明文。</summary>
    public static string ToJson(PixiuBattleNodeConfig config, bool includeSecrets)
    {
        ArgumentNullException.ThrowIfNull(config);
        var exported = includeSecrets ? config : config.CloneWithRedactedSecrets();
        return JsonSerializer.Serialize(exported, PixiuNodeConfigJsonContext.Default.PixiuBattleNodeConfig);
    }

    /// <summary>将标准外围集群节点配置序列化为缩进友好的 JSON 文本（默认脱敏）。</summary>
    public static string ToJson(PixiuOuterNodeConfig config) => ToJson(config, includeSecrets: false);

    /// <summary>将标准外围集群节点配置序列化为 JSON 文本，可选择是否包含连接串明文。</summary>
    public static string ToJson(PixiuOuterNodeConfig config, bool includeSecrets)
    {
        ArgumentNullException.ThrowIfNull(config);
        var exported = includeSecrets ? config : config.CloneWithRedactedSecrets();
        return JsonSerializer.Serialize(exported, PixiuNodeConfigJsonContext.Default.PixiuOuterNodeConfig);
    }

    /// <summary>
    /// 按标准分层优先级加载并校验网关节点配置。
    /// </summary>
    public static PixiuGatewayNodeConfig LoadGatewayConfig(
        string[]? args = null,
        string? defaultConfigFile = "pixiu.gateway.json",
        string envPrefix = "PIXIU_",
        IEnumerable<IPixiuConfigSource>? extraSources = null,
        bool validate = true)
    {
        var sources = BuildDefaultSourceChain(args, defaultConfigFile, envPrefix, extraSources);
        return LoadFromSources<PixiuGatewayNodeConfig>(sources, ApplyToGateway, validate);
    }

    /// <summary>
    /// 按标准分层优先级加载并校验战斗服节点配置。
    /// </summary>
    public static PixiuBattleNodeConfig LoadBattleConfig(
        string[]? args = null,
        string? defaultConfigFile = "pixiu.battle.json",
        string envPrefix = "PIXIU_",
        IEnumerable<IPixiuConfigSource>? extraSources = null,
        bool validate = true)
    {
        var sources = BuildDefaultSourceChain(args, defaultConfigFile, envPrefix, extraSources);
        return LoadFromSources<PixiuBattleNodeConfig>(sources, ApplyToBattle, validate);
    }

    /// <summary>
    /// 按标准分层优先级加载并校验 Orleans 10 外围业务集群节点配置。
    /// </summary>
    public static PixiuOuterNodeConfig LoadOuterConfig(
        string[]? args = null,
        string? defaultConfigFile = "pixiu.outer.json",
        string envPrefix = "PIXIU_",
        IEnumerable<IPixiuConfigSource>? extraSources = null,
        bool validate = true)
    {
        var sources = BuildDefaultSourceChain(args, defaultConfigFile, envPrefix, extraSources);
        return LoadFromSources<PixiuOuterNodeConfig>(sources, ApplyToOuter, validate);
    }

    /// <summary>
    /// 构建支持运行时热更新监听的网关节点配置观察器（任何支持 <see cref="IPixiuConfigSource.Watch"/> 的配置源变更时自动校验并原子热切）。
    /// </summary>
    public static PixiuConfigWatcher<PixiuGatewayNodeConfig> CreateGatewayWatcher(
        IReadOnlyList<IPixiuConfigSource> sources,
        Action<PixiuGatewayNodeConfig, PixiuGatewayNodeConfig>? onReloaded = null,
        Action<Exception>? onReloadError = null) =>
        new(sources, s => LoadFromSources<PixiuGatewayNodeConfig>(s, ApplyToGateway, validate: true), onReloaded, onReloadError);

    /// <summary>
    /// 构建支持运行时热更新监听的战斗服节点配置观察器。
    /// </summary>
    public static PixiuConfigWatcher<PixiuBattleNodeConfig> CreateBattleWatcher(
        IReadOnlyList<IPixiuConfigSource> sources,
        Action<PixiuBattleNodeConfig, PixiuBattleNodeConfig>? onReloaded = null,
        Action<Exception>? onReloadError = null) =>
        new(sources, s => LoadFromSources<PixiuBattleNodeConfig>(s, ApplyToBattle, validate: true), onReloaded, onReloadError);

    /// <summary>
    /// 构建支持运行时热更新监听的 Orleans 外围集群节点配置观察器。
    /// </summary>
    public static PixiuConfigWatcher<PixiuOuterNodeConfig> CreateOuterWatcher(
        IReadOnlyList<IPixiuConfigSource> sources,
        Action<PixiuOuterNodeConfig, PixiuOuterNodeConfig>? onReloaded = null,
        Action<Exception>? onReloadError = null) =>
        new(sources, s => LoadFromSources<PixiuOuterNodeConfig>(s, ApplyToOuter, validate: true), onReloaded, onReloadError);

    /// <summary>
    /// 构建标准优先级配置源链：<c>JSON 文件 &lt; 自定义配置源（Nacos/Consul 等） &lt; 环境变量 &lt; CLI 参数</c>。
    /// </summary>
    public static List<IPixiuConfigSource> BuildDefaultSourceChain(
        string[]? args,
        string? defaultConfigFile,
        string envPrefix,
        IEnumerable<IPixiuConfigSource>? extraSources)
    {
        var list = new List<IPixiuConfigSource>();
        var cliConfigPath = CommandLinePixiuConfigSource.TryGetConfigFilePath(args);
        if (!string.IsNullOrWhiteSpace(cliConfigPath))
        {
            list.Add(new JsonFilePixiuConfigSource(cliConfigPath, optional: false));
        }
        else if (!string.IsNullOrWhiteSpace(defaultConfigFile))
        {
            list.Add(new JsonFilePixiuConfigSource(defaultConfigFile, optional: true));
        }

        if (extraSources is not null)
        {
            list.AddRange(extraSources);
        }

        if (!string.IsNullOrEmpty(envPrefix))
        {
            list.Add(new EnvironmentPixiuConfigSource(envPrefix));
        }

        if (args is { Length: > 0 })
        {
            list.Add(new CommandLinePixiuConfigSource(args));
        }

        return list;
    }

    /// <summary>从自定义配置源序列加载任意强类型节点配置（后者覆盖前者）。</summary>
    public static TConfig LoadFromSources<TConfig>(
        IEnumerable<IPixiuConfigSource> sources,
        Action<TConfig, Dictionary<string, string>> binder,
        bool validate = true)
        where TConfig : class, IPixiuNodeConfig, new()
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(binder);

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            foreach (var kv in source.LoadFlatKeyValues())
            {
                merged[kv.Key] = kv.Value;
            }
        }

        var cfg = new TConfig();
        binder(cfg, merged);
        if (validate)
        {
            cfg.EnsureValid();
        }

        return cfg;
    }

    /// <summary>将合并后的扁平键值零反射绑定到 <see cref="PixiuGatewayNodeConfig"/>。</summary>
    public static void ApplyToGateway(PixiuGatewayNodeConfig c, Dictionary<string, string> m)
    {
        c.NodeId = GetStr(m, nameof(c.NodeId), c.NodeId);
        c.ZoneId = GetInt(m, nameof(c.ZoneId), c.ZoneId);
        c.Environment = GetStr(m, nameof(c.Environment), c.Environment);

        c.BindIp = GetStr(m, nameof(c.BindIp), c.BindIp);
        c.TcpPort = GetInt(m, nameof(c.TcpPort), c.TcpPort);
        c.UdpPort = GetInt(m, nameof(c.UdpPort), c.UdpPort);
        c.KcpPort = GetInt(m, nameof(c.KcpPort), c.KcpPort);
        c.WebSocketPort = GetInt(m, nameof(c.WebSocketPort), c.WebSocketPort);
        c.WebSocketPath = GetStr(m, nameof(c.WebSocketPath), c.WebSocketPath);
        c.WebSocketTlsCertPath = GetStr(m, nameof(c.WebSocketTlsCertPath), c.WebSocketTlsCertPath);
        c.WebSocketTlsCertPassword = GetStr(m, nameof(c.WebSocketTlsCertPassword), c.WebSocketTlsCertPassword);
        c.TcpBacklog = GetInt(m, nameof(c.TcpBacklog), c.TcpBacklog);

        c.MonitoringHttpIp = GetStr(m, nameof(c.MonitoringHttpIp), c.MonitoringHttpIp);
        c.MonitoringHttpPort = GetInt(m, nameof(c.MonitoringHttpPort), c.MonitoringHttpPort);
        c.MonitoringHttpBearerToken = GetStr(m, nameof(c.MonitoringHttpBearerToken), c.MonitoringHttpBearerToken);
        c.MetricsSampleIntervalMs = GetInt(m, nameof(c.MetricsSampleIntervalMs), c.MetricsSampleIntervalMs);
        c.MetricsHistorySeconds = GetInt(m, nameof(c.MetricsHistorySeconds), c.MetricsHistorySeconds);

        c.MaxConnections = GetInt(m, nameof(c.MaxConnections), c.MaxConnections);
        c.IdleTimeoutSeconds = GetInt(m, nameof(c.IdleTimeoutSeconds), c.IdleTimeoutSeconds);
        c.SendTimeoutMs = GetInt(m, nameof(c.SendTimeoutMs), c.SendTimeoutMs);
        c.OutboundShardCount = GetInt(m, nameof(c.OutboundShardCount), c.OutboundShardCount);
        c.OutboundShardByteBudget = GetLong(m, nameof(c.OutboundShardByteBudget), c.OutboundShardByteBudget);
        c.OutboundShardFrameLimit = GetInt(m, nameof(c.OutboundShardFrameLimit), c.OutboundShardFrameLimit);
        c.OutboundMaxCoalesceBatch = GetInt(m, nameof(c.OutboundMaxCoalesceBatch), c.OutboundMaxCoalesceBatch);
        c.OutboundEnableAdaptiveCoalescing = GetBool(m, nameof(c.OutboundEnableAdaptiveCoalescing), c.OutboundEnableAdaptiveCoalescing);
        c.OutboundTargetTickHz = GetInt(m, nameof(c.OutboundTargetTickHz), c.OutboundTargetTickHz);

        c.ValidateCrc32 = GetBool(m, nameof(c.ValidateCrc32), c.ValidateCrc32);
        c.CompressionAlgorithm = GetStr(m, nameof(c.CompressionAlgorithm), c.CompressionAlgorithm);
        c.CompressionThresholdBytes = GetInt(m, nameof(c.CompressionThresholdBytes), c.CompressionThresholdBytes);
        c.EnableAntiReplay = GetBool(m, nameof(c.EnableAntiReplay), c.EnableAntiReplay);
        c.AllowInsecureDevAuth = GetBool(m, nameof(c.AllowInsecureDevAuth), c.AllowInsecureDevAuth);
        c.UseAesGcmAead = GetBool(m, nameof(c.UseAesGcmAead), c.UseAesGcmAead);
        c.AuthHmacSecretHex = GetStr(m, nameof(c.AuthHmacSecretHex), c.AuthHmacSecretHex);
        c.MaxPacketsPerSecPerSession = GetDouble(m, nameof(c.MaxPacketsPerSecPerSession), c.MaxPacketsPerSecPerSession);
        c.MaxAuthPerSecPerIp = GetDouble(m, nameof(c.MaxAuthPerSecPerIp), c.MaxAuthPerSecPerIp);
        c.ReconnectGraceSeconds = GetDouble(m, nameof(c.ReconnectGraceSeconds), c.ReconnectGraceSeconds);

        c.MaxOnlineRoles = GetInt(m, nameof(c.MaxOnlineRoles), c.MaxOnlineRoles);
        c.MaxAdmissionsPerSecond = GetDouble(m, nameof(c.MaxAdmissionsPerSecond), c.MaxAdmissionsPerSecond);
        c.AdmissionBurst = GetDouble(m, nameof(c.AdmissionBurst), c.AdmissionBurst);
        c.MaxLoginQueueSize = GetInt(m, nameof(c.MaxLoginQueueSize), c.MaxLoginQueueSize);
        c.QueueStatusPushIntervalMs = GetInt(m, nameof(c.QueueStatusPushIntervalMs), c.QueueStatusPushIntervalMs);

        c.InitialMaintenance = GetBool(m, nameof(c.InitialMaintenance), c.InitialMaintenance);
        c.MaintenanceReason = GetStr(m, nameof(c.MaintenanceReason), c.MaintenanceReason);
        ReadStringList(m, nameof(c.MaintenanceWhitelistIps), c.MaintenanceWhitelistIps);

        c.AuditLogDirectory = GetStr(m, nameof(c.AuditLogDirectory), c.AuditLogDirectory);
        c.AuditLogMaxFileSizeBytes = GetLong(m, nameof(c.AuditLogMaxFileSizeBytes), c.AuditLogMaxFileSizeBytes);

        ReadEndpoints(m, nameof(c.BattleNodes), c.BattleNodes);
        ReadEndpoints(m, nameof(c.OuterNodes), c.OuterNodes);
        ReadDictionary(m, nameof(c.Settings), c.Settings);
    }

    /// <summary>将合并后的扁平键值零反射绑定到 <see cref="PixiuBattleNodeConfig"/>。</summary>
    public static void ApplyToBattle(PixiuBattleNodeConfig c, Dictionary<string, string> m)
    {
        c.NodeId = GetStr(m, nameof(c.NodeId), c.NodeId);
        c.ZoneId = GetInt(m, nameof(c.ZoneId), c.ZoneId);
        c.Environment = GetStr(m, nameof(c.Environment), c.Environment);

        c.BindIp = GetStr(m, nameof(c.BindIp), c.BindIp);
        c.RpcPort = GetInt(m, nameof(c.RpcPort), c.RpcPort);
        c.TickIntervalMs = GetInt(m, nameof(c.TickIntervalMs), c.TickIntervalMs);
        c.DefaultSceneId = GetLong(m, nameof(c.DefaultSceneId), c.DefaultSceneId);
        c.DefaultAoiCellSize = GetFloat(m, nameof(c.DefaultAoiCellSize), c.DefaultAoiCellSize);
        c.DefaultAoiViewRadius = GetFloat(m, nameof(c.DefaultAoiViewRadius), c.DefaultAoiViewRadius);
        c.StatIntervalSeconds = GetInt(m, nameof(c.StatIntervalSeconds), c.StatIntervalSeconds);
        c.WalDirectory = GetStr(m, nameof(c.WalDirectory), c.WalDirectory);
        c.AuditLogDirectory = GetStr(m, nameof(c.AuditLogDirectory), c.AuditLogDirectory);

        ReadEndpoints(m, nameof(c.OuterEndpoints), c.OuterEndpoints);
        ReadDictionary(m, nameof(c.Settings), c.Settings);
    }

    /// <summary>将合并后的扁平键值零反射绑定到 <see cref="PixiuOuterNodeConfig"/>。</summary>
    public static void ApplyToOuter(PixiuOuterNodeConfig c, Dictionary<string, string> m)
    {
        c.NodeId = GetStr(m, nameof(c.NodeId), c.NodeId);
        c.ZoneId = GetInt(m, nameof(c.ZoneId), c.ZoneId);
        c.Environment = GetStr(m, nameof(c.Environment), c.Environment);

        c.ClusterId = GetStr(m, nameof(c.ClusterId), c.ClusterId);
        c.ServiceId = GetStr(m, nameof(c.ServiceId), c.ServiceId);
        c.BindIp = GetStr(m, nameof(c.BindIp), c.BindIp);
        c.AdvertisedIp = GetStr(m, nameof(c.AdvertisedIp), c.AdvertisedIp);
        c.RpcPort = GetInt(m, nameof(c.RpcPort), c.RpcPort);
        c.SiloPort = GetInt(m, nameof(c.SiloPort), c.SiloPort);
        c.OrleansGatewayPort = GetInt(m, nameof(c.OrleansGatewayPort), c.OrleansGatewayPort);
        c.ClusteringProvider = GetStr(m, nameof(c.ClusteringProvider), c.ClusteringProvider);
        c.PrimarySiloHost = GetStr(m, nameof(c.PrimarySiloHost), c.PrimarySiloHost);
        c.PrimarySiloPort = GetInt(m, nameof(c.PrimarySiloPort), c.PrimarySiloPort);
        c.ClusteringConnectionString = GetStr(m, nameof(c.ClusteringConnectionString), c.ClusteringConnectionString);
        c.HeartbeatIntervalSeconds = GetInt(m, nameof(c.HeartbeatIntervalSeconds), c.HeartbeatIntervalSeconds);
        c.AuditLogDirectory = GetStr(m, nameof(c.AuditLogDirectory), c.AuditLogDirectory);

        ReadDictionary(m, nameof(c.ConnectionStrings), c.ConnectionStrings);
        ReadDictionary(m, nameof(c.Settings), c.Settings);
    }

    private static string GetStr(Dictionary<string, string> m, string key, string def) =>
        m.TryGetValue(key, out var v) ? v : def;

    private static int GetInt(Dictionary<string, string> m, string key, int def) =>
        m.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : def;

    private static long GetLong(Dictionary<string, string> m, string key, long def) =>
        m.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : def;

    private static double GetDouble(Dictionary<string, string> m, string key, double def) =>
        m.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : def;

    private static float GetFloat(Dictionary<string, string> m, string key, float def) =>
        m.TryGetValue(key, out var v) && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : def;

    private static bool GetBool(Dictionary<string, string> m, string key, bool def)
    {
        if (!m.TryGetValue(key, out var v)) return def;
        if (bool.TryParse(v, out var parsed)) return parsed;
        if (v is "1" or "yes" or "YES" or "on" or "ON") return true;
        if (v is "0" or "no" or "NO" or "off" or "OFF") return false;
        return def;
    }

    private static void ReadStringList(Dictionary<string, string> m, string section, List<string> target)
    {
        // 支持逗号分隔环境变量覆盖（例如 PIXIU_MAINTENANCEWHITELISTIPS=127.0.0.1,10.0.0.5）
        if (m.TryGetValue(section, out var csv))
        {
            target.Clear();
            foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                target.Add(part);
            }
            return;
        }

        var prefix = section + ":";
        var indexed = new SortedDictionary<int, string>();
        foreach (var kv in m)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = kv.Key[prefix.Length..];
            if (int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                indexed[idx] = kv.Value;
            }
        }

        if (indexed.Count > 0)
        {
            target.Clear();
            foreach (var v in indexed.Values)
            {
                if (!string.IsNullOrWhiteSpace(v)) target.Add(v.Trim());
            }
        }
    }

    private static void ReadEndpoints(Dictionary<string, string> m, string section, List<PixiuEndpointConfig> target)
    {
        var prefix = section + ":";
        var byIndex = new SortedDictionary<int, PixiuEndpointConfig>();

        foreach (var kv in m)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = kv.Key[prefix.Length..];
            var sep = rest.IndexOf(':');
            if (sep <= 0) continue;
            if (!int.TryParse(rest[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)) continue;

            if (!byIndex.TryGetValue(idx, out var ep))
            {
                ep = new PixiuEndpointConfig();
                byIndex[idx] = ep;
            }

            var prop = rest[(sep + 1)..];
            if (string.Equals(prop, nameof(PixiuEndpointConfig.Name), StringComparison.OrdinalIgnoreCase))
                ep.Name = kv.Value;
            else if (string.Equals(prop, nameof(PixiuEndpointConfig.Host), StringComparison.OrdinalIgnoreCase))
                ep.Host = kv.Value;
            else if (string.Equals(prop, nameof(PixiuEndpointConfig.Port), StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                ep.Port = p;
            else if (string.Equals(prop, nameof(PixiuEndpointConfig.Enabled), StringComparison.OrdinalIgnoreCase) &&
                     bool.TryParse(kv.Value, out var en))
                ep.Enabled = en;
        }

        if (byIndex.Count > 0)
        {
            target.Clear();
            target.AddRange(byIndex.Values);
        }
    }

    private static void ReadDictionary(Dictionary<string, string> m, string section, Dictionary<string, string> target)
    {
        var prefix = section + ":";
        foreach (var kv in m)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var subKey = kv.Key[prefix.Length..];
            if (!string.IsNullOrEmpty(subKey))
            {
                target[subKey] = kv.Value;
            }
        }
    }
}

/// <summary>
/// 支持运行时动态热更新的强类型节点配置观察器（内置不可变快照切换与非法配置隔离回滚）。
/// </summary>
/// <typeparam name="TConfig">强类型节点配置类型。</typeparam>
public sealed class PixiuConfigWatcher<TConfig> : IDisposable
    where TConfig : class, IPixiuNodeConfig
{
    private readonly IReadOnlyList<IPixiuConfigSource> _sources;
    private readonly Func<IReadOnlyList<IPixiuConfigSource>, TConfig> _loader;
    private readonly ConfigSnapshotStore<TConfig> _store;
    private readonly List<IDisposable> _watchHandles = [];
    private readonly Action<TConfig, TConfig>? _onReloaded;
    private readonly Action<Exception>? _onReloadError;
    private readonly object _reloadLock = new();
    private int _disposed;

    /// <summary>当前正在生效的最新合法节点配置快照（无锁读取）。</summary>
    public TConfig Current => _store.Current;

    /// <summary>当前已成功热切的版本号（初始加载为 1）。</summary>
    public long Version => _store.VersionInfo.Version;

    /// <summary>初始化节点配置观察器并立即执行首轮加载与校验。</summary>
    public PixiuConfigWatcher(
        IReadOnlyList<IPixiuConfigSource> sources,
        Func<IReadOnlyList<IPixiuConfigSource>, TConfig> loader,
        Action<TConfig, TConfig>? onReloaded = null,
        Action<Exception>? onReloadError = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(loader);

        _sources = sources;
        _loader = loader;
        _onReloaded = onReloaded;
        _onReloadError = onReloadError;

        var initial = _loader(_sources);
        _store = new ConfigSnapshotStore<TConfig>(initial);

        foreach (var src in _sources)
        {
            var handle = src.Watch(ReloadSafe);
            if (handle is not null)
            {
                _watchHandles.Add(handle);
            }
        }
    }

    /// <summary>
    /// 主动触发一次重新加载与自检；若新配置不合法则安全保留旧快照并通知 <c>onReloadError</c>，绝不导致线上崩溃。
    /// </summary>
    public bool TryReload()
    {
        lock (_reloadLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            try
            {
                var prev = _store.Current;
                var next = _loader(_sources);
                _store.Swap(next);

                // 快照已原子生效；回调异常不得把成功重载报告为失败，也不得回滚已生效配置。
                try
                {
                    _onReloaded?.Invoke(prev, next);
                }
                catch (Exception callbackEx)
                {
                    _onReloadError?.Invoke(callbackEx);
                }
                return true;
            }
            catch (Exception ex)
            {
                _onReloadError?.Invoke(ex);
                return false;
            }
        }
    }

    private void ReloadSafe() => _ = TryReload();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var handle in _watchHandles)
        {
            handle.Dispose();
        }
        _watchHandles.Clear();
    }
}
