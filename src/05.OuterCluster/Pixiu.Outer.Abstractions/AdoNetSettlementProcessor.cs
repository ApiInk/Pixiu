using System.Data.Common;
using Pixiu.Persistence;

namespace Pixiu.Outer.Abstractions;

/// <summary>
/// 基于 <see cref="AdoNetTransactionalInbox"/> 的生产级数据库事务精确一次（Exact-Once）<see cref="ISettlementEventProcessor"/> 基类。
/// </summary>
/// <remarks>
/// 继承或通过 <see cref="DelegateAdoNetSettlementProcessor"/> 实例化后注册到 Orleans Silo DI 容器中替换 <c>DefaultSettlementEventProcessor</c>，
/// 即可自动将 <c>EventId</c> 唯一约束写入（PostgreSQL <c>ON CONFLICT DO NOTHING</c> / SQLite <c>INSERT OR IGNORE</c> / MySQL <c>INSERT IGNORE</c> / SQL Server）
/// 与业务资产变更绑定在同一个本地 <see cref="DbTransaction"/> 内原子提交。
/// </remarks>
public abstract class AdoNetTransactionalSettlementProcessorBase : ISettlementEventProcessor
{
    private readonly AdoNetTransactionalInbox _inbox;

    /// <summary>获取内部事务幂等收件箱实例（可读取 <c>AppliedCount</c> / <c>DatabaseDuplicateHits</c> / <c>RollbackCount</c> 观测计数）。</summary>
    public AdoNetTransactionalInbox Inbox => _inbox;

    /// <summary>
    /// 初始化数据库事务结算事件处理器基类。
    /// </summary>
    /// <param name="options">SQL 方言与表名配置（由于外层 <c>SettlementConsumerGrain</c> 已持有 L1 热缓存，默认可将 <see cref="AdoNetTransactionalInboxOptions.L1CacheCapacity"/> 保留或设为 0）。</param>
    protected AdoNetTransactionalSettlementProcessorBase(AdoNetTransactionalInboxOptions? options = null)
    {
        _inbox = new AdoNetTransactionalInbox(options);
    }

    /// <summary>打开或返回一个新的数据库连接实例（每次事务结束后自动释放归还连接池）。</summary>
    protected abstract ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct);

    /// <summary>
    /// 在与幂等去重表同一本地 <paramref name="transaction"/> 中执行玩家资产、道具或离线邮件落库变更。
    /// </summary>
    protected abstract ValueTask ApplyAssetMutationAsync(
        SettlementEventDto evt,
        bool isActorOnline,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken ct);

    /// <summary>在目标数据库上幂等创建收件箱表结构。</summary>
    public async ValueTask EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await _inbox.EnsureSchemaAsync(conn, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<bool> ProcessAsync(SettlementEventDto evt, CancellationToken ct) =>
        ProcessAsync(evt, isActorOnline: false, ct);

    /// <inheritdoc />
    public async ValueTask<bool> ProcessAsync(SettlementEventDto evt, bool isActorOnline, CancellationToken ct)
    {
        var walRec = new WalOutboxRecord(
            evt.EventId,
            evt.Kind,
            evt.SceneId,
            evt.TimestampMs,
            evt.ActorKind,
            evt.ActorId,
            evt.TargetKind,
            evt.TargetId,
            evt.Param1,
            evt.Param2);

        _ = await _inbox.ExecuteExactOnceAsync(
            walRec,
            OpenConnectionAsync,
            (conn, tx, token) => ApplyAssetMutationAsync(evt, isActorOnline, conn, tx, token),
            ct).ConfigureAwait(false);

        return true;
    }
}

/// <summary>
/// 委托驱动的开箱即用数据库本地事务 <see cref="ISettlementEventProcessor"/> 实现。
/// </summary>
public sealed class DelegateAdoNetSettlementProcessor(
    Func<CancellationToken, ValueTask<DbConnection>> connectionFactory,
    Func<SettlementEventDto, bool, DbConnection, DbTransaction, CancellationToken, ValueTask> applyAssetMutationAsync,
    AdoNetTransactionalInboxOptions? options = null)
    : AdoNetTransactionalSettlementProcessorBase(options)
{
    /// <inheritdoc />
    protected override ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct) =>
        connectionFactory(ct);

    /// <inheritdoc />
    protected override ValueTask ApplyAssetMutationAsync(
        SettlementEventDto evt,
        bool isActorOnline,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken ct) =>
        applyAssetMutationAsync(evt, isActorOnline, connection, transaction, ct);
}
