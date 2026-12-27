using System.Text.Json.Nodes;

namespace Yomori.Services;

// One owner per live segment. Only a published frame strictly newer than the agent's
// QPC fence is evidence. Never request a second PNG for a supervised gesture.
internal sealed class BoundControlExecutor(WindowGpuCapture slot, InputPolicy policy, Action check)
{
    internal const int Limit = 60;
    private readonly InputModeResolver _mode = new(policy);
    private readonly SkySampleGate _sampling = new();
    internal IDisposable? TrySample() => _sampling.TrySample(_session?.Current == true && !_reserved && !_uncertain &&
        _held == 0 && !FreeRdpChannelInput.HasPending);
    private UnifiedInputSession? _session;
    private long _sentAt, _since, _epoch, _ticks, _floor;
    private string? _binding;
    private int _width, _height, _held;
    private bool _reserved, _uncertain;
    private TaskCompletionSource _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly byte[] Luma = new byte[256];
    private byte[] _publishedLuma = [];
    internal int Confirmed { get; private set; }
    internal bool Resumable => !_uncertain && !_reserved && _held == 0 && Confirmed < Limit;
    internal string Strategy => policy.Strategy;
    internal void Reset() { _mode.Reset(); _sentAt = _since = _floor = _ticks = 0; _binding = null; }
    internal void EndRound()
    {
        if (_reserved || _uncertain || _held != 0) throw SkyReceipt.Invalid();
        Reset(); Confirmed = 0;
    }
    internal async Task OpenAsync(CancellationToken ct)
    {
        var t = slot.Window.Target;
        _session = new(t.Server, t.Generation, t.Epoch, slot.Window.Scope == SkyScope.SessionDesktop ? "sky-desktop" : "sky", slot.ControlSource, ct);
        if (!await _session.OpenAsync()) throw new CodexFailure("请更新配套代理并重新连接，或等待当前控制者释放。", CodexIssue.Target);
    }
    internal async Task CloseAsync()
    {
        if (_session == null) return;
        var session = _session; _session = null;
        if (!await session.EndAsync()) { _uncertain = true; throw SkyReceipt.Invalid(); }
        // End has no release QPC. A frame after key-down cannot prove this final release.
        if (SkySampleGate.Released(_reserved, _uncertain, _held, _floor) && _ticks > _floor) Complete();
        _held = 0;
    }
    private void Complete()
    {
        if (_reserved) FreeRdpChannelInput.CompleteMarker();
        _reserved = false;
    }
    internal void NoFrame()
    {
        // Never reset _floor/_ticks, complete the marker or wake an evidence waiter on idle.
        _mode.Reset();
        _sentAt = _since = 0;
        // A fully released dispatch has its own three-second evidence timer. A single
        // empty poll must not end it. The reservation prevents sampling or reopening.
        if (SkySampleGate.Released(_reserved, _uncertain, _held, _floor)) return;
        if (_reserved || _uncertain || _held != 0 || FreeRdpChannelInput.HasPending)
            throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
    }
    internal void Sent(int width, int height)
    {
        if (_session?.Current != true) throw new CodexFailure("输入会话已失效或按住超时，已停止。", CodexIssue.Target);
        if (slot.ForegroundChanged || _sentAt != 0 && Environment.TickCount64 - _sentAt >= 1500 && !_reserved && _held == 0)
        {
            if (_reserved || _held != 0) throw new CodexFailure("操作期间前台已变化，请核对原目标。", CodexIssue.Target);
            Reset();
        }
        _mode.Sample(slot.FrameSequence, slot.CursorMode);
        _sentAt = Environment.TickCount64;
        if (!_mode.Stable || _epoch != _mode.Epoch || _since == 0) { _since = _sentAt; _epoch = _mode.Epoch; }
        _binding = slot.ConfirmedBinding;
        _publishedLuma = Luma.ToArray();
        _width = width; _height = height;
        if (!SkySampleGate.Evidence(slot.Sampled, slot.VideoTicks, _floor)) return;
        _ticks = slot.VideoTicks;
        var pulse = _published;
        _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pulse.TrySetResult();
    }
    private async Task EvidenceAsync(CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            while (_ticks <= _floor) await _published.Task.WaitAsync(limit.Token);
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
        if (_held == 0) return;
        _uncertain = true;
        var result = await _session!.ExecuteAsync("[{\"type\":\"release\"}]", 1, _binding!, _width, _height,
            slot.ClientWidth, slot.ClientHeight, _mode.Mode == "relative", 0);
        if (result.Report is not { Held: 0, Statuses: ["succeeded"] } released) throw SkyReceipt.Invalid();
        _held = 0; _floor = released.Ticks; _uncertain = false;
        await EvidenceAsync(ct);
    }
    internal async Task<int> DispatchAsync(SkyCommandGroup group, Func<long,bool> authorized, int remainingMs, CancellationToken ct)
    {
        long queued = Environment.TickCount64;
        using var turn = await _sampling.DispatchAsync(ct);
        remainingMs -= (int)Math.Clamp(Environment.TickCount64 - queued, 0L, 90_000L);
        ct.ThrowIfCancellationRequested();
        check();
        var items = group.Actions();
        var oldest = items.Min(i => i.Received);
        if (items.Any(i => !authorized(i.Received))) throw new SkyRefusal(SkyDeny.Superseded);
        if (Environment.TickCount64 - oldest is < 0 or >= 5000) throw new SkyRefusal(SkyDeny.Stale);
        if (!_mode.Stable || _sentAt == 0 || Environment.TickCount64 - _sentAt >= 1500 || oldest < _since ||
            _binding is null or "monitor-only" || group.Scene.HasValue && group.Scene != _epoch) throw new SkyRefusal(SkyDeny.Mode);
        group.Scene ??= _epoch;
        var actions = new JsonArray();
        int cost = 0, dx = 0, dy = 0;
        foreach (var item in items)
        {
            var body = item.Body.DeepClone().AsObject();
            if (item.Kind == "move_relative")
            {
                if (_mode.Mode != "relative") throw new SkyRefusal(SkyDeny.Mode);
                int Scale(string key, int gain)
                {
                    int n = body[key]!.GetValue<int>();
                    if (n is < -240 or > 240) throw new SkyRefusal(SkyDeny.Position);
                    return Math.Clamp((int)Math.Round(n * gain / 100d), -240, 240);
                }
                dx = Scale("dx", policy.Horizontal); dy = Scale("dy", policy.Vertical) * (policy.Invert ? -1 : 1);
                body["dx"] = dx; body["dy"] = dy;
            }
            cost += item.Kind == "release" ? 0 : item.Kind == "click" ? body["count"]!.GetValue<int>() : 1;
            actions.Add(body);
        }
        if (remainingMs <= 0 || cost > Limit - Confirmed) throw new SkyRefusal(SkyDeny.Budget);
        check(); ct.ThrowIfCancellationRequested();
        if (!_reserved) { FreeRdpChannelInput.Reserve(slot.Window.Target.WindowsSession); _reserved = true; }
        var binding = _binding;
        var before = _publishedLuma;
        _uncertain = true;
        var result = await _session!.ExecuteAsync(actions.ToJsonString(), items.Length, binding, _width, _height,
            slot.ClientWidth, slot.ClientHeight, _mode.Mode == "relative", Limit - Confirmed, remainingMs);
        ct.ThrowIfCancellationRequested(); check();
        if (result.Report is not { } report)
        {
            if (result.Error is "INPUT_UNKNOWN" or "INPUT_RETIRED" or "INPUT_TARGET") throw SkyReceipt.Invalid();
            _uncertain = false;
            if (_held == 0) Complete();
            throw new SkyRefusal(result.Error switch { "INPUT_MODE" => SkyDeny.Mode, "INPUT_CURSOR" => SkyDeny.Cursor,
                "INPUT_POSITION" or "INPUT_RELATIVE" => SkyDeny.Position, "INPUT_DURATION" => SkyDeny.Hold, _ => SkyDeny.Policy });
        }
        if (report.Statuses.Any(s => s != "succeeded") || report.Dispatched != cost || binding != _binding) throw SkyReceipt.Invalid();
        _held = report.Held; _floor = report.Ticks; _uncertain = false;
        await EvidenceAsync(ct);
        if ((dx | dy) != 0 && !CameraFeedback.Consistent(before, _publishedLuma, dx, dy))
            throw new CodexFailure("无法确认视角变化方向，已停止，请人工核对。", CodexIssue.Target);
        Confirmed += cost;
        return items.Length;
    }
}
