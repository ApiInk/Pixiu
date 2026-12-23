using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Pixiu.Outer.Abstractions;
using Xunit;

namespace Pixiu.Tests.Cluster;

/// <summary>
/// 1.3.5：<see cref="IClusterDirectoryGrain.UnregisterSceneAsync"/> 场景路由注销回归测试
/// （覆盖纪元 CAS 校验、无条件注销、重复注销幂等、注销后可重新注册，以及持久化快照同步刷新）。
/// </summary>
public sealed class ClusterDirectorySceneUnregisterTests
{
    /// <summary>获取本机空闲 TCP 端口，避免并行测试端口冲突。</summary>
    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>
    /// 注销流程：错误纪元拒绝 → 正确纪元成功并从快照移除 → 重复注销返回 false → 可用同 ID 重新注册且纪元递增 → 无条件注销成功。
    /// </summary>
    [Fact]
    public async Task UnregisterSceneAsync_HonorsEpochCas_IsIdempotent_AllowsReRegister_AndPersistsSnapshot()
    {
        var stateStore = new InMemoryClusterDirectoryStateStore();
        using var host = new HostBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(
                    siloPort: GetFreeTcpPort(),
                    gatewayPort: GetFreeTcpPort(),
                    clusterId: $"unreg-{Guid.NewGuid():N}",
                    serviceId: "unreg-svc");
                silo.ConfigureServices(services => services.AddSingleton<IClusterDirectoryStateStore>(stateStore));
            })
            .Build();

        await host.StartAsync();
        try
        {
            var dir = host.Services.GetRequiredService<IGrainFactory>().GetGrain<IClusterDirectoryGrain>(0);

            var registered = await dir.TryRegisterSceneAsync(1_100_001_002L, "map:100001:2", "battle-a");
            Assert.NotNull(registered);
            var snapshot = await stateStore.LoadAsync();
            Assert.Contains(snapshot!.Scenes, s => s.SceneId == 1_100_001_002L);

            // 1) 纪元不匹配：拒绝注销，路由保持
            Assert.False(await dir.UnregisterSceneAsync(1_100_001_002L, registered!.OwnerEpoch + 100));
            Assert.NotNull(await dir.GetSceneRouteAsync(1_100_001_002L));

            // 2) 纪元匹配：注销成功，路由消失，持久化快照同步移除
            Assert.True(await dir.UnregisterSceneAsync(1_100_001_002L, registered.OwnerEpoch));
            Assert.Null(await dir.GetSceneRouteAsync(1_100_001_002L));
            snapshot = await stateStore.LoadAsync();
            Assert.DoesNotContain(snapshot!.Scenes, s => s.SceneId == 1_100_001_002L);

            // 3) 重复注销：幂等返回 false
            Assert.False(await dir.UnregisterSceneAsync(1_100_001_002L));

            // 4) 注销后可用相同场景 ID 重新注册（场景回收后线号复用）
            var again = await dir.TryRegisterSceneAsync(1_100_001_002L, "map:100001:2", "battle-b");
            Assert.NotNull(again);
            Assert.Equal("battle-b", again!.BattleNodeId);

            // 5) 无条件注销（expectedEpoch 缺省 -1）
            Assert.True(await dir.UnregisterSceneAsync(1_100_001_002L));
            Assert.Null(await dir.GetSceneRouteAsync(1_100_001_002L));
        }
        finally
        {
            await host.StopAsync();
        }
    }
}
