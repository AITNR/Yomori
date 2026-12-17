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
    internal string ArchiveCorrelation => ArchiveId.Length == 64 ? ArchiveId[..32] : ArchiveId;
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

    public static bool SaveBridgeRun(string bridgeDirectory, string commandId, IReadOnlyList<RuntimeRecord> records)
    {
        try
        {
            var directory = Path.Combine(bridgeDirectory, BridgeRunsDirectory);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"run-{ArchiveId(commandId)}.json");
            return ArtifactFileWriter.Publish(path, stream => JsonSerializer.Serialize(stream, records),
                "runtime-stats.run", "json", commandId);
        }
        catch (Exception error)
        {
            FailureLog.Write("runtime-stats.run.prepare", error, commandId);
            return false;
        }
    }

    // null = 没有订阅者，不是“统计页已加载，但记录数为 0”。
    internal static IReadOnlyList<RuntimeStatsRun>? LoadIfObserved(bool observed, string localDirectory,
        IReadOnlyList<StatsSource> sources, DateTime today, string? correlation = null) =>
        observed ? Load(localDirectory, sources, today, correlation) : null;

    public static IReadOnlyList<RuntimeStatsRun> Load(string localDirectory, IReadOnlyList<StatsSource> sources, DateTime today,
        string? correlation = null)
    {
        var first = today.Date.AddDays(1 - TrendDays);
        var end = today.Date.AddDays(1);
        var runs = ReadDirectory(localDirectory, "session_*.json", StatsSourcePlanner.LocalLabel, first, end,
            ExternalLogStore.LocalChannelTag, bridge: false, correlation);
        foreach (var group in sources.GroupBy(source => (source.Label, source.TimelineBridgePath)))
        {
            foreach (var source in group)
            {
                var bridge = source.Kind == StatsSourceKind.Bridge;
                var bridgePath = source.TimelineBridgePath ?? source.Path;
                var directory = bridge ? Path.Combine(bridgePath, BridgeRunsDirectory) : source.Path;
                var channelRuns = ReadDirectory(directory, bridge ? "run-*.json" : "session_*.json",
                    source.Label, first, end, ExternalLogStore.SanitizeTag(Path.GetFileName(bridgePath)), bridge, correlation);
                if (channelRuns.Count == 0) continue;
                runs.AddRange(channelRuns);
                break;
            }
        }
        return runs.OrderByDescending(run => run.CompletedAt).ToArray();
    }

    private static List<RuntimeStatsRun> ReadDirectory(
        string directory, string pattern, string label, DateTime first, DateTime end, string channel, bool bridge, string? correlation)
    {
        var runs = new List<RuntimeStatsRun>();
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, pattern);
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.runtime-stats-timeline.read-directory.38573c4f", handledRoute: true);
            files = Array.Empty<string>();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("runtime-stats.enumerate-directory", error, correlation, bridge ? 1 : 0);
            files = Array.Empty<string>();
        }

        Exception? firstRemovedFile = null;
        var removedFiles = 0;
        foreach (var path in files)
        {
            var archiveId = bridge ? Path.GetFileNameWithoutExtension(path)[4..] : string.Empty;
            var fileCorrelation = archiveId.Length == 64 ? archiveId[..32] : correlation;
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var records = JsonSerializer.Deserialize<List<RuntimeRecord>>(stream);
                if (records is null)
                {
                    FailureLog.Write("runtime-stats.invalid-run", correlation: fileCorrelation, level: FailureLog.Level.Warning);
                    continue;
                }
                var invalid = 0;
                foreach (var record in records)
                {
                    if (record is null || !DateTime.TryParseExact(record.Time, CompletionTimeFormat,
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var completed))
                    {
                        invalid++;
                        continue;
                    }
                    if (completed < first || completed >= end) continue;
                    runs.Add(new RuntimeStatsRun(label, completed, record)
                    {
                        Channel = channel,
                        ArchiveId = bridge ? archiveId : record.SessionId ?? string.Empty,
                    });
                }
                if (invalid > 0)
                    FailureLog.Write("runtime-stats.invalid-run-rows", correlation: fileCorrelation, level: FailureLog.Level.Warning,
                        observations: invalid);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.runtime-stats-timeline.read-directory.02abae57", handledRoute: true);
                firstRemovedFile ??= error;
                removedFiles++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                FailureLog.Write("runtime-stats.read-run", error, fileCorrelation);
            }
        }
        if (firstRemovedFile is not null)
            FailureLog.Write("runtime-stats.run-disappeared-after-enumeration", firstRemovedFile, correlation, bridge ? 1 : 0,
                FailureLog.Level.Info, observations: removedFiles);
        return runs;
    }

    internal static string ArchiveId(string commandId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(commandId)));
}
