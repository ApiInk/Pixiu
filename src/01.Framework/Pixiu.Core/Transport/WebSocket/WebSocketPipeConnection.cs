using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Pixiu.Transport.Connections;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.WebSocket;

/// <summary>
/// 基于 RFC 6455 的高性能纯服务端 WebSocket 连接实现（100% NativeAOT，零 ASP.NET 依赖）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>支持明文 <c>ws://</c>（直连 <see cref="Socket"/>，零流包装开销）与 TLS 加密 <c>wss://</c>（复用 <see cref="SslStream"/>）。</item>
///   <item>完整实现 RFC 6455 帧解码：支持 Binary / Text / Continuation 分片重组、自动响应 Ping -&gt; Pong、优雅处理 Close 握手。</item>
///   <item>客户端强制掩码（Masking）采用 64 位（8 字节/步）快速异或解掩码，避免逐字节性能损耗。</item>
///   <item>服务端下行帧按 RFC 6455 §5.1 规范不加掩码，并通过 <see cref="ArrayPool{T}.Shared"/> 单次写回套接字以最小化系统调用。</item>
/// </list>
/// </remarks>
internal sealed class WebSocketPipeConnection : PipeConnectionBase
{
    private const byte OpContinuation = 0x0;
    private const byte OpText = 0x1;
    private const byte OpBinary = 0x2;
    private const byte OpClose = 0x8;
    private const byte OpPing = 0x9;
    private const byte OpPong = 0xA;

    private Socket? _socket;
    private SslStream? _sslStream;
    private readonly SemaphoreSlim _wireWriteLock = new(1, 1);
    private readonly int _maxFramePayloadLength;
    private readonly int _recvBufSize;
    private readonly int _controlFrameTimeoutMs;
    private byte[]? _initialLeftover;
    private int _initialLeftoverLength;
    private int _activeWireOps;
    private int _wireLockDisposed;

    /// <inheritdoc />
    public override TransportProtocol Protocol => TransportProtocol.WebSocket;

    /// <summary>
    /// 初始化已完成 RFC 6455 HTTP 升级握手的 WebSocket 连接实例。
    /// </summary>
    /// <param name="connectionId">全局唯一连接标识。</param>
    /// <param name="socket">底层已连接的 TCP 套接字。</param>
    /// <param name="sslStream">可选的 TLS 加密流（仅 <c>wss://</c> 模式下非空）。</param>
    /// <param name="initialLeftover">握手阶段多读出的粘包后续字节（若存在将在帧读取循环首轮消费）。</param>
    /// <param name="initialLeftoverLength">有效粘包字节长度。</param>
    /// <param name="options">服务端全局传输配置。</param>
    /// <param name="metrics">共享传输指标聚合器。</param>
    /// <param name="logger">日志记录器。</param>
    public WebSocketPipeConnection(
        long connectionId,
        Socket socket,
        SslStream? sslStream,
        byte[]? initialLeftover,
        int initialLeftoverLength,
        TransportServerOptions options,
        TransportMetrics metrics,
        ILogger logger)
        : base(connectionId, options, metrics, logger)
    {
        _socket = socket;
        _sslStream = sslStream;
        _maxFramePayloadLength = options.MaxPackageLength;
        _recvBufSize = Math.Clamp(options.ReceiveBufferSize, 4096, 64 * 1024);
        _controlFrameTimeoutMs = Math.Clamp(options.SendTimeoutMs > 0 ? options.SendTimeoutMs : 5_000, 500, 10_000);
        _initialLeftover = initialLeftover;
        _initialLeftoverLength = initialLeftoverLength;
        RemoteEndPoint = socket.RemoteEndPoint;
        LocalEndPoint = socket.LocalEndPoint;
    }

    /// <summary>
    /// 从底层套接字或 TLS 流持续解码 RFC 6455 WebSocket 帧，并将解掩码后的业务负载写入输入管道。
    /// </summary>
    protected override async Task FillPipeLoopAsync(CancellationToken ct)
    {
        var recvBuf = ArrayPool<byte>.Shared.Rent(_recvBufSize);
        var bufOffset = 0;
        var bufCount = 0;

        try
        {
            // 先搬运握手阶段已预读入缓冲区的管线化帧数据，避免丢失首包
            if (_initialLeftover is not null && _initialLeftoverLength > 0)
            {
                if (_initialLeftoverLength > recvBuf.Length)
                {
                    ArrayPool<byte>.Shared.Return(recvBuf);
                    recvBuf = ArrayPool<byte>.Shared.Rent(_initialLeftoverLength);
                }
                Buffer.BlockCopy(_initialLeftover, 0, recvBuf, 0, _initialLeftoverLength);
                bufCount = _initialLeftoverLength;
                ArrayPool<byte>.Shared.Return(_initialLeftover);
                _initialLeftover = null;
                _initialLeftoverLength = 0;
            }

            while (!ct.IsCancellationRequested && !IsClosed)
            {
                // 1. 至少读取 2 字节固定帧头：[FIN/RSV/Opcode][MASK/PayloadLen7]
                if (!await EnsureBytesAsync(2, ct).ConfigureAwait(false)) break;

                var b0 = recvBuf[bufOffset];
                var b1 = recvBuf[bufOffset + 1];
                bufOffset += 2;
                bufCount -= 2;

                var opcode = (byte)(b0 & 0x0F);
                var masked = (b1 & 0x80) != 0;
                long payloadLen = b1 & 0x7F;

                // 2. 解析扩展负载长度（16 位或 64 位大端）
                if (payloadLen == 126)
                {
                    if (!await EnsureBytesAsync(2, ct).ConfigureAwait(false)) break;
                    payloadLen = BinaryPrimitives.ReadUInt16BigEndian(recvBuf.AsSpan(bufOffset, 2));
                    bufOffset += 2;
                    bufCount -= 2;
                }
                else if (payloadLen == 127)
                {
                    if (!await EnsureBytesAsync(8, ct).ConfigureAwait(false)) break;
                    payloadLen = BinaryPrimitives.ReadInt64BigEndian(recvBuf.AsSpan(bufOffset, 8));
                    bufOffset += 8;
                    bufCount -= 8;
                }

                // 防御畸形负长度或超大恶意帧（OOM DoS 保护）
                if (payloadLen < 0 || payloadLen > _maxFramePayloadLength)
                {
                    Metrics.OnProtocolError();
                    await CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                    break;
                }

                // 3. RFC 6455 §5.1 规定客户端发往服务端的帧必须携带 4 字节掩码密钥
                uint maskKey = 0;
                if (masked)
                {
                    if (!await EnsureBytesAsync(4, ct).ConfigureAwait(false)) break;
                    maskKey = MemoryMarshal.Read<uint>(recvBuf.AsSpan(bufOffset, 4));
                    bufOffset += 4;
                    bufCount -= 4;
                }
                else
                {
                    Metrics.OnProtocolError();
                    await CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                    break;
                }

                Touch();

                // 4. 分发控制帧（Close / Ping / Pong，负载最长 125 字节）
                if (opcode >= 0x8)
                {
                    if (payloadLen > 125)
                    {
                        Metrics.OnProtocolError();
                        await CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                        break;
                    }

                    var ctrlLen = (int)payloadLen;
                    var ctrlBuf = ctrlLen > 0 ? ArrayPool<byte>.Shared.Rent(ctrlLen) : null;
                    try
                    {
                        if (ctrlLen > 0)
                        {
                            if (!await ReadExactAndUnmaskAsync(ctrlBuf.AsMemory(0, ctrlLen), maskKey, ct).ConfigureAwait(false))
                                break;
                        }

                        if (opcode == OpClose)
                        {
                            // 回发 Close 确认帧（若对端携带 2 字节状态码则原样回传），加超时防护避免慢对端卡死读循环
                            var closeEcho = ctrlBuf is not null && ctrlLen >= 2
                                ? ctrlBuf.AsMemory(0, 2)
                                : ReadOnlyMemory<byte>.Empty;
                            try
                            {
                                using var closeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                closeTimeoutCts.CancelAfter(_controlFrameTimeoutMs);
                                await SendRawFrameAsync(OpClose, closeEcho, closeTimeoutCts.Token).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                            await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
                            break;
                        }

                        if (opcode == OpPing)
                        {
                            // 自动回复 Pong 帧并受发送超时约束：防止恶意客户端塞满 TCP 窗口后永久卡死读循环
                            var pongData = ctrlBuf is null ? ReadOnlyMemory<byte>.Empty : ctrlBuf.AsMemory(0, ctrlLen);
                            try
                            {
                                using var pongTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                pongTimeoutCts.CancelAfter(_controlFrameTimeoutMs);
                                await SendRawFrameAsync(OpPong, pongData, pongTimeoutCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                Metrics.OnSendTimeout();
                                await CloseAsync(CloseReason.SendTimeout).ConfigureAwait(false);
                                break;
                            }
                            catch
                            {
                                await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
                                break;
                            }
                        }
                        // OpPong：已刷新 Touch() 活跃时间戳，无需额外处理
                    }
                    finally
                    {
                        if (ctrlBuf is not null) ArrayPool<byte>.Shared.Return(ctrlBuf);
                    }

                    continue;
                }

                // 5. 数据帧（Binary / Text / Continuation）：流式读取、解掩码并直接写入 PipeWriter（零中间大数组分配）
                if (opcode is OpBinary or OpText or OpContinuation)
                {
                    var remaining = (int)payloadLen;
                    var maskPhase = 0;

                    while (remaining > 0)
                    {
                        if (bufCount == 0)
                        {
                            bufOffset = 0;
                            var n = await ReceiveRawAsync(recvBuf, ct).ConfigureAwait(false);
                            if (n <= 0)
                            {
                                await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
                                return;
                            }
                            bufCount = n;
                        }

                        var take = Math.Min(remaining, bufCount);
                        var dst = InputWriter.GetSpan(take);
                        CopyAndUnmask(recvBuf.AsSpan(bufOffset, take), dst[..take], maskKey, ref maskPhase);
                        InputWriter.Advance(take);

                        bufOffset += take;
                        bufCount -= take;
                        remaining -= take;
                    }

                    if (payloadLen > 0)
                    {
                        Metrics.AddBytesReceived(Protocol, payloadLen);
                        var flush = await InputWriter.FlushAsync(ct).ConfigureAwait(false);
                        if (flush.IsCompleted || flush.IsCanceled) break;
                    }

                    continue;
                }

                // 未知保留操作码 -> 协议违规断开
                Metrics.OnProtocolError();
                await CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                break;
            }
        }
        catch (OperationCanceledException)
        {
            // 连接正常关闭取消
        }
        catch (SocketException)
        {
            await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[Transport] WebSocket connection {Id} receive loop terminated.", ConnectionId);
            await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
        }
        finally
        {
            if (_initialLeftover is not null)
            {
                ArrayPool<byte>.Shared.Return(_initialLeftover);
                _initialLeftover = null;
            }
            ArrayPool<byte>.Shared.Return(recvBuf);
            await InputWriter.CompleteAsync().ConfigureAwait(false);
        }

        async ValueTask<bool> EnsureBytesAsync(int needed, CancellationToken token)
        {
            while (bufCount < needed)
            {
                if (bufOffset > 0)
                {
                    if (bufCount > 0)
                    {
                        Buffer.BlockCopy(recvBuf, bufOffset, recvBuf, 0, bufCount);
                    }
                    bufOffset = 0;
                }

                var n = await ReceiveRawAsync(recvBuf.AsMemory(bufCount, recvBuf.Length - bufCount), token).ConfigureAwait(false);
                if (n <= 0)
                {
                    await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
                    return false;
                }

                bufCount += n;
            }

            return true;
        }

        async ValueTask<bool> ReadExactAndUnmaskAsync(Memory<byte> destination, uint maskKey, CancellationToken token)
        {
            var written = 0;
            var phase = 0;
            while (written < destination.Length)
            {
                if (bufCount == 0)
                {
                    bufOffset = 0;
                    var n = await ReceiveRawAsync(recvBuf, token).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);
                        return false;
                    }
                    bufCount = n;
                }

                var take = Math.Min(destination.Length - written, bufCount);
                CopyAndUnmask(recvBuf.AsSpan(bufOffset, take), destination.Span.Slice(written, take), maskKey, ref phase);
                bufOffset += take;
                bufCount -= take;
                written += take;
            }

            return true;
        }
    }

    /// <summary>
    /// 64 位宽字加速的 RFC 6455 掩码解码（每次异或 8 字节），并正确维持跨分块读取时的掩码相位偏移。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyAndUnmask(ReadOnlySpan<byte> src, Span<byte> dst, uint maskKey, ref int phase)
    {
        var len = src.Length;
        var i = 0;

        // 对齐相位至 4 字节边界，方便进入 8 字节宽字异或快路径
        while (i < len && (phase & 3) != 0)
        {
            var shift = (phase & 3) * 8;
            dst[i] = (byte)(src[i] ^ ((maskKey >> shift) & 0xFF));
            i++;
            phase++;
        }

        if (i + 8 <= len)
        {
            var mask64 = ((ulong)maskKey << 32) | maskKey;
            var rem = len - i;
            var vecCount = rem >> 3;
            ref var srcRef = ref MemoryMarshal.GetReference(src.Slice(i));
            ref var dstRef = ref MemoryMarshal.GetReference(dst.Slice(i));

            for (var v = 0; v < vecCount; v++)
            {
                var off = v << 3;
                var val = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, off));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, off), val ^ mask64);
            }

            var advanced = vecCount << 3;
            i += advanced;
            phase += advanced;
        }

        // 处理末尾不足 8 字节的尾数
        while (i < len)
        {
            var shift = (phase & 3) * 8;
            dst[i] = (byte)(src[i] ^ ((maskKey >> shift) & 0xFF));
            i++;
            phase++;
        }
    }

    /// <summary>
    /// 将上层编码完成的业务字节封装为单个无掩码 RFC 6455 二进制帧（FIN=1, Opcode=0x2）并单次写出。
    /// </summary>
    protected override ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        SendRawFrameAsync(OpBinary, data, cancellationToken);

    private async ValueTask SendRawFrameAsync(byte opcode, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeWireOps);
        if (Volatile.Read(ref _wireLockDisposed) != 0)
        {
            ReleaseWireOpRef();
            return;
        }

        var payloadLen = payload.Length;
        var headerLen = payloadLen <= 125 ? 2 : (payloadLen <= ushort.MaxValue ? 4 : 10);
        var totalLen = headerLen + payloadLen;

        var rented = ArrayPool<byte>.Shared.Rent(totalLen);
        var lockAcquired = false;
        try
        {
            if (Volatile.Read(ref _wireLockDisposed) != 0)
            {
                return;
            }

            rented[0] = (byte)(0x80 | (opcode & 0x0F)); // FIN=1 + Opcode
            if (payloadLen <= 125)
            {
                rented[1] = (byte)payloadLen; // 服务端发往客户端 MASK=0
            }
            else if (payloadLen <= ushort.MaxValue)
            {
                rented[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(rented.AsSpan(2, 2), (ushort)payloadLen);
            }
            else
            {
                rented[1] = 127;
                BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(2, 8), payloadLen);
            }

            if (payloadLen > 0)
            {
                payload.Span.CopyTo(rented.AsSpan(headerLen, payloadLen));
            }

            // 串行化数据帧与控制帧（Pong/Close）对底层套接字或 TLS 流的写入，杜绝帧字节交错
            if (!_wireWriteLock.Wait(0, CancellationToken.None))
            {
                await _wireWriteLock.WaitAsync(ct).ConfigureAwait(false);
            }
            lockAcquired = true;

            var ssl = _sslStream;
            if (ssl is not null)
            {
                await ssl.WriteAsync(rented.AsMemory(0, totalLen), ct).ConfigureAwait(false);
            }
            else
            {
                var socket = _socket;
                if (socket is null || IsClosed) return;

                var sentTotal = 0;
                while (sentTotal < totalLen)
                {
                    var sent = await socket.SendAsync(rented.AsMemory(sentTotal, totalLen - sentTotal), SocketFlags.None, ct)
                        .ConfigureAwait(false);
                    if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                    sentTotal += sent;
                }
            }
        }
        finally
        {
            if (lockAcquired)
            {
                _wireWriteLock.Release();
            }
            ArrayPool<byte>.Shared.Return(rented);
            ReleaseWireOpRef();
        }
    }

    private void ReleaseWireOpRef()
    {
        if (Interlocked.Decrement(ref _activeWireOps) == 0 && Volatile.Read(ref _wireLockDisposed) != 0)
        {
            try { _wireWriteLock.Dispose(); } catch { }
        }
    }

    private ValueTask<int> ReceiveRawAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var ssl = _sslStream;
        if (ssl is not null)
        {
            return ssl.ReadAsync(buffer, ct);
        }

        var socket = _socket;
        if (socket is null) return ValueTask.FromResult(0);
        return socket.ReceiveAsync(buffer, SocketFlags.None, ct);
    }

    /// <summary>
    /// 幂等释放底层 TLS 流与 TCP 套接字资源。
    /// </summary>
    protected override void CloseUnderlying(CloseReason reason)
    {
        if (Interlocked.Exchange(ref _wireLockDisposed, 1) == 0 && Volatile.Read(ref _activeWireOps) == 0)
        {
            try { _wireWriteLock.Dispose(); } catch { }
        }

        var ssl = Interlocked.Exchange(ref _sslStream, null);
        if (ssl is not null)
        {
            try { ssl.Dispose(); } catch { }
        }

        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket is not null)
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch { }
            try { socket.Dispose(); } catch { }
        }
    }
}
