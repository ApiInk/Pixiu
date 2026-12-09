using Pixiu.Scheduling;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 日历 Cron 调度器、可调游戏时钟、每日/每周/每月懒重置周期以及活动时间窗口（含中途重启恢复）单元测试套件。
/// </summary>
public sealed class CalendarSchedulingTests
{
    private static readonly TimeSpan UtcPlus8 = TimeSpan.FromHours(8);

    private static DateTimeOffset Local8(int y, int m, int d, int hh = 0, int mm = 0, int ss = 0) =>
        new(y, m, d, hh, mm, ss, UtcPlus8);

    [Fact]
    public void CronExpression_5Field_6Field_Weekend_LeapYear_NextAndPrevious()
    {
        // 1. 每晚 20:00（5 位 Cron）
        var daily20 = CronExpression.Parse("0 20 * * *");
        Assert.False(daily20.HasSecondsField);
        Assert.True(daily20.TryGetNextOccurrence(Local8(2026, 12, 7, 19, 59, 59), UtcPlus8, out var next1));
        Assert.Equal(Local8(2026, 12, 7, 20, 0, 0), next1);

        Assert.True(daily20.TryGetNextOccurrence(Local8(2026, 12, 7, 20, 0, 0), UtcPlus8, out var next2));
        Assert.Equal(Local8(2026, 12, 8, 20, 0, 0), next2);

        // 向前搜索：20:15 反推今天 20:00；19:59 反推昨天 20:00
        Assert.True(daily20.TryGetPreviousOccurrence(Local8(2026, 12, 7, 20, 15, 0), UtcPlus8, out var prev1));
        Assert.Equal(Local8(2026, 12, 7, 20, 0, 0), prev1);
        Assert.True(daily20.TryGetPreviousOccurrence(Local8(2026, 12, 7, 19, 59, 59), UtcPlus8, out var prev2));
        Assert.Equal(Local8(2026, 12, 6, 20, 0, 0), prev2);

        // 2. 每周六 20:00（数字 6 与缩写 SAT 等价）；2026-12-07 是周一 -> 下一个周六是 2026-12-12
        var satCron = CronExpression.Parse("0 20 * * SAT");
        Assert.True(satCron.TryGetNextOccurrence(Local8(2026, 12, 7, 10, 0, 0), UtcPlus8, out var satNext));
        Assert.Equal(Local8(2026, 12, 12, 20, 0, 0), satNext);

        // 周日 0 与 7 等价
        var sun0 = CronExpression.Parse("0 12 * * 0");
        var sun7 = CronExpression.Parse("0 12 * * 7");
        Assert.True(sun0.TryGetNextOccurrence(Local8(2026, 12, 7, 0, 0, 0), UtcPlus8, out var s0));
        Assert.True(sun7.TryGetNextOccurrence(Local8(2026, 12, 7, 0, 0, 0), UtcPlus8, out var s7));
        Assert.Equal(s0, s7);
        Assert.Equal(DayOfWeek.Sunday, s0.DayOfWeek);

        // 3. 6 位秒级 Cron（每晚 19:59:30）与闰年 2 月 29 日精准跳跃
        var secCron = CronExpression.Parse("30 59 19 * * *");
        Assert.True(secCron.HasSecondsField);
        Assert.True(secCron.TryGetNextOccurrence(Local8(2026, 12, 7, 19, 59, 0), UtcPlus8, out var secNext));
        Assert.Equal(Local8(2026, 12, 7, 19, 59, 30), secNext);

        var leapCron = CronExpression.Parse("0 0 29 2 *");
        Assert.True(leapCron.TryGetNextOccurrence(Local8(2026, 12, 7, 0, 0, 0), UtcPlus8, out var leapNext));
        Assert.Equal(Local8(2028, 2, 29, 0, 0, 0), leapNext);

        // 非法表达式被安全拒绝
        Assert.False(CronExpression.TryParse("invalid cron", out _));
        Assert.False(CronExpression.TryParse("60 20 * * *", out _));
    }

    [Fact]
    public void GameResetRule_Daily0500_WeeklyMonday0500_Monthly1st0500_AndServerOpenDay()
    {
        // 1. 每日凌晨 05:00 跨天（UTC+8）
        var daily5 = GameResetRule.DailyAt(hour: 5, minute: 0, UtcPlus8);
        var dec07_0459 = Local8(2026, 12, 7, 4, 59, 59).ToUnixTimeMilliseconds();
        var dec07_0500 = Local8(2026, 12, 7, 5, 0, 0).ToUnixTimeMilliseconds();
        var dec06_2000 = Local8(2026, 12, 6, 20, 0, 0).ToUnixTimeMilliseconds();

        Assert.Equal(20261206L, daily5.GetCycleKey(dec06_2000));
        Assert.Equal(20261206L, daily5.GetCycleKey(dec07_0459)); // 04:59 仍属前一个逻辑日！
        Assert.False(daily5.NeedsReset(dec06_2000, dec07_0459));

        Assert.Equal(20261207L, daily5.GetCycleKey(dec07_0500)); // 05:00 正式跨天
        Assert.True(daily5.NeedsReset(dec06_2000, dec07_0500));
        Assert.Equal(Local8(2026, 12, 8, 5, 0, 0).ToUnixTimeMilliseconds(), daily5.GetNextResetUtcMs(dec07_0500));

        // 2. 每周一 05:00 跨周（2026-12-07 是周一）
        var weeklyMon5 = GameResetRule.WeeklyAt(DayOfWeek.Monday, hour: 5, minute: 0, UtcPlus8);
        var prevMon = Local8(2026, 11, 30, 10, 0, 0).ToUnixTimeMilliseconds();
        var sunNight = Local8(2026, 12, 6, 23, 59, 59).ToUnixTimeMilliseconds();
        Assert.Equal(20261130L, weeklyMon5.GetCycleKey(prevMon));
        Assert.Equal(20261130L, weeklyMon5.GetCycleKey(sunNight));
        Assert.Equal(20261130L, weeklyMon5.GetCycleKey(dec07_0459)); // 周一 04:59 仍属上周！
        Assert.False(weeklyMon5.NeedsReset(prevMon, dec07_0459));

        Assert.Equal(20261207L, weeklyMon5.GetCycleKey(dec07_0500)); // 周一 05:00 正式跨周！
        Assert.True(weeklyMon5.NeedsReset(prevMon, dec07_0500));

        // 3. 每月 1 号 05:00 跨月（玩家离线 3 个月上线精准判定需重置）
        var monthly5 = GameResetRule.MonthlyAt(dayOfMonth: 1, hour: 5, minute: 0, UtcPlus8);
        var sep15 = Local8(2026, 9, 15, 12, 0, 0).ToUnixTimeMilliseconds();
        var dec01_0459 = Local8(2026, 12, 1, 4, 59, 59).ToUnixTimeMilliseconds();
        var dec01_0500 = Local8(2026, 12, 1, 5, 0, 0).ToUnixTimeMilliseconds();
        Assert.Equal(202611L, monthly5.GetCycleKey(dec01_0459));
        Assert.Equal(202612L, monthly5.GetCycleKey(dec01_0500));
        Assert.True(monthly5.NeedsReset(sep15, dec01_0500));

        // 4. 开服天数计算（以 05:00 为跨天点：12-01 10:00 开服 -> 12-02 04:59 仍第 1 天，12-02 05:00 第 2 天）
        var serverOpen = Local8(2026, 12, 1, 10, 0, 0).ToUnixTimeMilliseconds();
        Assert.Equal(1, GameResetRule.GetServerOpenDay(serverOpen, Local8(2026, 12, 1, 23, 0, 0).ToUnixTimeMilliseconds(), dailyResetHour: 5, UtcPlus8));
        Assert.Equal(1, GameResetRule.GetServerOpenDay(serverOpen, Local8(2026, 12, 2, 4, 59, 59).ToUnixTimeMilliseconds(), dailyResetHour: 5, UtcPlus8));
        Assert.Equal(2, GameResetRule.GetServerOpenDay(serverOpen, Local8(2026, 12, 2, 5, 0, 0).ToUnixTimeMilliseconds(), dailyResetHour: 5, UtcPlus8));
        Assert.Equal(7, GameResetRule.GetServerOpenDay(serverOpen, Local8(2026, 12, 7, 20, 0, 0).ToUnixTimeMilliseconds(), dailyResetHour: 5, UtcPlus8));
    }

    [Fact]
    public void CalendarScheduler_GmTimeTravel_MisfirePolicies_AndRestartDedup()
    {
        var clock = new AdjustableGameClock(UtcPlus8);
        clock.FreezeAtLocal(new DateTime(2026, 12, 7, 19, 59, 50));

        var scheduler = new CalendarScheduler(clock);
        var skipFires = new List<CalendarJobContext>();
        var onceFires = new List<CalendarJobContext>();
        var allFires = new List<CalendarJobContext>();

        scheduler.RegisterJob("skip-20", "0 20 * * *", skipFires.Add, MisfirePolicy.Skip);
        scheduler.RegisterJob("once-20", "0 20 * * *", onceFires.Add, MisfirePolicy.FireOnce);
        scheduler.RegisterJob("all-20", "0 20 * * *", allFires.Add, MisfirePolicy.FireAll);

        // 1. 19:59:50 尚未到点
        Assert.Equal(0, scheduler.Tick());

        // 2. GM 推进 10 秒 -> 20:00:00 三个任务准点各触发一次
        clock.AdvanceBy(TimeSpan.FromSeconds(10));
        Assert.Equal(3, scheduler.Tick());
        Assert.Single(skipFires);
        Assert.Single(onceFires);
        Assert.Single(allFires);
        Assert.False(onceFires[0].IsMisfireCatchUp);

        // 3. 模拟服务器停服维护 3 天零 1 小时（错过 12-08、12-09、12-10 三次 20:00 触发点）
        clock.AdvanceBy(TimeSpan.FromDays(3) + TimeSpan.FromHours(1));
        scheduler.Tick();

        Assert.Single(skipFires);        // Skip：跳过全部错过点，保持 1 次
        Assert.Equal(2, onceFires.Count); // FireOnce：仅补触发 1 次（总计 2 次）
        Assert.True(onceFires[1].IsMisfireCatchUp);
        Assert.Equal(Local8(2026, 12, 10, 20, 0, 0).ToUnixTimeMilliseconds(), onceFires[1].ScheduledUtcMs);
        Assert.Equal(4, allFires.Count);  // FireAll：补齐全部 3 次（总计 4 次）

        // 4. 重启后传入持久化的 lastTriggeredUtcMs -> 绝不重复触发已执行过的 12-10 20:00
        Assert.True(scheduler.TryGetLastTriggeredUtcMs("once-20", out var persistedLast));
        var restarted = new CalendarScheduler(clock);
        var restartedCount = 0;
        restarted.RegisterJob("once-20", "0 20 * * *", _ => restartedCount++, MisfirePolicy.FireOnce, lastTriggeredUtcMs: persistedLast);
        Assert.Equal(0, restarted.Tick());
        Assert.Equal(0, restartedCount);
    }

    [Fact]
    public void ActivitySchedule_WeeklyCronRestartRecovery_ServerOpenDay3_FixedWindow_AndMonitor()
    {
        // 1. 周期全服限时活动：每周六 20:00~21:00，提前 10 分钟（19:50）预告
        var weeklyEvent = ActivitySchedule.RecurringCron(
            activityId: "weekly-world-event",
            startCronExpression: "0 20 * * 6",
            duration: TimeSpan.FromHours(1),
            previewDuration: TimeSpan.FromMinutes(10),
            zoneOffset: UtcPlus8);

        // 周六 19:40 -> Upcoming（距离 19:50 预告 600s）
        var e1 = weeklyEvent.Evaluate(Local8(2026, 12, 12, 19, 40, 0).ToUnixTimeMilliseconds());
        Assert.Equal(ActivityPhase.Upcoming, e1.Phase);
        Assert.False(e1.IsOpen);
        Assert.Equal(600, e1.SecondsToNextTransition);

        // 周六 19:55 -> Preview（距离 20:00 开启 300s）
        var e2 = weeklyEvent.Evaluate(Local8(2026, 12, 12, 19, 55, 0).ToUnixTimeMilliseconds());
        Assert.Equal(ActivityPhase.Preview, e2.Phase);
        Assert.Equal(300, e2.SecondsToNextTransition);
        Assert.Equal(e1.CycleId, e2.CycleId);

        // 周六 20:15 -> 模拟服务器在活动中途崩溃重启！新监视器首 Tick 立即恢复 Active 状态与 45 分钟剩余时长
        var clock = new AdjustableGameClock(UtcPlus8);
        clock.FreezeAtLocal(new DateTime(2026, 12, 12, 20, 15, 0));
        var monitor = new ActivityPhaseMonitor(clock);
        var events = new List<(ActivityPhase Old, ActivityPhase New, long CycleId)>();
        monitor.Register(weeklyEvent, (oldP, eval) => events.Add((oldP, eval.Phase, eval.CycleId)));

        Assert.Equal(1, monitor.Tick());
        Assert.Single(events);
        Assert.Equal(ActivityPhase.Active, events[0].New);

        var eActive = weeklyEvent.Evaluate(clock.UtcNowMs);
        Assert.True(eActive.IsOpen);
        Assert.Equal(45 * 60, eActive.SecondsToNextTransition);
        Assert.Equal(e1.CycleId, eActive.CycleId);

        // 周六 21:00 -> 本场活动结束，自动滚动至下周六 Upcoming 且期数 CycleId 递增变化
        clock.FreezeAtLocal(new DateTime(2026, 12, 12, 21, 0, 0));
        Assert.Equal(1, monitor.Tick());
        Assert.Equal(ActivityPhase.Upcoming, events[1].New);
        Assert.True(events[1].CycleId > eActive.CycleId);

        // 2. 开服第 3 天 20:00~21:00 首场大型跨区活动（2026-12-01 10:00 开服 -> 第 3 天是 2026-12-03）
        var openMs = Local8(2026, 12, 1, 10, 0, 0).ToUnixTimeMilliseconds();
        var firstEvent = ActivitySchedule.ServerOpenDays(
            activityId: "launch-day3-event",
            serverOpenUtcMs: openMs,
            startDay1Based: 3,
            duration: TimeSpan.FromHours(1),
            startTimeOfDay: TimeSpan.FromHours(20),
            previewDuration: TimeSpan.FromMinutes(15),
            dailyResetHour: 0,
            zoneOffset: UtcPlus8);

        Assert.Equal(ActivityPhase.Preview, firstEvent.Evaluate(Local8(2026, 12, 3, 19, 50, 0).ToUnixTimeMilliseconds()).Phase);
        Assert.Equal(ActivityPhase.Active, firstEvent.Evaluate(Local8(2026, 12, 3, 20, 30, 0).ToUnixTimeMilliseconds()).Phase);
        Assert.Equal(ActivityPhase.Ended, firstEvent.Evaluate(Local8(2026, 12, 3, 21, 0, 0).ToUnixTimeMilliseconds()).Phase);

        // 3. 固定日期限时活动
        var holiday = ActivitySchedule.FixedWindow(
            "xmas-2026",
            new DateTime(2026, 12, 24, 0, 0, 0),
            new DateTime(2026, 12, 27, 0, 0, 0),
            previewDuration: TimeSpan.FromHours(12),
            zoneOffset: UtcPlus8);
        Assert.Equal(ActivityPhase.Preview, holiday.Evaluate(Local8(2026, 12, 23, 18, 0, 0).ToUnixTimeMilliseconds()).Phase);
        Assert.Equal(ActivityPhase.Active, holiday.Evaluate(Local8(2026, 12, 25, 12, 0, 0).ToUnixTimeMilliseconds()).Phase);
        Assert.Equal(ActivityPhase.Ended, holiday.Evaluate(Local8(2026, 12, 27, 0, 0, 1).ToUnixTimeMilliseconds()).Phase);
    }
}
