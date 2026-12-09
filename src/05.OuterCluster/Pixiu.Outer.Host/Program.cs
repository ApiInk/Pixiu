using Pixiu.Config;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;

// Pixiu 通用 Orleans 10 外围业务集群 Silo 宿主（100% 游戏无关基础设施，支持可插拔集群配置与分层节点配置加载）
await OuterHostBootstrap.RunAsync(args);

#pragma warning disable CA1050 // 保持顶级宿主引导类型全局命名空间兼容既有集成契约
/// <summary>
/// <c>Pixiu.Outer.Host</c> 可插拔集群引导入口，允许外部业务程序或测试注入自定义 <see cref="IOuterSiloClusteringConfigurator"/> 或集群委托。
/// </summary>
public static class OuterHostBootstrap
{
    /// <summary>
    /// 构造配置好集群成员发现、<see cref="OuterIngressServer"/> 与基础 Grain 扩展点的 Orleans Silo <see cref="IHost"/>。
    /// </summary>
    public static IHost BuildHost(
        string[] args,
        IEnumerable<IOuterSiloClusteringConfigurator>? customConfigurators = null,
        Action<ISiloBuilder, PixiuOuterNodeConfig>? configureClustering = null,
        Action<HostApplicationBuilder, PixiuOuterNodeConfig>? configureServices = null)
    {
        var nodeConfig = PixiuNodeConfigLoader.LoadOuterConfig(args);

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Services.AddSingleton(nodeConfig);

        builder.UseOrleans(silo =>
        {
            silo.ConfigurePixiuClustering(nodeConfig, customConfigurators, configureClustering);
        });

        // 注册可插拔的通用扩展点（自动汇聚通过 DI 注入的 IOuterPacketHandlerRegistrar 与 IOuterPacketFilter）
        builder.Services.AddSingleton<OuterPacketHandlerRegistry>();
        builder.Services.AddSingleton<IOuterPacketHandlerRegistry>(sp => sp.GetRequiredService<OuterPacketHandlerRegistry>());
        builder.Services.AddSingleton<InMemoryOnlineRoleTracker>();
        builder.Services.AddSingleton<IOnlineRoleTracker>(sp => sp.GetRequiredService<InMemoryOnlineRoleTracker>());
        builder.Services.AddSingleton<ISettlementEventProcessor, DefaultSettlementEventProcessor>();

        builder.Services.AddSingleton(sp => new OuterIngressServer(
            nodeConfig.GetRpcListenEndPoint(),
            sp.GetRequiredService<IGrainFactory>(),
            siloNodeId: nodeConfig.NodeId,
            advertisedHost: nodeConfig.AdvertisedIp,
            logger: sp.GetRequiredService<ILogger<OuterIngressServer>>(),
            enableClusterDirectoryRegistration: true,
            heartbeatInterval: TimeSpan.FromSeconds(nodeConfig.HeartbeatIntervalSeconds),
            onlineRoleTracker: sp.GetService<IOnlineRoleTracker>()));
        builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());
        builder.Services.AddHostedService<OuterIngressHostedService>();

        configureServices?.Invoke(builder, nodeConfig);
        return builder.Build();
    }

    /// <summary>构建并运行 Orleans 外围业务集群宿主直至停机。</summary>
    public static async Task RunAsync(
        string[] args,
        IEnumerable<IOuterSiloClusteringConfigurator>? customConfigurators = null,
        Action<ISiloBuilder, PixiuOuterNodeConfig>? configureClustering = null,
        Action<HostApplicationBuilder, PixiuOuterNodeConfig>? configureServices = null)
    {
        using var host = BuildHost(args, customConfigurators, configureClustering, configureServices);
        await host.RunAsync().ConfigureAwait(false);
    }
}

internal sealed class OuterIngressHostedService(
    OuterIngressServer ingress,
    PixiuOuterNodeConfig nodeConfig,
    ILogger<OuterIngressHostedService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ingress.Start();
        logger.LogInformation(
            "OUTER_SILO_READY nodeId={NodeId} cluster={ClusterId} provider={Provider} rpcEndPoint={EndPoint} siloPort={SiloPort}",
            nodeConfig.NodeId, nodeConfig.ClusterId, nodeConfig.ClusteringProvider, ingress.BoundEndPoint, nodeConfig.SiloPort);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await ingress.StopAsync().ConfigureAwait(false);
    }
}
