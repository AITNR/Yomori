namespace Yomori.Services;

/// <summary>
/// 日历与趋势图只需要每天的次数和秒数，不为每一笔运行再建一份分组。
/// “全部”复用 VM 的只读快照；切换单个来源时只复制被选中的引用。
/// </summary>
internal sealed class RuntimeStatsTrend
{
    private readonly Dictionary<DateTime, (int Count, long Seconds)> _days = new();
    internal IReadOnlyList<RuntimeStatsRun> Runs { get; }
    internal long TotalSeconds { get; }
    internal (int Count, long Seconds) On(DateTime date) => _days.GetValueOrDefault(date.Date);

    internal RuntimeStatsTrend(IReadOnlyList<RuntimeStatsRun> snapshot, string? selected = null)
    {
        Runs = selected is null ? snapshot : snapshot.Where(run => run.Source == selected).ToArray();
        long total = 0;
        for (var i = 0; i < Runs.Count; ++i)
        {
            var run = Runs[i];
            var date = run.CompletedAt.Date;
            var seconds = run.Seconds;
            var day = On(date);
            _days[date] = (day.Count + 1, checked(day.Seconds + seconds));
            total = checked(total + seconds);
        }
        TotalSeconds = total;
    }
}
