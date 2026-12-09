using Pixiu.Config;
using Pixiu.Gateway.Core;
using Microsoft.Extensions.Logging;

// =========================================================================
// Pixiu NativeAOT 多协议双平面游戏网关启动入口
// 支持 JSON / 环境变量(PIXIU_*) / CLI(--tcp/--ws/--config) 分层配置与动态热更
// =========================================================================

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(LogLevel.Information);
    builder.AddSimpleConsole(o => o.SingleLine = true);
});
var logger = loggerFactory.CreateLogger("PixiuGatewayApp");

// 按 默认值 < pixiu.gateway.json < PIXIU_* 环境变量 < CLI 参数 优先级加载并自检（Fail-Fast）
var sources = PixiuNodeConfigLoader.BuildDefaultSourceChain(args, "pixiu.gateway.json", "PIXIU_", extraSources: null);
GatewayServer? liveGateway = null;
using var configWatcher = PixiuNodeConfigLoader.CreateGatewayWatcher(
    sources,
    onReloaded: (_, next) =>
    {
        liveGateway?.ApplyDynamicConfig(next);
        logger.LogInformation("网关动态配置已热更新：Maintenance={Maint}, MaxOnline={MaxOnline}, AdmitRate={Rate}/s",
            next.InitialMaintenance, next.MaxOnlineRoles, next.MaxAdmissionsPerSecond);
    },
    onReloadError: ex => logger.LogError(ex, "热更新网关配置校验失败，已保留上一版合法快照"));

var nodeConfig = configWatcher.Current;
var options = nodeConfig.ToGatewayOptions();
IGatewayAuthenticator? authenticator = !string.IsNullOrWhiteSpace(nodeConfig.AuthHmacSecretHex)
    ? new HmacTicketGatewayAuthenticator(Convert.FromHexString(nodeConfig.AuthHmacSecretHex.Trim()))
    : null;

// 可选：按需接入 BattlePlaneBridge 与 OuterPlaneBridge（通过 Pixiu.InternalRpc 连接战斗服与 Orleans 外围集群）
await using var gateway = new GatewayServer(options, authenticator: authenticator, logger: logger);
liveGateway = gateway;
gateway.Start();

Console.WriteLine(
    $"网关 [{nodeConfig.NodeId}] 已启动：TCP={nodeConfig.TcpPort}, UDP={nodeConfig.UdpPort}, KCP={nodeConfig.KcpPort}, " +
    $"WS={nodeConfig.WebSocketPort}({nodeConfig.WebSocketPath}), 监控=http://{nodeConfig.MonitoringHttpIp}:{nodeConfig.MonitoringHttpPort}/metrics");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
await gateway.DrainAndStopAsync(TimeSpan.FromSeconds(5));
