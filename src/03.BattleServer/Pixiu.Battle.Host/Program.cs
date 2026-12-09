using System.Diagnostics;
using System.Runtime;
using Pixiu.Battle.Core;
using Pixiu.Battle.Host;
using Pixiu.Config;
using Microsoft.Extensions.Logging;

// Pixiu 独立运行的 NativeAOT 战斗服宿主程序（支持统一节点配置加载与 ECS 战斗压测模式）
ApplyAffinity(ParseStrArg(args, "--affinity", ""));

var mode = ParseStrArg(args, "--mode", "server");
if (string.Equals(mode, "ecs-bench", StringComparison.OrdinalIgnoreCase))
{
    await EcsCombatBenchmark.RunAsync(
        playerCount: ParseIntArg(args, "--players", 500),
        activeMonsters: ParseIntArg(args, "--monsters", 1000),
        frozenMonsters: ParseIntArg(args, "--frozen-monsters", 500),
        warmupTicks: ParseIntArg(args, "--warmup-ticks", 40),
        measureTicks: ParseIntArg(args, "--measure-ticks", 200));
    return;
}

if (string.Equals(mode, "gas-bench", StringComparison.OrdinalIgnoreCase))
{
    await GasLiteBenchmark.RunAsync(
        playerCount: ParseIntArg(args, "--players", 500),
        monsterCount: ParseIntArg(args, "--monsters", 1000),
        warmupTicks: ParseIntArg(args, "--warmup-ticks", 60),
        measureTicks: ParseIntArg(args, "--measure-ticks", 200));
    return;
}

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(LogLevel.Information);
    builder.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss.fff ";
    });
});

var logger = loggerFactory.CreateLogger("Pixiu.Battle.Host");
var nodeConfig = PixiuNodeConfigLoader.LoadBattleConfig(args);

await using var battle = new BattleNodeServer(
    nodeConfig.NodeId,
    nodeConfig.GetListenEndPoint(),
    nodeConfig.TickIntervalMs,
    logger);

var scene = battle.GetOrCreateScene(
    sceneId: nodeConfig.DefaultSceneId > 0 ? nodeConfig.DefaultSceneId : 100001,
    aoiCellSize: nodeConfig.DefaultAoiCellSize,
    aoiViewRadius: nodeConfig.DefaultAoiViewRadius);
battle.Start();

Console.WriteLine(
    $"BATTLE_READY nodeId={nodeConfig.NodeId} port={nodeConfig.RpcPort} tickMs={nodeConfig.TickIntervalMs} " +
    $"aoiRadius={nodeConfig.DefaultAoiViewRadius} serverGC={GCSettings.IsServerGC}");
Console.Out.Flush();

using var stopCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopCts.Cancel();
};

var proc = Process.GetCurrentProcess();
var prevCpu = proc.TotalProcessorTime;
var prevWall = Stopwatch.GetTimestamp();
var prevInputs = 0L;
var prevFrames = 0L;
var prevRecipients = 0L;

using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, nodeConfig.StatIntervalSeconds)));
try
{
    while (await timer.WaitForNextTickAsync(stopCts.Token))
    {
        var nowWall = Stopwatch.GetTimestamp();
        var nowCpu = proc.TotalProcessorTime;
        var wallSec = Math.Max(0.001, (nowWall - prevWall) / (double)Stopwatch.Frequency);
        var cpuCores = (nowCpu - prevCpu).TotalSeconds / wallSec;
        var m = scene.GetMetrics();

        var inRate = (m.TotalInputsProcessed - prevInputs) / wallSec;
        var frameRate = (m.TotalBroadcastFrames - prevFrames) / wallSec;
        var rcptRate = (m.TotalBroadcastRecipients - prevRecipients) / wallSec;

        if (m.PlayerCount > 0 || inRate > 0)
        {
            var gcInfo = GC.GetGCMemoryInfo();
            Console.WriteLine(
                $"[BATTLE-STAT] Players={m.PlayerCount} | Ticks={m.TickCount} | LastTick={m.LastTickMs:F2}ms | MaxTick={m.MaxTickMs:F2}ms | " +
                $"InRate={inRate:N0}/s | MultiPushFrames={frameRate:N0}/s | FanoutRecipients={rcptRate:N0}/s | " +
                $"CpuCores={cpuCores:F2} | GC=({GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}) | Pause={gcInfo.PauseTimePercentage:F2}% | " +
                $"Heap={GC.GetTotalMemory(false) / 1048576.0:F1}MB | RSS={proc.WorkingSet64 / 1048576.0:F1}MB");
            Console.Out.Flush();
        }

        prevCpu = nowCpu;
        prevWall = nowWall;
        prevInputs = m.TotalInputsProcessed;
        prevFrames = m.TotalBroadcastFrames;
        prevRecipients = m.TotalBroadcastRecipients;
    }
}
catch (OperationCanceledException)
{
    // 收到 Ctrl+C 取消信号，进入优雅排空停服流程
}

battle.BeginDrain();
await battle.StopAsync();

static void ApplyAffinity(string hex)
{
    if (string.IsNullOrEmpty(hex) || !OperatingSystem.IsWindows()) return;
    var mask = Convert.ToInt64(hex.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
    Process.GetCurrentProcess().ProcessorAffinity = (nint)mask;
}

static int ParseIntArg(string[] args, string flag, int def)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out var v))
            return v;
    return def;
}

static string ParseStrArg(string[] args, string flag, string def)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    return def;
}
