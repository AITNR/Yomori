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
        internal string State = "queued";
        internal DateTimeOffset? Start, End, Progress;
        internal string? Code;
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
        internal void Observe(RdpTaskEvent e)
        {
            if (End != null || e.Seq > 0 && e.Seq <= _sourceSeq) return;
            if (e.Seq > 0) { Gap |= e.Seq != _sourceSeq + 1; _sourceSeq = e.Seq; }
            if (e.Kind is not (RdpEventKinds.TaskStarted or RdpEventKinds.TaskDone or RdpEventKinds.Subtask or RdpEventKinds.Finished or "handoff")) return;
            if (e.Total != Items.Count || e.Index < 1 || e.Index > Items.Count) { Gap = true; return; }
            var at = e.ObservedAtMs is > 0 and < 253402300800000L ? DateTimeOffset.FromUnixTimeMilliseconds(e.ObservedAtMs.Value) : DateTimeOffset.UtcNow;
            var item = Items[e.Index - 1];
            if (e.Kind == RdpEventKinds.Finished && Current != item) return;
            if (e.Kind != RdpEventKinds.Finished && (item.Terminal || Current?.Index > item.Index)) return;
            Current = item;
            item.ScriptExited = e.ScriptExited ?? item.ScriptExited;
            item.GameAlive = e.GameAlive ?? item.GameAlive;
            item.ExitCode = e.ExitCode ?? item.ExitCode;
            if (e.Kind == RdpEventKinds.TaskStarted)
            {
                item.Start ??= at;
                item.State = "running";
                if (State != "stopping") State = "running";
            }
            if (e.Kind == RdpEventKinds.TaskDone)
            {
                item.End = at;
                item.State = e.IsAbnormal ? e.Result.Stage == "skipped" ? "skipped" : "failed" : "ended";
                item.Code = e.Result.Code;
            }
            if (e.Kind is RdpEventKinds.Subtask or RdpEventKinds.TaskDone) item.Progress = at;
            Note(e.Kind, at, item.Code);
        }
        internal void Finish(string state)
        {
            if (End != null) return;
            End = DateTimeOffset.UtcNow;
            State = state;
            foreach (var i in Items.Where(i => !i.Terminal))
            {
                i.State = i == Current ? state == "ended" ? "unknown" : state : Gap ? "unknown" : "not_started";
                i.End = End;
            }
            Note(state, End.Value);
        }
        internal object Snapshot(long after, bool detail, string? runId = null)
        {
            var now = DateTimeOffset.UtcNow;
            var selected = runId == null ? Current : Items.Find(x => x.Id == runId);
            var events = _events.Where(e => e.Seq > after).Take(64).ToArray();
            return new { channelId = Channel, batchId = Batch, sessionId = Instance, runId = selected?.Id,
                currentTaskId = Current?.TaskId, currentTask = Current?.Name, currentRunId = Current?.Id,
                kind = selected?.Kind, state = State, taskState = selected?.State,
                completed = Items.Count(x => x.State is "ended" or "skipped" or "failed"), total = Items.Count,
                startedAt = selected?.Start, endedAt = selected?.End, terminal = End != null,
                elapsedMs = selected?.Start is { } start ? (long?)Math.Max(0, ((selected.End ?? now) - start).TotalMilliseconds) : null,
                scriptExited = selected?.ScriptExited, gameAlive = selected?.GameAlive, exitCode = selected?.ExitCode,
                businessOutcome = "unknown", inputOwner = Current is { Kind: "script", State: "running" } ? "script" : "unknown",
                inputReleased = (bool?)null, lastProgressAt = selected?.Progress,
                progressSource = selected?.Progress == null ? "unknown" : "task_event", reason = selected?.Code,
                diagnosticId = Diagnostic, changed = Seq > after, next_seq = events.LastOrDefault()?.Seq ?? Seq,
                gap = Gap || after > Seq || _events.TryPeek(out var first) && after < first.Seq - 1,
                events = detail ? events.Select(e => new { seq = e.Seq, kind = e.Kind, runId = e.RunId, at = e.At, reason = e.Code }).ToArray() : null,
                tasks = detail ? Items.Select(i => i.Snapshot()).ToArray() : null };
        }
    }

    private readonly List<Scope> _scopes = [];
    internal Scope? Find(string? channel, string? batch = null, string? run = null) => _scopes.LastOrDefault(s =>
        (channel == null || s.Channel == channel) && (batch == null || s.Batch == batch) && (run == null || s.Items.Any(x => x.Id == run)));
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
        scope.State = "starting";
        scope.Note("starting", DateTimeOffset.UtcNow);
        session.ObserveRunEvent = scope.Observe;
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
        _scopes.Find(x => x.Instance == session.InstanceId)?.Finish(result.Stopped ? "stopped" : result.Abnormal ? "failed" : "ended");
        session.ObserveRunEvent = null;
    }
}
