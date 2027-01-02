using Yomori.Contracts;

namespace Yomori.ViewModels;

// Pure projections shared by the original home page, run panel and channel flyout.
internal static class HostShellProjection
{
    internal static string Name(Snapshot? snapshot, string id) => string.IsNullOrEmpty(id) ? "本机" :
        snapshot?.Profile?.Channels.FirstOrDefault(c => c.Id == id)?.Name is { Length: > 0 } name ? name : id;

    internal static ChannelRun[] Lanes(RunInfo? run) => run == null ? [] : run.Channels is { Length: > 0 } lanes ? lanes :
        [new(run.Channel, run.Claim, run.CommandId, run.Generation, run.State, run.ExitCode, run.Reason, run.Finished)];

    internal static string Label(string? state) => state switch
    {
        "starting" or "preparing" => "正在准备", "waiting" => "等待执行", "running" or "started" => "执行中",
        "pausing" => "暂停中", "paused" => "已暂停", "resuming" => "正在继续", "stopping" => "停止中",
        "completed" => "已完成", "stopped" => "已停止", "timeout" => "执行超时", "failed" => "执行失败",
        "uncertain" => "结果待核对", "acknowledged" => "已确认中断", "skipped" => "已跳过",
        null => "空闲", _ => "等待后台确认"
    };

    internal static bool Abnormal(string? state) => state is "failed" or "timeout" or "uncertain" or "acknowledged";

    internal static (int Count, string[] Rows) Calendar(Snapshot view)
    {
        var names = view.Tasks.ToDictionary(t => t.Id, t => t.Name, StringComparer.Ordinal);
        var rows = new List<string>();
        int count = 0;
        foreach (var slot in view.Today)
        foreach (var queue in slot.Queues ?? [])
        {
            if (!queue.Enabled) continue;
            var tasks = queue.Tasks.Where((id, index) => (queue.EnabledEntries == null ||
                index < queue.EnabledEntries.Length && queue.EnabledEntries[index]) && names.ContainsKey(id))
                .Select(id => names[id]).ToArray();
            if (tasks.Length == 0) continue;
            count += tasks.Length;
            rows.Add($"{slot.Time ?? "手动"} · {Name(view, queue.Channel)}　{string.Join(" → ", tasks)}");
        }
        return (count, rows.ToArray());
    }

    internal static bool StillCurrent(Snapshot basis, Snapshot? next) => next != null &&
        basis.Position.Epoch == next.Position.Epoch && basis.Revision == next.Revision &&
        basis.Profile?.Version == next.Profile?.Version && basis.TodayKey == next.TodayKey &&
        !next.Maintenance && next.Unresolved == null && next.Active == null;

    internal static Command RunCommand(RunInfo run, string method, string? channel)
    {
        if (string.IsNullOrWhiteSpace(run.Batch) || run.Finished.HasValue)
            throw new InvalidOperationException("批次已变化，请核对运行状态。");
        var lanes = Lanes(run).Where(c => c.Finished == null && (channel == null || c.Channel == channel)).ToArray();
        if (lanes.Length == 0 || channel != null && lanes.Length != 1)
            throw new InvalidOperationException("执行通道已变化，请重新选择。");
        if (method == "stop-script" && !string.IsNullOrEmpty(channel) &&
            lanes[0] is { State: "running" or "paused" or "uncertain", CommandId: { Length: > 0 } command })
            return new(method, Target: run.Batch, Channel: channel, Name: command, Enabled: true);
        if (method == "stop" || method == "pause-run" && lanes.Any(CanPause) ||
            method == "resume-run" && lanes.Any(CanResume))
            return new(method, Target: run.Batch, Channel: channel);
        throw new InvalidOperationException("当前阶段不支持此操作，请等待后台更新。");
    }

    internal static bool SameRun(Snapshot? shown, Snapshot? live) => shown?.Active is { } selected &&
        live?.Active is { } current && shown.Position.Epoch == live.Position.Epoch && selected.Batch == current.Batch &&
        selected.Operation == current.Operation;

    internal static bool Settled(Snapshot? live, Guid epoch, string batch) => live is { Active: null, Latest: { Finished: not null } latest } &&
        live.Position.Epoch == epoch && latest.Batch == batch && latest.State is "completed" or "stopped" or "failed" or "timeout";

    internal static Command CancelShutdown(Snapshot? expected, Snapshot? current)
    {
        if (expected?.ShutdownBatch is not { Length: > 0 } batch || current?.Position.Epoch != expected.Position.Epoch || current.ShutdownBatch != batch)
            throw new InvalidOperationException("关机安排已变化，请重新确认。");
        return new("cancel-shutdown", Target: batch);
    }

    internal static bool CanPause(ChannelRun lane) => lane.Finished == null && lane.CanPause && !lane.CanResume;
    internal static bool CanResume(ChannelRun lane) => lane.Finished == null && lane.CanResume && !lane.CanPause;

    internal static string CloseSummary(Snapshot view)
    {
        var lines = new List<string>();
        if (view.Active is { } active)
            lines.Add($"正在执行 {Lanes(active).Count(c => c.Finished == null)} 路任务。停止会取消本批次剩余步骤。");
        if (view.Package is { } package) lines.Add($"下载或更新进度 {package.Percent}% · {package.Message}");
        if (view.Unresolved.HasValue || view.Profile?.Policy?.Pending > 0) lines.Add("后台有待核对的操作。");
        int surfaces = view.Surfaces?.Count(s => s.State is not ("closed" or "failed")) ?? 0;
        lines.Add($"后台持有 {surfaces} 路画面。退出后将释放这些连接，已授权的计划也会暂停调度。");
        lines.Add("不会注销 Windows 账户，也不会关闭独立运行的程序或系统远程桌面窗口。");
        return string.Join(Environment.NewLine, lines);
    }
}
