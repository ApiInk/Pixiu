using Xunit;

// 大量测试会启动真实 TCP/UDP/KCP/WebSocket/Orleans 监听；在 2-vCPU CI 上并行绑定
// 会偶发 SocketException（端口/缓冲/权限竞争）。网络集成测试以稳定性优先，禁用集合并行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
