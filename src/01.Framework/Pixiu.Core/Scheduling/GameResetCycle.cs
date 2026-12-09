using System.Runtime.CompilerServices;

namespace Pixiu.Scheduling;

/// <summary>
/// 游戏业务重置周期频率类型。
/// </summary>
public enum ResetFrequency : byte
{
    /// <summary>每小时整点或指定分钟重置。</summary>
    Hourly = 0,

    /// <summary>每日指定时刻重置（例如经典 MMO 每日 05:00 重置日常任务与体力）。</summary>
    Daily = 1,

    /// <summary>每周指定星期几与时刻重置（例如每周一 05:00 重置周副本、周限购与排行榜）。</summary>
    Weekly = 2,

    /// <summary>每月指定日期与时刻重置（例如每月 1 号 05:00 重置月签到与赛季商店）。</summary>
    Monthly = 3,
}

/// <summary>
/// 零 GC 游戏逻辑周期与“懒重置（Lazy Reset）”判定规则结构体。
/// </summary>
/// <remarks>
/// 解决游戏服务端“每日 05:00 / 每周一 05:00 全服重置不能扫全库”的经典难题：
/// 玩家存档只需记录上次重置的 UTC 毫秒时间戳（<c>LastResetUtcMs</c>），在登录、打开面板或领奖时调用
/// <see cref="NeedsReset"/> 即可在 <c>O(1)</c> 时间内零分配精准判断是否跨越了逻辑日/逻辑周/逻辑月。
/// </remarks>
public readonly struct GameResetRule
{
    /// <summary>重置周期类型（小时 / 日 / 周 / 月）。</summary>
    public ResetFrequency Frequency { get; }

    /// <summary>游戏服业务时区偏移（默认东八区 <c>UTC+8</c>）。</summary>
    public TimeSpan ZoneOffset { get; }

    /// <summary>每日跨天重置时刻偏移（例如 <c>05:00:00</c>；在 <see cref="ResetFrequency.Hourly"/> 模式下表示每小时的第几分钟与秒）。</summary>
    public TimeSpan ResetTimeOfDay { get; }

    /// <summary>周重置起始星期几（默认 <see cref="DayOfWeek.Monday"/>，仅 <see cref="ResetFrequency.Weekly"/> 生效）。</summary>
    public DayOfWeek WeekStartDay { get; }

    /// <summary>月重置起始日期（<c>1..28</c>，默认 1 号，仅 <see cref="ResetFrequency.Monthly"/> 生效）。</summary>
    public int MonthResetDay { get; }

    /// <summary>
    /// 初始化自定义重置周期规则。
    /// </summary>
    public GameResetRule(
        ResetFrequency frequency,
        TimeSpan? zoneOffset = null,
        TimeSpan? resetTimeOfDay = null,
        DayOfWeek weekStartDay = DayOfWeek.Monday,
        int monthResetDay = 1)
    {
        Frequency = frequency;
        ZoneOffset = zoneOffset ?? AdjustableGameClock.DefaultUtcPlus8;
        ResetTimeOfDay = resetTimeOfDay ?? TimeSpan.Zero;
        WeekStartDay = weekStartDay;
        MonthResetDay = Math.Clamp(monthResetDay, 1, 28);
    }

    /// <summary>快捷构造“每日 <paramref name="hour"/>:<paramref name="minute"/>”重置规则（如每日凌晨 05:00）。</summary>
    public static GameResetRule DailyAt(int hour = 5, int minute = 0, TimeSpan? zoneOffset = null) =>
        new(ResetFrequency.Daily, zoneOffset, new TimeSpan(hour, minute, 0));

    /// <summary>快捷构造“每周 <paramref name="day"/> <paramref name="hour"/>:<paramref name="minute"/>”重置规则（如每周一 05:00）。</summary>
    public static GameResetRule WeeklyAt(DayOfWeek day = DayOfWeek.Monday, int hour = 5, int minute = 0, TimeSpan? zoneOffset = null) =>
        new(ResetFrequency.Weekly, zoneOffset, new TimeSpan(hour, minute, 0), weekStartDay: day);

    /// <summary>快捷构造“每月 <paramref name="dayOfMonth"/> 号 <paramref name="hour"/>:<paramref name="minute"/>”重置规则（如每月 1 号 05:00）。</summary>
    public static GameResetRule MonthlyAt(int dayOfMonth = 1, int hour = 5, int minute = 0, TimeSpan? zoneOffset = null) =>
        new(ResetFrequency.Monthly, zoneOffset, new TimeSpan(hour, minute, 0), monthResetDay: dayOfMonth);

    /// <summary>快捷构造“每小时第 <paramref name="minute"/> 分”重置规则。</summary>
    public static GameResetRule HourlyAt(int minute = 0, TimeSpan? zoneOffset = null) =>
        new(ResetFrequency.Hourly, zoneOffset, new TimeSpan(0, minute, 0));

    /// <summary>
    /// 判断上次重置时间戳 <paramref name="lastResetUtcMs"/> 相对当前时刻 <paramref name="nowUtcMs"/> 是否已跨越逻辑周期并需要执行重置（零 GC）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool NeedsReset(long lastResetUtcMs, long nowUtcMs) =>
        lastResetUtcMs < GetCurrentCycleStartUtcMs(nowUtcMs);

    /// <summary>
    /// 计算 <paramref name="nowUtcMs"/> 所处的当前逻辑周期起点（UTC 毫秒时间戳）。
    /// </summary>
    public long GetCurrentCycleStartUtcMs(long nowUtcMs)
    {
        var startLocal = GetCurrentCycleStartLocal(nowUtcMs);
        return new DateTimeOffset(startLocal, ZoneOffset).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// 计算下一次重置发生时的精确 UTC 毫秒时间戳（常用于前端显示“距日常刷新倒计时”）。
    /// </summary>
    public long GetNextResetUtcMs(long nowUtcMs)
    {
        var startLocal = GetCurrentCycleStartLocal(nowUtcMs);
        var nextLocal = Frequency switch
        {
            ResetFrequency.Hourly => startLocal.AddHours(1),
            ResetFrequency.Daily => startLocal.AddDays(1),
            ResetFrequency.Weekly => startLocal.AddDays(7),
            ResetFrequency.Monthly => startLocal.AddMonths(1),
            _ => startLocal.AddDays(1),
        };
        return new DateTimeOffset(nextLocal, ZoneOffset).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// 返回当前逻辑周期的确定性人类可读数字标识（零字符串分配，可直接作数据库/Redis 复合键）：
    /// <list type="bullet">
    ///   <item>Hourly：<c>yyyyMMddHH</c>（例如 <c>2026120720</c>）</item>
    ///   <item>Daily：<c>yyyyMMdd</c>（例如 <c>20261207</c>；注意 12 月 8 日 04:59 在 05:00 重置规则下仍返回 <c>20261207</c>）</item>
    ///   <item>Weekly：该逻辑周起始日的 <c>yyyyMMdd</c>（跨年单调唯一，无 ISO 53 周歧义）</item>
    ///   <item>Monthly：<c>yyyyMM</c>（例如 <c>202612</c>）</item>
    /// </list>
    /// </summary>
    public long GetCycleKey(long nowUtcMs)
    {
        var start = GetCurrentCycleStartLocal(nowUtcMs);
        return Frequency switch
        {
            ResetFrequency.Hourly => ((long)start.Year * 1000000L) + (start.Month * 10000L) + (start.Day * 100L) + start.Hour,
            ResetFrequency.Daily => (start.Year * 10000L) + (start.Month * 100L) + start.Day,
            ResetFrequency.Weekly => (start.Year * 10000L) + (start.Month * 100L) + start.Day,
            ResetFrequency.Monthly => (start.Year * 100L) + start.Month,
            _ => (start.Year * 10000L) + (start.Month * 100L) + start.Day,
        };
    }

    /// <summary>
    /// 计算开服第几天（1-based：开服当天返回 1，跨过每日重置时刻后变为 2），常用于七日签到与开服冲榜活动判定。
    /// </summary>
    public static int GetServerOpenDay(long serverOpenUtcMs, long nowUtcMs, int dailyResetHour = 0, TimeSpan? zoneOffset = null)
    {
        if (nowUtcMs < serverOpenUtcMs) return 0;
        var daily = DailyAt(dailyResetHour, 0, zoneOffset);
        var openDayStart = daily.GetCurrentCycleStartLocal(serverOpenUtcMs);
        var nowDayStart = daily.GetCurrentCycleStartLocal(nowUtcMs);
        return (int)(nowDayStart - openDayStart).TotalDays + 1;
    }

    private DateTime GetCurrentCycleStartLocal(long nowUtcMs)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs).ToOffset(ZoneOffset).DateTime;

        switch (Frequency)
        {
            case ResetFrequency.Hourly:
            {
                var candidate = new DateTime(local.Year, local.Month, local.Day, local.Hour, ResetTimeOfDay.Minutes, ResetTimeOfDay.Seconds, DateTimeKind.Unspecified);
                return local >= candidate ? candidate : candidate.AddHours(-1);
            }

            case ResetFrequency.Daily:
            {
                var candidate = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified) + ResetTimeOfDay;
                return local >= candidate ? candidate : candidate.AddDays(-1);
            }

            case ResetFrequency.Weekly:
            {
                var diff = ((int)local.DayOfWeek - (int)WeekStartDay + 7) % 7;
                var weekDayDate = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified).AddDays(-diff);
                var candidate = weekDayDate + ResetTimeOfDay;
                return local >= candidate ? candidate : candidate.AddDays(-7);
            }

            case ResetFrequency.Monthly:
            {
                var candidate = new DateTime(local.Year, local.Month, MonthResetDay, 0, 0, 0, DateTimeKind.Unspecified) + ResetTimeOfDay;
                return local >= candidate ? candidate : candidate.AddMonths(-1);
            }

            default:
                return local.Date;
        }
    }
}
