using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

// Same admission for UI, MCP and calendar. Only the adapter resolves existing agent identities.
internal interface IChannelControlAccess
{
    IChannelControlLease BeforeChannelWork(IEnumerable<RdpChannel> channels);
}

internal static class ChannelAdmission
{
    internal static ExecutionPlan Filter(ExecutionPlan plan, IChannelControlLease writer)
    {
        if (!writer.Blocked) return plan;
        var allowed = new List<ChannelPlan>();
        var skipped = plan.Skipped.ToList();
        foreach (var entry in plan.ToLaunch)
            if (writer.Allows(entry.Channel.Id)) allowed.Add(entry);
            else skipped.Add(new SkippedChannelPlan(entry.Channel, CodexObservationGuard.BusyReason, entry.Tasks));
        return plan with { ToLaunch = allowed.ToArray(), Skipped = skipped.ToArray() };
    }
}

// Commands run on the configuration owner thread. Adapters own UI, processes and network I/O.
internal interface IRunSessionEffects : IChannelControlAccess
{
    bool TransferBusy { get; }
    bool AutoExit { get; }
    Task OnOwner(Action action);
    Task<bool> CheckAgents(IEnumerable<RdpChannel> channels, Func<bool> current, Func<string, bool>? included = null);
    void Reject(TaskCompatibilityIssue issue);
    void RejectControl();
    RdpChannelSession Create(RdpChannel? channel, int count);
    void Reset();
    void ReportPlan(ExecutionPlan plan, bool empty);
    void SessionsChanged(RdpChannelSession? previous, RdpChannelSession? current, bool reset);
    void RunningChanged();
    void Refresh();
    void Preparing(RdpChannelSession session);
    void StartLocal(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks, RunBatch batch);
    Task StartRemote(IReadOnlyList<ChannelPlan> plans, bool validated);
    void StopLocal();
    void StopRejected(RdpChannelSession session);
    void CancelReturn();
    void CancelCalendar(string operation, string batchId);
    void ReleaseCalendar(RdpChannelSession session);
    void EndStall(RdpChannelSession session);
    void SelectNext(RdpChannelSession session);
    void Failed(RdpChannelSession session, string status, bool stopped);
    void FinalizeBatch(RunBatch batch);
    void Finished(RunBatch batch, bool mayExit);
}

internal sealed class RunSessionOwner(IRunSessionEffects effects)
{
    private readonly List<RdpChannelSession> _sessions = new();
    private readonly RunStartGate _registration = new();
    private readonly RunCoordinatorObserver _observer = new();
    private volatile RunBatch _batch = new();
    private int _preparing;
    private HashSet<string>? _preflight;
    internal RunEvidence Evidence { get; } = new();
    internal string? AcceptedBatchId { get; private set; }
    private RunBatch? _admitted;
    private long _stopGeneration;
    internal long StopGeneration => Interlocked.Read(ref _stopGeneration);
    internal RunBatch Batch => _batch;
    internal IReadOnlyList<RdpChannelSession> Sessions => _sessions;
    internal bool IsRunning { get; private set; }
    internal bool Registering => _registration.Busy;
    internal int PendingStarts => Volatile.Read(ref _preparing);
    internal bool StartPending => Registering || PendingStarts > 0;
    internal void BeginPreparation() => Interlocked.Increment(ref _preparing);
    internal void EndPreparation() => Interlocked.Decrement(ref _preparing);
    internal RdpChannelSession? Active(string id) => _sessions.FirstOrDefault(session =>
        !session.CompletionReported && string.Equals(session.ChannelId, id, StringComparison.OrdinalIgnoreCase));

    private void SetRunning(bool value)
    {
        if (IsRunning == value) return;
        IsRunning = value;
        Step(value ? "run.set-running" : "run.clear-running", effects.RunningChanged);
    }

    private void Step(string operation, Action action)
    {
        var id = _batch.Id;
        try { action(); }
        catch (Exception error) { FailureLog.Write(operation, error, id); }
    }

    internal IChannelControlLease BeforeChannelWork(IEnumerable<RdpChannel> channels) =>
        effects.BeforeChannelWork(channels);

    internal async Task StartCheckedAsync(ExecutionPlan plan)
    {
        if (IsRunning || StartPending || effects.TransferBusy) return;
        if (TaskCompatibilityGuard.FirstEnabledIssue(plan.ToLaunch.SelectMany(entry => entry.Tasks)) is { } issue)
        {
            effects.Reject(issue);
            return;
        }
        using var sharing = BeforeChannelWork(plan.ToLaunch.Select(entry => entry.Channel));
        plan = ChannelAdmission.Filter(plan, sharing);
        if (sharing.Blocked && plan.ToLaunch.Count == 0 && plan.LocalTasks.Count == 0)
        {
            effects.RejectControl();
            return;
        }
        var original = _batch;
        var generation = StopGeneration;
        var pending = plan.ToLaunch.Select(p => p.Channel.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (plan.LocalTasks.Count != 0) pending.Add("");
        _preflight = pending;
        var admitted = new RunBatch { StartedAt = DateTimeOffset.Now };
        AcceptedBatchId = admitted.Id;
        if (plan.LocalTasks.Count > 0) Evidence.Reserve(admitted.Id, "local", plan.LocalTasks);
        foreach (var entry in plan.ToLaunch) Evidence.Reserve(admitted.Id, entry.Channel.Id, entry.Tasks);
        bool Current() => generation == StopGeneration && ReferenceEquals(original, _batch) && !IsRunning && !effects.TransferBusy &&
            !sharing.Token.IsCancellationRequested && plan.ToLaunch.All(p => sharing.Allows(p.Channel.Id));
        BeginPreparation();
        try
        {
            if (!await effects.CheckAgents(plan.ToLaunch.Select(entry => entry.Channel), Current, pending.Contains)) return;
            await effects.OnOwner(() =>
            {
                if (!Current() || !ReferenceEquals(_preflight, pending)) return;
                _preflight = null;
                if (pending.Count == 0 && (plan.ToLaunch.Count != 0 || plan.LocalTasks.Count != 0)) return;
                _admitted = admitted;
                try {
                Start(plan with
                {
                    LocalTasks = pending.Contains("") ? plan.LocalTasks : [],
                    ToLaunch = plan.ToLaunch.Where(p => pending.Contains(p.Channel.Id)).ToArray()
                });
                } finally { _admitted = null; }
            });
        }
        finally
        {
            if (ReferenceEquals(_preflight, pending)) _preflight = null;
            Evidence.RejectUnbound(admitted.Id, generation != StopGeneration || ReferenceEquals(admitted, _batch));
            EndPreparation();
        }
    }

    private void BeginBatch()
    {
        effects.Reset();
        if (_admitted is { } reserved)
        {
            _admitted = null;
            _observer.Release(_batch.Id);
            _batch = reserved;
            return;
        }
        _observer.Release(_batch.Id);
        _batch = new RunBatch { StartedAt = DateTimeOffset.Now };
    }

    private void RegisterPlan(ExecutionPlan plan, string source)
    {
        // Construct before replacing the displayed sessions: a failing gateway factory must not
        // leave a partially registered plan. No observable collection changes during registration.
        var next = new List<RdpChannelSession>();
        if (plan.LocalTasks.Count > 0) next.Add(effects.Create(null, plan.LocalTasks.Count));
        foreach (var entry in plan.ToLaunch) next.Add(effects.Create(entry.Channel, entry.Tasks.Count));
        BeginBatch();
        _sessions.Clear();
        _sessions.AddRange(next);
        AcceptedBatchId = _batch.Id;
        for (int i = 0; i < next.Count; i++)
        {
            if (!next[i].IsRemote) Evidence.Bind(_batch.Id, next[i], plan.LocalTasks);
            else Evidence.Bind(_batch.Id, next[i], plan.ToLaunch[i - (plan.LocalTasks.Count > 0 ? 1 : 0)].Tasks);
        }
        if (source == "legacy") RunLifecycle.RegisterLegacy(_batch, _observer, _sessions);
        else foreach (var session in _sessions) _observer.Register(_batch, session, source);
        var first = _sessions.FirstOrDefault(s => s.IsRemote) ?? _sessions.FirstOrDefault();
        Step("run.publish-sessions", () => effects.SessionsChanged(null, first, true));
    }

    internal void Start(ExecutionPlan plan, Action? dispatchRemote = null)
    {
        using var registration = _registration.TryEnter();
        if (registration is null || IsRunning) return;
        RegisterPlan(plan, "legacy");
        var batch = _batch;
        if (batch.PendingCount != 0) SetRunning(true);
        Step("run.report-plan", () => effects.ReportPlan(plan, batch.PendingCount == 0));
        if (batch.PendingCount == 0) return;
        RunLifecycle.Dispatch(batch, () => ReferenceEquals(batch, _batch), Active(""), plan,
            StartLocal, dispatchRemote ?? (() => _ = effects.StartRemote(plan.ToLaunch, false)));
        Step("run.publish-start", effects.Refresh);
    }

    private RdpChannelSession? RegisterAdditional(RdpChannel? channel, int count, string source)
    {
        var id = channel?.Id ?? "";
        if (Active(id) is not null || _batch.AbortRequested || !IsRunning) return null;
        var run = effects.Create(channel, count);
        if (!_observer.Register(_batch, run, source))
        {
            FailureLog.Write("run.scope-registration-rejected", correlation: _batch.Id);
            return null;
        }
        var previous = Replace(run);
        Step("run.publish-scope", () => effects.SessionsChanged(previous, run, false));
        return run;
    }

    private RdpChannelSession? Replace(RdpChannelSession run)
    {
        var index = _sessions.FindIndex(s => string.Equals(s.ChannelId, run.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) { _sessions.Add(run); return null; }
        var previous = _sessions[index];
        _sessions[index] = run;
        return previous;
    }

    internal void StartSettingsChannel(RdpChannel channel, int count, Action<RdpChannelSession> launch)
    {
        using var registration = _registration.TryEnter();
        if (registration is null || IsRunning || PendingStarts > 0) return;
        using var sharing = BeforeChannelWork([channel]);
        if (!sharing.Allows(channel.Id)) { effects.RejectControl(); return; }
        var session = effects.Create(channel, count);
        BeginBatch();
        if (!_observer.Register(_batch, session, "connect-and-run")) return;
        Replace(session);
        SetRunning(true);
        Step("run.publish-settings-channel", () => effects.SessionsChanged(null, session, true));
        launch(session);
    }

    internal void AppendScheduled(ExecutionPlan plan, Func<ChannelPlan, RdpChannelSession, bool> bind,
        Action<IReadOnlyList<ChannelPlan>> launch)
    {
        using var registration = _registration.TryEnter();
        if (registration is null || !IsRunning || _batch.AbortRequested) return;
        var batch = _batch;
        var local = plan.LocalTasks.Count == 0 ? null : RegisterAdditional(null, plan.LocalTasks.Count, "daily");
        var registered = new List<(ChannelPlan Plan, RdpChannelSession Session)>();
        foreach (var entry in plan.ToLaunch)
            if (RegisterAdditional(entry.Channel, entry.Tasks.Count, "daily") is { } run) registered.Add((entry, run));
        if (local != null) Evidence.Bind(batch.Id, local, plan.LocalTasks);
        foreach (var pair in registered) Evidence.Bind(batch.Id, pair.Session, pair.Plan.Tasks);
        var remote = registered.Where(pair => bind(pair.Plan, pair.Session)).Select(pair => pair.Plan).ToList();
        if (local is not null && batch.IsPending(local)) StartLocal(local, plan.LocalTasks);
        if (remote.Count > 0 && ReferenceEquals(batch, _batch)) launch(remote);
        Step("run.publish-start", effects.Refresh);
    }

    internal async Task StartScopeAsync(RunBatch original, string id, ExecutionPlan plan, bool appendOnly)
    {
        // Registration is synchronous; no other scope may claim the same endpoint during publication.
        var remote = plan.ToLaunch.FirstOrDefault();
        if (remote is not null && !CanAdmitRemote(remote.Channel)) return;
        using var sharing = remote is null ? null : BeforeChannelWork([remote.Channel]);
        if (sharing?.Blocked == true) { effects.RejectControl(); return; }
        RdpChannelSession? run;
        RunBatch batch;
        using (var registration = _registration.TryEnter())
        {
            if (registration is null || PendingStarts > 0 || effects.TransferBusy || !ReferenceEquals(original, _batch) ||
                Active(id) is not null || (IsRunning && _batch.AbortRequested) || (appendOnly && !IsRunning)) return;
            if (IsRunning) run = RegisterAdditional(remote?.Channel, remote?.Tasks.Count ?? plan.LocalTasks.Count,
                appendOnly ? "mcp" : "scope");
            else
            {
                RegisterPlan(plan, "scope");
                run = Active(id);
            }
            if (run is null) return;
            batch = _batch;
            AcceptedBatchId = batch.Id;
            if (Evidence.Find(run.IsRemote ? run.ChannelId : "local", batch.Id)?.Instance != run.InstanceId)
            {
                if (remote != null) Evidence.Bind(batch.Id, run, remote.Tasks);
                else Evidence.Bind(batch.Id, run, plan.LocalTasks);
            }
            SetRunning(true);
            Step("run.publish-start", effects.Refresh);
        }
        if (remote is null) { StartLocal(run, plan.LocalTasks); return; }
        try
        {
            effects.Preparing(run);
            bool Current() => CanWrite(batch, run) && !sharing!.Token.IsCancellationRequested && sharing.Allows(remote.Channel.Id);
            var ready = await effects.CheckAgents([remote.Channel], Current);
            Task launch = Task.CompletedTask;
            await effects.OnOwner(() =>
            {
                if (!ReferenceEquals(batch, _batch) || !batch.IsPending(run)) return;
                if (!ready || !Current()) Fail(run, run.StopBeforeCommand ? StartupFailure.Cancelled : "通道代理未就绪或控制权已变化", batch.Id, null);
                else launch = effects.StartRemote(plan.ToLaunch, validated: !appendOnly);
            });
            await launch;
        }
        catch (Exception error)
        {
            FailureLog.Write(appendOnly ? "run.mcp-scope-start" : "run.scope-start", error, batch.Id);
            await effects.OnOwner(() => Fail(run, "通道启动失败", batch.Id, null));
        }
    }

    internal bool CanWrite(RunBatch batch, RdpChannelSession session) =>
        ReferenceEquals(batch, _batch) && batch.IsPending(session) && !batch.AbortRequested &&
        !session.StopBeforeCommand && !session.CompletionReported;

    internal bool AuthorizeRemote(RunBatch batch, RdpChannelSession session, string commandId) =>
        session.IsRemote && CanWrite(batch, session) &&
        batch.TakeWriteDirective(session, commandId) is { Kind: RunDirectiveKind.WriteCommand };

    private void StartLocal(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks)
    {
        var batch = _batch;
        if (!batch.TryReserveLaunch(session, commandId: null))
        {
            if (batch.IsPending(session) && !batch.IsLaunchReserved(session))
                Fail(session, session.StopBeforeCommand ? StartupFailure.Cancelled : "本地执行启动失败", batch.Id, null);
            return;
        }
        if (batch.TakeWriteDirective(session, commandId: null) is not { Kind: RunDirectiveKind.WriteCommand })
        {
            Fail(session, session.StopBeforeCommand ? StartupFailure.Cancelled : "本地执行启动失败", batch.Id, null);
            return;
        }
        try { effects.StartLocal(session, tasks, batch); }
        catch (Exception error)
        {
            FailureLog.Write("run.start-local", error, batch.Id);
            Fail(session, "本地执行启动失败", batch.Id, null);
        }
    }

    internal bool Stop(string? id, bool scriptOnly)
    {
        var batch = _batch;
        // The local runner has no script-only termination guarantee. Never turn
        // a scoped request into normal full cleanup, including a mixed batch.
        if (scriptOnly && (id == null || id.Length == 0) && (Active("") != null || _preflight?.Contains("") == true)) return false;
        bool accepted = id is null;
        if (id is null)
        {
            Interlocked.Increment(ref _stopGeneration);
            _preflight = null;
            RunLifecycle.StopAll(batch, _observer, _sessions, scriptOnly, () => ReferenceEquals(batch, _batch),
                () => effects.CancelCalendar("dispatch.calendar-convergence-stop", batch.Id), effects.CancelReturn,
                (scope, only) => RequestStop(scope, only));
        }
        else if (Active(id) is { } run && batch.IsPending(run))
            accepted = RunLifecycle.StopScope(batch, _observer, run, scriptOnly, () => ReferenceEquals(batch, _batch), RequestStop);
        else return _preflight?.Remove(id) == true;
        effects.Refresh();
        return accepted;
    }

    internal bool CanAdmitRemote(RdpChannel channel)
    {
        var active = _sessions.Where(session => session.IsRemote && !session.CompletionReported).ToArray();
        return active.Length < RdpNativeLimits.MaxSessions && !active.Any(session =>
            session.Channel!.AgentPort == channel.AgentPort &&
            string.Equals(RdpTargets.Normalize(session.Channel.Host), RdpTargets.Normalize(channel.Host),
                StringComparison.OrdinalIgnoreCase));
    }

    internal bool ApplyDeferredStop(RunBatch batch, RdpChannelSession run)
    {
        if (!ReferenceEquals(batch, _batch) || !batch.IsPending(run) || !run.HasCommand || !run.StopBeforeCommand)
            return false;
        run.StopBeforeCommand = false;
        RequestStop(run, run.DeferredStopScriptOnly);
        return true;
    }

    private bool RequestStop(RdpChannelSession run, bool scriptOnly)
    {
        var batch = _batch;
        if (!_batch.RequestScopeStop(run, scriptOnly, () => Observe(run, DispatchFactKind.StopRequested),
            effects.StopLocal, () => effects.StopRejected(run))) return false;
        Evidence.Stopping(run);
        if (run.AwaitingCalendarFailureRecord && !run.HasCommand && !batch.IsLaunchReserved(run) &&
            ReferenceEquals(batch, _batch) && batch.IsPending(run))
            Fail(run, StartupFailure.Cancelled, batch.Id, null);
        return true;
    }

    internal void Observe(RdpChannelSession session, DispatchFactKind kind, long sequence = 0,
        DispatchExecutionResult result = DispatchExecutionResult.Unknown, bool maybeWritten = false,
        string? failureStage = null, string? commandId = null)
    {
        if (session.IsRemote) RunLifecycle.Observe(_batch, _observer, session, kind, sequence, result,
            maybeWritten, failureStage, commandId);
    }

    internal void Fail(RdpChannelSession session, StartupFailure failure, string correlation, string? commandId)
    {
        if (!_batch.IsPending(session)) return;
        var (status, stopped) = failure;
        if (session.IsRemote) Step("dispatch.readonly-preparation", () =>
        {
            var observed = _batch.ObservedAttempt(session);
            if (observed is null || observed.Settled || observed.Delivery is DispatchDeliveryEvidence.MayHaveBeenWritten
                or DispatchDeliveryEvidence.Unknown or DispatchDeliveryEvidence.Accepted or DispatchDeliveryEvidence.Rejected) return;
            Observe(session, DispatchFactKind.PreparationFailed,
                result: stopped ? DispatchExecutionResult.Stopped : DispatchExecutionResult.Failed,
                failureStage: status, commandId: commandId ?? string.Empty);
        });
        Complete(session, new RunPartResult(session.DisplayName, session.IsRemote, !stopped, status, [status], stopped),
            correlation, () => effects.Failed(session, status, stopped));
    }

    internal void Complete(RdpChannelSession session, RunPartResult result, string correlation, Action? publish = null)
    {
        var batch = _batch;
        if (!RunLifecycle.CompletePart(batch, _observer, session, result, correlation,
            () => ReferenceEquals(batch, _batch), () => effects.ReleaseCalendar(session),
            () => effects.EndStall(session), () => { Evidence.Complete(session, result); publish?.Invoke(); }, effects.Refresh,
            session.IsRemote ? () => effects.SelectNext(session) : null,
            () => effects.CancelCalendar("dispatch.calendar-convergence-complete", batch.Id))) return;
        var mayExit = effects.AutoExit && !batch.StoppedOrError;
        Step("run.finish-batch", () => effects.FinalizeBatch(batch));
        SetRunning(false);
        if (ReferenceEquals(batch, _batch)) Step("run.publish-finished", () => effects.Finished(batch, mayExit));
    }
}
