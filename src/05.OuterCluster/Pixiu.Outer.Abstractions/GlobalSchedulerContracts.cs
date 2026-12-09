using Orleans;
using Orleans.Concurrency;

namespace Pixiu.Outer.Abstractions;

/// <summary>
/// 注册到全局单点调度协调器（<see cref="IScheduledJobCoordinatorGrain"/>）的 Cron 定时任务描述。
/// </summary>
/// <param name="JobId">全服唯一任务 ID（重复注册同 ID 将平滑覆盖更新）。</param>
/// <param name="CronExpression">标准 5 字段或 6 字段（含秒）Cron 表达式（如 <c>"0 20 * * 6"</c> 表示每周六 20:00）。</param>
/// <param name="Payload">可选透传给业务执行器的上下文字符串（如活动参数或奖励配置 ID）。</param>
/// <param name="MisfirePolicy">停服错峰补偿策略字节编码（0=Ignore / 1=FireOnceNow / 2=FireAll）。</param>
[GenerateSerializer, Immutable]
public sealed record ScheduledCronJobSpec(
    [property: Id(0)] string JobId,
    [property: Id(1)] string CronExpression,
    [property: Id(2)] string Payload = "",
    [property: Id(3)] byte MisfirePolicy = 1);

/// <summary>
/// 注册到全局单点调度协调器的运营活动时间窗口描述（支持按固定起止时间或周期 Cron 驱动）。
/// </summary>
/// <param name="ActivityId">全服唯一活动 ID。</param>
/// <param name="CronExpression">周期活动起始 Cron（与 <paramref name="FixedStartUtcMs"/> 二选一，优先判断 Cron）。</param>
/// <param name="DurationSeconds">周期活动的持续时长（秒）。</param>
/// <param name="FixedStartUtcMs">固定时间窗口的开始 UTC 毫秒时间戳（当 <paramref name="CronExpression"/> 为空时生效）。</param>
/// <param name="FixedEndUtcMs">固定时间窗口的结束 UTC 毫秒时间戳。</param>
/// <param name="PreviewSeconds">开启前预告期时长（秒）。</param>
/// <param name="SettleSeconds">结束后领奖/结算宽限期时长（秒）。</param>
[GenerateSerializer, Immutable]
public sealed record ScheduledActivitySpec(
    [property: Id(0)] string ActivityId,
    [property: Id(1)] string CronExpression = "",
    [property: Id(2)] long DurationSeconds = 3600,
    [property: Id(3)] long FixedStartUtcMs = 0,
    [property: Id(4)] long FixedEndUtcMs = 0,
    [property: Id(5)] long PreviewSeconds = 0,
    [property: Id(6)] long SettleSeconds = 0);

/// <summary>
/// 全局单点调度协调器实时状态快照（便于运维大盘与 GM 查询）。
/// </summary>
[GenerateSerializer, Immutable]
public sealed record SchedulerCoordinatorSnapshot(
    [property: Id(0)] long GameClockUtcMs,
    [property: Id(1)] long ClockOffsetSeconds,
    [property: Id(2)] int RegisteredCronJobCount,
    [property: Id(3)] int RegisteredActivityCount,
    [property: Id(4)] long TotalCronFirings,
    [property: Id(5)] long TotalActivityTransitions,
    [property: Id(6)] Dictionary<string, string> ActivityPhases);

/// <summary>
/// Orleans 10 全局单点定时任务与活动周期协调器 Grain（主键建议 <c>"global"</c> 或按区服 <c>"zone-1"</c>）。
/// </summary>
/// <remarks>
/// 依托 Orleans 单例 Grain 激活保证：即使集群水平扩容为 10 个 Silo，全服 Cron 定时活动（如每晚 20:00 大型限时活动、世界 Boss、排行榜日结）
/// 也严格保证全集群**仅执行一次**，彻底杜绝多节点重复触发或重复发奖，并在宿主 Silo 宕机时自动故障转移。
/// </remarks>
public interface IScheduledJobCoordinatorGrain : IGrainWithStringKey
{
    /// <summary>注册或更新一条全服唯一 Cron 定时任务。</summary>
    ValueTask RegisterCronJobAsync(ScheduledCronJobSpec spec);

    /// <summary>注销指定 Cron 定时任务。</summary>
    ValueTask<bool> UnregisterCronJobAsync(string jobId);

    /// <summary>注册或更新一条全服运营活动时间窗口（自动托管预告/进行中/领奖/结束状态机）。</summary>
    ValueTask RegisterActivityAsync(ScheduledActivitySpec spec);

    /// <summary>注销指定活动窗口监控。</summary>
    ValueTask<bool> UnregisterActivityAsync(string activityId);

    /// <summary>设置 GM 集群级时钟偏移量（秒，支持测试服一键时光穿越验证跨天、限时活动与阶段切换）。</summary>
    ValueTask SetClockOffsetSecondsAsync(long offsetSeconds);

    /// <summary>立即手动驱动一次协调器时钟推进与检查（常用于单元测试或 GM 调时后立即触发）。</summary>
    ValueTask<int> TickNowAsync();

    /// <summary>获取协调器当前任务与活动阶段只读快照。</summary>
    ValueTask<SchedulerCoordinatorSnapshot> GetSnapshotAsync();
}

/// <summary>
/// 可插拔的全服定时任务与活动阶段变更业务执行器（在 Orleans Silo DI 中注册，框架提供默认空实现）。
/// </summary>
public interface IGlobalScheduledJobExecutor
{
    /// <summary>当全服单点 Cron 任务到期触发时回调。</summary>
    ValueTask OnCronJobTriggeredAsync(string coordinatorKey, string jobId, long scheduledUtcMs, string payload, CancellationToken ct);

    /// <summary>当全服运营活动发生阶段跃迁（如 Preview → Active → Settling → Ended）时回调。</summary>
    ValueTask OnActivityPhaseChangedAsync(string coordinatorKey, string activityId, string previousPhase, string currentPhase, long utcNowMs, CancellationToken ct);
}
