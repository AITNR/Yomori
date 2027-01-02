using Microsoft.UI.Xaml;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private TimelineEvent[] _findings = [];
    private CancellationTokenSource? _statsLifetime;

    private void RefreshTimelineFindings()
    {
        // Terminal states are authoritative. Additional warnings are queried only
        // when someone opens a batch, including one whose tasks all succeeded.
        _findings = VM.StatsRuns.Where(r => Guid.TryParseExact(r.Record.SessionId, "N", out _) &&
            r.Status is "失败" or "已超时" or "待核实")
            .Select(r => new TimelineEvent(r.Source, r.TaskName, r, new RuntimeStatsError(r.CompletedAt, r.Status, null)
            {
                Channel = r.Channel,
                AnalysisId = $"{r.Record.SessionId}/{r.Channel}/{r.Record.TaskIndex}"
            })).ToArray();
        TimelineAnalysisStatus.Visibility = VM is HostPageModels && VM.StatsRuns.Any(r => Guid.TryParseExact(r.Record.SessionId, "N", out _))
            ? Visibility.Visible : Visibility.Collapsed;
        TimelineAnalysisStatus.Text = "选中脚本可查看该批次的异常和警告。";
    }
}
