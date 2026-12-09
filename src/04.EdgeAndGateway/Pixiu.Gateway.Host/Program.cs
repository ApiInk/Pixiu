using System.Diagnostics;
using System.Net;
using Pixiu.Config;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Microsoft.Extensions.Logging;

// Pixiu NativeAOT 多协议网关宿主（支持统一节点配置、JSON/ENV/CLI 分层覆盖、动态热更、TCP/UDP/KCP/WS 与 HTTP 监控）
ApplyAffinity(ParseStrArg(args, "--affinity", ""));

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(LogLevel.Information);
    builder.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss.fff ";
    });
});

var logger = loggerFactory.CreateLogger("Pixiu.Gateway.Host");
var sources = PixiuNodeConfigLoader.BuildDefaultSourceChain(args, "pixiu.gateway.json", "PIXIU_", extraSources: null);
GatewayServer? liveGateway = null;
using var configWatcher = PixiuNodeConfigLoader.CreateGatewayWatcher(
    sources,
    onReloaded: (_, next) => liveGateway?.ApplyDynamicConfig(next),
    onReloadError: ex => logger.LogError(ex, "[Gateway] 配置热更新校验失败，保留上一版快照"));

var nodeConfig = configWatcher.Current;
var options = nodeConfig.ToGatewayOptions();
IGatewayAuthenticator? authenticator = !string.IsNullOrWhiteSpace(nodeConfig.AuthHmacSecretHex)
    ? new HmacTicketGatewayAuthenticator(Convert.FromHexString(nodeConfig.AuthHmacSecretHex.Trim()))
    : null;

var battleEndpointArg = ParseStrArg(args, "--battle", "");
BattlePlaneBridge? bridge = null;
IBattlePlaneForwarder battleForwarder;
var echoOuter = new EchoOuterForwarder();

if (!string.IsNullOrEmpty(battleEndpointArg))
{
    var ep = IPEndPoint.Parse(battleEndpointArg);
    bridge = new BattlePlaneBridge(nodeConfig.NodeId);
    await bridge.ConnectBattleNodeAsync("battle-1", ep);
    battleForwarder = bridge;
    logger.LogInformation("Connected to standalone Battle Server battle-1 at {EndPoint}", ep);
}
else if (nodeConfig.BattleNodes.FirstOrDefault(n => n.Enabled) is { } firstBattle)
{
    var ep = firstBattle.ToIPEndPoint();
    var battleName = string.IsNullOrWhiteSpace(firstBattle.Name) ? "battle-1" : firstBattle.Name;
    bridge = new BattlePlaneBridge(nodeConfig.NodeId);
    await bridge.ConnectBattleNodeAsync(battleName, ep);
    battleForwarder = bridge;
    logger.LogInformation("Connected to standalone Battle Server {Name} at {EndPoint}", battleName, ep);
}
else
{
    battleForwarder = echoOuter;
}

await using var gateway = new GatewayServer(
    options,
    authenticator: authenticator,
    battleForwarder: battleForwarder,
    outerForwarder: echoOuter,
    logger: logger);
liveGateway = gateway;

bridge?.AttachOutbound(gateway.Outbound);
gateway.Start();

Console.WriteLine(
    $"GATEWAY_READY id={nodeConfig.NodeId} tcp={nodeConfig.TcpPort} ws={nodeConfig.WebSocketPort}({nodeConfig.WebSocketPath}) " +
    $"metrics={nodeConfig.MonitoringHttpPort} battle={(string.IsNullOrEmpty(battleEndpointArg) ? "echo" : battleEndpointArg)}");
Console.Out.Flush();

using var stopCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopCts.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, stopCts.Token);
}
catch (OperationCanceledException)
{
    // 优雅停机
}

await gateway.DrainAndStopAsync(TimeSpan.FromSeconds(5));
if (bridge is not null) await bridge.DisposeAsync();

static void ApplyAffinity(string hex)
{
    if (string.IsNullOrEmpty(hex) || !OperatingSystem.IsWindows()) return;
    var mask = Convert.ToInt64(hex.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
    Process.GetCurrentProcess().ProcessorAffinity = (nint)mask;
}

static string ParseStrArg(string[] args, string flag, string def)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    return def;
}

sealed class EchoOuterForwarder : IBattlePlaneForwarder, IOuterPlaneForwarder
{
    public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
        session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);

    public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct) =>
        session.SendPacketAsync((ushort)(packet.ProtoId + 1), packet.MessageId, packet.PayloadSpan, ct);
}
