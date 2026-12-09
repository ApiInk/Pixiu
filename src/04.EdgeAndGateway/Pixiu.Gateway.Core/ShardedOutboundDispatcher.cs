using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Pixiu.Protocol;
using Pixiu.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 默认下行协议优先级分类器，当调用方未显式指定 <see cref="OutboundPriority"/> 时，按协议号区间自动归类战斗与业务帧。
/// </summary>
public static class OutboundPriorityClassifier
{
    /// <summary>
    /// 根据协议号返回对应的默认 QoS 下行优先级车道。
    /// </summary>
    /// <param name="protoId">协议号。</param>
    /// <returns>
    /// 瞬态特效（如伤害飘字 13030）归为 <see cref="OutboundPriority.Low"/>；
    /// 高频状态快照（移动/停步/血量 13002/13003/13020）归为 <see cref="OutboundPriority.Normal"/>；
    /// 其余核心状态、技能、网关本地控制与外围业务消息一律归为 <see cref="OutboundPriority.Critical"/>。
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OutboundPriority Classify(ushort protoId) => protoId switch
    {
        // Tier-3 瞬态效果：伤害飘字与受击特效，在网络或分片拥塞时最先触发背压丢弃
        13030 => OutboundPriority.Low,

        // Tier-2 状态快照：移动、停步与血量属性同步，归入 Normal 车道（可卸载至 UDP 副通道）
        13002 or 13003 or 13020 => OutboundPriority.Normal,

        // Tier-1 核心状态（进出场景/死亡/复活/重同步/技能）+ 网关本地控制 + 外围业务（聊天/交易/登录）一律归入 Critical 车道
        _ => OutboundPriority.Critical,
    };
}

/// <summary>
/// 高吞吐分片下行调度器（v2），专为大规模同屏 MMO 网关下行扇出与弱网低延迟场景打造。
/// </summary>
/// <remarks>
/// 核心架构特性包括：
/// <list type="number">
/// <item>按 <c>RoleId</c> 确定性哈希映射到固定分片，保证同一玩家在同一优先级车道内的绝对保序与零锁竞争。</item>
/// <item>
/// 协议感知 MTU 硬切分（Protocol-Aware MTU Hard-Splitting）：
/// 原始 UDP 严格 &lt;= 1200B（符合 RFC 9000 安全互联网 MTU，杜绝 IP 分片）；
/// KCP 严格 &lt;= 1344B（小于等于 KCP MSS 1376B，确保单段 <c>frg=0</c> 发出，零多分片队头阻塞）；
/// TCP 严格 &lt;= 16KB（显著减少系统调用，同时规避缓冲膨胀与 85KB LOH 大对象堆分配）。
/// </item>
/// <item>
/// 三车道优先级隔离与分级背压丢包（Critical / Normal / Low）：
/// <see cref="OutboundPriority.Critical"/> 始终抢占 Normal/Low 且绝不与低优先级帧混入同一个 Socket 批次包；
/// 分片字节水位超过 70% 时优先丢弃 Low，超过 85% 时丢弃 Normal，将最后 15% 预算严格保留给 Critical。
/// </item>
/// <item>双通道自动卸载（Dual-Channel Offload）：Normal 与 Low 帧在会话已绑定不可靠 UDP 副通道时自动分流至 UDP 发送。</item>
/// <item>
/// 帧率自适应微合包（应用层 Nagle）：
/// Critical 通道永远 0ms 立即刷出；Normal/Low 通道在低合包率高离散流量下动态微等待至多自适应窗口（按 <c>TargetTickHz</c> 自动钳制，如 120Hz 自动降为 0ms），
/// 一旦任一玩家达到协议 MTU 阈值或有 Critical 帧到达则立即提前唤醒发送。
/// </item>
/// </list>
/// </remarks>
public sealed class ShardedOutboundDispatcher : IAsyncDisposable
{
    private readonly struct QueuedPush(long roleId, OutboundFrame frame, int approxBytes)
    {
        public readonly long RoleId = roleId;
        public readonly OutboundFrame Frame = frame;
        public readonly int ApproxBytes = approxBytes;
    }

    private sealed class RoleLaneBuffers
    {
        public readonly List<OutboundFrame> Critical = new(8);
        public readonly List<OutboundFrame> Normal = new(16);
        public readonly List<OutboundFrame> Low = new(8);

        public bool HasAny => Critical.Count > 0 || Normal.Count > 0 || Low.Count > 0;
    }

    private sealed class Shard : IDisposable
    {
        public readonly Channel<QueuedPush> CriticalChannel;
        public readonly Channel<QueuedPush> NormalChannel;
        public readonly Channel<QueuedPush> LowChannel;
        public readonly SemaphoreSlim WakeSignal = new(0, 1);
        public int Signaled;
        public int CriticalPending;

        public long BufferedBytes;
        public int BufferedFrames;
        public int TrackedRoleBufferCount;

        public Shard(int maxFrames)
        {
            var opts = new BoundedChannelOptions(maxFrames)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            };
            CriticalChannel = Channel.CreateBounded<QueuedPush>(opts);
            NormalChannel = Channel.CreateBounded<QueuedPush>(opts);
            LowChannel = Channel.CreateBounded<QueuedPush>(opts);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void NotifyWake(bool isCritical)
        {
            if (isCritical)
            {
                Volatile.Write(ref CriticalPending, 1);
            }

            if (Interlocked.Exchange(ref Signaled, 1) == 0)
            {
                try { WakeSignal.Release(); } catch (SemaphoreFullException) { }
            }
        }

        public void Dispose() => WakeSignal.Dispose();
    }

    private readonly SessionRegistry _registry;
    private readonly Shard[] _shards;
    private readonly long _shardByteBudget;
    private readonly long _shedLowBytes;
    private readonly long _shedNormalBytes;
    private readonly int _shardFrameLimit;
    private readonly int _maxCoalesceBatch;
    private readonly int _tcpMaxBatchBytes;
    private readonly int _kcpMaxBatchBytes;
    private readonly int _udpMaxBatchBytes;
    private readonly bool _enableAdaptiveCoalescing;
    private readonly int _maxCoalesceWindowMs;
    private readonly int _targetTickHz;
    private readonly int _frameHeaderOverheadBytes;
    private readonly int _idleBufferPruneIntervalMs;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;

    private long _totalEnqueued;
    private long _totalDispatched;
    private long _totalDroppedBackpressure;
    private long _totalDroppedOffline;
    private long _totalSocketBatches;
    private long _totalBatchWireBytes;
    private long _totalMtuSplits;
    private long _totalPriorityShedLow;
    private long _totalPriorityShedNormal;
    private long _totalDualChannelOffloaded;
    private long _totalPrunedOfflineBuffers;
    private int _currentCoalesceWindowMs;
    private int _disposed;

    // 自适应微合包窗口反馈控制状态（由 0 号分片周期性汇总全局指标并动态调节）
    private long _lastAdaptTs = Stopwatch.GetTimestamp();
    private long _lastAdaptDispatched;
    private long _lastAdaptBatches;

    /// <summary>累计成功进入分片队列的下行帧总数。</summary>
    public long TotalEnqueued => Volatile.Read(ref _totalEnqueued);

    /// <summary>累计已成功派发到传输层发送的下行帧总数。</summary>
    public long TotalDispatched => Volatile.Read(ref _totalDispatched);

    /// <summary>因触发分片字节/帧数上限或分级背压策略而被丢弃的帧总数。</summary>
    public long TotalDroppedBackpressure => Volatile.Read(ref _totalDroppedBackpressure);

    /// <summary>因目标角色已断线或未找到在线会话而被丢弃的帧总数。</summary>
    public long TotalDroppedOffline => Volatile.Read(ref _totalDroppedOffline);

    /// <summary>累计执行底层 Socket 批量发送（单帧或合包批次）的总次数。</summary>
    public long TotalSocketBatches => Volatile.Read(ref _totalSocketBatches);

    /// <summary>累计实际写入底层 Socket 的线上编码总字节数。</summary>
    public long TotalBatchWireBytes => Volatile.Read(ref _totalBatchWireBytes);

    /// <summary>因单次待发合包字节超出协议 MTU 上限而触发硬切分的额外分段累计次数。</summary>
    public long TotalMtuSplits => Volatile.Read(ref _totalMtuSplits);

    /// <summary>因分片占用率超过低优先级阈值而被主动丢弃的 <see cref="OutboundPriority.Low"/> 帧累计数量。</summary>
    public long TotalPriorityShedLow => Volatile.Read(ref _totalPriorityShedLow);

    /// <summary>因分片占用率超过普通优先级阈值而被主动丢弃的 <see cref="OutboundPriority.Normal"/> 帧累计数量。</summary>
    public long TotalPriorityShedNormal => Volatile.Read(ref _totalPriorityShedNormal);

    /// <summary>已成功卸载到不可靠 UDP 副通道发送的 Normal/Low 帧累计数量。</summary>
    public long TotalDualChannelOffloaded => Volatile.Read(ref _totalDualChannelOffloaded);

    /// <summary>累计通过即时离线摘除与低频惰性清扫回收的离线玩家缓冲条目数。</summary>
    public long TotalPrunedOfflineBuffers => Volatile.Read(ref _totalPrunedOfflineBuffers);

    /// <summary>当前全部分片中 <c>grouped</c> 字典正在持有的玩家车道缓冲条目总数。</summary>
    public int TotalTrackedRoleBuffers
    {
        get
        {
            var total = 0;
            for (var i = 0; i < _shards.Length; i++)
            {
                total += Volatile.Read(ref _shards[i].TrackedRoleBufferCount);
            }
            return total;
        }
    }

    /// <summary>当前生效的自适应微合包窗口时长（毫秒，0 表示直发不等待）。</summary>
    public int CurrentCoalesceWindowMs => Volatile.Read(ref _currentCoalesceWindowMs);

    /// <summary>当前下行调度器的分片数量。</summary>
    public int ShardCount => _shards.Length;

    /// <summary>单个分片允许缓冲的最大估算字节预算。</summary>
    public long ShardByteBudget => _shardByteBudget;

    /// <summary>TCP 协议单次 Socket 合包允许的最大线上字节上限。</summary>
    public int TcpMaxBatchBytes => _tcpMaxBatchBytes;

    /// <summary>KCP 协议单次合包允许的最大线上字节上限（确保单段无分片）。</summary>
    public int KcpMaxBatchBytes => _kcpMaxBatchBytes;

    /// <summary>原始 UDP 协议单次数据报允许的最大线上字节上限（确保零 IP 分片）。</summary>
    public int UdpMaxBatchBytes => _udpMaxBatchBytes;

    /// <summary>
    /// 使用显式参数初始化分片下行调度器并启动全部后台分片工作协程。
    /// </summary>
    /// <param name="registry">用于按角色 ID 查找目标在线会话的会话注册表。</param>
    /// <param name="shardCount">分片数量（自动钳制在 1..64）。</param>
    /// <param name="shardByteBudget">单分片字节预算上限（最小 64KB）。</param>
    /// <param name="shardFrameLimit">单分片最大排队帧数上限（最小 64）。</param>
    /// <param name="maxCoalesceBatch">单次抽水合包基准规模（自动钳制在 1..256）。</param>
    /// <param name="logger">可选日志记录器。</param>
    /// <param name="tcpMaxBatchBytes">TCP 单批最大字节数（默认 16KB，钳制在 512B..48KB）。</param>
    /// <param name="kcpMaxBatchBytes">KCP 单批最大字节数（默认 1344B，钳制在 256B..1376B）。</param>
    /// <param name="udpMaxBatchBytes">UDP 单报最大字节数（默认 1200B，钳制在 256B..1472B）。</param>
    /// <param name="shedLowThresholdPct">触发丢弃 Low 帧的分片字节占用率百分比阈值（默认 70%）。</param>
    /// <param name="shedNormalThresholdPct">触发丢弃 Normal 帧的分片字节占用率百分比阈值（默认 85%）。</param>
    /// <param name="enableAdaptiveCoalescing">是否启用面向 Normal/Low 车道的自适应微合包窗口。</param>
    /// <param name="maxCoalesceWindowMs">自适应微合包窗口最大上限（毫秒，默认 4ms）。</param>
    /// <param name="targetTickHz">目标战斗帧率（Hz），用于自动钳制微合包最大窗口。</param>
    /// <param name="frameHeaderOverheadBytes">单帧协议头字节开销（默认 14B，自动随 <see cref="ProtocolOptions.FrameCodec"/> 同步）。</param>
    /// <param name="idleBufferPruneIntervalMs">低频惰性清理离线玩家 <c>grouped</c> 缓冲字典的时间间隔（毫秒，默认 30,000ms）。</param>
    public ShardedOutboundDispatcher(
        SessionRegistry registry,
        int shardCount = 16,
        long shardByteBudget = 8 * 1024 * 1024,
        int shardFrameLimit = 4096,
        int maxCoalesceBatch = 32,
        ILogger? logger = null,
        int tcpMaxBatchBytes = 16 * 1024,
        int kcpMaxBatchBytes = 1344,
        int udpMaxBatchBytes = 1200,
        double shedLowThresholdPct = 70.0,
        double shedNormalThresholdPct = 85.0,
        bool enableAdaptiveCoalescing = false,
        int maxCoalesceWindowMs = 4,
        int targetTickHz = 20,
        int frameHeaderOverheadBytes = ProtocolOptions.HeaderSize,
        int idleBufferPruneIntervalMs = 30_000)
    {
        _registry = registry;
        shardCount = Math.Clamp(shardCount, 1, 64);
        _shardByteBudget = Math.Max(64 * 1024, shardByteBudget);
        _shedLowBytes = (long)(_shardByteBudget * Math.Clamp(shedLowThresholdPct, 10.0, 100.0) / 100.0);
        _shedNormalBytes = (long)(_shardByteBudget * Math.Clamp(shedNormalThresholdPct, 20.0, 100.0) / 100.0);
        _shardFrameLimit = Math.Max(64, shardFrameLimit);
        _maxCoalesceBatch = Math.Clamp(maxCoalesceBatch, 1, 256);

        // 按协议区分 MTU 封顶字节（全部严格低于 85KB LOH 阈值；UDP/KCP 严格低于以太网 MTU / KCP MSS）
        _tcpMaxBatchBytes = Math.Clamp(tcpMaxBatchBytes, 512, 48 * 1024);
        _kcpMaxBatchBytes = Math.Clamp(kcpMaxBatchBytes, 256, 1376);
        _udpMaxBatchBytes = Math.Clamp(udpMaxBatchBytes, 256, 1472);

        _enableAdaptiveCoalescing = enableAdaptiveCoalescing;
        _targetTickHz = Math.Clamp(targetTickHz, 1, 240);
        _frameHeaderOverheadBytes = Math.Max(0, frameHeaderOverheadBytes);
        _idleBufferPruneIntervalMs = Math.Max(20, idleBufferPruneIntervalMs);

        // 按目标帧率自动钳制微合包窗口上限：例如 20Hz(50ms) 最高 4ms；60Hz(16ms) 最高 1ms；120Hz(8ms) 强制 0ms
        var tickBudgetBoundMs = Math.Max(0, (1000 / _targetTickHz) / 10);
        _maxCoalesceWindowMs = _enableAdaptiveCoalescing
            ? Math.Clamp(Math.Min(maxCoalesceWindowMs, tickBudgetBoundMs), 0, 10)
            : 0;
        _currentCoalesceWindowMs = _maxCoalesceWindowMs > 0 ? 1 : 0;

        _logger = logger ?? NullLogger.Instance;

        _shards = new Shard[shardCount];
        _workers = new Task[shardCount];

        for (var i = 0; i < shardCount; i++)
        {
            var shard = new Shard(_shardFrameLimit);
            _shards[i] = shard;
            _workers[i] = RunWorkerAsync(shard, i == 0, _cts.Token);
        }
    }

    /// <summary>
    /// 基于 <see cref="GatewayOptions"/> 配置对象初始化分片下行调度器。
    /// </summary>
    /// <param name="registry">网关在线会话注册表。</param>
    /// <param name="options">网关配置项。</param>
    /// <param name="logger">可选日志记录器。</param>
    public ShardedOutboundDispatcher(SessionRegistry registry, GatewayOptions options, ILogger? logger = null)
        : this(
            registry,
            options.OutboundShardCount,
            options.OutboundShardByteBudget,
            options.OutboundShardFrameLimit,
            options.OutboundMaxCoalesceBatch,
            logger,
            options.OutboundTcpMaxBatchBytes,
            options.OutboundKcpMaxBatchBytes,
            options.OutboundUdpMaxBatchBytes,
            options.OutboundShedLowThresholdPct,
            options.OutboundShedNormalThresholdPct,
            options.OutboundEnableAdaptiveCoalescing,
            options.OutboundMaxCoalesceWindowMs,
            options.OutboundTargetTickHz,
            options.Protocol.FrameCodec.HeaderOverheadBytes)
    {
    }

    /// <summary>
    /// 采集当前所有下行分片的实时水位与累计运行统计快照，供监控采样器与诊断接口使用。
    /// </summary>
    /// <returns>包含总缓冲量、最忙分片饱和度、合包效率、MTU 切分与分级丢包统计的 <see cref="OutboundDispatcherSnapshot"/>。</returns>
    public OutboundDispatcherSnapshot Snapshot()
    {
        long totalBufferedBytes = 0;
        long totalBufferedFrames = 0;
        long maxShardBytes = 0;
        int maxShardFrames = 0;

        for (var i = 0; i < _shards.Length; i++)
        {
            var b = Volatile.Read(ref _shards[i].BufferedBytes);
            var f = Volatile.Read(ref _shards[i].BufferedFrames);
            totalBufferedBytes += b;
            totalBufferedFrames += f;
            if (b > maxShardBytes) maxShardBytes = b;
            if (f > maxShardFrames) maxShardFrames = f;
        }

        return new OutboundDispatcherSnapshot(
            _shards.Length,
            _shardByteBudget,
            totalBufferedBytes,
            totalBufferedFrames,
            maxShardBytes,
            maxShardFrames,
            maxShardBytes * 100.0 / _shardByteBudget,
            TotalEnqueued,
            TotalDispatched,
            TotalDroppedBackpressure,
            TotalDroppedOffline,
            TotalSocketBatches,
            TotalBatchWireBytes,
            TotalMtuSplits,
            TotalPriorityShedLow,
            TotalPriorityShedNormal,
            TotalDualChannelOffloaded,
            CurrentCoalesceWindowMs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetShardIndex(long roleId)
    {
        var h = (uint)roleId ^ (uint)((ulong)roleId >> 32);
        return (int)(h % (uint)_shards.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetMaxBatchBytes(TransportProtocol protocol) => protocol switch
    {
        TransportProtocol.Udp => _udpMaxBatchBytes,
        TransportProtocol.Kcp => _kcpMaxBatchBytes,
        _ => _tcpMaxBatchBytes,
    };

    /// <summary>
    /// 向后兼容的非阻塞下行入队接口；自动通过 <see cref="OutboundPriorityClassifier.Classify"/> 按协议号归类 QoS 优先级。
    /// </summary>
    /// <param name="roleId">目标接收角色 ID。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读内存。</param>
    /// <returns>成功入队返回 <see langword="true"/>；因背压或分级丢包被拒绝返回 <see langword="false"/>。</returns>
    public bool TryEnqueue(long roleId, ushort protoId, uint messageId, ReadOnlyMemory<byte> payload) =>
        TryEnqueue(roleId, protoId, messageId, payload, OutboundPriorityClassifier.Classify(protoId));

    /// <summary>
    /// 支持三级优先级感知背压丢包的非阻塞下行入队接口。
    /// </summary>
    /// <remarks>
    /// 分级水位淘汰策略：
    /// <see cref="OutboundPriority.Low"/> 在分片字节水位超过 <c>ShedLowThresholdPct</c>（默认 70%）时率先丢弃；
    /// <see cref="OutboundPriority.Normal"/> 在超过 <c>ShedNormalThresholdPct</c>（默认 85%）时丢弃；
    /// <see cref="OutboundPriority.Critical"/> 独享最后 15% 受保护缓冲预算直至 100%。
    /// </remarks>
    /// <param name="roleId">目标接收角色 ID，用于确定性分片哈希路由。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息序列号或关联 ID。</param>
    /// <param name="payload">协议载荷只读内存。</param>
    /// <param name="priority">显式指定的下行 QoS 优先级车道。</param>
    /// <returns>成功入队返回 <see langword="true"/>；触发背压或优先级淘汰返回 <see langword="false"/>。</returns>
    public bool TryEnqueue(
        long roleId,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        OutboundPriority priority)
    {
        var shard = _shards[GetShardIndex(roleId)];
        var approxBytes = _frameHeaderOverheadBytes + payload.Length + 32;

        var newBytes = Interlocked.Add(ref shard.BufferedBytes, approxBytes);
        var newFrames = Interlocked.Increment(ref shard.BufferedFrames);

        // 优先级感知背压淘汰检查
        var rejectedByPriority = (priority == OutboundPriority.Low && newBytes > _shedLowBytes) ||
                                 (priority == OutboundPriority.Normal && newBytes > _shedNormalBytes);

        if (rejectedByPriority || newBytes > _shardByteBudget || newFrames > _shardFrameLimit)
        {
            Interlocked.Add(ref shard.BufferedBytes, -approxBytes);
            Interlocked.Decrement(ref shard.BufferedFrames);
            Interlocked.Increment(ref _totalDroppedBackpressure);
            if (rejectedByPriority)
            {
                if (priority == OutboundPriority.Low) Interlocked.Increment(ref _totalPriorityShedLow);
                else Interlocked.Increment(ref _totalPriorityShedNormal);
            }
            return false;
        }

        var targetChannel = priority switch
        {
            OutboundPriority.Critical => shard.CriticalChannel,
            OutboundPriority.Normal => shard.NormalChannel,
            _ => shard.LowChannel,
        };

        var item = new QueuedPush(roleId, new OutboundFrame(protoId, messageId, payload), approxBytes);
        if (!targetChannel.Writer.TryWrite(item))
        {
            Interlocked.Add(ref shard.BufferedBytes, -approxBytes);
            Interlocked.Decrement(ref shard.BufferedFrames);
            Interlocked.Increment(ref _totalDroppedBackpressure);
            return false;
        }

        Interlocked.Increment(ref _totalEnqueued);
        shard.NotifyWake(priority == OutboundPriority.Critical);
        return true;
    }

    private async Task RunWorkerAsync(Shard shard, bool isAdaptiveController, CancellationToken ct)
    {
        var grouped = new Dictionary<long, RoleLaneBuffers>(128);
        var activeRoles = new List<long>(128);
        var pruneScratch = new List<long>(64);
        var drainLimit = Math.Max(64, _maxCoalesceBatch * 16);
        var pruneTicks = (long)(_idleBufferPruneIntervalMs * 0.001 * Stopwatch.Frequency);
        var lastPruneTs = Stopwatch.GetTimestamp();
        var peakGroupedCount = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 若全部 3 条优先级车道均为空，则挂起等待唤醒信号；若尚有活跃玩家缓存则附带低频惰性清理唤醒窗口
                if (!HasAnyPending(shard))
                {
                    Volatile.Write(ref shard.Signaled, 0);
                    if (!HasAnyPending(shard))
                    {
                        if (grouped.Count > 0)
                        {
                            await shard.WakeSignal.WaitAsync(_idleBufferPruneIntervalMs, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await shard.WakeSignal.WaitAsync(ct).ConfigureAwait(false);
                        }
                    }
                }

                // 1. 严格按优先级顺序抽干 3 条车道：Critical -> Normal -> Low
                var drainedCritical = DrainLane(shard, shard.CriticalChannel, grouped, activeRoles, OutboundPriority.Critical, drainLimit);
                var drainedNormal = DrainLane(shard, shard.NormalChannel, grouped, activeRoles, OutboundPriority.Normal, drainLimit);
                var drainedLow = DrainLane(shard, shard.LowChannel, grouped, activeRoles, OutboundPriority.Low, drainLimit);
                Volatile.Write(ref shard.CriticalPending, 0);

                if (activeRoles.Count == 0)
                {
                    if (grouped.Count > 0 && Stopwatch.GetTimestamp() - lastPruneTs >= pruneTicks)
                    {
                        lastPruneTs = Stopwatch.GetTimestamp();
                        PruneOfflineRoleBuffers(grouped, pruneScratch, ref peakGroupedCount);
                    }
                    Volatile.Write(ref shard.TrackedRoleBufferCount, grouped.Count);
                    continue;
                }

                // 2. 应用层 Nagle 自适应微合包窗口（仅在无 Critical 帧且尚无角色攒满单协议 MTU 批次时触发）
                if (_enableAdaptiveCoalescing && drainedCritical == 0 && (drainedNormal + drainedLow) > 0)
                {
                    var windowMs = Volatile.Read(ref _currentCoalesceWindowMs);
                    if (windowMs > 0 && !AnyRoleReachedBatchThreshold(grouped, activeRoles))
                    {
                        // 先排空残留的唤醒信号许可，确保微合包窗口真正进入最多 windowMs 的等待
                        shard.WakeSignal.Wait(0, CancellationToken.None);
                        Volatile.Write(ref shard.Signaled, 0);
                        if (Volatile.Read(ref shard.CriticalPending) == 0 && !HasAnyPending(shard))
                        {
                            // 最多等待 windowMs；一旦有 Critical 关键帧或突发流量入队将立即提前唤醒
                            await shard.WakeSignal.WaitAsync(windowMs, ct).ConfigureAwait(false);
                        }

                        // 微合包窗口结束后再次抽干新到达的各优先级帧
                        DrainLane(shard, shard.CriticalChannel, grouped, activeRoles, OutboundPriority.Critical, drainLimit);
                        DrainLane(shard, shard.NormalChannel, grouped, activeRoles, OutboundPriority.Normal, drainLimit);
                        DrainLane(shard, shard.LowChannel, grouped, activeRoles, OutboundPriority.Low, drainLimit);
                    }
                }

                // 3. 严格按跨角色优先级分阶段派发，彻底隔离不同优先级车道：
                //    阶段 A：全部 Critical 帧（走可靠主连接，绝不与 Normal/Low 混合）
                //    阶段 B：全部 Normal 帧（若已绑定则卸载至 UDP 副通道，按协议 MTU 硬切分）
                //    阶段 C：全部 Low 帧（若已绑定则卸载至 UDP 副通道，按协议 MTU 硬切分）
                await DispatchPhaseAsync(grouped, activeRoles, OutboundPriority.Critical, ct).ConfigureAwait(false);
                await DispatchPhaseAsync(grouped, activeRoles, OutboundPriority.Normal, ct).ConfigureAwait(false);
                await DispatchPhaseAsync(grouped, activeRoles, OutboundPriority.Low, ct).ConfigureAwait(false);

                // 4. 离线清零即 Remove：本轮派发清零后若角色已离线，立即摘除其缓冲条目防止字典随历史角色无限膨胀
                for (var i = 0; i < activeRoles.Count; i++)
                {
                    var roleId = activeRoles[i];
                    if (grouped.TryGetValue(roleId, out var lanes) && !lanes.HasAny && IsRoleOffline(roleId))
                    {
                        grouped.Remove(roleId);
                        Interlocked.Increment(ref _totalPrunedOfflineBuffers);
                    }
                }

                activeRoles.Clear();

                // 5. 低频惰性清理：清扫此前在线收包后静默下线、不再产生新流量的残留角色缓冲并适时缩容桶数组
                if (grouped.Count > peakGroupedCount)
                {
                    peakGroupedCount = grouped.Count;
                }

                var nowTs = Stopwatch.GetTimestamp();
                if (grouped.Count > 0 && nowTs - lastPruneTs >= pruneTicks)
                {
                    lastPruneTs = nowTs;
                    PruneOfflineRoleBuffers(grouped, pruneScratch, ref peakGroupedCount);
                }

                Volatile.Write(ref shard.TrackedRoleBufferCount, grouped.Count);

                if (isAdaptiveController && _enableAdaptiveCoalescing)
                {
                    UpdateAdaptiveWindowIfDue();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 调度器正常停止退出
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsRoleOffline(long roleId) =>
        !_registry.TryGetByRoleId(roleId, out var session) || session is null || !session.IsConnected;

    private void PruneOfflineRoleBuffers(
        Dictionary<long, RoleLaneBuffers> grouped,
        List<long> pruneScratch,
        ref int peakGroupedCount)
    {
        if (grouped.Count > peakGroupedCount)
        {
            peakGroupedCount = grouped.Count;
        }

        pruneScratch.Clear();
        foreach (var kv in grouped)
        {
            if (!kv.Value.HasAny && IsRoleOffline(kv.Key))
            {
                pruneScratch.Add(kv.Key);
            }
        }

        if (pruneScratch.Count > 0)
        {
            for (var i = 0; i < pruneScratch.Count; i++)
            {
                grouped.Remove(pruneScratch[i]);
            }

            Interlocked.Add(ref _totalPrunedOfflineBuffers, pruneScratch.Count);
            if (peakGroupedCount > 1024 && grouped.Count < peakGroupedCount / 4)
            {
                grouped.TrimExcess();
                peakGroupedCount = grouped.Count;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyPending(Shard shard) =>
        shard.CriticalChannel.Reader.Count > 0 ||
        shard.NormalChannel.Reader.Count > 0 ||
        shard.LowChannel.Reader.Count > 0;

    private static int DrainLane(
        Shard shard,
        Channel<QueuedPush> channel,
        Dictionary<long, RoleLaneBuffers> grouped,
        List<long> activeRoles,
        OutboundPriority priority,
        int limit)
    {
        var reader = channel.Reader;
        var drained = 0;

        while (drained < limit && reader.TryRead(out var item))
        {
            Interlocked.Add(ref shard.BufferedBytes, -item.ApproxBytes);
            Interlocked.Decrement(ref shard.BufferedFrames);
            drained++;

            if (!grouped.TryGetValue(item.RoleId, out var lanes))
            {
                lanes = new RoleLaneBuffers();
                grouped[item.RoleId] = lanes;
            }

            if (!lanes.HasAny)
            {
                activeRoles.Add(item.RoleId);
            }

            var targetList = priority switch
            {
                OutboundPriority.Critical => lanes.Critical,
                OutboundPriority.Normal => lanes.Normal,
                _ => lanes.Low,
            };
            targetList.Add(item.Frame);
        }

        return drained;
    }

    private bool AnyRoleReachedBatchThreshold(Dictionary<long, RoleLaneBuffers> grouped, List<long> activeRoles)
    {
        for (var i = 0; i < activeRoles.Count; i++)
        {
            var roleId = activeRoles[i];
            if (!_registry.TryGetByRoleId(roleId, out var session) || session is null) continue;

            var lanes = grouped[roleId];
            var targetSession = session.ResolveOutboundChannel(OutboundPriority.Normal, out _);
            var threshold = GetMaxBatchBytes(targetSession.Protocol);

            var sum = 0;
            for (var j = 0; j < lanes.Normal.Count; j++) sum += _frameHeaderOverheadBytes + lanes.Normal[j].Payload.Length;
            if (sum >= threshold) return true;

            sum = 0;
            for (var j = 0; j < lanes.Low.Count; j++) sum += _frameHeaderOverheadBytes + lanes.Low[j].Payload.Length;
            if (sum >= threshold) return true;
        }

        return false;
    }

    private async ValueTask DispatchPhaseAsync(
        Dictionary<long, RoleLaneBuffers> grouped,
        List<long> activeRoles,
        OutboundPriority priority,
        CancellationToken ct)
    {
        for (var r = 0; r < activeRoles.Count; r++)
        {
            var roleId = activeRoles[r];
            var lanes = grouped[roleId];
            var list = priority switch
            {
                OutboundPriority.Critical => lanes.Critical,
                OutboundPriority.Normal => lanes.Normal,
                _ => lanes.Low,
            };

            var count = list.Count;
            if (count == 0) continue;

            if (!_registry.TryGetByRoleId(roleId, out var primarySession) ||
                primarySession is null ||
                !primarySession.IsConnected)
            {
                Interlocked.Add(ref _totalDroppedOffline, count);
                list.Clear();
                continue;
            }

            // 双通道解析：Critical 强制走 TCP/KCP 主连接；Normal/Low 若已挂载 UDP 副通道则自动卸载分流
            var targetSession = primarySession.ResolveOutboundChannel(priority, out var offloaded);
            var maxBatchBytes = GetMaxBatchBytes(targetSession.Protocol);

            try
            {
                if (count == 1)
                {
                    var f = list[0];
                    await targetSession.SendPacketAsync(f.ProtoId, f.MessageId, f.Payload, ct).ConfigureAwait(false);
                    var wireBytes = _frameHeaderOverheadBytes + f.Payload.Length;
                    Interlocked.Increment(ref _totalDispatched);
                    Interlocked.Increment(ref _totalSocketBatches);
                    Interlocked.Add(ref _totalBatchWireBytes, wireBytes);
                    if (offloaded) Interlocked.Increment(ref _totalDualChannelOffloaded);
                }
                else
                {
                    // 协议感知 MTU 硬切分（UDP <= 1200B，KCP <= 1344B，TCP <= 16KB），防止底层分片与大对象分配
                    var start = 0;
                    var chunkBytes = 0;
                    var chunksSent = 0;

                    for (var i = 0; i < count; i++)
                    {
                        var frameWireBytes = _frameHeaderOverheadBytes + list[i].Payload.Length;
                        if (i > start && chunkBytes + frameWireBytes > maxBatchBytes)
                        {
                            await SendChunkAsync(targetSession, list, start, i - start, offloaded, ct).ConfigureAwait(false);
                            chunksSent++;
                            start = i;
                            chunkBytes = 0;
                        }

                        chunkBytes += frameWireBytes;
                    }

                    if (start < count)
                    {
                        await SendChunkAsync(targetSession, list, start, count - start, offloaded, ct).ConfigureAwait(false);
                        chunksSent++;
                    }

                    if (chunksSent > 1)
                    {
                        Interlocked.Add(ref _totalMtuSplits, chunksSent - 1);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "[Outbound] Failed sending {Priority} batch to role {RoleId}.", priority, roleId);
            }
            finally
            {
                list.Clear();
            }
        }
    }

    private async ValueTask SendChunkAsync(
        GatewaySession session,
        List<OutboundFrame> list,
        int start,
        int count,
        bool offloaded,
        CancellationToken ct)
    {
        var arr = ArrayPool<OutboundFrame>.Shared.Rent(count);
        try
        {
            list.CopyTo(start, arr, 0, count);
            var wireBytes = await session.SendBatchAsync(arr.AsMemory(0, count), ct).ConfigureAwait(false);
            Interlocked.Add(ref _totalDispatched, count);
            Interlocked.Increment(ref _totalSocketBatches);
            Interlocked.Add(ref _totalBatchWireBytes, wireBytes);
            if (offloaded) Interlocked.Add(ref _totalDualChannelOffloaded, count);
        }
        finally
        {
            ArrayPool<OutboundFrame>.Shared.Return(arr, clearArray: true);
        }
    }

    private void UpdateAdaptiveWindowIfDue()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedSec = (now - _lastAdaptTs) / (double)Stopwatch.Frequency;
        if (elapsedSec < 0.25) return;

        var curDispatched = TotalDispatched;
        var curBatches = TotalSocketBatches;
        var deltaDispatched = curDispatched - _lastAdaptDispatched;
        var deltaBatches = curBatches - _lastAdaptBatches;

        _lastAdaptTs = now;
        _lastAdaptDispatched = curDispatched;
        _lastAdaptBatches = curBatches;

        var pps = deltaDispatched / elapsedSec;
        var avgFramesPerBatch = deltaBatches > 0 ? deltaDispatched / (double)deltaBatches : 0;
        var curWin = Volatile.Read(ref _currentCoalesceWindowMs);

        // 自适应合包调节策略：
        // 1. 低流量阶段（< 2,000 pps）-> 归零 0ms 直发，确保最低延迟；
        // 2. 高流量且零散发送（>= 2,000 pps 且均批帧数 < 2.0）-> 逐步上调窗口直至 _maxCoalesceWindowMs；
        // 3. 合包率已足够高（均批帧数 >= 5.0）-> 逐步下调窗口以削减 P99 尾延迟。
        int nextWin;
        if (pps < 2000 || _maxCoalesceWindowMs == 0)
        {
            nextWin = 0;
        }
        else if (avgFramesPerBatch < 2.0)
        {
            nextWin = Math.Min(_maxCoalesceWindowMs, curWin + 1);
        }
        else if (avgFramesPerBatch >= 5.0 && curWin > 0)
        {
            nextWin = curWin - 1;
        }
        else
        {
            nextWin = curWin;
        }

        Volatile.Write(ref _currentCoalesceWindowMs, nextWin);
    }

    /// <summary>
    /// 优雅关闭所有分片通道、取消并等待后台调度协程退出，最后释放信号量与取消令牌资源。
    /// </summary>
    /// <returns>表示异步释放完成的任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var s in _shards)
        {
            s.CriticalChannel.Writer.TryComplete();
            s.NormalChannel.Writer.TryComplete();
            s.LowChannel.Writer.TryComplete();
        }

        try { _cts.Cancel(); } catch { }
        try { await Task.WhenAll(_workers).ConfigureAwait(false); } catch { }
        foreach (var s in _shards)
        {
            s.Dispose();
        }
        _cts.Dispose();
    }
}
