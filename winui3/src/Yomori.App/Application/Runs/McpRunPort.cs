using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

// Read live projections only within the already-authorized, owner-thread RPC operation.
internal sealed class McpRunPort(RunSessionOwner runs, Func<AppConfig> config,
    Func<IReadOnlyList<TaskConfig>> queue, Func<bool> transferBusy, Action save,
    Action<TaskCompatibilityIssue> reject, Func<string> status, Func<string> currentTask,
    Func<string> progress) : IMcpStartHost, IMcpQueueHost
{
    public IReadOnlyList<RdpChannel> Channels => config().Rdp.Channels;
    public IReadOnlyList<TaskConfig> ConfiguredTasks => config().Tasks;
    public RunEvidence Evidence => runs.Evidence;
    public string? AcceptedBatchId => runs.AcceptedBatchId;
    public IReadOnlyList<TaskConfig> Queue => queue();
    public bool RdpEnabled => config().Rdp.Enabled;
    public bool LocalEnabled => config().LocalExecutionEnabled;
    public bool TransferBusy => transferBusy();
    public bool StartPending => runs.StartPending;
    public bool IsRunning => runs.IsRunning;
    public bool Stopping => runs.Batch.AbortRequested;
    public string StatusText => status();
    public string CurrentTask => currentTask();
    public string Progress => progress();
    public bool IsActive(string channelId) => runs.Active(channelId) is not null;
    public void SaveConfig() => save();
    public void RejectCompatibility(TaskCompatibilityIssue issue) => reject(issue);
    public CodexObservationGuard.Writer BeforeChannelWork(IEnumerable<RdpChannel> channels) => runs.BeforeChannelWork(channels);
    public void StartBatch(ExecutionPlan plan) => _ = runs.StartCheckedAsync(plan);
    public bool Append(ChannelPlan target)
    {
        if (!runs.CanAdmitRemote(target.Channel)) return false;
        _ = runs.StartScopeAsync(runs.Batch, target.Channel.Id, new ExecutionPlan([], [target], []), appendOnly: true);
        return true;
    }
    public bool RequestStop(string? channel, bool scriptOnly) => runs.Stop(channel, scriptOnly);
}
