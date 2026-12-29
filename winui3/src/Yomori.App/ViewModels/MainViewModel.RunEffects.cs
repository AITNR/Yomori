using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Runs;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : IRunSessionEffects
{
    bool IRunSessionEffects.TransferBusy => ScriptTransferGate.BlocksStart;
    bool IRunSessionEffects.AutoExit => Config.AutoExitAfterDone && !CodexSessions.HeaderOwns;
    CodexObservationGuard.Writer IChannelControlAccess.BeforeChannelWork(IEnumerable<RdpChannel> channels) => BeforeChannelWork(channels);
    void IRunSessionEffects.RejectControl() => AppendLog(CodexObservationGuard.BusyReason);
    Task IRunSessionEffects.OnOwner(Action action) => RunOnUiThreadAsync(action);
    Task<bool> IRunSessionEffects.CheckAgents(IEnumerable<RdpChannel> channels, Func<bool> current, Func<string, bool>? included) =>
        EnsureChannelAgentsAsync(channels, current: current, included: included);
    void IRunSessionEffects.Reject(TaskCompatibilityIssue issue)
    {
        LogCompatibilityRejection("channel-batch", issue);
        _ = DialogHelper.ShowMessageAsync("任务无法执行", issue.Reason);
    }

    void IRunSessionEffects.Refresh() => RaisePanelChanged();
    void IRunSessionEffects.Preparing(RdpChannelSession session)
    {
        session.SetStatusText("正在检查通道代理…");
        MirrorSessionIfActive(session);
    }

    void IRunSessionEffects.StartLocal(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks, RunBatch batch)
    {
        _runTaskErrorCount = 0;
        var initialized = false;
        try
        {
            StartLocalRunCore(session, tasks, batch);
            initialized = true;
        }
        finally
        {
            if (!initialized && ReferenceEquals(batch, Runs.Batch))
            {
                _runner = null;
                _runTask = null;
            }
        }
    }

    Task IRunSessionEffects.StartRemote(IReadOnlyList<ChannelPlan> plans, bool validated) =>
        validated ? RunChannelsAsync(plans, prevalidated: true) : LaunchBatchChannels(plans, ChannelLaunchPolicy.Normal, null);

    private void StartScheduledBatch(ExecutionPlan plan, ChannelLaunchPolicy policy,
        IReadOnlyDictionary<string, CalendarLaunchContext>? contexts = null) =>
        Runs.Start(plan, () => _ = LaunchBatchChannels(plan.ToLaunch, policy, contexts));

    private Task LaunchBatchChannels(IReadOnlyList<ChannelPlan> plans, ChannelLaunchPolicy policy,
        IReadOnlyDictionary<string, CalendarLaunchContext>? contexts)
    {
        AppendLog($"本轮启动 {plans.Count} 条会话通道并行执行：" +
            string.Join("、", plans.Select(p => p.Channel.DisplayName)) + "。");
        return RunChannelsAsync(plans, prevalidated: false, policy: policy, contexts: contexts);
    }

    void IRunSessionEffects.StopLocal() => _runner?.RequestStop();
    void IRunSessionEffects.StopRejected(RdpChannelSession session) =>
        AppendChannelLog(session, "停止请求发送失败，请检查通道代理连接后重试。");
    void IRunSessionEffects.CancelReturn() => _controllerSessionReturn.CancelPending();
    void IRunSessionEffects.CancelCalendar(string operation, string batchId) => CancelCalendarDispatchConvergence(operation, batchId);
    void IRunSessionEffects.ReleaseCalendar(RdpChannelSession session) => ReleaseCalendarDispatchSession(session);
    void IRunSessionEffects.EndStall(RdpChannelSession session) => EndStallPreview(session);
    void IRunSessionEffects.SelectNext(RdpChannelSession session) => FinishChannel(session);
    void IRunSessionEffects.Failed(RdpChannelSession session, string status, bool stopped)
    {
        session.UpdateLocal(phase: stopped ? "stopped" : "error", statusText: status);
        if (!session.IsRemote) StatusText = status;
        MirrorSessionIfActive(session);
    }
}
