using System;
using System.Globalization;

namespace Yomori.Domain.Calendar;

/// <summary>调用方采样的只读时间快照；规则不读取系统时钟或本地时区。</summary>
public sealed record CalendarTimeSnapshot
{
    public CalendarTimeSnapshot(DateTimeOffset instant, DateTime localWall, string? timeZoneId, TimeSpan utcOffset)
    {
        Instant = instant;
        LocalWall = DateTime.SpecifyKind(localWall, DateTimeKind.Unspecified);
        TimeZoneId = timeZoneId ?? string.Empty;
        UtcOffset = utcOffset;
    }

    public DateTimeOffset Instant { get; }
    public DateTime LocalWall { get; }
    public string TimeZoneId { get; }
    public TimeSpan UtcOffset { get; }
    public DateOnly Day => DateOnly.FromDateTime(LocalWall);
}

public enum CalendarTickKind
{
    Normal,
    ClockJump,
    TimeZoneOrOffsetChanged,
    SleepGap,
}

public enum CalendarOccurrenceKind
{
    Ignore,
    Due,
    Missed,
}

/// <summary>不依赖系统时钟、本地时区或 UI 的日历时间规则。</summary>
public static class CalendarTimeRules
{
    public static readonly TimeSpan MaxTickGap = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan MaxStartDelay = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ClockJumpTolerance = TimeSpan.FromSeconds(5);

    public static bool TryParseMinute(string? value, out int minuteOfDay)
    {
        minuteOfDay = -1;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)) return false;
        minuteOfDay = parsed.Hour * 60 + parsed.Minute;
        return true;
    }

    public static CalendarTickKind ClassifyTick(CalendarTimeSnapshot previous, CalendarTimeSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        if (!string.Equals(previous.TimeZoneId, current.TimeZoneId, StringComparison.Ordinal) ||
            previous.UtcOffset != current.UtcOffset)
            return CalendarTickKind.TimeZoneOrOffsetChanged;

        var elapsed = current.Instant - previous.Instant;
        var wallDelta = current.LocalWall - previous.LocalWall;
        var skew = wallDelta - elapsed;
        if (elapsed < TimeSpan.Zero || wallDelta < TimeSpan.Zero ||
            Math.Abs(skew.Ticks) > ClockJumpTolerance.Ticks)
            return CalendarTickKind.ClockJump;

        if (elapsed > MaxTickGap) return CalendarTickKind.SleepGap;
        return CalendarTickKind.Normal;
    }

    public static CalendarOccurrenceKind ClassifyOccurrence(
        CalendarTimeSnapshot previous,
        CalendarTimeSnapshot current,
        DateOnly occurrenceDay,
        TimeOnly occurrenceTime)
        => ClassifyOccurrence(previous, current, occurrenceDay.ToDateTime(occurrenceTime));

    public static CalendarOccurrenceKind ClassifyOccurrence(
        CalendarTimeSnapshot previous,
        CalendarTimeSnapshot current,
        DateTime occurrenceWall)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        if (occurrenceWall <= previous.LocalWall || occurrenceWall > current.LocalWall)
            return CalendarOccurrenceKind.Ignore;
        if (ClassifyTick(previous, current) != CalendarTickKind.Normal)
            return CalendarOccurrenceKind.Missed;

        var sameMinute = occurrenceWall.Date == current.LocalWall.Date &&
            occurrenceWall.Hour == current.LocalWall.Hour &&
            occurrenceWall.Minute == current.LocalWall.Minute;
        return sameMinute && current.LocalWall - occurrenceWall <= MaxStartDelay
            ? CalendarOccurrenceKind.Due
            : CalendarOccurrenceKind.Missed;
    }

    public static string DayKey(DateOnly day) =>
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool TryParseDayKey(string? value, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length != 10 ||
            !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out day))
            return false;
        return string.Equals(DayKey(day), text, StringComparison.Ordinal);
    }

    public static string SlotKey(DateOnly day, string? slotId) =>
        DayKey(day) + "|" + (slotId ?? string.Empty).Trim();
}
