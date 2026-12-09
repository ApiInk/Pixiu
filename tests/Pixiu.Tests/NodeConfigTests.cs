using System.Collections;
using Pixiu.Config;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 统一服务端部署与运行配置体系测试（覆盖分层优先级、可插拔配置源、端口冲突自检与网关动态热更）。
/// </summary>
public sealed class NodeConfigTests
{
    [Fact]
    public void LayeredPrecedence_Json_CustomSource_Env_Cli_AndAotJsonRoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu-cfg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var jsonPath = Path.Combine(tempDir, "pixiu.gateway.json");
            File.WriteAllText(jsonPath, """
                {
                  // 支持注释与尾逗号，100% NativeAOT 零反射解析
                  "NodeId": "gw-from-json",
                  "ZoneId": 1001,
                  "Environment": "staging",
                  "TcpPort": 21001,
                  "UdpPort": 21002,
                  "KcpPort": 21003,
                  "WebSocketPort": 21004,
                  "MonitoringHttpPort": 15100,
                  "CompressionAlgorithm": "brotli",
                  "MaxOnlineRoles": 800,
                  "MaintenanceWhitelistIps": ["10.0.0.1", "10.0.0.2"],
                  "BattleNodes": [
                    { "Name": "battle-main", "Host": "10.0.1.10", "Port": 22001, "Enabled": true },
                  ],
                  "Settings": {
                    "Region": "cn-east",
                    "FeatureX": "from-json",
                  },
                }
                """);

            // 模拟远程配置中心（如 Nacos / Consul）覆盖 JSON 中的队列上限与扩展项
            var nacosLike = new InMemoryPixiuConfigSource("nacos:prod")
                .Set("MaxOnlineRoles", "1200")
                .Set("Settings:FeatureX", "from-nacos")
                .Set("Settings:FromCenter", "yes");

            // 模拟环境变量（PIXIU_* 且 __ 映射为 :）覆盖远程配置中心
            var envVars = new Hashtable
            {
                ["PIXIU_TCPPORT"] = "23001",
                ["PIXIU_MAXONLINEROLES"] = "1500",
                ["PIXIU_SETTINGS__REGION"] = "cn-north",
                ["OTHER_IGNORED"] = "should-not-apply",
            };

            // 命令行参数具备最高优先级（同时验证短别名 --id / --max-online）
            var cliArgs = new[] { "--id", "gw-from-cli", "--max-online", "2000", "--ws", "23004" };

            var sources = new IPixiuConfigSource[]
            {
                new JsonFilePixiuConfigSource(jsonPath, optional: false),
                nacosLike,
                new EnvironmentPixiuConfigSource("PIXIU_", envVars),
                new CommandLinePixiuConfigSource(cliArgs),
            };

            var cfg = PixiuNodeConfigLoader.LoadFromSources<PixiuGatewayNodeConfig>(sources, PixiuNodeConfigLoader.ApplyToGateway, validate: true);

            Assert.Equal("gw-from-cli", cfg.NodeId);
            Assert.Equal(1001, cfg.ZoneId);
            Assert.Equal("staging", cfg.Environment);
            Assert.Equal(23001, cfg.TcpPort);           // 环境变量覆盖 JSON
            Assert.Equal(21002, cfg.UdpPort);           // 来自 JSON
            Assert.Equal(23004, cfg.WebSocketPort);     // CLI 覆盖 JSON
            Assert.Equal(15100, cfg.MonitoringHttpPort);
            Assert.Equal("brotli", cfg.CompressionAlgorithm);
            Assert.Equal(2000, cfg.MaxOnlineRoles);     // CLI > Env > Nacos > JSON
            Assert.Equal(["10.0.0.1", "10.0.0.2"], cfg.MaintenanceWhitelistIps);
            Assert.Single(cfg.BattleNodes);
            Assert.Equal("battle-main", cfg.BattleNodes[0].Name);
            Assert.Equal("10.0.1.10", cfg.BattleNodes[0].Host);
            Assert.Equal(22001, cfg.BattleNodes[0].Port);
            Assert.Equal("cn-north", cfg.Settings["Region"]);
            Assert.Equal("from-nacos", cfg.Settings["FeatureX"]);
            Assert.Equal("yes", cfg.Settings["FromCenter"]);

            // 验证零反射 AOT JSON 序列化导出与 Outer 连接串槽位
            var exportedJson = PixiuNodeConfigLoader.ToJson(cfg);
            Assert.Contains("\"NodeId\": \"gw-from-cli\"", exportedJson, StringComparison.Ordinal);

            var outer = PixiuNodeConfigLoader.LoadFromSources<PixiuOuterNodeConfig>(
                [
                    new InMemoryPixiuConfigSource("outer")
                        .Set("ClusterId", "s1-prod")
                        .Set("RpcPort", "24001")
                        .Set("SiloPort", "11222")
                        .Set("OrleansGatewayPort", "30111")
                        .Set("ConnectionStrings:Postgres", "Host=10.0.0.9;Database=game_s1"),
                ],
                PixiuNodeConfigLoader.ApplyToOuter,
                validate: true);
            Assert.Equal("s1-prod", outer.ClusterId);
            Assert.Equal(24001, outer.RpcPort);
            Assert.Equal("Host=10.0.0.9;Database=game_s1", outer.ConnectionStrings["Postgres"]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FailFastValidation_DetectsPortRange_Collisions_AndInvalidAlgorithms()
    {
        // 1. TCP 与 UDP 复用同一端口号是合法的（传输层协议不同）
        var validSameNumDiffProto = new PixiuGatewayNodeConfig
        {
            TcpPort = 25000,
            UdpPort = 25000,
            KcpPort = 25001,
            WebSocketPort = 25002,
            MonitoringHttpPort = 15000,
        };
        Assert.Empty(validSameNumDiffProto.Validate());

        // 2. TCP 与 WebSocket 同属 TCP 协议绑定同端口必须报错；UDP 与 KCP 同属 UDP 绑定同端口必须报错；非法压缩算法报错
        var badGateway = new PixiuGatewayNodeConfig
        {
            TcpPort = 25000,
            WebSocketPort = 25000,
            UdpPort = 26000,
            KcpPort = 26000,
            CompressionAlgorithm = "lz4-unknown",
        };
        var gwErrors = badGateway.Validate();
        Assert.Contains(gwErrors, e => e.Contains("WebSocketPort", StringComparison.Ordinal) && e.Contains("25000", StringComparison.Ordinal));
        Assert.Contains(gwErrors, e => e.Contains("KcpPort", StringComparison.Ordinal) && e.Contains("26000", StringComparison.Ordinal));
        Assert.Contains(gwErrors, e => e.Contains("CompressionAlgorithm", StringComparison.Ordinal));
        Assert.Throws<PixiuConfigValidationException>(() => ((IPixiuNodeConfig)badGateway).EnsureValid());

        // 3. 战斗服端口与 Tick 步长越界检测
        var badBattle = new PixiuBattleNodeConfig { RpcPort = 70000, TickIntervalMs = 1 };
        var battleErrors = badBattle.Validate();
        Assert.True(battleErrors.Count >= 2);

        // 4. 外围 Silo 三端口冲突检测
        var badOuter = new PixiuOuterNodeConfig { RpcPort = 11111, SiloPort = 11111, OrleansGatewayPort = 30000 };
        var outerErrors = badOuter.Validate();
        Assert.Contains(outerErrors, e => e.Contains("11111", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GatewayConfig_ToOptions_LiveStart_AndHotReloadApplyDynamicConfig()
    {
        var dynamicSource = new InMemoryPixiuConfigSource("center")
            .Set("NodeId", "gw-hot-test")
            .Set("BindIp", "127.0.0.1")
            .Set("TcpPort", "31901")
            .Set("UdpPort", "0")
            .Set("KcpPort", "0")
            .Set("WebSocketPort", "0")
            .Set("MonitoringHttpPort", "-1")
            .Set("CompressionAlgorithm", "deflate")
            .Set("MaxOnlineRoles", "0")
            .Set("AllowInsecureDevAuth", "true")
            .Set("InitialMaintenance", "false");

        var reloadErrors = 0;
        var reloadCount = 0;
        GatewayServer? liveGw = null;

        using var watcher = PixiuNodeConfigLoader.CreateGatewayWatcher(
            [dynamicSource],
            onReloaded: (_, next) =>
            {
                Interlocked.Increment(ref reloadCount);
                liveGw?.ApplyDynamicConfig(next);
            },
            onReloadError: _ => Interlocked.Increment(ref reloadErrors));

        var opts = watcher.Current.ToGatewayOptions();
        Assert.IsType<DeflatePacketCompressor>(opts.Protocol.Compressor);
        Assert.Single(opts.Transport.Listeners);
        Assert.Equal(TransportProtocol.Tcp, opts.Transport.Listeners[0].Protocol);
        Assert.Equal(31901, opts.Transport.Listeners[0].Port);

        await using var gw = new GatewayServer(opts);
        liveGw = gw;
        gw.Start();
        Assert.Equal(GatewayServiceState.Open, gw.ServiceState);
        Assert.Null(gw.LoginAdmission);

        // 1. 运行时热更新：开启维护模式 + 配置白名单 IP + 动态从 0 热开启在线人数上限与平滑速率
        dynamicSource
            .Set("InitialMaintenance", "true")
            .Set("MaintenanceReason", "Hotfix 1.2")
            .Set("MaintenanceWhitelistIps", "127.0.0.1,10.0.0.8")
            .Set("MaxOnlineRoles", "1200")
            .Set("MaxAdmissionsPerSecond", "80")
            .NotifyChanged();

        Assert.Equal(1, reloadCount);
        Assert.Equal(2, watcher.Version);
        Assert.Equal(GatewayServiceState.Maintenance, gw.ServiceState);
        Assert.Equal("Hotfix 1.2", gw.MaintenanceReason);
        Assert.NotNull(gw.LoginAdmission);
        Assert.Equal(1200, gw.LoginAdmission!.MaxOnlineRoles);
        Assert.Equal(80, gw.LoginAdmission.MaxAdmissionsPerSecond);

        // 2. 推送非法配置（压缩算法无效）：应安全拦截、保留上一版合法快照且触发错误回调
        dynamicSource.Set("CompressionAlgorithm", "broken-codec").NotifyChanged();
        Assert.Equal(1, reloadErrors);
        Assert.Equal(2, watcher.Version);
        Assert.Equal("deflate", watcher.Current.CompressionAlgorithm);

        // 3. 修复后二次热更新：恢复对外开放并扩容上限到 2500 人
        dynamicSource
            .Set("CompressionAlgorithm", "deflate")
            .Set("InitialMaintenance", "false")
            .Set("MaxOnlineRoles", "2500")
            .NotifyChanged();

        Assert.Equal(2, reloadCount);
        Assert.Equal(3, watcher.Version);
        Assert.Equal(GatewayServiceState.Open, gw.ServiceState);
        Assert.Equal(2500, gw.LoginAdmission.MaxOnlineRoles);
    }
}
