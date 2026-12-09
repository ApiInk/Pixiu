using Pixiu.Battle.Core;
using Pixiu.Config;
using Microsoft.Extensions.Logging;

// =========================================================================
// Pixiu NativeAOT 通用 ECS 战斗服启动入口
// 支持 JSON / 环境变量(PIXIU_*) / CLI(--port/--tick-ms/--config) 分层配置
// =========================================================================

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(LogLevel.Information);
    builder.AddSimpleConsole(o => o.SingleLine = true);
});
var logger = loggerFactory.CreateLogger("PixiuBattleApp");

var nodeConfig = PixiuNodeConfigLoader.LoadBattleConfig(args);

await using var battleNode = new BattleNodeServer(
    nodeId: nodeConfig.NodeId,
    listenEp: nodeConfig.GetListenEndPoint(),
    tickIntervalMs: nodeConfig.TickIntervalMs,
    logger: logger);

if (nodeConfig.DefaultSceneId > 0)
{
    battleNode.GetOrCreateScene(
        sceneId: nodeConfig.DefaultSceneId,
        aoiCellSize: nodeConfig.DefaultAoiCellSize,
        aoiViewRadius: nodeConfig.DefaultAoiViewRadius);
}

battleNode.Start();
Console.WriteLine($"战斗服 [{nodeConfig.NodeId}] 已启动：InternalRpc={nodeConfig.BindIp}:{nodeConfig.RpcPort}, Tick={nodeConfig.TickIntervalMs}ms");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
battleNode.BeginDrain();
