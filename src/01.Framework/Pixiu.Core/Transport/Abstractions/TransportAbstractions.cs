using System.Buffers;
using System.Net;

namespace Pixiu.Transport;

/// <summary>
/// 表示传输层使用的底层网络协议类型。
/// </summary>
public enum TransportProtocol : byte
{
    /// <summary>
    /// 基于流的可靠连接协议（TCP）。
    /// </summary>
    Tcp = 0,

    /// <summary>
    /// 无连接的数据报协议（UDP），低开销但不保证可靠到达与顺序。
    /// </summary>
    Udp = 1,

    /// <summary>
    /// 构建在 UDP 之上的快速可靠 ARQ 协议（KCP），适用于对实时延迟敏感的游戏场景。
    /// </summary>
    Kcp = 2,

    /// <summary>
    /// 基于 TCP/TLS 的 RFC 6455 WebSocket 协议（支持 ws:// 与 wss://），适用于浏览器 H5、Unity WebGL 及微信/抖音小游戏客户端。
    /// </summary>
    WebSocket = 3,
}

/// <summary>
/// 表示传输连接关闭的原因。
/// </summary>
public enum CloseReason : byte
{
    /// <summary>
    /// 未知原因。
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// 本地主动关闭连接。
    /// </summary>
    LocalClosing = 1,

    /// <summary>
    /// 远端对等方关闭连接或检测到远端断开。
    /// </summary>
    RemoteClosing = 2,

    /// <summary>
    /// 数据包解析过程中检测到非法协议格式或长度越界。
    /// </summary>
    ProtocolError = 3,

    /// <summary>
    /// 连接在规定空闲时间内无任何收发活动而被服务端回收。
    /// </summary>
    IdleTimeout = 4,

    /// <summary>
    /// 发送操作或获取发送锁超过配置的超时时间（常见于慢消费者）。
    /// </summary>
    SendTimeout = 5,

    /// <summary>
    /// 写入缓冲区积压超过背压阈值。
    /// </summary>
    BackpressureExceeded = 6,

    /// <summary>
    /// 传输服务端正在停止或关闭。
    /// </summary>
    ServerShutdown = 7,
}

/// <summary>
/// 管道过滤器契约，用于将底层字节流或数据报零反射地解码为强类型业务数据包。
/// </summary>
/// <typeparam name="TPackage">解码产出的强类型数据包类型。</typeparam>
/// <remarks>
/// 本接口完全兼容 NativeAOT（零反射），每个连接通常持有独立的过滤器实例，由单个接收泵循环顺序调用，无需内部加锁。
/// </remarks>
public interface IPipelineFilter<out TPackage>
{
    /// <summary>
    /// 获取或设置与当前过滤器关联的上下文对象（通常为对应的会话实例）。
    /// </summary>
    object? Context { get; set; }

    /// <summary>
    /// 尝试从只读字节序列读取器中解析出一个完整的数据包。
    /// </summary>
    /// <param name="reader">按引用传递的字节序列读取器；成功解析或跳过字节后应推进其读取位置。</param>
    /// <returns>若数据充足且解析成功则返回解码后的数据包；若当前缓冲区数据不足以构成完整包则返回 <see langword="default"/>。</returns>
    TPackage? Filter(ref SequenceReader<byte> reader);

    /// <summary>
    /// 重置过滤器内部解析状态，以便复用或恢复到初始帧边界。
    /// </summary>
    void Reset();
}

/// <summary>
/// 参考 SuperSocket 2.x 设计的高性能定长包头二进制管道过滤器基类。
/// </summary>
/// <typeparam name="TPackage">解码产出的强类型数据包类型。</typeparam>
/// <remarks>
/// 过滤器采用两阶段零拷贝拆包流程：首先等待并读取固定长度的包头以计算包体长度，并校验最大包长防止恶意大包攻击；
/// 随后等待完整数据包到达并切片交给子类解码。该类非线程安全，仅供单个连接的接收泵线程顺序调用。
/// </remarks>
public abstract class FixedHeaderPipelineFilter<TPackage> : IPipelineFilter<TPackage>
{
    private readonly int _headerSize;
    private readonly int _maxPackageLength;
    private bool _foundHeader;
    private int _totalSize;

    /// <summary>
    /// 初始化 <see cref="FixedHeaderPipelineFilter{TPackage}"/> 类的新实例。
    /// </summary>
    /// <param name="headerSize">固定包头的字节长度，必须大于 0。</param>
    /// <param name="maxPackageLength">允许的单个数据包最大总字节数（包含包头与包体），默认 1 MB，不能小于 <paramref name="headerSize"/>。</param>
    protected FixedHeaderPipelineFilter(int headerSize, int maxPackageLength = 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(headerSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPackageLength, headerSize);
        _headerSize = headerSize;
        _maxPackageLength = maxPackageLength;
    }

    /// <inheritdoc />
    public object? Context { get; set; }

    /// <summary>
    /// 从字节序列中按固定包头协议尝试解析下一个完整数据包。
    /// </summary>
    /// <param name="reader">待读取的字节序列读取器。</param>
    /// <returns>解码完成的数据包实例；当剩余数据不足时返回 <see langword="default"/>。</returns>
    /// <exception cref="ProtocolViolationException">当包头声明的包体长度为负数，或总长度超过最大允许包长时抛出。</exception>
    public TPackage? Filter(ref SequenceReader<byte> reader)
    {
        if (!_foundHeader)
        {
            if (reader.Remaining < _headerSize)
            {
                return default;
            }

            var headerSlice = reader.Sequence.Slice(reader.Position, _headerSize);
            var bodyLength = GetBodyLengthFromHeader(ref headerSlice);

            if (bodyLength < 0)
            {
                throw new ProtocolViolationException($"Invalid negative body length: {bodyLength}.");
            }

            var totalSize = _headerSize + bodyLength;
            if (totalSize > _maxPackageLength)
            {
                throw new ProtocolViolationException(
                    $"Package length {totalSize} exceeds max allowed {_maxPackageLength}.");
            }

            _totalSize = totalSize;
            _foundHeader = true;
        }

        if (reader.Remaining < _totalSize)
        {
            return default;
        }

        var pack = reader.Sequence.Slice(reader.Position, _totalSize);
        reader.Advance(_totalSize);

        _foundHeader = false;
        _totalSize = 0;

        return DecodePackage(ref pack);
    }

    /// <summary>
    /// 由子类实现，从固定长度的包头切片中解析出包体的字节长度（不含包头本身）。
    /// </summary>
    /// <param name="buffer">长度恰好等于包头大小的只读字节序列切片。</param>
    /// <returns>包体字节长度；若返回负值将触发 <see cref="ProtocolViolationException"/>。</returns>
    protected abstract int GetBodyLengthFromHeader(ref ReadOnlySequence<byte> buffer);

    /// <summary>
    /// 由子类实现，将完整的原始数据包切片（包含包头与包体）解码为业务数据包对象。
    /// </summary>
    /// <param name="buffer">完整数据包的只读字节序列切片。</param>
    /// <returns>解码后的业务数据包对象，若该帧无需向上层派发可返回 <see langword="default"/>。</returns>
    protected abstract TPackage? DecodePackage(ref ReadOnlySequence<byte> buffer);

    /// <summary>
    /// 重置包头发现状态和缓存的总长度。
    /// </summary>
    public virtual void Reset()
    {
        _foundHeader = false;
        _totalSize = 0;
    }
}

/// <summary>
/// 表示传输层在拆包或校验帧格式时遇到协议违规的异常。
/// </summary>
/// <remarks>
/// 接收泵捕获该异常后将递增协议错误计数，并以 <see cref="CloseReason.ProtocolError"/> 主动关闭对应连接。
/// </remarks>
public sealed class ProtocolViolationException : Exception
{
    /// <summary>
    /// 使用指定的错误描述消息初始化 <see cref="ProtocolViolationException"/> 实例。
    /// </summary>
    /// <param name="message">描述协议错误原因的消息。</param>
    public ProtocolViolationException(string message) : base(message) { }

    /// <summary>
    /// 使用指定的错误描述消息和内部异常初始化 <see cref="ProtocolViolationException"/> 实例。
    /// </summary>
    /// <param name="message">描述协议错误原因的消息。</param>
    /// <param name="innerException">导致当前异常的原始内部异常。</param>
    public ProtocolViolationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 数据包编码器契约，用于将强类型业务数据包直接序列化写入目标字节缓冲写入器。
/// </summary>
/// <typeparam name="TPackage">待编码的业务数据包类型。</typeparam>
/// <remarks>
/// 基于 <see cref="IBufferWriter{T}"/> 实现，支持配合线程静态或池化缓冲区完成零额外堆分配的编码输出。
/// </remarks>
public interface IPackageEncoder<in TPackage>
{
    /// <summary>
    /// 将指定的数据包编码并写入到缓冲区写入器中。
    /// </summary>
    /// <param name="writer">接收编码字节的缓冲写入器。</param>
    /// <param name="package">要编码的业务数据包。</param>
    /// <returns>实际写入的字节总数。</returns>
    int Encode(IBufferWriter<byte> writer, TPackage package);
}

/// <summary>
/// 统一传输层连接抽象，屏蔽 TCP、UDP 与 KCP 底层差异，提供异步发送与生命周期管理能力。
/// </summary>
/// <remarks>
/// 所有实现类均需保证 <see cref="SendAsync"/> 与 <see cref="CloseAsync"/> 的线程安全性及幂等关闭语义。
/// </remarks>
public interface ITransportConnection : IAsyncDisposable
{
    /// <summary>
    /// 获取当前连接的全局唯一递增标识。
    /// </summary>
    long ConnectionId { get; }

    /// <summary>
    /// 获取当前连接使用的底层传输协议。
    /// </summary>
    TransportProtocol Protocol { get; }

    /// <summary>
    /// 获取对端远端网络终结点（IP 与端口）。
    /// </summary>
    EndPoint? RemoteEndPoint { get; }

    /// <summary>
    /// 获取本地绑定的监听网络终结点。
    /// </summary>
    EndPoint? LocalEndPoint { get; }

    /// <summary>
    /// 获取一个值，指示该连接是否已关闭或正在关闭。
    /// </summary>
    bool IsClosed { get; }

    /// <summary>
    /// 获取最后一次发生收发活动的高精度时间戳（基于 <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>）。
    /// </summary>
    long LastActiveTimestamp { get; }

    /// <summary>
    /// 获取连接的关闭原因；连接未关闭时通常为 <see cref="CloseReason.Unknown"/>。
    /// </summary>
    CloseReason CloseReason { get; }

    /// <summary>
    /// 异步向对端发送原始字节数据。
    /// </summary>
    /// <param name="data">待发送的只读字节内存片段。</param>
    /// <param name="cancellationToken">可选的取消令牌。</param>
    /// <returns>表示异步发送操作完成的 <see cref="ValueTask"/>。</returns>
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>
    /// 以指定原因异步关闭连接；多次调用是幂等且线程安全的。
    /// </summary>
    /// <param name="reason">连接关闭原因，默认为 <see cref="CloseReason.LocalClosing"/>。</param>
    /// <returns>表示异步关闭操作完成的 <see cref="ValueTask"/>。</returns>
    ValueTask CloseAsync(CloseReason reason = CloseReason.LocalClosing);
}
