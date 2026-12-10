using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private sealed record TimelineLogLine(DateTime Time, string Original, string Message);

    private sealed record TimelineErrorLog(string Original, IReadOnlyList<TimelineLogLine> Lines, string? ScriptPath = null)
    {
        public static TimelineErrorLog Unavailable(string message) => new(message, Array.Empty<TimelineLogLine>());
    }

    private sealed record TimelineLogAnalysis(string CachePath, string? Projection);

    private static TimelineLogAnalysis? ReadTimelineLogAnalysis(TimelineErrorLog log, string taskName)
    {
        if (log.Lines.Count == 0 || !TaskLogModel.Enabled) return null;

        // The excerpt can grow while late log lines are still arriving.
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, TaskLogModel.ModelHash, TaskLogModel.TokenizerHash, taskName, log.ScriptPath, log.Original,
        }));
        var path = Path.Combine(AppPaths.StatsDir, "log-analysis", Convert.ToHexString(hash) + ".txt");
        string? projection = null;
        try { projection = File.ReadAllText(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new TimelineLogAnalysis(path, projection);
    }

    private static void SaveTimelineLogAnalysis(string path, string projection)
    {
        const int maxCachedExcerpts = 64;
        var directory = Path.GetDirectoryName(path)!;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, projection);
            File.Move(temporary, path, overwrite: true);
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles("*.txt")
                         .OrderByDescending(file => file.LastWriteTimeUtc).Skip(maxCachedExcerpts))
                old.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private Task<TimelineErrorLog> LoadTimelineErrorLogAsync(TimelineEvent item)
    {
        var channel = GetTimelineLogChannel(item);
        if (channel is null)
            return Task.FromResult(TimelineErrorLog.Unavailable("无法确定这次异常对应的日志通道。"));

        var paths = VM.Config.Tasks.Where(task =>
                string.Equals(task.DisplayName, item.Task, StringComparison.OrdinalIgnoreCase) &&
                (channel == ExternalLogStore.LocalChannelTag
                    ? !VM.Config.Rdp.Enabled || string.IsNullOrEmpty(task.ChannelId)
                    : VM.Config.Rdp.Channels.Any(configured => configured.Id == task.ChannelId &&
                        string.Equals(Path.GetFileName(RdpChannelPaths.AgentBridgeDir(configured.User)),
                            channel, StringComparison.OrdinalIgnoreCase))))
            .Select(task => task.ScriptPath).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.Run(() => ReadTimelineErrorLog(item, channel) with { ScriptPath = paths.Length == 1 ? paths[0] : null });
    }

    private string? GetTimelineLogChannel(TimelineEvent item)
    {
        if (item.Source == StatsSourcePlanner.LocalLabel)
            return ExternalLogStore.LocalChannelTag;

        var bridgePaths = StatsSourcePlanner.Plan(VM.Config.Rdp, null)
            .Where(source => source.Kind == StatsSourceKind.Bridge && source.Label == item.Source)
            .Select(source => source.TimelineBridgePath)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var screenshotDirectory = Path.GetDirectoryName(item.Error.ScreenshotPath);
        var screenshotBridge = Path.GetDirectoryName(screenshotDirectory);
        var bridge = bridgePaths.FirstOrDefault(path =>
            string.Equals(path, screenshotBridge, StringComparison.OrdinalIgnoreCase));
        return Path.GetFileName(bridge ?? (bridgePaths.Length == 1 ? bridgePaths[0] : null));
    }

    private static TimelineErrorLog ReadTimelineErrorLog(TimelineEvent item, string channel)
    {
        var from = item.Error.Time.AddMinutes(-2);
        var to = item.Error.Time.AddSeconds(30);
        var roots = ExternalLogStore.ViewRoots().Select(root => root.Path).ToArray();
        var matches = new List<TimelineLogLine>();
        var readFailed = false;

        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var relativePath = Path.GetRelativePath(
                ExternalLogStore.RootDir, ExternalLogStore.TodayFilePath(channel, day));
            foreach (var root in roots)
            {
                try
                {
                    using var stream = new FileStream(Path.Combine(root, relativePath),
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is { } line)
                    {
                        if (line.Length < 14 || !line.StartsWith('[') || line[9] != ']'
                            || line[10] != ' ' || line[11] != '['
                            || !TimeSpan.TryParseExact(line.AsSpan(1, 8), @"hh\:mm\:ss",
                                CultureInfo.InvariantCulture, out var time))
                            continue;

                        var timestamp = day + time;
                        if (timestamp < from || timestamp > to)
                            continue;

                        var endOfTask = line.IndexOf("] ", 12, StringComparison.Ordinal);
                        if (endOfTask < 0)
                            continue;

                        var task = line[12..endOfTask];
                        var matchesTask = string.Equals(task, item.Task, StringComparison.OrdinalIgnoreCase);
                        if (!matchesTask && item.Run is null)
                        {
                            var bridge = item.Source != StatsSourcePlanner.LocalLabel;
                            matchesTask = string.Equals(RuntimeStatsScreenshots.SafeTaskName(task, bridge),
                                item.Task, StringComparison.OrdinalIgnoreCase);
                        }

                        if (matchesTask)
                            matches.Add(new TimelineLogLine(timestamp, line, line[(endOfTask + 2)..]));
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (IOException) { readFailed = true; }
                catch (UnauthorizedAccessException) { readFailed = true; }
            }
        }

        if (matches.Count == 0)
            return TimelineErrorLog.Unavailable(readFailed
                ? "无法读取这次异常对应的日志。" : "异常发生前后没有找到该脚本的日志。");

        var lines = matches.Distinct()
            .OrderBy(entry => (entry.Time - item.Error.Time).Duration())
            .Take(120)
            .OrderBy(entry => entry.Time)
            .ToArray();
        return new TimelineErrorLog(string.Join(Environment.NewLine, lines.Select(entry => entry.Original)), lines);
    }

    private static async Task<string?> FormatTimelineErrorLogAsync(TimelineErrorLog log, string taskName,
        string cachePath, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var usage = TaskLogModel.Acquire();
        if (usage.ActiveSession is not { } session) return null;

        var pipeline = new ExternalLogPipeline(ExternalLogViews.Panel, null, null);
        bool? ready = null;
        var completed = true;
        var panel = new TaskLogPanel(async (name, text, history) =>
        {
            ready ??= await session.CheckReadyAsync(cancellation).ConfigureAwait(false);
            if (ready != true) return null;
            var label = await session.ClassifyAsync(name, text, history, cancellation).ConfigureAwait(false);
            if (label is null) completed = false;
            return label;
        });
        var labels = LogLabelStore.Get(log.ScriptPath);
        pipeline.SetLabels(labels);
        var output = new List<string>(log.Lines.Count);
        var projected = new List<ExternalLogLine>();
        var evidenceTimes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var entry in log.Lines)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(usage.ActiveSession, session)) return null;
            var message = entry.Message;
            var level = message.StartsWith("[错误] ", StringComparison.Ordinal) ? ExternalLogLevel.Error
                : message.StartsWith("[警告] ", StringComparison.Ordinal) ? ExternalLogLevel.Warn
                : ExternalLogLevel.Unknown;
            if (level != ExternalLogLevel.Unknown) message = message[5..];
            // An archive excerpt often starts in the middle of a task. Read the
            // author's focus and named steps without depending on a start callback.
            if (TaskLogPanel.DescribeMaafwScreenshotLine(message, labels) is { } evidence)
            {
                if (!evidenceTimes.TryGetValue(evidence, out var previous) || entry.Time - previous >= TimeSpan.FromSeconds(5))
                {
                    evidenceTimes[evidence] = entry.Time;
                    output.Add($"[{entry.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}] {evidence}");
                }
                continue;
            }
            var parsed = ExternalLogFilter.Parse(message, null, wasTruncated: false);
            if (parsed.Text.Length == 0) continue;
            if (level != ExternalLogLevel.Unknown && parsed.Level == ExternalLogLevel.Unknown)
                parsed = new ExternalLogLine { Text = parsed.Text, Level = level };

            projected.Clear();
            pipeline.Append(parsed, message, null, projected);
            await AppendAsync(projected, entry.Time).ConfigureAwait(false);
            if (ready is false) return null;
        }
        await AppendAsync(pipeline.Tick(), log.Lines[^1].Time).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (ready is false || !ReferenceEquals(usage.ActiveSession, session)) return null;

        var projection = string.Join(Environment.NewLine, output);
        if (completed) SaveTimelineLogAnalysis(cachePath, projection);

        // The dialog already switches to the original excerpt when formatting is unavailable.
        return projection.Length == 0 ? null : projection;

        async Task AppendAsync(IEnumerable<ExternalLogLine> lines, DateTime timestamp)
        {
            foreach (var line in lines)
            {
                cancellation.ThrowIfCancellationRequested();
                var shaped = await panel.Prepare(line, taskName).ConfigureAwait(false);
                if (shaped.Text.Length == 0) continue;
                var time = shaped.SourceTime.Length > 0 ? shaped.SourceTime
                    : timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                output.Add($"[{time}] {shaped.Text}");
            }
        }
    }
}
