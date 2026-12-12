using Pixiu.Config;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;

// =========================================================================
// Pixiu Orleans 10 外围业务集群 Silo 启动入口
// 支持 JSON / 环境变量(PIXIU_*) / CLI(--rpc-port/--silo-port/--config) 分层配置
// =========================================================================

var nodeConfig = PixiuNodeConfigLoader.LoadOuterConfig(args);

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Services.AddSingleton(nodeConfig);

builder.UseOrleans(silo =>
{
    // 支持 Development / Localhost / StaticPrimary 及自定义 IOuterSiloClusteringConfigurator 可插拔集群配置
    silo.ConfigurePixiuClustering(nodeConfig);
});

// 注册可扩展的业务协议分发器与占位结算处理器（生产资产结算请替换为 AdoNetTransactionalSettlementProcessorBase 派生类）
var registry = new OuterPacketHandlerRegistry();
builder.Services.AddSingleton(registry);
builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(registry);
builder.Services.AddSingleton<ISettlementEventProcessor, DefaultSettlementEventProcessor>();

// 启动 InternalRpc 入口，供 NativeAOT Gateway 与 Battle 节点零 Orleans 依赖接入（内置跨 Silo 转发路由）
builder.Services.AddSingleton(sp => new OuterIngressServer(
    nodeConfig.GetRpcListenEndPoint(),
    sp.GetRequiredService<IGrainFactory>(),
    siloNodeId: nodeConfig.NodeId,
    advertisedHost: nodeConfig.AdvertisedIp,
    logger: sp.GetRequiredService<ILogger<OuterIngressServer>>(),
    enableClusterDirectoryRegistration: true,
    heartbeatInterval: TimeSpan.FromSeconds(nodeConfig.HeartbeatIntervalSeconds)));
builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());
builder.Services.AddHostedService<OuterIngressLifecycleService>();

using var host = builder.Build();
await host.RunAsync();

internal sealed class OuterIngressLifecycleService(OuterIngressServer ingress, PixiuOuterNodeConfig cfg) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ingress.Start();
        Console.WriteLine($"Orleans 10 外围集群 [{cfg.NodeId}] 已启动：InternalRpc={ingress.BoundEndPoint}, Silo={cfg.SiloPort}");
        return Task.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ingress.StopAsync();

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken).AsTask();
}
