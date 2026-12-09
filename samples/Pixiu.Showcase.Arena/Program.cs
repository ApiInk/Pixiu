using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;
using Pixiu.Showcase.Arena;
using Pixiu.Transport;

// 支持命令行与环境变量端口配置（兼容本地直接运行与 docker compose 一键启动）
var httpPort = ParseIntArg(args, "--http-port", ParseEnvInt("PIXIU_HTTP_PORT", 15000));
var wsPort = ParseIntArg(args, "--ws-port", ParseEnvInt("PIXIU_WS_PORT", 20884));
var rpcPort = ParseIntArg(args, "--rpc-port", ParseEnvInt("PIXIU_RPC_PORT", 20990));
var initialBots = ParseIntArg(args, "--bots", ParseEnvInt("PIXIU_INITIAL_BOTS", 150));
var bindIp = ParseStrArg(args, "--bind", Environment.GetEnvironmentVariable("PIXIU_BIND_IP") ?? "127.0.0.1");

const string gatewayId = "gw-showcase-1";
const string battleNodeId = "battle-showcase-1";
const long showcaseSceneId = 100001;

// 1. 启动 20Hz 权威实时战斗服（DualRingGridAoi + Sector2D + Obb2D + [PixiuBinary] + [PixiuHandler]）
await using var battleServer = new ArenaBattleServer(new IPEndPoint(IPAddress.Loopback, rpcPort), initialBots);
battleServer.Start();
var boundRpc = battleServer.BoundEndPoint!;

// 2. 启动 Gateway -> Battle 真实 InternalRpc 战斗面直连桥接器
await using var battleBridge = new BattlePlaneBridge(gatewayId);
await battleBridge.ConnectBattleNodeAsync(battleNodeId, boundRpc);

// 3. 准备内嵌单文件 HTML5 Canvas 界面，直接挂载在 Pixiu.Gateway 内置 MonitoringHttpServer 的 /demo 路径（零 Nginx！）
var demoHtml = LoadDemoHtml()
    .Replace("__PIXIU_WS_PORT__", wsPort.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

var gwOptions = new GatewayOptions
{
    GatewayId = gatewayId,
    Protocol = new ProtocolOptions
    {
        ValidateCrc32 = true,
        Cipher = NoOpPacketCipher.Instance,
    },
    MonitoringHttpIp = bindIp,
    MonitoringHttpPort = httpPort,
    MetricsSampleIntervalMs = 500, // 500ms 高频采样，让右侧实时内存/GC心电图/P99柱状图丝滑跳动
    OutboundEnableAdaptiveCoalescing = true,
    OutboundTargetTickHz = 20,
    ReconnectGraceSeconds = 15, // 开启真实 15s 断线宽限期（SessionHoldManager），支持前端“GM踢线/15s无感重连”演示！
};
gwOptions.MapStaticHtml("/demo", demoHtml);
gwOptions.MapStaticHtml("/", demoHtml);

gwOptions.Transport.Listeners.Add(new ListenEndpointOptions
{
    Ip = bindIp,
    Port = wsPort,
    Protocol = TransportProtocol.WebSocket,
});

var authenticator = new ShowcaseAuthenticator(battleServer, gatewayId, battleNodeId, showcaseSceneId);
var lifecycle = new ShowcaseLifecycleObserver(battleServer);
var routeTable = PixiuGeneratedProtocol.CreateRouteTable();

await using var gateway = new GatewayServer(
    gwOptions,
    routeTable: routeTable,
    authenticator: authenticator,
    battleForwarder: battleBridge,
    lifecycleObserver: lifecycle);

battleBridge.AttachOutbound(gateway.Outbound);
gateway.Start();

var boundWsPort = gateway.GetBoundEndPoint(TransportProtocol.WebSocket)!.Port;
var boundHttpPort = gateway.MonitoringEndPoint!.Port;
var displayHost = bindIp == "0.0.0.0" ? "localhost" : bindIp;

Console.WriteLine();
Console.WriteLine("==========================================================================");
Console.WriteLine("  PIXIU (貔貅) 1.3.0 — 30 秒实时可视化竞技场 Showcase（内置 /demo 托管）");
Console.WriteLine("==========================================================================");
Console.WriteLine($"  ▶ 浏览器打开 Demo  : http://{displayHost}:{boundHttpPort}/demo");
Console.WriteLine($"  ▶ 实时监控快照 API : http://{displayHost}:{boundHttpPort}/api/metrics/snapshot");
Console.WriteLine($"  ▶ WebSocket 网关   : ws://{displayHost}:{boundWsPort}/ws  (14B + CRC32 + [PixiuBinary])");
Console.WriteLine($"  ▶ 战斗服 InternalRpc: 127.0.0.1:{boundRpc.Port}  (20Hz DualRingGridAoi + Sector2D + Obb2D)");
Console.WriteLine("--------------------------------------------------------------------------");
Console.WriteLine("  操作: WASD移动 | 左键/空格 Sector2D 扇形 | 右键/E Obb2D 贯穿光束 | 点击角色查 AOI 双环");
Console.WriteLine("  压测: 全图 50/150/300/500 实体压测 | 模拟弱网 0~30% 丢包 | GM 踢线 + 15s 无感重连 (ReconnectReq 1007)");
Console.WriteLine("  按 Ctrl+C 优雅停止。");
Console.WriteLine("==========================================================================");

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, shutdown.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("\n[Pixiu Showcase] 正在优雅停止网关与战斗服...");
}

static string LoadDemoHtml()
{
    var asm = Assembly.GetExecutingAssembly();
    using var stream = asm.GetManifestResourceStream("Pixiu.Showcase.Arena.wwwroot.index.html");
    if (stream is not null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"), Encoding.UTF8);
}

static int ParseIntArg(string[] cliArgs, string flag, int fallback)
{
    for (var i = 0; i < cliArgs.Length - 1; i++)
    {
        if (string.Equals(cliArgs[i], flag, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(cliArgs[i + 1], out var val))
        {
            return val;
        }
    }

    return fallback;
}

static string ParseStrArg(string[] cliArgs, string flag, string fallback)
{
    for (var i = 0; i < cliArgs.Length - 1; i++)
    {
        if (string.Equals(cliArgs[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return cliArgs[i + 1];
        }
    }

    return fallback;
}

static int ParseEnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), out var val) ? val : fallback;

file sealed class ShowcaseAuthenticator(
    ArenaBattleServer battle,
    string gatewayId,
    string battleNodeId,
    long sceneId) : IGatewayAuthenticator
{
    private long _nextRoleId = 10_000;

    public ValueTask<AuthResult> AuthenticateAsync(GatewaySession session, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var roleId = Interlocked.Increment(ref _nextRoleId);
        battle.EnqueuePlayerJoin(roleId, gatewayId, sceneId);
        return ValueTask.FromResult(new AuthResult(
            Success: true,
            PlayerId: roleId,
            RoleId: roleId,
            CryptoSeed: 0,
            InitialSceneKey: "showcase:arena:1",
            InitialBattleNodeId: battleNodeId,
            InitialSceneId: sceneId));
    }
}

file sealed class ShowcaseLifecycleObserver(ArenaBattleServer battle) : ISessionLifecycleObserver
{
    public ValueTask OnSessionResumedAsync(GatewaySession resumedSession, CancellationToken ct) =>
        ValueTask.CompletedTask;

    public ValueTask OnHeldSessionExpiredAsync(HeldSessionRecord expiredRecord, CancellationToken ct)
    {
        battle.EnqueuePlayerLeave(expiredRecord.RoleId);
        return ValueTask.CompletedTask;
    }
}
