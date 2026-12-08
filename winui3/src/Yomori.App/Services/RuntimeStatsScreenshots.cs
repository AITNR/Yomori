using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal static class RuntimeStatsScreenshots
{
    private static readonly Regex LocalName = new(
        @"^\d{4}-\d{2}-\d{2}(?:\(\d+\))?_(?<time>\d{6}(?:\d{3})?)_(?<task>.+?)(?:_[0-9a-f]{12}_log_error|_timeout_(?<stage>before_kill|after_kill))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BridgeName = new(
        @"^(?<command>[0-9a-f]{12})_(?<task>.+?)(?:_(?:\d+_(?<capture>[0-9a-f]+)|[0-9a-f]{12})_log_error|_(?<stage>before_kill|after_kill))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static void Attach(IReadOnlyList<RuntimeStatsRun> runs,
        IReadOnlyDictionary<string, List<RuntimeStatsRun>> archives, string directory, bool bridge,
        string source, DateTime first, DateTime end, List<RuntimeStatsPendingError> pendingErrors)
    {
        var byTask = runs.ToLookup(run => SafeTaskName(run.Record.TaskName, bridge), StringComparer.OrdinalIgnoreCase);
        var errors = new Dictionary<RuntimeStatsRun, List<RuntimeStatsError>>(ReferenceEqualityComparer.Instance);
        var timeouts = new Dictionary<RuntimeStatsRun, RuntimeStatsError>(ReferenceEqualityComparer.Instance);
        var pendingTimeouts = new Dictionary<string, RuntimeStatsPendingError>(StringComparer.OrdinalIgnoreCase);
        var commandArchives = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.png"))
            {
                var match = (bridge ? BridgeName : LocalName).Match(Path.GetFileNameWithoutExtension(file.Name));
                if (!match.Success) continue;

                var taskName = match.Groups["task"].Value;
                IEnumerable<RuntimeStatsRun> candidates = byTask[taskName];
                if (bridge)
                {
                    var command = match.Groups["command"].Value;
                    if (!commandArchives.TryGetValue(command, out var archive))
                        commandArchives[command] = archive = RuntimeStatsTimeline.ArchiveId(command);
                    candidates = archives.TryGetValue(archive, out var archiveRuns)
                        ? archiveRuns.Where(run => string.Equals(SafeTaskName(run.Record.TaskName, true), taskName,
                            StringComparison.OrdinalIgnoreCase))
                        : Array.Empty<RuntimeStatsRun>();
                }

                var time = file.LastWriteTime;
                var preciseCapture = false;
                if (bridge && long.TryParse(match.Groups["capture"].Value, NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out var captureNanos) && captureNanos > 0)
                {
                    // 代理把真实抓图时刻编码在 captureId 中，避免网络延迟影响归属。
                    time = DateTimeOffset.FromUnixTimeMilliseconds(captureNanos / 1_000_000).LocalDateTime;
                    preciseCapture = true;
                }
                else if (!bridge)
                {
                    var stamp = match.Groups["time"].Value;
                    if (!DateTime.TryParseExact(stamp, stamp.Length == 9 ? "HHmmssfff" : "HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var clock)) continue;
                    var capture = time.Date + clock.TimeOfDay;
                    // 会话日志名用的是启动当天的日期。截图写入时间可跨午夜。
                    if (capture - time > TimeSpan.FromHours(12)) capture = capture.AddDays(-1);
                    else if (time - capture > TimeSpan.FromHours(12)) capture = capture.AddDays(1);
                    time = capture;
                }

                var stage = match.Groups["stage"].Value;
                var timeout = stage.Length > 0;
                // 统计端点只精确到秒。桥目录旧文件的时间还包括传输和写入延迟。
                var endTolerance = timeout ? 5 : bridge && !preciseCapture ? 3 : 1;
                var run = candidates.Where(item => time >= item.StartedAt &&
                        (time - item.CompletedAt).TotalSeconds < endTolerance && (!timeout || IsTimeout(item)))
                    .OrderBy(item => (time - item.CompletedAt).TotalSeconds >= 1)
                    .ThenBy(item => item.CompletedAt)
                    .FirstOrDefault();
                var error = new RuntimeStatsError(time, timeout ? "执行超时" : "日志报错", file.FullName);
                if (run is null)
                {
                    if (time < first || time >= end) continue;

                    var pending = new RuntimeStatsPendingError(source, taskName, error);
                    if (bridge && timeout)
                    {
                        // 同一个命令的同名超时截图共用一组文件名，优先保留处理前的现场。
                        var key = file.Name[..^(stage.Length + ".png".Length)];
                        if (stage.Equals("before_kill", StringComparison.OrdinalIgnoreCase) || !pendingTimeouts.ContainsKey(key))
                            pendingTimeouts[key] = pending;
                    }
                    else pendingErrors.Add(pending);
                    continue;
                }

                if (timeout)
                {
                    // 强退前后是同一次超时，优先展示仍在运行时的现场。
                    if (stage == "before_kill" || !timeouts.ContainsKey(run)) timeouts[run] = error;
                }
                else
                {
                    if (!errors.TryGetValue(run, out var list)) errors[run] = list = new List<RuntimeStatsError>();
                    list.Add(error);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        pendingErrors.AddRange(pendingTimeouts.Values);
        foreach (var run in runs)
        {
            errors.TryGetValue(run, out var points);
            if (IsTimeout(run))
            {
                points ??= new List<RuntimeStatsError>();
                points.Add(timeouts.GetValueOrDefault(run) ?? new RuntimeStatsError(run.CompletedAt, "执行超时", null));
            }
            else if (run.Status.Contains("失败", StringComparison.Ordinal) ||
                     run.Status.Contains("异常", StringComparison.Ordinal))
            {
                points ??= new List<RuntimeStatsError>();
                points.Add(new RuntimeStatsError(run.CompletedAt, run.Status, null));
            }
            if (points is not null) run.Errors = points.OrderBy(point => point.Time).ToArray();
        }
    }

    private static bool IsTimeout(RuntimeStatsRun run) => run.Status.StartsWith("超时", StringComparison.Ordinal);

    internal static string SafeTaskName(string? name, bool bridge)
    {
        if (bridge) return AgentArtifactSink.Safe(name, "task");

        var safe = Regex.Replace(name ?? string.Empty, @"[^0-9A-Za-z_\-一-鿿]+", "_").Trim('_');
        return safe.Length == 0 ? "task" : safe;
    }
}
