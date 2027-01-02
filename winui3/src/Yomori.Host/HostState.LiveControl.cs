using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private CancellationTokenSource? _liveStop;

    // An active live write keeps its own heartbeat and revocation routes available.
    // Manual, navigation and subsequent live writes still require an idle input slot.
    private bool LiveInputAvailable => _inputOperation == null || _liveStop != null &&
        _skyReview is { LocalLive: true, Approved: true };

    private void EndLiveReview(SkyReview active, string phase)
    {
        _skyReview = null;
        _liveStop?.Cancel();
        StopVideoPipe();
        if (active.Delegated) _delegation.Finish(_delegation.ActiveOperation, active.Code, phase switch
        {
            "declined" => "rejected", "expired" => "expired", "handed_off" => "handed_off",
            "unknown" => "uncertain", "partial" => "ended_unverified", _ => "revoked"
        });
    }

    private sealed class ReviewHeartbeat(long started)
    {
        private long _last = started;
        internal void Begin(long now) => Volatile.Write(ref _last, now);
        internal bool Lost()
        {
            long last = Volatile.Read(ref _last);
            return Environment.TickCount64 - last is < 0 or >= 15000;
        }
        internal void Touch(long now)
        {
            if (!Lost()) Volatile.Write(ref _last, now);
        }
    }

    private static bool ValidLiveEnvelope(Command command) => command.Method != "control.live"
        ? command.LiveControl == null
        : command.LiveControl != null && command.Operation != Guid.Empty && command == new Command("control.live",
            command.Operation, Target: command.Target, Channel: command.Channel, Version: command.Version,
            Instance: command.Instance, Lease: command.Lease, Binding: command.Binding,
            ViewerWindow: command.ViewerWindow, LiveControl: command.LiveControl);

    // Only the operation and original surface identity are needed for interruption recovery.
    private static Command LiveIntent(Command c) => new("control.live", c.Operation, Channel: c.Channel, Instance: c.Instance);
    private static void RejectLiveIntent(Command c)
    {
        if (c.LiveControl != null || c.Method == "control.live" && c != LiveIntent(c))
            throw new InvalidDataException("实时控制内容不能进入操作记录。");
    }

    // Mutated only with the host gate. Never replace the review while the video pump holds it.
    private sealed class LiveProgress
    {
        internal int Spent { get; private set; }
        private long _sequence, _captured, _evidence;
        internal WorkspaceAgent.VideoPipe? Source { get; private set; }

        internal bool Accept(ControlLiveRequest request, string mode, bool delegated, int[] costs, bool pointer, long now) =>
            request.Sequence > Math.Max(_sequence, _evidence) && request.CapturedAtMs > _captured &&
            now - request.CapturedAtMs is >= 0 and < 1500 &&
            (mode == "absolute" && !request.Relative || mode == "relative" && request.Relative == pointer) &&
            (!delegated || Spent < 60 && costs.Sum() <= 60 - Spent);

        internal void Begin(WorkspaceAgent.VideoPipe pipe, ControlLiveRequest request) =>
            (Source, _sequence, _captured) = (pipe, request.Sequence, request.CapturedAtMs);

        internal ControlLiveResult Settle(Guid operation, WorkspaceAgent.LiveOutcome outcome, int[] costs, int requested,
            bool current, long now)
        {
            var known = outcome.Delivery switch
            {
                "rejected" => outcome.Completed == 0,
                "delivered" => outcome.Completed == requested,
                "partial" => outcome.Completed > 0 && outcome.Completed < requested,
                _ => false
            };
            if (!known || !outcome.Released)
                return new(operation, "unknown", outcome.Released, false, 0, 0, 0, outcome.Released ? "delivery_unknown" : "release_unknown");
            if (outcome.Delivery == "rejected") return LiveRejected(operation);

            var evidence = current && outcome.Evidence && outcome.ReleaseTicks > Math.Max(_sequence, _evidence) &&
                outcome.FrameTicks > outcome.ReleaseTicks;
            if (evidence) Spent += costs.Take(outcome.Completed).Sum();
            // Agent evidence and a subsequently returned video frame are separate requirements.
            _evidence = outcome.FrameTicks;
            _captured = Math.Max(_captured, now);
            return new(operation, outcome.Delivery, true, evidence, outcome.Completed, outcome.ReleaseTicks, outcome.FrameTicks,
                evidence ? outcome.Delivery : "evidence_missing");
        }
    }

    private static ControlLiveResult LiveRejected(Guid operation) => new(operation, "rejected", true, false, 0, 0, 0, "rejected");

    private async Task<Reply> ControlLiveAsync(Guid id, Command c, int peer, CancellationToken wait)
    {
        Reply Denied() => new(id, Position, LiveResult: LiveRejected(c.Operation));
        ExpireSkyReview();
        if (_entries.ContainsKey(c.Operation))
            return Failure(id, "conflict", "input", "该输入已登记。", "请查询原操作，勿重复输入。", true);
        if (_inputOperation != null || _inspecting.Contains(c.Instance) || wait.IsCancellationRequested ||
            _skyReview is not { LocalLive: true, Approved: true, Paused: false, ControlMode: { } mode,
                Viewer: { } viewer, View: { } target, Generation: { } generation } review ||
            _videoPipe is not { Ended: false } pipe || review.Control.Source is { } original && !ReferenceEquals(original, pipe) ||
            !AllowInput || !_config.SkyPreferences.Control || !LocalLiveAvailable ||
            peer <= 0 || review.Peer != peer || review.ReaderPid != peer || review.Code.ToString("N") != c.Target ||
            viewer.Instance != c.Instance || viewer.Lease != c.Lease || viewer.Binding != c.Binding ||
            viewer.Channel != c.Channel || viewer.ViewerWindow != c.ViewerWindow || c.Version != viewer.Version ||
            c.Version != _config.Version || c.LiveControl is not { } request || !review.Desktop && review.Reference == null ||
            !_surfaces.TryGetValue(c.Instance, out var session) || !_gpu.TryGetValue(c.Channel!, out var gpu) ||
            _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } endpoint ||
            WorkspaceAgent.DescribeLiveBatch(request) is not { } batch ||
            !review.Control.Accept(request, mode, review.Delegated, batch.Costs, batch.Pointer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
            !pipe.HasReturned(request.Sequence, request.CapturedAtMs)) return Denied();

        var adapter = review.LiveAdapter;
        var delegation = review.Delegated ? _delegation.ActiveOperation : Guid.Empty;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(wait);
        // The agent can call this while holding its own locks. Do not take the host gate here.
        int revoked = 0;
        bool Authorized()
        {
            try
            {
                long elapsed = Environment.TickCount64 - review.Started;
                if (Volatile.Read(ref revoked) == 0 && !stop.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _skyReview), review) &&
                    ReferenceEquals(Volatile.Read(ref _videoPipe), pipe) && !pipe.Ended && !review.ContactLost() &&
                    elapsed >= 0 && elapsed < review.Lifetime && !ShuttingDown && AllowInput &&
                    gpu.Lease == c.Lease && !gpu.Retiring && gpu.ActiveAdapter == adapter && gpu.View.Binding == c.Binding &&
                    ManualInput.Focused(c.ViewerWindow ?? 0, peer) &&
                    (!review.Delegated || SkyConfigured && McpMode == "write" && _delegation.ActiveOperation == delegation &&
                        _delegation.Running(review.Code))) return true;
            }
            catch (Exception) { /* A retired source must not interrupt draining an in-flight write. */ }
            Volatile.Write(ref revoked, 1);
            return false;
        }

        bool Current()
        {
            try
            {
                if (!Authorized() || !LocalLiveAvailable || !_config.SkyPreferences.Control ||
                    _viewers.GetValueOrDefault(c.Instance) != peer || !ReferenceEquals(_surfaces.GetValueOrDefault(c.Instance), session) ||
                    !ReferenceEquals(_gpu.GetValueOrDefault(c.Channel!), gpu) || !InputSurfaceReady(session, c.Lease, c.Binding) ||
                    session.Target.Mode != "direct_gpu" || session.Target.Version != c.Version ||
                    endpoint.InspectionGeneration(session.Target) != generation || _config.AgentReadiness(endpoint) != "ready" ||
                    WorkspaceAgent.CheckVideoReader(peer) != review.ReaderStarted) return false;
                _config.CheckCurrent();
                return _config.Target(c.Channel, session.Target.Mode) == session.Target;
            }
            catch (Exception) { return false; }
        }
        if (!Current()) { EndSkyReview("revoked"); return Denied(); }
        var entry = new Entry(LiveIntent(c), "pending");
        Save(entry);
        review.Control.Begin(pipe, request);
        _inputOperation = c.Operation;
        _liveStop = stop;
        WorkspaceAgent.LiveOutcome outcome = new("unknown", false, false, 0, 0, 0);
        _gate.Release();
        try
        {
            if (!Authorized() || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - request.CapturedAtMs is < 0 or >= 1500 ||
                !pipe.HasReturned(request.Sequence, request.CapturedAtMs))
                outcome = new("rejected", true, false, 0, 0, 0);
            else
            {
                var pending = review.Desktop ? pipe.ControlDesktopAsync(request, Authorized, stop.Token) :
                    endpoint.ControlLiveAsync(generation, adapter, target, review.Reference!, request.Commands,
                        request.Width, request.Height, request.Relative, Authorized, stop.Token);
                // Revoke even when the agent is waiting for a receipt. Always drain the write and release.
                while (await Task.WhenAny(pending, Task.Delay(50, stop.Token)) != pending)
                    if (!Authorized()) { stop.Cancel(); break; }
                outcome = await pending;
            }
        }
        catch (Exception error) { Yomori.Services.FailureLog.Write("workspace.live-control", code: error.HResult, localOnly: true); }
        finally { await _gate.WaitAsync(); }

        bool current = Current();
        if (ReferenceEquals(_liveStop, stop))
        {
            _liveStop = null;
            if (_inputOperation == c.Operation) _inputOperation = null;
        }
        int previous = review.Control.Spent;
        var result = review.Control.Settle(c.Operation, outcome, batch.Costs, batch.Requested, current, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        bool uncertain = result.Delivery == "unknown";
        try { Save(entry with { State = uncertain ? "uncertain" : result.Delivery == "rejected" ? "rejected" : "queued" }); }
        catch { Block(); if (ReferenceEquals(_skyReview, review)) EndSkyReview("unknown"); throw; }
        if (uncertain) Block();
        if (result.Evidence && (!Authorized() || review.Delegated && review.Control.Spent > previous &&
            !_delegation.ReportSteps(delegation, review.Code, review.Control.Spent)))
            result = result with { Evidence = false, ReasonCode = "evidence_missing" };
        if (ReferenceEquals(_skyReview, review))
        {
            if (uncertain || !result.Evidence && result.Delivery != "rejected") EndSkyReview("unknown");
            else if (result.Delivery == "partial") EndSkyReview("partial");
            else if (!current) EndSkyReview("revoked");
        }
        Changed("control.live", c.Operation.ToString("N"));
        return new(id, Position, LiveResult: result);
    }
}
