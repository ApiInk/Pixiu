using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pixiu.Scheduling;

/// <summary>
/// 零外部依赖、基于位掩码的高性能 Cron 表达式解析与求值引擎（100% NativeAOT，求值零堆分配）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>同时兼容 <b>5 位标准 Unix Cron</b>（<c>分 时 日 月 周</c>，秒固定为 0，例如 <c>"0 20 * * 6"</c> 表示每周六 20:00:00）
///   与 <b>6 位秒级 Cron</b>（<c>秒 分 时 日 月 周</c>，例如 <c>"30 59 19 * * *"</c> 表示每晚 19:59:30）。</item>
///   <item>完整支持通配符 <c>*</c>、步长 <c>*/5</c>、闭区间 <c>1-5</c>、区间步长 <c>10-50/10</c>、逗号列表 <c>1,3,5</c>、
///   周日兼容 <c>0</c> 与 <c>7</c> 以及英文缩写（<c>SUN..SAT</c>、<c>JAN..DEC</c>）。</item>
///   <item>同时提供向后搜索 <see cref="TryGetNextOccurrence"/> 与向前搜索 <see cref="TryGetPreviousOccurrence"/>，
///   以便活动时间窗口在服务器中途重启后精准反推当前是否正处于活动进行中。</item>
/// </list>
/// </remarks>
public sealed class CronExpression
{
    private readonly ulong _secondsMask;     // bit 0..59
    private readonly ulong _minutesMask;     // bit 0..59
    private readonly uint _hoursMask;        // bit 0..23
    private readonly uint _daysOfMonthMask;  // bit 1..31
    private readonly ushort _monthsMask;     // bit 1..12
    private readonly byte _daysOfWeekMask;   // bit 0..6 (0=Sunday .. 6=Saturday)
    private readonly bool _domWildcard;
    private readonly bool _dowWildcard;

    /// <summary>原始 Cron 表达式字符串。</summary>
    public string Expression { get; }

    /// <summary>指示该表达式是否为 6 位秒级精度。</summary>
    public bool HasSecondsField { get; }

    private CronExpression(
        string expression,
        bool hasSeconds,
        ulong secondsMask,
        ulong minutesMask,
        uint hoursMask,
        uint daysOfMonthMask,
        ushort monthsMask,
        byte daysOfWeekMask,
        bool domWildcard,
        bool dowWildcard)
    {
        Expression = expression;
        HasSecondsField = hasSeconds;
        _secondsMask = secondsMask;
        _minutesMask = minutesMask;
        _hoursMask = hoursMask;
        _daysOfMonthMask = daysOfMonthMask;
        _monthsMask = monthsMask;
        _daysOfWeekMask = daysOfWeekMask;
        _domWildcard = domWildcard;
        _dowWildcard = dowWildcard;
    }

    /// <summary>
    /// 解析 5 位或 6 位 Cron 表达式；格式非法时抛出 <see cref="FormatException"/>。
    /// </summary>
    public static CronExpression Parse(string expression)
    {
        if (!TryParse(expression, out var result, out var error))
        {
            throw new FormatException($"Invalid Cron expression '{expression}': {error}");
        }
        return result!;
    }

    /// <summary>
    /// 尝试解析 5 位或 6 位 Cron 表达式。
    /// </summary>
    public static bool TryParse(string? expression, out CronExpression? result) =>
        TryParse(expression, out result, out _);

    private static bool TryParse(string? expression, out CronExpression? result, out string error)
    {
        result = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "Expression is null or empty.";
            return false;
        }

        var parts = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is not (5 or 6))
        {
            error = $"Expected 5 or 6 fields, found {parts.Length}.";
            return false;
        }

        var hasSeconds = parts.Length == 6;
        var offset = hasSeconds ? 1 : 0;

        ulong secMask = 1UL; // 5 位模式秒固定为 0
        if (hasSeconds && !TryParseField(parts[0], 0, 59, false, false, out secMask, out _, out error))
            return false;

        if (!TryParseField(parts[offset + 0], 0, 59, false, false, out var minMask, out _, out error))
            return false;
        if (!TryParseField(parts[offset + 1], 0, 23, false, false, out var hourMask, out _, out error))
            return false;
        if (!TryParseField(parts[offset + 2], 1, 31, false, false, out var domMask, out var domWild, out error))
            return false;
        if (!TryParseField(parts[offset + 3], 1, 12, isMonth: true, isDow: false, out var monMask, out _, out error))
            return false;
        if (!TryParseField(parts[offset + 4], 0, 7, isMonth: false, isDow: true, out var dowRaw, out var dowWild, out error))
            return false;

        // 规范化星期日：bit 7 合并到 bit 0
        if ((dowRaw & (1UL << 7)) != 0)
        {
            dowRaw = (dowRaw & ~(1UL << 7)) | 1UL;
        }

        result = new CronExpression(
            expression.Trim(),
            hasSeconds,
            secMask,
            minMask,
            (uint)hourMask,
            (uint)domMask,
            (ushort)monMask,
            (byte)dowRaw,
            domWild,
            dowWild);
        return true;
    }

    /// <summary>
    /// 判断指定的业务本地时刻是否精确匹配本 Cron 表达式（精确到秒）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MatchesLocal(DateTime localTime) =>
        MatchesDay(localTime.Year, localTime.Month, localTime.Day) &&
        ((_hoursMask & (1U << localTime.Hour)) != 0) &&
        ((_minutesMask & (1UL << localTime.Minute)) != 0) &&
        ((_secondsMask & (1UL << localTime.Second)) != 0);

    /// <summary>
    /// 在指定游戏业务时区下，查找严格晚于 <paramref name="afterExclusiveUtc"/> 的下一次触发时刻（零堆分配）。
    /// </summary>
    /// <param name="afterExclusiveUtc">起始基准时刻（不包含该秒本身）。</param>
    /// <param name="zoneOffset">游戏业务时区偏移（如 <c>UTC+8</c>）。</param>
    /// <param name="nextOccurrence">输出下一次触发时刻（携带 <paramref name="zoneOffset"/>）。</param>
    /// <returns>若在未来 8 年内存在合法触发点返回 <see langword="true"/>（支持闰年 2 月 29 日）；否则返回 <see langword="false"/>。</returns>
    public bool TryGetNextOccurrence(DateTimeOffset afterExclusiveUtc, TimeSpan zoneOffset, out DateTimeOffset nextOccurrence)
    {
        var local = afterExclusiveUtc.ToOffset(zoneOffset).DateTime;
        // 截断毫秒并严格递增 1 秒
        var baseTime = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, DateTimeKind.Unspecified);
        var t = baseTime >= DateTime.MaxValue.AddSeconds(-1) ? DateTime.MaxValue : baseTime.AddSeconds(1);
        var maxYear = Math.Min(9999, t.Year + 8);

        while (t.Year <= maxYear)
        {
            // 1. 匹配月份
            if (!TryFindNextBit(_monthsMask, t.Month, 12, out var nextMonth))
            {
                if (t.Year >= 9999) break;
                t = new DateTime(t.Year + 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
                continue;
            }
            if (nextMonth != t.Month)
            {
                t = new DateTime(t.Year, nextMonth, 1, 0, 0, 0, DateTimeKind.Unspecified);
                continue;
            }

            // 2. 匹配日期（同时考虑当月天数与 DOM/DOW 规则）
            if (!MatchesDay(t.Year, t.Month, t.Day))
            {
                t = new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Unspecified).AddDays(1);
                continue;
            }

            // 3. 匹配小时
            if (!TryFindNextBit(_hoursMask, t.Hour, 23, out var nextHour))
            {
                t = new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Unspecified).AddDays(1);
                continue;
            }
            if (nextHour != t.Hour)
            {
                t = new DateTime(t.Year, t.Month, t.Day, nextHour, 0, 0, DateTimeKind.Unspecified);
                continue;
            }

            // 4. 匹配分钟
            if (!TryFindNextBit(_minutesMask, t.Minute, 59, out var nextMinute))
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Unspecified).AddHours(1);
                continue;
            }
            if (nextMinute != t.Minute)
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, nextMinute, 0, DateTimeKind.Unspecified);
                continue;
            }

            // 5. 匹配秒
            if (!TryFindNextBit(_secondsMask, t.Second, 59, out var nextSecond))
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);
                continue;
            }

            var matched = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, nextSecond, DateTimeKind.Unspecified);
            nextOccurrence = new DateTimeOffset(matched, zoneOffset);
            return true;
        }

        nextOccurrence = default;
        return false;
    }

    /// <summary>
    /// 在指定游戏业务时区下，查找早于或等于 <paramref name="atOrBeforeInclusiveUtc"/> 的最近一次触发时刻（零堆分配）。
    /// 常用于服务器中途重启后反推“当前是否正处于某周期活动窗口内”。
    /// </summary>
    public bool TryGetPreviousOccurrence(DateTimeOffset atOrBeforeInclusiveUtc, TimeSpan zoneOffset, out DateTimeOffset previousOccurrence)
    {
        var local = atOrBeforeInclusiveUtc.ToOffset(zoneOffset).DateTime;
        var t = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, DateTimeKind.Unspecified);
        var minYear = Math.Max(1970, t.Year - 8);

        while (t.Year >= minYear)
        {
            // 1. 向前匹配月份
            if (!TryFindPrevBit(_monthsMask, t.Month, 1, out var prevMonth))
            {
                if (t.Year <= minYear) break;
                t = new DateTime(t.Year - 1, 12, 31, 23, 59, 59, DateTimeKind.Unspecified);
                continue;
            }
            if (prevMonth != t.Month)
            {
                var lastDay = DateTime.DaysInMonth(t.Year, prevMonth);
                t = new DateTime(t.Year, prevMonth, lastDay, 23, 59, 59, DateTimeKind.Unspecified);
                continue;
            }

            // 2. 向前匹配日期
            if (!MatchesDay(t.Year, t.Month, t.Day))
            {
                t = new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Unspecified).AddSeconds(-1);
                continue;
            }

            // 3. 向前匹配小时
            if (!TryFindPrevBit(_hoursMask, t.Hour, 0, out var prevHour))
            {
                t = new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Unspecified).AddSeconds(-1);
                continue;
            }
            if (prevHour != t.Hour)
            {
                t = new DateTime(t.Year, t.Month, t.Day, prevHour, 59, 59, DateTimeKind.Unspecified);
                continue;
            }

            // 4. 向前匹配分钟
            if (!TryFindPrevBit(_minutesMask, t.Minute, 0, out var prevMinute))
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Unspecified).AddSeconds(-1);
                continue;
            }
            if (prevMinute != t.Minute)
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, prevMinute, 59, DateTimeKind.Unspecified);
                continue;
            }

            // 5. 向前匹配秒
            if (!TryFindPrevBit(_secondsMask, t.Second, 0, out var prevSecond))
            {
                t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, DateTimeKind.Unspecified).AddSeconds(-1);
                continue;
            }

            var matched = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, prevSecond, DateTimeKind.Unspecified);
            previousOccurrence = new DateTimeOffset(matched, zoneOffset);
            return true;
        }

        previousOccurrence = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesDay(int year, int month, int day)
    {
        if ((_monthsMask & (1 << month)) == 0) return false;
        var domHit = (_daysOfMonthMask & (1U << day)) != 0;
        var dow = (int)new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified).DayOfWeek;
        var dowHit = (_daysOfWeekMask & (1 << dow)) != 0;

        if (_domWildcard && _dowWildcard) return true;
        if (_domWildcard) return dowHit;
        if (_dowWildcard) return domHit;
        // 标准 Vixie Cron 规范：DOM 与 DOW 同时受限时取并集（满足其一即触发）
        return domHit || dowHit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFindNextBit(ulong mask, int fromInclusive, int maxBit, out int found)
    {
        if (fromInclusive > maxBit)
        {
            found = 0;
            return false;
        }
        var shifted = mask >> fromInclusive;
        if (shifted == 0)
        {
            found = 0;
            return false;
        }
        var idx = fromInclusive + BitOperations.TrailingZeroCount(shifted);
        if (idx > maxBit)
        {
            found = 0;
            return false;
        }
        found = idx;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFindPrevBit(ulong mask, int fromInclusive, int minBit, out int found)
    {
        if (fromInclusive < minBit)
        {
            found = 0;
            return false;
        }
        var keepMask = fromInclusive >= 63 ? ulong.MaxValue : ((1UL << (fromInclusive + 1)) - 1UL);
        var masked = mask & keepMask;
        if (masked == 0)
        {
            found = 0;
            return false;
        }
        var idx = 63 - BitOperations.LeadingZeroCount(masked);
        if (idx < minBit)
        {
            found = 0;
            return false;
        }
        found = idx;
        return true;
    }

    private static bool TryParseField(
        string field,
        int min,
        int max,
        bool isMonth,
        bool isDow,
        out ulong mask,
        out bool isWildcard,
        out string error)
    {
        mask = 0;
        isWildcard = field is "*" or "?";
        error = string.Empty;

        if (isWildcard)
        {
            for (var v = min; v <= max; v++) mask |= 1UL << v;
            return true;
        }

        var segments = field.Split(',', StringSplitOptions.TrimEntries);
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg))
            {
                error = $"Empty segment in field '{field}'.";
                return false;
            }

            var step = 1;
            var rangePart = seg;
            var slashIdx = seg.IndexOf('/');
            if (slashIdx >= 0)
            {
                rangePart = seg[..slashIdx];
                if (!int.TryParse(seg[(slashIdx + 1)..], out step) || step <= 0)
                {
                    error = $"Invalid step in '{seg}'.";
                    return false;
                }
            }

            int start, end;
            if (rangePart is "*" or "?")
            {
                start = min;
                end = max;
            }
            else
            {
                var dashIdx = rangePart.IndexOf('-');
                if (dashIdx >= 0)
                {
                    if (!TryParseValue(rangePart[..dashIdx], isMonth, isDow, out start) ||
                        !TryParseValue(rangePart[(dashIdx + 1)..], isMonth, isDow, out end))
                    {
                        error = $"Invalid range '{rangePart}'.";
                        return false;
                    }
                }
                else
                {
                    if (!TryParseValue(rangePart, isMonth, isDow, out start))
                    {
                        error = $"Invalid token '{rangePart}'.";
                        return false;
                    }
                    end = slashIdx >= 0 ? max : start;
                }
            }

            if (start < min || end > max || start > end)
            {
                error = $"Value range {start}-{end} out of bounds [{min}, {max}].";
                return false;
            }

            for (var v = start; v <= end; v += step)
            {
                mask |= 1UL << v;
            }
        }

        return mask != 0;
    }

    private static bool TryParseValue(string token, bool isMonth, bool isDow, out int value)
    {
        if (int.TryParse(token, out value)) return true;

        if (isMonth)
        {
            value = token.ToUpperInvariant() switch
            {
                "JAN" => 1, "FEB" => 2, "MAR" => 3, "APR" => 4,
                "MAY" => 5, "JUN" => 6, "JUL" => 7, "AUG" => 8,
                "SEP" => 9, "OCT" => 10, "NOV" => 11, "DEC" => 12,
                _ => -1,
            };
            return value >= 0;
        }

        if (isDow)
        {
            value = token.ToUpperInvariant() switch
            {
                "SUN" => 0, "MON" => 1, "TUE" => 2, "WED" => 3,
                "THU" => 4, "FRI" => 5, "SAT" => 6,
                _ => -1,
            };
            return value >= 0;
        }

        value = -1;
        return false;
    }

    /// <inheritdoc />
    public override string ToString() => Expression;
}
