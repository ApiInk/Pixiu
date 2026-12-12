using System.Buffers;
using System.Buffers.Binary;

namespace Pixiu.InternalRpc;

/// <summary>
/// 集群内部 RPC 帧类型枚举，用于区分转发包、广播推包、关联 RPC 及控制帧。
/// </summary>
public enum InternalFrameKind : byte
{
    /// <summary>
    /// 未知或未初始化帧类型。
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// 网关转发给后端节点的客户端上行数据包。
    /// </summary>
    ForwardPlayerPacket = 1,

    /// <summary>
    /// 后端节点向单个目标玩家下行推送的数据包。
    /// </summary>
    PushSinglePlayer = 2,

    /// <summary>
    /// 后端节点向多个目标玩家共享同一份负载的批量广播推送帧（AOI / 高密度同屏活动流量压缩核心）。
    /// </summary>
    PushMultiPlayerBatch = 3,

    /// <summary>
    /// 跨节点请求-响应模式的 RPC 请求帧，通过 <c>MessageId</c> 关联响应。
    /// </summary>
    RpcRequest = 4,

    /// <summary>
    /// 对应 <see cref="RpcRequest"/> 的 RPC 响应帧。
    /// </summary>
    RpcResponse = 5,

    /// <summary>
    /// 节点建连后的身份握手帧，负载为 UTF-8 编码的源节点 ID。
    /// </summary>
    NodeHandshake = 6,

    /// <summary>
    /// 链路保活与 RTT 探测心跳帧（<c>Flags=0</c> 表示 Ping，<c>Flags=1</c> 表示 Pong）。
    /// </summary>
    Heartbeat = 7,
}

/// <summary>
/// 内部 RPC 二进制帧线协议常量定义。
/// </summary>
public static class InternalFrameConstants
{
    /// <summary>
    /// 固定 28 字节二进制帧头长度（4 字节对齐，单包解析零字符串分配）。
    /// </summary>
    /// <remarks>
    /// 线协议帧头字节布局（大端序 Big-Endian）：
    /// <list type="bullet">
    /// <item><description><c>[0..3]</c>：<c>totalLength</c>（<see cref="int"/> BE，包含 28 字节帧头在内的整帧总长度）</description></item>
    /// <item><description><c>[4]</c>：<c>kind</c>（<see cref="InternalFrameKind"/> 帧类型）</description></item>
    /// <item><description><c>[5]</c>：<c>flags</c>（<see cref="byte"/> 扩展标志位，例如心跳 0=Ping / 1=Pong）</description></item>
    /// <item><description><c>[6..7]</c>：<c>protoId</c>（<see cref="ushort"/> BE 协议号）</description></item>
    /// <item><description><c>[8..11]</c>：<c>messageId</c>（<see cref="uint"/> BE 客户端消息序号或 RPC 关联 ID）</description></item>
    /// <item><description><c>[12..19]</c>：<c>roleId</c>（<see cref="long"/> BE 目标或来源角色 ID）</description></item>
    /// <item><description><c>[20..27]</c>：<c>sceneId</c>（<see cref="long"/> BE 所属场景 ID）</description></item>
    /// </list>
    /// </remarks>
    public const int HeaderSize = 28;

    /// <summary>
    /// 允许接收或发送的单个内部 RPC 帧最大字节长度（默认 4 MB）。
    /// </summary>
    public const int MaxFrameLength = 4 * 1024 * 1024; // 内部单帧最大 4 MB

    /// <summary>
    /// <c>Flags</c> 字段最高位（Bit 7 = 0x80）透明链路追踪标记：置 1 表示帧头后紧跟 8 字节大端 64 位 <c>TraceId</c>，随后才是业务载荷；
    /// 置 0 时与既有 28 字节帧完全比特兼容。
    /// </summary>
    public const byte TraceIdFlag = 0x80;
}

/// <summary>
/// 基于 <see cref="ArrayPool{T}.Shared"/> 池化缓冲区的内部 RPC 帧对象，用于零 GC 压力的节点间通信。
/// </summary>
/// <remarks>
/// 调用方在处理完该帧后必须调用 <see cref="Dispose"/> 归还底层租借数组，避免内存池泄漏。
/// </remarks>
public sealed class PooledInternalFrame : IDisposable
{
    private byte[]? _rented;
    private int _payloadLength;

    /// <summary>
    /// 获取帧类型。
    /// </summary>
    public InternalFrameKind Kind { get; }

    /// <summary>
    /// 获取帧扩展标志位。
    /// </summary>
    public byte Flags { get; }

    /// <summary>
    /// 获取业务协议号。
    /// </summary>
    public ushort ProtoId { get; }

    /// <summary>
    /// 获取消息序号或 RPC 关联 ID。
    /// </summary>
    public uint MessageId { get; }

    /// <summary>
    /// 获取关联的角色 ID（批量广播或系统帧中为 0）。
    /// </summary>
    public long RoleId { get; }

    /// <summary>
    /// 获取关联的场景 ID。
    /// </summary>
    public long SceneId { get; }

    /// <summary>
    /// 获取跨节点透传的 64 位链路追踪 ID（未携带时为 0）。
    /// </summary>
    public long TraceId { get; }

    /// <summary>
    /// 获取有效负载字节长度（不含 28 字节帧头）。
    /// </summary>
    public int PayloadLength => _payloadLength;

    /// <summary>
    /// 获取有效负载的只读内存视图；若已释放或无负载则返回空切片。
    /// </summary>
    public ReadOnlyMemory<byte> Payload =>
        _rented is null ? ReadOnlyMemory<byte>.Empty : _rented.AsMemory(0, _payloadLength);

    /// <summary>
    /// 获取有效负载的只读 Span 视图；若已释放或无负载则返回空切片。
    /// </summary>
    public ReadOnlySpan<byte> PayloadSpan =>
        _rented is null ? ReadOnlySpan<byte>.Empty : _rented.AsSpan(0, _payloadLength);

    /// <summary>
    /// 构造一个封装池化负载缓冲区的内部 RPC 帧实例。
    /// </summary>
    /// <param name="kind">帧类型。</param>
    /// <param name="flags">扩展标志位。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息 ID 或 RPC 关联 ID。</param>
    /// <param name="roleId">角色 ID。</param>
    /// <param name="sceneId">场景 ID。</param>
    /// <param name="rented">从 <see cref="ArrayPool{T}.Shared"/> 租借的负载缓冲区，空负载时为 <see langword="null"/>。</param>
    /// <param name="payloadLength">有效负载实际字节数。</param>
    /// <param name="traceId">可选的 64 位跨节点分布式追踪 ID（未携带时为 0）。</param>
    public PooledInternalFrame(
        InternalFrameKind kind,
        byte flags,
        ushort protoId,
        uint messageId,
        long roleId,
        long sceneId,
        byte[]? rented,
        int payloadLength,
        long traceId = 0)
    {
        Kind = kind;
        Flags = flags;
        ProtoId = protoId;
        MessageId = messageId;
        RoleId = roleId;
        SceneId = sceneId;
        _rented = rented;
        _payloadLength = payloadLength;
        TraceId = traceId;
    }

    /// <summary>
    /// 将池化负载复制为独立的托管字节数组，供下游异步管线（例如网关下行发送队列）在帧释放后安全持有。
    /// </summary>
    /// <returns>包含有效负载副本的新字节数组；若负载为空则返回空数组。</returns>
    public byte[] CopyPayload()
    {
        if (_payloadLength == 0 || _rented is null)
        {
            return [];
        }

        var arr = new byte[_payloadLength];
        _rented.AsSpan(0, _payloadLength).CopyTo(arr);
        return arr;
    }

    /// <summary>
    /// 线程安全地归还底层租借的字节数组至 <see cref="ArrayPool{T}.Shared"/>（幂等操作，可安全重复调用）。
    /// </summary>
    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _rented, null);
        _payloadLength = 0;
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>
/// 集群内部 RPC 二进制帧的编解码器，提供池化零拷贝编码与基于 <see cref="ReadOnlySequence{T}"/> 的流式粘包/拆包解码。
/// </summary>
public static class InternalFrameCodec
{
    /// <summary>
    /// 将单条内部 RPC 帧编码到从 <see cref="ArrayPool{T}.Shared"/> 租借的缓冲区中。
    /// </summary>
    /// <param name="kind">帧类型。</param>
    /// <param name="flags">扩展标志位。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息 ID 或 RPC 关联 ID。</param>
    /// <param name="roleId">角色 ID。</param>
    /// <param name="sceneId">场景 ID。</param>
    /// <param name="payload">负载字节切片。</param>
    /// <param name="rented">输出租借到的字节数组；调用方在发送完毕后必须归还至 <see cref="ArrayPool{T}.Shared"/>。</param>
    /// <param name="traceId">可选的 64 位跨节点分布式追踪 ID（未携带时为 0）。</param>
    /// <returns>写入的总字节长度（28 字节帧头 + 负载长度）。</returns>
    public static int EncodeSinglePooled(
        InternalFrameKind kind,
        byte flags,
        ushort protoId,
        uint messageId,
        long roleId,
        long sceneId,
        ReadOnlySpan<byte> payload,
        out byte[] rented,
        long traceId = 0)
    {
        var hasTrace = traceId != 0;
        var effectiveFlags = hasTrace ? (byte)(flags | InternalFrameConstants.TraceIdFlag) : (byte)(flags & ~InternalFrameConstants.TraceIdFlag);
        var traceBytes = hasTrace ? 8 : 0;
        var total = InternalFrameConstants.HeaderSize + traceBytes + payload.Length;
        rented = ArrayPool<byte>.Shared.Rent(total);
        WriteHeader(rented.AsSpan(0, InternalFrameConstants.HeaderSize), total, kind, effectiveFlags, protoId, messageId, roleId, sceneId);
        if (hasTrace)
        {
            BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(InternalFrameConstants.HeaderSize, 8), traceId);
        }

        if (!payload.IsEmpty)
        {
            payload.CopyTo(rented.AsSpan(InternalFrameConstants.HeaderSize + traceBytes));
        }

        return total;
    }

    /// <summary>
    /// 将共享同一份负载的多目标广播帧（<see cref="InternalFrameKind.PushMultiPlayerBatch"/>）编码至池化缓冲区。
    /// </summary>
    /// <param name="protoId">广播业务协议号。</param>
    /// <param name="messageId">消息序号。</param>
    /// <param name="sceneId">来源场景 ID。</param>
    /// <param name="targetRoleIds">需要接收该广播的目标角色 ID 列表（单帧上限 65535）。</param>
    /// <param name="sharedPayload">所有目标角色共享的一份已序列化业务负载。</param>
    /// <param name="rented">输出租借到的字节数组；调用方在发送完毕后必须归还至 <see cref="ArrayPool{T}.Shared"/>。</param>
    /// <returns>编码后的整帧字节总长度。</returns>
    /// <remarks>
    /// 线协议格式：<c>[Header 28B][roleCount:2B BE][roleId_0:8B BE ... roleId_N-1:8B BE][sharedPayload]</c>。
    /// 在千人同屏大型活动等高频 AOI 广播场景下，可将战斗服到网关之间的内部带宽开销降低高达数百倍。
    /// </remarks>
    public static int EncodeMultiPlayerPushPooled(
        ushort protoId,
        uint messageId,
        long sceneId,
        ReadOnlySpan<long> targetRoleIds,
        ReadOnlySpan<byte> sharedPayload,
        out byte[] rented)
    {
        if (targetRoleIds.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(targetRoleIds), "Too many recipients in a single batch frame.");
        }

        var roleSectionBytes = 2 + targetRoleIds.Length * 8;
        var total = InternalFrameConstants.HeaderSize + roleSectionBytes + sharedPayload.Length;
        rented = ArrayPool<byte>.Shared.Rent(total);

        WriteHeader(
            rented.AsSpan(0, InternalFrameConstants.HeaderSize),
            total,
            InternalFrameKind.PushMultiPlayerBatch,
            flags: 0,
            protoId,
            messageId,
            roleId: 0,
            sceneId);

        var offset = InternalFrameConstants.HeaderSize;
        BinaryPrimitives.WriteUInt16BigEndian(rented.AsSpan(offset, 2), (ushort)targetRoleIds.Length);
        offset += 2;

        for (var i = 0; i < targetRoleIds.Length; i++)
        {
            BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(offset, 8), targetRoleIds[i]);
            offset += 8;
        }

        if (!sharedPayload.IsEmpty)
        {
            sharedPayload.CopyTo(rented.AsSpan(offset));
        }

        return total;
    }

    /// <summary>
    /// 零拷贝拆解 <see cref="InternalFrameKind.PushMultiPlayerBatch"/> 帧的负载区，分离目标角色 ID 字节段与共享业务负载。
    /// </summary>
    /// <param name="framePayload">批量推送帧的原始负载切片。</param>
    /// <param name="roleCount">输出目标角色数量。</param>
    /// <param name="roleIdBytes">输出连续排列的大端序 8 字节角色 ID 区域切片（长度为 <c>roleCount * 8</c>）。</param>
    /// <param name="sharedPayload">输出所有目标角色共享的业务负载切片。</param>
    public static void ParseMultiPlayerPushPayload(
        ReadOnlySpan<byte> framePayload,
        out int roleCount,
        out ReadOnlySpan<byte> roleIdBytes,
        out ReadOnlySpan<byte> sharedPayload)
    {
        roleCount = BinaryPrimitives.ReadUInt16BigEndian(framePayload[0..2]);
        var roleBytesLen = roleCount * 8;
        roleIdBytes = framePayload.Slice(2, roleBytesLen);
        sharedPayload = framePayload.Slice(2 + roleBytesLen);
    }

    /// <summary>
    /// 按大端序向目标缓冲区写入 28 字节固定长度内部 RPC 帧头。
    /// </summary>
    /// <param name="dest">长度不少于 28 字节的目标切片。</param>
    /// <param name="totalLength">包含帧头在内的整帧总长度。</param>
    /// <param name="kind">帧类型。</param>
    /// <param name="flags">扩展标志位。</param>
    /// <param name="protoId">协议号。</param>
    /// <param name="messageId">消息 ID 或 RPC 关联 ID。</param>
    /// <param name="roleId">角色 ID。</param>
    /// <param name="sceneId">场景 ID。</param>
    public static void WriteHeader(
        Span<byte> dest,
        int totalLength,
        InternalFrameKind kind,
        byte flags,
        ushort protoId,
        uint messageId,
        long roleId,
        long sceneId)
    {
        BinaryPrimitives.WriteInt32BigEndian(dest[0..4], totalLength);
        dest[4] = (byte)kind;
        dest[5] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(dest[6..8], protoId);
        BinaryPrimitives.WriteUInt32BigEndian(dest[8..12], messageId);
        BinaryPrimitives.WriteInt64BigEndian(dest[12..20], roleId);
        BinaryPrimitives.WriteInt64BigEndian(dest[20..28], sceneId);
    }

    /// <summary>
    /// 尝试从多段只读字节序列中解码一条完整的内部 RPC 帧，并在成功后前移缓冲区切片。
    /// </summary>
    /// <param name="buffer">输入/输出字节流缓冲区；解码成功后将自动切去已消费的帧字节。</param>
    /// <param name="frame">解码成功时输出池化的 <see cref="PooledInternalFrame"/>；若数据尚不完整则输出 <see langword="null"/>。</param>
    /// <returns>若成功解出一帧返回 <see langword="true"/>；若发生半包需继续等待网络数据返回 <see langword="false"/>。</returns>
    /// <remarks>
    /// 当帧头声明的长度小于 <see cref="InternalFrameConstants.HeaderSize"/> 或超过 <see cref="InternalFrameConstants.MaxFrameLength"/> 时，将抛出 <see cref="InvalidDataException"/> 以保护连接免受恶意畸形帧攻击。
    /// </remarks>
    public static bool TryDecode(ref ReadOnlySequence<byte> buffer, out PooledInternalFrame? frame)
    {
        frame = null;
        if (buffer.Length < InternalFrameConstants.HeaderSize)
        {
            return false;
        }

        Span<byte> hdr = stackalloc byte[InternalFrameConstants.HeaderSize];
        buffer.Slice(0, InternalFrameConstants.HeaderSize).CopyTo(hdr);

        var totalLen = BinaryPrimitives.ReadInt32BigEndian(hdr[0..4]);
        if (totalLen < InternalFrameConstants.HeaderSize || totalLen > InternalFrameConstants.MaxFrameLength)
        {
            throw new InvalidDataException($"Invalid internal RPC frame length: {totalLen}.");
        }

        if (buffer.Length < totalLen)
        {
            return false;
        }

        var kind = (InternalFrameKind)hdr[4];
        var rawFlags = hdr[5];
        var hasTrace = (rawFlags & InternalFrameConstants.TraceIdFlag) != 0;
        var flags = (byte)(rawFlags & ~InternalFrameConstants.TraceIdFlag);
        var protoId = BinaryPrimitives.ReadUInt16BigEndian(hdr[6..8]);
        var msgId = BinaryPrimitives.ReadUInt32BigEndian(hdr[8..12]);
        var roleId = BinaryPrimitives.ReadInt64BigEndian(hdr[12..20]);
        var sceneId = BinaryPrimitives.ReadInt64BigEndian(hdr[20..28]);

        var bodyOffset = InternalFrameConstants.HeaderSize;
        var bodyLen = totalLen - InternalFrameConstants.HeaderSize;
        long traceId = 0;

        if (hasTrace && bodyLen >= 8)
        {
            Span<byte> traceBuf = stackalloc byte[8];
            buffer.Slice(bodyOffset, 8).CopyTo(traceBuf);
            traceId = BinaryPrimitives.ReadInt64BigEndian(traceBuf);
            bodyOffset += 8;
            bodyLen -= 8;
        }

        byte[]? rented = null;
        if (bodyLen > 0)
        {
            rented = ArrayPool<byte>.Shared.Rent(bodyLen);
            buffer.Slice(bodyOffset, bodyLen).CopyTo(rented.AsSpan(0, bodyLen));
        }

        buffer = buffer.Slice(totalLen);
        frame = new PooledInternalFrame(kind, flags, protoId, msgId, roleId, sceneId, rented, bodyLen, traceId);
        return true;
    }
}

/// <summary>
/// 业务自定义内部控制面 RPC 请求上下文（用于 <c>BattleNodeServer</c> / <c>OuterIngressServer</c> 复用既有 <c>InternalRpc</c> 长连接）。
/// </summary>
/// <param name="PeerNodeId">发起调用的对端节点标识（例如网关 ID 或外围 Silo ID）。</param>
/// <param name="RpcId">自定义控制面 RPC 编号（Battle 节点 <c>&gt;= 101</c>，Outer Silo <c>&gt;= 1000</c>）。</param>
/// <param name="RoleId">关联的角色 ID（无特定角色时为 0）。</param>
/// <param name="SceneId">关联的场景实例 ID（无特定场景时为 0）。</param>
/// <param name="Payload">独立拥有的请求二进制载荷（可安全跨异步边界持有）。</param>
/// <param name="TraceId">透传的 64 位分布式链路追踪 ID（未启用时为 0）。</param>
public readonly record struct CustomInternalRpcRequest(
    string PeerNodeId,
    ushort RpcId,
    long RoleId,
    long SceneId,
    ReadOnlyMemory<byte> Payload,
    long TraceId = 0);

/// <summary>
/// 业务自定义内部控制面 RPC 响应结果（映射为 <c>InternalFrameKind.RpcResponse</c> 的 <c>Flags=1/0</c> 与二进制载荷）。
/// </summary>
/// <param name="Success">处理是否成功（<see langword="true"/> 对应线上 <c>Flags = 1</c>，<see langword="false"/> 对应 <c>Flags = 0</c>）。</param>
/// <param name="Payload">可选的二进制响应载荷。</param>
public readonly record struct CustomInternalRpcResult(bool Success, ReadOnlyMemory<byte> Payload = default)
{
    /// <summary>构造成功响应。</summary>
    public static CustomInternalRpcResult Ok(ReadOnlyMemory<byte> payload = default) => new(true, payload);

    /// <summary>构造失败响应。</summary>
    public static CustomInternalRpcResult Fail(ReadOnlyMemory<byte> payload = default) => new(false, payload);
}

/// <summary>
/// 零反射、NativeAOT 友好的业务自定义内部控制面 RPC 处理委托。
/// </summary>
/// <param name="request">解码后的自定义 RPC 请求上下文。</param>
/// <param name="ct">取消令牌。</param>
/// <returns>异步返回 <see cref="CustomInternalRpcResult"/>。</returns>
public delegate ValueTask<CustomInternalRpcResult> CustomInternalRpcHandler(
    CustomInternalRpcRequest request,
    CancellationToken ct);
