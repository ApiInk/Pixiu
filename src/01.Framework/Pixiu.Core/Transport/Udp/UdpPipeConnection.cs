using System.Net;
using System.Net.Sockets;
using Pixiu.Transport.Connections;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Udp;

/// <summary>
/// 基于 <see cref="System.IO.Pipelines"/> 的虚拟 UDP 会话连接，以零分配的 <see cref="EndpointKey"/> 作为路由标识。
/// </summary>
/// <remarks>
/// 复用监听器共享的 UDP 套接字，并在发送路径直接使用预序列化的 <see cref="SocketAddress"/>，
/// 彻底避免每次发送重新构造或序列化 <see cref="IPEndPoint"/> 产生的堆内存分配。
/// </remarks>
public sealed class UdpPipeConnection : PipeConnectionBase
{
    private readonly Socket _socket;
    private readonly SocketAddress _remoteSocketAddress;
    private readonly Action<EndpointKey> _onClosedCallback;

    internal EndpointKey EndpointKey { get; }

    /// <inheritdoc />
    public override TransportProtocol Protocol => TransportProtocol.Udp;

    internal UdpPipeConnection(
        long connectionId,
        Socket socket,
        EndpointKey endpointKey,
        SocketAddress remoteSocketAddress,
        Action<EndpointKey> onClosedCallback,
        TransportServerOptions options,
        TransportMetrics metrics,
        ILogger logger)
        : base(connectionId, options, metrics, logger)
    {
        _socket = socket;
        EndpointKey = endpointKey;
        _remoteSocketAddress = remoteSocketAddress;
        _onClosedCallback = onClosedCallback;
        RemoteEndPoint = endpointKey.ToIPEndPoint();
        LocalEndPoint = socket.LocalEndPoint;
    }

    internal bool TryEnqueueDatagram(ReadOnlySpan<byte> datagram)
    {
        if (IsClosed || datagram.IsEmpty)
        {
            return false;
        }

        Touch();
        if (!TryWriteInputDatagramNonBlocking(datagram))
        {
            return false;
        }

        Metrics.AddBytesReceived(TransportProtocol.Udp, datagram.Length);
        return true;
    }

    /// <summary>
    /// 通过共享 UDP 套接字及预序列化对端地址异步发出单个数据报。
    /// </summary>
    /// <param name="data">待发送的数据报载荷字节。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示异步发送完成的 <see cref="ValueTask"/>。</returns>
    protected override async ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await _socket.SendToAsync(data, SocketFlags.None, _remoteSocketAddress, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 通知 UDP 监听器从路由表中移除当前虚拟连接的端点映射。
    /// </summary>
    /// <param name="reason">连接关闭原因。</param>
    protected override void CloseUnderlying(CloseReason reason)
    {
        _onClosedCallback(EndpointKey);
    }
}
