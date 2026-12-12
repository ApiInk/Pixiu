namespace Pixiu.Cluster;

/// <summary>
/// 跨节点场景切换（Handoff）执行结果状态码。
/// </summary>
public enum HandoffOutcome : byte
{
    /// <summary>
    /// 场景迁移全部五阶段执行成功（或第 4 阶段网关路由 CAS 原子提交点已达成），玩家路由已正式切换至目标节点。
    /// </summary>
    Succeeded = 0,

    /// <summary>
    /// 第 1 阶段失败：源战斗节点拒绝冻结玩家状态（例如角色已离线、正处于不可打断状态或重复切图）。
    /// </summary>
    SourceFreezeFailed = 1,

    /// <summary>
    /// 第 2 阶段失败：捕获玩家序列化快照失败或过程中抛出异常，已自动回滚源节点冻结状态。
    /// </summary>
    SnapshotFailed = 2,

    /// <summary>
    /// 第 3 阶段失败：目标战斗节点拒绝接收玩家快照或准入超时，已清理目标预建残留并自动回滚源节点。
    /// </summary>
    TargetAdmitFailed = 3,

    /// <summary>
    /// 第 4 阶段失败：网关路由 CAS 版本围栏冲突或路由切换 RPC 失败，已清理目标预建实体并回滚源节点，杜绝双节点克隆。
    /// </summary>
    RouteSwitchConflict = 4,

    /// <summary>
    /// 第 4 阶段提交点 RPC 超时/取消：CAS 是否已生效无法确定，因此既不清理目标实体也不解冻源节点；
    /// 调用方必须通过权威目录查询实际路由后再决定补偿动作，禁止盲目回滚。
    /// </summary>
    CommitIndeterminate = 5,
}

/// <summary>
/// 跨节点场景切换协调流程的返回结果。
/// </summary>
/// <param name="Outcome">本次切换的最终状态码。</param>
/// <param name="NewRouteVersion">切换成功时为递增后的最新路由版本号；失败时保持原始预期版本号。</param>
/// <param name="Error">失败时的诊断错误说明（或提交后源节点异步离场清理告警）；正常无异常完成时为 <see langword="null"/>。</param>
public readonly record struct SceneHandoffResult(
    HandoffOutcome Outcome,
    int NewRouteVersion,
    string? Error = null)
{
    /// <summary>
    /// 指示本次场景切换是否成功完成。
    /// </summary>
    public bool IsSuccess => Outcome == HandoffOutcome.Succeeded;
}

/// <summary>
/// 场景切换参与者接口，由源战斗节点与目标战斗节点共同实现，与具体游戏序列化格式完全解耦。
/// </summary>
public interface ISceneHandoffParticipant
{
    /// <summary>
    /// 冻结源节点上指定玩家的输入处理与状态变更，防止迁移期间产生脏写或状态撕裂。
    /// </summary>
    ValueTask<bool> FreezePlayerAsync(string nodeId, long sceneId, long roleId, CancellationToken ct);

    /// <summary>
    /// 从源节点捕获已冻结玩家的不透明二进制状态快照。
    /// </summary>
    ValueTask<ReadOnlyMemory<byte>?> CapturePlayerSnapshotAsync(string nodeId, long sceneId, long roleId, CancellationToken ct);

    /// <summary>
    /// 在目标战斗节点和目标场景中接纳玩家状态快照并绑定新的路由版本号。
    /// </summary>
    ValueTask<bool> AdmitPlayerSnapshotAsync(string nodeId, long sceneId, long roleId, ReadOnlyMemory<byte> snapshot, int newRouteVersion, CancellationToken ct);

    /// <summary>
    /// 提交离场清理，释放指定节点场景中该角色的旧实体与内存资源。
    /// </summary>
    ValueTask CommitDepartureAsync(string nodeId, long sceneId, long roleId, CancellationToken ct);

    /// <summary>
    /// 回滚源节点上的冻结标记，使玩家在迁移失败后立即恢复正常操作，避免角色永久卡死。
    /// </summary>
    ValueTask RollbackFreezeAsync(string nodeId, long sceneId, long roleId, CancellationToken ct);
}

/// <summary>
/// 网关侧路由原子切换接口，负责在切换战斗节点时提供基于 <c>RouteVersion</c> 的 CAS 围栏保护。
/// </summary>
public interface IGatewayRouteSwitcher
{
    /// <summary>
    /// 仅当网关当前记录的路由版本号等于 <paramref name="expectedRouteVersion"/> 时，原子更新玩家的战斗节点与当前场景绑定。
    /// </summary>
    /// <returns>切换成功时返回自增后的新路由版本号；若发生过期版本 CAS 冲突则返回 <c>-1</c>。</returns>
    ValueTask<int> TrySwitchRouteAsync(
        long roleId,
        string targetBattleNodeId,
        long targetSceneId,
        string targetSceneKey,
        int expectedRouteVersion,
        CancellationToken ct);
}

/// <summary>
/// 可选能力：提交点 RPC 超时后查询权威 RouteVersion，用于区分“CAS 未发生”与“CAS 已发生但响应丢失”。
/// </summary>
/// <remarks>默认返回 <see langword="null"/>（该实现不提供查询能力），协调器按既有失败补偿路径处理；仅当查询返回大于预期版本的权威值时报告不确定结果。</remarks>
public interface ISceneRouteVersionProbe
{
    ValueTask<int?> TryGetCurrentRouteVersionAsync(long roleId, CancellationToken ct = default) =>
        ValueTask.FromResult<int?>(null);
}

/// <summary>
/// 通用的跨节点场景迁移（Handoff）协调状态机，内置严格两段式补偿回滚与 <c>RouteVersion</c> CAS 提交点（Commit Point）围栏。
/// </summary>
/// <remarks>
/// 完整迁移遵循五阶段事务协议，并以<b>第 4 阶段网关 CAS 路由切换成功</b>作为不可逆提交点（Commit Point）：
/// <list type="number">
/// <item><description>在源战斗节点执行 <see cref="ISceneHandoffParticipant.FreezePlayerAsync"/>，暂停迁移中玩家的状态变更。</description></item>
/// <item><description>调用 <see cref="ISceneHandoffParticipant.CapturePlayerSnapshotAsync"/> 捕获不透明二进制快照（失败或异常回滚源节点冻结）。</description></item>
/// <item><description>在目标战斗节点调用 <see cref="ISceneHandoffParticipant.AdmitPlayerSnapshotAsync"/> 载入快照（异常或拒绝时尝试撤销目标预建并回滚源节点）。</description></item>
/// <item><description><b>[不可逆提交点]</b> 在网关执行原子 CAS 路由切换（<c>RouteVersion++</c>）：若返回冲突或抛出异常，必须先调用目标节点 <see cref="ISceneHandoffParticipant.CommitDepartureAsync"/> 清除已预建的目标实体，再回滚源节点冻结，彻底杜绝双节点克隆人。</description></item>
/// <item><description><b>[提交后异步收敛]</b> 路由一旦切换成功，在源战斗节点执行 <see cref="ISceneHandoffParticipant.CommitDepartureAsync"/> 释放已冻结的旧实体；即使此时源节点发生分区或宕机抛异常，<b>严禁</b>调用 <see cref="ISceneHandoffParticipant.RollbackFreezeAsync"/> 解冻旧实体，协调器仍返回 <see cref="HandoffOutcome.Succeeded"/> 并触发孤儿实体补偿回调。</description></item>
/// </list>
/// </remarks>
public sealed class SceneHandoffCoordinator
{
    private readonly ISceneHandoffParticipant _participant;
    private readonly IGatewayRouteSwitcher _routeSwitcher;
    private readonly Action<long, string, long, Exception>? _onPostCommitCleanupFailed;
    private long _postCommitCleanupFailures;

    /// <summary>
    /// 获取第 4 阶段路由提交成功后、第 5 阶段清理源节点冻结旧实体失败的累计孤儿残留次数（供监控告警或后台对账回收）。
    /// </summary>
    public long PostCommitCleanupFailures => Volatile.Read(ref _postCommitCleanupFailures);

    /// <summary>
    /// 初始化跨节点场景迁移协调器。
    /// </summary>
    public SceneHandoffCoordinator(
        ISceneHandoffParticipant participant,
        IGatewayRouteSwitcher routeSwitcher)
        : this(participant, routeSwitcher, null)
    {
    }

    /// <summary>
    /// 初始化跨节点场景迁移协调器，并挂载提交后源节点离场清理失败时的补偿通知回调。
    /// </summary>
    /// <param name="participant">源/目标战斗节点参与者适配器。</param>
    /// <param name="routeSwitcher">网关路由 CAS 原子切换器。</param>
    /// <param name="onPostCommitCleanupFailed">第 5 阶段源节点离场清理抛异常时的告警/异步重试回调 <c>(roleId, sourceNodeId, sourceSceneId, exception)</c>。</param>
    public SceneHandoffCoordinator(
        ISceneHandoffParticipant participant,
        IGatewayRouteSwitcher routeSwitcher,
        Action<long, string, long, Exception>? onPostCommitCleanupFailed)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ArgumentNullException.ThrowIfNull(routeSwitcher);
        _participant = participant;
        _routeSwitcher = routeSwitcher;
        _onPostCommitCleanupFailed = onPostCommitCleanupFailed;
    }

    /// <summary>
    /// 执行一次完整的跨节点场景迁移流程。
    /// </summary>
    public async ValueTask<SceneHandoffResult> ExecuteHandoffAsync(
        long roleId,
        string sourceNodeId,
        long sourceSceneId,
        string targetNodeId,
        long targetSceneId,
        string targetSceneKey,
        int expectedRouteVersion,
        CancellationToken ct = default)
    {
        // 1. 冻结源节点上的玩家输入与状态变更
        bool frozen;
        try
        {
            frozen = await _participant.FreezePlayerAsync(sourceNodeId, sourceSceneId, roleId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new SceneHandoffResult(HandoffOutcome.SourceFreezeFailed, expectedRouteVersion, ex.Message);
        }

        if (!frozen)
        {
            return new SceneHandoffResult(HandoffOutcome.SourceFreezeFailed, expectedRouteVersion, "Source freeze rejected");
        }

        // 2. 捕获不透明的玩家二进制状态快照
        ReadOnlyMemory<byte>? snapshot;
        try
        {
            snapshot = await _participant.CapturePlayerSnapshotAsync(sourceNodeId, sourceSceneId, roleId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.SnapshotFailed, expectedRouteVersion, ex.Message);
        }

        if (snapshot is null)
        {
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.SnapshotFailed, expectedRouteVersion, "Snapshot capture returned null");
        }

        // 3. 将玩家快照接纳并预建到目标战斗节点
        var nextVersion = expectedRouteVersion + 1;
        bool admitted;
        try
        {
            admitted = await _participant.AdmitPlayerSnapshotAsync(
                targetNodeId, targetSceneId, roleId, snapshot.Value, nextVersion, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 若目标准入 RPC 超时，目标侧可能已完成预建：执行最佳努力离场撤销后再回滚源节点
            await SafeCommitDepartureAsync(targetNodeId, targetSceneId, roleId).ConfigureAwait(false);
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.TargetAdmitFailed, expectedRouteVersion, ex.Message);
        }

        if (!admitted)
        {
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.TargetAdmitFailed, expectedRouteVersion, "Target node rejected admission");
        }

        // 4. [不可逆提交点] 在网关执行原子 CAS 路由切换（同时递增 RouteVersion）
        int appliedVersion;
        try
        {
            appliedVersion = await _routeSwitcher.TrySwitchRouteAsync(
                roleId, targetNodeId, targetSceneId, targetSceneKey, expectedRouteVersion, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // RPC 超时/取消并不代表 CAS 未发生：查询权威版本后才能决定是否补偿。
            int? currentVersion = null;
            if (_routeSwitcher is ISceneRouteVersionProbe probe)
            {
                currentVersion = await probe.TryGetCurrentRouteVersionAsync(roleId, ct).ConfigureAwait(false);
            }

            if (currentVersion is { } observedVersion && observedVersion > expectedRouteVersion)
            {
                // 已确认 CAS 生效：保持双方现场不变，由调用方查询权威路由后收口。
                return new SceneHandoffResult(
                    HandoffOutcome.CommitIndeterminate,
                    expectedRouteVersion,
                    $"Commit point outcome indeterminate: {ex.Message}");
            }

            // 已确认 CAS 未发生：按原有补偿路径清理目标并解冻源。
            await SafeCommitDepartureAsync(targetNodeId, targetSceneId, roleId).ConfigureAwait(false);
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.RouteSwitchConflict, expectedRouteVersion, ex.Message);
        }
        catch (Exception ex)
        {
            // 明确的 RPC 失败（非超时）才视为提交点未达成。
            await SafeCommitDepartureAsync(targetNodeId, targetSceneId, roleId).ConfigureAwait(false);
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.RouteSwitchConflict, expectedRouteVersion, ex.Message);
        }

        if (appliedVersion < 0)
        {
            await SafeCommitDepartureAsync(targetNodeId, targetSceneId, roleId).ConfigureAwait(false);
            await SafeRollbackFreezeAsync(sourceNodeId, sourceSceneId, roleId).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.RouteSwitchConflict, expectedRouteVersion, "Gateway RouteVersion CAS conflict");
        }

        // 5. [提交点已达成] 提交源节点离场并释放旧冻结实体。
        // 注意：一旦路由已在网关侧切换成功，即使源节点此时网络分区或宕机导致离场清理抛异常，
        // 绝对禁止调用 RollbackFreezeAsync 解冻源节点旧实体，且必须向调用方返回 Succeeded！
        try
        {
            await _participant.CommitDepartureAsync(sourceNodeId, sourceSceneId, roleId, CancellationToken.None).ConfigureAwait(false);
            return new SceneHandoffResult(HandoffOutcome.Succeeded, appliedVersion);
        }
        catch (Exception cleanupEx)
        {
            Interlocked.Increment(ref _postCommitCleanupFailures);
            try
            {
                _onPostCommitCleanupFailed?.Invoke(roleId, sourceNodeId, sourceSceneId, cleanupEx);
            }
            catch
            {
                // 隔离监控回调异常
            }

            return new SceneHandoffResult(
                HandoffOutcome.Succeeded,
                appliedVersion,
                $"Committed route v{appliedVersion}, but source departure cleanup failed: {cleanupEx.Message}");
        }
    }

    private async ValueTask SafeRollbackFreezeAsync(string nodeId, long sceneId, long roleId)
    {
        try
        {
            await _participant.RollbackFreezeAsync(nodeId, sceneId, roleId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 补偿操作最佳努力执行，保留主失败原因返回调用方
        }
    }

    private async ValueTask SafeCommitDepartureAsync(string nodeId, long sceneId, long roleId)
    {
        try
        {
            await _participant.CommitDepartureAsync(nodeId, sceneId, roleId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 补偿操作最佳努力执行
        }
    }
}
