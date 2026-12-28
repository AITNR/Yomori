using Yomori.Models;
using Yomori.UseCases.Runs;

internal static class McpTaskStartChecks
{
    public static Task Run()
    {
        var h = new Host();
        IMcpTaskStart start = new McpTaskStart(h);
        var task = h.Queue[1];
        task.Enabled = false;
        task.McpTaskId = "pick";
        Check(start.Start("missing", []).InvalidSelection && start.Start("b", ["1", "bad"]).InvalidSelection,
            "invalid channel or partial selection must not start");
        h.TransferBusy = true;
        var busy = start.Start("b", ["1"]);
        Check(!busy.Started && !busy.InvalidSelection && h.Saves == 0 && h.Batch is null, "transfer gate");
        h.TransferBusy = false;
        var reply = start.Start(" USER-B ", ["1", "PICK", task.Name]);
        Check(reply.Started && reply.IsRunning && reply.Channels.SequenceEqual(new[] { "b" }) && h.Saves == 1,
            "filter before indexing, deduplicate matches, return state after handoff");
        var picked = h.Batch!.ToLaunch.Single().Tasks;
        Check(picked.Count == 2 && picked[0].Enabled && !task.Enabled && !ReferenceEquals(picked[0], task)
            && picked[1].IsFinishTask && !ReferenceEquals(picked[1], h.Queue[2]), "enable only copies and keep finish");
        Check(!start.Start(null, []).Started && !start.Start(null, ["1", "2"]).Started, "no full or mixed append");
        h.Active = true;
        Check(!start.Start("b", ["1"]).Started, "same scope is running");
        h.Active = false;
        h.Stopping = true;
        Check(!start.Start("b", ["pick"]).Started && h.Appends == 0, "no append while stopping");
        h.Stopping = false;
        Check(start.Start("b", ["1"]).Started && h.Appends == 1, "single idle remote append");
        h.IsRunning = false;
        h.RdpEnabled = false;
        var local = start.Start("b", ["pick"]);
        Check(local.Started && local.Channels.Single() == "local", "respect existing RDP switch");
        var running = h.Batch;
        Check(!start.Start(null, null).Started && ReferenceEquals(h.Batch, running), "full queue cannot replace a running batch");
        h.IsRunning = false; // Finish the simulated local run before starting another batch.
        Check(start.Start(null, null).Started && !ReferenceEquals(h.Batch, running)
            && h.Batch!.LocalTasks.Any(t => t.ChannelId == ""), "legacy full queue");
        return Task.CompletedTask;
    }

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("MCP task start: " + detail);
    }

    private sealed class Host : IMcpStartHost
    {
        public IReadOnlyList<RdpChannel> Channels { get; } =
            [new RdpChannel { Id = "b", User = "user-b", Enabled = true, Host = "localhost" }];
        public IReadOnlyList<TaskConfig> Queue { get; } =
            [TaskConfig.CreateWait("", 1), TaskConfig.CreateWait("b", 2), TaskConfig.CreateFinish("b", 3)];
        public IReadOnlyList<TaskConfig> ConfiguredTasks => Queue;
        public bool RdpEnabled { get; set; } = true;
        public bool LocalEnabled => true;
        public bool TransferBusy { get; set; }
        public bool IsRunning { get; set; }
        public bool Stopping { get; set; }
        public bool Active { get; set; }
        public string StatusText => "test";
        public ExecutionPlan? Batch { get; private set; }
        public int Saves, Appends;
        public bool IsActive(string channelId) => Active;
        public void SaveConfig() => Saves++;
        public void RejectCompatibility(TaskCompatibilityIssue issue) => throw new InvalidOperationException(issue.Reason);
        public void StartBatch(ExecutionPlan plan) { Batch = plan; IsRunning = true; }
        public void Append(ChannelPlan target) { Check(target.Channel.Id == "b", "append owner"); Appends++; }
    }
}
