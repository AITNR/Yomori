using Yomori.Models;
using Yomori.UseCases.Runs;

internal static class McpTaskStartChecks
{
    public static Task Run()
    {
        CheckGlobalIndexes();
        CheckRunEvidence();
        using (var grant = Yomori.Services.CodexObservationGuard.TryObserve(new("alias", "user-b")))
        {
            var denied = new Host();
            Check(grant?.TryControl() == true && !new McpTaskStart(denied).Start("b", ["2"]).Started &&
                denied.Batch == null && denied.Appends == 0, "MCP may not accept an AI-controlled alias");
        }
        var h = new Host();
        IMcpTaskStart start = new McpTaskStart(h);
        var task = h.Queue[1];
        task.Enabled = false;
        task.McpTaskId = "pick";
        Check(start.Start("missing", []).InvalidSelection && start.Start("b", ["2", "bad"]).InvalidSelection,
            "invalid channel or partial selection must not start");
        h.TransferBusy = true;
        var busy = start.Start("b", ["2"]);
        Check(!busy.Started && !busy.InvalidSelection && h.Saves == 0 && h.Batch is null, "transfer gate");
        h.TransferBusy = false;
        foreach (var initiallyRunning in new[] { false, true })
        {
            var changed = new Host { IsRunning = initiallyRunning };
            changed.OnSave = () => changed.IsRunning = !initiallyRunning;
            Check(!new McpTaskStart(changed).Start("b", ["2"]).Started && changed.Saves == 1 &&
                changed.Batch is null && changed.Appends == 0, "save cannot turn a batch into an append or vice versa");
        }
        h.StartPending = true;
        var pending = start.Start("b", ["2"]);
        Check(!pending.Started && !pending.InvalidSelection && h.Saves == 0 && h.Batch is null && h.Appends == 0,
            "pending start refuses before saving");
        h.StartPending = false;
        foreach (var queueRunning in new[] { false, true })
        foreach (var transfer in new[] { false, true })
        {
            var changing = new Host { IsRunning = queueRunning };
            changing.OnSave = () =>
            {
                if (transfer) changing.TransferBusy = true;
                else changing.StartPending = true;
            };
            var refused = new McpTaskStart(changing).Start("b", ["2"]);
            Check(!refused.Started && !refused.InvalidSelection && changing.Saves == 1
                && changing.Batch is null && changing.Appends == 0, "save callback must not race batch or append");
        }
        var reply = start.Start(" USER-B ", ["2", "PICK", task.Name]);
        Check(reply.Started && reply.IsRunning && reply.Channels.SequenceEqual(new[] { "b" }) && h.Saves == 1,
            "global index, ID and scoped name deduplicate to one task and return state after handoff");
        var picked = h.Batch!.ToLaunch.Single().Tasks;
        Check(picked.Count == 2 && picked[0].Enabled && !task.Enabled && !ReferenceEquals(picked[0], task)
            && picked[1].IsFinishTask && !ReferenceEquals(picked[1], h.Queue[2]), "enable only copies and keep finish");
        Check(!start.Start(null, []).Started && !start.Start(null, ["1", "2"]).Started, "no full or mixed append");
        h.Active = true;
        var active = start.Start("b", ["2"]);
        Check(!active.Started && !active.InvalidSelection, "same scope is running");
        h.Active = false;
        h.Stopping = true;
        Check(!start.Start("b", ["pick"]).Started && h.Appends == 0, "no append while stopping");
        h.Stopping = false;
        Check(start.Start("b", ["2"]).Started && h.Appends == 1, "single idle remote append");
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

    private static void CheckRunEvidence()
    {
        var history = new RunEvidence();
        var first = TaskConfig.CreateWait("a", 1);
        var second = TaskConfig.CreateWait("a", 2);
        first.Enabled = second.Enabled = true;
        first.McpTaskId = "first";
        second.McpTaskId = "second";
        history.Reserve("batch", "a", [first, second]);
        history.Reserve("batch", "b", [first]);
        var a = history.Find("a", "batch")!;
        var b = history.Find("b", "batch")!;
        Check(a.Items.Count == 2 && b.Items.Count == 1 && a.Items[0].Id != b.Items[0].Id, "run IDs must be independent");
        Check(history.Find("b", "batch", a.Items[0].Id) == null, "no cross-channel lookup");
        var signal = a.Changed.Task;
        a.Observe(new() { Seq = 1, Kind = RdpEventKinds.TaskStarted, Index = 1, Total = 2 });
        Check(signal.IsCompleted && a.Current?.TaskId == "first" && b.Current == null, "running identity");
        var after = a.Seq;
        a.Observe(new() { Seq = 2, Kind = "log", Index = 1, Total = 2, ElapsedSeconds = 90 });
        Check(a.Seq == after && a.Current?.Progress == null, "heartbeat is not progress");
        a.Observe(new() { Seq = 3, Kind = RdpEventKinds.TaskDone, Index = 1, Total = 2, ExitCode = 7, ScriptExited = true });
        a.Observe(new() { Seq = 3, Kind = RdpEventKinds.TaskStarted, Index = 2, Total = 2 });
        Check(a.Current?.ExitCode == 7 && a.Current.ScriptExited == true && a.Current.Progress != null, "retain original exit evidence");
        a.Observe(new() { Seq = 4, Kind = RdpEventKinds.TaskStarted, Index = 2, Total = 2 });
        Check(a.Current?.TaskId == "second" && a.Items[0].Terminal, "ordered next item");
        a.Finish("stopped");
        a.Finish("ended");
        Check(a.State == "stopped" && a.Current?.State == "stopped" && b.End == null, "terminal is per session and final");
        b.Observe(new() { Seq = 1, Kind = RdpEventKinds.TaskStarted, Index = 1, Total = 1 });
        string original = b.Current!.Id;
        b.Observe(new() { Seq = 2, Kind = "handoff", Index = 1, Total = 1, ScriptExited = true });
        Check(b.State == "handoff" && b.InputReleased == null, "handoff alone is not a release receipt");
        b.Observe(new() { Seq = 3, Kind = "handoff_end", Index = 1, Total = 1, Message = "restart" });
        b.Observe(new() { Seq = 4, Kind = RdpEventKinds.TaskStarted, Index = 1, Total = 1 });
        Check(b.Current.Id != original && b.Current.TaskId == "first" && b.FindItem(original)?.State == "restarted" &&
            history.Find("b", "batch", original) == b && b.Current.Attempt == 4, "restart must not erase old attempt");
        var beforeLog = b.Seq;
        b.ObserveLog(new() { Kind = "Heartbeat", Message = "private sample" });
        Check(b.Seq == beforeLog, "heartbeat must not wake a waiter");
        b.ObserveLog(new() { Kind = "TaskFail", Message = "private sample" });
        var json = System.Text.Json.JsonSerializer.Serialize(b.Snapshot(beforeLog, true));
        Check(json.Contains("TaskFail") && !json.Contains("private sample") && b.Current.Progress == null,
            "unattributed log stays channel-level and does not leak raw data");
        var target = new Yomori.Services.CodexObservationGuard.Target("transfer-fixture", "", 17);
        var owner = Yomori.Services.CodexObservationGuard.BeginWrite(target);
        using (var grant = Yomori.Services.CodexObservationGuard.BeginHandoff(target, owner))
        using (var duplicate = Yomori.Services.CodexObservationGuard.BeginHandoff(target, owner))
            Check(!grant.Blocked && duplicate.Blocked, "only one delegated writer");
        owner.Dispose();
        using var stale = Yomori.Services.CodexObservationGuard.BeginHandoff(target, owner);
        Check(stale.Blocked, "retired writer must not authorize a handoff");
    }

    private static void CheckGlobalIndexes()
    {
        var rows = Enumerable.Range(1, 11).Select(i => TaskConfig.CreateWait(i <= 4 ? "a" : "b", i)).ToList();
        var fifth = rows[4];
        fifth.Enabled = false;
        fifth.McpTaskId = "fifth";
        rows[0].McpTaskId = "outside";
        rows[5].Name = "1";
        rows[6].Name = "2147483648";
        rows.Insert(4, TaskConfig.CreateFinish("a", 4));
        rows.Add(TaskConfig.CreateFinish("b", 12));
        var h = new Host { Queue = rows };
        var start = new McpTaskStart(h);
        var enabled = rows.Select(t => t.Enabled).ToArray();
        foreach (var invalid in new[] { "1", "4", "0", "-1", "12", "2147483648", "outside" })
            Check(start.Start("b", ["5", invalid]).InvalidSelection, "invalid or foreign index: " + invalid);
        Check(h.Saves == 0 && h.Batch is null && h.Appends == 0 && rows.Select(t => t.Enabled).SequenceEqual(enabled),
            "partially invalid selection has no side effects");
        Check(start.Start("B", ["5", "FIFTH", "11"]).Started, "both ends of the scoped list are selectable");
        var picked = h.Batch!.ToLaunch.Single().Tasks;
        Check(picked.Count == 3 && picked[0].Order == 5 && picked[1].Order == 11 && picked[2].IsFinishTask
            && picked[0].Enabled && !fifth.Enabled, "5 must not become 9; finishes do not consume indexes");
        Check(start.Start("b", ["1"]).InvalidSelection && h.Saves == 1 && h.Appends == 0,
            "wrong channel cannot append while running");
    }

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("MCP task start: " + detail);
    }

    private sealed class Host : IMcpStartHost
    {
        public Yomori.Services.CodexObservationGuard.Writer BeforeChannelWork(IEnumerable<RdpChannel> channels) =>
            Yomori.Services.CodexObservationGuard.BeginWrite(channels.Select(c =>
                new Yomori.Services.CodexObservationGuard.Target(c.Id, c.User)).ToArray());
        public IReadOnlyList<RdpChannel> Channels { get; } =
            [new RdpChannel { Id = "b", User = "user-b", Enabled = true, Host = "localhost" }];
        public IReadOnlyList<TaskConfig> Queue { get; init; } =
            [TaskConfig.CreateWait("", 1), TaskConfig.CreateWait("b", 2), TaskConfig.CreateFinish("b", 3)];
        public IReadOnlyList<TaskConfig> ConfiguredTasks => Queue;
        public bool RdpEnabled { get; set; } = true;
        public bool LocalEnabled => true;
        public bool TransferBusy { get; set; }
        public bool StartPending { get; set; }
        public Action? OnSave { get; set; }
        public bool IsRunning { get; set; }
        public bool Stopping { get; set; }
        public bool Active { get; set; }
        public string StatusText => "test";
        public ExecutionPlan? Batch { get; private set; }
        public int Saves, Appends;
        public bool IsActive(string channelId) => Active;
        public void SaveConfig() { Saves++; OnSave?.Invoke(); }
        public void RejectCompatibility(TaskCompatibilityIssue issue) => throw new InvalidOperationException(issue.Reason);
        public void StartBatch(ExecutionPlan plan) { Batch = plan; IsRunning = true; }
        public bool Append(ChannelPlan target) { Check(target.Channel.Id == "b", "append owner"); Appends++; return true; }
    }
}
