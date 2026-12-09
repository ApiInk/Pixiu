using Pixiu.Outer.Abstractions;
using Pixiu.Scheduling;
using Orleans;

namespace Pixiu.Outer.Grains;

/// <summary>
/// 默认空操作全服定时任务执行器（仅累加触发计数；正式游戏项目在 Orleans Silo DI 中替换为自定义业务执行器）。
/// </summary>
public sealed class DefaultGlobalScheduledJobExecutor : IGlobalScheduledJobExecutor
{
    private long _cronTriggered;
    private long _activityTransitions;

    /// <summary>累计触发的 Cron 任务次数。</summary>
    public long CronTriggeredCount => Volatile.Read(ref _cronTriggered);

    /// <summary>累计触发的活动阶段变更次数。</summary>
    public long ActivityTransitionCount => Volatile.Read(ref _activityTransitions);

    /// <inheritdoc />
    public ValueTask OnCronJobTriggeredAsync(string coordinatorKey, string jobId, long scheduledUtcMs, string payload, CancellationToken ct)
    {
        Interlocked.Increment(ref _cronTriggered);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnActivityPhaseChangedAsync(string coordinatorKey, string activityId, string previousPhase, string currentPhase, long utcNowMs, CancellationToken ct)
    {
        Interlocked.Increment(ref _activityTransitions);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Orleans 10 全局单点定时任务与运营活动协调器 Grain 实现。
/// </summary>
/// <remarks>
/// 通过将 <see cref="CalendarScheduler"/> 与 <see cref="ActivityPhaseMonitor"/> 托管在单一 Orleans Grain 激活中，
/// 即使外围集群水平扩容至多台 Silo，全服 Cron 定时活动与周期状态机也能保证全集群严格单点执行、零重复触发，且 Silo 宕机自动迁移。
/// </remarks>
public sealed class ScheduledJobCoordinatorGrain : Grain, IScheduledJobCoordinatorGrain
{
    private readonly IGlobalScheduledJobExecutor _executor;
    private readonly AdjustableGameClock _clock = new();
    private readonly CalendarScheduler _scheduler;
    private readonly ActivityPhaseMonitor _activityMonitor;
    private readonly Dictionary<string, ActivitySchedule> _activities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activityPhases = new(StringComparer.Ordinal);
    private readonly Queue<Func<Task>> _pendingAsyncCallbacks = new();

    private IDisposable? _timerHandle;
    private long _totalCronFirings;
    private long _totalActivityTransitions;

    /// <summary>初始化全局单点定时调度协调器 Grain（自动注入或回退默认执行器）。</summary>
    public ScheduledJobCoordinatorGrain(IGlobalScheduledJobExecutor? executor = null)
    {
        _executor = executor ?? new DefaultGlobalScheduledJobExecutor();
        _scheduler = new CalendarScheduler(_clock);
        _activityMonitor = new ActivityPhaseMonitor(_clock);
    }

    /// <inheritdoc />
    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _timerHandle = this.RegisterGrainTimer(
            static (state, ct) => state.RunTickAsync(ct),
            this,
            new GrainTimerCreationOptions
            {
                DueTime = TimeSpan.FromSeconds(1),
                Period = TimeSpan.FromSeconds(1),
                Interleave = false,
            });
        return base.OnActivateAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        _timerHandle?.Dispose();
        _timerHandle = null;
        return base.OnDeactivateAsync(reason, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask RegisterCronJobAsync(ScheduledCronJobSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var key = this.GetPrimaryKeyString();
        var policy = (MisfirePolicy)spec.MisfirePolicy;

        _scheduler.RegisterJob(
            spec.JobId,
            spec.CronExpression,
            ctx =>
            {
                _totalCronFirings++;
                var payload = spec.Payload;
                var scheduledMs = ctx.ScheduledUtcMs;
                var jobId = ctx.JobId;
                _pendingAsyncCallbacks.Enqueue(() => _executor.OnCronJobTriggeredAsync(key, jobId, scheduledMs, payload, CancellationToken.None).AsTask());
            },
            misfirePolicy: policy);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> UnregisterCronJobAsync(string jobId) =>
        ValueTask.FromResult(_scheduler.UnregisterJob(jobId));

    /// <inheritdoc />
    public ValueTask RegisterActivityAsync(ScheduledActivitySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var key = this.GetPrimaryKeyString();

        ActivitySchedule schedule;
        if (!string.IsNullOrWhiteSpace(spec.CronExpression))
        {
            schedule = ActivitySchedule.RecurringCron(
                spec.ActivityId,
                spec.CronExpression,
                TimeSpan.FromSeconds(Math.Max(1, spec.DurationSeconds)),
                TimeSpan.FromSeconds(Math.Max(0, spec.PreviewSeconds)),
                _clock.ZoneOffset);
        }
        else
        {
            var startLocal = DateTimeOffset.FromUnixTimeMilliseconds(spec.FixedStartUtcMs).ToOffset(_clock.ZoneOffset).DateTime;
            var endLocal = DateTimeOffset.FromUnixTimeMilliseconds(spec.FixedEndUtcMs).ToOffset(_clock.ZoneOffset).DateTime;
            schedule = ActivitySchedule.FixedWindow(
                spec.ActivityId,
                startLocal,
                endLocal,
                TimeSpan.FromSeconds(Math.Max(0, spec.PreviewSeconds)),
                _clock.ZoneOffset);
        }

        _activities[spec.ActivityId] = schedule;
        var initialEval = schedule.Evaluate(_clock.UtcNowMs);
        _activityPhases[spec.ActivityId] = initialEval.Phase.ToString();

        _activityMonitor.Register(schedule, (prevPhase, eval) =>
        {
            _totalActivityTransitions++;
            var cur = eval.Phase.ToString();
            var prev = prevPhase.ToString();
            _activityPhases[spec.ActivityId] = cur;
            var nowMs = _clock.UtcNowMs;
            _pendingAsyncCallbacks.Enqueue(() =>
                _executor.OnActivityPhaseChangedAsync(key, spec.ActivityId, prev, cur, nowMs, CancellationToken.None).AsTask());
        });

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> UnregisterActivityAsync(string activityId)
    {
        _activities.Remove(activityId);
        _activityPhases.Remove(activityId);
        return ValueTask.FromResult(_activityMonitor.Unregister(activityId));
    }

    /// <inheritdoc />
    public ValueTask SetClockOffsetSecondsAsync(long offsetSeconds)
    {
        _clock.SetOffset(TimeSpan.FromSeconds(offsetSeconds));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<int> TickNowAsync() =>
        await RunTickAsync(CancellationToken.None);

    /// <inheritdoc />
    public ValueTask<SchedulerCoordinatorSnapshot> GetSnapshotAsync()
    {
        var snap = new SchedulerCoordinatorSnapshot(
            GameClockUtcMs: _clock.UtcNowMs,
            ClockOffsetSeconds: (long)_clock.CurrentOffset.TotalSeconds,
            RegisteredCronJobCount: _scheduler.JobCount,
            RegisteredActivityCount: _activities.Count,
            TotalCronFirings: _totalCronFirings,
            TotalActivityTransitions: _totalActivityTransitions,
            ActivityPhases: new Dictionary<string, string>(_activityPhases, StringComparer.Ordinal));
        return ValueTask.FromResult(snap);
    }

    private async Task<int> RunTickAsync(CancellationToken ct)
    {
        var nowMs = _clock.UtcNowMs;
        var triggered = _scheduler.Tick(nowMs) + _activityMonitor.Tick(nowMs);

        while (_pendingAsyncCallbacks.Count > 0)
        {
            var cb = _pendingAsyncCallbacks.Dequeue();
            try
            {
                await cb();
            }
            catch
            {
                // 单任务异常隔离，绝不阻断同批次其余全服定时任务
            }
        }

        return triggered;
    }
}
