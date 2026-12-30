using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

// Owner-thread projection. No execution authority, credentials, raw logs or process handles.
internal sealed class RunEvidence
{
    internal sealed class Item(TaskConfig task, int ordinal)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string? TaskId = task.McpTaskId;
        internal readonly string Kind = task.IsFinishTask ? "finish" : task.IsScriptTask ? "script" : "wait";
        internal readonly string Name = task.DisplayName;
        internal readonly int Index = ordinal;
        internal int Attempt;
        internal Item Restart() => new(new TaskConfig { Name = Name, McpTaskId = TaskId }, Index);
        internal string State = "queued";
        internal DateTimeOffset? Start, End, Progress;
        internal string? Code;
        internal string ProgressSource = "unknown";
        internal int? ExitCode;
        internal bool? ScriptExited, GameAlive;
        internal bool Terminal => End.HasValue;
        internal object Snapshot() => new { runId = Id, taskId = TaskId, kind = Kind, index = Index, task = Name,
            state = State, startedAt = Start, endedAt = End, lastProgressAt = Progress, exitCode = ExitCode,
            scriptExited = ScriptExited, gameAlive = GameAlive, reason = Code, businessOutcome = "unknown" };
    }

    internal sealed record Change(long Seq, string Kind, string? RunId, DateTimeOffset At, string? Code);
    internal sealed class Scope(string batch, string channel, IEnumerable<TaskConfig> tasks)
    {
        internal readonly string Batch = batch, Channel = channel;
        internal readonly List<Item> Items = RunHostActions.OrderEnabledRemoteTasks(tasks).Select((t, i) => new Item(t, i + 1)).ToList();
        internal readonly string Diagnostic = Guid.NewGuid().ToString("N")[..12];
        internal string? Instance;
        internal string? TerminalGeneration;
        internal WeakReference<RdpChannelSession>? Live;
        internal readonly List<Item> PreviousAttempts = [];
        internal bool? InputReleased;
        internal string State = "accepted";
        internal Item? Current;
        internal DateTimeOffset? End;
        internal long Seq;
        internal bool Gap;
        internal TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<Change> _events = new();
        private long _sourceSeq;
        internal void Note(string kind, DateTimeOffset at, string? code = null)
        {
            _events.Enqueue(new(++Seq, kind, Current?.Id, at, code));
            if (_events.Count > 128) _events.Dequeue();
            var old = Changed;
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }
        internal void ObserveLog(RdpLiveLog log)
        {
            if (End != null || log.Kind == "Heartbeat") return;
            // Project only known categories. Log text can contain credentials or paths.
            string? kind = log.Kind switch {
                "TaskStart" or "TaskDone" or "TaskFail" or "Node" or "NodeFail" or "Gap" or "Warn" or "Notice" => log.Kind,
                _ => log.IsAbnormal ? "Warn" : null };
            if (kind == null) return;
            var at = DateTimeOffset.UtcNow;
            // Raw lines are attributed to the authenticated channel command, never
            // to a task by matching its name. Expose them as channel-level events.
            _events.Enqueue(new(++Seq, "script_log", null, at, kind));
            if (_events.Count > 128) _events.Dequeue();
            var old = Changed;
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }
        internal void Observe(RdpTaskEvent e)
        {
            if (End != null || e.Seq > 0 && e.Seq <= _sourceSeq) return;
            if (e.Seq > 0) { Gap |= e.Seq != _sourceSeq + 1; _sourceSeq = e.Seq; }
            if (e.Kind is not (RdpEventKinds.TaskStarted or RdpEventKinds.TaskDone or RdpEventKinds.Subtask or RdpEventKinds.Finished or "handoff" or "handoff_end")) return;
            if (e.Total != Items.Count || e.Index < 1 || e.Index > Items.Count) { Gap = true; return; }
            var at = e.ObservedAtMs is > 0 and < 253402300800000L ? DateTimeOffset.FromUnixTimeMilliseconds(e.ObservedAtMs.Value) : DateTimeOffset.UtcNow;
            var item = Items[e.Index - 1];
            if (e.Kind == RdpEventKinds.Finished && Current != item) return;
            if (e.Kind == RdpEventKinds.TaskStarted && item.State == "restarted")
            {
                PreviousAttempts.Add(item);
                if (PreviousAttempts.Count > 64) PreviousAttempts.RemoveAt(0);
                item = Items[e.Index - 1] = item.Restart();
            }
            if (e.Kind != RdpEventKinds.Finished && (item.Terminal || Current?.Index > item.Index)) return;
            Current = item;
            item.ScriptExited = e.ScriptExited ?? item.ScriptExited;
            item.GameAlive = e.GameAlive ?? item.GameAlive;
            item.ExitCode = e.ExitCode ?? item.ExitCode;
            if (e.Kind == "handoff" && item.ScriptExited == true && State != "stopping")
            {
                State = item.State = "handoff";
                InputReleased = null; // not an idle proof; the agent checks again at every transfer
            }
            if (e.Kind == "handoff_end")
            {
                item.State = e.Message switch { "restart" => "restarted", "skip" => "skipped", "continue" => "continued", _ => "unknown" };
                item.End = at;
                InputReleased = true;
                if (State != "stopping") State = "starting";
            }
            if (e.Kind == RdpEventKinds.TaskStarted)
            {
                InputReleased = null;
                item.Attempt = e.Seq is > 0 and <= int.MaxValue ? (int)e.Seq : 0;
                item.Start ??= at;
                item.State = "running";
                if (State != "stopping") State = "running";
            }
            if (e.Kind == RdpEventKinds.TaskDone)
            {
                InputReleased = null;
                item.End = at;
                item.State = e.IsAbnormal ? e.Result.Stage == "skipped" ? "skipped" : "failed" : "ended";
                item.Code = e.Result.Code;
            }
            if (e.Kind is RdpEventKinds.Subtask or RdpEventKinds.TaskDone)
            {
                item.Progress = at;
                item.ProgressSource = e.Kind;
            }
            Note(e.Kind, at, item.Code);
        }
        internal Item? FindItem(string runId) => Items.Find(x => x.Id == runId) ?? PreviousAttempts.Find(x => x.Id == runId);
        internal void Finish(string state)
        {
            if (End != null) return;
            End = DateTimeOffset.UtcNow;
            State = state;
            Live = null;
            foreach (var i in Items.Where(i => !i.Terminal))
            {
                i.State = i == Current ? state == "ended" ? "unknown" : state : Gap ? "unknown" : "not_started";
                i.End = End;
            }
            Note(state, End.Value);
        }
        internal object Snapshot(long after, bool detail, string? runId = null, bool? idle = null)
        {
            var now = DateTimeOffset.UtcNow;
            var selected = runId == null ? Current : FindItem(runId);
            var events = _events.Where(e => e.Seq > after).Take(64).ToArray();
            return new { channelId = Channel, batchId = Batch, sessionId = Instance, runId = selected?.Id,
                currentTaskId = Current?.TaskId, currentTask = Current?.Name, currentRunId = Current?.Id,
                kind = selected?.Kind, state = State, taskState = selected?.State,
                completed = Items.Count(x => x.State is "ended" or "skipped" or "failed" or "continued"), total = Items.Count,
                startedAt = selected?.Start, endedAt = selected?.End, terminal = End != null,
                elapsedMs = selected?.Start is { } start ? (long?)Math.Max(0, ((selected.End ?? now) - start).TotalMilliseconds) : null,
                scriptExited = selected?.ScriptExited, gameAlive = selected?.GameAlive, exitCode = selected?.ExitCode,
                businessOutcome = "unknown", inputOwner = State == "handoff" ? "handoff" : Current is { Kind: "script", State: "running" } ? "script" : "unknown",
                inputReleased = selected == Current ? idle ?? InputReleased : null, lastProgressAt = selected?.Progress,
                progressSource = selected?.ProgressSource ?? "unknown", progressConfidence = selected?.Progress == null ? "unknown" : "observed",
                reason = selected?.Code, progressAgeMs = selected?.Progress is { } progress ? (long?)Math.Max(0, (now - progress).TotalMilliseconds) : null,
                diagnosticId = Diagnostic, changed = Seq > after, next_seq = events.LastOrDefault()?.Seq ?? Seq,
                gap = Gap || after > Seq || _events.TryPeek(out var first) && after < first.Seq - 1,
                events = detail ? events.Select(e => new { seq = e.Seq, kind = e.Kind, runId = e.RunId, at = e.At, reason = e.Code }).ToArray() : null,
                previousAttempts = detail ? PreviousAttempts.Select(i => i.Snapshot()).ToArray() : null,
                tasks = detail ? Items.Select(i => i.Snapshot()).ToArray() : null };
        }
    }

    private readonly List<Scope> _scopes = [];
    internal Scope? Find(string? channel, string? batch = null, string? run = null) => _scopes.LastOrDefault(s =>
        (channel == null || s.Channel == channel) && (batch == null || s.Batch == batch) && (run == null || s.FindItem(run) != null));
    internal void Reserve(string batch, string channel, IEnumerable<TaskConfig> tasks)
    {
        _scopes.RemoveAll(x => x.End != null && x.End < DateTimeOffset.UtcNow.AddHours(-24));
        while (_scopes.Count >= 128 && _scopes.Find(x => x.End != null) is { } old) _scopes.Remove(old);
        var scope = new Scope(batch, string.IsNullOrEmpty(channel) ? "local" : channel, tasks);
        _scopes.Add(scope);
        scope.Note("accepted", DateTimeOffset.UtcNow);
    }
    internal void Bind(string batch, RdpChannelSession session, IEnumerable<TaskConfig> tasks)
    {
        string channel = session.IsRemote ? session.ChannelId : "local";
        if (Find(channel, batch) is not { Instance: null, End: null }) Reserve(batch, channel, tasks);
        var scope = Find(channel, batch)!;
        scope.Instance = session.InstanceId;
        scope.Live = new(session);
        scope.State = "starting";
        scope.Note("starting", DateTimeOffset.UtcNow);
        session.ObserveRunEvent = scope.Observe;
        session.ObserveRunLog = scope.ObserveLog;
    }
    internal void RejectUnbound(string batch, bool stopped)
    {
        foreach (var scope in _scopes.Where(x => x.Batch == batch && x.Instance == null)) scope.Finish(stopped ? "stopped" : "failed");
    }
    internal void Stopping(RdpChannelSession session)
    {
        if (_scopes.Find(x => x.Instance == session.InstanceId && x.End == null) is not { } scope || scope.State == "stopping") return;
        scope.State = "stopping";
        scope.Note("stopping", DateTimeOffset.UtcNow);
    }
    internal void Complete(RdpChannelSession session, RunPartResult result)
    {
        if (_scopes.Find(x => x.Instance == session.InstanceId) is { } scope)
        {
            scope.TerminalGeneration = session.EvidenceGeneration;
            scope.Finish(result.Stopped ? "stopped" : result.Abnormal ? "failed" : "ended");
        }
        session.ObserveRunEvent = null;
        session.ObserveRunLog = null;
    }
}
