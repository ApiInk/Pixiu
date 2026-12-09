using System.Net.Sockets;
using Pixiu.Transport.Connections;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Tcp;

/// <summary>
/// 直接构建在 .NET 11 <see cref="Socket.ReceiveAsync(Memory{byte}, SocketFlags, CancellationToken)"/> 与
/// <see cref="System.IO.Pipelines"/> 之上的高性能 TCP 连接实现。
/// </summary>
/// <remarks>
/// 接收循环直接向 <see cref="PipeConnectionBase.InputWriter"/> 借用共享内存池片段并交给操作系统套接字零拷贝填充，
/// 发送路径循环写入直至完整发送所有切片；热路径收发均保持零额外堆分配。
/// </remarks>
public sealed class TcpPipeConnection : PipeConnectionBase
{
    private Socket? _socket;
    private readonly int _minReadBufferSize;

    /// <inheritdoc />
    public override TransportProtocol Protocol => TransportProtocol.Tcp;

    internal TcpPipeConnection(
        long connectionId,
        Socket socket,
        TransportServerOptions options,
        TransportMetrics metrics,
        ILogger logger)
        : base(connectionId, options, metrics, logger)
    {
        _socket = socket;
        _minReadBufferSize = Math.Clamp(options.ReceiveBufferSize, 4096, 64 * 1024);
        RemoteEndPoint = socket.RemoteEndPoint;
        LocalEndPoint = socket.LocalEndPoint;
    }

    /// <summary>
    /// 持续从底层 TCP 套接字异步读取字节流并写入输入管道，同时受管道背压阈值自动流控。
    /// </summary>
    /// <param name="ct">连接生命周期取消令牌。</param>
    /// <returns>表示接收填充循环执行的任务。</returns>
    protected override async Task FillPipeLoopAsync(CancellationToken ct)
    {
        var socket = _socket;
        if (socket is null)
        {
            return;
        }

        var writer = InputWriter;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var memory = writer.GetMemory(_minReadBufferSize);
                var bytesRead = await socket.ReceiveAsync(memory, SocketFlags.None, ct).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                Touch();
                Metrics.AddBytesReceived(TransportProtocol.Tcp, bytesRead);
                writer.Advance(bytesRead);

                var flushResult = await writer.FlushAsync(ct).ConfigureAwait(false);
                if (flushResult.IsCompleted || flushResult.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭连接
        }
        catch (SocketException)
        {
            // 对端复位或异常中止连接
        }
        catch (ObjectDisposedException)
        {
            // 套接字在并发关闭流程中已释放
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 将原始字节切片完整写入底层 TCP 套接字，自动处理操作系统部分写（Partial Send）场景。
    /// </summary>
    /// <param name="data">待发送的字节内存片段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示底层发送操作完成的 <see cref="ValueTask"/>。</returns>
    protected override async ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket is null)
        {
            return;
        }

        var offset = 0;
        while (offset < data.Length)
        {
            var sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            offset += sent;
        }
    }

    /// <summary>
    /// 原子摘除底层 TCP 套接字，优雅关闭双向收发通道并释放非托管句柄。
    /// </summary>
    /// <param name="reason">连接关闭原因。</param>
    protected override void CloseUnderlying(CloseReason reason)
    {
        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch
        {
            // 忽略套接字已断开时的 Shutdown 异常
        }
        finally
        {
            socket.Dispose();
        }
    }
}
