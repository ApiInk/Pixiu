using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Pixiu.AOI;
using Pixiu.Ecs;
using Pixiu.Sync;

namespace Pixiu.Battle.Core.Ecs;

/// <summary>
/// 通用三级同步与按网关多玩家聚合广播系统，负责作为管线末端系统执行本帧下行收敛与发送。
/// </summary>
/// <remarks>
/// 核心职责分为四个阶段：
/// <list type="number">
/// <item><description>实现 <see cref="IResyncSnapshotProvider"/>：当慢观察者 Tier-1 状态队列溢出时，读取其当前 AOI 可见实体列表并编码全量 Enter Upsert 恢复帧；</description></item>
/// <item><description>实现 <see cref="ISyncFlushTarget"/>：接收 <see cref="SceneSyncEngine"/> 因果过滤后的有序帧；</description></item>
/// <item><description>严格按 Tier-1（State）/ Tier-2（Snapshot）/ Tier-3（Transient）三个独立桶分相派发，保证绝不发生跨级乱序反转，同时对同一网关上共享同一块 <see cref="TickPayloadArena"/> 切片的观察者自动聚合为单次 <c>PushMultiPlayerAsync</c> 批量调用；</description></item>
/// <item><description>仅在所有下行推送全部完成后才回收批次对象并调用 <see cref="TickPayloadArena.Reset"/>，实现稳态零每帧 <c>byte[]</c> GC。</description></item>
/// </list>
/// </remarks>
public sealed class SyncBroadcastSystem : ISceneSystem, IResyncSnapshotProvider, ISyncFlushTarget
{
    private readonly struct SharedBatchKey(
        SyncTier tier,
        string gatewayNodeId,
        ushort protoId,
        uint messageId,
        byte[] payloadArray,
        int offset,
        int length) : IEquatable<SharedBatchKey>
    {
        public readonly SyncTier Tier = tier;
        public readonly string GatewayNodeId = gatewayNodeId;
        public readonly ushort ProtoId = protoId;
        public readonly uint MessageId = messageId;
        public readonly byte[] PayloadArray = payloadArray;
        public readonly int Offset = offset;
        public readonly int Length = length;

        public bool Equals(SharedBatchKey other) =>
            Tier == other.Tier &&
            ProtoId == other.ProtoId &&
            MessageId == other.MessageId &&
            Offset == other.Offset &&
            Length == other.Length &&
            ReferenceEquals(PayloadArray, other.PayloadArray) &&
            string.Equals(GatewayNodeId, other.GatewayNodeId, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is SharedBatchKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            (int)Tier,
            StringComparer.Ordinal.GetHashCode(GatewayNodeId),
            ProtoId,
            MessageId,
            RuntimeHelpers.GetHashCode(PayloadArray),
            Offset,
            Length);
    }

    private sealed class BatchEntry
    {
        public string GatewayNodeId = string.Empty;
        public SyncFrame Frame;
        public readonly List<long> RoleIds = new(64);
    }

    private readonly long _sceneId;
    private readonly DualRingGridAoi _aoi;
    private readonly SceneSyncEngine _sync;
    private readonly TickPayloadArena _arena;
    private readonly ISceneOutboundSink _outbound;
    private readonly Dictionary<long, string> _observerGateways;
    private readonly Func<AoiEntityKey, Entity> _entityResolver;
    private EcsWorld? _world;

    // 可复用的单帧聚合与分桶临时缓冲区（零每帧堆分配）
    private readonly List<AoiEntityKey> _resyncVisibleScratch = new(128);
    private readonly HashSet<long> _resyncingObservers = new(16);
    private readonly Dictionary<SharedBatchKey, BatchEntry> _coalesceMap = new(512);
    private readonly List<BatchEntry> _tier1State = new(128);
    private readonly List<BatchEntry> _tier2Snapshot = new(256);
    private readonly List<BatchEntry> _tier3Transient = new(256);
    private readonly Stack<BatchEntry> _batchPool = new(512);

    private long _totalBroadcastFrames;
    private long _totalBroadcastRecipients;

    /// <inheritdoc />
    public string Name => nameof(SyncBroadcastSystem);
    /// <summary>获取自场景启动以来累计发出的聚合广播帧总数。</summary>
    public long TotalBroadcastFrames => Volatile.Read(ref _totalBroadcastFrames);
    /// <summary>获取自场景启动以来累计覆盖的广播接收人次数。</summary>
    public long TotalBroadcastRecipients => Volatile.Read(ref _totalBroadcastRecipients);

    /// <summary>
    /// 初始化三级同步与多玩家聚合广播系统。
    /// </summary>
    /// <param name="sceneId">所属场景实例 ID。</param>
    /// <param name="aoi">双环稀疏网格 AOI 引擎，用于在 Resync 时查询观察者当前可见目标。</param>
    /// <param name="sync">三级下行同步引擎。</param>
    /// <param name="arena">单帧零 GC 序列化载荷内存池。</param>
    /// <param name="outbound">网关多玩家下行输出目标。</param>
    /// <param name="observerGateways">观察者角色 ID 到所在网关节点 ID 的路由字典。</param>
    /// <param name="entityResolver">由 AOI 实体主键解析存活 ECS 实体的委托。</param>
    public SyncBroadcastSystem(
        long sceneId,
        DualRingGridAoi aoi,
        SceneSyncEngine sync,
        TickPayloadArena arena,
        ISceneOutboundSink outbound,
        Dictionary<long, string> observerGateways,
        Func<AoiEntityKey, Entity> entityResolver)
    {
        _sceneId = sceneId;
        _aoi = aoi;
        _sync = sync;
        _arena = arena;
        _outbound = outbound;
        _observerGateways = observerGateways;
        _entityResolver = entityResolver;
    }

    /// <inheritdoc />
    public void OnTick(SceneTickContext ctx)
    {
        _world = ctx.World;
        _coalesceMap.Clear();
        _resyncingObservers.Clear();

        // 1. 排空 SceneSyncEngine，将各观察者下行帧按优先级与共享内存段分类并聚合进三级桶
        _sync.FlushAll(this);

        // 2. 按严格因果分相依次下发：Tier-1 状态帧 -> Tier-2 合并快照 -> Tier-3 瞬态表现帧
        long framesSent = 0;
        long recipientsSent = 0;
        DispatchTier(_tier1State, ref framesSent, ref recipientsSent);
        DispatchTier(_tier2Snapshot, ref framesSent, ref recipientsSent);
        DispatchTier(_tier3Transient, ref framesSent, ref recipientsSent);

        if (framesSent > 0)
        {
            Interlocked.Add(ref _totalBroadcastFrames, framesSent);
            Interlocked.Add(ref _totalBroadcastRecipients, recipientsSent);
        }

        // 3. 回收全部批次对象并重置本帧 Arena（此时全部 PushMultiPlayerAsync 均已写入完成，重置绝对安全）
        _coalesceMap.Clear();
        _resyncingObservers.Clear();
        RecycleTier(_tier1State);
        RecycleTier(_tier2Snapshot);
        RecycleTier(_tier3Transient);
        _arena.Reset();
    }

    /// <inheritdoc />
    public void BuildResyncFrames(long observerRoleId, List<SyncFrame> output)
    {
        if (_world is null) return;

        _aoi.CopyVisibleTargetsOf(observerRoleId, _resyncVisibleScratch);
        var trPool = _world.GetPool<Transform2DComponent>();
        var vitalPool = _world.GetPool<VitalComponent>();
        var tagPool = _world.GetPool<StateTagComponent>();

        for (var i = 0; i < _resyncVisibleScratch.Count; i++)
        {
            var targetKey = _resyncVisibleScratch[i];
            var entity = _entityResolver(targetKey);
            if (entity.IsNull || !_world.IsAlive(entity)) continue;
            if (!trPool.TryGet(entity, out var tr)) continue;

            vitalPool.TryGet(entity, out var vital);
            tagPool.TryGet(entity, out var tags);

            var payload = SimPayloadCodec.EncodeEntityEnter(_arena, targetKey, in tr, in vital, tags.Combined);
            output.Add(new SyncFrame(SimProtoIds.EntityEnterNotify, 0, payload));
        }
    }

    /// <inheritdoc />
    public void EmitFrame(long observerRoleId, SyncTier tier, in SyncFrame frame)
    {
        if (!_observerGateways.TryGetValue(observerRoleId, out var gwId) || string.IsNullOrEmpty(gwId))
        {
            return;
        }

        var targetList = tier switch
        {
            SyncTier.State => _tier1State,
            SyncTier.Snapshot => _tier2Snapshot,
            _ => _tier3Transient,
        };

        // 禁止合并 Resync 起止信封及任意位于 Begin..End 窗口内的中间恢复帧，
        // 避免单个观察者的全量恢复序列因合并到前序正常/其他玩家批次中而产生乱序反转。
        var isResyncBegin = frame.ProtoId == SyncProtocolIds.SceneResyncBeginNotify;
        var isResyncEnd = frame.ProtoId == SyncProtocolIds.SceneResyncEndNotify;
        var inResyncWindow = isResyncBegin || isResyncEnd || _resyncingObservers.Contains(observerRoleId);

        if (isResyncBegin)
        {
            _resyncingObservers.Add(observerRoleId);
        }
        else if (isResyncEnd)
        {
            _resyncingObservers.Remove(observerRoleId);
        }

        if (!inResyncWindow && MemoryMarshal.TryGetArray(frame.Payload, out var seg) && seg.Array is not null)
        {
            var batchKey = new SharedBatchKey(
                tier,
                gwId,
                frame.ProtoId,
                frame.MessageId,
                seg.Array,
                seg.Offset,
                seg.Count);

            if (_coalesceMap.TryGetValue(batchKey, out var existing))
            {
                existing.RoleIds.Add(observerRoleId);
                return;
            }

            var entry = RentBatchEntry(gwId, in frame);
            entry.RoleIds.Add(observerRoleId);
            targetList.Add(entry);
            _coalesceMap[batchKey] = entry;
            return;
        }

        var solo = RentBatchEntry(gwId, in frame);
        solo.RoleIds.Add(observerRoleId);
        targetList.Add(solo);
    }

    private void DispatchTier(List<BatchEntry> list, ref long framesSent, ref long recipientsSent)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (entry.RoleIds.Count == 0) continue;

            var roleSpan = CollectionsMarshal.AsSpan(entry.RoleIds);
            var vt = _outbound.PushMultiPlayerAsync(
                entry.GatewayNodeId,
                entry.Frame.ProtoId,
                entry.Frame.MessageId,
                _sceneId,
                roleSpan,
                entry.Frame.Payload.Span);

            if (!vt.IsCompletedSuccessfully)
            {
                ObservePendingPush(vt);
            }

            framesSent++;
            recipientsSent += entry.RoleIds.Count;
        }
    }

    private static void ObservePendingPush(ValueTask vt)
    {
        if (vt.IsCompleted)
        {
            if (vt.IsFaulted)
            {
                _ = vt.AsTask().Exception;
            }
            return;
        }

        _ = AwaitPendingPushAsync(vt);
    }

    private static async Task AwaitPendingPushAsync(ValueTask vt)
    {
        try
        {
            await vt.ConfigureAwait(false);
        }
        catch
        {
            // 非阻塞下发失败隔离单批次，绝不以 .GetAwaiter().GetResult() 阻塞单线程逻辑帧 Tick
        }
    }

    private void RecycleTier(List<BatchEntry> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            entry.GatewayNodeId = string.Empty;
            entry.Frame = default;
            entry.RoleIds.Clear();
            _batchPool.Push(entry);
        }
        list.Clear();
    }

    private BatchEntry RentBatchEntry(string gwId, in SyncFrame frame)
    {
        var entry = _batchPool.Count > 0 ? _batchPool.Pop() : new BatchEntry();
        entry.GatewayNodeId = gwId;
        entry.Frame = frame;
        entry.RoleIds.Clear();
        return entry;
    }
}
