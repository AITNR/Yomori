using System.Globalization;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal static class RuntimeStatsScreenshots
{
    private static readonly Regex LocalName = new(
        @"^\d{4}-\d{2}-\d{2}(?:\(\d+\))?_(?<time>\d{6}(?:\d{3})?)_(?<task>.+?)(?:_(?<id>[0-9a-f]{12})_(?<origin>model_|raw_)?log_error|_timeout_(?<stage>before_kill|after_kill))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BridgeName = new(
        @"^(?<command>[0-9a-f]{12})_(?<task>.+?)(?:_(?<id>\d+_(?<nanos>[0-9a-f]+)|[0-9a-f]{12})_log_error|_(?<stage>before_kill|after_kill))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal sealed record Context(TaskLogFindings.Finding Finding, RuntimeStatsRun? Run);
    internal sealed record LegacyPoint(string Task, RuntimeStatsRun? Run, RuntimeStatsError Error);
    internal sealed record Shot(string Path, string Id, string Task, DateTime Time, string ArchiveId, string Stage, bool Model, bool Raw);

    internal static string?[] Attach(IReadOnlyList<Context> points, IReadOnlyList<Shot> shots, bool bridge)
    {
        var output = new string?[points.Count];
        if (points.Count == 0) return output;
        var logShots = shots.Where(shot => shot.Stage.Length == 0);
        var byId = logShots.ToLookup(shot => shot.Id, StringComparer.OrdinalIgnoreCase);
        var byTask = logShots.Where(shot => !shot.Model && !shot.Raw).ToLookup(shot => shot.Task, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexed = points.Select((point, index) => (Point: point, Index: index)).ToArray();
        foreach (var (point, index) in indexed.Where(item => item.Point.Finding.CaptureId.Length > 0))
        {
            var matches = byId[point.Finding.CaptureId].Where(shot =>
                    string.Equals(shot.Task, SafeTaskName(point.Finding.Task, bridge), StringComparison.OrdinalIgnoreCase) &&
                    (!bridge || shot.ArchiveId == RuntimeStatsTimeline.ArchiveId(point.Finding.RunId)))
                .Take(2).ToArray();
            if (matches.Length == 1 && used.Add(matches[0].Path)) output[index] = matches[0].Path;
        }

        var candidates = indexed.Where(item => item.Point.Finding.CaptureId.Length == 0 && item.Point.Run is not null)
            .Select(item => (item.Index, Shots: byTask[SafeTaskName(item.Point.Finding.Task, bridge)]
                .Where(shot => !used.Contains(shot.Path) && FitsRun(shot, item.Point, bridge)).ToArray())).ToArray();
        var claims = candidates.SelectMany(item => item.Shots).ToLookup(shot => shot.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var (index, matches) in candidates)
            if (matches.Length == 1 && claims[matches[0].Path].Count() == 1) output[index] = matches[0].Path;
        return output;
    }

    private static bool FitsRun(Shot shot, Context point, bool bridge) => point.Run is { } run &&
        (!bridge || shot.ArchiveId == run.ArchiveId) && shot.Time >= run.StartedAt &&
        shot.Time < run.CompletedAt.AddSeconds(1) && (shot.Time - point.Finding.Time).Duration() <= TimeSpan.FromSeconds(3);

    internal static IEnumerable<LegacyPoint> LegacyPoints(IReadOnlyList<Shot> shots, IEnumerable<RuntimeStatsRun> sourceRuns,
        string channel, DateTime day)
    {
        var bridge = channel != ExternalLogStore.LocalChannelTag;
        var end = day.AddDays(1);
        var runs = sourceRuns.Where(run => run.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase) &&
            run.StartedAt < end && run.CompletedAt.AddSeconds(5) >= day).ToArray();
        var byTask = runs.ToLookup(run => SafeTaskName(run.TaskName, bridge), StringComparer.OrdinalIgnoreCase);
        var timeouts = new Dictionary<RuntimeStatsRun, Shot>(ReferenceEqualityComparer.Instance);
        var pendingTimeouts = new Dictionary<string, Shot>(StringComparer.OrdinalIgnoreCase);
        foreach (var shot in shots)
        {
            if (shot.Model || shot.Time < day.AddSeconds(-5) || shot.Time >= end.AddSeconds(5)) continue;
            var timeout = shot.Stage.Length > 0;
            var candidates = byTask[shot.Task].Where(run => (!bridge || run.ArchiveId == shot.ArchiveId) &&
                shot.Time >= run.StartedAt && shot.Time < run.CompletedAt.AddSeconds(timeout ? 5 : 1) &&
                (!timeout || IsTimeout(run))).Take(2).ToArray();
            var run = candidates.Length == 1 ? candidates[0] : null;
            if (!timeout)
            {
                if (shot.Time.Date != day) continue;
                yield return new LegacyPoint(run?.TaskName ?? shot.Task, run,
                    CreateError(shot.Time, "日志报错", shot.Path, "shot:" + shot.Path));
                continue;
            }
            if (run is not null)
            {
                if (shot.Stage == "before_kill" || !timeouts.ContainsKey(run)) timeouts[run] = shot;
            }
            else
            {
                if (shot.Time.Date != day) continue;
                var key = shot.Path[..^(shot.Stage.Length + ".png".Length)];
                if (shot.Stage == "before_kill" || !pendingTimeouts.ContainsKey(key)) pendingTimeouts[key] = shot;
            }
        }
        foreach (var shot in pendingTimeouts.Values)
            yield return new LegacyPoint(shot.Task, null, CreateError(shot.Time, "执行超时", shot.Path, "shot:" + shot.Path));

        foreach (var run in runs)
        {
            var timeout = IsTimeout(run);
            var shot = timeout ? timeouts.GetValueOrDefault(run) : null;
            if ((shot?.Time ?? run.CompletedAt).Date != day) continue;
            if (!timeout && !run.Status.Contains("失败", StringComparison.Ordinal) &&
                !run.Status.Contains("异常", StringComparison.Ordinal)) continue;
            yield return new LegacyPoint(run.TaskName, run, CreateError(shot?.Time ?? run.CompletedAt,
                timeout ? "执行超时" : run.Status, shot?.Path, $"run:{channel}|{run.ArchiveId}|{run.TaskName}|{run.CompletedAt.Ticks}"));
        }

        RuntimeStatsError CreateError(DateTime time, string label, string? path, string id) => new(time, label, path)
        {
            Channel = channel, AnalysisId = id,
        };
    }

    private static bool IsTimeout(RuntimeStatsRun run) => run.Status.StartsWith("超时", StringComparison.Ordinal);

    internal static List<Shot> Read(string directory, bool bridge, string? channel = null)
    {
        var shots = new List<Shot>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.png"))
            {
                var match = (bridge ? BridgeName : LocalName).Match(Path.GetFileNameWithoutExtension(file.Name));
                if (!match.Success) continue;
                var time = file.LastWriteTime;
                var archive = string.Empty;
                if (bridge)
                {
                    archive = RuntimeStatsTimeline.ArchiveId(match.Groups["command"].Value);
                    if (long.TryParse(match.Groups["nanos"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                        out var nanos) && nanos > 0)
                        time = DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000).LocalDateTime;
                }
                else
                {
                    var stamp = match.Groups["time"].Value;
                    if (!DateTime.TryParseExact(stamp, stamp.Length == 9 ? "HHmmssfff" : "HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var clock))
                    {
                        FailureLog.Write("runtime-stats.shot-invalid-time", correlation: match.Groups["id"].Value,
                            level: FailureLog.Level.Warning);
                        continue;
                    }
                    time = TaskLogFindings.LogTime(time, clock.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                    time = time.AddMilliseconds(clock.Millisecond);
                }
                var id = match.Groups["id"].Value;
                var origin = match.Groups["origin"].Value;
                // 12 位十六进制标识不再代表“模型触发”：主控现在用它保存原始规则截图。
                // 只有本机显式的 model_log_error 文件名才算模型来源；桥目录的 log_error
                // 全部按原始规则/显式捕获处理，避免在传统时间线被跳过。
                var model = origin == "model_";
                var raw = origin == "raw_" || match.Groups["nanos"].Success || bridge && id.Length == 12;
                shots.Add(new Shot(file.FullName, id, match.Groups["task"].Value, time, archive, match.Groups["stage"].Value, model, raw));
            }
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.runtime-stats-screensh.read.c0d129eb", handledRoute: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("runtime-stats.enumerate-screenshots", error, channel, bridge ? 1 : 0, observations: shots.Count);
        }
        return shots;
    }

    internal static string SafeTaskName(string? name, bool bridge)
    {
        if (bridge) return AgentArtifactSink.Safe(name, "task");

        var safe = Regex.Replace(name ?? string.Empty, @"[^0-9A-Za-z_\-一-鿿]+", "_").Trim('_');
        return safe.Length == 0 ? "task" : safe;
    }
}
