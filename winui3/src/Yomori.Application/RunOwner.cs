using Yomori.Domain.Runs;

namespace Yomori.Backend;

public sealed record Child(string Id, string Name, string File, int DelaySeconds, string Args = "", string? Locator = null, string? Fingerprint = null);
public sealed record LogSource(string Encoding, string View, string[] Keywords, bool FollowTail, string Preset, string Pattern);
public sealed record Launch(string? File, int TimeoutMinutes, int WaitSeconds, string Name, IReadOnlyList<Child> Children, string? Log = null, string Args = "", LogSource? Source = null, string TimeoutAction = "kill_and_continue", string WaitMode = "direct_process", string? MonitorPath = null, string? MonitorKeyword = null, int PictureSeconds = 0, string? CleanupTarget = null, Guid StallObservation = default)
{
    [System.Text.Json.Serialization.JsonIgnore] public Func<bool>? StallLive { get; init; }
}
public sealed record Work(string Batch, string Slot, string Claim, IReadOnlyList<Launch> Steps, string Channel, string? Generation, string? Command, bool TimeoutShots = false, bool ErrorShots = false,
    WaitGuard? Before = null, string Finish = "keep", WaitGuard? Admission = null, int AgentWaitSeconds = 0, bool AutoConnect = false);
public sealed record WaitGuard(long Revision, DateOnly Day, string ConfigVersion);
public sealed record Completion(string State, int? ExitCode, string? Reason);
public interface IExecutor
{
    Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly);
}
public interface ICalendar
{
    long Revision { get; }
    IReadOnlyList<Work> Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now, string? channel, string? day, string? rule);
    void Bind(Work work);
    Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic);
}
public interface INoticeSink
{
    void Completed(string batch, Completion result);
}

// Called only by the owner of the ordered command queue. Waiting for a process is never
// part of that queue. Only the matching session can publish its terminal result.
public sealed class RunOwner(ICalendar calendar, IExecutor executor, TimeProvider clock)
{
    private sealed record Session(Work Work, RunCommandRequest Command, CancellationTokenSource Stop)
    {
        public volatile bool ScriptOnly;
        public string? BoundGeneration { get; set; }
    }
    private sealed class Batch(string id)
    {
        public string Id { get; } = id;
        public Dictionary<string, Session> Pending { get; } = new(StringComparer.Ordinal);
        public RunHostSettlementLedger<RunCommandRequest, Completion> Ledger { get; } = new(id);
    }
    private Batch? _current;
    public string? ActiveBatch => _current?.Id;
    public bool BindAgent(Work work, string generation)
    {
        if (_current is not { } active || active.Id != work.Batch || !active.Pending.TryGetValue(work.Channel, out var session) ||
            !ReferenceEquals(work, session.Work) || work.Admission == null || work.Generation != null ||
            session.BoundGeneration != null || session.Stop.IsCancellationRequested || string.IsNullOrWhiteSpace(generation)) return false;
        session.BoundGeneration = generation;
        return true;
    }
    public bool StopScript(string batch, string channel, string command, Func<string, bool> supports)
    {
        if (_current is not { } active || active.Id != batch || !active.Pending.TryGetValue(channel, out var session) ||
            session.Work.Command != command || (session.Work.Generation ?? session.BoundGeneration) is not { } generation || !supports(generation)) return false;
        if (session.Stop.IsCancellationRequested) return session.ScriptOnly;
        session.ScriptOnly = true;
        session.Stop.Cancel();
        return true;
    }
    public bool Stop(string batch, string? channel)
    {
        if (_current is not { } active || active.Id != batch) return false;
        if (channel == null)
        {
            foreach (var session in active.Pending.Values) { session.ScriptOnly = false; session.Stop.Cancel(); }
        }
        else if (active.Pending.TryGetValue(channel, out var selected)) { selected.ScriptOnly = false; selected.Stop.Cancel(); }
        else return false;
        return true;
    }
    public void Start(string batch, string slot, long revision, bool automatic,
        Action<IReadOnlyList<Work>> beforeLaunch, Action<Work, Completion> returnToOwner,
        string? channel = null, string? day = null, string? rule = null)
    {
        if (_current != null) throw new InvalidOperationException("已有运行中的批次。");
        var plans = calendar.Claim(batch, slot, revision, automatic, clock.GetLocalNow(), channel, day, rule);
        var active = new Batch(batch);
        var ledger = active.Ledger;
        try
        {
            if (plans.Count == 0) throw new InvalidDataException("没有已认领的队列。");
            foreach (var work in plans)
            {
                var command = new RunCommandRequest(batch, work.Channel, work.Generation ?? Guid.NewGuid().ToString("N"),
                    work.Command, work.Channel.Length != 0, work.Steps.Count);
                if (work.Batch != batch || active.Pending.ContainsKey(work.Channel) || !ledger.TryRegister(command, command) ||
                    !ledger.TryReserveLaunch(command, work.Channel, command.SessionId, work.Command) ||
                    ledger.TakeWriteDirective(command, work.Channel, command.SessionId, work.Command) == null)
                    throw new InvalidDataException("批次未取得派发许可。");
                active.Pending.Add(work.Channel, new(work, command, new CancellationTokenSource()));
            }
            beforeLaunch(plans);
            foreach (var work in plans) calendar.Bind(work);
        }
        catch
        {
            foreach (var session in active.Pending.Values) session.Stop.Dispose();
            throw;
        }
        _current = active;
        foreach (var session in active.Pending.Values)
            _ = Task.Run(async () =>
            {
                Completion result;
                try { result = await executor.ExecuteAsync(session.Work, session.Stop.Token, () => session.ScriptOnly); }
                catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { result = new("stopped", null, null); }
                catch (Exception) { result = new("uncertain", null, "无法确认执行进程状态，请核对后再启动。"); }
                returnToOwner(session.Work, result);
            });
    }
    public bool Settle(Work work, Completion result, out bool final)
    {
        final = false;
        if (_current is not { } active || active.Id != work.Batch || !active.Pending.TryGetValue(work.Channel, out var session) ||
            !ReferenceEquals(session.Work, work) || !active.Ledger.TryAcceptHostResult(session.Command, result)) return false;
        active.Pending.Remove(work.Channel);
        session.Stop.Dispose();
        if (active.Pending.Count == 0)
        {
            if (!active.Ledger.TryFinalize()) throw new InvalidDataException("批次结算状态不一致。");
            final = true;
            _current = null;
        }
        return true;
    }
}
