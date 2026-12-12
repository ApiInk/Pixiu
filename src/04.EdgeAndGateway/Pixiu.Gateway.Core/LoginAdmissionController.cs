using System.Buffers.Binary;
using System.Diagnostics;
using Pixiu.Protocol;
using Microsoft.Extensions.Logging;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 登录排队状态码（对应 <see cref="GatewayProtoIds.QueueStatusPush"/> 首字节）。
/// </summary>
public enum LoginQueueState : byte
{
    /// <summary>正在排队等待放行进服。</summary>
    Queued = 0,

    /// <summary>队列已达容量上限，服务器爆满拒绝排队。</summary>
    FullRejected = 1,

    /// <summary>玩家主动取消排队。</summary>
    Cancelled = 2,
}

/// <summary>
/// 边缘层开服削峰与有序登录排队控制器（100% 业务无关、NativeAOT 零反射）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>双阀门控制</b>：同时支持最大在线人数上限（<c>MaxOnlineRoles</c>）与全局平滑进服速率限制（<c>MaxAdmissionsPerSecond</c>），
///   确保开服首秒数千人涌入时不会瞬时打爆数据库、Orleans Grain 激活与公网出口带宽。</item>
///   <item><b>边缘零后端开销</b>：排队中的连接仅在网关内存中保存极小票据，不触发业务鉴权查库、不激活 Grain、不加载战斗场景。</item>
///   <item><b>可插拔优先级</b>：按 <c>(Priority DESC, EnqueueSeq ASC)</c> 有序放行（高优先级插队，同优先级严格 FIFO），
///   断线宽限期重连（<c>ReconnectReq</c>）由网关天然走绿色通道免排队。</item>
///   <item><b>实时排位推送与断线清理</b>：周期下发 <see cref="GatewayProtoIds.QueueStatusPush"/>（当前排位、总排队数、预估等待秒数），
///   排队中掉线或取消立即移除坑位，绝不产生僵尸占位。</item>
/// </list>
/// </remarks>
public sealed class LoginAdmissionController : IAsyncDisposable
{
    private sealed class QueueTicket
    {
        public long SessionId;
        public GatewaySession Session = null!;
        public uint AuthMessageId;
        public byte[] AuthPayload = [];
        public int Priority;
        public long EnqueueSeq;
    }

    private sealed class TicketComparer : IComparer<QueueTicket>
    {
        public static readonly TicketComparer Instance = new();

        public int Compare(QueueTicket? x, QueueTicket? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            // 优先级数值越高越靠前；同优先级按入队序号 FIFO 先进先出
            var pCmp = y.Priority.CompareTo(x.Priority);
            if (pCmp != 0) return pCmp;
            return x.EnqueueSeq.CompareTo(y.EnqueueSeq);
        }
    }

    private int _maxOnlineRoles;
    private double _maxAdmissionsPerSecond;
    private int _maxQueueSize;
    private readonly int _pushIntervalMs;
    private TokenBucket? _rateBucket;
    private readonly Func<int> _getOnlineRoles;
    private readonly Func<GatewaySession, uint, ReadOnlyMemory<byte>, ValueTask> _admitCallback;
    private readonly GatewayMetrics _metrics;
    private readonly ILogger _logger;

    private readonly object _lock = new();
    private readonly SortedSet<QueueTicket> _orderedQueue = new(TicketComparer.Instance);
    private readonly Dictionary<long, QueueTicket> _bySessionId = new();
    private long _nextSeq;
    private int _inFlightAdmissions;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    /// <summary>当前正在队列中等待进服的玩家人数。</summary>
    public int QueuedCount
    {
        get
        {
            lock (_lock)
            {
                return _orderedQueue.Count;
            }
        }
    }

    /// <summary>当前正在异步执行鉴权放行的在途名额数量。</summary>
    public int InFlightAdmissions => Volatile.Read(ref _inFlightAdmissions);

    /// <summary>当前生效的最大在线角色数上限（0 表示不限）。</summary>
    public int MaxOnlineRoles
    {
        get { lock (_lock) return _maxOnlineRoles; }
    }

    /// <summary>当前生效的全局每秒平滑放行速率（0 表示不限）。</summary>
    public double MaxAdmissionsPerSecond
    {
        get { lock (_lock) return _maxAdmissionsPerSecond; }
    }

    /// <summary>当前生效的最大排队队列容量。</summary>
    public int MaxQueueSize
    {
        get { lock (_lock) return _maxQueueSize; }
    }

    /// <summary>
    /// 在运行时无损热更新排队人数上限、平滑放行速率与队列容量（无需重启网关或踢下线）。
    /// </summary>
    public void UpdateLimits(int maxOnlineRoles, double maxAdmissionsPerSecond, double admissionBurst, int maxQueueSize)
    {
        lock (_lock)
        {
            _maxOnlineRoles = Math.Max(0, maxOnlineRoles);
            _maxAdmissionsPerSecond = Math.Max(0, maxAdmissionsPerSecond);
            _maxQueueSize = Math.Max(1, maxQueueSize);
            _rateBucket = _maxAdmissionsPerSecond > 0
                ? new TokenBucket(Math.Max(1.0, admissionBurst), _maxAdmissionsPerSecond)
                : null;
        }
    }

    /// <summary>
    /// 初始化开服削峰与登录排队控制器。
    /// </summary>
    public LoginAdmissionController(
        GatewayOptions options,
        Func<int> getOnlineRoles,
        Func<GatewaySession, uint, ReadOnlyMemory<byte>, ValueTask> admitCallback,
        GatewayMetrics metrics,
        ILogger logger)
    {
        _maxOnlineRoles = Math.Max(0, options.MaxOnlineRoles);
        _maxAdmissionsPerSecond = Math.Max(0, options.MaxAdmissionsPerSecond);
        _maxQueueSize = Math.Max(1, options.MaxLoginQueueSize);
        _pushIntervalMs = Math.Clamp(options.QueueStatusPushIntervalMs, 100, 30_000);
        _getOnlineRoles = getOnlineRoles;
        _admitCallback = admitCallback;
        _metrics = metrics;
        _logger = logger;

        if (_maxAdmissionsPerSecond > 0)
        {
            var burst = Math.Max(1.0, options.AdmissionBurst);
            _rateBucket = new TokenBucket(burst, _maxAdmissionsPerSecond);
        }
    }

    /// <summary>
    /// 启动后台定时放行泵与排位状态广播循环。
    /// </summary>
    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _loopTask = RunPumpLoopAsync(_cts.Token);
    }

    /// <summary>
    /// 尝试立即为当前登录请求放行（同时校验在线容量上限、队列为空、平滑放行速率令牌）；
    /// 若放行成功会自动预占一个在途名额，调用方必须在鉴权结束后调用 <see cref="CompleteInFlightAdmission"/> 释放。
    /// </summary>
    public bool TryAdmitImmediately()
    {
        lock (_lock)
        {
            if (_orderedQueue.Count > 0)
            {
                return false;
            }

            if (!HasCapacityLocked())
            {
                return false;
            }

            if (_rateBucket is not null && !_rateBucket.TryConsume())
            {
                return false;
            }

            Interlocked.Increment(ref _inFlightAdmissions);
            return true;
        }
    }

    /// <summary>
    /// 释放已通过 <see cref="TryAdmitImmediately"/> 或队列放行预占的在途鉴权名额。
    /// </summary>
    public void CompleteInFlightAdmission() => Interlocked.Decrement(ref _inFlightAdmissions);

    /// <summary>
    /// 将无法立即进服的登录会话加入有序优先级排队队列，并输出其当前 1-based 排位、总排队数与预估等待秒数。
    /// </summary>
    /// <returns>成功入队（或已在队列中幂等更新）返回 <see langword="true"/>；队列已满返回 <see langword="false"/>。</returns>
    public bool TryEnqueue(
        GatewaySession session,
        uint authMessageId,
        ReadOnlySpan<byte> authPayload,
        int priority,
        out int position,
        out int totalQueued,
        out int estimatedWaitSec)
    {
        lock (_lock)
        {
            // 同一会话重复发送 AuthReq 时保持幂等，不重复占坑，但必须刷新为最新票据与优先级。
            if (_bySessionId.TryGetValue(session.SessionId, out var existing))
            {
                _orderedQueue.Remove(existing);
                existing.AuthMessageId = authMessageId;
                existing.AuthPayload = authPayload.ToArray();
                existing.Priority = priority;
                _orderedQueue.Add(existing);

                totalQueued = _orderedQueue.Count;
                position = ComputePositionLocked(existing);
                estimatedWaitSec = EstimateWaitSeconds(position);
                return true;
            }

            if (_orderedQueue.Count >= _maxQueueSize)
            {
                position = 0;
                totalQueued = _orderedQueue.Count;
                estimatedWaitSec = 0;
                _metrics.OnLoginQueueRejectedFull();
                return false;
            }

            var ticket = new QueueTicket
            {
                SessionId = session.SessionId,
                Session = session,
                AuthMessageId = authMessageId,
                AuthPayload = authPayload.ToArray(),
                Priority = priority,
                EnqueueSeq = Interlocked.Increment(ref _nextSeq),
            };

            _orderedQueue.Add(ticket);
            _bySessionId[session.SessionId] = ticket;

            totalQueued = _orderedQueue.Count;
            position = ComputePositionLocked(ticket);
            estimatedWaitSec = EstimateWaitSeconds(position);
            return true;
        }
    }

    /// <summary>
    /// 将指定会话从排队队列中移除（玩家主动取消排队或断线清理时调用）。
    /// </summary>
    public bool Remove(long sessionId, bool recordCancelled = true)
    {
        lock (_lock)
        {
            if (!_bySessionId.Remove(sessionId, out var ticket))
            {
                return false;
            }

            _orderedQueue.Remove(ticket);
            if (recordCancelled)
            {
                _metrics.OnLoginQueueCancelled();
            }
            return true;
        }
    }

    /// <summary>
    /// 编码并向目标会话发送一条 <see cref="GatewayProtoIds.QueueStatusPush"/> 排队状态推送帧。
    /// </summary>
    public static ValueTask SendQueueStatusAsync(
        GatewaySession session,
        LoginQueueState state,
        int position,
        int totalQueued,
        int estimatedWaitSec,
        uint messageId = 0)
    {
        Span<byte> payload = stackalloc byte[13];
        payload[0] = (byte)state;
        BinaryPrimitives.WriteInt32BigEndian(payload[1..5], position);
        BinaryPrimitives.WriteInt32BigEndian(payload[5..9], totalQueued);
        BinaryPrimitives.WriteInt32BigEndian(payload[9..13], estimatedWaitSec);
        return session.SendPacketAsync(GatewayProtoIds.QueueStatusPush, messageId, payload);
    }

    private async Task RunPumpLoopAsync(CancellationToken ct)
    {
        var lastPushTicks = Stopwatch.GetTimestamp();
        var pushIntervalTicks = (long)(_pushIntervalMs * (Stopwatch.Frequency / 1000.0));
        var admittedBatch = new List<QueueTicket>(64);
        var statusSnapshot = new List<(GatewaySession Session, int Position)>(256);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 1. 尝试按当前在线空位与平滑速率令牌批量弹队首放行
                admittedBatch.Clear();
                lock (_lock)
                {
                    while (_orderedQueue.Count > 0 && HasCapacityLocked())
                    {
                        var head = _orderedQueue.Min!;
                        if (!head.Session.IsConnected)
                        {
                            // 跳过已断开的僵尸连接，不消耗速率令牌
                            _orderedQueue.Remove(head);
                            _bySessionId.Remove(head.SessionId);
                            _metrics.OnLoginQueueCancelled();
                            continue;
                        }

                        if (_rateBucket is not null && !_rateBucket.TryConsume())
                        {
                            break;
                        }

                        _orderedQueue.Remove(head);
                        _bySessionId.Remove(head.SessionId);
                        Interlocked.Increment(ref _inFlightAdmissions);
                        admittedBatch.Add(head);
                    }
                }

                for (var i = 0; i < admittedBatch.Count; i++)
                {
                    var ticket = admittedBatch[i];
                    _metrics.OnLoginQueueAdmitted();
                    _ = DispatchAdmittedTicketAsync(ticket);
                }

                // 2. 周期向所有仍在排队的连接广播实时排位与预估等待秒数
                var nowTicks = Stopwatch.GetTimestamp();
                if (nowTicks - lastPushTicks >= pushIntervalTicks)
                {
                    lastPushTicks = nowTicks;
                    statusSnapshot.Clear();
                    var total = 0;

                    lock (_lock)
                    {
                        if (_orderedQueue.Count > 0)
                        {
                            var pos = 0;
                            foreach (var t in _orderedQueue)
                            {
                                if (!t.Session.IsConnected) continue;
                                pos++;
                                statusSnapshot.Add((t.Session, pos));
                            }
                            total = pos;
                        }
                    }

                    for (var i = 0; i < statusSnapshot.Count; i++)
                    {
                        var (sess, pos) = statusSnapshot[i];
                        if (!sess.IsConnected) continue;
                        try
                        {
                            await SendQueueStatusAsync(
                                sess,
                                LoginQueueState.Queued,
                                pos,
                                total,
                                EstimateWaitSeconds(pos)).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 忽略发送瞬间对端断线异常，下轮自动清理
                        }
                    }
                }

                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 网关正常停机退出
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Gateway] LoginAdmissionController pump terminated unexpectedly.");
        }
    }

    private async Task DispatchAdmittedTicketAsync(QueueTicket ticket)
    {
        try
        {
            if (ticket.Session.IsConnected)
            {
                await _admitCallback(ticket.Session, ticket.AuthMessageId, ticket.AuthPayload).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Gateway] Admitted queued session {SessionId} failed during auth.", ticket.SessionId);
        }
        finally
        {
            CompleteInFlightAdmission();
        }
    }

    private bool HasCapacityLocked()
    {
        if (_maxOnlineRoles <= 0) return true;
        var effectiveOnline = _getOnlineRoles() + Volatile.Read(ref _inFlightAdmissions);
        return effectiveOnline < _maxOnlineRoles;
    }

    private int ComputePositionLocked(QueueTicket target)
    {
        var pos = 0;
        foreach (var item in _orderedQueue)
        {
            pos++;
            if (ReferenceEquals(item, target)) return pos;
        }
        return pos;
    }

    private int EstimateWaitSeconds(int position)
    {
        if (position <= 0) return 0;
        var rate = _maxAdmissionsPerSecond > 0 ? _maxAdmissionsPerSecond : 10.0;
        return Math.Max(1, (int)Math.Ceiling(position / rate));
    }

    /// <summary>
    /// 优雅停止排队放行后台循环并清空残留队列。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();

        lock (_lock)
        {
            _orderedQueue.Clear();
            _bySessionId.Clear();
        }
    }
}
