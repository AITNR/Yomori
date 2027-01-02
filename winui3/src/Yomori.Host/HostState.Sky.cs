using Yomori.Domain.Skydive;
using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // A caller may ask for bounded metadata responses. Never serialize the agent reference,
    // persist a decision, or turn a preview into an input or media grant.
    private sealed record SkyReview(Guid Caller, Guid Code, long Started, bool Observe, int Remaining = 5, long Last = 0, Command? Viewer = null,
        int Peer = 0, string? Generation = null, string? Reference = null, SkyInspection? View = null, bool Approved = false,
        Guid Request = default, bool Paused = false, bool Preview = false, string? Navigation = null, NavigationSequence? Sequence = null,
        string Tool = "yomori_skydive", Guid FrameTicket = default, int ReaderPid = 0, long ReaderStarted = 0,
        string? ControlMode = null)
    {
        internal bool Desktop => Viewer?.Scope == "desktop";
        internal McpVideoPreference? Video { get; init; }
        internal long LiveAdapter { get; init; }
        internal LiveProgress Control { get; } = new();
        // Keep the review identity stable while a write awaits an agent response.
        // Only the matching caller's progress/result requests refresh this deadline.
        internal bool Delegated => LocalLive && Viewer?.Name == "offer";
        internal bool LocalLive => Tool == "local_live";
        internal int Lifetime => LocalLive && Approved ? 300000 : 30000;
        internal bool Frames => Tool == "yomori_frames";
        private readonly ReviewHeartbeat _contact = new(Started);
        internal bool ContactLost() => (Navigation != null || LocalLive && Approved) && _contact.Lost();
        internal void BeginContact() => _contact.Begin(Started);
        internal void Touch(long now) => _contact.Touch(now);
    }
    // Compare the original bounded scope in memory only. Never persist or echo the direction,
    // and never retain a viewer, target, frame or program in a receipt.
    private sealed record SkyReceipt(Guid Caller, Guid Request, Guid Code, string Phase, int Delivered, long Finished, bool Preview, string? Navigation, string Tool, int ReaderPid, Task? VideoDrain);
    internal sealed record SkyImage(string Png, string Review);
    private readonly List<SkyReceipt> _skyReceipts = [];
    private void EndSkyReview(string phase)
    {
        if (_navigationStop != null) { _navigationStop.Cancel(); return; }
        if (_skyReview is { Request: var request } active && request != Guid.Empty)
        {
            if (active.LocalLive)
            {
                EndLiveReview(active, phase);
                return;
            }
            // Stop authorizing frame production before draining a pipe or a late open.
            if (active.Tool == "workspace_video") Volatile.Write(ref _skyReview, null);
            var drain = active.ReaderPid != 0 ? StopVideoPipe() : null;
            RememberNavigation(active, phase);
            _skyReceipts.Add(new(active.Caller, request, active.Code, phase, 5 - active.Remaining, Environment.TickCount64, active.Preview, active.Navigation, active.Tool, active.ReaderPid, drain));
        }
        _skyReview = null;
    }
    private static object SkyStatus(SkyReview active) => active.ReaderPid != 0 ? new
    {
        stream = active.Code.ToString("N"), phase = active.Approved ? "approved" : "pending_local_preview",
        expires_in_ms = Math.Max(0, 30000 - (Environment.TickCount64 - active.Started))
    } : active.Frames ? new
    {
        phase = active.Approved ? "ready" : "pending_local_preview", scope = "foreground_frames",
        review = active.Code.ToString("N"), delivered = 5 - active.Remaining, total = 5,
        step = active.Approved ? active.FrameTicket.ToString("N") : null,
        expires_in_ms = Math.Max(0, 30000 - (Environment.TickCount64 - active.Started))
    } : active.Sequence is { } plan ? new
    {
        phase = active.Paused ? "paused" : !active.Approved ? "pending_local_preview" : "ready",
        review = active.Code.ToString("N"), scope = "foreground_sequence", delivered = plan.Delivered, total = plan.Count,
        step = active.Approved && !active.Paused ? plan.Ticket.ToString("N") : null,
        expires_in_ms = Math.Max(0, 30000 - (Environment.TickCount64 - active.Started))
    } : new
    {
        phase = active.Paused ? "paused" : !active.Approved ? "pending_local_preview" : active.Navigation != null ? "ready" : "observing",
        review = active.Code.ToString("N"), scope = ReviewedPointer.TryRead(active.Navigation, out _) ? "foreground_click" : active.Navigation != null ? "foreground_navigation" : active.Preview ? "foreground_preview" : "foreground_metadata", delivered = 5 - active.Remaining,
        expires_in_ms = Math.Max(0, 30000 - (Environment.TickCount64 - active.Started))
    };
    private static object SkyStatus(SkyReceipt receipt) => receipt.ReaderPid != 0 ? VideoReceipt(receipt) : new
    {
        phase = receipt.Phase, review = receipt.Code.ToString("N"), scope = receipt.Tool == "yomori_frames" ? "foreground_frames" : receipt.Navigation?.Contains(',') == true ? "foreground_sequence" : ReviewedPointer.TryRead(receipt.Navigation, out _) ? "foreground_click" : receipt.Navigation != null ? "foreground_navigation" : receipt.Preview ? "foreground_preview" : "foreground_metadata",
        delivered = receipt.Delivered, expires_in_ms = 0
    };
    private SkyReview? _skyReview;
    private bool SkyAvailable => McpMode != "off" && SkyConfigured && SkyIdle;
    private bool LocalLiveAvailable => _allowGraphics && _agent != null && _config.SkyPreferences.Enabled &&
        _connectionRequest == null && !_packages.Busy && _owner.ActiveBatch == null && SkyReady && LiveInputAvailable;
    private bool SkyIdle => SkyReady && _inputOperation == null;
    private bool SkyReady => !ShuttingDown && !_blocked && !_maintenance &&
        !_config.WizardPending && _active == null && _manualGrant == null && _repairOperation == null;
    private void ExpireSkyReview()
    {
        _delegation.Expire();
        if (_skyReview is not { } review) return;
        if (review.Tool == "workspace_video" && !McpVideoCurrent(review))
        {
            EndSkyReview("revoked");
            return;
        }
        if (review.Delegated && (!MayDelegate || review.Approved && _delegation.ActivePhase != "running"))
        {
            EndSkyReview("revoked");
            return;
        }
        if (_navigationStop != null)
        {
            if (!NavigationCurrent(review)) _navigationStop.Cancel();
            return;
        }
        if (review.LocalLive && (review.Viewer?.Channel is not { } liveChannel || review.LiveAdapter == 0 ||
            _gpu.GetValueOrDefault(liveChannel)?.ActiveAdapter != review.LiveAdapter ||
            review.ControlMode != null && (!AllowInput || !_config.SkyPreferences.Control) || _liveStop?.IsCancellationRequested == true))
        {
            EndSkyReview("revoked");
            return;
        }
        if (review.ReaderPid != 0 && _videoPipe?.Ended == true)
        {
            EndSkyReview("ended");
            return;
        }
        if (review.ContactLost())
        {
            EndSkyReview("expired");
            return;
        }
        if (review.Navigation != null && !NavigationAllowed || (review.LocalLive ? !LocalLiveAvailable : !SkyAvailable) ||
            Environment.TickCount64 - review.Started >= review.Lifetime ||
            review.Viewer is { } c && (!ManualInput.Focused(c.ViewerWindow ?? 0, review.Peer) ||
                _viewers.GetValueOrDefault(c.Instance) != review.Peer || !_surfaces.TryGetValue(c.Instance, out var session) ||
                !InputSurfaceReady(session, c.Lease, c.Binding) || session.Target.Version != _config.Version ||
                review.Generation == null || _agent?.All.FirstOrDefault(a => a.Channel == session.Target.Channel)?.InspectionGeneration(session.Target) != review.Generation))
            EndSkyReview(Environment.TickCount64 - review.Started >= review.Lifetime ? "expired" : "revoked");
    }
    internal async Task<(object Result, bool Failed)> SkyTargetsAsync(Guid caller, JsonElement args, bool write, CancellationToken ct, string route, bool writeOnly = false)
    {
        if (caller == Guid.Empty || !SkyConfigured || !args.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String) throw new ArgumentException();
        if (route == "yomori_skydive" && (args.TryGetProperty("operation", out _) || args.TryGetProperty("target", out _) ||
            action.ValueEquals("instruct") || action.ValueEquals("targets") && _skyReview?.Delegated == true))
            return await DelegateAsync(caller, args, write, ct);
        var count = args.EnumerateObject().Count();
        var code = Guid.Empty;
        var verb = action.GetString();
        var request = Guid.Empty;
        var step = Guid.Empty;
        bool preview = false;
        string? navigation = null;
        var observe = verb is "observe" or "start";
        static Guid Identifier(JsonElement args, string name)
        {
            if (!args.TryGetProperty(name, out var key) || key.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(key.GetString(), "N", out var id) || id == Guid.Empty || !key.ValueEquals(id.ToString("N")))
                throw new ArgumentException();
            return id;
        }
        int readerPid = 0;
        if (route == "yomori_frames" && verb is ("pipe_open" or "pipe_status" or "pipe_close"))
        {
            route = "workspace_video";
            if (verb == "pipe_open")
            {
                if (count != 3 || !args.TryGetProperty("client_pid", out var pid) || pid.ValueKind != JsonValueKind.Number ||
                    !pid.TryGetInt32(out readerPid) || readerPid <= 0) throw new ArgumentException();
                request = Identifier(args, "request");
                verb = "start";
            }
            else
            {
                if (count != 2) throw new ArgumentException();
                code = Identifier(args, "stream");
                verb = verb == "pipe_close" ? "stop" : "progress";
            }
        }
        else if (verb is "targets" or "observe" or "status")
        {
            if (count != 1) throw new ArgumentException();
        }
        else if (verb == "start")
        {
            if (!args.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.String) throw new ArgumentException();
            if (route == "yomori_input" && scope.ValueEquals("foreground_click"))
            {
                int Pixel(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
                    v.TryGetInt32(out int n) ? n : throw new ArgumentException();
                bool explicitGesture = args.TryGetProperty("gesture", out var gesture);
                string kind = !explicitGesture ? "click" : gesture.ValueKind == JsonValueKind.String
                    ? gesture.GetString()! : throw new ArgumentException();
                var point = new ReviewedPointer(Pixel("x"), Pixel("y"), Pixel("width"), Pixel("height"), kind,
                    kind == "drag" ? Pixel("end_x") : -1, kind == "drag" ? Pixel("end_y") : -1);
                if (count != (kind == "drag" ? 10 : explicitGesture ? 8 : 7) || !point.Valid) throw new ArgumentException();
                navigation = point.Token;
            }
            else if (scope.ValueEquals("foreground_sequence"))
            {
                if (count != 4 || !args.TryGetProperty("keys", out var keys)) throw new ArgumentException();
                navigation = NavigationSequence.Parse(keys);
            }
            else if (scope.ValueEquals("foreground_navigation"))
            {
                if (count != 4 || !args.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String)
                    throw new ArgumentException();
                navigation = key.GetString();
                if (route == "yomori_input" ? !ReviewedKey.Allowed(navigation) : !WorkspaceAgent.NavigationKey(navigation))
                    throw new ArgumentException();
            }
            else if (count != 3 || (!scope.ValueEquals("foreground_metadata") && !scope.ValueEquals("foreground_preview"))) throw new ArgumentException();
            preview = scope.ValueEquals("foreground_preview");
            request = Identifier(args, "request");
        }
        else if ((verb == "execute" || verb == "acquire" && route == "yomori_frames") && count == 3)
        {
            code = Identifier(args, "review");
            step = Identifier(args, "step");
        }
        else if (count == 2 && verb is "execute" or "poll" or "cancel" or "pause" or "resume" or "stop" or "handoff" or "progress" or "result")
            code = Identifier(args, "review");
        else throw new ArgumentException();
        static (object, bool) Denied() => (new { error = "unavailable" }, true);
        await _gate.WaitAsync(ct);
        try
        {
            ExpireSkyReview();
            _skyReceipts.RemoveAll(item => Environment.TickCount64 - item.Finished >= 300000);
            if (McpMode == "off" || writeOnly && (!write || McpMode != "write")) return Denied();
            if (route == "yomori_input" && !NavigationAllowed) return Denied();
            if (verb == "status") return (new { available = SkyAvailable && _skyReview == null && _skyReceipts.Count < 64,
                scope = "foreground_metadata", control = write && NavigationAllowed, maxSamples = 5 }, false);
            if (!write && (navigation != null || verb == "execute")) return Denied();
            if (verb is "start" or "progress" or "result" or "stop" or "handoff")
            {
                var prior = _skyReceipts.FirstOrDefault(item => item.Caller == caller &&
                    (request != Guid.Empty ? item.Request == request : item.Code == code));
                if (prior != null && route != "yomori_stop" && prior.Tool != route) return Denied();
                if (prior != null) return verb == "start" && (prior.ReaderPid != readerPid || prior.Preview != preview || prior.Navigation != navigation) ? Denied() : (SkyStatus(prior), false);
            }
            if (route != "yomori_stop" && _skyReview is { } bound && bound.Tool != route) return Denied();
            if (verb is "progress" or "result" && _skyReview is { Navigation: not null } live &&
                live.Caller == caller && live.Code == code && _navigationStop?.IsCancellationRequested != true)
                live.Touch(Environment.TickCount64);
            if (_navigationStop != null)
            {
                if (_skyReview is not { } active || active.Caller != caller || active.Code != code) return Denied();
                if (verb is "handoff" or "stop" or "cancel" or "pause") _navigationStop.Cancel();
                else if (verb is not ("progress" or "result")) return Denied();
                return (new { phase = _navigationStop.IsCancellationRequested ? "releasing" : "executing",
                    review = code.ToString("N"), delivered = 5 - active.Remaining }, false);
            }
            if (!SkyAvailable || navigation != null && !NavigationAllowed) return Denied();
            if (verb == "start")
            {
                if (_skyReview is { } existing)
                    return existing.Caller == caller && existing.Request == request && existing.ReaderPid == readerPid && existing.Preview == preview && existing.Navigation == navigation ? (SkyStatus(existing), false) : Denied();
                if (_skyReceipts.Count >= 64) return Denied();
                _config.CheckCurrent();
                long readerStarted = 0;
                McpVideoPreference? video = null;
                if (readerPid != 0)
                {
                    if (route != "workspace_video" || !VideoAvailable()) return Denied();
                    video = ReadMcpVideoPreference();
                    if (video == null) return Denied();
                    try { readerStarted = WorkspaceAgent.CheckVideoReader(readerPid); }
                    catch (Exception) { return Denied(); }
                }
                _skyReview = new(caller, Guid.NewGuid(), Environment.TickCount64, true, ReaderPid: readerPid, ReaderStarted: readerStarted, Request: request, Preview: preview, Navigation: navigation, Tool: route,
                    Sequence: navigation?.Contains(',') == true ? new(navigation, 0, Guid.Empty) : null) { Video = video };
                return (SkyStatus(_skyReview), false);
            }
            // A delayed poll or cancellation must never open or consume another review.
            if (code != Guid.Empty)
            {
                if (_skyReview is not { } original || original.Caller != caller || original.Code != code) return Denied();
                if (original.ReaderPid != 0 && verb == "progress") return await VideoStatusAsync(original, ct);
                if (verb == "acquire")
                {
                    if (!original.Frames || !PreviewTicket.Accept(original.Approved, original.Remaining, original.FrameTicket, step)) return Denied();
                    verb = "poll";
                }
                if (verb == "execute")
                {
                    if (original is not { Navigation: not null, Approved: true, Paused: false } || !NavigationAllowed) return Denied();
                    string? key = original.Sequence is { } sequence ? sequence.Resolve(step) : step == Guid.Empty ? original.Navigation : null;
                    if (key == null) return Denied();
                    return await NavigateSkyAsync(original, key, ct);
                }
                if (verb == "poll" && original.Navigation != null) return (SkyStatus(original), false);
                if (verb is not ("poll" or "cancel"))
                {
                    if (original.Request == Guid.Empty) return Denied();
                    if (verb is "stop" or "handoff")
                    {
                        EndSkyReview(verb == "handoff" ? "handed_off" : "cancelled");
                        return (SkyStatus(_skyReceipts[^1]), false);
                    }
                    if (verb is "pause" or "resume")
                    {
                        // Replace the record to invalidate any inspection currently awaiting an agent reply.
                        if (original.Paused != (verb == "pause")) _skyReview = original with
                        {
                            Paused = verb == "pause",
                            Sequence = original.Sequence is not { } plan ? null :
                                verb == "resume" && original.Approved ? plan.Resume() : plan with { Ticket = Guid.Empty }
                        };
                    }
                    return (SkyStatus(_skyReview!), false);
                }
                if (verb == "cancel")
                {
                    EndSkyReview("cancelled");
                    if (original.Sequence != null) return (SkyStatus(_skyReceipts[^1]), false);
                    return (new { phase = "cancelled", review = code.ToString("N") }, false);
                }
            }
            _config.CheckCurrent();
            var review = _skyReview ??= new(caller, Guid.NewGuid(), Environment.TickCount64, observe);
            if (review.Caller != caller || (code == Guid.Empty && review.Observe != observe)) return Denied();
            if (review.Request != Guid.Empty && code == Guid.Empty) return Denied();
            if (review.Paused) return (SkyStatus(review), false);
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
                string? png = null;
                var reply = await InspectSkyAsync(Guid.NewGuid(), review.Viewer, review.Peer, ct, review, frame => png = frame);
                if (reply.Sky is not { } view || !ReferenceEquals(_skyReview, review)) return Denied();
                if (review.Preview)
                {
                    if (png == null || ct.IsCancellationRequested) return Denied();
                    var frame = PreviewTicket.Consume(review.Frames, review.Remaining);
                    _skyReview = review with { Remaining = frame.Remaining, Last = Environment.TickCount64, FrameTicket = frame.Next };
                    if (frame.Next == Guid.Empty) EndSkyReview("completed");
                    return (new SkyImage(png, review.Code.ToString("N")), false);
                }
                if (review.Observe)
                {
                    var remaining = review.Remaining - 1;
                    _skyReview = review with { Remaining = remaining, Last = Environment.TickCount64 };
                    if (remaining == 0) EndSkyReview("completed");
                    return (new { phase = "observed", review = review.Code.ToString("N"), program = view.Program,
                        width = view.Width, height = view.Height, remaining }, false);
                }
                return (new { phase = "inspected", review = review.Code.ToString("N"), program = view.Program,
                    width = view.Width, height = view.Height }, false);
            }
            finally { if (ReferenceEquals(_skyReview, review)) EndSkyReview("revoked"); }
        }
        finally { _gate.Release(); }
    }
    private readonly HashSet<Guid> _inspecting = [];
    private async Task<Reply> InspectSkyAsync(Guid id, Command c, int peer, CancellationToken wait, SkyReview? delivery = null, Action<string>? image = null)
    {
        Reply Denied() => Failure(id, "denied", "sky", "无法确认独立窗口或本机代理。",
            "请在前台单路直传窗口中检查，先结束任务和人工输入。");
        if (_navigationStop != null || c.Enabled != true || c.Operation != Guid.Empty || peer <= 0 || c.Binding == Guid.Empty ||
            !_surfaces.TryGetValue(c.Instance, out var session) || session.Target.Mode != "direct_gpu" ||
            c.Channel != session.Target.Channel || _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } agent ||
            agent.InspectionGeneration(session.Target) is not string generation) return Denied();
        bool Current()
        {
            if (wait.IsCancellationRequested || _blocked || _maintenance || ShuttingDown || _config.WizardPending ||
                _inputOperation != null || _manualGrant != null || _active != null || _repairOperation != null ||
                !_surfaces.TryGetValue(c.Instance, out var live) || !ReferenceEquals(live, session) ||
                !InputSurfaceReady(session, c.Lease, c.Binding) ||
                !ManualInput.Focused(c.ViewerWindow ?? 0, peer) || _viewers.GetValueOrDefault(c.Instance) != peer ||
                !agent.SeparateSession || agent.InspectionGeneration(session.Target) != generation ||
                _config.AgentReadiness(agent) != "ready") return false;
            try { _config.CheckCurrent(); return _config.Target(c.Channel, session.Target.Mode) == session.Target; }
            catch (InvalidOperationException) { return false; }
        }
        if (!Current() || !_inspecting.Add(c.Instance)) return Denied();
        ExpireSkyReview();
        var pending = _skyReview;
        bool local = c.Method == "sky-live-prepare";
        if (local && (c.Scope is not (null or "desktop") || c.Name is not (null or "offer") || c.Name == "offer" && !MayDelegate || pending != null || !LocalLiveAvailable || !VideoAvailable() || c.Version != _config.Version))
        {
            _inspecting.Remove(c.Instance);
            return Denied();
        }
        SkyInspection result;
        string? reference = null;
        var started = Environment.TickCount64;
        var adapter = _gpu.GetValueOrDefault(session.Target.Channel)?.ActiveAdapter ?? 0;
        string? frame = null;
        _gate.Release();
        try
        {
            if (local && c.Scope == "desktop")
            {
                result = await agent.InspectDesktopAsync(generation, adapter, wait);
                if (result is not { Program: "Yomori.SessionDesktop", Width: > 0, Height: > 0 }) throw new InvalidOperationException();
            }
            else (result, reference) = await agent.InspectForegroundAsync(generation, wait, delivery?.Reference);
            if (reference != null && delivery is { Approved: true, Preview: true, Paused: false } && delivery.View == result && delivery.Reference == reference)
            {
                await _gate.WaitAsync(wait);
                try
                {
                    ExpireSkyReview();
                    if (!ReferenceEquals(delivery, _skyReview) || !Current()) throw new InvalidOperationException();
                }
                finally { _gate.Release(); }
                frame = await agent.PreviewForegroundAsync(generation, adapter, result, reference, wait);
            }
        }
        catch (Exception error)
        {
            Yomori.Services.FailureLog.Write("workspace.sky-inspect", code: error.HResult, correlation: c.Instance.ToString("N"), localOnly: true);
            result = new("", 0, 0);
        }
        finally { await _gate.WaitAsync(); _inspecting.Remove(c.Instance); }
        if (result.Width == 0 || Environment.TickCount64 - started >= 6000 || !Current())
        {
            if (pending is { Tool: "workspace_video", Viewer: null } && ReferenceEquals(pending, _skyReview))
                EndSkyReview("rejected");
            return Denied();
        }
        ExpireSkyReview();
        if (delivery != null)
        {
            if (!ReferenceEquals(delivery, _skyReview) || delivery.Generation != generation || delivery.Reference != reference ||
                delivery.View != result) return Denied();
            if (delivery.Preview)
            {
                if (frame == null || _gpu.GetValueOrDefault(session.Target.Channel)?.ActiveAdapter != adapter) return Denied();
                image?.Invoke(frame);
            }
        }
        else if (local)
        {
            if (_skyReview != null || !LocalLiveAvailable || c.Name == "offer" && !MayDelegate || !VideoAvailable() || c.Version != _config.Version ||
                adapter == 0 || _gpu.GetValueOrDefault(session.Target.Channel)?.ActiveAdapter != adapter) return Denied();
            long readerStarted;
            try { readerStarted = WorkspaceAgent.CheckVideoReader(peer); }
            catch (Exception) { return Denied(); }
            var code = Guid.NewGuid();
            _skyReview = new(Guid.Empty, code, Environment.TickCount64, true, Viewer: c, Peer: peer, Generation: generation,
                Reference: reference, View: result, Request: Guid.NewGuid(), Tool: "local_live", ReaderPid: peer, ReaderStarted: readerStarted)
                { LiveAdapter = adapter };
            result = result with { Review = code, Observe = true, ReaderPid = peer };
        }
        else if (pending is { Viewer: null } && ReferenceEquals(pending, _skyReview))
        {
            if (pending.Tool == "workspace_video" && (c.Method != "sky-inspect" || c.Scope != null || !IsTaskEditorPeer(peer) ||
                adapter == 0 || _gpu.GetValueOrDefault(session.Target.Channel)?.ActiveAdapter != adapter ||
                string.IsNullOrWhiteSpace(reference) || result.Width <= 0 || result.Height <= 0 ||
                string.IsNullOrWhiteSpace(result.Program) || string.Equals(result.Program.Trim(), "Yomori.SessionDesktop", StringComparison.OrdinalIgnoreCase)))
            {
                EndSkyReview("rejected");
                return Denied();
            }
            if (ReviewedPointer.TryRead(pending.Navigation, out var point) &&
                (point.Width != result.Width || point.Height != result.Height))
            {
                EndSkyReview("rejected");
                return Failure(id, "stale", "sky", "鼠标申请的客户区尺寸与当前窗口不一致。", "请重新核对尺寸和坐标后申请。");
            }
            _skyReview = pending with { Viewer = c, Peer = peer, Generation = generation, Reference = reference, View = result,
                LiveAdapter = pending.Tool == "workspace_video" ? adapter : 0 };
            result = result with { Review = pending.Code, Observe = pending.Observe, Preview = pending.Preview, Navigation = pending.Navigation, Frames = pending.Frames, ReaderPid = pending.ReaderPid };
        }
        return new(id, Position, Sky: result);
    }
}
