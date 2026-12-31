// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Yomori.Models;

// The manual header's source is independent of current editor scope and saved automatic rules.
public enum CalendarExecutionScope { Date, Weekly, Daily }

public sealed class CalendarDocument
{
    private const int CurrentSchemaVersion = 2;
    private const string DateFormat = "yyyy-MM-dd";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public long Revision { get; set; }
    public bool CalendarMode { get; set; }
    public bool Migrated { get; set; }
    public List<TaskDefinition> Library { get; set; } = new();
    public List<CalendarSlot> Daily { get; set; } = new();
    public Dictionary<int, List<CalendarSlot>> Week { get; set; } = new();
    public Dictionary<string, List<CalendarSlot>> Days { get; set; } = new();
    public List<CalendarRun> Runs { get; set; } = new();
    public List<CalendarBinding> Bindings { get; set; } = new();

    public string EffectiveScope(DateOnly day) => Days?.ContainsKey(Key(day)) == true ? Key(day) :
        Week?.ContainsKey(Weekday(day)) == true ? $"week-{Weekday(day)}" : "daily";

    public List<CalendarSlot> Resolve(DateOnly day)
    {
        if (Days is not null && Days.TryGetValue(Key(day), out var byDay))
            return CopySlots(byDay);
        if (Week is not null && Week.TryGetValue(Weekday(day), out var byWeek))
            return CopySlots(byWeek);
        return CopySlots(Daily);
    }

    public List<CalendarSlot> ResolveForExecution(DateOnly day, CalendarExecutionScope scope) => scope switch
    {
        CalendarExecutionScope.Date => Resolve(day),
        CalendarExecutionScope.Weekly => Week is not null && Week.TryGetValue(Weekday(day), out var week)
            ? CopySlots(week) : CopySlots(Daily),
        CalendarExecutionScope.Daily => CopySlots(Daily),
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    public CalendarDocument Copy() => new()
    {
        SchemaVersion = SchemaVersion,
        Revision = Revision,
        CalendarMode = CalendarMode,
        Migrated = Migrated,
        Library = (Library ?? new()).Where(item => item is not null).Select(item => item.Copy()).ToList(),
        Daily = CopySlots(Daily),
        Week = CopyWeek(Week),
        Days = CopyDays(Days),
        Runs = (Runs ?? new()).Where(item => item is not null).Select(item => item.Copy()).ToList(),
        Bindings = (Bindings ?? new()).Where(item => item is not null).Select(item => item.Copy()).ToList(),
    };

    internal void Normalize()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException("仅支持编排配置 V2；未覆盖原文件。");
        if (Revision < 0)
            throw new InvalidDataException("编排配置修订号无效；未覆盖原文件。");

        Library = (Library ?? new()).Where(item => item is not null).Select(item =>
        {
            item.Normalize();
            return item;
        }).ToList();
        Daily = NormalizeSlots(Daily);
        Week = NormalizeWeek(Week);
        Days = NormalizeDays(Days);
        Runs = (Runs ?? new()).Where(item => item is not null).Select(item =>
        {
            item.Normalize();
            return item;
        }).ToList();
        Bindings = (Bindings ?? new()).Where(item => item is not null).Select(item =>
        {
            item.Normalize();
            return item;
        }).ToList();
    }

    private static int Weekday(DateOnly day) => ((int)day.DayOfWeek + 6) % 7;

    private static string Key(DateOnly day) => day.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static bool IsDayKey(string? key) =>
        !string.IsNullOrEmpty(key) &&
        DateOnly.TryParseExact(key, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        date.ToString(DateFormat, CultureInfo.InvariantCulture) == key;

    private static List<CalendarSlot> CopySlots(List<CalendarSlot>? slots) =>
        (slots ?? new()).Where(slot => slot is not null).Select(slot => slot.Copy()).ToList();

    private static List<CalendarSlot> NormalizeSlots(List<CalendarSlot>? slots) =>
        (slots ?? new()).Where(slot => slot is not null).Select(slot =>
        {
            slot.Normalize();
            return slot;
        }).ToList();

    private static Dictionary<int, List<CalendarSlot>> NormalizeWeek(Dictionary<int, List<CalendarSlot>>? week)
    {
        var result = new Dictionary<int, List<CalendarSlot>>();
        if (week is null) return result;
        foreach (var (day, slots) in week)
        {
            if (day is < 0 or > 6)
                throw new InvalidDataException("每周规则中的星期必须在 0 到 6 之间；未覆盖原文件。");
            result[day] = NormalizeSlots(slots);
        }
        return result;
    }

    private static Dictionary<string, List<CalendarSlot>> NormalizeDays(Dictionary<string, List<CalendarSlot>>? days)
    {
        var result = new Dictionary<string, List<CalendarSlot>>();
        if (days is null) return result;
        foreach (var (day, slots) in days)
        {
            if (!IsDayKey(day))
                throw new InvalidDataException("指定日期键必须是 yyyy-MM-dd；未覆盖原文件。");
            result[day] = NormalizeSlots(slots);
        }
        return result;
    }

    private static Dictionary<int, List<CalendarSlot>> CopyWeek(Dictionary<int, List<CalendarSlot>>? week) =>
        (week ?? new()).ToDictionary(pair => pair.Key, pair => CopySlots(pair.Value));

    private static Dictionary<string, List<CalendarSlot>> CopyDays(Dictionary<string, List<CalendarSlot>>? days) =>
        (days ?? new()).ToDictionary(pair => pair.Key, pair => CopySlots(pair.Value), StringComparer.Ordinal);
}

public sealed class TaskDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public TaskConfig Task { get; set; } = new();
    public bool Archived { get; set; }
    public string? LegacyId { get; set; }
    public long Version { get; set; }

    public TaskDefinition Copy() => new()
    {
        Id = Id,
        Task = Task?.Clone() ?? new TaskConfig(),
        Archived = Archived,
        LegacyId = LegacyId,
        Version = Version,
    };

    internal void Normalize()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id.Trim();
        Task ??= new TaskConfig();
        LegacyId = string.IsNullOrWhiteSpace(LegacyId) ? null : LegacyId.Trim();
        if (Version < 0)
            throw new InvalidDataException("任务定义版本不能为负数；未覆盖原文件。");
    }
}

public sealed class CalendarSlot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? Time { get; set; }
    public List<CalendarQueue> Queues { get; set; } = new();

    public CalendarSlot Copy() => new()
    {
        Id = Id,
        Time = Time,
        Queues = (Queues ?? new()).Where(item => item is not null).Select(item => item.Copy()).ToList(),
    };

    internal void Normalize()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id.Trim();
        Time = NormalizeOptionalTime(Time);
        Queues = (Queues ?? new()).Where(item => item is not null).Select(item =>
        {
            item.Normalize();
            return item;
        }).ToList();
    }

    private static string? NormalizeOptionalTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (!TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("时段时刻必须是 HH:mm；未覆盖原文件。");
        return text;
    }
}

public sealed class CalendarQueue
{
    public string ChannelId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Finish { get; set; } = "keep";
    public List<CalendarEntry> Entries { get; set; } = new();

    public CalendarQueue Copy() => new()
    {
        ChannelId = ChannelId,
        Enabled = Enabled,
        Finish = Finish,
        Entries = (Entries ?? new()).Where(item => item is not null).Select(item => item.Copy()).ToList(),
    };

    internal void Normalize()
    {
        ChannelId = (ChannelId ?? string.Empty).Trim();
        Finish = NormalizeFinish(Finish);
        Entries = (Entries ?? new()).Where(item => item is not null).Select(item =>
        {
            item.Normalize();
            return item;
        }).ToList();
    }

    private static string NormalizeFinish(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        return text is "disconnect" or "logoff" ? text : "keep";
    }
}

public sealed class CalendarEntry
{
    public string TaskId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int WaitSeconds { get; set; } = 30;
    public string WaitTiming { get; set; } = "after_connect";

    public CalendarEntry Copy() => new()
    {
        TaskId = TaskId,
        Enabled = Enabled,
        WaitSeconds = WaitSeconds,
        WaitTiming = WaitTiming,
    };

    internal void Normalize()
    {
        TaskId = (TaskId ?? string.Empty).Trim();
        WaitSeconds = Math.Clamp(WaitSeconds, 0, 3600);
        WaitTiming = string.Equals(WaitTiming?.Trim(), "before_connect", StringComparison.OrdinalIgnoreCase)
            ? "before_connect"
            : "after_connect";
    }
}

public sealed class CalendarBinding
{
    public string TaskId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string? ScriptPath { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? LogPath { get; set; }

    public CalendarBinding Copy() => new()
    {
        TaskId = TaskId,
        ChannelId = ChannelId,
        TargetKey = TargetKey,
        ScriptPath = ScriptPath,
        WorkingDirectory = WorkingDirectory,
        LogPath = LogPath,
    };

    internal void Normalize()
    {
        TaskId = (TaskId ?? string.Empty).Trim();
        ChannelId = (ChannelId ?? string.Empty).Trim();
        TargetKey = (TargetKey ?? string.Empty).Trim();
        ScriptPath = NormalizeOptionalPath(ScriptPath);
        WorkingDirectory = NormalizeOptionalPath(WorkingDirectory);
        LogPath = NormalizeOptionalPath(LogPath);
    }

    private static string? NormalizeOptionalPath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class CalendarRun
{
    public string Day { get; set; } = string.Empty;
    public string SlotId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
    public string? BatchId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Time { get; set; }
    public List<string> TaskNames { get; set; } = new();
    public DateTimeOffset ClaimedAt { get; set; }

    public CalendarRun Copy() => new()
    {
        Day = Day,
        SlotId = SlotId,
        ChannelId = ChannelId,
        Token = Token,
        BatchId = BatchId,
        Status = Status,
        Time = Time,
        TaskNames = (TaskNames ?? new()).Where(name => name is not null).ToList(),
        ClaimedAt = ClaimedAt,
    };

    internal void Normalize()
    {
        Day = (Day ?? string.Empty).Trim();
        SlotId = (SlotId ?? string.Empty).Trim();
        ChannelId = (ChannelId ?? string.Empty).Trim();
        Token = string.IsNullOrWhiteSpace(Token) ? Guid.NewGuid().ToString("N") : Token.Trim();
        BatchId = string.IsNullOrWhiteSpace(BatchId) ? null : BatchId.Trim();
        Status = (Status ?? string.Empty).Trim();
        Time = string.IsNullOrWhiteSpace(Time) ? null : Time.Trim();
        TaskNames = (TaskNames ?? new()).Where(name => name is not null).ToList();
    }
}
