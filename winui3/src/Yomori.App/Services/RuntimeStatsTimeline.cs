using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yomori.Helpers;

namespace Yomori.Services;

public sealed record RuntimeStatsRun(string Source, DateTime CompletedAt, RuntimeRecord Record)
{
    internal DateTime StartedAt => CompletedAt.AddSeconds(-Math.Min(Seconds, CompletedAt.Ticks / TimeSpan.TicksPerSecond));
    internal string Channel { get; init; } = ExternalLogStore.LocalChannelTag;
    internal string ArchiveId { get; init; } = string.Empty;
    public string StartedText => StartedAt.ToString(StartedAt.Date == CompletedAt.Date ? "HH:mm:ss" : "MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string CompletedText => CompletedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string TaskName => string.IsNullOrWhiteSpace(Record.TaskName) ? "未命名" : Record.TaskName;
    public long Seconds => Math.Max(0, Record.ElapsedSeconds);
    public string DurationText => FormatHelper.FormatSeconds(Seconds);
    public string Status => string.IsNullOrWhiteSpace(Record.Status) ? "—" : Record.Status;
}

public sealed record RuntimeStatsError(DateTime Time, string Label, string? ScreenshotPath)
{
    internal string AnalysisId { get; init; } = string.Empty;
    internal string Channel { get; init; } = string.Empty;
    internal string ArchivePath { get; init; } = string.Empty;
    public string TimeText => Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string PreviewLabel => ScreenshotPath is null ? $"{TimeText} · {Label}（无截图）" : $"{TimeText} · {Label} · 查看截图";
}

internal static class RuntimeStatsTimeline
{
    public const int TrendDays = 60;
    public const int HeatmapDays = 30;
    public const string CompletionTimeFormat = "yyyy-MM-dd HH:mm:ss";
    public const string BridgeRunsDirectory = "runtime_runs";

    public static void SaveBridgeRun(string bridgeDirectory, string commandId, IReadOnlyList<RuntimeRecord> records)
    {
        var directory = Path.Combine(bridgeDirectory, BridgeRunsDirectory);
        Directory.CreateDirectory(directory);
        var id = ArchiveId(commandId);
        var path = Path.Combine(directory, $"run-{id}.json");
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(records));
            // 重发同一轮时替换同一文件。读者始终只会看见完整的一轮。
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static IReadOnlyList<RuntimeStatsRun> Load(string localDirectory, IReadOnlyList<StatsSource> sources, DateTime today)
    {
        var first = today.Date.AddDays(1 - TrendDays);
        var end = today.Date.AddDays(1);
        var runs = ReadDirectory(localDirectory, "session_*.json", StatsSourcePlanner.LocalLabel, first, end,
            ExternalLogStore.LocalChannelTag, bridge: false);
        foreach (var group in sources.GroupBy(source => (source.Label, source.TimelineBridgePath)))
        {
            foreach (var source in group)
            {
                var bridge = source.Kind == StatsSourceKind.Bridge;
                var bridgePath = source.TimelineBridgePath ?? source.Path;
                var directory = bridge ? Path.Combine(bridgePath, BridgeRunsDirectory) : source.Path;
                var channelRuns = ReadDirectory(directory, bridge ? "run-*.json" : "session_*.json",
                    source.Label, first, end, ExternalLogStore.SanitizeTag(Path.GetFileName(bridgePath)), bridge);
                if (channelRuns.Count == 0) continue;
                runs.AddRange(channelRuns);
                break;
            }
        }
        return runs.OrderByDescending(run => run.CompletedAt).ToArray();
    }

    private static List<RuntimeStatsRun> ReadDirectory(
        string directory, string pattern, string label, DateTime first, DateTime end, string channel, bool bridge)
    {
        var runs = new List<RuntimeStatsRun>();
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, pattern);
        }
        catch (IOException) { files = Array.Empty<string>(); }
        catch (UnauthorizedAccessException) { files = Array.Empty<string>(); }

        foreach (var path in files)
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var records = JsonSerializer.Deserialize<List<RuntimeRecord>>(stream);
                if (records is null) continue;
                foreach (var record in records)
                {
                    if (record is null || !DateTime.TryParseExact(record.Time, CompletionTimeFormat,
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var completed) ||
                        completed < first || completed >= end) continue;
                    runs.Add(new RuntimeStatsRun(label, completed, record)
                    {
                        Channel = channel,
                        ArchiveId = bridge ? Path.GetFileNameWithoutExtension(path)[4..] : record.SessionId ?? string.Empty,
                    });
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
        }
        return runs;
    }

    internal static string ArchiveId(string commandId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(commandId)));
}
