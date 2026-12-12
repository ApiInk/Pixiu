using System.Buffers.Binary;
using Pixiu.AOI;

namespace Pixiu.Sync;

/// <summary>
/// Tier-2 状态快照（Snapshot）增量合并的语义域枚举。
/// </summary>
/// <remarks>
/// 合并键由 <c>(EntityKind, EntityId, SyncDomain)</c> 组成：例如移动帧（Move）与停止帧（Stop）共用 <see cref="Position"/> 域，
/// 从而确保同一刷出窗口内的 Stop 帧能够确定性地覆盖陈旧的 Move 帧。
/// </remarks>
public enum SyncDomain : byte
{
    /// <summary>位置、朝向与移动状态域。</summary>
    Position = 1,
    /// <summary>生命值（HP）变化域。</summary>
    Hp = 2,
    /// <summary>法力/能量值（MP）变化域。</summary>
    Mp = 3,
    /// <summary>战斗属性面板同步域。</summary>
    Attributes = 4,
    /// <summary>外观、动作或可见状态同步域。</summary>
    VisualState = 5,
    /// <summary>Buff 列表状态同步域。</summary>
    Buffs = 6,
}

/// <summary>
/// Tier-2 状态快照在单个刷出窗口内执行去重覆盖合并所使用的复合主键。
/// </summary>
/// <param name="Kind">目标实体类别。</param>
/// <param name="EntityId">目标实体 ID。</param>
/// <param name="Domain">目标语义同步域。</param>
public readonly record struct SnapshotMergeKey(EntityKind Kind, long EntityId, SyncDomain Domain);

/// <summary>
/// 待下行发送给观察者的单帧二进制同步载荷封装。
/// </summary>
/// <param name="ProtoId">协议号（Protocol ID）。</param>
/// <param name="MessageId">消息关联序号（广播通知通常为 0）。</param>
/// <param name="Payload">已序列化的只读二进制载荷切片，可在多观察者广播间零拷贝共享。</param>
public readonly record struct SyncFrame(
    ushort ProtoId,
    uint MessageId,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// 同步引擎内置的系统级控制协议号常量定义。
/// </summary>
public static class SyncProtocolIds
{
    /// <summary>收敛式全量重同步起始信封协议号，载荷大端布局：<c>[sceneId:8B][resyncSeq:8B][entityCount:4B]</c>。</summary>
    public const ushort SceneResyncBeginNotify = 15101;

    /// <summary>收敛式全量重同步结束信封协议号，载荷大端布局：<c>[sceneId:8B][resyncSeq:8B]</c>。</summary>
    public const ushort SceneResyncEndNotify = 15102;
}

/// <summary>
/// 三级分级下行同步引擎的背压预算与拥塞控制配置项。
/// </summary>
public sealed class SceneSyncOptions
{
    /// <summary>单个观察者 Tier-1 状态队列允许缓冲的最大字节数；超出后触发幂等收敛式 <c>SceneResync</c>。</summary>
    public int MaxStateBytesPerObserver { get; set; } = 256 * 1024;

    /// <summary>单个观察者 Tier-1 状态队列的硬性帧数上限；超出后触发 <c>SceneResync</c>。</summary>
    public int MaxStateFramesPerObserver { get; set; } = 256;

    /// <summary>单个观察者在单个刷出窗口内允许保留的最大 Tier-3 瞬态表现帧数量（发生拥塞时优先丢弃超出部分）。</summary>
    public int MaxTransientFramesPerObserver { get; set; } = 64;
}

/// <summary>
/// 收敛重同步快照构造器回调接口。
/// </summary>
/// <remarks>
/// 当某个慢观察者的 Tier-1 状态队列超出字节或帧数预算时，引擎会调用该接口收集其当前视野内全部实体的全量覆盖（Upsert）帧，
/// 并自动以 <c>SceneResyncBegin -&gt; 全量实体 Upsert 帧 -&gt; SceneResyncEnd</c> 的幂等协议信封下发以恢复一致状态。
/// </remarks>
public interface IResyncSnapshotProvider
{
    /// <summary>
    /// 为指定观察者构建当前视野内所有实体的全量状态恢复帧列表。
    /// </summary>
    /// <param name="observerRoleId">需要执行重同步的观察者角色 ID。</param>
    /// <param name="output">接收生成帧的可复用输出列表。</param>
    void BuildResyncFrames(long observerRoleId, List<SyncFrame> output);
}

/// <summary>
/// 下行同步消息的三级重要度分级枚举。
/// </summary>
public enum SyncTier : byte
{
    /// <summary>Tier-1 关键生命周期与结构化状态帧（进视野/离视野/出生/死亡/复活），永不静默丢弃。</summary>
    State = 1,
    /// <summary>Tier-2 可覆盖增量快照帧（移动/停步/血量/属性），同窗口按语义域合并并受因果序列保护。</summary>
    Snapshot = 2,
    /// <summary>Tier-3 瞬态表现效果帧（伤害飘字/受击特效/施法动作），拥塞时优先丢弃。</summary>
    Transient = 3,
}

/// <summary>
/// 接收同步引擎按严格因果序刷出的下行帧的传输层输出目标接口。
/// </summary>
public interface ISyncFlushTarget
{
    /// <summary>
    /// 向指定观察者发送一条已完成合并与因果过滤的同步帧。
    /// </summary>
    /// <param name="observerRoleId">目标观察者角色 ID。</param>
    /// <param name="tier">该帧所属的三级同步优先级。</param>
    /// <param name="frame">只读二进制同步帧结构体。</param>
    void EmitFrame(long observerRoleId, SyncTier tier, in SyncFrame frame);
}

/// <summary>
/// 同步引擎运行期累计统计指标快照，用于可观测性监控、合并率分析与压测评估。
/// </summary>
/// <param name="StateFramesEmitted">累计发出的 Tier-1 状态帧总数（含 Resync 信封与全量恢复帧）。</param>
/// <param name="SnapshotFramesEnqueued">累计入队的 Tier-2 快照帧总数。</param>
/// <param name="SnapshotFramesMergedOverwrites">同一窗口内被同语义域新帧合并覆盖掉的快照次数。</param>
/// <param name="SnapshotFramesStaleCausalitySkipped">因序号早于实体销毁/离视野墓碑而被因果过滤丢弃的陈旧快照次数。</param>
/// <param name="SnapshotFramesEmitted">实际下发的 Tier-2 快照帧总数。</param>
/// <param name="TransientFramesEmitted">实际下发的 Tier-3 瞬态效果帧总数。</param>
/// <param name="TransientFramesDropped">因超出单帧上限或处于 Resync 状态而被丢弃的 Tier-3 帧总数。</param>
/// <param name="ResyncsTriggered">因 Tier-1 队列溢出而触发收敛全量重同步的总次数。</param>
public readonly record struct SyncEngineMetrics(
    long StateFramesEmitted,
    long SnapshotFramesEnqueued,
    long SnapshotFramesMergedOverwrites,
    long SnapshotFramesStaleCausalitySkipped,
    long SnapshotFramesEmitted,
    long TransientFramesEmitted,
    long TransientFramesDropped,
    long ResyncsTriggered);

/// <summary>
/// 通用三级因果分级下行同步引擎（100% 兼容 NativeAOT，单场景实例单线程独占运行）。
/// </summary>
/// <remarks>
/// 三级流量治理与因果一致性模型：
/// <list type="bullet">
/// <item><description><b>Tier-1（State）</b>：绝不静默丢包，受每观察者字节数与帧数双重有界保护，同时追踪每个实体的最新销毁序号（<c>LatestDestroySeq</c>）；一旦溢出即切换为幂等收敛式 <c>SceneResyncBegin/End</c> 全量自愈。</description></item>
/// <item><description><b>Tier-2（Snapshot）</b>：按 <c>(EntityKind, EntityId, SyncDomain)</c> 增量合并覆盖最新状态，并在刷出前自动剔除序号早于 <c>LatestDestroySeq</c> 的陈旧快照，根治“实体已死亡/离视野却后发移动包”的幽灵乱序问题。</description></item>
/// <item><description><b>Tier-3（Transient）</b>：按序追加保留多段连击飘字而不互相覆盖，但在网络拥塞超限时最先被降级丢弃以保核心状态通道。</description></item>
/// </list>
/// 刷出严格遵循因果序：<c>State（或 Resync） -&gt; 因果过滤后的 Merged Snapshots -&gt; Transient Effects</c>。
/// </remarks>
public sealed class SceneSyncEngine
{
    private readonly struct StateEntry(
        AoiEntityKey entityKey,
        bool isDestroy,
        long seq,
        SyncFrame frame)
    {
        public readonly AoiEntityKey EntityKey = entityKey;
        public readonly bool IsDestroy = isDestroy;
        public readonly long Seq = seq;
        public readonly SyncFrame Frame = frame;
    }

    private readonly struct SnapshotEntry(long seq, SyncFrame frame)
    {
        public readonly long Seq = seq;
        public readonly SyncFrame Frame = frame;
    }

    private sealed class ObserverBuffer
    {
        public readonly Queue<StateEntry> StateQueue = new(16);
        public int StateBufferedBytes;
        public bool NeedsResync;
        public long ResyncSeq;

        public readonly Dictionary<SnapshotMergeKey, SnapshotEntry> Snapshots = new(32);
        public readonly Dictionary<AoiEntityKey, long> LatestDestroySeq = new(16);
        public readonly Queue<SyncFrame> Transients = new(16);

        public bool HasPending => NeedsResync || StateQueue.Count > 0 || Snapshots.Count > 0 || Transients.Count > 0;

        public void ClearAll()
        {
            StateQueue.Clear();
            StateBufferedBytes = 0;
            NeedsResync = false;
            Snapshots.Clear();
            LatestDestroySeq.Clear();
            Transients.Clear();
        }
    }

    private readonly long _sceneId;
    private readonly SceneSyncOptions _options;
    private readonly IResyncSnapshotProvider? _resyncProvider;
    private readonly Dictionary<long, ObserverBuffer> _observers = new(512);
    private readonly List<SyncFrame> _resyncScratch = new(128);
    private long _seqCounter;
    private bool _hasPendingFrames;
    private long _pendingAborts;

    // 运行期统计计数器
    private long _stateEmitted;
    private long _snapEnqueued;
    private long _snapMerged;
    private long _snapStaleSkipped;
    private long _snapEmitted;
    private long _transientEmitted;
    private long _transientDropped;
    private long _resyncsTriggered;

    /// <summary>获取当前维护的活跃观察者下行缓冲区总数。</summary>
    public int ActiveObserverBuffers => _observers.Count;

    /// <summary>
    /// 指示自上次成功完成 <see cref="FlushAll"/> 以来是否可能存在待刷出的下行帧（O(1) 脱敏标记，可能偶有假阳性但绝不假阴性）。
    /// </summary>
    /// <remarks>供帧末兜底刷新快速判定“无事可做”，避免每帧重复遍历全部观察者缓冲区。</remarks>
    public bool HasPendingFrames => _hasPendingFrames;

    /// <summary>获取因刷出异常而被中止并降级为收敛重同步（Resync）的观察者缓冲区累计次数。</summary>
    public long PendingAborts => Volatile.Read(ref _pendingAborts);

    /// <summary>
    /// 初始化场景三级同步引擎。
    /// </summary>
    /// <param name="sceneId">所属场景实例 ID，写入重同步信封载荷。</param>
    /// <param name="options">可选的队列背压与拥塞阈值配置。</param>
    /// <param name="resyncProvider">可选的收敛重同步全量帧构造器，在观察者状态队列溢出时调用。</param>
    public SceneSyncEngine(
        long sceneId,
        SceneSyncOptions? options = null,
        IResyncSnapshotProvider? resyncProvider = null)
    {
        _sceneId = sceneId;
        _options = options ?? new SceneSyncOptions();
        _resyncProvider = resyncProvider;
    }

    /// <summary>
    /// 移除并释放指定观察者的下行同步缓冲区（通常在玩家离开场景或断线清理时调用）。
    /// </summary>
    /// <param name="observerRoleId">观察者角色 ID。</param>
    public void RemoveObserver(long observerRoleId)
    {
        _observers.Remove(observerRoleId);
    }

    /// <summary>
    /// 向指定观察者入队一条 Tier-1 状态帧（如进入视野、离开视野、实体生成、死亡或复活）。
    /// </summary>
    /// <param name="observerRoleId">目标观察者角色 ID。</param>
    /// <param name="entityKey">关联的目标实体复合主键。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="payload">已序列化的载荷数据。</param>
    /// <param name="isDestroy">对 Leave/Despawn/Die 等销毁类事件设为 <c>true</c>，用于记录因果墓碑序号以自动剔除同一窗口内更早的陈旧快照。</param>
    public void EnqueueState(
        long observerRoleId,
        AoiEntityKey entityKey,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload,
        bool isDestroy = false)
    {
        var buf = GetOrCreateBuffer(observerRoleId);
        var seq = ++_seqCounter;
        _hasPendingFrames = true;

        if (isDestroy)
        {
            buf.LatestDestroySeq[entityKey] = seq;
        }

        if (buf.NeedsResync)
        {
            return; // 该观察者已标记待执行全量收敛重同步，忽略后续增量状态入队
        }

        var frameBytes = 14 + payload.Length;
        if (buf.StateQueue.Count >= _options.MaxStateFramesPerObserver ||
            buf.StateBufferedBytes + frameBytes > _options.MaxStateBytesPerObserver)
        {
            // 发生队列预算溢出：禁止静默丢包，清空陈旧队列并切换为幂等收敛式 SceneResyncBegin/End 恢复流程
            buf.StateQueue.Clear();
            buf.StateBufferedBytes = 0;
            buf.Snapshots.Clear();
            buf.Transients.Clear();
            buf.NeedsResync = true;
            buf.ResyncSeq = seq;
            _resyncsTriggered++;
            return;
        }

        buf.StateQueue.Enqueue(new StateEntry(entityKey, isDestroy, seq, new SyncFrame(protoId, messageId, payload)));
        buf.StateBufferedBytes += frameBytes;
    }

    /// <summary>
    /// 向指定观察者入队一条 Tier-2 状态快照帧（如 Move/Stop/Hp/Mp/属性同步），按 <c>(Kind, EntityId, Domain)</c> 自动合并覆盖同窗口旧值。
    /// </summary>
    /// <param name="observerRoleId">目标观察者角色 ID。</param>
    /// <param name="entityKey">目标实体复合主键。</param>
    /// <param name="domain">合并语义域。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="payload">已序列化的载荷数据。</param>
    public void EnqueueSnapshot(
        long observerRoleId,
        AoiEntityKey entityKey,
        SyncDomain domain,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload)
    {
        var buf = GetOrCreateBuffer(observerRoleId);
        if (buf.NeedsResync)
        {
            return;
        }

        _hasPendingFrames = true;
        var seq = ++_seqCounter;
        var key = new SnapshotMergeKey(entityKey.Kind, entityKey.Id, domain);
        _snapEnqueued++;

        if (buf.Snapshots.ContainsKey(key))
        {
            _snapMerged++;
        }

        buf.Snapshots[key] = new SnapshotEntry(seq, new SyncFrame(protoId, messageId, payload));
    }

    /// <summary>
    /// 向指定观察者入队一条 Tier-3 瞬态表现效果帧（如伤害飘字、受击特效、施法动画）。
    /// </summary>
    /// <param name="observerRoleId">目标观察者角色 ID。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="payload">已序列化的载荷数据。</param>
    /// <remarks>
    /// 瞬态帧采用追加队列以完整保留多段连击数字；当超出单观察者单窗口上限或正等待 Resync 时优先丢弃。
    /// </remarks>
    public void EnqueueTransient(
        long observerRoleId,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> payload)
    {
        var buf = GetOrCreateBuffer(observerRoleId);
        if (buf.NeedsResync)
        {
            _transientDropped++;
            return;
        }

        if (buf.Transients.Count >= _options.MaxTransientFramesPerObserver)
        {
            _transientDropped++;
            return;
        }

        _hasPendingFrames = true;
        buf.Transients.Enqueue(new SyncFrame(protoId, messageId, payload));
    }

    /// <summary>
    /// 将同一份已序列化的 Tier-1 状态帧零拷贝广播入队给指定的一组观察者。
    /// </summary>
    /// <param name="observerRoleIds">目标观察者角色 ID 切片。</param>
    /// <param name="entityKey">关联的目标实体主键。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="sharedPayload">多观察者共享的只读序列化载荷。</param>
    /// <param name="isDestroy">是否为实体销毁/离开视野类状态事件。</param>
    public void BroadcastState(
        ReadOnlySpan<long> observerRoleIds,
        AoiEntityKey entityKey,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> sharedPayload,
        bool isDestroy = false)
    {
        for (var i = 0; i < observerRoleIds.Length; i++)
        {
            EnqueueState(observerRoleIds[i], entityKey, protoId, messageId, sharedPayload, isDestroy);
        }
    }

    /// <summary>
    /// 将同一份已序列化的 Tier-2 快照帧零拷贝广播入队给指定的一组观察者，并各自按语义域独立合并。
    /// </summary>
    /// <param name="observerRoleIds">目标观察者角色 ID 切片。</param>
    /// <param name="entityKey">目标实体主键。</param>
    /// <param name="domain">合并语义域。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="sharedPayload">多观察者共享的只读序列化载荷。</param>
    public void BroadcastSnapshot(
        ReadOnlySpan<long> observerRoleIds,
        AoiEntityKey entityKey,
        SyncDomain domain,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> sharedPayload)
    {
        for (var i = 0; i < observerRoleIds.Length; i++)
        {
            EnqueueSnapshot(observerRoleIds[i], entityKey, domain, protoId, messageId, sharedPayload);
        }
    }

    /// <summary>
    /// 将同一份已序列化的 Tier-3 瞬态表现帧零拷贝广播入队给指定的一组观察者。
    /// </summary>
    /// <param name="observerRoleIds">目标观察者角色 ID 切片。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息关联 ID。</param>
    /// <param name="sharedPayload">多观察者共享的只读序列化载荷。</param>
    public void BroadcastTransient(
        ReadOnlySpan<long> observerRoleIds,
        ushort protoId,
        uint messageId,
        ReadOnlyMemory<byte> sharedPayload)
    {
        for (var i = 0; i < observerRoleIds.Length; i++)
        {
            EnqueueTransient(observerRoleIds[i], protoId, messageId, sharedPayload);
        }
    }

    /// <summary>
    /// 按严格因果顺序刷出所有待发送观察者的缓冲帧至目标传输层。
    /// </summary>
    /// <param name="target">接收下行同步帧的输出目标实现。</param>
    /// <remarks>
    /// 每个观察者的刷出顺序严格保证为：
    /// <list type="number">
    /// <item><description>若发生溢出则执行收敛式 <c>SceneResyncBegin -&gt; Upsert -&gt; SceneResyncEnd</c> 并重置缓冲区；否则依次排空 Tier-1 State 队列；</description></item>
    /// <item><description>排空 Tier-2 合并快照表，自动跳过任意满足 <c>entry.Seq &lt; LatestDestroySeq[entity]</c> 的陈旧快照；</description></item>
    /// <item><description>最后排空 Tier-3 瞬态效果队列。</description></item>
    /// </list>
    /// </remarks>
    public void FlushAll(ISyncFlushTarget target)
    {
        foreach (var kv in _observers)
        {
            var observerId = kv.Key;
            var buf = kv.Value;
            if (!buf.HasPending)
            {
                continue;
            }

            if (buf.NeedsResync)
            {
                FlushResync(observerId, buf, target);
                buf.ClearAll();
                continue;
            }

            // 1. 排空 Tier-1 关键状态帧队列
            while (buf.StateQueue.Count > 0)
            {
                var st = buf.StateQueue.Dequeue();
                target.EmitFrame(observerId, SyncTier.State, in st.Frame);
                _stateEmitted++;
            }
            buf.StateBufferedBytes = 0;

            // 2. 排空 Tier-2 合并快照，并基于 LatestDestroySeq 执行 O(1) 因果序过滤
            if (buf.Snapshots.Count > 0)
            {
                foreach (var snapKv in buf.Snapshots)
                {
                    var entityKey = new AoiEntityKey(snapKv.Key.Kind, snapKv.Key.EntityId);
                    var entry = snapKv.Value;

                    if (buf.LatestDestroySeq.TryGetValue(entityKey, out var destroySeq) && entry.Seq < destroySeq)
                    {
                        // 该快照产生于实体离开视野或死亡之前，属于陈旧幽灵帧，直接跳过
                        _snapStaleSkipped++;
                        continue;
                    }

                    target.EmitFrame(observerId, SyncTier.Snapshot, in entry.Frame);
                    _snapEmitted++;
                }

                buf.Snapshots.Clear();
            }

            // 本窗口全部快照已完成因果过滤，清理本轮销毁墓碑记录
            if (buf.LatestDestroySeq.Count > 0)
            {
                buf.LatestDestroySeq.Clear();
            }

            // 3. 排空 Tier-3 瞬态表现效果队列
            while (buf.Transients.Count > 0)
            {
                var tr = buf.Transients.Dequeue();
                target.EmitFrame(observerId, SyncTier.Transient, in tr);
                _transientEmitted++;
            }
        }

        // 仅在全部观察者均成功排空后才清除待刷标记；中途抛异常时保持为 true，交由调用方调用 AbortPendingAndScheduleResync 自愈
        _hasPendingFrames = false;
    }

    /// <summary>
    /// 中止全部观察者尚未刷出的增量下行帧，并将这些观察者降级为幂等收敛式全量重同步（Resync）。
    /// </summary>
    /// <returns>本次被中止并标记为待重同步的观察者数量。</returns>
    /// <remarks>
    /// 当本帧 <see cref="FlushAll"/> 或下行派发中途抛出异常时调用：已入队帧引用的 <c>TickPayloadArena</c> 切片即将在帧末被重置覆写，
    /// 必须丢弃而不能跨帧保留；为了不静默丢失 Tier-1 状态，受影响观察者将在下一次刷出时从当前世界状态重建全量 Upsert。
    /// </remarks>
    public int AbortPendingAndScheduleResync()
    {
        var affected = 0;
        foreach (var kv in _observers)
        {
            var buf = kv.Value;
            // 已处于待 Resync 状态的缓冲区在溢出时已清空且之后不再接收增量帧，不持有任何 Arena 切片，无需重复处理
            if (buf.NeedsResync || !buf.HasPending)
            {
                continue;
            }

            buf.StateQueue.Clear();
            buf.StateBufferedBytes = 0;
            buf.Snapshots.Clear();
            buf.LatestDestroySeq.Clear();
            buf.Transients.Clear();
            buf.NeedsResync = true;
            buf.ResyncSeq = ++_seqCounter;
            _resyncsTriggered++;
            affected++;
        }

        if (affected > 0)
        {
            _hasPendingFrames = true;
            Interlocked.Add(ref _pendingAborts, affected);
        }

        return affected;
    }

    private void FlushResync(long observerId, ObserverBuffer buf, ISyncFlushTarget target)
    {
        _resyncScratch.Clear();
        _resyncProvider?.BuildResyncFrames(observerId, _resyncScratch);

        // 重同步起始信封大端载荷：[sceneId:8B][resyncSeq:8B][entityCount:4B]
        var beginPayload = new byte[20];
        BinaryPrimitives.WriteInt64BigEndian(beginPayload.AsSpan(0, 8), _sceneId);
        BinaryPrimitives.WriteInt64BigEndian(beginPayload.AsSpan(8, 8), buf.ResyncSeq);
        BinaryPrimitives.WriteInt32BigEndian(beginPayload.AsSpan(16, 4), _resyncScratch.Count);
        var beginFrame = new SyncFrame(SyncProtocolIds.SceneResyncBeginNotify, 0, beginPayload);
        target.EmitFrame(observerId, SyncTier.State, in beginFrame);
        _stateEmitted++;

        // 下发当前视野内所有实体的全量覆盖（Upsert）帧
        for (var i = 0; i < _resyncScratch.Count; i++)
        {
            var f = _resyncScratch[i];
            target.EmitFrame(observerId, SyncTier.State, in f);
            _stateEmitted++;
        }

        // 重同步结束信封大端载荷：[sceneId:8B][resyncSeq:8B]
        var endPayload = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(endPayload.AsSpan(0, 8), _sceneId);
        BinaryPrimitives.WriteInt64BigEndian(endPayload.AsSpan(8, 8), buf.ResyncSeq);
        var endFrame = new SyncFrame(SyncProtocolIds.SceneResyncEndNotify, 0, endPayload);
        target.EmitFrame(observerId, SyncTier.State, in endFrame);
        _stateEmitted++;
    }

    /// <summary>
    /// 获取当前同步引擎的累计统计指标快照。
    /// </summary>
    /// <returns>包含各分级下发量、快照合并量、因果过滤量及重同步次数的指标结构体。</returns>
    public SyncEngineMetrics GetMetrics() => new(
        _stateEmitted,
        _snapEnqueued,
        _snapMerged,
        _snapStaleSkipped,
        _snapEmitted,
        _transientEmitted,
        _transientDropped,
        _resyncsTriggered);

    private ObserverBuffer GetOrCreateBuffer(long observerRoleId)
    {
        if (!_observers.TryGetValue(observerRoleId, out var buf))
        {
            buf = new ObserverBuffer();
            _observers[observerRoleId] = buf;
        }

        return buf;
    }
}
