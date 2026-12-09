using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Pixiu.Outer.Abstractions;
using Pixiu.Persistence;
using Xunit;

namespace Pixiu.Tests.Persistence;

public sealed class WalDurabilityAndTransactionalInboxTests
{
    [Fact]
    public async Task WalOutbox_RealChildProcessKill_ZeroUserSpaceBufferLoss_InDefaultProcessCrashSafeMode()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pixiu_wal_kill9_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var fileWalPath = Path.Combine(tempRoot, "single.wal");
            var segWalDir = Path.Combine(tempRoot, "segments");
            var childDllPath = Path.Combine(tempRoot, "WalKill9Child.dll");

            // 动态编译一个真实独立子进程可执行程序：在默认 ProcessCrashSafe (fsyncOnWrite: false) 下
            // 连续写入 555 条记录（37,740 B，故意不对齐 16KB 缓冲边界），不调用 Dispose/Flush 直接执行 OS 级 Process.Kill()！
            CompileKillChildExecutable(childDllPath);

            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(childDllPath);
            psi.ArgumentList.Add(fileWalPath);
            psi.ArgumentList.Add(segWalDir);
            psi.ArgumentList.Add("555");

            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            await proc!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

            // 确认子进程确实是被非零强杀终止，未走任何优雅退出或 Dispose
            Assert.NotEqual(0, proc.ExitCode);

            // 父进程重新打开单文件 WAL 与分段 WAL：验证 555 条记录 100% 存活在 OS 页缓存并完整恢复，0 条驻留用户态丢失！
            using (var reopenedSingle = new FileWalOutbox(fileWalPath, WalDurabilityMode.ProcessCrashSafe))
            {
                var recoveredSingle = reopenedSingle.RecoverUncommitted(out var corruptedSingle);
                Assert.Equal(0, corruptedSingle);
                Assert.Equal(555, recoveredSingle.Count);
                Assert.Equal(1L, recoveredSingle[0].EventId);
                Assert.Equal(555L, recoveredSingle[^1].EventId);
            }

            using (var reopenedSeg = new SegmentedWalOutbox(segWalDir, WalDurabilityMode.ProcessCrashSafe, segmentMaxBytes: 68 * 120))
            {
                var recoveredSeg = reopenedSeg.RecoverUncommitted(out var corruptedSeg);
                Assert.Equal(0, corruptedSeg);
                Assert.Equal(555, recoveredSeg.Count);
                Assert.Equal(1L, recoveredSeg[0].EventId);
                Assert.Equal(555L, recoveredSeg[^1].EventId);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WalDurabilityMatrix_TornTailPowerCutInjection_GroupCommitRelay_AndCompactionRecovery()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pixiu_wal_power_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var walPath = Path.Combine(tempRoot, "powercut.wal");

            // 1. 写入 10 条 FsyncEveryWrite 记录，确认已提交前 4 条
            using (var wal = new FileWalOutbox(walPath, WalDurabilityMode.FsyncEveryWrite))
            {
                Assert.Equal(WalDurabilityMode.FsyncEveryWrite, wal.DurabilityMode);
                for (var i = 1; i <= 10; i++)
                {
                    wal.Append(new WalOutboxRecord(i, 1, 100, 1700000000000L + i, 1, 9001, 2, 1, 100, i));
                }
                for (var i = 1; i <= 4; i++)
                {
                    wal.MarkCommitted(i);
                }
            }

            // 2. 注入模拟断电事故：
            //    (a) 遗留上次压缩未完成重命名的孤儿 .tmp 半成品文件；
            //    (b) 在主 WAL 文件尾部追加 37 字节半写撕裂记录（Torn Write）
            await File.WriteAllBytesAsync(walPath + ".tmp", [0x41, 0x58, 0x00, 0x01, 0x02]);
            await using (var raw = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                var torn = new byte[37];
                torn[0] = 0x41;
                torn[1] = 0x58;
                torn[2] = 0xDE;
                torn[3] = 0xAD;
                await raw.WriteAsync(torn);
                await raw.FlushAsync();
            }

            // 3. 重启恢复：自动清理孤儿 .tmp、检测并截断 1 条尾部撕裂记录，精确恢复事件 5..10，随后原子压缩回收空间
            var deliveredIds = new List<long>();
            using var groupWal = new FileWalOutbox(walPath, WalDurabilityMode.GroupCommit);
            Assert.False(File.Exists(walPath + ".tmp"));

            await using (var relay = new WalOutboxRelay(
                             groupWal,
                             (_, batch, _) =>
                             {
                                 var acks = new long[batch.Count];
                                 for (var i = 0; i < batch.Count; i++)
                                 {
                                     acks[i] = batch[i].EventId;
                                     lock (deliveredIds) deliveredIds.Add(batch[i].EventId);
                                 }
                                 return ValueTask.FromResult(acks);
                             },
                             new WalOutboxRelayOptions { MaxBatchSize = 4, MaxEventsPerSecond = 0 }))
            {
                relay.Start();
                Assert.Equal(1, relay.RecoveredCorruptedTailRecords);
                Assert.Equal(6L, relay.TotalRecovered);

                // 再通过 GroupCommit 模式新增 2 条事件
                relay.Publish(new WalOutboxRecord(11, 1, 100, 1700000000011L, 1, 9001, 2, 1, 100, 11));
                relay.Publish(new WalOutboxRecord(12, 1, 100, 1700000000012L, 1, 9001, 2, 1, 100, 12));

                var drained = await relay.DrainAsync(TimeSpan.FromSeconds(5));
                Assert.True(drained);
            }

            Assert.Equal([5L, 6L, 7L, 8L, 9L, 10L, 11L, 12L], deliveredIds);
            Assert.Equal(0, groupWal.PendingUncommittedCount);
            var reclaimed = groupWal.Compact(force: true);
            Assert.True(reclaimed > 0);
            Assert.Equal(0L, new FileInfo(walPath).Length);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TransactionalAssetSafety_SqliteEndToEnd_DuplicateDelivery_Restart_L1Overflow_AndAtomicRollback()
    {
        // SQL 方言与防注入标识符校验
        Assert.Throws<ArgumentException>(() =>
            new AdoNetTransactionalInbox(new AdoNetTransactionalInboxOptions { TableName = "bad_table; DROP TABLE users;" }));

        var pgInbox = new AdoNetTransactionalInbox(new AdoNetTransactionalInboxOptions { Dialect = SqlInboxDialect.PostgreSql });
        Assert.Contains("ON CONFLICT (event_id) DO NOTHING", pgInbox.ClaimInsertSql, StringComparison.Ordinal);

        var tempDir = Path.Combine(Path.GetTempPath(), $"pixiu_sqlite_inbox_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "assets.db");
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        try
        {
            // 初始化真实 SQLite 业务资产表 (player_wallets)
            await using (var initConn = new SqliteConnection(connString))
            {
                await initConn.OpenAsync();
                await using var cmd = initConn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE player_wallets (
                        role_id INTEGER NOT NULL PRIMARY KEY,
                        gold INTEGER NOT NULL
                    );
                    INSERT INTO player_wallets (role_id, gold) VALUES (10001, 0);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var throwTransientFaultOnEvent9999 = true;

            DelegateAdoNetSettlementProcessor CreateProcessorInstance() =>
                new(
                    connectionFactory: _ => ValueTask.FromResult<DbConnection>(new SqliteConnection(connString)),
                    applyAssetMutationAsync: async (evt, _, conn, tx, ct) =>
                    {
                        if (evt.EventId == 9999 && throwTransientFaultOnEvent9999)
                        {
                            throw new InvalidOperationException("Simulated mid-transaction downstream error after inbox insert!");
                        }

                        await using var updateCmd = conn.CreateCommand();
                        updateCmd.Transaction = tx;
                        updateCmd.CommandText = "UPDATE player_wallets SET gold = gold + @delta WHERE role_id = @role;";
                        var pDelta = updateCmd.CreateParameter();
                        pDelta.ParameterName = "@delta";
                        pDelta.Value = evt.Param2;
                        updateCmd.Parameters.Add(pDelta);

                        var pRole = updateCmd.CreateParameter();
                        pRole.ParameterName = "@role";
                        pRole.Value = evt.ActorId;
                        updateCmd.Parameters.Add(pRole);

                        await updateCmd.ExecuteNonQueryAsync(ct);
                    },
                    new AdoNetTransactionalInboxOptions
                    {
                        Dialect = SqlInboxDialect.Sqlite,
                        TableName = "pixiu_settlement_inbox",
                        L1CacheCapacity = 64, // 刻意设为最小 64 容量以便确定性测试 FIFO 窗口溢出重放
                    });

            var proc1 = CreateProcessorInstance();
            await proc1.EnsureSchemaAsync();

            // 路径 1：首次投递事件 1..10（每笔 +100 金币 = 1,000）+ 原样重复投递两轮
            for (var round = 0; round < 3; round++)
            {
                for (var id = 1; id <= 10; id++)
                {
                    var ok = await proc1.ProcessAsync(
                        new SettlementEventDto(id, 1, 1, 1700000000000L + id, 1, 10001, 0, 0, 1, 100),
                        isActorOnline: true,
                        CancellationToken.None);
                    Assert.True(ok);
                }
            }

            Assert.Equal(10L, proc1.Inbox.AppliedCount);
            Assert.Equal(20L, proc1.Inbox.L1DuplicateHits);
            Assert.Equal(0L, proc1.Inbox.DatabaseDuplicateHits);
            Assert.Equal(1_000L, await QueryPlayerGoldAsync(connString, 10001));

            // 路径 2：模拟 Grain 失活 / Silo 进程重启（彻底丢弃 proc1 及其内存 IdempotencyLedger，新建冷缓存 proc2）
            var proc2 = CreateProcessorInstance();
            for (var id = 1; id <= 15; id++)
            {
                var ok = await proc2.ProcessAsync(
                    new SettlementEventDto(id, 1, 1, 1700000000000L + id, 1, 10001, 0, 0, 1, 100),
                    isActorOnline: false,
                    CancellationToken.None);
                Assert.True(ok);
            }

            // 事件 1..10 穿透空的 L1 后被 SQLite 主键唯一约束精准拦截，仅 11..15 入账 (+500 -> 1,500)
            Assert.Equal(5L, proc2.Inbox.AppliedCount);
            Assert.Equal(10L, proc2.Inbox.DatabaseDuplicateHits);
            Assert.Equal(1_500L, await QueryPlayerGoldAsync(connString, 10001));

            // 路径 3：连续消费 120 条新事件 (16..135，每笔 +10 = +1,200 -> 2,700)，彻底挤爆 64 容量的 L1 环形缓存，
            // 随后重放已被 L1 淘汰的最早历史事件 1..20 -> L2 数据库唯一约束再次实现 0 双入账！
            for (var id = 16; id <= 135; id++)
            {
                Assert.True(await proc2.ProcessAsync(
                    new SettlementEventDto(id, 1, 1, 1700000000000L + id, 1, 10001, 0, 0, 1, 10),
                    CancellationToken.None));
            }
            Assert.Equal(2_700L, await QueryPlayerGoldAsync(connString, 10001));

            var dbDupBeforeOverflowReplay = proc2.Inbox.DatabaseDuplicateHits;
            for (var id = 1; id <= 20; id++)
            {
                Assert.True(await proc2.ProcessAsync(
                    new SettlementEventDto(id, 1, 1, 1700000000000L + id, 1, 10001, 0, 0, 1, 99999),
                    CancellationToken.None));
            }
            Assert.Equal(dbDupBeforeOverflowReplay + 20, proc2.Inbox.DatabaseDuplicateHits);
            Assert.Equal(2_700L, await QueryPlayerGoldAsync(connString, 10001));

            // 路径 4：业务资产更新中途抛异常时，已插入的 pixiu_settlement_inbox 记录必须随同一本地事务原子回滚，
            // 故障恢复后重试同一 EventId=9999 能够正常完成首次且唯一一次 +500 入账 (-> 3,200)！
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await proc2.ProcessAsync(
                    new SettlementEventDto(9999, 1, 1, 1700000009999L, 1, 10001, 0, 0, 1, 500),
                    CancellationToken.None));
            Assert.Equal(1L, proc2.Inbox.RollbackCount);
            Assert.Equal(2_700L, await QueryPlayerGoldAsync(connString, 10001));

            throwTransientFaultOnEvent9999 = false;
            Assert.True(await proc2.ProcessAsync(
                new SettlementEventDto(9999, 1, 1, 1700000009999L, 1, 10001, 0, 0, 1, 500),
                CancellationToken.None));
            Assert.Equal(3_200L, await QueryPlayerGoldAsync(connString, 10001));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<long> QueryPlayerGoldAsync(string connString, long roleId)
    {
        await using var conn = new SqliteConnection(connString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT gold FROM player_wallets WHERE role_id = @id;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@id";
        p.Value = roleId;
        cmd.Parameters.Add(p);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static void CompileKillChildExecutable(string outputDllPath)
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using Pixiu.Persistence;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    var singlePath = args[0];
                    var segDir = args[1];
                    var count = int.Parse(args[2]);

                    var single = new FileWalOutbox(singlePath, WalDurabilityMode.ProcessCrashSafe);
                    var seg = new SegmentedWalOutbox(segDir, WalDurabilityMode.ProcessCrashSafe, segmentMaxBytes: 68 * 120);

                    for (var i = 1; i <= count; i++)
                    {
                        var rec = new WalOutboxRecord(i, 1, 77, 1750000000000L + i, 1, 8001, 2, 100, 10, i);
                        single.Append(in rec);
                        seg.Append(in rec);
                    }

                    // 不调用 Flush、不调用 Dispose，直接由操作系统立即强杀当前进程（模拟 Linux kill -9 / Windows TerminateProcess）
                    Process.GetCurrentProcess().Kill();
                }
            }
            """;

        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? [];
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Runtime.dll",
            "System.Private.CoreLib.dll",
            "System.ComponentModel.Primitives.dll",
            "System.Diagnostics.Process.dll",
            "System.Console.dll",
            "netstandard.dll",
        };

        var refs = new List<MetadataReference>();
        foreach (var p in trusted)
        {
            if (needed.Contains(Path.GetFileName(p)))
            {
                refs.Add(MetadataReference.CreateFromFile(p));
            }
        }

        var coreAsmPath = typeof(FileWalOutbox).GetTypeInfo().Assembly.Location;
        refs.Add(MetadataReference.CreateFromFile(coreAsmPath));

        var comp = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(outputDllPath),
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));

        var emitRes = comp.Emit(outputDllPath);
        if (!emitRes.Success)
        {
            var errMsg = string.Join(Environment.NewLine, emitRes.Diagnostics);
            throw new InvalidOperationException($"Failed to compile WalKill9Child helper:{Environment.NewLine}{errMsg}");
        }

        // 复制 Pixiu.Core.dll 及其依赖和生成 .runtimeconfig.json 以便独立子进程直接 dotnet exec 启动
        var outDir = Path.GetDirectoryName(outputDllPath)!;
        var baseDir = AppContext.BaseDirectory;
        foreach (var dll in Directory.EnumerateFiles(baseDir, "*.dll"))
        {
            var fileName = Path.GetFileName(dll);
            if (fileName.StartsWith("Pixiu.Core", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("System.IO.Hashing", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Microsoft.Extensions.Logging", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(dll, Path.Combine(outDir, fileName), overwrite: true);
            }
        }

        var tfmVersion = Environment.Version.Major >= 11 ? "11.0.0" : "10.0.0";
        var tfmName = Environment.Version.Major >= 11 ? "net11.0" : "net10.0";
        var runtimeConfigJson = $$"""
            {
              "runtimeOptions": {
                "tfm": "{{tfmName}}",
                "rollForward": "LatestMinor",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{tfmVersion}}"
                }
              }
            }
            """;
        File.WriteAllText(
            Path.ChangeExtension(outputDllPath, ".runtimeconfig.json"),
            runtimeConfigJson);
    }
}
