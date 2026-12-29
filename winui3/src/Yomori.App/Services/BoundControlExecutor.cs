using System.Text.Json.Nodes;

namespace Yomori.Services;

// One owner per live segment. Only a published frame strictly newer than the agent's
// QPC fence is evidence. Never request a second PNG for a supervised gesture.
internal sealed class BoundControlExecutor(WindowGpuCapture slot, InputPolicy policy, Action check, bool localHeader)
{
    private const int ExternalLimit = 60;
    internal bool AtLimit => !localHeader && Confirmed >= ExternalLimit;
    private readonly InputModeResolver _mode = new(policy, localHeader);
    private readonly SkySampleGate _sampling = new();
    internal Task<SkySampleGate.Lease> ReadAsync(CancellationToken token) => _sampling.ReadAsync(token);
    internal string? SampleBlock => _session?.Current != true ? "session" : _uncertain ? "pending" :
        _held != 0 ? "held" : _crossing && !_transition.Ready ? "transition" : _reserved ? "reserved" :
        FreeRdpChannelInput.HasPending ? "other-input" : null;
    internal bool CanSample => SampleBlock == null;
    internal SkyZeroRead? InFlight { get; private set; }
    private long _zeroAt;
    internal bool NeedsRefresh => _zeroAt != 0;
    private UnifiedInputSession? _session;
    private long _sentAt, _since, _targetSince, _epoch, _ticks, _floor;
    private string? _binding;
    private int _width, _height, _held;
    private string? _marker;
    private bool _reserved => _marker != null;
    private bool _uncertain, _releasing;
    private bool _crossing;
    private readonly SkyDesktopTransition _transition = new();
    internal bool ReleaseOnChange { get; private set; }
    internal bool AwaitingDestination { get; private set; }
    private long _switchUntil;
    internal bool AwaitingReleasedFrame => SkySampleGate.Released(_reserved, _uncertain, _held, _floor) && _ticks <= _floor;
    internal bool ObserveOnly => slot.DesktopControl && _binding == "monitor-only" || localHeader && _binding == "window-only";
    private CodexFailure InputFailure(CodexIssue issue)
    {
        FailureLog.Write("sky.input-failure", correlation: _session?.LastRequest, code: (int)issue, localOnly: true, level: FailureLog.Level.Warning);
        return new CodexFailure(issue switch
        {
            CodexIssue.InputTarget => "本组未投递，原画面绑定或前台目标已失效。请重新选择目标。",
            CodexIssue.InputRetired => "输入授权已失效，已停止共享，不重放本组。",
            CodexIssue.InputRelease => "未确认松开全部按键，请人工核对原副会话。",
            CodexIssue.InputNotSent => "输入请求未写出，已停止共享。",
            _ => "操作投递或执行结果不明，已停止，不会自动重发。"
        }, issue);
    }
    private TaskCompletionSource _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Confirmed { get; private set; }
    private int _writes;
    internal int Writes => Volatile.Read(ref _writes);
    internal int Reports { get; private set; }
    internal int Dispatched { get; private set; }
    internal int ReleasedReports { get; private set; }
    internal SkyStageTimings? Timings { get; set; }
    private AgentWriteProgress TrackWrite(SkySampleGate.Lease turn)
    {
        long queued = SkyStageTimings.Start(), started = 0;
        return new(() =>
        {
            long flushed = SkyStageTimings.Start();
            Interlocked.Increment(ref _writes);
            turn.Dispose();
            if (started == 0) return;
            Timings?.Add("write-queue", System.Diagnostics.Stopwatch.GetElapsedTime(queued, started).Ticks / 10);
            Timings?.Add("flush", System.Diagnostics.Stopwatch.GetElapsedTime(started, flushed).Ticks / 10);
        }, () => started = SkyStageTimings.Start());
    }
    private void Record(InputReport report)
    {
        Reports++;
        if (report.FirstUs is long first) Timings?.Add("agent-first", first);
        Dispatched += report.Dispatched;
        if (report.Held == 0) ReleasedReports++;
    }
    internal bool Resumable => !_uncertain && !_reserved && _held == 0 && !AtLimit;
    internal string Strategy => policy.Strategy;
    internal void Reset() { _mode.Reset(); _sentAt = _since = _targetSince = _floor = _ticks = 0; _binding = null; }
    internal void EndRound()
    {
        if (_reserved || _uncertain || _held != 0) throw InputFailure(CodexIssue.InputUnconfirmed);
        // A normal task boundary does not replace the live capture or pointer mode.
        Confirmed = 0;
    }
    internal async Task OpenAsync(CancellationToken ct)
    {
        var t = slot.Window.Target;
        _session = new(t.Server, t.Generation, t.Epoch, slot.DesktopControl ? "sky-monitor" : slot.Window.Scope == SkyScope.SessionDesktop ? "sky-desktop" : "sky", slot.ControlSource, ct) { LocalConsole = localHeader };
        if (!await _session.OpenAsync()) throw new CodexFailure("请更新配套代理并重新连接，或等待当前控制者释放。", CodexIssue.Target);
        _writes = Reports = Dispatched = ReleasedReports = 0;
    }
    internal async Task CloseAsync()
    {
        if (_session == null) return;
        var session = _session; _session = null;
        if (!await session.EndAsync()) { _uncertain = true; throw InputFailure(CodexIssue.InputRelease); }
        // End has no release QPC. A frame after key-down cannot prove this final release.
        if (SkySampleGate.Released(_reserved, _uncertain, _held, _floor) && _ticks > _floor) Complete();
        _held = 0;
    }
    private void Complete()
    {
        if (_marker != null && !FreeRdpChannelInput.CompleteMarker(_marker, _session?.LastRequest)) throw InputFailure(CodexIssue.InputUnconfirmed);
        _marker = null;
    }
    internal void NoFrame()
    {
        // Never reset _floor/_ticks, complete the marker or wake an evidence waiter on idle.
        _mode.Reset();
        _sentAt = _since = _targetSince = 0;
        // A release in flight still needs its own acknowledged QPC. Neither this
        // empty poll nor a preceding down-frame can settle or cancel that proof.
        if (localHeader)
        {
            return; // idle is not a failed input. Wait for a genuine publication.
        }
        if (_crossing) { _transition.Gap(); return; }
        if (_releasing) return;
        // A fully released dispatch has its own three-second evidence timer. A single
        // empty poll must not end it. The reservation prevents sampling or reopening.
        if (SkySampleGate.Released(_reserved, _uncertain, _held, _floor)) return;
        if (_reserved || _uncertain || _held != 0 || FreeRdpChannelInput.HasPending)
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
    }
    internal void Sent(int width, int height)
    {
        if (_session?.Current != true) throw new CodexFailure("输入会话已失效或按住超时，已停止。", CodexIssue.Target);
        if (localHeader && (_binding != slot.ConfirmedBinding || slot.ForegroundChanged))
        {
            if (_held != 0) ReleaseOnChange = true;
            _mode.Reset();
            _since = _targetSince = 0;
            // Preserve the in-flight delivery/release QPC across a scene change.
        }
        else if (_crossing)
        {
            if (_held != 0 || !slot.DesktopControl || slot.ConfirmedBinding == "monitor-only") throw InputFailure(CodexIssue.InputTarget);
            if (slot.ForegroundChanged) { _mode.Reset(); _since = 0; }
            if (!_uncertain && !slot.Sampled && slot.VideoTicks > _floor) _transition.Publish(slot.ConfirmedBinding, slot.FrameSequence);
        }
        else if (slot.ForegroundChanged || _sentAt != 0 && Environment.TickCount64 - _sentAt >= 1500 && !_reserved && _held == 0)
        {
            if (_reserved || _held != 0) throw new CodexFailure("操作期间前台已变化，请核对原目标。", CodexIssue.Target);
            Reset();
        }
        if (_zeroAt != 0)
        {
            FailureLog.Write("sky.zero-refresh", code: slot.Sampled ? 2 : 1, elapsedMs: Environment.TickCount64 - _zeroAt,
                level: FailureLog.Level.Info, localOnly: true);
            _zeroAt = 0;
        }
        _mode.Sample(slot.FrameSequence, slot.CursorMode);
        _sentAt = Environment.TickCount64;
        if (!_mode.Stable || _epoch != _mode.Epoch || _since == 0) { _since = _sentAt; _epoch = _mode.Epoch; }
        if (_targetSince == 0 || _binding != slot.ConfirmedBinding) _targetSince = _sentAt;
        _binding = slot.ConfirmedBinding;
        _width = width; _height = height;
        if (SkySampleGate.PublishedEvidence(slot.ConfirmedBinding, localHeader && slot.DesktopControl && slot.StableObservation,
            slot.Sampled, slot.VideoTicks, _floor))
            _ticks = slot.VideoTicks;
        else if (!_crossing && !ReleaseOnChange) return;
        var pulse = _published;
        _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pulse.TrySetResult();
    }
    private async Task EvidenceAsync(CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!localHeader) limit.CancelAfter(TimeSpan.FromSeconds(3));
            while (_ticks <= _floor)
            {
                if (localHeader && ReleaseOnChange && _held != 0)
                {
                    await ReleaseAsync(ct); // wait instead for the final release QPC, not the earlier down
                    return;
                }
                await _published.Task.WaitAsync(limit.Token);
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            FailureLog.Write("sky.frame-evidence", code: (int)CodexIssue.InputEvidence, localOnly: true, level: FailureLog.Level.Warning);
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
        }
        if (_held == 0) Complete();
    }
    internal async Task ReleaseAsync(CancellationToken ct)
    {
        ReleaseOnChange = false;
        if (_held == 0) return;
        _releasing = true;
        try
        {
            using var turn = await _sampling.DispatchAsync(ct);
            ct.ThrowIfCancellationRequested();
            check();
            _uncertain = true;
            var result = await _session!.ExecuteAsync("[{\"type\":\"release\"}]", 1, _binding!, _width, _height,
                slot.ClientWidth, slot.ClientHeight, _mode.Mode == "relative", 0, progress: TrackWrite(turn));
            if (result.Report is not { Held: 0, Statuses: ["succeeded"], Dispatched: 0, Reason: 0, Attempted: false } released) throw InputFailure(CodexIssue.InputRelease);
            Record(released);
            _held = 0; _floor = released.Ticks; _uncertain = false;
        }
        finally { _releasing = false; }
        await EvidenceAsync(ct);
    }
    // The receipt for the original click has already been sent. Waiting here
    // cannot lose that receipt or cause the command pump to take it twice.
    internal async Task AwaitDestinationAsync(CancellationToken ct)
    {
        if (!AwaitingDestination || !_crossing || _reserved || _uncertain || _held != 0)
            throw InputFailure(CodexIssue.InputTarget);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(_switchUntil - Environment.TickCount64, 1L, 5000L)));
        try { while (!_transition.Ready) await _published.Task.WaitAsync(wait.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            FailureLog.Write("sky.shell-switch", code: 2, localOnly: true, level: FailureLog.Level.Warning);
            throw new CodexFailure("未核实切换后的应用，已停止，不会重复点击。", CodexIssue.Target);
        }
        check(); ct.ThrowIfCancellationRequested();
        _crossing = AwaitingDestination = false;
        FailureLog.Write("sky.shell-switch", code: 1, localOnly: true, level: FailureLog.Level.Info);
    }
    internal async Task<int> DispatchAsync(SkyCommandGroup group, Func<long,bool> authorized, CancellationToken ct, Func<bool>? voiceCurrent = null)
    {
        if (AwaitingDestination) throw InputFailure(CodexIssue.InputTarget);
        var items = group.Actions(slot.DesktopControl, slot.Pointer?.Shell == true, _mode.Mode == "relative");
        bool pointer = items.Any(SkyCommandGroup.NeedsPointer);
        var originalBinding = _binding;
        var originalMode = _epoch;
        long waited = SkyStageTimings.Start();
        bool refresh = false;
        using var turn = await _sampling.DispatchAsync(ct, () => refresh = CanSample && _sentAt != 0 &&
            (NeedsRefresh || Environment.TickCount64 - _sentAt is >= 950 and < 1500));
        Timings?.End(refresh ? "dispatch-refresh" : "dispatch", waited);
        if (originalBinding != _binding || pointer && originalMode != _epoch)
            throw new SkyRefusal(SkyDeny.Superseded, originalBinding != _binding ? 7 : ObserveOnly ? 8 : 9);
        ct.ThrowIfCancellationRequested();
        check();
        var oldest = items.Min(i => i.Received);
        if (items.Any(i => !authorized(i.Received))) throw new SkyRefusal(SkyDeny.Superseded, 10);
        if (oldest > Environment.TickCount64 || (!localHeader || group.TargetBinding == null) && Environment.TickCount64 - oldest >= 5000) throw new SkyRefusal(SkyDeny.Stale);
        if (_sentAt == 0 || Environment.TickCount64 - _sentAt >= 1500 || oldest < _targetSince ||
            _binding is null or "monitor-only" or "window-only" || FrameReplyValidation.DesktopWaiting(_binding) || group.TargetBinding != null && group.TargetBinding != _binding ||
            pointer && (!_mode.Stable || oldest < _since || group.Scene.HasValue && group.Scene != _epoch))
            throw new SkyRefusal(SkyDeny.Mode, ObserveOnly ? 8 : 11);
        group.TargetBinding ??= _binding;
        if (pointer) group.Scene ??= _epoch;
        var actions = new JsonArray();
        int[] costs = new int[items.Length];
        bool application = localHeader && (slot.Window.Scope == SkyScope.Window ||
            slot.DesktopControl && slot.Pointer?.Shell == false);
        foreach (var item in items)
        {
            var body = SkyPointer.ForInput(item, _mode.Mode, application, policy, localHeader);
            costs[actions.Count] = item.Kind == "release" ? 0 : item.Kind == "click" ? body["count"]!.GetValue<int>() : 1;
            actions.Add(body);
        }
        int cost = costs.Sum();
        // The agent checks this submission's cost, not a lifetime quota.
        int allowance = localHeader ? cost : ExternalLimit - Confirmed;
        if (cost > allowance) throw new SkyRefusal(SkyDeny.Budget);
        check(); ct.ThrowIfCancellationRequested();
        bool newMarker = !_reserved;
        _marker ??= FreeRdpChannelInput.Reserve(slot.Window.Target.WindowsSession);
        var binding = _binding;
        bool canSwitch = !localHeader && slot.DesktopControl && items is [{ Kind: "click" or "key" }] && newMarker && _held == 0;
        _crossing = canSwitch;
        if (canSwitch)
        {
            _transition.Begin(binding);
            _switchUntil = Environment.TickCount64 + 5000;
        }
        _uncertain = true;
        var dispatched = SkyStageTimings.Start();
        var progress = TrackWrite(turn);
        var session = _session!;
        var pendingRead = InFlight = slot.DesktopControl && newMarker && _held == 0 ? new SkyZeroRead(checked(session.Serial + 1)) : null;
        try
        {
            var result = await session.ExecuteAsync(actions.ToJsonString(), items.Length, binding, _width, _height,
                slot.ClientWidth, slot.ClientHeight, pointer && _mode.Mode == "relative", allowance, progress: progress, voiceCurrent: voiceCurrent);
            Timings?.End("input-report", dispatched);
            if (result.Report is not { } report)
            {
                _crossing = false;
                int refusal = session.ZeroReason;
                bool notWritten = !progress.Started;
                if (!newMarker && _held != 0 && notWritten && result.Error == "VOICE_RETIRED" && session.Current)
                {
                    // The serial was rolled back before writing. The refusal path must still
                    // release the prior hold and confirm its own frame before clearing the marker.
                    _uncertain = false;
                    throw new SkyRefusal(SkyDeny.Superseded);
                }
                // A held key precludes a zero-owner receipt. Only a matched, flushed
                // preflight refusal can settle this move. Keep the marker until the
                // normal interrupted-group release gets its own report and new frame.
                if (!newMarker && _held != 0 && session.Current && progress.Flushed &&
                    (localHeader || items.Length == 1 && actions[0]?["type"]?.GetValue<string>() == "move_relative") &&
                    result.Error is "INPUT_DURATION" or "INPUT_RELATIVE" or "INPUT_MODE" or "INPUT_POLICY" or "INPUT_TARGET" or "INPUT_CURSOR" or "INPUT_POSITION" or "INPUT_KEYS" or "INPUT_DUPLICATE_DOWN")
                {
                    ct.ThrowIfCancellationRequested(); check();
                    _uncertain = false;
                    group.Interrupt(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), !localHeader);
                    return 0;
                }
                if (newMarker && _held == 0 && (notWritten || refusal > 0 && session.Current))
                {
                    _uncertain = false;
                    Complete();
                    if (pendingRead != null && !notWritten && refusal is >= 3 and <= 7 && session.Current && pendingRead.Serial == session.Serial)
                    {
                        _zeroAt = Environment.TickCount64;
                        pendingRead.Settle(true);
                    }
                    ct.ThrowIfCancellationRequested();
                    check();
                    if (notWritten && result.Error == "VOICE_RETIRED") throw new SkyRefusal(SkyDeny.Voice);
                    if (notWritten) throw InputFailure(CodexIssue.InputNotSent);
                    if (refusal is 2 or 8)
                    {
                        if (localHeader) throw new SkyRefusal(SkyDeny.Superseded, 7);
                        throw InputFailure(CodexIssue.InputTarget);
                    }
                    if (refusal is 1 or 9) NoFrame();
                    throw new SkyRefusal(refusal switch { 1 or 9 => SkyDeny.Stale, 3 => SkyDeny.Mode, 4 => SkyDeny.Cursor,
                        5 => SkyDeny.Position, 6 => SkyDeny.Hold, _ => SkyDeny.Policy });
                }
                ct.ThrowIfCancellationRequested();
                throw InputFailure(result.Error == "INPUT_RETIRED" ? CodexIssue.InputRetired : CodexIssue.InputUnconfirmed);
            }
            InFlight = null;
            pendingRead?.Settle(false);
            ct.ThrowIfCancellationRequested(); check();
            Record(report);
            int completed = report.MatchedPrefix(costs);
            bool switchConfirmed = canSwitch && report.Handoff && completed == 1 && report.Held == 0;
            bool mismatch = report.Handoff && !switchConfirmed || !localHeader && !slot.DesktopControl && !switchConfirmed && binding != _binding;
            _crossing = switchConfirmed;
            if (completed != items.Length || mismatch)
            {
                int detail = mismatch ? 8 : completed < 0 ? 7 : report.Reason;
                FailureLog.Write("sky.input-batch", correlation: session.LastRequest, code: items.Length,
                    observations: cost, localOnly: true, level: FailureLog.Level.Warning);
                FailureLog.Write("sky.input-outcome", correlation: session.LastRequest, code: detail + (report.Attempted ? 10 : 0),
                    observations: completed < 0 || completed == items.Length ? 0 : completed + 1, localOnly: true, level: FailureLog.Level.Warning);
                FailureLog.Write("sky.input-completed", correlation: session.LastRequest, code: report.Dispatched,
                    observations: report.Held, localOnly: true, level: FailureLog.Level.Warning);
                if (completed < 0 || mismatch) throw InputFailure(CodexIssue.InputUnconfirmed);
                if (report.Attempted && !(localHeader && report.Reason == 7 && report.Held == 0))
                {
                    // Preserve the known prefix for K, but never retire the marker or
                    // re-enter the queue on an ambiguous partial row.
                    group.Interrupt(completed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    throw InputFailure(CodexIssue.InputUnconfirmed);
                }
            }
            bool noInput = completed == 0 && newMarker && _held == 0 && report.FirstUs == null;
            _held = report.Held; _floor = report.Ticks; _uncertain = false;
            if (switchConfirmed && _ticks > _floor && !slot.Sampled && slot.VideoTicks == _ticks)
                _transition.Publish(_binding, slot.FrameSequence);
            if (localHeader && _held != 0 && binding != _binding) ReleaseOnChange = true;
            if (noInput) Complete();
            else
            {
                var evidence = SkyStageTimings.Start();
                try { await EvidenceAsync(ct); }
                finally { Timings?.End(switchConfirmed ? "transition" : _held != 0 ? "held" : "evidence", evidence); }
            }
            AwaitingDestination = switchConfirmed;
            Confirmed += report.Dispatched;
            if (completed < items.Length) group.Interrupt(completed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), !localHeader);
            return completed;
        }
        finally { InFlight = null; pendingRead?.Settle(false); }
    }
}
