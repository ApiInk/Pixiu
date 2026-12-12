using System.Buffers.Binary;
using System.Net;
using System.Text;
using Pixiu.Cluster;
using Pixiu.InternalRpc;
using Pixiu.Observability;
using Pixiu.Persistence;
using Pixiu.Protocol;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 战斗服 WAL 结算发件箱记录的轻量级值类型传输结构，用于 NativeAOT 节点向 Orleans 外围集群批量投递结算事件。
/// </summary>
/// <param name="EventId">全局单调递增的结算事件唯一 ID，用于外围集群精确一次（Exact-Once）幂等去重。</param>
/// <param name="Kind">结算事件业务类型枚举值（由游戏层自定义，如击杀、掉落、消耗等）。</param>
/// <param name="SceneId">产生该事件的战斗场景实例 ID。</param>
/// <param name="TimestampMs">事件发生时的 UTC 毫秒时间戳。</param>
/// <param name="ActorKind">行为发起者实体类型标识。</param>
/// <param name="ActorId">行为发起者实体或角色 ID。</param>
/// <param name="TargetKind">行为目标实体类型标识。</param>
/// <param name="TargetId">行为目标实体或角色 ID。</param>
/// <param name="Param1">扩展数值参数 1（例如道具 ID、经验值或伤害量）。</param>
/// <param name="Param2">扩展数值参数 2（例如数量、品质或附加标志）。</param>
public readonly record struct OuterWalRecord(
    long EventId,
    byte Kind,
    long SceneId,
    long TimestampMs,
    byte ActorKind,
    long ActorId,
    byte TargetKind,
    long TargetId,
    long Param1,
    long Param2);

/// <summary>
/// 100% 兼容 NativeAOT 的网关/边缘侧外围集群桥接器（完全不依赖 <c>Orleans.Client</c> NuGet 包）。
/// </summary>
/// <remarks>
/// 底层基于具备心跳保活与指数退避自动重连能力的 <c>Pixiu.InternalRpc</c> 长连接，承担三大职责：
/// <list type="number">
/// <item>将网关收到的外围业务数据包（10000..12999 / 16000+）按角色哈希路由转发至 Orleans 10 的 <c>ISessionAnchorGrain</c>。</item>
/// <item>接收 Orleans Grain 回推的 <c>PushSinglePlayer</c> 与 <c>PushMultiPlayerBatch</c> 帧，并强制以 <see cref="OutboundPriority.Critical"/> 优先级写入下行调度器。</item>
/// <item>以零反射紧凑二进制协议暴露控制面 RPC（会话绑定、节点心跳上报、最优战斗节点选择、场景路由与 WAL 结算批量消费）。</item>
/// </list>
/// </remarks>
public sealed class OuterPlaneBridge : IOuterPlaneForwarder, IAsyncDisposable
{
    /// <summary>向外围 Orleans Silo 发起业务自定义控制面 RPC 的最小编号（<c>1..999</c> 保留给框架内置 <c>OuterRpcIds</c>）。</summary>
    public const ushort CustomRpcMinId = 1000;

    private sealed record SiloClientEntry(string NodeId, IPEndPoint EndPoint, InternalRpcClient Client);

    private readonly string _localNodeId;
    private readonly SemaphoreSlim _topologyLock = new(1, 1);
    private volatile SiloClientEntry[] _siloSnapshot = [];
    private ShardedOutboundDispatcher? _outbound;
    private CancellationTokenSource? _discoveryCts;
    private Task? _discoveryTask;
    private int _disposed;

    private long _forwardedCount;
    private long _pushesReceived;

    /// <summary>已转发到外围 Orleans 集群的玩家业务数据包累计数量。</summary>
    public long ForwardedCount => Volatile.Read(ref _forwardedCount);

    /// <summary>从外围 Orleans 集群接收到的下行推送帧累计数量。</summary>
    public long PushesReceived => Volatile.Read(ref _pushesReceived);

    /// <summary>当前已纳管的外围 Silo 连接数量（基于不可变快照数组）。</summary>
    public int ConnectedSiloCount => _siloSnapshot.Length;

    /// <summary>当前活跃全连接 Mesh 中的全部外围 Silo 内部 RPC 端点快照。</summary>
    public IReadOnlyList<IPEndPoint> ConnectedSiloEndPoints
    {
        get
        {
            var snap = _siloSnapshot;
            if (snap.Length == 0) return [];
            var eps = new IPEndPoint[snap.Length];
            for (var i = 0; i < snap.Length; i++)
            {
                eps[i] = snap[i].EndPoint;
            }
            return eps;
        }
    }

    /// <summary>
    /// 初始化外围业务面桥接器实例。
    /// </summary>
    /// <param name="localNodeId">本节点（网关或战斗服）唯一标识，握手时将上报给外围 Silo 入口服务。</param>
    public OuterPlaneBridge(string localNodeId)
    {
        _localNodeId = localNodeId;
    }

    /// <summary>
    /// 绑定网关分片下行调度器，以便将外围集群主动推送或应答的数据帧派发回客户端。
    /// </summary>
    /// <param name="outbound">网关下行调度器实例。</param>
    public void AttachOutbound(ShardedOutboundDispatcher outbound) => _outbound = outbound;

    /// <summary>
    /// 异步连接到一个 Orleans 外围 Silo 的内部 RPC 入口，并开启自动断线重连（以不可变快照数组原子发布）。
    /// </summary>
    /// <param name="endpoint">目标外围 Silo 的 <c>OuterIngressServer</c> 监听端点。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示首次连接建立完成的异步任务。</returns>
    public Task ConnectOuterSiloAsync(IPEndPoint endpoint, CancellationToken ct = default) =>
        ConnectOuterSiloAsync(endpoint, siloNodeId: string.Empty, ct);

    /// <summary>
    /// 异步连接到一个指定节点 ID 的 Orleans 外围 Silo 入口，并原子更新不可变 Mesh 快照。
    /// </summary>
    /// <param name="endpoint">目标外围 Silo 的 <c>OuterIngressServer</c> 监听端点。</param>
    /// <param name="siloNodeId">可选的目标 Silo 节点标识。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task ConnectOuterSiloAsync(IPEndPoint endpoint, string? siloNodeId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _topologyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            var current = _siloSnapshot;
            for (var i = 0; i < current.Length; i++)
            {
                if (current[i].EndPoint.Equals(endpoint))
                {
                    if (!string.IsNullOrEmpty(siloNodeId) &&
                        !string.Equals(current[i].NodeId, siloNodeId, StringComparison.Ordinal))
                    {
                        var updated = new SiloClientEntry[current.Length];
                        Array.Copy(current, updated, current.Length);
                        updated[i] = current[i] with { NodeId = siloNodeId };
                        _siloSnapshot = updated;
                    }
                    return;
                }
            }

            var client = new InternalRpcClient(_localNodeId, endpoint, OnOuterFrameAsync, autoReconnect: true);
            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            current = _siloSnapshot;
            var next = new SiloClientEntry[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[^1] = new SiloClientEntry(siloNodeId ?? string.Empty, endpoint, client);
            _siloSnapshot = next;
        }
        finally
        {
            _topologyLock.Release();
        }
    }

    /// <summary>
    /// 从全连接 Mesh 快照中原子摘除并异步关闭指定端点的外围 Silo 连接。
    /// </summary>
    public async ValueTask<bool> DisconnectOuterSiloAsync(IPEndPoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        InternalRpcClient? removed = null;
        await _topologyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = _siloSnapshot;
            var idx = -1;
            for (var i = 0; i < current.Length; i++)
            {
                if (current[i].EndPoint.Equals(endpoint))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0) return false;

            removed = current[idx].Client;
            var next = new SiloClientEntry[current.Length - 1];
            if (idx > 0) Array.Copy(current, 0, next, 0, idx);
            if (idx < current.Length - 1) Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
            _siloSnapshot = next;
        }
        finally
        {
            _topologyLock.Release();
        }

        if (removed is not null)
        {
            await removed.DisposeAsync().ConfigureAwait(false);
        }

        return true;
    }

    private InternalRpcConnection? PickConnection(long routingKey)
    {
        var snapshot = _siloSnapshot;
        var count = snapshot.Length;
        if (count == 0) return null;

        var start = (int)((ulong)routingKey % (ulong)count);
        for (var i = 0; i < count; i++)
        {
            var conn = snapshot[(start + i) % count].Client.Connection;
            if (conn is { IsClosed: false }) return conn;
        }

        return null;
    }

    /// <summary>
    /// 将客户端外围业务协议包按 <see cref="GatewaySession.RoleId"/> 一致性取模路由到可用外围 Silo。
    /// </summary>
    /// <param name="session">已鉴权的客户端网关会话。</param>
    /// <param name="packet">解码后的池化协议数据包。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示转发发送完成的异步任务。</returns>
    public ValueTask ForwardToOuterAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
    {
        var conn = PickConnection(session.RoleId);
        if (conn is null) return ValueTask.CompletedTask;

        Interlocked.Increment(ref _forwardedCount);
        return conn.SendFrameAsync(
            InternalFrameKind.ForwardPlayerPacket,
            packet.ProtoId,
            packet.MessageId,
            session.RoleId,
            session.CurrentSceneId,
            packet.PayloadSpan,
            flags: 0,
            ct,
            traceId: PixiuTraceContext.CurrentTraceId);
    }

    /// <summary>
    /// 复用既有 <c>InternalRpc</c> 长连接向外围 Orleans Silo 发起业务自定义控制面 RPC（需在 <c>OuterIngressServer</c> 注册对应 <c>rpcId &gt;= 1000</c> 处理器）。
    /// </summary>
    /// <param name="rpcId">自定义控制面 RPC 编号（必须 <c>&gt;= 1000</c>）。</param>
    /// <param name="roleId">关联角色 ID（非 0 时同时作为 Silo Mesh 路由键）。</param>
    /// <param name="sceneId">关联场景实例 ID（当 <paramref name="roleId"/> 为 0 时作为路由键）。</param>
    /// <param name="payload">自定义二进制请求载荷。</param>
    /// <param name="timeoutMs">RPC 等待超时（毫秒，默认 5000ms）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>包含成功标志与二进制应答载荷的 <see cref="CustomInternalRpcResult"/>；无可用 Silo 连接时返回失败。</returns>
    public async ValueTask<CustomInternalRpcResult> CallCustomRpcAsync(
        ushort rpcId,
        long roleId,
        long sceneId,
        ReadOnlyMemory<byte> payload,
        int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        if (rpcId < CustomRpcMinId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rpcId),
                rpcId,
                $"Custom outer control RPC ID must be >= {CustomRpcMinId} (1..{CustomRpcMinId - 1} are reserved for framework OuterRpcIds).");
        }

        var conn = PickConnection(roleId != 0 ? roleId : sceneId);
        if (conn is null)
        {
            return CustomInternalRpcResult.Fail();
        }

        using var res = await conn.CallRpcAsync(rpcId, roleId, sceneId, payload, timeoutMs, ct)
            .ConfigureAwait(false);
        return new CustomInternalRpcResult(res.Flags == 1, res.CopyPayload());
    }

    /// <summary>
    /// 向外围集群的 <c>ISessionAnchorGrain</c> 绑定角色在线锚点，并获取最新路由版本号及旧网关节点（用于异地顶号踢线）。
    /// </summary>
    /// <param name="roleId">角色唯一标识。</param>
    /// <param name="battleNodeId">当前所在战斗节点标识。</param>
    /// <param name="sceneId">当前所在场景实例 ID。</param>
    /// <param name="sceneKey">当前所在场景逻辑键。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>三元组：是否受理、递增后的路由版本号，以及此前在线的旧网关节点 ID（无则为空字符串）。</returns>
    public async ValueTask<(bool Accepted, int RouteVersion, string PreviousGateway)> BindSessionAsync(
        long roleId,
        string battleNodeId,
        long sceneId,
        string sceneKey,
        CancellationToken ct = default)
    {
        var conn = PickConnection(roleId) ?? throw new InvalidOperationException("No connected Outer Silo.");
        var bBytes = Encoding.UTF8.GetBytes(battleNodeId);
        var sBytes = Encoding.UTF8.GetBytes(sceneKey);
        var req = new byte[2 + bBytes.Length + 2 + sBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), (ushort)bBytes.Length);
        bBytes.CopyTo(req.AsSpan(2));
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2 + bBytes.Length, 2), (ushort)sBytes.Length);
        sBytes.CopyTo(req.AsSpan(4 + bBytes.Length));

        using var res = await conn.CallRpcAsync(101 /* 绑定会话锚点 */, roleId, sceneId, req, 5000, ct).ConfigureAwait(false);
        if (res.Flags != 1 || res.PayloadLength < 7) return (false, 0, string.Empty);

        var span = res.PayloadSpan;
        var ok = span[0] == 1;
        var ver = BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4));
        var prevLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(5, 2));
        var prevGw = prevLen > 0 && 7 + prevLen <= span.Length ? Encoding.UTF8.GetString(span.Slice(7, prevLen)) : string.Empty;
        return (ok, ver, prevGw);
    }

    /// <summary>
    /// 通知外围集群的 <c>ISessionAnchorGrain</c> 解绑指定角色的在线状态并刷新本 Silo 零激活在线追踪器（对应 <c>OuterRpcIds.UnbindSession = 102</c>）。
    /// </summary>
    /// <param name="roleId">已下线或宽限期过期离开的角色唯一标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若外围集群成功受理并返回成功标志则为 <see langword="true"/>。</returns>
    public async ValueTask<bool> UnbindSessionAsync(long roleId, CancellationToken ct = default)
    {
        var conn = PickConnection(roleId) ?? throw new InvalidOperationException("No connected Outer Silo.");
        using var res = await conn.CallRpcAsync(102 /* 解绑会话锚点 */, roleId, 0, ReadOnlyMemory<byte>.Empty, 5000, ct)
            .ConfigureAwait(false);
        return res.Flags == 1;
    }

    /// <summary>
    /// 向外围集群目录 Grain（<c>IClusterDirectoryGrain</c>）上报本节点的负载与健康心跳。
    /// </summary>
    /// <param name="nodeId">上报节点唯一标识。</param>
    /// <param name="role">节点角色类型字节编码（如网关、战斗服等）。</param>
    /// <param name="host">节点对外或内部可达主机地址。</param>
    /// <param name="port">节点监听端口。</param>
    /// <param name="status">节点当前健康状态字节编码。</param>
    /// <param name="cpuPercent">节点 CPU 使用率百分比。</param>
    /// <param name="avgTickMs">战斗节点平均帧耗时（毫秒）。</param>
    /// <param name="activeEntities">当前活跃实体或在线连接数。</param>
    /// <param name="activeScenes">当前承载的场景实例数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示心跳上报 RPC 完成的异步任务。</returns>
    public async ValueTask ReportNodeHeartbeatAsync(
        string nodeId,
        byte role,
        string host,
        int port,
        byte status,
        double cpuPercent,
        double avgTickMs,
        int activeEntities,
        int activeScenes,
        CancellationToken ct = default)
    {
        var conn = PickConnection(0) ?? throw new InvalidOperationException("No connected Outer Silo.");
        var idB = Encoding.UTF8.GetBytes(nodeId);
        var hostB = Encoding.UTF8.GetBytes(host);
        var req = new byte[2 + idB.Length + 2 + hostB.Length + 38];
        var off = 0;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(off, 2), (ushort)idB.Length); off += 2;
        idB.CopyTo(req.AsSpan(off)); off += idB.Length;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(off, 2), (ushort)hostB.Length); off += 2;
        hostB.CopyTo(req.AsSpan(off)); off += hostB.Length;
        req[off++] = role;
        req[off++] = status;
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(off, 4), port); off += 4;
        BinaryPrimitives.WriteDoubleBigEndian(req.AsSpan(off, 8), cpuPercent); off += 8;
        BinaryPrimitives.WriteDoubleBigEndian(req.AsSpan(off, 8), avgTickMs); off += 8;
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(off, 4), activeEntities); off += 4;
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(off, 4), activeScenes); off += 4;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        using var _ = await conn.CallRpcAsync(103 /* 节点心跳上报 */, 0, 0, req, 5000, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 向外围集群目录查询当前负载最低的可用战斗节点信息。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>最优战斗节点的标识、主机与端口三元组；若无可用战斗节点或未连接 Silo 则返回 <see langword="null"/>。</returns>
    public async ValueTask<(string NodeId, string Host, int Port)?> SelectBestBattleNodeAsync(CancellationToken ct = default)
    {
        var conn = PickConnection(0);
        if (conn is null) return null;

        using var res = await conn.CallRpcAsync(104 /* 选择最优战斗节点 */, 0, 0, new byte[] { 2 /* 战斗节点角色 */ }, 5000, ct)
            .ConfigureAwait(false);
        if (res.Flags != 1 || res.PayloadLength < 10) return null;

        var s = res.PayloadSpan;
        var off = 0;
        var idLen = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(off, 2)); off += 2;
        var nodeId = Encoding.UTF8.GetString(s.Slice(off, idLen)); off += idLen;
        var hostLen = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(off, 2)); off += 2;
        var host = Encoding.UTF8.GetString(s.Slice(off, hostLen)); off += hostLen;
        off += 2; // 跳过角色与状态字段（共 2 字节）
        var port = BinaryPrimitives.ReadInt32BigEndian(s.Slice(off, 4));
        return (nodeId, host, port);
    }

    /// <summary>
    /// 将战斗服本地 WAL 发件箱中的结算事件批量提交至 Orleans 外围集群的 <c>ISettlementConsumerGrain</c> 进行精确一次幂等消费。
    /// </summary>
    /// <param name="sceneId">来源场景实例 ID，同时作为外围结算消费者 Grain 的分片路由键。</param>
    /// <param name="records">待提交的结算事件批次（每条按紧凑 59 字节大端序编码）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已成功提交（包含已幂等去重确认）的事件 ID 数组，调用方可据此推进本地 WAL 提交位点。</returns>
    public ValueTask<long[]> ConsumeWalSettlementBatchAsync(
        long sceneId,
        IReadOnlyList<OuterWalRecord> records,
        CancellationToken ct = default)
    {
        if (records.Count == 0)
        {
            return ValueTask.FromResult(Array.Empty<long>());
        }

        var req = new byte[4 + records.Count * 59];
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(0, 4), records.Count);
        var off = 4;
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            EncodeWalWireRecord(
                req,
                ref off,
                r.EventId, r.Kind, r.SceneId, r.TimestampMs,
                r.ActorKind, r.ActorId, r.TargetKind, r.TargetId, r.Param1, r.Param2);
        }

        return SendSettlementBatchRpcAsync(sceneId, req, ct);
    }

    /// <summary>
    /// 直接将 <see cref="WalOutboxRecord"/> 批次提交至 Orleans 外围集群的 <c>ISettlementConsumerGrain</c>，便于与 <see cref="WalOutboxRelay"/> 一行代码直连对接。
    /// </summary>
    public ValueTask<long[]> ConsumeWalSettlementBatchAsync(
        long sceneId,
        IReadOnlyList<WalOutboxRecord> records,
        CancellationToken ct = default)
    {
        if (records.Count == 0)
        {
            return ValueTask.FromResult(Array.Empty<long>());
        }

        var req = new byte[4 + records.Count * 59];
        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(0, 4), records.Count);
        var off = 4;
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            EncodeWalWireRecord(
                req,
                ref off,
                r.EventId, r.Kind, r.SceneId, r.TimestampMs,
                r.ActorKind, r.ActorId, r.TargetKind, r.TargetId, r.Param1, r.Param2);
        }

        return SendSettlementBatchRpcAsync(sceneId, req, ct);
    }

    private static void EncodeWalWireRecord(
        byte[] req,
        ref int off,
        long eventId,
        byte kind,
        long sceneId,
        long timestampMs,
        byte actorKind,
        long actorId,
        byte targetKind,
        long targetId,
        long param1,
        long param2)
    {
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), eventId); off += 8;
        req[off++] = kind;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), sceneId); off += 8;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), timestampMs); off += 8;
        req[off++] = actorKind;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), actorId); off += 8;
        req[off++] = targetKind;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), targetId); off += 8;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), param1); off += 8;
        BinaryPrimitives.WriteInt64BigEndian(req.AsSpan(off, 8), param2); off += 8;
    }

    private async ValueTask<long[]> SendSettlementBatchRpcAsync(long sceneId, byte[] req, CancellationToken ct)
    {
        var conn = PickConnection(sceneId) ?? throw new InvalidOperationException("No connected Outer Silo.");
        using var res = await conn.CallRpcAsync(107 /* 批量消费 WAL 结算事件 */, 0, sceneId, req, 10_000, ct)
            .ConfigureAwait(false);
        if (res.Flags != 1 || res.PayloadLength < 4) return [];

        var s = res.PayloadSpan;
        var count = BinaryPrimitives.ReadInt32BigEndian(s.Slice(0, 4));
        var actualCount = Math.Min(Math.Max(0, count), (s.Length - 4) / 8);
        if (actualCount <= 0) return [];

        var committed = new long[actualCount];
        for (var i = 0; i < actualCount; i++)
        {
            committed[i] = BinaryPrimitives.ReadInt64BigEndian(s.Slice(4 + i * 8, 8));
        }

        return committed;
    }

    /// <summary>
    /// 从外围集群目录（<c>IClusterDirectoryGrain</c>）拉取全部在线健康战斗节点列表，供 <see cref="BattlePlaneBridge.StartAutoDiscovery"/> 动态建连与扩缩容。
    /// </summary>
    public async ValueTask<IReadOnlyList<DiscoveredBattleNode>> ListHealthyBattleNodesAsync(
        byte role = 2 /* Battle */,
        CancellationToken ct = default)
    {
        var conn = PickConnection(0);
        if (conn is null) return [];

        using var res = await conn.CallRpcAsync(108 /* ListNodesByRole */, 0, 0, new[] { role }, 5_000, ct)
            .ConfigureAwait(false);
        if (res.Flags != 1 || res.PayloadLength < 2) return [];

        var span = res.PayloadSpan;
        var count = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(0, 2));
        var list = new List<DiscoveredBattleNode>(count);
        var off = 2;

        for (var i = 0; i < count && off + 2 <= span.Length; i++)
        {
            var idLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(off, 2)); off += 2;
            if (off + idLen + 2 > span.Length) break;
            var nodeId = Encoding.UTF8.GetString(span.Slice(off, idLen)); off += idLen;

            var hostLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(off, 2)); off += 2;
            if (off + hostLen + 5 > span.Length) break;
            var host = Encoding.UTF8.GetString(span.Slice(off, hostLen)); off += hostLen;

            var port = BinaryPrimitives.ReadInt32BigEndian(span.Slice(off, 4)); off += 4;
            var status = span[off++];
            list.Add(new DiscoveredBattleNode(nodeId, host, port, status));
        }

        return list;
    }

    /// <summary>
    /// 从外围集群目录（<c>IClusterDirectoryGrain</c>）拉取全部在线健康外围 Silo 入口列表，用于动态构建全连接 Mesh。
    /// </summary>
    public ValueTask<IReadOnlyList<DiscoveredBattleNode>> ListHealthyOuterSilosAsync(
        CancellationToken ct = default) =>
        ListHealthyBattleNodesAsync((byte)ClusterNodeRole.OuterSilo, ct);

    /// <summary>
    /// 按最新发现的健康外围 Silo 列表执行增量全连接 Mesh 对账：自动建连新扩容 Silo，并摘除已下线或排空的 Silo。
    /// </summary>
    /// <param name="healthySilos">最新健康的 Silo 节点列表。</param>
    /// <param name="keepSeedOnEmpty">当发现列表为空时是否保留既有种子连接，防止目录暂未上报时网关自我断链孤立（默认 <see langword="true"/>）。</param>
    /// <param name="ct">取消令牌。</param>
    public async ValueTask<(int Connected, int Removed)> SyncSiloTopologyAsync(
        IEnumerable<DiscoveredBattleNode> healthySilos,
        bool keepSeedOnEmpty = true,
        CancellationToken ct = default)
    {
        var desired = new Dictionary<IPEndPoint, string>();
        foreach (var node in healthySilos)
        {
            if (node.Port <= 0) continue;
            var ip = string.IsNullOrWhiteSpace(node.Host) || node.Host is "0.0.0.0" or "Any" or "*"
                ? IPAddress.Loopback
                : IPAddress.Parse(node.Host);
            desired[new IPEndPoint(ip, node.Port)] = node.NodeId;
        }

        if (desired.Count == 0 && keepSeedOnEmpty)
        {
            return (0, 0);
        }

        var connected = 0;
        var removed = 0;

        var current = _siloSnapshot;
        var existingSet = new HashSet<IPEndPoint>(current.Length);
        for (var i = 0; i < current.Length; i++)
        {
            existingSet.Add(current[i].EndPoint);
        }

        foreach (var kv in desired)
        {
            if (existingSet.Contains(kv.Key)) continue;

            try
            {
                await ConnectOuterSiloAsync(kv.Key, kv.Value, ct).ConfigureAwait(false);
                connected++;
            }
            catch
            {
                // 单个新 Silo 建连失败留待下轮发现周期重试
            }
        }

        current = _siloSnapshot;
        for (var i = 0; i < current.Length; i++)
        {
            var ep = current[i].EndPoint;
            if (!desired.ContainsKey(ep))
            {
                if (await DisconnectOuterSiloAsync(ep).ConfigureAwait(false))
                {
                    removed++;
                }
            }
        }

        return (connected, removed);
    }

    /// <summary>
    /// 启动外围 Silo 自动服务发现与全连接 Mesh 动态扩缩容循环（默认自动向集群目录拉取 <see cref="ClusterNodeRole.OuterSilo"/>）。
    /// </summary>
    /// <param name="pollInterval">轮询间隔（默认 5 秒，最小钳制为 200ms）。</param>
    public void StartAutoDiscovery(TimeSpan? pollInterval = null) =>
        StartAutoDiscovery(ct => ListHealthyOuterSilosAsync(ct), pollInterval ?? TimeSpan.FromSeconds(5));

    /// <summary>
    /// 使用自定义服务发现提供程序启动外围 Silo 动态全连接 Mesh 对账循环。
    /// </summary>
    public void StartAutoDiscovery(
        Func<CancellationToken, ValueTask<IReadOnlyList<DiscoveredBattleNode>>> discoveryProvider,
        TimeSpan pollInterval,
        bool keepSeedOnEmpty = true)
    {
        ArgumentNullException.ThrowIfNull(discoveryProvider);
        if (_discoveryCts is not null) return;

        var interval = pollInterval < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : pollInterval;
        _discoveryCts = new CancellationTokenSource();
        var ct = _discoveryCts.Token;
        _discoveryTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var silos = await discoveryProvider(ct).ConfigureAwait(false);
                    await SyncSiloTopologyAsync(silos, keepSeedOnEmpty, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 发现源临时抖动时保留当前全连接 Mesh 快照，等待下一周期恢复
                }

                try
                {
                    if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    private ValueTask OnOuterFrameAsync(InternalRpcConnection conn, PooledInternalFrame frame)
    {
        try
        {
            var outbound = _outbound;
            if (outbound is null) return ValueTask.CompletedTask;

            switch (frame.Kind)
            {
                case InternalFrameKind.PushSinglePlayer:
                    Interlocked.Increment(ref _pushesReceived);
                    outbound.TryEnqueue(
                        frame.RoleId,
                        frame.ProtoId,
                        frame.MessageId,
                        frame.CopyPayload(),
                        OutboundPriority.Critical);
                    break;

                case InternalFrameKind.PushMultiPlayerBatch:
                    Interlocked.Increment(ref _pushesReceived);
                    InternalFrameCodec.ParseMultiPlayerPushPayload(
                        frame.PayloadSpan,
                        out var roleCount,
                        out var roleIdBytes,
                        out var sharedSpan);
                    var sharedPayload = sharedSpan.IsEmpty ? Array.Empty<byte>() : sharedSpan.ToArray();
                    for (var i = 0; i < roleCount; i++)
                    {
                        var rid = BinaryPrimitives.ReadInt64BigEndian(roleIdBytes.Slice(i * 8, 8));
                        outbound.TryEnqueue(rid, frame.ProtoId, frame.MessageId, sharedPayload, OutboundPriority.Critical);
                    }
                    break;
            }
        }
        finally
        {
            frame.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 异步释放动态发现循环与所有已连接的外围 Silo RPC 客户端连接。
    /// </summary>
    /// <returns>表示释放完成的异步任务。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var discCts = Interlocked.Exchange(ref _discoveryCts, null);
        if (discCts is not null)
        {
            try { discCts.Cancel(); } catch { }
            if (_discoveryTask is not null) { try { await _discoveryTask.ConfigureAwait(false); } catch { } }
            discCts.Dispose();
        }

        SiloClientEntry[] toDispose;
        await _topologyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            toDispose = _siloSnapshot;
            _siloSnapshot = [];
        }
        finally
        {
            _topologyLock.Release();
        }

        for (var i = 0; i < toDispose.Length; i++)
        {
            await toDispose[i].Client.DisposeAsync().ConfigureAwait(false);
        }

        _topologyLock.Dispose();
    }
}
