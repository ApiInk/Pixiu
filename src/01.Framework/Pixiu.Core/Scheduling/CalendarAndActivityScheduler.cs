namespace Pixiu.Scheduling;

/// <summary>
/// 日历定时任务在服务器维护停机或时钟跳跃期间发生漏触发（Misfire）时的补偿策略。
/// </summary>
public enum MisfirePolicy : byte
{
    /// <summary>直接跳过所有已错过的触发点，仅等待下一次未来触发（适合定时全服公告、普通定时刷怪）。</summary>
    Skip = 0,

    /// <summary>无论错过多少次，恢复后立即且仅补触发一次，随后对齐下一次未来触发（适合每日/每周排行榜结算发奖）。</summary>
    FireOnce = 1,

    /// <summary>按时间顺序补齐所有错过的触发点（受单次最大补齐次数上限保护，防止长时间停服导致风暴）。</summary>
    FireAll = 2,
}

/// <summary>
/// 触发日历定时任务时传递给回调的上下文快照。
/// </summary>
/// <param name="JobId">任务唯一标识。</param>
/// <param name="ScheduledUtcMs">本次计划触发的理论 UTC 毫秒时间戳。</param>
/// <param name="ActualUtcMs">实际执行回调时的逻辑 UTC 毫秒时间戳。</param>
/// <param name="IsMisfireCatchUp">指示本次执行是否为漏触发补偿。</param>
public readonly record struct CalendarJobContext(
    string JobId,
    long ScheduledUtcMs,
    long ActualUtcMs,
    bool IsMisfireCatchUp);

/// <summary>
/// 基于 <see cref="CronExpression"/> 与 <see cref="IGameClock"/> 的轻量级日历定时任务调度器（零反射、100% NativeAOT）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>既可在战斗服/单进程宿主中通过 <see cref="Tick()"/> 或 <see cref="RunAsync"/> 驱动，
///   也可直接嵌入 Orleans 10 全局单例 Grain（如 <c>WorldScheduleGrain</c>）中配合 Grain Timer 驱动，保证集群内全局仅触发一次。</item>
///   <item>支持注册时传入从数据库恢复的 <c>lastTriggeredUtcMs</c>，配合 <see cref="MisfirePolicy"/> 实现精准防重与维护补发。</item>
/// </list>
/// </remarks>
public sealed class CalendarScheduler
{
    private sealed class ScheduledJob
    {
        public required string JobId;
        public required CronExpression Cron;
        public required Action<CalendarJobContext> Callback;
        public required MisfirePolicy MisfirePolicy;
        public required int MaxCatchUpCount;
        public long LastTriggeredUtcMs;
        public long NextRunUtcMs;
        public bool HasNext;
    }

    private readonly IGameClock _clock;
    private readonly Dictionary<string, ScheduledJob> _jobs = new(StringComparer.Ordinal);
    private readonly List<ScheduledJob> _snapshotBuf = new(32);
    private readonly object _lock = new();

    /// <summary>当前已注册的日历定时任务数量。</summary>
    public int JobCount
    {
        get
        {
            lock (_lock) return _jobs.Count;
        }
    }

    /// <summary>
    /// 使用指定游戏逻辑时钟初始化日历调度器。
    /// </summary>
    public CalendarScheduler(IGameClock clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// 注册或覆盖一个 Cron 日历定时任务。
    /// </summary>
    /// <param name="jobId">全局唯一任务标识（如 <c>"world-event-open"</c>、<c>"daily-rank-settle"</c>）。</param>
    /// <param name="cronExpression">5 位或 6 位 Cron 表达式。</param>
    /// <param name="callback">到点触发回调。</param>
    /// <param name="misfirePolicy">停服维护期间漏触发的补偿策略（默认 <see cref="MisfirePolicy.Skip"/>）。</param>
    /// <param name="lastTriggeredUtcMs">可选的持久化上次触发 UTC 毫秒时间戳；若大于 0，将从该时刻起计算漏触发与下一次触发点。</param>
    /// <param name="maxCatchUpCount">当策略为 <see cref="MisfirePolicy.FireAll"/> 时单次 Tick 允许补齐的最大次数上限（默认 16）。</param>
    public void RegisterJob(
        string jobId,
        string cronExpression,
        Action<CalendarJobContext> callback,
        MisfirePolicy misfirePolicy = MisfirePolicy.Skip,
        long lastTriggeredUtcMs = 0,
        int maxCatchUpCount = 16) =>
        RegisterJob(jobId, CronExpression.Parse(cronExpression), callback, misfirePolicy, lastTriggeredUtcMs, maxCatchUpCount);

    /// <summary>
    /// 使用已解析的 <see cref="CronExpression"/> 注册或覆盖一个日历定时任务。
    /// </summary>
    public void RegisterJob(
        string jobId,
        CronExpression cron,
        Action<CalendarJobContext> callback,
        MisfirePolicy misfirePolicy = MisfirePolicy.Skip,
        long lastTriggeredUtcMs = 0,
        int maxCatchUpCount = 16)
    {
        ArgumentException.ThrowIfNullOrEmpty(jobId);
        ArgumentNullException.ThrowIfNull(cron);
        ArgumentNullException.ThrowIfNull(callback);

        var baselineMs = lastTriggeredUtcMs > 0 ? lastTriggeredUtcMs : _clock.UtcNowMs;
        var hasNext = cron.TryGetNextOccurrence(
            DateTimeOffset.FromUnixTimeMilliseconds(baselineMs),
            _clock.ZoneOffset,
            out var nextDto);

        lock (_lock)
        {
            _jobs[jobId] = new ScheduledJob
            {
                JobId = jobId,
                Cron = cron,
                Callback = callback,
                MisfirePolicy = misfirePolicy,
                MaxCatchUpCount = Math.Max(1, maxCatchUpCount),
                LastTriggeredUtcMs = lastTriggeredUtcMs,
                NextRunUtcMs = hasNext ? nextDto.ToUnixTimeMilliseconds() : 0,
                HasNext = hasNext,
            };
        }
    }

    /// <summary>注销指定任务。</summary>
    public bool UnregisterJob(string jobId)
    {
        lock (_lock) return _jobs.Remove(jobId);
    }

    /// <summary>查询指定任务下一次计划执行的 UTC 毫秒时间戳。</summary>
    public bool TryGetNextRunUtcMs(string jobId, out long nextRunUtcMs)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job) && job.HasNext)
            {
                nextRunUtcMs = job.NextRunUtcMs;
                return true;
            }
            nextRunUtcMs = 0;
            return false;
        }
    }

    /// <summary>查询指定任务最近一次成功执行的计划 UTC 毫秒时间戳（便于业务持久化防重）。</summary>
    public bool TryGetLastTriggeredUtcMs(string jobId, out long lastTriggeredUtcMs)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                lastTriggeredUtcMs = job.LastTriggeredUtcMs;
                return true;
            }
            lastTriggeredUtcMs = 0;
            return false;
        }
    }

    /// <summary>
    /// 按当前 <see cref="IGameClock.UtcNowMs"/> 推进一次调度检查，执行所有到期（及符合 Misfire 策略需补偿的）任务。
    /// </summary>
    /// <returns>本次 Tick 实际触发的任务回调次数。</returns>
    public int Tick() => Tick(_clock.UtcNowMs);

    /// <summary>
    /// 按指定逻辑 UTC 毫秒时间戳推进一次调度检查。
    /// </summary>
    public int Tick(long nowUtcMs)
    {
        var dueExecutions = new List<(Action<CalendarJobContext> Callback, CalendarJobContext Ctx)>();
        var nowDto = DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs);

        lock (_lock)
        {
            _snapshotBuf.Clear();
            foreach (var job in _jobs.Values)
            {
                if (job.HasNext && job.NextRunUtcMs <= nowUtcMs)
                {
                    _snapshotBuf.Add(job);
                }
            }

            for (var i = 0; i < _snapshotBuf.Count; i++)
            {
                var job = _snapshotBuf[i];
                var scheduledMs = job.NextRunUtcMs;

                // 计算该任务在 nowUtcMs 之前错过了多少次触发点
                var isMisfire = false;
                if (job.Cron.TryGetNextOccurrence(DateTimeOffset.FromUnixTimeMilliseconds(scheduledMs), _clock.ZoneOffset, out var following) &&
                    following.ToUnixTimeMilliseconds() <= nowUtcMs)
                {
                    isMisfire = true;
                }

                if (!isMisfire)
                {
                    // 正常准点触发（恰好落入当前周期）
                    job.LastTriggeredUtcMs = scheduledMs;
                    dueExecutions.Add((job.Callback, new CalendarJobContext(job.JobId, scheduledMs, nowUtcMs, IsMisfireCatchUp: false)));
                    AdvanceToNextFutureLocked(job, nowDto);
                    continue;
                }

                // 发生漏触发（例如维护停服或 GM 向前大幅调时间）：按 MisfirePolicy 分类处理
                switch (job.MisfirePolicy)
                {
                    case MisfirePolicy.Skip:
                        AdvanceToNextFutureLocked(job, nowDto);
                        break;

                    case MisfirePolicy.FireOnce:
                    {
                        // 仅以最近一次错过的触发点补发一次，然后直接跳到未来下一次
                        var latestMissed = scheduledMs;
                        if (job.Cron.TryGetPreviousOccurrence(nowDto, _clock.ZoneOffset, out var prevDto))
                        {
                            latestMissed = prevDto.ToUnixTimeMilliseconds();
                        }
                        job.LastTriggeredUtcMs = latestMissed;
                        dueExecutions.Add((job.Callback, new CalendarJobContext(job.JobId, latestMissed, nowUtcMs, IsMisfireCatchUp: true)));
                        AdvanceToNextFutureLocked(job, nowDto);
                        break;
                    }

                    case MisfirePolicy.FireAll:
                    {
                        var curMs = scheduledMs;
                        var fired = 0;
                        while (curMs <= nowUtcMs && fired < job.MaxCatchUpCount)
                        {
                            job.LastTriggeredUtcMs = curMs;
                            dueExecutions.Add((job.Callback, new CalendarJobContext(job.JobId, curMs, nowUtcMs, IsMisfireCatchUp: fired > 0 || curMs < nowUtcMs)));
                            fired++;

                            if (!job.Cron.TryGetNextOccurrence(DateTimeOffset.FromUnixTimeMilliseconds(curMs), _clock.ZoneOffset, out var nextStep))
                            {
                                job.HasNext = false;
                                break;
                            }
                            curMs = nextStep.ToUnixTimeMilliseconds();
                        }
                        AdvanceToNextFutureLocked(job, nowDto);
                        break;
                    }
                }
            }
        }

        // 在锁外执行业务回调，避免重入注册/注销引发死锁
        for (var i = 0; i < dueExecutions.Count; i++)
        {
            dueExecutions[i].Callback(dueExecutions[i].Ctx);
        }

        return dueExecutions.Count;
    }

    /// <summary>
    /// 便捷后台驱动循环：按固定间隔（默认 500ms）周期调用 <see cref="Tick()"/> 直至取消。
    /// </summary>
    public async Task RunAsync(CancellationToken ct, int pollIntervalMs = 500)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(pollIntervalMs, 50, 60_000)));
        try
        {
            Tick();
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Tick();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机退出
        }
    }

    private void AdvanceToNextFutureLocked(ScheduledJob job, DateTimeOffset nowDto)
    {
        job.HasNext = job.Cron.TryGetNextOccurrence(nowDto, _clock.ZoneOffset, out var future);
        job.NextRunUtcMs = job.HasNext ? future.ToUnixTimeMilliseconds() : 0;
    }
}

/// <summary>
/// 游戏活动当前所处时间窗口阶段。
/// </summary>
public enum ActivityPhase : byte
{
    /// <summary>尚未进入预告期（距下次开启还早）。</summary>
    Upcoming = 0,

    /// <summary>活动预告期（例如大型限时活动开启前 10 分钟，全服公告提醒与开放报名）。</summary>
    Preview = 1,

    /// <summary>活动正式进行中（开放入口与核心玩法）。</summary>
    Active = 2,

    /// <summary>单次限时活动或开服活动已彻底结束（周期活动结束后自动转回下一轮 Upcoming/Preview）。</summary>
    Ended = 3,
}

/// <summary>
/// 活动时间窗口在指定时刻的瞬时求值结果快照（无状态、可重启自恢复）。
/// </summary>
/// <param name="ActivityId">活动唯一标识。</param>
/// <param name="Phase">当前所处阶段。</param>
/// <param name="CycleId">当前场次的确定性唯一期数 ID（通常为该场活动开始时间的 Unix 秒或日期键，用于按期隔离玩家领奖与参与记录）。</param>
/// <param name="PreviewStartUtcMs">本场预告开始时间（UTC 毫秒）。</param>
/// <param name="StartUtcMs">本场正式开启时间（UTC 毫秒）。</param>
/// <param name="EndUtcMs">本场正式结束时间（UTC 毫秒）。</param>
/// <param name="SecondsToNextTransition">距离下一次阶段切换的剩余秒数（<see cref="ActivityPhase.Ended"/> 时为 0）。</param>
public readonly record struct ActivityEvaluation(
    string ActivityId,
    ActivityPhase Phase,
    long CycleId,
    long PreviewStartUtcMs,
    long StartUtcMs,
    long EndUtcMs,
    long SecondsToNextTransition)
{
    /// <summary>当前活动是否处于正式开放进行中。</summary>
    public bool IsOpen => Phase == ActivityPhase.Active;
}

/// <summary>
/// 游戏活动时间窗口定义与求值器，原生支持策划最常用的三种配置模式：固定日期限时活动、开服第 N 天相对活动、Cron 周期循环活动。
/// </summary>
/// <remarks>
/// 求值完全基于纯时间计算，不依赖内存状态：即使服务器在活动进行中途崩溃重启，
/// 重启后立刻调用 <see cref="Evaluate"/> 仍能准确恢复 <see cref="ActivityPhase.Active"/> 状态、精确剩余时间与当前场次 <c>CycleId</c>。
/// </remarks>
public sealed class ActivitySchedule
{
    private enum ScheduleKind : byte { Fixed, RecurringCron }

    private readonly ScheduleKind _kind;
    private readonly long _fixedStartUtcMs;
    private readonly long _fixedEndUtcMs;
    private readonly CronExpression? _startCron;
    private readonly long _durationMs;
    private readonly long _previewMs;
    private readonly TimeSpan _zoneOffset;

    /// <summary>活动唯一标识。</summary>
    public string ActivityId { get; }

    private ActivitySchedule(
        string activityId,
        ScheduleKind kind,
        long fixedStartUtcMs,
        long fixedEndUtcMs,
        CronExpression? startCron,
        long durationMs,
        long previewMs,
        TimeSpan zoneOffset)
    {
        ActivityId = activityId;
        _kind = kind;
        _fixedStartUtcMs = fixedStartUtcMs;
        _fixedEndUtcMs = fixedEndUtcMs;
        _startCron = startCron;
        _durationMs = durationMs;
        _previewMs = Math.Max(0, previewMs);
        _zoneOffset = zoneOffset;
    }

    /// <summary>
    /// 创建固定起止日期的限时活动窗口（如圣诞/春节活动）。
    /// </summary>
    public static ActivitySchedule FixedWindow(
        string activityId,
        DateTime startLocal,
        DateTime endLocal,
        TimeSpan? previewDuration = null,
        TimeSpan? zoneOffset = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activityId);
        var z = zoneOffset ?? AdjustableGameClock.DefaultUtcPlus8;
        var s = new DateTimeOffset(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), z).ToUnixTimeMilliseconds();
        var e = new DateTimeOffset(DateTime.SpecifyKind(endLocal, DateTimeKind.Unspecified), z).ToUnixTimeMilliseconds();
        if (e <= s) throw new ArgumentException("Activity end time must be greater than start time.");

        return new ActivitySchedule(
            activityId,
            ScheduleKind.Fixed,
            s,
            e,
            null,
            e - s,
            (long)(previewDuration ?? TimeSpan.Zero).TotalMilliseconds,
            z);
    }

    /// <summary>
    /// 创建基于“开服第 N 天（1-based）”的相对时间窗口（例如开服第 1~7 天冲榜、开服第 3 天 20:00~21:00 首场全服大型限时活动）。
    /// </summary>
    /// <param name="activityId">活动唯一标识。</param>
    /// <param name="serverOpenUtcMs">服务器开服 UTC 毫秒时间戳。</param>
    /// <param name="startDay1Based">起始开服天数（1 表示开服当天，3 表示开服第 3 天）。</param>
    /// <param name="duration">活动持续总时长（例如 <c>TimeSpan.FromDays(7)</c> 或 <c>TimeSpan.FromHours(1)</c>）。</param>
    /// <param name="startTimeOfDay">起始当天的开启时刻偏移（相对当天 00:00，例如 <c>20:00:00</c>；默认跟随 <paramref name="dailyResetHour"/>）。</param>
    /// <param name="previewDuration">提前预告时长。</param>
    /// <param name="dailyResetHour">用于计算“开服第几天”的每日跨天小时（默认 0 点，常见也可设 5 点）。</param>
    /// <param name="zoneOffset">游戏业务时区偏移（默认 <c>UTC+8</c>）。</param>
    public static ActivitySchedule ServerOpenDays(
        string activityId,
        long serverOpenUtcMs,
        int startDay1Based,
        TimeSpan duration,
        TimeSpan? startTimeOfDay = null,
        TimeSpan? previewDuration = null,
        int dailyResetHour = 0,
        TimeSpan? zoneOffset = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activityId);
        if (startDay1Based < 1) throw new ArgumentOutOfRangeException(nameof(startDay1Based), "startDay1Based must be >= 1.");
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration), "duration must be > 0.");

        var z = zoneOffset ?? AdjustableGameClock.DefaultUtcPlus8;
        var dailyRule = GameResetRule.DailyAt(dailyResetHour, 0, z);
        var day1StartUtcMs = dailyRule.GetCurrentCycleStartUtcMs(serverOpenUtcMs);
        var day1DateLocal = DateTimeOffset.FromUnixTimeMilliseconds(day1StartUtcMs).ToOffset(z).Date;

        var targetDayDate = day1DateLocal.AddDays(startDay1Based - 1);
        var startLocal = targetDayDate + (startTimeOfDay ?? TimeSpan.FromHours(dailyResetHour));
        var startUtcMs = new DateTimeOffset(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), z).ToUnixTimeMilliseconds();
        var endUtcMs = startUtcMs + (long)duration.TotalMilliseconds;

        return new ActivitySchedule(
            activityId,
            ScheduleKind.Fixed,
            startUtcMs,
            endUtcMs,
            null,
            (long)duration.TotalMilliseconds,
            (long)(previewDuration ?? TimeSpan.Zero).TotalMilliseconds,
            z);
    }

    /// <summary>
    /// 创建基于 Cron 表达式的周期循环活动窗口（例如每晚 20:00 开启持续 1 小时、提前 10 分钟预告的世界 Boss / 全服大型限时活动）。
    /// </summary>
    /// <param name="activityId">活动唯一标识。</param>
    /// <param name="startCronExpression">每次开启时刻的 5 位或 6 位 Cron 表达式（如 <c>"0 20 * * 6"</c> 表示每周六 20:00）。</param>
    /// <param name="duration">单场活动持续时长（如 1 小时）。</param>
    /// <param name="previewDuration">提前预告时长（如 10 分钟）。</param>
    /// <param name="zoneOffset">游戏业务时区偏移（默认 <c>UTC+8</c>）。</param>
    public static ActivitySchedule RecurringCron(
        string activityId,
        string startCronExpression,
        TimeSpan duration,
        TimeSpan? previewDuration = null,
        TimeSpan? zoneOffset = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activityId);
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration), "duration must be > 0.");

        return new ActivitySchedule(
            activityId,
            ScheduleKind.RecurringCron,
            0,
            0,
            CronExpression.Parse(startCronExpression),
            (long)duration.TotalMilliseconds,
            (long)(previewDuration ?? TimeSpan.Zero).TotalMilliseconds,
            zoneOffset ?? AdjustableGameClock.DefaultUtcPlus8);
    }

    /// <summary>
    /// 在指定 UTC 毫秒时刻评估当前活动的阶段、期数 ID 与下一次切换倒计时（无状态、支持中途重启自动恢复）。
    /// </summary>
    public ActivityEvaluation Evaluate(long nowUtcMs)
    {
        if (_kind == ScheduleKind.Fixed)
        {
            return EvaluateWindow(nowUtcMs, _fixedStartUtcMs, _fixedEndUtcMs, isRecurring: false);
        }

        var nowDto = DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs);

        // 1. 先检查最近一次已开始的场次是否仍在进行中（解决服务器中途重启自动恢复现场！）
        if (_startCron!.TryGetPreviousOccurrence(nowDto, _zoneOffset, out var prevStart))
        {
            var prevStartMs = prevStart.ToUnixTimeMilliseconds();
            var prevEndMs = prevStartMs + _durationMs;
            if (nowUtcMs >= prevStartMs && nowUtcMs < prevEndMs)
            {
                return EvaluateWindow(nowUtcMs, prevStartMs, prevEndMs, isRecurring: true);
            }
        }

        // 2. 否则定位下一场即将开启的场次（返回 Upcoming 或 Preview）
        if (_startCron.TryGetNextOccurrence(nowDto, _zoneOffset, out var nextStart))
        {
            var nextStartMs = nextStart.ToUnixTimeMilliseconds();
            return EvaluateWindow(nowUtcMs, nextStartMs, nextStartMs + _durationMs, isRecurring: true);
        }

        return new ActivityEvaluation(ActivityId, ActivityPhase.Ended, 0, 0, 0, 0, 0);
    }

    private ActivityEvaluation EvaluateWindow(long nowUtcMs, long startMs, long endMs, bool isRecurring)
    {
        var previewStartMs = startMs - _previewMs;
        var cycleId = startMs / 1000L; // 以场次开启 Unix 秒作为确定性全局期数 ID

        if (nowUtcMs >= endMs)
        {
            return new ActivityEvaluation(ActivityId, ActivityPhase.Ended, cycleId, previewStartMs, startMs, endMs, 0);
        }

        if (nowUtcMs >= startMs)
        {
            var remSec = Math.Max(0, (endMs - nowUtcMs + 999) / 1000);
            return new ActivityEvaluation(ActivityId, ActivityPhase.Active, cycleId, previewStartMs, startMs, endMs, remSec);
        }

        if (_previewMs > 0 && nowUtcMs >= previewStartMs)
        {
            var remSec = Math.Max(0, (startMs - nowUtcMs + 999) / 1000);
            return new ActivityEvaluation(ActivityId, ActivityPhase.Preview, cycleId, previewStartMs, startMs, endMs, remSec);
        }

        var targetMs = _previewMs > 0 ? previewStartMs : startMs;
        var waitSec = Math.Max(0, (targetMs - nowUtcMs + 999) / 1000);
        return new ActivityEvaluation(ActivityId, ActivityPhase.Upcoming, cycleId, previewStartMs, startMs, endMs, waitSec);
    }
}

/// <summary>
/// 多活动阶段状态变更监视器：在每秒/每 Tick 驱动时自动检测活动阶段跃迁（如 <c>Upcoming -&gt; Preview -&gt; Active -&gt; Ended</c>）并触发事件回调。
/// </summary>
public sealed class ActivityPhaseMonitor
{
    private sealed class Entry
    {
        public required ActivitySchedule Schedule;
        public required Action<ActivityPhase, ActivityEvaluation> OnPhaseChanged;
        public bool Initialized;
        public ActivityPhase LastPhase;
        public long LastCycleId;
    }

    private readonly IGameClock _clock;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>使用指定游戏逻辑时钟初始化活动监视器。</summary>
    public ActivityPhaseMonitor(IGameClock clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// 注册一个活动时间表及阶段跃迁回调；首次 <see cref="Tick()"/> 时若活动正处于 <see cref="ActivityPhase.Preview"/> 或 <see cref="ActivityPhase.Active"/>，
    /// 会自动触发一次恢复回调以便服务重启后立即重建活动现场。
    /// </summary>
    public void Register(ActivitySchedule schedule, Action<ActivityPhase, ActivityEvaluation> onPhaseChanged)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(onPhaseChanged);
        _entries[schedule.ActivityId] = new Entry
        {
            Schedule = schedule,
            OnPhaseChanged = onPhaseChanged,
        };
    }

    /// <summary>注销指定活动监视。</summary>
    public bool Unregister(string activityId) => _entries.Remove(activityId);

    /// <summary>评估全部已注册活动，并返回本次发生阶段跃迁的活动数量。</summary>
    public int Tick() => Tick(_clock.UtcNowMs);

    /// <summary>按指定 UTC 毫秒评估全部活动并触发阶段变更回调。</summary>
    public int Tick(long nowUtcMs)
    {
        var transitions = 0;
        foreach (var entry in _entries.Values)
        {
            var eval = entry.Schedule.Evaluate(nowUtcMs);
            if (!entry.Initialized)
            {
                entry.Initialized = true;
                entry.LastPhase = eval.Phase;
                entry.LastCycleId = eval.CycleId;

                // 服务在活动预告期或进行中重启时，自动触发恢复通知
                if (eval.Phase is ActivityPhase.Preview or ActivityPhase.Active)
                {
                    entry.OnPhaseChanged(ActivityPhase.Upcoming, eval);
                    transitions++;
                }
                continue;
            }

            if (eval.Phase != entry.LastPhase || eval.CycleId != entry.LastCycleId)
            {
                var oldPhase = entry.LastPhase;
                entry.LastPhase = eval.Phase;
                entry.LastCycleId = eval.CycleId;
                entry.OnPhaseChanged(oldPhase, eval);
                transitions++;
            }
        }
        return transitions;
    }
}
