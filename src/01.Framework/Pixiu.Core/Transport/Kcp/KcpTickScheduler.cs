using System.Collections.Concurrent;

namespace Pixiu.Transport.Kcp;

/// <summary>
/// 面向所有活跃 KCP 连接的集中式分片时钟调度器。
/// </summary>
/// <remarks>
/// 用少量固定数量（例如 2~8 个）的分片定时循环取代“每连接一个 <see cref="PeriodicTimer"/>/<see cref="Task"/>”的设计
/// （在万级在线玩家场景下可避免同时创建上万个定时器与后台任务），按 <c>ConnectionId</c> 取模均匀路由到各分片。
/// </remarks>
internal sealed class KcpTickScheduler : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, KcpPipeConnection>[] _shards;
    private readonly int _intervalMs;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _loops;

    /// <summary>
    /// 初始化集中式分片时钟调度器并启动全部后台分片循环。
    /// </summary>
    /// <param name="shardCount">分片数量（自动钳制在 1~16 之间）。</param>
    /// <param name="intervalMs">每个分片的定时驱动间隔（毫秒，自动钳制在 5~100 毫秒之间）。</param>
    public KcpTickScheduler(int shardCount, int intervalMs)
    {
        shardCount = Math.Clamp(shardCount, 1, 16);
        _intervalMs = Math.Clamp(intervalMs, 5, 100);
        _shards = new ConcurrentDictionary<long, KcpPipeConnection>[shardCount];
        _loops = new Task[shardCount];

        for (var i = 0; i < shardCount; i++)
        {
            var shard = new ConcurrentDictionary<long, KcpPipeConnection>();
            _shards[i] = shard;
            _loops[i] = RunShardLoopAsync(shard, _cts.Token);
        }
    }

    /// <summary>
    /// 将指定 KCP 连接按连接 ID 哈希注册到对应分片。
    /// </summary>
    /// <param name="connection">要纳入定时驱动的 KCP 连接。</param>
    public void Register(KcpPipeConnection connection)
    {
        var shardIdx = (int)((ulong)connection.ConnectionId % (ulong)_shards.Length);
        _shards[shardIdx].TryAdd(connection.ConnectionId, connection);
    }

    /// <summary>
    /// 从对应分片中注销指定的 KCP 连接。
    /// </summary>
    /// <param name="connectionId">待注销的连接唯一标识。</param>
    public void Unregister(long connectionId)
    {
        var shardIdx = (int)((ulong)connectionId % (ulong)_shards.Length);
        _shards[shardIdx].TryRemove(connectionId, out _);
    }

    private async Task RunShardLoopAsync(
        ConcurrentDictionary<long, KcpPipeConnection> shard,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (shard.IsEmpty)
                {
                    continue;
                }

                var nowMs = unchecked((uint)Environment.TickCount64);
                foreach (var kv in shard)
                {
                    var conn = kv.Value;
                    if (conn.IsClosed)
                    {
                        shard.TryRemove(kv.Key, out _);
                        continue;
                    }

                    conn.TickKcp(nowMs);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止退出
        }
    }

    /// <summary>
    /// 取消并等待所有分片定时循环安全退出后释放内部取消令牌源。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { await Task.WhenAll(_loops).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
