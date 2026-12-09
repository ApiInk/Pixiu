using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Pixiu.Transport.Connections;

/// <summary>
/// 基于 <see cref="System.IO.Pipelines"/> 的高性能传输连接基类。
/// </summary>
/// <remarks>
/// 通过将解码后的数据包直接泵入强类型异步回调，消除了传统 <c>IAsyncEnumerable</c>/<c>yield return</c> 带来的逐包状态机分配开销。
/// 发送路径采用轻量级非竞争快速路径（<c>SemaphoreSlim.Wait(0)</c>）避免无竞争时的 <c>Task</c>/<c>CancellationTokenSource</c>/<c>TimerQueue</c> 分配，
/// 并对慢消费者提供发送超时保护与幂等关闭保证。
/// </remarks>
public abstract class PipeConnectionBase : ITransportConnection
{
    private readonly Pipe _inputPipe;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _inputPipeWriteLock = new();
    private readonly int _sendTimeoutMs;
    private long _lastActiveTimestamp;
    private int _closed; // 0 = 开启，1 = 已关闭
    private int _disposed; // 0 = 未释放，1 = 已请求释放
    private int _inputBackpressured; // 0 = 正常，1 = 输入 Pipe 触发背压（UDP/KCP 丢弃后续入站数据报）
    private int _activeSendOps;
    private CloseReason _closeReason = CloseReason.Unknown;

    internal bool RequireExplicitMigrationCommit { get; set; }

    protected bool IsInputBackpressured => Volatile.Read(ref _inputBackpressured) != 0;

    protected Lock InputWriteLock => _inputPipeWriteLock;

    /// <summary>
    /// 获取输入管道的写入端，供派生类将从套接字或协议栈接收到的字节写入管道。
    /// </summary>
    protected PipeWriter InputWriter => _inputPipe.Writer;

    /// <summary>
    /// 获取输入管道的读取端，供接收泵循环消费字节并执行拆包解码。
    /// </summary>
    protected PipeReader InputReader => _inputPipe.Reader;

    /// <summary>
    /// 获取随连接关闭而被触发取消的连接级取消令牌。
    /// </summary>
    protected CancellationToken ConnectionToken => _cts.Token;

    /// <summary>
    /// 获取传输层共享的无锁指标收集器。
    /// </summary>
    protected TransportMetrics Metrics { get; }

    /// <summary>
    /// 获取连接使用的日志记录器。
    /// </summary>
    protected ILogger Logger { get; }

    /// <inheritdoc />
    public long ConnectionId { get; }

    /// <inheritdoc />
    public abstract TransportProtocol Protocol { get; }

    /// <inheritdoc />
    public EndPoint? RemoteEndPoint { get; protected set; }

    /// <inheritdoc />
    public EndPoint? LocalEndPoint { get; protected set; }

    /// <inheritdoc />
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <inheritdoc />
    public long LastActiveTimestamp => Volatile.Read(ref _lastActiveTimestamp);

    /// <inheritdoc />
    public CloseReason CloseReason => _closeReason;

    /// <summary>
    /// 初始化 <see cref="PipeConnectionBase"/> 实例并配置共享内存池与背压阈值的输入管道。
    /// </summary>
    /// <param name="connectionId">全局唯一的连接标识。</param>
    /// <param name="options">传输服务端配置选项（提供缓冲区尺寸、背压阈值与发送超时）。</param>
    /// <param name="metrics">共享指标聚合器。</param>
    /// <param name="logger">日志记录器。</param>
    protected PipeConnectionBase(
        long connectionId,
        TransportServerOptions options,
        TransportMetrics metrics,
        ILogger logger)
    {
        ConnectionId = connectionId;
        Metrics = metrics;
        Logger = logger;
        _sendTimeoutMs = options.SendTimeoutMs;
        _lastActiveTimestamp = Stopwatch.GetTimestamp();

        _inputPipe = new Pipe(new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            pauseWriterThreshold: options.PipePauseWriterThreshold,
            resumeWriterThreshold: options.PipeResumeWriterThreshold,
            minimumSegmentSize: Math.Min(options.ReceiveBufferSize, 64 * 1024),
            useSynchronizationContext: false));
    }

    /// <summary>
    /// 将连接的最后活跃时间戳刷新为当前高精度时钟时刻，供空闲超时巡检使用。
    /// </summary>
    protected void Touch() => Volatile.Write(ref _lastActiveTimestamp, Stopwatch.GetTimestamp());

    /// <summary>
    /// 运行连接的“接收填充 + 拆包解码 + 业务派发”主循环，直至连接关闭或发生异常。
    /// </summary>
    internal async Task RunPumpAsync<TPackage, TSession>(
        TSession session,
        IPipelineFilter<TPackage> filter,
        Func<TSession, TPackage, ValueTask> onPackage)
        where TSession : class
    {
        filter.Context = session;
        var receiveTask = FillPipeLoopAsync(_cts.Token);

        try
        {
            var reader = _inputPipe.Reader;
            var ct = _cts.Token;

            while (!ct.IsCancellationRequested)
            {
                var readResult = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = readResult.Buffer;

                if (!buffer.IsEmpty)
                {
                    var consumed = buffer.Start;
                    var examined = buffer.End;

                    try
                    {
                        var remaining = buffer;
                        while (!remaining.IsEmpty)
                        {
                            var status = TryDecodeNext(filter, ref remaining, out var package);
                            if (status == DecodeStatus.Package)
                            {
                                consumed = remaining.Start;
                                Metrics.OnPacketReceived(Protocol);
                                Metrics.OnHandlerStart();
                                var t0 = Stopwatch.GetTimestamp();
                                try
                                {
                                    await onPackage(session, package!).ConfigureAwait(false);
                                    if (!RequireExplicitMigrationCommit)
                                    {
                                        CommitEndpointMigration();
                                    }
                                }
                                finally
                                {
                                    Metrics.OnHandlerEnd(Stopwatch.GetTimestamp() - t0);
                                }
                            }
                            else if (status == DecodeStatus.Skipped)
                            {
                                consumed = remaining.Start;
                            }
                            else
                            {
                                break;
                            }
                        }

                        if (remaining.IsEmpty)
                        {
                            consumed = buffer.End;
                            examined = buffer.End;
                        }
                    }
                    catch (ProtocolViolationException pve)
                    {
                        Metrics.OnProtocolError();
                        Logger.LogWarning("Protocol violation on conn {ConnId} ({Protocol}): {Msg}",
                            ConnectionId, Protocol, pve.Message);
                        await CloseAsync(CloseReason.ProtocolError).ConfigureAwait(false);
                        break;
                    }
                    finally
                    {
                        reader.AdvanceTo(consumed, examined);
                    }
                }

                if (readResult.IsCompleted || readResult.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止或主动关闭
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Connection {ConnId} ({Protocol}) pump terminated with exception.", ConnectionId, Protocol);
        }
        finally
        {
            await CloseAsync(CloseReason.RemoteClosing).ConfigureAwait(false);

            try
            {
                await receiveTask.ConfigureAwait(false);
            }
            catch
            {
                // 忽略关闭阶段尾部接收任务抛出的异常
            }

            try
            {
                await _inputPipe.Reader.CompleteAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略管道完成时的竞态异常
            }
        }
    }

    private enum DecodeStatus : byte
    {
        NeedMoreData = 0,
        Package = 1,
        Skipped = 2,
    }

    private static DecodeStatus TryDecodeNext<TPackage>(
        IPipelineFilter<TPackage> filter,
        ref ReadOnlySequence<byte> remaining,
        out TPackage? package)
    {
        var seqReader = new SequenceReader<byte>(remaining);
        var before = seqReader.Position;
        package = filter.Filter(ref seqReader);

        if (package is not null)
        {
            remaining = remaining.Slice(seqReader.Position);
            return DecodeStatus.Package;
        }

        if (!seqReader.Position.Equals(before))
        {
            remaining = remaining.Slice(seqReader.Position);
            return DecodeStatus.Skipped;
        }

        return DecodeStatus.NeedMoreData;
    }

    /// <summary>
    /// 在输入写入锁保护下非阻塞将数据报写入 <see cref="InputWriter"/>；若触发管道背压或已关闭则立即丢弃并返回 <see langword="false"/>。
    /// </summary>
    /// <param name="datagram">待入队的原始数据报载荷切片。</param>
    protected bool TryWriteInputDatagramNonBlocking(ReadOnlySpan<byte> datagram)
    {
        if (IsClosed || datagram.IsEmpty)
        {
            return false;
        }

        if (Volatile.Read(ref _inputBackpressured) != 0)
        {
            Metrics.OnDroppedDatagram();
            return false;
        }

        lock (_inputPipeWriteLock)
        {
            if (IsClosed)
            {
                return false;
            }

            if (Volatile.Read(ref _inputBackpressured) != 0)
            {
                Metrics.OnDroppedDatagram();
                return false;
            }

            var writer = _inputPipe.Writer;
            var dest = writer.GetSpan(datagram.Length);
            datagram.CopyTo(dest);
            writer.Advance(datagram.Length);
            FlushInputNonBlockingLocked();
            return true;
        }
    }

    protected void FlushInputNonBlockingLocked()
    {
        var flushTask = _inputPipe.Writer.FlushAsync(CancellationToken.None);
        if (!flushTask.IsCompletedSuccessfully)
        {
            Volatile.Write(ref _inputBackpressured, 1);
            _ = ObserveInputBackpressureFlushAsync(flushTask);
        }
    }

    private async Task ObserveInputBackpressureFlushAsync(ValueTask<FlushResult> flushTask)
    {
        try
        {
            await flushTask.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            Volatile.Write(ref _inputBackpressured, 0);
        }
    }

    internal virtual void CommitEndpointMigration()
    {
    }

    /// <summary>
    /// 供派生类重写的后台填充循环（如 TCP 持续从套接字读取并写入 <see cref="InputWriter"/>）；
    /// 对于由外部监听器推送数据的协议（UDP/KCP），保持默认直接完成即可。
    /// </summary>
    /// <param name="ct">连接生命周期取消令牌。</param>
    /// <returns>表示填充循环执行的任务。</returns>
    protected virtual Task FillPipeLoopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// 由派生类实现底层原始字节的实际发送逻辑；调用方已持有连接级发送串行锁。
    /// </summary>
    /// <param name="data">待发送的原始字节切片。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示底层发送完成的 <see cref="ValueTask"/>。</returns>
    protected abstract ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>
    /// 线程安全地异步发送原始字节数据，内置发送串行化与慢连接超时保护。
    /// </summary>
    /// <param name="data">要发送的只读字节内存片段；为空或连接已关闭时直接返回。</param>
    /// <param name="cancellationToken">可选的外部取消令牌；未提供时默认使用连接级取消令牌。</param>
    /// <returns>表示异步发送操作完成的 <see cref="ValueTask"/>。</returns>
    /// <remarks>
    /// 无锁竞争时优先走 <c>_sendLock.Wait(0)</c> 同步快速路径以实现零额外任务/定时器分配；
    /// 若获取锁或底层发送超过配置的发送超时时间，将递增超时指标并以 <see cref="CloseReason.SendTimeout"/> 关闭连接。
    /// </remarks>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty || IsClosed)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _activeSendOps);
        if (Volatile.Read(ref _disposed) != 0 || IsClosed)
        {
            ReleaseSendOpRef();
            return;
        }

        var lockAcquired = false;

        try
        {
            var connToken = _cts.Token;

            // 快速路径：无竞争时同步获取发送锁（零 Task/CTS/TimerQueue 分配）
            if (!_sendLock.Wait(0, CancellationToken.None))
            {
                CancellationTokenSource? linkedCts = null;
                try
                {
                    var lockCt = connToken;
                    if (cancellationToken.CanBeCanceled)
                    {
                        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(connToken, cancellationToken);
                        lockCt = linkedCts.Token;
                    }

                    if (_sendTimeoutMs > 0)
                    {
                        if (!await _sendLock.WaitAsync(_sendTimeoutMs, lockCt).ConfigureAwait(false))
                        {
                            Metrics.OnSendTimeout();
                            Logger.LogWarning("Send lock timeout ({TimeoutMs}ms) on conn {ConnId} ({Protocol}); closing slow connection.",
                                _sendTimeoutMs, ConnectionId, Protocol);
                            await CloseAsync(CloseReason.SendTimeout).ConfigureAwait(false);
                            return;
                        }
                    }
                    else
                    {
                        await _sendLock.WaitAsync(lockCt).ConfigureAwait(false);
                    }
                }
                finally
                {
                    linkedCts?.Dispose();
                }
            }

            lockAcquired = true;

            if (IsClosed)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 始终传入连接级 _cts.Token，确保超时或关闭时能立即中止底层 Socket/Stream 异步写入，
            // 同时在同步完成快速路径上保持零额外 CancellationTokenSource 分配。
            var sendTask = SendRawAsync(data, connToken);
            if (sendTask.IsCompletedSuccessfully)
            {
                Touch();
                Metrics.OnPacketSent(Protocol);
                Metrics.AddBytesSent(Protocol, data.Length);
                return;
            }

            var rawTask = sendTask.AsTask();
            try
            {
                if (_sendTimeoutMs > 0)
                {
                    await rawTask.WaitAsync(TimeSpan.FromMilliseconds(_sendTimeoutMs), cancellationToken).ConfigureAwait(false);
                }
                else if (cancellationToken.CanBeCanceled)
                {
                    await rawTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await rawTask.ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                if (!IsClosed)
                {
                    Metrics.OnSendTimeout();
                    Logger.LogWarning("Send timeout ({TimeoutMs}ms) on conn {ConnId} ({Protocol}); closing slow connection.",
                        _sendTimeoutMs, ConnectionId, Protocol);
                }

                await CloseAsync(CloseReason.SendTimeout).ConfigureAwait(false);
                var drained = await DrainSendTaskAsync(rawTask).ConfigureAwait(false);
                if (!drained)
                {
                    // 底层写入在排空宽限后仍未结束，向上抛出 TimeoutException 阻止调用方提前归还 ArrayPool 导致 UAF
                    throw;
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !connToken.IsCancellationRequested)
            {
                // 外部令牌取消时必须关闭连接并等待底层发送完成，防止字节流半帧损坏或缓冲区 UAF
                await CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                await DrainSendTaskAsync(rawTask).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (IsClosed)
            {
                if (!rawTask.IsCompleted)
                {
                    var drained = await DrainSendTaskAsync(rawTask).ConfigureAwait(false);
                    if (!drained)
                    {
                        // 并发关闭后若底层写入在排空宽限内仍未结束，显式抛出 TimeoutException 阻止上层提前归还 ArrayPool 导致 UAF
                        throw new TimeoutException(
                            $"Underlying send operation did not drain within the grace period after connection close on conn {ConnectionId}.",
                            ex);
                    }
                }
                return;
            }

            Touch();
            Metrics.OnPacketSent(Protocol);
            Metrics.AddBytesSent(Protocol, data.Length);
        }
        catch (Exception ex) when (IsClosed && !cancellationToken.IsCancellationRequested && ex is not TimeoutException)
        {
            // 忽略与并发关闭之间的竞态异常
        }
        finally
        {
            if (lockAcquired)
            {
                _sendLock.Release();
            }

            ReleaseSendOpRef();
        }
    }

    private async ValueTask<bool> DrainSendTaskAsync(Task rawTask)
    {
        if (rawTask.IsCompleted)
        {
            if (rawTask.IsFaulted)
            {
                _ = rawTask.Exception;
            }
            return true;
        }

        var drainMs = Math.Clamp(_sendTimeoutMs > 0 ? Math.Max(_sendTimeoutMs * 2, 500) : 2000, 500, 5000);
        try
        {
            await rawTask.WaitAsync(TimeSpan.FromMilliseconds(drainMs)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _ = rawTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private void ReleaseSendOpRef()
    {
        if (Interlocked.Decrement(ref _activeSendOps) == 0 && Volatile.Read(ref _disposed) != 0)
        {
            try { _cts.Dispose(); } catch { }
            try { _sendLock.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 原子且幂等地关闭连接：取消内部令牌、完成输入管道并释放底层协议资源。
    /// </summary>
    /// <param name="reason">本次关闭的原因，仅首次调用生效并记录至 <see cref="CloseReason"/>。</param>
    /// <returns>已完成的 <see cref="ValueTask"/>。</returns>
    public ValueTask CloseAsync(CloseReason reason = CloseReason.LocalClosing)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _closeReason = reason;

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // 忽略取消令牌已释放时的异常
        }

        lock (_inputPipeWriteLock)
        {
            try
            {
                _inputPipe.Writer.Complete();
            }
            catch
            {
                // 忽略管道已完成时的异常
            }
        }

        CloseUnderlying(reason);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 由派生类实现底层协议资源（如关闭套接字、注销 KCP/UDP 路由映射与调度器）的清理逻辑，仅在首次关闭时调用一次。
    /// </summary>
    /// <param name="reason">触发关闭的原因。</param>
    protected abstract void CloseUnderlying(CloseReason reason);

    /// <summary>
    /// 异步关闭连接并释放内部取消令牌源与发送信号量等托管同步资源。
    /// </summary>
    /// <returns>表示异步释放操作完成的 <see cref="ValueTask"/>。</returns>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && Volatile.Read(ref _activeSendOps) == 0)
        {
            try { _cts.Dispose(); } catch { }
            try { _sendLock.Dispose(); } catch { }
        }
        GC.SuppressFinalize(this);
    }
}
