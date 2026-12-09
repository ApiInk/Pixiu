using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Pixiu.Transport.Udp;

/// <summary>
/// 直接从原生 <see cref="SocketAddress"/> 字节布局提取的零堆分配网络端点值类型键。
/// </summary>
/// <remarks>
/// 同时支持 IPv4（<c>sockaddr_in</c>）与 IPv6（<c>sockaddr_in6</c>）地址及端口，
/// 用于在 UDP/KCP 接收热路径的并发字典路由中彻底消除每数据报分配 <see cref="IPEndPoint"/> 与字符串产生的 GC 压力。
/// </remarks>
public readonly struct EndpointKey : IEquatable<EndpointKey>
{
    private readonly long _hi;
    private readonly long _lo;
    private readonly ushort _port;
    private readonly byte _family;

    private EndpointKey(byte family, ushort port, long hi, long lo)
    {
        _family = family;
        _port = port;
        _hi = hi;
        _lo = lo;
    }

    /// <summary>
    /// 直接从复用中的 <see cref="SocketAddress"/> 原始字节缓冲区解析出 <see cref="EndpointKey"/>（零堆分配）。
    /// </summary>
    /// <param name="sa">操作系统填充后的套接字地址缓冲区。</param>
    /// <returns>对应的零分配端点键；若地址族不受支持或长度不足则返回默认值。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EndpointKey FromSocketAddress(SocketAddress sa)
    {
        var span = sa.Buffer.Span;
        var family = sa.Family;
        if (family == AddressFamily.InterNetwork && sa.Size >= 8)
        {
            // sockaddr_in 字节布局：[0..1] 地址族，[2..3] 大端序端口，[4..7] IPv4 地址（4 字节）
            var port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var ip = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
            return new EndpointKey((byte)AddressFamily.InterNetwork, port, 0, ip);
        }

        if (family == AddressFamily.InterNetworkV6 && sa.Size >= 24)
        {
            // sockaddr_in6 字节布局：[0..1] 地址族，[2..3] 大端序端口，[8..23] IPv6 地址（16 字节）
            var port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var hi = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(8, 8));
            var lo = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(16, 8));
            return new EndpointKey((byte)AddressFamily.InterNetworkV6, port, hi, lo);
        }

        return default;
    }

    /// <summary>
    /// 从标准 <see cref="IPEndPoint"/> 构造对应的 <see cref="EndpointKey"/>。
    /// </summary>
    /// <param name="ep">源 IP 网络终结点。</param>
    /// <returns>等价的端点值类型键。</returns>
    public static EndpointKey FromEndPoint(IPEndPoint ep)
    {
        var sa = ep.Serialize();
        return FromSocketAddress(sa);
    }

    /// <summary>
    /// 将当前端点键还原为标准托管 <see cref="IPEndPoint"/> 实例（仅建议在连接创建或日志格式化等低频路径调用）。
    /// </summary>
    /// <returns>还原得到的 <see cref="IPEndPoint"/> 对象。</returns>
    public IPEndPoint ToIPEndPoint()
    {
        if (_family == (byte)AddressFamily.InterNetwork)
        {
            return new IPEndPoint(new IPAddress((uint)_lo), _port);
        }

        if (_family == (byte)AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(bytes[..8], _hi);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], _lo);
            return new IPEndPoint(new IPAddress(bytes), _port);
        }

        return new IPEndPoint(IPAddress.Any, 0);
    }

    /// <summary>
    /// 将当前端点键序列化为可直接传入 <c>Socket.SendTo</c> 的 <see cref="SocketAddress"/>。
    /// </summary>
    /// <returns>序列化后的 <see cref="SocketAddress"/> 实例。</returns>
    public SocketAddress ToSocketAddress() => ToIPEndPoint().Serialize();

    /// <summary>
    /// 判断当前端点键是否与另一个 <see cref="EndpointKey"/> 表示相同的地址族、IP 与端口。
    /// </summary>
    /// <param name="other">要比较的另一个端点键。</param>
    /// <returns>若两者完全一致则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(EndpointKey other) =>
        _lo == other._lo && _hi == other._hi && _port == other._port && _family == other._family;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EndpointKey other && Equals(other);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => HashCode.Combine(_lo, _hi, _port, _family);

    /// <inheritdoc />
    public override string ToString() => ToIPEndPoint().ToString();

    /// <summary>判断两个 <see cref="EndpointKey"/> 是否相等。</summary>
    public static bool operator ==(EndpointKey left, EndpointKey right) => left.Equals(right);

    /// <summary>判断两个 <see cref="EndpointKey"/> 是否不相等。</summary>
    public static bool operator !=(EndpointKey left, EndpointKey right) => !left.Equals(right);
}

/// <summary>
/// 面向 KCP 会话路由的零分配复合值类型键，由远端网络端点（<see cref="EndpointKey"/>）与会话编号（<c>Conv</c>）组成。
/// </summary>
/// <param name="endpoint">对端网络端点键。</param>
/// <param name="conv">KCP 会话编号（Conversation ID）。</param>
public readonly struct KcpEndpointKey(EndpointKey endpoint, uint conv) : IEquatable<KcpEndpointKey>
{
    /// <summary>
    /// 对端网络端点键。
    /// </summary>
    public readonly EndpointKey Endpoint = endpoint;

    /// <summary>
    /// KCP 会话编号（Conversation ID）。
    /// </summary>
    public readonly uint Conv = conv;

    /// <summary>
    /// 判断当前复合键是否与另一个 <see cref="KcpEndpointKey"/> 相等。
    /// </summary>
    /// <param name="other">要比较的另一个复合键。</param>
    /// <returns>当会话编号与端点键均相等时返回 <see langword="true"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(KcpEndpointKey other) => Conv == other.Conv && Endpoint.Equals(other.Endpoint);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is KcpEndpointKey other && Equals(other);

    /// <summary>判断两个 <see cref="KcpEndpointKey"/> 是否相等。</summary>
    public static bool operator ==(KcpEndpointKey left, KcpEndpointKey right) => left.Equals(right);

    /// <summary>判断两个 <see cref="KcpEndpointKey"/> 是否不相等。</summary>
    public static bool operator !=(KcpEndpointKey left, KcpEndpointKey right) => !left.Equals(right);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => HashCode.Combine(Endpoint, Conv);
}
