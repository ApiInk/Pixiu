using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Pixiu.Algorithms.Caching;
using Pixiu.Algorithms.RoutingAndMatchmaking;
using Pixiu.InternalRpc;
using Pixiu.Persistence;
using Pixiu.Scheduling;
using Pixiu.Transport;
using Pixiu.Transport.Kcp;
using Pixiu.Transport.Udp;
using Xunit;

namespace Pixiu.Tests;

/// <summary>
/// v1.3.2 核心层审计修复专项回归测试（覆盖 WAL 投递泵本地 IO 故障重排队与防热自旋、WAL 中部损坏不截断、
/// 撕裂尾拒绝压缩、KCP 背压期间 ACK 持续处理与待排空标记、可配置发送积压上限、分片时钟异常隔离，以及内部 RPC 组播丢帧计数）。
/// </summary>
public sealed class Hardening132CoreTests
{
    private const int Rs = FileWalOutbox.RecordSize;

    // ═══════════════════════════════════════════════════════════════════════════
    //  H1：WalOutboxRelay 本地 WAL 操作异常 -> 在途批次重排队 + 无热自旋 + DrainAsync 恢复后完成
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task H1_WalOutboxRelay_MarkCommittedThrowsMidBatch_FinalizesCommittedAndRequeuesRemainderInOrder()
    {
        using var wal = new FaultInjectingWal();
        wal.Append(MakeRec(1));
        wal.Append(MakeRec(2));
        wal.Append(MakeRec(3));
        wal.FailMarkCommittedOnceForEventId = 2;

        var deliveries = new ConcurrentQueue<long[]>();
        await using var relay = new WalOutboxRelay(
            wal,
            (sceneId, batch, ct) =>
            {
                var ids = batch.Select(r => r.EventId).ToArray();
                deliveries.Enqueue(ids);
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions { MaxBatchSize = 16, MaxEventsPerSecond = 0, InitialBackoffMs = 10, MaxBackoffMs = 40 });

        relay.Start();

        Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(5)), "DrainAsync must complete once the transient MarkCommitted failure clears.");
        Assert.Equal(0, relay.PendingCount);
        Assert.Equal(3L, relay.TotalEventsCommitted);
        Assert.True(relay.TotalFailures >= 1);
        Assert.Equal(0, relay.ConsecutiveFailures);

        // 首批 [1,2,3]：1 已落提交检查点立即核销；2 抛异常 -> 2、3 按原顺序退回队首重投
        var all = deliveries.ToArray();
        Assert.True(all.Length >= 2);
        Assert.Equal(new long[] { 1, 2, 3 }, all[0]);
        Assert.Equal(new long[] { 2, 3 }, all[1]);
        Assert.Equal(new long[] { 1, 2, 3 }, wal.CommittedIds.OrderBy(x => x).ToArray());
        Assert.Equal(0, wal.PendingUncommittedCount);
    }

    [Fact]
    public async Task H1_WalOutboxRelay_GroupCommitFlushFailure_RequeuesBatchWithoutHotSpin_AndDrainsAfterRecovery()
    {
        using var wal = new FaultInjectingWal { DurabilityMode = WalDurabilityMode.GroupCommit };
        wal.Append(MakeRec(11));
        wal.Append(MakeRec(12));
        wal.FailFlush = true;

        var deliveries = new ConcurrentQueue<long[]>();
        await using var relay = new WalOutboxRelay(
            wal,
            (sceneId, batch, ct) =>
            {
                var ids = batch.Select(r => r.EventId).ToArray();
                deliveries.Enqueue(ids);
                return ValueTask.FromResult(ids);
            },
            new WalOutboxRelayOptions { MaxBatchSize = 16, MaxEventsPerSecond = 0, InitialBackoffMs = 10, MaxBackoffMs = 40 });

        relay.Start();
        await Task.Delay(400);

        // fsync 屏障持续失败：批次绝不能被吞掉，也绝不能在 _pendingIds 非空而队列为空时无 await 热自旋
        Assert.Empty(deliveries);
        Assert.Equal(2, relay.PendingCount);
        Assert.True(relay.TotalFailures >= 2, $"Expected repeated backoff retries, got {relay.TotalFailures}.");
        var iterations = relay.PumpIterations;
        Assert.True(iterations < 500, $"Pump loop hot-spun while the WAL was failing: {iterations} iterations in 400ms.");

        wal.FailFlush = false;
        Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(5)), "DrainAsync must complete after the WAL recovers.");
        Assert.Equal(0, relay.PendingCount);
        Assert.Equal(new long[] { 11, 12 }, deliveries.SelectMany(x => x).ToArray());
        Assert.Equal(new long[] { 11, 12 }, wal.CommittedIds.OrderBy(x => x).ToArray());

        // 空闲期间投递泵应阻塞等待信号，而非持续空转
        var idleBefore = relay.PumpIterations;
        await Task.Delay(200);
        Assert.True(relay.PumpIterations - idleBefore < 5, "Idle pump must block on its signal instead of spinning.");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  M7：WAL 中部损坏跳过不截断；真正的撕裂尾仍被截断（保持 v1.3.1 撕裂尾语义）
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task M7_FileWalOutbox_MidFileCorruption_SkipsSlotWithoutTruncating_AndRelayReportsIt()
    {
        var dir = CreateTempDir("m7_midfile");
        var walPath = Path.Combine(dir, "outbox.wal");
        try
        {
            using (var wal = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                for (long id = 1; id <= 5; id++)
                {
                    wal.Append(MakeRec(id));
                }
            }

            CorruptByteAt(walPath, (1 * Rs) + 20); // 损坏第 2 条记录的载荷 -> CRC 失败
            Assert.Equal(5L * Rs, new FileInfo(walPath).Length);

            using (var reopened = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                Assert.False(reopened.HasUnrecoveredCorruptedTail);
                Assert.Equal(1, reopened.MidFileCorruptedRecordsSkipped);

                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(new long[] { 1, 3, 4, 5 }, recovered.Select(r => r.EventId).ToArray());
                Assert.Equal(1, reopened.MidFileCorruptedRecordsSkipped);
                Assert.Equal(5L * Rs, new FileInfo(walPath).Length); // 绝不截断后续有效记录

                reopened.Append(MakeRec(6));
                reopened.Flush();
            }

            using (var again = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                var deliveries = new ConcurrentQueue<long>();
                await using var relay = new WalOutboxRelay(
                    again,
                    (sceneId, batch, ct) =>
                    {
                        var ids = batch.Select(r => r.EventId).ToArray();
                        foreach (var id in ids) deliveries.Enqueue(id);
                        return ValueTask.FromResult(ids);
                    },
                    new WalOutboxRelayOptions { MaxEventsPerSecond = 0, InitialBackoffMs = 10 });

                relay.Start();
                Assert.Equal(1, relay.RecoveredMidFileCorruptedRecords);
                Assert.Equal(0, relay.RecoveredCorruptedTailRecords);
                Assert.Equal(5L, relay.TotalRecovered);
                Assert.True(await relay.DrainAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(new long[] { 1, 3, 4, 5, 6 }, deliveries.ToArray());
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void M7_FileWalOutbox_GenuineTornTail_IsStillTruncated_IncludingAfterMidFileCorruption()
    {
        var dir = CreateTempDir("m7_torn");
        try
        {
            // A. 末条完整 68 字节记录损坏且其后无任何有效记录 -> 视为撕裂尾截断
            var pathA = Path.Combine(dir, "a.wal");
            using (var wal = new FileWalOutbox(pathA, WalDurabilityMode.ProcessCrashSafe))
            {
                wal.Append(MakeRec(1));
                wal.Append(MakeRec(2));
                wal.Append(MakeRec(3));
            }
            CorruptByteAt(pathA, (2 * Rs) + 10);
            using (var wal = new FileWalOutbox(pathA, WalDurabilityMode.ProcessCrashSafe))
            {
                Assert.True(wal.HasUnrecoveredCorruptedTail);
                var recovered = wal.RecoverUncommitted(out var torn);
                Assert.Equal(1, torn);
                Assert.Equal(0, wal.MidFileCorruptedRecordsSkipped);
                Assert.Equal(new long[] { 1, 2 }, recovered.Select(r => r.EventId).ToArray());
            }
            Assert.Equal(2L * Rs, new FileInfo(pathA).Length);

            // B. 中部损坏 + 尾部半条撕裂：跳过中部坏槽位、仅截断尾部半条
            var pathB = Path.Combine(dir, "b.wal");
            using (var wal = new FileWalOutbox(pathB, WalDurabilityMode.ProcessCrashSafe))
            {
                for (long id = 1; id <= 4; id++)
                {
                    wal.Append(MakeRec(id));
                }
            }
            CorruptByteAt(pathB, (1 * Rs) + 30);
            AppendGarbage(pathB, 30);
            using (var wal = new FileWalOutbox(pathB, WalDurabilityMode.ProcessCrashSafe))
            {
                Assert.True(wal.HasUnrecoveredCorruptedTail);
                var recovered = wal.RecoverUncommitted(out var torn);
                Assert.Equal(1, torn);
                Assert.Equal(1, wal.MidFileCorruptedRecordsSkipped);
                Assert.Equal(new long[] { 1, 3, 4 }, recovered.Select(r => r.EventId).ToArray());
                Assert.False(wal.HasUnrecoveredCorruptedTail);
            }
            Assert.Equal(4L * Rs, new FileInfo(pathB).Length);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void M7_SegmentedWalOutbox_MidFileCorruption_SkipsSlotWithoutTruncating()
    {
        var dir = CreateTempDir("m7_segmented");
        try
        {
            using (var wal = new SegmentedWalOutbox(dir, filePrefix: "seg"))
            {
                for (long id = 1; id <= 5; id++)
                {
                    wal.Append(MakeRec(id));
                }
            }

            var segPath = Path.Combine(dir, "seg-000001.wal");
            CorruptByteAt(segPath, (2 * Rs) + 40); // 损坏第 3 条

            using (var wal = new SegmentedWalOutbox(dir, filePrefix: "seg"))
            {
                var recovered = wal.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(1, wal.MidFileCorruptedRecordsSkipped);
                Assert.Equal(new long[] { 1, 2, 4, 5 }, recovered.Select(r => r.EventId).ToArray());
            }

            Assert.Equal(5L * Rs, new FileInfo(segPath).Length);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  L-WAL1：存在未恢复撕裂尾时拒绝压缩，显式确认数据损失后方可压缩并清除标记
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void LWal1_FileWalOutbox_RefusesCompactionWithUnrecoveredTornTail_UntilDataLossAcknowledged()
    {
        var dir = CreateTempDir("lwal1");
        var walPath = Path.Combine(dir, "outbox.wal");
        try
        {
            using (var wal = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                wal.Append(MakeRec(1));
                wal.Append(MakeRec(2));
            }
            AppendGarbage(walPath, 19);

            using (var wal = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                Assert.True(wal.HasUnrecoveredCorruptedTail);
                Assert.Throws<InvalidOperationException>(() => wal.Compact(force: true));
                Assert.Throws<InvalidOperationException>(() => wal.Compact());
                Assert.True(wal.HasUnrecoveredCorruptedTail);
                Assert.Equal((2L * Rs) + 19, new FileInfo(walPath).Length);

                var reclaimed = wal.CompactDiscardingCorruptedTail();
                Assert.Equal(19L, reclaimed);
                Assert.False(wal.HasUnrecoveredCorruptedTail);
                Assert.Equal(2L * Rs, new FileInfo(walPath).Length);

                // 标记清除后 Append / MarkCommitted / Compact 均恢复正常
                wal.Append(MakeRec(3));
                wal.MarkCommitted(1);
                _ = wal.Compact(force: true);
                wal.Flush();
            }

            using (var reopened = new FileWalOutbox(walPath, WalDurabilityMode.ProcessCrashSafe))
            {
                var recovered = reopened.RecoverUncommitted(out var torn);
                Assert.Equal(0, torn);
                Assert.Equal(new long[] { 2, 3 }, recovered.Select(r => r.EventId).ToArray());
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  M6 + L-KCP1：输入 Pipe 背压期间仍持续处理对端 ACK；待排空标记驱动背压解除后的时钟续排
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task M6_LKcp1_KcpBackpressure_StillProcessesPeerAcks_AndTickDrainsPendingAfterBackpressureClears()
    {
        const uint conv = 0x1320_0001u;
        using var serverSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        serverSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        clientSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEp = (IPEndPoint)clientSock.LocalEndPoint!;

        var serverOpts = new TransportServerOptions { PipePauseWriterThreshold = 1024, PipeResumeWriterThreshold = 512 };
        var metrics = new TransportMetrics();
        var conn = CreateKcpConnection(1, serverSock, clientEp, conv, new KcpTransportOptions(), serverOpts, metrics);

        var clientOut = new ConcurrentQueue<byte[]>();
        using var client = new PixiuKcpEngine(conv, d => clientOut.Enqueue(d.ToArray()));
        client.SetMtu(1400);
        client.SetWindowSize(256, 256);
        client.ConfigureNoDelay(noDelay: true, noDelayLevel: 1, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: true);

        void PumpClientToServer()
        {
            while (clientOut.TryDequeue(out var d))
            {
                conn.InputDatagram(d);
            }
        }

        var recvBuf = new byte[2048];
        void PumpServerToClient()
        {
            while (clientSock.Available > 0)
            {
                var n = clientSock.Receive(recvBuf);
                if (n > 0)
                {
                    _ = client.Input(recvBuf.AsSpan(0, n));
                }
            }
        }

        static uint NowMs() => unchecked((uint)Environment.TickCount64);

        // 业务处理首包时卡住（不推进 Pipe 读取位置），模拟慢消费者持续占满输入 Pipe
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPackage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long receivedBytes = 0;
        var pumpTask = conn.RunPumpAsync<byte[], object>(
            new object(),
            new RawChunkFilter(),
            (_, pkg) =>
            {
                Interlocked.Add(ref receivedBytes, pkg.Length);
                firstPackage.TrySetResult();
                return new ValueTask(gate.Task);
            });

        try
        {
            // 1. 4000 字节 > 1024 暂停阈值 -> 输入 Pipe 触发背压
            Assert.Equal(0, client.Send(new byte[4000]));
            client.Flush(NowMs());
            PumpClientToServer();
            await firstPackage.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // 2. 背压期间继续到达的业务数据仍被注入 KCP，但滞留在引擎内并标记待排空（绝不整包丢弃）
            Assert.Equal(0, client.Send(new byte[2000]));
            client.Flush(NowMs());
            PumpClientToServer();
            Assert.True(conn.IsDrainPending, "Data arriving while backpressured must stay in KCP and mark a pending drain.");

            // 3. M6：背压期间服务端下行数据的 ACK 必须照常处理，未确认分段归零（否则重传至死链断线）
            await conn.SendAsync(new byte[3000]);
            Assert.True(conn.UnacknowledgedSendSegments > 0);
            for (var i = 0; i < 300 && conn.UnacknowledgedSendSegments > 0; i++)
            {
                await Task.Delay(10);
                PumpServerToClient();
                client.Flush(NowMs());
                PumpClientToServer();
            }

            Assert.Equal(0, conn.UnacknowledgedSendSegments);
            Assert.False(conn.IsClosed);
            Assert.True(conn.IsDrainPending, "Backpressure is still engaged; the pending drain must not be lost.");

            // 4. L-KCP1：仍处于背压时时钟驱动不得清除待排空标记
            conn.TickKcp(NowMs());
            Assert.True(conn.IsDrainPending);

            // 5. 放行慢消费者 -> 背压解除 -> 时钟续排引擎内滞留数据并清除标记
            gate.TrySetResult();
            for (var i = 0; i < 300 && (conn.IsDrainPending || Interlocked.Read(ref receivedBytes) < 6000); i++)
            {
                await Task.Delay(10);
                conn.TickKcp(NowMs());
            }

            Assert.False(conn.IsDrainPending);
            Assert.Equal(6000L, Interlocked.Read(ref receivedBytes));
        }
        finally
        {
            gate.TrySetResult();
            await conn.CloseAsync();
            try { await pumpTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            await conn.DisposeAsync();
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  L-KCP2：可配置的分段/字节双重发送积压上限，预估本次写入分段数，超限关闭且不计为发送成功
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void LKcp2_KcpTransportOptions_PendingSendCaps_DefaultScaleWithSendWindow()
    {
        var defaults = new KcpTransportOptions();
        Assert.Equal(0, defaults.MaxPendingSendSegments);
        Assert.Equal(0L, defaults.MaxPendingSendBytes);
        Assert.Equal(KcpPipeConnection.DefaultMaxPendingSendPackets, defaults.ResolveMaxPendingSendSegments());
        Assert.Equal(4096L * 1376, defaults.ResolveMaxPendingSendBytes(1376));

        var wide = new KcpTransportOptions { SendWindow = 1024 };
        Assert.Equal(16_384, wide.ResolveMaxPendingSendSegments());

        var explicitCaps = new KcpTransportOptions { MaxPendingSendSegments = 32, MaxPendingSendBytes = 50_000 };
        Assert.Equal(32, explicitCaps.ResolveMaxPendingSendSegments());
        Assert.Equal(50_000L, explicitCaps.ResolveMaxPendingSendBytes(1376));
    }

    [Fact]
    public async Task LKcp2_KcpSegmentAndByteCaps_AccountForWriteSize_CloseWithBackpressure_AndDoNotCountAsSent()
    {
        using var serverSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        serverSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var blackhole = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        blackhole.Bind(new IPEndPoint(IPAddress.Loopback, 0)); // 永不读取、永不回 ACK
        var remote = (IPEndPoint)blackhole.LocalEndPoint!;
        var serverOpts = new TransportServerOptions();

        // A. 分段上限 8：3 次 2000B 写入（各 2 段）累计 6 段；第 4 次 4000B 写入将新增 3 段 -> 6 + 3 > 8 必须拒绝
        var metricsA = new TransportMetrics();
        var connA = CreateKcpConnection(21, serverSock, remote, 0x1320_0021u, new KcpTransportOptions { MaxPendingSendSegments = 8 }, serverOpts, metricsA);
        Assert.Equal(8, connA.MaxPendingSendSegments);
        for (var i = 0; i < 3; i++)
        {
            await connA.SendAsync(new byte[2000]);
        }
        Assert.Equal(6, connA.UnacknowledgedSendSegments);
        Assert.Equal(3L, metricsA.TotalPacketsSent);

        await connA.SendAsync(new byte[4000]);
        Assert.True(connA.IsClosed);
        Assert.Equal(CloseReason.BackpressureExceeded, connA.CloseReason);
        Assert.Equal(3L, metricsA.TotalPacketsSent); // 溢出写入绝不计为发送成功
        await connA.DisposeAsync();

        // B. 单次超大写入：空积压时一次写入即超过分段上限也必须拒绝（旧实现先判后写会放行）
        var metricsB = new TransportMetrics();
        var connB = CreateKcpConnection(22, serverSock, remote, 0x1320_0022u, new KcpTransportOptions { MaxPendingSendSegments = 4 }, serverOpts, metricsB);
        await connB.SendAsync(new byte[6000]); // ceil(6000 / 1376) = 5 段 > 4
        Assert.True(connB.IsClosed);
        Assert.Equal(CloseReason.BackpressureExceeded, connB.CloseReason);
        Assert.Equal(0L, metricsB.TotalPacketsSent);
        await connB.DisposeAsync();

        // C. 字节上限 2500：两次 1000B 写入通过，第三次将达 3000B -> 拒绝
        var metricsC = new TransportMetrics();
        var connC = CreateKcpConnection(23, serverSock, remote, 0x1320_0023u, new KcpTransportOptions { MaxPendingSendBytes = 2500 }, serverOpts, metricsC);
        Assert.Equal(2500L, connC.MaxPendingSendBytes);
        await connC.SendAsync(new byte[1000]);
        await connC.SendAsync(new byte[1000]);
        Assert.False(connC.IsClosed);
        await connC.SendAsync(new byte[1000]);
        Assert.True(connC.IsClosed);
        Assert.Equal(CloseReason.BackpressureExceeded, connC.CloseReason);
        Assert.Equal(2L, metricsC.TotalPacketsSent);
        await connC.DisposeAsync();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  L-KCP3：分片时钟对单连接时钟异常及其隔离关闭（CloseUnderlying / 回调）抛出的异常完全隔离
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task LKcp3_KcpTickScheduler_IsolatesTickAndCloseCallbackFaults_OtherConnectionsKeepTicking()
    {
        using var serverSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        serverSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var metrics = new TransportMetrics();
        var serverOpts = new TransportServerOptions();

        var bad = CreateKcpConnection(31, serverSock, remote, 0x1320_0031u, new KcpTransportOptions(), serverOpts, metrics,
            onClosed: _ => throw new InvalidOperationException("close-callback-boom"));
        var good = CreateKcpConnection(32, serverSock, remote, 0x1320_0032u, new KcpTransportOptions(), serverOpts, metrics);

        await using var scheduler = new KcpTickScheduler(1, 100);
        var shard = new ConcurrentDictionary<long, KcpPipeConnection>();
        shard[bad.ConnectionId] = bad;
        shard[good.ConnectionId] = good;

        var goodTicks = 0;
        void Tick(KcpPipeConnection c, uint nowMs)
        {
            if (ReferenceEquals(c, bad))
            {
                throw new InvalidOperationException("tick-boom");
            }

            goodTicks++;
            c.TickKcp(nowMs);
        }

        var now = unchecked((uint)Environment.TickCount64);
        var ex = Record.Exception(() => scheduler.TickShard(shard, now, Tick));
        Assert.Null(ex);
        Assert.False(shard.ContainsKey(bad.ConnectionId));
        Assert.True(shard.ContainsKey(good.ConnectionId));
        Assert.True(bad.IsClosed);
        Assert.Equal(CloseReason.ProtocolError, bad.CloseReason);
        Assert.Equal(1L, scheduler.ConnectionTickFaults);
        Assert.Equal(1L, scheduler.ConnectionCloseFaults);
        Assert.Equal(1, goodTicks);

        // 下一轮同分片其余连接照常驱动
        Assert.Null(Record.Exception(() => scheduler.TickShard(shard, now + 10, Tick)));
        Assert.Equal(2, goodTicks);
        Assert.False(good.IsClosed);
        Assert.Equal(0L, scheduler.ShardLoopFaults);

        await good.DisposeAsync();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  L-RPC：DroppedMultiPlayerPushCount 仅统计真实的队列满载丢帧，同步/异步两条路径统一计数
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task LRpc_DroppedMultiPlayerPushCount_CountsOnlyQueueFullDrops_OnBothSyncAndAsyncPaths()
    {
        using var listenSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listenSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listenSocket.Listen(4);
        var ep = (IPEndPoint)listenSocket.LocalEndPoint!;

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            SendBufferSize = 4096,
        };
        var acceptTask = listenSocket.AcceptAsync();
        await clientSocket.ConnectAsync(ep);
        using var peerSocket = await acceptTask;
        peerSocket.ReceiveBufferSize = 4096; // 对端永不读取，迫使发送循环阻塞、有界队列满载

        await using var conn = new InternalRpcConnection(clientSocket, sendChannelCapacity: 16, sendTimeoutMs: 0);
        long[] targets = [1001, 1002, 1003];
        var payload = new byte[16 * 1024];

        // 1. 空目标列表与已取消令牌：返回 false 但绝不计为背压丢帧
        Assert.False(conn.TrySendMultiPlayerPush(5001, 1, 7, ReadOnlySpan<long>.Empty, payload));
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Assert.False(conn.TrySendMultiPlayerPush(5001, 2, 7, targets, payload, cancelled.Token));
            await conn.SendMultiPlayerPushAsync(5001, 3, 7, targets, payload, cancelled.Token);
        }
        await conn.SendMultiPlayerPushAsync(5001, 4, 7, ReadOnlySpan<long>.Empty, payload);
        Assert.Equal(0L, conn.DroppedMultiPlayerPushCount);

        // 2. 同步路径：队列满载丢帧必须精确计数（旧实现同步路径从不计数）
        var syncDrops = 0;
        for (var i = 0; i < 600; i++)
        {
            if (!conn.TrySendMultiPlayerPush(5001, (uint)(100 + i), 7, targets, payload))
            {
                syncDrops++;
            }
        }
        Assert.True(syncDrops > 0, "Bounded send queue never filled up; test precondition failed.");
        Assert.Equal(syncDrops, conn.DroppedMultiPlayerPushCount);

        // 3. 异步路径：同样由同一处计数且每次丢帧仅计 1 次（不重复累加）
        var framesDroppedBefore = conn.FramesDropped;
        var multiBefore = conn.DroppedMultiPlayerPushCount;
        for (var i = 0; i < 64; i++)
        {
            await conn.SendMultiPlayerPushAsync(5001, (uint)(900 + i), 7, targets, payload);
        }
        var framesDroppedDelta = conn.FramesDropped - framesDroppedBefore;
        Assert.True(framesDroppedDelta > 0, "Expected async multi-player pushes to drop while send queue is full.");
        Assert.Equal(framesDroppedDelta, conn.DroppedMultiPlayerPushCount - multiBefore);

        // 4. 单播帧满载丢弃不计入组播计数
        var multiBeforeSingle = conn.DroppedMultiPlayerPushCount;
        var singleDropped = false;
        for (var i = 0; i < 64; i++)
        {
            if (!conn.TrySendFrame(InternalFrameKind.PushSinglePlayer, 3001, 0, 1, 7, payload))
            {
                singleDropped = true;
                break;
            }
        }
        Assert.True(singleDropped, "Expected at least one unicast push to drop while send queue is full.");
        Assert.Equal(multiBeforeSingle, conn.DroppedMultiPlayerPushCount);

        // 5. 连接关闭后的发送失败不计为背压丢帧
        conn.Close();
        var multiBeforeClose = conn.DroppedMultiPlayerPushCount;
        Assert.False(conn.TrySendMultiPlayerPush(5001, 999, 7, targets, payload));
        await conn.SendMultiPlayerPushAsync(5001, 1000, 7, targets, payload);
        Assert.Equal(multiBeforeClose, conn.DroppedMultiPlayerPushCount);
    }

    [Fact]
    public void H133_SegmentedWalOutbox_TornTail_BlocksAppendUntilRecovered()
    {
        var dir = CreateTempDir("h133-seg-torn");
        try
        {
            var segPath = Path.Combine(dir, "wal-000001.wal");
            using (var wal = new SegmentedWalOutbox(dir, WalDurabilityMode.ProcessCrashSafe, "wal", Rs * 4))
            {
                wal.Append(MakeRec(1));
            }

            using (var stream = new FileStream(segPath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(new byte[7]);
            }

            using (var wal = new SegmentedWalOutbox(dir, WalDurabilityMode.ProcessCrashSafe, "wal", Rs * 4))
            {
                Assert.True(wal.HasUnrecoveredCorruptedTail);
                Assert.Throws<InvalidOperationException>(() => wal.Append(MakeRec(2)));
                Assert.Throws<InvalidOperationException>(() => wal.Compact(force: true));

                var recovered = wal.RecoverUncommitted(out var tornTailRecords);
                Assert.Equal(1, tornTailRecords);
                Assert.Single(recovered);
                Assert.False(wal.HasUnrecoveredCorruptedTail);

                wal.Append(MakeRec(2));
                Assert.Equal(2, wal.PendingUncommittedCount);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void H134_CompactDiscardingCorruptedTail_RequiresAcknowledgedCorruption()
    {
        var dir = CreateTempDir("h134-compact-guard");
        try
        {
            using var wal = new FileWalOutbox(Path.Combine(dir, "outbox.wal"), WalDurabilityMode.ProcessCrashSafe);
            Assert.Throws<InvalidOperationException>(() => wal.CompactDiscardingCorruptedTail());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void H134_FastLruCache_HugeTtl_DoesNotBecomeNoExpiry()
    {
        long now = 100_000;
        var cache = new FastLruCache<int, int>(16, TimeSpan.MaxValue, tickProvider: () => now);
        cache.Set(1, 42);
        Assert.True(cache.TryGet(1, out var value));
        Assert.Equal(42, value);
    }

    [Fact]
    public void H134_CronExpression_AtYear9999_DoesNotThrow()
    {
        var cron = CronExpression.Parse("0 0 1 1 *");
        var after = new DateTimeOffset(9999, 12, 31, 23, 59, 58, TimeSpan.Zero);
        Assert.False(cron.TryGetNextOccurrence(after, TimeSpan.Zero, out _));
    }

    [Fact]
    public void H134_ConsistentHashRing_HugeWeight_FailsFast()
    {
        var ring = new ConsistentHashRing<string>(virtualNodesPerUnitWeight: 150);
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.AddNode("oversized", "node", int.MaxValue));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  测试辅助
    // ═══════════════════════════════════════════════════════════════════════════

    private static WalOutboxRecord MakeRec(long id, long sceneId = 7) =>
        new(id, 1, sceneId, 1_000 + id, 1, 100 + id, 2, 200 + id, 10, id * 10);

    private static KcpPipeConnection CreateKcpConnection(
        long connectionId,
        Socket socket,
        IPEndPoint remote,
        uint conv,
        KcpTransportOptions kcpOptions,
        TransportServerOptions serverOptions,
        TransportMetrics metrics,
        Action<KcpPipeConnection>? onClosed = null) =>
        new(
            connectionId,
            socket,
            EndpointKey.FromEndPoint(remote),
            remote.Serialize(),
            conv,
            kcpOptions,
            onClosed ?? (static _ => { }),
            serverOptions,
            metrics,
            NullLogger.Instance);

    private static string CreateTempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pixiu-h132-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结果
        }
    }

    private static void CorruptByteAt(string path, long offset)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = offset;
        var b = fs.ReadByte();
        fs.Position = offset;
        fs.WriteByte((byte)(b ^ 0x5A));
    }

    private static void AppendGarbage(string path, int length)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var garbage = new byte[length];
        for (var i = 0; i < garbage.Length; i++)
        {
            garbage[i] = (byte)(0xA5 ^ i);
        }
        fs.Write(garbage);
    }

    /// <summary>直接把 Pipe 中当前全部可读字节作为一个数据包产出的透传过滤器。</summary>
    private sealed class RawChunkFilter : IPipelineFilter<byte[]>
    {
        public object? Context { get; set; }

        public byte[]? Filter(ref SequenceReader<byte> reader)
        {
            if (reader.Remaining == 0)
            {
                return null;
            }

            var chunk = new byte[(int)reader.Remaining];
            _ = reader.TryCopyTo(chunk);
            reader.Advance(chunk.Length);
            return chunk;
        }

        public void Reset()
        {
        }
    }

    /// <summary>支持按需注入 Flush / MarkCommitted 异常的内存 WAL 发件箱。</summary>
    private sealed class FaultInjectingWal : IWalOutbox
    {
        private readonly Lock _lock = new();
        private readonly List<WalOutboxRecord> _order = [];
        private readonly HashSet<long> _uncommitted = [];
        private readonly List<long> _committed = [];
        private long _appended;
        private long _committedCount;

        public WalDurabilityMode DurabilityMode { get; init; } = WalDurabilityMode.ProcessCrashSafe;

        public volatile bool FailFlush;

        public long FailMarkCommittedOnceForEventId = -1;

        public long AppendedCount => Volatile.Read(ref _appended);

        public long CommittedCount => Volatile.Read(ref _committedCount);

        public int PendingUncommittedCount
        {
            get { lock (_lock) return _uncommitted.Count; }
        }

        public long[] CommittedIds
        {
            get { lock (_lock) return _committed.ToArray(); }
        }

        public void Append(in WalOutboxRecord rec)
        {
            lock (_lock)
            {
                _order.Add(rec);
                _uncommitted.Add(rec.EventId);
                _appended++;
            }
        }

        public void MarkCommitted(long eventId)
        {
            lock (_lock)
            {
                if (FailMarkCommittedOnceForEventId == eventId)
                {
                    FailMarkCommittedOnceForEventId = -1;
                    throw new IOException("Injected MarkCommitted failure (disk full).");
                }

                _uncommitted.Remove(eventId);
                _committed.Add(eventId);
                _committedCount++;
            }
        }

        public void Flush(bool flushToDisk = false)
        {
            if (flushToDisk && FailFlush)
            {
                throw new IOException("Injected fsync failure.");
            }
        }

        public List<WalOutboxRecord> RecoverUncommitted(out int corruptedTailRecordsIgnored)
        {
            corruptedTailRecordsIgnored = 0;
            lock (_lock)
            {
                return _order.Where(r => _uncommitted.Contains(r.EventId)).ToList();
            }
        }

        public long Compact(bool force = false) => 0;

        public void Dispose()
        {
        }
    }
}
