using Yomori.Contracts;
using Yomori.WebBridge;

namespace WebApiChecks;

// No real pipes, process launches, configuration or devices. Grants, HTTP handlers and ledgers are production code.
internal sealed class TaskHostFixture(Guid epoch, bool trackEdits = false) : IWebTaskHost, IWebArrangementHost
{
    internal const string Slot = "slot-a", Channel = "channel-a", Day = "2027-01-02", Profile = "profile-1";
    internal string Batch { get; private set; } = Guid.NewGuid().ToString("N");
    internal bool Enabled, LoseStartReply, LoseStopReply, LoseEditReply, Conflict, IncludeHidden;
    internal int Starts, Stops, Edits, Probes, StartChecks, StopChecks, OperationReads, ChannelReads;
    internal WebStopTarget? LastStop;
    internal long Revision { get; private set; } = 7;
    internal Action? DuringCheck;
    internal WebArrangementRequest? LastEdit;
    // The browser has one adjacent editable pair and a gap that must stay impassable.
    private string[] _entries = trackEdits ? ["t1", "t3", "", "private-task", "t2"] : ["t1", "", "private-task", "t2"];
    private bool[] _enabledEntries = trackEdits ? [true, false, true, true, false] : [true, true, true, false];
    private readonly Stack<(Guid Operation, string[] Entries, bool[] Enabled)> _undo = new();
    private RunInfo? _run;
    private readonly Cursor _position = new(epoch, 1);

    public Task<bool> IsEnabledAsync(Guid expected, CancellationToken ct)
    {
        Probes++;
        return Task.FromResult(Enabled && expected == epoch);
    }

    internal Task<Snapshot> SnapshotAsync(CancellationToken ct)
    {
        var active = _run?.State == "running" ? _run : null;
        var latest = active == null ? _run : null;
        return Task.FromResult(new Snapshot(_position, Revision, false, new(1, false),
            [new("t1", "浏览器任务", true, 1, null), new("t2", "第二任务", true, 1, null),
             new("t3", "相邻任务", true, 1, null)],
            [new(Slot, null, [], [Channel],
                [new(Channel, true, [.. _entries], EnabledEntries: [.. _enabledEntries])])],
            active, latest, 0, false, "fixture-private", TodayKey: Day,
            Profile: new(Profile, "", false, false, false, [new(Channel, "浏览器通道", true, "")]), TodayScope: "daily"));
    }

    public Task<WebStartPlan?> PreflightAsync(WebTaskGrant grant, WebStartTarget target, CancellationToken ct)
    {
        StartChecks++;
        DuringCheck?.Invoke();
        if (target.Slot != Slot || target.TodayKey != Day || target.Revision != Revision || target.ProfileVersion != Profile)
            return Task.FromResult<WebStartPlan?>(null);
        var visible = new WebQueuePlan(Channel, [new("t1", 0, false), new("", 10, false)]);
        return Task.FromResult<WebStartPlan?>(new(target, new string('A', 64), IncludeHidden
            ? [visible, new("hidden", [new("private-task", 0, false)])] : [visible]));
    }

    public Task<WebStopPlan?> CheckStopAsync(WebTaskGrant grant, WebStopTarget target, CancellationToken ct)
    {
        StopChecks++;
        return Task.FromResult<WebStopPlan?>(target.Epoch == epoch && target.Batch == Batch && target.Channel == Channel &&
            _run is { State: "running" } ? new(target, Slot, _run.Operation) : null);
    }

    public Task<Reply> StartCheckedAsync(WebTaskGrant grant, WebStartPlan plan, Guid operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        grant.Revoked.ThrowIfCancellationRequested();
        Starts++;
        if (trackEdits) Batch = Guid.NewGuid().ToString("N");
        _run = new(operation, Batch, Slot, "running", DateTimeOffset.UtcNow,
            Channels: [new(Channel, null, null, null, "running")]);
        if (LoseStartReply) { LoseStartReply = false; throw new IOException("fixture-private"); }
        return Task.FromResult(new Reply(Guid.NewGuid(), _position, Run: _run, ObjectId: Batch, Revision: Revision));
    }

    public Task<Reply> StopCheckedAsync(WebTaskGrant grant, WebStopPlan plan, CancellationToken ct)
    {
        grant.Revoked.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        Stops++;
        LastStop = plan.Target;
        if (_run is not { State: "running" } run || plan.RunOperation != run.Operation || plan.Target.Batch != run.Batch ||
            plan.Target.Channel != Channel || plan.Target.Epoch != epoch || plan.Slot != run.Slot)
            throw new InvalidOperationException("Unexpected stop target");
        var now = DateTimeOffset.UtcNow;
        _run = run with { State = "stopped", Finished = now, Channels = [new(Channel, null, null, null, "stopped", Finished: now)] };
        if (LoseStopReply) { LoseStopReply = false; throw new IOException("fixture-private"); }
        return Task.FromResult(new Reply(Guid.NewGuid(), _position, ObjectId: plan.Target.Batch));
    }

    public Task<Reply> ReadOperationAsync(Guid expected, Guid operation, CancellationToken ct)
    {
        OperationReads++;
        if (expected != epoch || operation != _run?.Operation) throw new InvalidOperationException("Unexpected operation");
        return Task.FromResult(new Reply(Guid.NewGuid(), _position, Run: _run, ObjectId: Batch, Revision: Revision));
    }

    public Task<Reply> ReadHistoryAsync(Guid expected, int offset, CancellationToken ct) => throw new InvalidOperationException();

    public Task<Reply> ReadChannelAsync(WebStopTarget target, CancellationToken ct)
    {
        ChannelReads++;
        if (target != LastStop || target.Batch != _run?.Batch) throw new InvalidOperationException("Unexpected channel");
        return Task.FromResult(new Reply(Guid.NewGuid(), _position, Run: _run, ObjectId: target.Batch));
    }

    public Task<Reply> ApplyArrangementAsync(WebTaskAccess access, WebArrangementRequest request,
        CancellationToken revoked, CancellationToken ct)
    {
        revoked.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        LastEdit = request;
        Edits++;
        if (Conflict || trackEdits && request.Revision != Revision) return Task.FromResult(new Reply(Guid.NewGuid(), _position,
            new("revision", "arrangement", "fixture-private", "fixture-private"), Revision: Revision));
        // HTTP contract checks reuse a fixed snapshot. The open browser reads back each edit.
        if (trackEdits)
        {
            if (request.Action == "undo" && _undo.TryPeek(out var undo) && request.UndoOperation == undo.Operation)
            {
                _undo.Pop();
                (_entries, _enabledEntries) = (undo.Entries, undo.Enabled);
            }
            else if (request.Index is int index && index >= 0 && index < _entries.Length && _entries[index] == request.TaskId)
            {
                var previous = (request.Operation, (string[])_entries.Clone(), (bool[])_enabledEntries.Clone());
                if (request is { Action: "toggle-entry", Enabled: bool enabled } && _enabledEntries[index] != enabled)
                    _enabledEntries[index] = enabled;
                else if (request is { Action: "move-entry", Destination: int to } && Math.Abs(to - index) == 1 &&
                    to >= 0 && to < _entries.Length && _entries[to] is "t1" or "t3")
                {
                    (_entries[index], _entries[to]) = (_entries[to], _entries[index]);
                    (_enabledEntries[index], _enabledEntries[to]) = (_enabledEntries[to], _enabledEntries[index]);
                }
                else throw new InvalidOperationException("Unexpected browser arrangement change");
                _undo.Push(previous);
            }
            else throw new InvalidOperationException("Unexpected browser arrangement target");
            Revision++;
        }
        if (LoseEditReply) { LoseEditReply = false; throw new IOException("fixture-private"); }
        return Task.FromResult(new Reply(Guid.NewGuid(), _position, Revision: request.Revision + 1));
    }
}
