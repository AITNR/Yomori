using System.Text.Json.Nodes;
using Yomori.Contracts;

namespace Yomori.Services;

internal enum WorkspaceLiveMode { Observe, Absolute, Relative }

internal static class WorkspaceLiveApproval
{
    internal static bool MatchesScope(bool desktop, SkyInspection view) => !string.IsNullOrWhiteSpace(view.Program) &&
        view.Width > 0 && view.Height > 0 && (desktop ? view.Program == "Yomori.SessionDesktop" :
            !string.Equals(view.Program.Trim(), "Yomori.SessionDesktop", StringComparison.OrdinalIgnoreCase));

    internal static bool Allowed(WorkspaceLiveMode mode, SkyInstruction? instruction) => mode switch
    {
        WorkspaceLiveMode.Observe => true,
        WorkspaceLiveMode.Absolute => instruction == null || instruction.Strategy is "auto" or "absolute",
        WorkspaceLiveMode.Relative => instruction == null || instruction.Strategy is "auto" or "relative",
        _ => false
    };

    internal static string Confirmation(WorkspaceLiveMode mode) => mode switch
    {
        WorkspaceLiveMode.Observe => "confirm-live-video",
        WorkspaceLiveMode.Absolute => "confirm-live-absolute",
        WorkspaceLiveMode.Relative => "confirm-live-relative",
        _ => throw new InvalidOperationException("请重新选择本轮控制模式。")
    };
}

internal readonly record struct WorkspaceVideoFrame(long Version, long Sequence, long CapturedAtMs);

// One original review, one video producer and one ordered command consumer. The
// Host owns input releases, even if cancellation closes our RPC while writing.
internal sealed class WorkspaceLiveControl : ISkyLiveControl
{
    private readonly InputPolicy _policy;
    private readonly bool _external;
    private readonly Action _check;
    private readonly Func<WorkspaceVideoFrame> _returned;
    private readonly Func<Guid, ControlLiveRequest, CancellationToken, Task<ControlLiveResult>> _submit;
    private readonly SkySampleGate _samples = new();
    private readonly HashSet<string> _consumed = new(StringComparer.Ordinal);
    private WorkspaceVideoFrame _frame;
    private SkyCommandGroup? _continuation;
    private SkyCommandGroup? _lastDelivered;
    private long _groupSince;
    private int _width, _height;
    private long _since, _published, _afterRelease, _releaseTicks, _lastEvidence;
    private bool _open, _closed, _pending;
    private TaskCompletionSource? _publication;

    internal WorkspaceLiveControl(WorkspaceLiveMode mode, bool external, Action check,
        Func<WorkspaceVideoFrame> returned, Func<Guid, ControlLiveRequest, CancellationToken, Task<ControlLiveResult>> submit,
        InputPolicy? localPolicy = null)
    {
        _policy = new(mode switch
        {
            WorkspaceLiveMode.Absolute => "absolute",
            WorkspaceLiveMode.Relative => "relative",
            _ => throw new SkyRefusal(SkyDeny.Policy)
        });
        if (localPolicy != null)
        {
            if (external || mode != WorkspaceLiveMode.Relative || !localPolicy.Valid || localPolicy.Strategy != "relative")
                throw new SkyRefusal(SkyDeny.Policy);
            _policy = localPolicy;
        }
        (_external, _check, _returned, _submit) = (external, check, returned, submit);
    }

    private static long UtcMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool Fresh(long stamp) => stamp > 0 && UtcMs - stamp is >= 0 and < 1500;
    public bool AtLimit => _external && Confirmed >= 60;
    public string? SampleBlock => !_open || _closed || _pending ? "pending" : null;
    public bool CanSample => SampleBlock == null;
    public SkyZeroRead? InFlight => null;
    public bool NeedsRefresh => AwaitingReleasedFrame;
    public bool ReleaseOnChange => false;
    public bool AwaitingDestination => false;
    public bool AwaitingReleasedFrame => _publication != null;
    public bool ObserveOnly => false;
    public int Confirmed { get; private set; }
    public int Writes { get; private set; }
    public int Reports { get; private set; }
    public int Dispatched { get; private set; }
    public int ReleasedReports { get; private set; }
    public SkyStageTimings? Timings { get; set; }
    internal bool Unconfirmed => _pending;
    internal bool PartiallyExecuted(SkyCommandGroup group) => ReferenceEquals(group, _lastDelivered);
    public Task<SkySampleGate.Lease> ReadAsync(CancellationToken token) => _samples.ReadAsync(token);
    public Task AwaitDestinationAsync(CancellationToken ct) => throw new SkyRefusal(SkyDeny.Policy);
    public Task OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _check();
        if (_open || _closed) throw new SkyRefusal(SkyDeny.Policy);
        _open = true;
        return Task.CompletedTask;
    }
    public Task CloseAsync()
    {
        _closed = true;
        _publication?.TrySetCanceled();
        return Task.CompletedTask;
    }
    private void Current()
    {
        _check();
        if (!_open || _closed) throw new CodexFailure("实时控制已撤销。", CodexIssue.InputRetired);
    }
    private static CodexFailure Uncertain() => new("键鼠投递或释放结果未确认，请人工核对，勿重复执行。", CodexIssue.InputUnconfirmed);

    public void EndRound()
    {
        if (_pending || AwaitingReleasedFrame) throw Uncertain();
        if (!_external) Confirmed = 0;
        _continuation = null;
    }
    public Task ReleaseAsync(CancellationToken ct)
    {
        // Never synthesize an extra release RPC or retry a lost result. The Host
        // closes the input session at the end of every submitted group.
        ct.ThrowIfCancellationRequested();
        if (_pending) throw Uncertain();
        return Task.CompletedTask;
    }
    public void NoFrame()
    {
        _since = _published = 0;
        _continuation = null;
    }

    public void Sent(int width, int height)
    {
        Current();
        var next = _returned();
        if (width is < 64 or > 1280 || height is < 64 or > 1280 ||
            next.Version <= _frame.Version || next.Sequence <= _frame.Sequence || next.CapturedAtMs <= _frame.CapturedAtMs)
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
        _frame = next;
        if (width != _width || height != _height) NoFrame();
        // The producer's sequence is the original capture QPC. UTC alone can
        // move forward across an old queued frame when the system clock jumps.
        if (next.Sequence <= _releaseTicks || next.CapturedAtMs <= _afterRelease) return;
        if (!Fresh(next.CapturedAtMs)) { NoFrame(); return; }
        long now = Environment.TickCount64;
        if (_published != 0 && now - _published is < 0 or >= 1500) NoFrame();
        if (_since == 0) _since = now;
        (_width, _height, _published) = (width, height, now);
        var ready = _publication;
        _publication = null;
        ready?.TrySetResult();
    }

    public async Task<int> DispatchAsync(SkyCommandGroup group, Func<long, bool> authorized,
        CancellationToken ct, Func<bool>? voiceCurrent = null)
    {
        using var turn = await _samples.DispatchAsync(ct);
        Current();
        if (_pending || AwaitingReleasedFrame) throw Uncertain();
        bool relative = _policy.Strategy == "relative";
        var items = group.Actions(relative: relative);
        var actions = new JsonArray();
        bool pointer = items.Any(SkyCommandGroup.NeedsPointer);
        int cost = 0;
        foreach (var item in items)
        {
            var body = SkyPointer.ForInput(item, _policy.Strategy, application: true, _policy);
            // The agent grammar uses bare names, including when the service
            // submitted computer.* or a relative axis was converted to a delta.
            if (body["type"]?.GetValue<string>() != "move_relative") body["type"] = item.Kind;
            if (relative && pointer && (items.Length != 1 || body["type"]?.GetValue<string>() != "move_relative"))
                throw new SkyRefusal(SkyDeny.Mode);
            int clicks = 1;
            if (item.Kind == "click" && (body["count"] is not JsonValue count || !count.TryGetValue(out clicks) || clicks is < 1 or > 5))
                throw new SkyRefusal(SkyDeny.Shape);
            if (item.Kind != "release") cost += clicks;
            actions.Add(body);
        }
        if (AtLimit || cost > 60 || _external && cost > 60 - Confirmed) throw new SkyRefusal(SkyDeny.Budget);
        var request = new ControlLiveRequest(actions.ToJsonString(), _width, _height, relative && pointer, _frame.Sequence, _frame.CapturedAtMs);
        var operation = Guid.NewGuid();
        long now = Environment.TickCount64;
        // A single service group can be split at pointer, text or relative
        // boundaries. Only that exact group keeps its original admission floor.
        // A real gap, grid change, new instruction or failed authority check
        // must retire the suffix. Every part still needs its own fresh frame.
        long since = ReferenceEquals(group, _continuation) ? _groupSince : _since;
        if (PartiallyExecuted(group) && !ReferenceEquals(group, _continuation) ||
            _published == 0 || now - _published is < 0 or >= 1500 || !Fresh(_frame.CapturedAtMs) ||
            items.Any(i => i.Received < since || now - i.Received is < 0 or >= 5000)) throw new SkyRefusal(SkyDeny.Stale);
        if (items.Any(i => !authorized(i.Received)) || voiceCurrent?.Invoke() == false) throw new SkyRefusal(SkyDeny.Superseded);
        ct.ThrowIfCancellationRequested();
        Current();
        foreach (var item in items) if (!_consumed.Add(item.Id)) throw new SkyRefusal(SkyDeny.Superseded);

        _pending = true;
        NoFrame();
        Writes++;
        ControlLiveResult reply;
        try { reply = await _submit(operation, request, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.live-control.cancel.5d4d23d5", handledRoute: true);
            throw;
        }
        catch (Exception ex)
        {
            FailureLog.Write("workspace.live-input", code: ex.HResult, localOnly: true);
            throw Uncertain();
        }
        ct.ThrowIfCancellationRequested();
        Current();
        if (reply.OperationId != operation) throw Uncertain();
        Reports++;
        if (reply is { Delivery: "rejected", Completed: 0, Released: true })
        {
            _pending = false;
            throw new SkyRefusal(SkyDeny.Policy);
        }
        if (!reply.Released) throw new CodexFailure("未确认键鼠释放，已停止。请核对原会话。", CodexIssue.InputRelease);
        ReleasedReports++;
        if (!reply.Evidence || reply.ReleaseTicks <= Math.Max(_lastEvidence, request.Sequence) || reply.FrameTicks <= reply.ReleaseTicks)
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
        bool partial = reply.Delivery == "partial";
        if (partial ? reply.Completed < 0 || reply.Completed >= items.Length :
            reply.Delivery != "delivered" || reply.Completed != items.Length) throw Uncertain();
        _releaseTicks = reply.ReleaseTicks;
        _lastEvidence = reply.FrameTicks;
        _pending = false;
        Dispatched += reply.Completed;
        if (reply.Completed > 0) _lastDelivered = group;
        // Agent QPC validates the independent input observation. The outgoing
        // stream must ALSO publish pixels captured after that RPC returned.
        _afterRelease = UtcMs;
        _continuation = group;
        _groupSince = since;
        var publication = _publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
        turn.Dispose();
        try { await publication.Task.WaitAsync(TimeSpan.FromSeconds(3), ct); }
        catch (TimeoutException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.live-control.evidence.39a5a6c2", handledRoute: true);
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
        }
        ct.ThrowIfCancellationRequested();
        Current();
        if (partial)
        {
            group.Interrupt(reply.Completed, UtcMs);
            _closed = true;
            throw new CodexFailure($"本段仅完成 {reply.Completed} 项，键鼠已释放。后续操作已中止，不会重发。", CodexIssue.InputUnconfirmed);
        }
        Confirmed += cost;
        return items.Length;
    }
}
