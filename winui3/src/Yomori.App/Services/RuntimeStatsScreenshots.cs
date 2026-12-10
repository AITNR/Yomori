using System.Globalization;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal static class RuntimeStatsScreenshots
{
    private static readonly Regex LocalName = new(
        @"^\d{4}-\d{2}-\d{2}(?:\(\d+\))?_(?<time>\d{6}(?:\d{3})?)_(?<task>.+)_(?<id>[0-9a-f]{12})_log_error$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BridgeName = new(
        @"^(?<command>[0-9a-f]{12})_(?<task>.+?)_(?<id>\d+_(?<nanos>[0-9a-f]+)|[0-9a-f]{12})_log_error$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal sealed record Context(TaskLogFindings.Finding Finding, RuntimeStatsRun? Run);
    private sealed record Shot(string Path, string Id, string Task, DateTime Time, string ArchiveId);

    internal static string?[] Attach(IReadOnlyList<Context> points, string directory, bool bridge)
    {
        var output = new string?[points.Count];
        if (points.Count == 0) return output;
        var shots = Read(directory, bridge);
        var byId = shots.ToLookup(shot => shot.Id, StringComparer.OrdinalIgnoreCase);
        var byTask = shots.ToLookup(shot => shot.Task, StringComparer.OrdinalIgnoreCase);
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

    private static List<Shot> Read(string directory, bool bridge)
    {
        var shots = new List<Shot>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*_log_error.png"))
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
                        CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var clock)) continue;
                    time = TaskLogFindings.LogTime(time, clock.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                    time = time.AddMilliseconds(clock.Millisecond);
                }
                shots.Add(new Shot(file.FullName, match.Groups["id"].Value, match.Groups["task"].Value, time, archive));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return shots;
    }

    internal static string SafeTaskName(string? name, bool bridge)
    {
        if (bridge) return AgentArtifactSink.Safe(name, "task");

        var safe = Regex.Replace(name ?? string.Empty, @"[^0-9A-Za-z_\-一-鿿]+", "_").Trim('_');
        return safe.Length == 0 ? "task" : safe;
    }
}
