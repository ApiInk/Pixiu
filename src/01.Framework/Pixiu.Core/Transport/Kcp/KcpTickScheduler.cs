using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
    private static readonly Action<KcpPipeConnection, uint> DefaultTick = static (conn, nowMs) => conn.TickKcp(nowMs);

    private readonly ConcurrentDictionary<long, KcpPipeConnection>[] _shards;
    private readonly int _intervalMs;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _loops;

    private long _connectionTickFaults;
    private long _connectionCloseFaults;
    private long _shardLoopFaults;

    /// <summary>累计因单连接时钟推进抛出异常而被隔离关闭的连接数。</summary>
    internal long ConnectionTickFaults => Volatile.Read(ref _connectionTickFaults);

    /// <summary>累计在隔离关闭异常连接时 <c>CloseAsync</c>（含 <c>CloseUnderlying</c> 与关闭回调）再次抛出并被吞没的次数。</summary>
    internal long ConnectionCloseFaults => Volatile.Read(ref _connectionCloseFaults);

    /// <summary>累计被分片循环兜底捕获的非取消异常次数（分片循环本身绝不因此退出）。</summary>
    internal long ShardLoopFaults => Volatile.Read(ref _shardLoopFaults);

    /// <summary>
    /// 初始化集中式分片时钟调度器并启动全部后台分片循环。
    /// </summary>
    /// <param name="shardCount">分片数量（自动钳制在 1~16 之间）。</param>
    /// <param name="intervalMs">每个分片的定时驱动间隔（毫秒，自动钳制在 5~100 毫秒之间）。</param>
    /// <param name="logger">可选日志记录器（用于记录被隔离的连接级与分片级异常）。</param>
    public KcpTickScheduler(int shardCount, int intervalMs, ILogger? logger = null)
    {
        shardCount = Math.Clamp(shardCount, 1, 16);
        _intervalMs = Math.Clamp(intervalMs, 5, 100);
        _logger = logger ?? NullLogger.Instance;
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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    break;
                }

                if (shard.IsEmpty)
                {
                    continue;
                }

                TickShard(shard, unchecked((uint)Environment.TickCount64));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 正常停止退出
                break;
            }
            catch (Exception ex)
            {
                // 分片级兜底隔离：任何非取消异常都不得杀死分片循环，否则同分片全部 KCP 连接将永久停止时钟驱动；
                // 下一轮仍由 PeriodicTimer 节流，不会形成热循环
                Interlocked.Increment(ref _shardLoopFaults);
                try
                {
                    _logger.LogError(ex, "[Transport] KCP tick shard loop iteration faulted; continuing.");
                }
                catch
                {
                    // 日志组件自身异常同样不得杀死分片循环
                }
            }
        }
    }

    /// <summary>
    /// 驱动单个分片内全部 KCP 连接执行一次时钟推进（逐连接异常隔离：时钟推进或随后的隔离关闭抛出的任何异常都不会逃逸）。
    /// </summary>
    /// <param name="shard">待驱动的分片连接表。</param>
    /// <param name="nowMs">当前单调毫秒时间戳。</param>
    /// <param name="tick">可选的单连接时钟推进委托（默认调用 <see cref="KcpPipeConnection.TickKcp"/>，仅供测试注入故障）。</param>
    internal void TickShard(
        ConcurrentDictionary<long, KcpPipeConnection> shard,
        uint nowMs,
        Action<KcpPipeConnection, uint>? tick = null)
    {
        tick ??= DefaultTick;
        foreach (var kv in shard)
        {
            var conn = kv.Value;
            if (conn.IsClosed)
            {
                shard.TryRemove(kv.Key, out _);
                continue;
            }

            try
            {
                tick(conn, nowMs);
            }
            catch (Exception tickEx)
            {
                // 单连接异常隔离：关闭异常连接并摘除，绝不杀死同分片其他 KCP 连接的时钟驱动
                Interlocked.Increment(ref _connectionTickFaults);
                shard.TryRemove(kv.Key, out _);
                IsolateFaultedConnection(kv.Key, conn, tickEx);
            }
        }
    }

    private void IsolateFaultedConnection(long connectionId, KcpPipeConnection conn, Exception tickEx)
    {
        try
        {
            _logger.LogWarning(tickEx, "[Transport] KCP tick faulted on conn {ConnId}; closing connection.", connectionId);
        }
        catch
        {
            // 日志组件自身异常隔离
        }

        try
        {
            // CloseAsync 会内联执行 CloseUnderlying 与监听器关闭回调，二者抛出的异常同样必须就地隔离
            _ = conn.CloseAsync(CloseReason.ProtocolError);
        }
        catch (Exception closeEx)
        {
            Interlocked.Increment(ref _connectionCloseFaults);
            try
            {
                _logger.LogError(closeEx, "[Transport] Closing faulted KCP conn {ConnId} threw; exception isolated.", connectionId);
            }
            catch
            {
                // 日志组件自身异常隔离
            }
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
