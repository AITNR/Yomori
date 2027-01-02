using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using static Yomori.ViewModels.HostShellProjection;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    void IWindowRunPanel.Start()
    {
        if (ShellCanStart) ShellStartRequested?.Invoke();
    }
    CalendarDocument IWindowRunPanel.ReadCalendar() => ((ICalendarPage)this).ReadCalendar();
    CalendarSlotPreview IWindowRunPanel.PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day, ChannelLaunchPolicy policy) =>
        ((ICalendarPage)this).PreviewCalendarSlotStart(doc, slot, day, policy);
    async Task IWindowRunPanel.StartScopeAsync(string id)
    {
        if (!ShellCanStart) return;
        try
        {
            var day = DateOnly.FromDateTime(DateTime.Today);
            var doc = ShellPanel.ReadCalendar();
            var selected = CalendarHeaderTarget.Choose(doc, day, null, slot =>
            {
                var preview = ((ICalendarPage)this).PreviewCalendarSlotStart(doc, slot, day, ChannelLaunchPolicy.CalendarConnect, id);
                return (preview.CandidateChannels, preview.Message);
            });
            Report(selected.Slot == null ? selected.Message : await ShellPanel.StartCalendarSlotAsync(day, selected.Slot.Id,
                doc.Revision, id, false, () => !_detached && !_session.HasDrafts, ChannelLaunchPolicy.CalendarConnect, CalendarExecutionScope.Date));
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.shell.start-scope.0ced21ab", handledRoute: true);
            ShellFailure("启动通道", error);
        }
    }

    async Task<string> IWindowRunPanel.StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId,
        bool automatic, Func<bool> stillCurrent, ChannelLaunchPolicy policy, CalendarExecutionScope executionScope)
    {
        const string stale = "后台、日期、通道、草稿或编排已变化，请重新核对。";
        if (automatic || policy != ChannelLaunchPolicy.CalendarConnect || !ShellCanStart || Current is not { } basis ||
            basis.Revision != expectedRevision || basis.Profile == null || _session.HasDrafts || !stillCurrent()) return stale;
        bool Valid() => !_detached && ShellWritable && !_session.HasDrafts && stillCurrent() && StillCurrent(basis, Current) &&
            day == DateOnly.FromDateTime(DateTime.Today) && basis.TodayKey == DailyCalendar.Key(day);
        if (!Valid()) return stale;
        var slot = ShellPanel.ReadCalendar().ResolveForExecution(day, executionScope).SingleOrDefault(s => s.Id == slotId);
        if (slot == null) return stale;
        _shellBusy = true;
        try
        {
            RefreshShellControls();
            string? rule = executionScope switch { CalendarExecutionScope.Daily => "daily", CalendarExecutionScope.Weekly => "weekly", _ => null };
            var check = new Command("preflight", Revision: expectedRevision, Target: slotId, Name: rule, Channel: channelId,
                Scope: basis.TodayKey, Version: basis.Profile.Version);
            var reply = await _session.QueryAsync(check);
            if (reply.Error is { } error) return ShellError(error);
            if (!Valid() || reply.Position.Epoch != basis.Position.Epoch || reply.Checks is not { Length: > 0 } rows ||
                rows.Any(r => channelId != null && r.Channel != channelId || !slot.Queues.Any(q => q.Enabled && q.ChannelId == r.Channel)) ||
                rows.Select(r => r.Channel).Distinct(StringComparer.Ordinal).Count() != rows.Length) return stale;
            var lines = rows.Select(row =>
            {
                var finish = slot.Queues.FirstOrDefault(q => q.ChannelId == row.Channel)?.Finish;
                var effect = finish switch { "logoff" => "，完成后注销账户", "disconnect" => "，完成后断开连接", _ => "" };
                var wait = row.AgentWaitSeconds > 0 ? $"，最多等待代理 {row.AgentWaitSeconds} 秒" : "";
                return $"{Name(basis, row.Channel)} · " + (row.Problem ?? $"{row.Steps} 步{wait}{effect}");
            });
            bool ready = rows.All(r => r.Problem == null && r.Steps > 0);
            var confirm = new ContentDialog
            {
                Title = ready ? $"执行今日安排 · {slot.Time ?? "手动时段"}？" : "有队列尚未通过检查",
                Content = new ScrollViewer { MaxHeight = 340, Content = new TextBlock
                    { Text = string.Join(Environment.NewLine, lines), TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap } },
                PrimaryButtonText = ready ? "开始执行" : "", CloseButtonText = ready ? "取消" : "关闭",
                DefaultButton = ContentDialogButton.Close
            };
            if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !ready) return "未启动任务。";
            if (!Valid()) return stale;
            var result = await _session.SendForEpochAsync(check with { Method = "start", Operation = Guid.NewGuid() }, basis.Position.Epoch);
            return result.Error is { } fault ? ShellError(fault) : "后台已接收执行请求，请查看运行进度。";
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.shell.start-calendar.80b3e58a", handledRoute: true);
            return ShellFailure("执行安排", error);
        }
        finally { _shellBusy = false; RefreshShellControls(); }
    }

    (ChannelRunAction Action, bool CanAct, bool ShowStop, bool CanStop) IWindowRunPanel.GetChannelRunControls(string id)
    {
        var lane = ShellActiveLanes.FirstOrDefault(c => c.Channel == id && c.Finished == null);
        if (lane == null) return (ChannelRunAction.Start, ShellCanStart, false, false);
        if (lane.State == "stopping") return (ChannelRunAction.Stopping, false, true, false);
        if (CanResume(lane)) return (ChannelRunAction.Resume, ShellControllable, true, ShellStopAvailable);
        if (CanPause(lane)) return (ChannelRunAction.Pause, ShellControllable, true, ShellStopAvailable);
        return (lane.State == "running" ? ChannelRunAction.Pause : ChannelRunAction.Starting, false, true, ShellStopAvailable);
    }
    void IWindowRunPanel.Pause() => _ = ShellControlAsync("pause-run", null);
    void IWindowRunPanel.Resume() => _ = ShellControlAsync("resume-run", null);
    void IWindowRunPanel.ToggleScopePause(string id)
    {
        var control = ShellPanel.GetChannelRunControls(id);
        if (control.CanAct && control.Action is ChannelRunAction.Pause or ChannelRunAction.Resume)
            _ = ShellControlAsync(control.Action == ChannelRunAction.Pause ? "pause-run" : "resume-run", id);
    }
    Task<bool> IWindowRunPanel.StopAsync(Snapshot? expected) => ShellControlAsync("stop", null, expected);
    void IWindowRunPanel.StopScope(string id, bool stopScriptOnly) => _ = ShellControlAsync(stopScriptOnly ? "stop-script" : "stop", id);
    private async Task<bool> ShellControlAsync(string method, string? id, Snapshot? expected = null)
    {
        var basis = expected ?? _shellPublished;
        bool stopping = method is "stop" or "stop-script";
        if (!(stopping ? ShellStopAvailable : ShellControllable) || basis?.Active is not { } run || !SameRun(basis, Current))
        {
            Report("运行目标已变化，请核对当前批次后重试。");
            return false;
        }
        if (!stopping) _shellBusy = true;
        try
        {
            RefreshShellControls();
            var command = RunCommand(run, method, id);
            var target = stopping ? _session.EmergencyFor(basis) : default;
            if (method == "stop-script")
            {
                var confirm = new ContentDialog { Title = "仅停止当前脚本？", CloseButtonText = "取消", PrimaryButtonText = "仅停脚本",
                    Content = $"将停止 {Name(basis, id!)} 的脚本，取消该通道后续步骤并保留游戏。其他通道继续执行。",
                    DefaultButton = ContentDialogButton.Close };
                if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary) return false;
            }
            if (_detached || !SameRun(basis, Current) || Current?.Active is not { } current || RunCommand(current, method, id) != command)
                throw new InvalidOperationException("目标已变化。");
            var reply = stopping ? await _session.SendEmergencyAsync(command, target) :
                await _session.SendForEpochAsync(command, basis.Position.Epoch);
            if (_detached || stopping && Current?.Active != null && !SameRun(basis, Current)) return false;
            if (reply.Error is { } fault) { Report(ShellError(fault)); return false; }
            if (method is "stop" or "stop-script" && Current?.Active?.Batch == run.Batch)
                Report("已请求停止，正在等待后台结算。");
            return true;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.shell.control.e81dd90a", handledRoute: true);
            if (!_detached && (!stopping || SameRun(basis, Current))) ShellFailure("控制任务", error);
            return false;
        }
        finally { if (!stopping) { _shellBusy = false; if (!_detached) RefreshShellControls(); } }
    }
    void IWindowRunPanel.NotifyStopFallback() => Report("后台尚未确认停止，请核对通道状态。不会强制结束进程。");
    void IWindowRunPanel.NotifyStopNotice(string message) => Report(message);
    Task IWindowRunPanel.CancelShutdownAsync() => ShellCancelShutdownAsync(_shellPublished);
    internal async Task ShellCancelShutdownAsync(Snapshot? expected)
    {
        try
        {
            var command = CancelShutdown(expected, Current);
            var reply = await _session.SendForEpochAsync(command, expected!.Position.Epoch);
            Report(reply.Error is { } fault ? ShellError(fault) : "已请求取消本次关机，请核对后台状态。");
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.shell.cancel-shutdown.24271753", handledRoute: true);
            ShellFailure("取消关机", error);
        }
    }
    string IWindowRunPanel.DescribeRunningForClose() => Current is { } view ? CloseSummary(view) : _session.Status;
    private static string ShellError(Fault error) => error.MayHaveApplied ? "操作结果待核实，请勿重复提交。" :
        $"{error.Message} {error.Action}".Trim();
    private string ShellFailure(string action, Exception error)
    {
        FailureLog.Write("window.host-command", error, localOnly: true);
        string message = _session.HasPending ? "有操作尚待核实，请勿重复提交。" : $"{action}未获确认，请核对后台状态。";
        Report(message);
        return message;
    }
}
