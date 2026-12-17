using System.Runtime.InteropServices;

namespace Yomori.Services;

/// <summary>
/// 单个分析快照内使用。稀疏异常优先直接找；重复查询才为当天建立索引。
/// 不建立跨页面缓存，不持有上一版输入。调用方不能在查询期间修改输入。
/// </summary>
internal sealed class RuntimeRunIndex(IReadOnlyList<RuntimeStatsRun> runs, DateTime day,
    CancellationToken cancellation = default)
{
    private readonly long _day = day.Date.Ticks;
    private int _directRemaining = runs.Count <= 256 ? 16 : 1;
    private Dictionary<string, Dictionary<string, List<RuntimeStatsRun>>>? _channels;

    internal RuntimeStatsRun? Find(string channel, TaskLogFindings.Finding finding)
    {
        cancellation.ThrowIfCancellationRequested();
        if (runs.Count <= 8 || finding.Time.Date.Ticks != _day)
            return FindUnique(runs, channel, finding, cancellation);
        if (_directRemaining > 0)
        {
            _directRemaining--;
            return FindUnique(runs, channel, finding, cancellation);
        }

        _channels ??= Build();
        if (!_channels.TryGetValue(channel, out var tasks) || !tasks.TryGetValue(finding.Task, out var bucket))
            return null;
        return FindUnique(bucket, channel, finding, cancellation);
    }

    private Dictionary<string, Dictionary<string, List<RuntimeStatsRun>>> Build()
    {
        var index = new Dictionary<string, Dictionary<string, List<RuntimeStatsRun>>>(StringComparer.OrdinalIgnoreCase);
        var start = _day - TimeSpan.TicksPerSecond;
        var end = _day + TimeSpan.TicksPerDay + TimeSpan.TicksPerSecond;
        for (var i = 0; i < runs.Count; ++i)
        {
            if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
            var run = runs[i];
            // 与 FindUnique 的半开区间保持一致，包括越过午夜的一秒容差。
            if (run.CompletedAt.Ticks <= start || run.StartedAt.Ticks >= end) continue;
            if (!index.TryGetValue(run.Channel, out var tasks))
                index.Add(run.Channel, tasks = new(StringComparer.OrdinalIgnoreCase));
            var task = run.TaskName;
            if (!tasks.TryGetValue(task, out var bucket)) tasks.Add(task, bucket = new());
            bucket.Add(run);
        }
        return index;
    }

    internal static RuntimeStatsRun? FindUnique(IEnumerable<RuntimeStatsRun> runs, string channel,
        TaskLogFindings.Finding finding, CancellationToken cancellation = default)
    {
        var ticks = finding.Time.Ticks;
        string? id = finding.RunId.Length == 0 ? null : channel == ExternalLogStore.LocalChannelTag
            ? finding.RunId : RuntimeStatsTimeline.ArchiveId(finding.RunId);
        RuntimeStatsRun? match = null;

        // 时间线为数组，索引桶为 List；两者走无分配遍历，重放的 Lookup 保留流式遍历。
        if (runs is RuntimeStatsRun[] || runs is List<RuntimeStatsRun>)
        {
            ReadOnlySpan<RuntimeStatsRun> rows = runs is RuntimeStatsRun[] array ? array
                : CollectionsMarshal.AsSpan((List<RuntimeStatsRun>)runs);
            for (int i = 0; i < rows.Length; ++i)
            {
                if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
                if (!Matches(rows[i])) continue;
                if (match != null) return null;
                match = rows[i];
            }
        }
        else
        {
            var n = 0;
            foreach (var row in runs)
            {
                if ((n++ & 255) == 0) cancellation.ThrowIfCancellationRequested();
                if (!Matches(row)) continue;
                if (match != null) return null;
                match = row;
            }
        }
        return match;

        bool Matches(RuntimeStatsRun run) =>
            ticks < run.CompletedAt.Ticks + TimeSpan.TicksPerSecond &&
            string.Equals(run.Channel, channel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(run.TaskName, finding.Task, StringComparison.OrdinalIgnoreCase) &&
            ticks >= run.StartedAt.Ticks - TimeSpan.TicksPerSecond &&
            (id == null || string.Equals(id, run.ArchiveId, StringComparison.OrdinalIgnoreCase));
    }
}
