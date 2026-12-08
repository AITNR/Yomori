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
    public IReadOnlyList<RuntimeStatsError> Errors { get; internal set; } = Array.Empty<RuntimeStatsError>();
    public string StartedText => StartedAt.ToString(StartedAt.Date == CompletedAt.Date ? "HH:mm:ss" : "MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string CompletedText => CompletedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string TaskName => string.IsNullOrWhiteSpace(Record.TaskName) ? "未命名" : Record.TaskName;
    public long Seconds => Math.Max(0, Record.ElapsedSeconds);
    public string DurationText => FormatHelper.FormatSeconds(Seconds);
    public string Status => string.IsNullOrWhiteSpace(Record.Status) ? "—" : Record.Status;
}

public sealed record RuntimeStatsError(DateTime Time, string Label, string? ScreenshotPath)
{
    public string TimeText => Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string PreviewLabel => ScreenshotPath is null ? $"{TimeText} · {Label}（无截图）" : $"{TimeText} · {Label} · 查看截图";
}

public sealed record RuntimeStatsPendingError(string Source, string TaskName, RuntimeStatsError Error)
{
    public string Description => $"{TaskName} · {Source} · {Error.Label}";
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

    public static (IReadOnlyList<RuntimeStatsRun> Runs, IReadOnlyList<RuntimeStatsPendingError> PendingErrors) Load(
        string localDirectory, IReadOnlyList<StatsSource> sources, DateTime today)
    {
        var first = today.Date.AddDays(1 - TrendDays);
        var end = today.Date.AddDays(1);
        var pendingErrors = new List<RuntimeStatsPendingError>();
        var runs = ReadDirectory(localDirectory, "session_*.json", StatsSourcePlanner.LocalLabel, first, end,
            Path.Combine(AppPaths.LogDir, AgentArtifactSink.ShotDirName), pendingErrors);
        foreach (var group in sources.GroupBy(source => source.Label))
        {
            foreach (var source in group)
            {
                var bridge = source.Kind == StatsSourceKind.Bridge;
                var bridgePath = source.TimelineBridgePath ?? source.Path;
                var directory = bridge ? Path.Combine(bridgePath, BridgeRunsDirectory) : source.Path;
                var channelRuns = ReadDirectory(directory, bridge ? "run-*.json" : "session_*.json",
                    source.Label, first, end, Path.Combine(bridgePath, AgentArtifactSink.ShotDirName), pendingErrors, bridge);
                if (channelRuns.Count == 0) continue;
                runs.AddRange(channelRuns);
                break;
            }
        }
        return (runs.OrderByDescending(run => run.CompletedAt).ToArray(),
            pendingErrors.OrderByDescending(item => item.Error.Time).ToArray());
    }

    private static List<RuntimeStatsRun> ReadDirectory(
        string directory, string pattern, string label, DateTime first, DateTime end, string screenshotDirectory,
        List<RuntimeStatsPendingError> pendingErrors, bool bridge = false)
    {
        var runs = new List<RuntimeStatsRun>();
        var runsByArchive = new Dictionary<string, List<RuntimeStatsRun>>(StringComparer.OrdinalIgnoreCase);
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
                    var run = new RuntimeStatsRun(label, completed, record);
                    runs.Add(run);
                    if (bridge)
                    {
                        var archive = Path.GetFileNameWithoutExtension(path)[4..];
                        if (!runsByArchive.TryGetValue(archive, out var archiveRuns))
                            runsByArchive[archive] = archiveRuns = new List<RuntimeStatsRun>();
                        archiveRuns.Add(run);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
        }
        RuntimeStatsScreenshots.Attach(runs, runsByArchive, screenshotDirectory, bridge, label, first, end, pendingErrors);
        return runs;
    }

    internal static string ArchiveId(string commandId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(commandId)));
}
