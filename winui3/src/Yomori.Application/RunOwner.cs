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
    Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly, RunPause pause);
}
public enum PauseState { Unavailable, Running, Paused, Unconfirmed, Stopping }
public readonly record struct PauseReceipt(long Revision, bool Paused);

// One instance per claimed queue. The worker owns the local pause windows. Once
// dispatched, only an observation from the bound agent can open the next window.
public sealed class RunPause(TimeProvider clock)
{
    private readonly object _gate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _origin = clock.GetTimestamp();
    private long? _pausedAt;
    private TimeSpan _excluded;
    private bool _local, _closed;
    private Func<PauseReceipt?>? _read;
    private Func<PauseReceipt, CancellationToken, bool>? _write;
    private PauseReceipt _expected;

    public TimeSpan Elapsed
    {
        get { lock (_gate) return clock.GetElapsedTime(_origin, _pausedAt ?? clock.GetTimestamp()) - _excluded; }
    }
    public void BeginLocal()
    {
        lock (_gate) _local = true;
    }
    public Task DelayAsync(TimeSpan delay, CancellationToken stop) => WaitUntilAsync(Elapsed + delay, false, stop);
    public Task LeaveLocalAsync(CancellationToken stop) => WaitUntilAsync(TimeSpan.Zero, true, stop);
    public async Task WaitLocalAsync(TimeSpan delay, CancellationToken stop)
    {
        BeginLocal();
        await WaitUntilAsync(Elapsed + delay, true, stop);
    }
    private async Task WaitUntilAsync(TimeSpan due, bool leave, CancellationToken stop)
    {
        while (true)
        {
            Task changed;
            TimeSpan remaining;
            lock (_gate)
            {
                stop.ThrowIfCancellationRequested();
                remaining = _pausedAt.HasValue ? Timeout.InfiniteTimeSpan : due - Elapsed;
                if (!_pausedAt.HasValue && remaining <= TimeSpan.Zero)
                {
                    // Closing the window and accepting a pause must be mutually exclusive.
                    if (leave) _local = false;
                    return;
                }
                changed = _changed.Task;
            }
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var delay = Task.Delay(remaining, clock, timer.Token);
            await Task.WhenAny(changed, delay);
            timer.Cancel();
        }
    }
    public void BindRemote(Func<PauseReceipt?> read, Func<PauseReceipt, CancellationToken, bool> write)
    {
        lock (_gate) { _read = read; _write = write; }
    }
    internal void Close() { lock (_gate) _closed = true; }
    internal PauseState Inspect(CancellationToken stop)
    {
        lock (_gate)
        {
            if (stop.IsCancellationRequested) return PauseState.Stopping;
            if (_closed) return PauseState.Unavailable;
            if (_local) return _pausedAt.HasValue ? PauseState.Paused : PauseState.Running;
            if (_read == null || _read() != _expected)
                return _expected.Revision == 0 ? PauseState.Unavailable : PauseState.Unconfirmed;
            return _expected.Paused ? PauseState.Paused : PauseState.Running;
        }
    }
    internal Task<bool>? TrySet(bool paused, CancellationToken stop)
    {
        lock (_gate)
        {
            if (Inspect(stop) != (paused ? PauseState.Running : PauseState.Paused)) return null;
            if (_local)
            {
                var now = clock.GetTimestamp();
                if (_pausedAt is long start) _excluded += clock.GetElapsedTime(start, now);
                _pausedAt = paused ? now : null;
                _changed.TrySetResult();
                _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.FromResult(true);
            }
            // Reserve the revision before leaving the owner. A timeout or lost reply
            // leaves it reserved. Only a matching late status can unblock control.
            var request = _expected = new(checked(_expected.Revision + 1), paused);
            return ConfirmAsync(request, stop);
        }
    }
    private async Task<bool> ConfirmAsync(PauseReceipt request, CancellationToken stop)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var token = budget.Token;
        try
        {
            if (!await Task.Run(() => _write!(request, token), token).WaitAsync(token)) return false;
            while (true)
            {
                lock (_gate)
                {
                    if (_closed || token.IsCancellationRequested || _expected != request) return false;
                    if (_read!() == request) return true;
                }
                await Task.Delay(40, token);
            }
        }
        catch (Exception) { return false; }
    }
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
    private sealed record Session(Work Work, RunCommandRequest Command, CancellationTokenSource Stop, RunPause Pause)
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
    private Session? FindSession(string batch, string channel, string? claim, string? command, string? generation) =>
        _current is { } active && active.Id == batch && active.Pending.TryGetValue(channel, out var session) &&
        session.Work.Claim == claim && session.Work.Command == command &&
        (session.Work.Generation ?? session.BoundGeneration) == generation ? session : null;
    public PauseState PauseStatus(string batch, string channel, string? claim, string? command, string? generation) =>
        FindSession(batch, channel, claim, command, generation) is { } s ? s.Pause.Inspect(s.Stop.Token) : PauseState.Unavailable;
    public Task<bool>? SetPaused(string batch, string channel, string? claim, string? command, string? generation, bool paused) =>
        FindSession(batch, channel, claim, command, generation) is { } s ? s.Pause.TrySet(paused, s.Stop.Token) : null;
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
        string? channel = null, string? day = null, string? rule = null,
        Action<IReadOnlyList<Work>>? beforeDispatch = null)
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
                active.Pending.Add(work.Channel, new(work, command, new CancellationTokenSource(), new RunPause(clock)));
            }
            beforeLaunch(plans);
            foreach (var work in plans) calendar.Bind(work);
            // A revocable caller needs a final decision after durable I/O, before any worker can run.
            beforeDispatch?.Invoke(plans);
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
                try { result = await executor.ExecuteAsync(session.Work, session.Stop.Token, () => session.ScriptOnly, session.Pause); }
                catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { result = new("stopped", null, null); }
                catch (Exception) { result = new("uncertain", null, "无法确认执行进程状态，请核对后再启动。"); }
                finally { session.Pause.Close(); }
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
