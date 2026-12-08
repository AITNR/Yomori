using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private Task<string> LoadTimelineErrorLogAsync(TimelineEvent item)
    {
        var channel = GetTimelineLogChannel(item);
        if (channel is null)
            return Task.FromResult("无法确定这次异常对应的日志通道。");

        return Task.Run(() => ReadTimelineErrorLog(item, channel));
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

    private static string ReadTimelineErrorLog(TimelineEvent item, string channel)
    {
        var from = item.Error.Time.AddMinutes(-2);
        var to = item.Error.Time.AddSeconds(30);
        var roots = ExternalLogStore.ViewRoots().Select(root => root.Path).ToArray();
        var matches = new List<(DateTime Time, string Line)>();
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
                            matches.Add((timestamp, line));
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (IOException) { readFailed = true; }
                catch (UnauthorizedAccessException) { readFailed = true; }
            }
        }

        if (matches.Count == 0)
            return readFailed ? "无法读取这次异常对应的日志。" : "异常发生前后没有找到该脚本的日志。";

        return string.Join(Environment.NewLine, matches.Distinct()
            .OrderBy(entry => (entry.Time - item.Error.Time).Duration())
            .Take(120)
            .OrderBy(entry => entry.Time)
            .Select(entry => entry.Line));
    }
}
