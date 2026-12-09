using System.Net;
using System.Net.Sockets;
using Pixiu.Config;
using Orleans.Configuration;
using Orleans.Hosting;

namespace Pixiu.Outer.Grains;

/// <summary>
/// 可插拔的 Orleans 10 外围 Silo 集群配置扩展接口（支持接入 AdoNet/Postgres、Redis、Consul 或自定义成员发现后端）。
/// </summary>
public interface IOuterSiloClusteringConfigurator
{
    /// <summary>匹配的 <see cref="PixiuOuterNodeConfig.ClusteringProvider"/> 名称（不区分大小写，如 <c>"AdoNet"</c>、<c>"Redis"</c>）。</summary>
    string ProviderName { get; }

    /// <summary>使用 <paramref name="config"/> 配置目标 <see cref="ISiloBuilder"/> 的集群成员发现与网络端点。</summary>
    void Configure(ISiloBuilder silo, PixiuOuterNodeConfig config);
}

/// <summary>
/// Orleans 10 外围业务集群 Silo 的可插拔集群配置扩展，内置 <c>Development</c>、<c>Localhost</c> 与 <c>StaticPrimary</c> 策略。
/// </summary>
public static class OuterSiloBuilderExtensions
{
    /// <summary>
    /// 根据 <see cref="PixiuOuterNodeConfig"/>（以及可选的自定义 <see cref="IOuterSiloClusteringConfigurator"/> 或委托钩子）配置 Orleans Silo 集群策略。
    /// </summary>
    public static ISiloBuilder ConfigurePixiuClustering(
        this ISiloBuilder silo,
        PixiuOuterNodeConfig config,
        IEnumerable<IOuterSiloClusteringConfigurator>? customConfigurators = null,
        Action<ISiloBuilder, PixiuOuterNodeConfig>? configureClustering = null)
    {
        ArgumentNullException.ThrowIfNull(silo);
        ArgumentNullException.ThrowIfNull(config);
        ((IPixiuNodeConfig)config).EnsureValid();

        if (configureClustering is not null)
        {
            configureClustering(silo, config);
            return silo;
        }

        var provider = string.IsNullOrWhiteSpace(config.ClusteringProvider)
            ? "Development"
            : config.ClusteringProvider.Trim();

        if (customConfigurators is not null)
        {
            foreach (var configurator in customConfigurators)
            {
                if (string.Equals(configurator.ProviderName, provider, StringComparison.OrdinalIgnoreCase))
                {
                    configurator.Configure(silo, config);
                    return silo;
                }
            }
        }

        if (string.Equals(provider, "Localhost", StringComparison.OrdinalIgnoreCase))
        {
            IPEndPoint? primaryEp = string.IsNullOrWhiteSpace(config.PrimarySiloHost)
                ? null
                : new IPEndPoint(ResolveAddress(config.PrimarySiloHost), config.PrimarySiloPort);

            silo.UseLocalhostClustering(
                siloPort: config.SiloPort,
                gatewayPort: config.OrleansGatewayPort,
                primarySiloEndpoint: primaryEp,
                serviceId: config.ServiceId,
                clusterId: config.ClusterId);
            return silo;
        }

        if (string.Equals(provider, "Development", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(provider, "StaticPrimary", StringComparison.OrdinalIgnoreCase))
        {
            var advertisedIp = ResolveAddress(config.AdvertisedIp);
            var primaryIp = string.IsNullOrWhiteSpace(config.PrimarySiloHost)
                ? advertisedIp
                : ResolveAddress(config.PrimarySiloHost);
            var primaryPort = string.IsNullOrWhiteSpace(config.PrimarySiloHost)
                ? config.SiloPort
                : config.PrimarySiloPort;
            var listenAny = config.BindIp is "0.0.0.0" or "Any" or "*" or "::" or "";

            silo.Configure<ClusterOptions>(o =>
            {
                o.ClusterId = config.ClusterId;
                o.ServiceId = config.ServiceId;
            });
            silo.ConfigureEndpoints(
                advertisedIP: advertisedIp,
                siloPort: config.SiloPort,
                gatewayPort: config.OrleansGatewayPort,
                listenOnAnyHostAddress: listenAny);
            silo.UseDevelopmentClustering(new IPEndPoint(primaryIp, primaryPort));
            return silo;
        }

        throw new InvalidOperationException(
            $"未知的 Orleans 集群配置提供程序 ClusteringProvider='{provider}'。" +
            "请使用内置值 Localhost / Development / StaticPrimary，或注册对应的 IOuterSiloClusteringConfigurator / configureClustering 回调。");
    }

    private static IPAddress ResolveAddress(string hostOrIp)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp) || hostOrIp is "0.0.0.0" or "Any" or "*")
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.TryParse(hostOrIp, out var ip))
        {
            return ip;
        }

        var addresses = Dns.GetHostAddresses(hostOrIp);
        for (var i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
            {
                return addresses[i];
            }
        }

        return addresses.Length > 0 ? addresses[0] : IPAddress.Loopback;
    }
}
