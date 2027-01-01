using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // A caller may ask for bounded metadata responses. Never serialize the agent reference,
    // persist a decision, or turn a preview into an input or media grant.
    private sealed record SkyReview(Guid Caller, Guid Code, long Started, bool Observe, int Remaining = 5, long Last = 0, Command? Viewer = null,
        int Peer = 0, string? Generation = null, string? Reference = null, SkyInspection? View = null, bool Approved = false);
    private SkyReview? _skyReview;
    private bool SkyAvailable => McpMode != "off" && SkyConfigured && !ShuttingDown && !_blocked && !_maintenance &&
        !_config.WizardPending && _active == null && _manualGrant == null && _inputOperation == null && _repairOperation == null;
    private void ExpireSkyReview()
    {
        if (_skyReview is not { } review) return;
        if (!SkyAvailable || Environment.TickCount64 - review.Started >= 30000 ||
            review.Viewer is { } c && (!ManualInput.Focused(c.ViewerWindow ?? 0, review.Peer) ||
                _viewers.GetValueOrDefault(c.Instance) != review.Peer || !_surfaces.TryGetValue(c.Instance, out var session) ||
                !session.Owns(c.Lease) || session.Target.Version != _config.Version ||
                !_gpu.TryGetValue(session.Target.Channel, out var gpu) || gpu.Retiring || gpu.View?.Binding != c.Binding))
            _skyReview = null;
    }
    internal async Task<(object Result, bool Failed)> SkyTargetsAsync(Guid caller, JsonElement args, CancellationToken ct)
    {
        if (caller == Guid.Empty || !SkyConfigured || !args.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String) throw new ArgumentException();
        var count = args.EnumerateObject().Count();
        var code = Guid.Empty;
        var observe = action.ValueEquals("observe");
        if (action.ValueEquals("targets") || observe)
        {
            if (count != 1) throw new ArgumentException();
        }
        else if ((!action.ValueEquals("poll") && !action.ValueEquals("cancel")) || count != 2 ||
            !args.TryGetProperty("review", out var key) || key.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(key.GetString(), "N", out code) || code == Guid.Empty ||
            !key.ValueEquals(code.ToString("N"))) throw new ArgumentException();
        static (object, bool) Denied() => (new { error = "unavailable" }, true);
        await _gate.WaitAsync(ct);
        try
        {
            ExpireSkyReview();
            if (!SkyAvailable) return Denied();
            // A delayed poll or cancellation must never open or consume another review.
            if (code != Guid.Empty)
            {
                if (_skyReview is not { } original || original.Caller != caller || original.Code != code) return Denied();
                if (action.ValueEquals("cancel"))
                {
                    _skyReview = null;
                    return (new { phase = "cancelled", review = code.ToString("N") }, false);
                }
            }
            _config.CheckCurrent();
            var review = _skyReview ??= new(caller, Guid.NewGuid(), Environment.TickCount64, observe);
            if (review.Caller != caller || (code == Guid.Empty && review.Observe != observe)) return Denied();
            if (!review.Approved || review.Viewer == null || (review.Observe && code == Guid.Empty))
                return (new { phase = "pending_local_preview", review = review.Code.ToString("N"), expires_in_ms =
                    Math.Max(0, 30000 - (Environment.TickCount64 - review.Started)) }, false);
            // A repeat observation requires the original code. Refuse concurrent reads and
            // never extend the initial deadline. Revoke on any failed inspection.
            if (review.Observe && review.Last != 0 && Environment.TickCount64 - review.Last < 1000)
                return (new { phase = "wait", review = review.Code.ToString("N") }, false);
            if (_inspecting.Contains(review.Viewer.Instance)) return Denied();
            try
            {
                var reply = await InspectSkyAsync(Guid.NewGuid(), review.Viewer, review.Peer, ct, review);
                if (reply.Sky is not { } view || !ReferenceEquals(_skyReview, review)) return Denied();
                if (review.Observe)
                {
                    var remaining = review.Remaining - 1;
                    if (remaining > 0) _skyReview = review with { Remaining = remaining, Last = Environment.TickCount64 };
                    return (new { phase = "observed", review = review.Code.ToString("N"), program = view.Program,
                        width = view.Width, height = view.Height, remaining }, false);
                }
                return (new { phase = "inspected", review = review.Code.ToString("N"), program = view.Program,
                    width = view.Width, height = view.Height }, false);
            }
            finally { if (ReferenceEquals(_skyReview, review)) _skyReview = null; }
        }
        finally { _gate.Release(); }
    }
    private readonly HashSet<Guid> _inspecting = [];
    private async Task<Reply> InspectSkyAsync(Guid id, Command c, int peer, CancellationToken wait, SkyReview? delivery = null)
    {
        Reply Denied() => Failure(id, "denied", "sky", "无法确认独立窗口或本机代理。",
            "请在前台单路直传窗口中检查，先结束任务和人工输入。");
        if (c.Enabled != true || c.Operation != Guid.Empty || peer <= 0 || c.Binding == Guid.Empty ||
            !_surfaces.TryGetValue(c.Instance, out var session) || session.Target.Mode != "direct_gpu" ||
            c.Channel != session.Target.Channel || _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } agent ||
            agent.InspectionGeneration(session.Target) is not string generation) return Denied();
        bool Current()
        {
            if (wait.IsCancellationRequested || _blocked || _maintenance || ShuttingDown || _config.WizardPending ||
                _inputOperation != null || _manualGrant != null || _active != null || _repairOperation != null ||
                !_surfaces.TryGetValue(c.Instance, out var live) || !ReferenceEquals(live, session) ||
                session.View.State != "connected" || session.Target.InputLocked || !session.Owns(c.Lease) ||
                !ManualInput.Focused(c.ViewerWindow ?? 0, peer) || _viewers.GetValueOrDefault(c.Instance) != peer ||
                !_gpu.TryGetValue(session.Target.Channel, out var gpu) || gpu.Retiring || gpu.Lease != c.Lease ||
                gpu.View is not { Sequence: > 0, Phase: "stream" } frame || frame.Binding != c.Binding ||
                !agent.SeparateSession || agent.InspectionGeneration(session.Target) != generation ||
                _config.AgentReadiness(agent) != "ready") return false;
            try { _config.CheckCurrent(); return _config.Target(c.Channel, session.Target.Mode) == session.Target; }
            catch (InvalidOperationException) { return false; }
        }
        if (!Current() || !_inspecting.Add(c.Instance)) return Denied();
        ExpireSkyReview();
        var pending = _skyReview;
        SkyInspection result;
        string? reference = null;
        var started = Environment.TickCount64;
        _gate.Release();
        try { (result, reference) = await agent.InspectForegroundAsync(generation, wait, delivery?.Reference); }
        catch (Exception error)
        {
            Yomori.Services.FailureLog.Write("workspace.sky-inspect", code: error.HResult, correlation: c.Instance.ToString("N"), localOnly: true);
            result = new("", 0, 0);
        }
        finally { await _gate.WaitAsync(); _inspecting.Remove(c.Instance); }
        if (result.Width == 0 || Environment.TickCount64 - started >= 6000 || !Current()) return Denied();
        ExpireSkyReview();
        if (delivery != null)
        {
            if (!ReferenceEquals(delivery, _skyReview) || delivery.Generation != generation || delivery.Reference != reference ||
                delivery.View != result) return Denied();
        }
        else if (pending is { Viewer: null } && ReferenceEquals(pending, _skyReview))
        {
            _skyReview = pending with { Viewer = c, Peer = peer, Generation = generation, Reference = reference, View = result };
            result = result with { Review = pending.Code, Observe = pending.Observe };
        }
        return new(id, Position, Sky: result);
    }
}
