using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;

namespace Pixiu.Persistence;

/// <summary>
/// 关系型数据库幂等收件箱（Transactional Inbox）的 SQL 方言枚举。
/// </summary>
public enum SqlInboxDialect : byte
{
    /// <summary>PostgreSQL（使用 <c>INSERT INTO ... ON CONFLICT (event_id) DO NOTHING</c>）。</summary>
    PostgreSql = 0,

    /// <summary>SQLite（使用 <c>INSERT OR IGNORE INTO ...</c>）。</summary>
    Sqlite = 1,

    /// <summary>MySQL / MariaDB / TiDB（使用 <c>INSERT IGNORE INTO ...</c>）。</summary>
    MySql = 2,

    /// <summary>SQL Server（使用 <c>UPDLOCK, HOLDLOCK</c> 原子条件插入）。</summary>
    SqlServer = 3,
}

/// <summary>
/// 单次数据库事务幂等消费的执行结果分类。
/// </summary>
public enum TransactionalInboxOutcome : byte
{
    /// <summary>首次消费成功：唯一约束写入与业务资产变更已在同一数据库本地事务中原子提交。</summary>
    AppliedFirstTime = 1,

    /// <summary>被 L1 进程内有界热缓存（<see cref="IdempotencyLedger"/>）直接命中跳过，零数据库往返。</summary>
    DuplicateSkippedByL1Cache = 2,

    /// <summary>L1 未命中（如进程/Grain 重启或超出环形淘汰窗口），但被 L2 数据库唯一约束（<c>ON CONFLICT DO NOTHING</c>）精准拦截跳过，零重复入账。</summary>
    DuplicateSkippedByDatabaseConstraint = 3,
}

/// <summary>
/// <see cref="AdoNetTransactionalInbox"/> 的方言、表名与 L1 热缓存配置。
/// </summary>
public sealed class AdoNetTransactionalInboxOptions
{
    /// <summary>目标关系型数据库 SQL 方言（默认 <see cref="SqlInboxDialect.PostgreSql"/>）。</summary>
    public SqlInboxDialect Dialect { get; init; } = SqlInboxDialect.PostgreSql;

    /// <summary>幂等去重收件箱表名（仅允许字母、数字、下划线与单个 Schema 点号，默认 <c>pixiu_settlement_inbox</c>）。</summary>
    public string TableName { get; init; } = "pixiu_settlement_inbox";

    /// <summary>可选的内置 L1 内存热缓存容量（默认 65,536；设为 <c>&lt;= 0</c> 可禁用内部 L1，例如当外层 <c>SettlementConsumerGrain</c> 已持有 L1 时）。</summary>
    public int L1CacheCapacity { get; init; } = 65_536;

    /// <summary>开启本地数据库事务时使用的隔离级别（默认 <see cref="IsolationLevel.ReadCommitted"/>）。</summary>
    public IsolationLevel IsolationLevel { get; init; } = IsolationLevel.ReadCommitted;
}

/// <summary>
/// 基于 BCL <see cref="System.Data.Common"/>（零第三方依赖、100% NativeAOT 兼容）的 L1 + L2 数据库本地事务精确一次（Exact-Once）结算收件箱引擎。
/// </summary>
/// <remarks>
/// <para>
/// 完整实现“<b>L1 内存有界热缓存 + L2 数据库唯一约束与业务资产同事务原子提交</b>”的两级资产安全契约：
/// </para>
/// <list type="number">
///   <item><description><b>路径 1（短期重试投递）</b>：命中 L1 <see cref="IdempotencyLedger"/>，零 DB 开销直接确认已处理；</description></item>
///   <item><description><b>路径 2（进程/Grain 重启导致 L1 清空）</b>：在同一 <see cref="DbTransaction"/> 内先行执行 <c>INSERT ... ON CONFLICT (event_id) DO NOTHING</c>，受影响行数为 <c>0</c> 时跳过业务资产变更并回填 L1；</description></item>
///   <item><description><b>路径 3（海量事件溢出 L1 FIFO 环形容量窗口后的历史重放）</b>：同样由数据库主键唯一约束兜底拦截；若业务资产更新中途抛异常，收件箱插入与资产变更随同一本地事务整体回滚，下次重试可安全重入。</description></item>
/// </list>
/// </remarks>
public sealed partial class AdoNetTransactionalInbox
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeTableIdentifierRegex();

    private readonly SqlInboxDialect _dialect;
    private readonly string _tableName;
    private readonly IsolationLevel _isolationLevel;
    private readonly IdempotencyLedger? _l1Cache;
    private readonly string _claimInsertSql;
    private readonly string _createTableSql;

    private long _appliedCount;
    private long _l1DuplicateHits;
    private long _dbDuplicateHits;
    private long _rollbackCount;

    /// <summary>首次入账并成功提交本地数据库事务的累计事件条数。</summary>
    public long AppliedCount => Volatile.Read(ref _appliedCount);

    /// <summary>由 L1 内存热缓存直接拦截跳过的重复事件累计条数。</summary>
    public long L1DuplicateHits => Volatile.Read(ref _l1DuplicateHits);

    /// <summary>穿透 L1（如重启或容量溢出）后由 L2 数据库唯一约束精准拦截的重复事件累计条数。</summary>
    public long DatabaseDuplicateHits => Volatile.Read(ref _dbDuplicateHits);

    /// <summary>因业务资产更新或数据库异常触发整笔本地事务回滚的累计次数。</summary>
    public long RollbackCount => Volatile.Read(ref _rollbackCount);

    /// <summary>获取当前配置的幂等插入 SQL 语句。</summary>
    public string ClaimInsertSql => _claimInsertSql;

    /// <summary>获取当前配置的建表 DDL 语句。</summary>
    public string CreateTableSql => _createTableSql;

    /// <summary>
    /// 初始化数据库本地事务幂等收件箱。
    /// </summary>
    public AdoNetTransactionalInbox(AdoNetTransactionalInboxOptions? options = null)
    {
        var opts = options ?? new AdoNetTransactionalInboxOptions();
        if (string.IsNullOrWhiteSpace(opts.TableName) || !SafeTableIdentifierRegex().IsMatch(opts.TableName))
        {
            throw new ArgumentException($"Invalid SQL table identifier '{opts.TableName}'.", nameof(options));
        }

        _dialect = opts.Dialect;
        _tableName = opts.TableName;
        _isolationLevel = opts.IsolationLevel;
        _l1Cache = opts.L1CacheCapacity > 0 ? new IdempotencyLedger(opts.L1CacheCapacity) : null;
        _claimInsertSql = BuildClaimInsertSql(_dialect, _tableName);
        _createTableSql = BuildCreateTableSql(_dialect, _tableName);
    }

    /// <summary>
    /// 在目标数据库上幂等创建收件箱去重表（主键 <c>event_id</c>）。
    /// </summary>
    public async ValueTask EnsureSchemaAsync(DbConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = _createTableSql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 在单个本地数据库事务中原子执行“<c>EventId</c> 唯一约束抢占 + 业务资产入账变更”。
    /// </summary>
    /// <param name="record">待消费的 WAL 结算记录。</param>
    /// <param name="connectionFactory">创建或借用 <see cref="DbConnection"/> 的工厂委托（本方法执行完毕后会自动 <c>await using</c> 释放该连接）。</param>
    /// <param name="applyBusinessMutationAsync">在同一 <see cref="DbConnection"/> 与 <see cref="DbTransaction"/> 内执行玩家货币、背包或邮件变更的业务委托。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>指示本次是首次应用、命中 L1 跳过还是命中 L2 数据库唯一约束跳过的分类结果。</returns>
    public async ValueTask<TransactionalInboxOutcome> ExecuteExactOnceAsync(
        WalOutboxRecord record,
        Func<CancellationToken, ValueTask<DbConnection>> connectionFactory,
        Func<DbConnection, DbTransaction, CancellationToken, ValueTask> applyBusinessMutationAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(applyBusinessMutationAsync);

        if (_l1Cache is not null && _l1Cache.HasProcessed(record.EventId))
        {
            Interlocked.Increment(ref _l1DuplicateHits);
            return TransactionalInboxOutcome.DuplicateSkippedByL1Cache;
        }

        await using var conn = await connectionFactory(ct).ConfigureAwait(false);
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
        }

        await using var tx = await conn.BeginTransactionAsync(_isolationLevel, ct).ConfigureAwait(false);
        try
        {
            int claimedRows;
            await using (var claimCmd = conn.CreateCommand())
            {
                claimCmd.Transaction = tx;
                claimCmd.CommandText = _claimInsertSql;
                AddParam(claimCmd, "@event_id", DbType.Int64, record.EventId);
                AddParam(claimCmd, "@kind", DbType.Int16, (short)record.Kind);
                AddParam(claimCmd, "@scene_id", DbType.Int64, record.SceneId);
                AddParam(claimCmd, "@actor_id", DbType.Int64, record.ActorId);
                AddParam(claimCmd, "@processed_unix_ms", DbType.Int64, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                claimedRows = await claimCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (claimedRows == 0)
            {
                // L2 数据库唯一约束命中：该事件此前已完成落库（例如 Grain 重启或超出 L1 环形容量后的重放）
                await tx.CommitAsync(ct).ConfigureAwait(false);
                _l1Cache?.TryMarkProcessed(record.EventId);
                Interlocked.Increment(ref _dbDuplicateHits);
                return TransactionalInboxOutcome.DuplicateSkippedByDatabaseConstraint;
            }

            // 首次消费：在同一个本地数据库事务中执行业务侧资产/道具入账
            await applyBusinessMutationAsync(conn, tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            _l1Cache?.TryMarkProcessed(record.EventId);
            Interlocked.Increment(ref _appliedCount);
            return TransactionalInboxOutcome.AppliedFirstTime;
        }
        catch
        {
            Interlocked.Increment(ref _rollbackCount);
            try
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
            throw;
        }
    }

    private static void AddParam(DbCommand cmd, string name, DbType dbType, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = dbType;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static string BuildClaimInsertSql(SqlInboxDialect dialect, string table) => dialect switch
    {
        SqlInboxDialect.PostgreSql =>
            $"INSERT INTO {table} (event_id, kind, scene_id, actor_id, processed_unix_ms) " +
            "VALUES (@event_id, @kind, @scene_id, @actor_id, @processed_unix_ms) " +
            "ON CONFLICT (event_id) DO NOTHING;",

        SqlInboxDialect.Sqlite =>
            $"INSERT OR IGNORE INTO {table} (event_id, kind, scene_id, actor_id, processed_unix_ms) " +
            "VALUES (@event_id, @kind, @scene_id, @actor_id, @processed_unix_ms);",

        SqlInboxDialect.MySql =>
            $"INSERT IGNORE INTO {table} (event_id, kind, scene_id, actor_id, processed_unix_ms) " +
            "VALUES (@event_id, @kind, @scene_id, @actor_id, @processed_unix_ms);",

        SqlInboxDialect.SqlServer =>
            $"INSERT INTO {table} (event_id, kind, scene_id, actor_id, processed_unix_ms) " +
            "SELECT @event_id, @kind, @scene_id, @actor_id, @processed_unix_ms " +
            $"WHERE NOT EXISTS (SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE event_id = @event_id);",

        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null),
    };

    private static string BuildCreateTableSql(SqlInboxDialect dialect, string table) => dialect switch
    {
        SqlInboxDialect.SqlServer =>
            $"IF OBJECT_ID(N'{table}', N'U') IS NULL " +
            $"CREATE TABLE {table} (" +
            "event_id BIGINT NOT NULL PRIMARY KEY, " +
            "kind SMALLINT NOT NULL, " +
            "scene_id BIGINT NOT NULL, " +
            "actor_id BIGINT NOT NULL, " +
            "processed_unix_ms BIGINT NOT NULL);",

        SqlInboxDialect.Sqlite =>
            $"CREATE TABLE IF NOT EXISTS {table} (" +
            "event_id INTEGER NOT NULL PRIMARY KEY, " +
            "kind INTEGER NOT NULL, " +
            "scene_id INTEGER NOT NULL, " +
            "actor_id INTEGER NOT NULL, " +
            "processed_unix_ms INTEGER NOT NULL);",

        _ =>
            $"CREATE TABLE IF NOT EXISTS {table} (" +
            "event_id BIGINT NOT NULL PRIMARY KEY, " +
            "kind SMALLINT NOT NULL, " +
            "scene_id BIGINT NOT NULL, " +
            "actor_id BIGINT NOT NULL, " +
            "processed_unix_ms BIGINT NOT NULL);",
    };
}
