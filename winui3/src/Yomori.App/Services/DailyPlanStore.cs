using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed class DailyPlanStore
{
    private readonly string _path;
    private readonly string _lockPath;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public DailyPlanStore(string path)
    {
        _path = Path.GetFullPath(path);
        _lockPath = _path + ".lock";
    }

    public DailyPlanDocument Read()
    {
        if (!File.Exists(_path)) return new();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var data = JsonSerializer.Deserialize<DailyPlanDocument>(stream, Options);
        if (data is null || data.SchemaVersion != 1 || data.Week is null || data.Week.Length != 7
            || data.Week.Any(plan => plan is null) || data.Days is null || data.Runs is null || data.Revision < 0
            || data.Days.Any(d => d.Value is null) || data.Runs.Any(r => r.Value is null))
            throw new InvalidDataException("无法识别编排配置；未覆盖原文件。");
        for (var i = 0; i < data.Week.Length; i++) data.Week[i] = DailySchedule.Normalize(data.Week[i]);
        foreach (var key in data.Days.Keys.ToArray()) data.Days[key] = DailySchedule.Normalize(data.Days[key]);
        return data;
    }

    public bool SaveWeekday(int day, DailySchedule plan, long expectedRevision)
    {
        if (day < 0 || day >= 7) throw new ArgumentOutOfRangeException(nameof(day));
        return ChangePlan(expectedRevision, state => state.Week[day] = DailySchedule.Normalize(plan));
    }

    public bool SaveEveryDay(DailySchedule plan, long expectedRevision)
        => ChangePlan(expectedRevision, state =>
        {
            var normalized = DailySchedule.Normalize(plan);
            for (var i = 0; i < state.Week.Length; i++) state.Week[i] = normalized.Copy();
        });

    public bool SaveDay(DateOnly day, DailySchedule plan, long expectedRevision, DateOnly today)
        => day >= today && ChangePlan(expectedRevision, state => state.Days[DailyCalendar.Key(day)] = DailySchedule.Normalize(plan));

    public bool RestoreDay(DateOnly day, long expectedRevision, DateOnly today)
        => day >= today && ChangePlan(expectedRevision, state => state.Days.Remove(DailyCalendar.Key(day)));

    private bool ChangePlan(long expectedRevision, Action<DailyPlanDocument> apply)
    {
        using var held = Lock();
        var data = Read();
        if (data.Revision != expectedRevision) return false;
        apply(data);
        data.Revision++;
        Write(data);
        return true;
    }

    public DailyRunRecord? TryClaim(DateOnly scheduledDay, long expectedRevision, DailySchedule snapshot,
        DateTimeOffset now, TimeZoneInfo zone)
    {
        var key = DailyCalendar.Key(scheduledDay);
        if (scheduledDay != DailyCalendar.Today(now, zone)
            || !snapshot.Channels.Any(c => c.Enabled && c.TaskIds.Count > 0)) return null;
        using var held = Lock();
        var data = Read();
        if (data.Revision != expectedRevision || data.Runs.ContainsKey(key)) return null;
        var record = new DailyRunRecord
        {
            Token = Guid.NewGuid().ToString("N"), Source = data.Source(scheduledDay), TimeZoneId = zone.Id,
            ClaimedAt = now, Revision = expectedRevision, Snapshot = snapshot.Copy(),
        };
        data.Runs[key] = record;
        Write(data);
        return record;
    }

    public void NoteBatch(DateOnly scheduledDay, string token, string batchId)
    {
        using var held = Lock();
        var data = Read();
        if (!data.Runs.TryGetValue(DailyCalendar.Key(scheduledDay), out var row) || row.Token != token)
            throw new InvalidDataException("未找到本轮的编排占用记录。");
        row.BatchId = batchId;
        Write(data);
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void Write(DailyPlanDocument data)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
