using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private WorkspaceAgent.VideoPipe? _videoPipe;
    private TaskCompletionSource? _videoOpening;
    private Task? _videoDrain;
    private bool VideoAvailable() => _videoDrain == null || _videoDrain.IsCompletedSuccessfully;
    private async Task<Reply> OpenLocalLiveAsync(Guid id, Command c, int peer, CancellationToken ct)
    {
        Reply Denied() => Failure(id, "denied", "sky", "实时画面确认已过期或不匹配。", "请在原直传窗口重新核对目标和控制模式。");
        ExpireSkyReview();
        if (_skyReview is not { LocalLive: true, Approved: false, Viewer: { } viewer } review ||
            peer != review.Peer || viewer.Version != _config.Version || ct.IsCancellationRequested ||
            c != new Command("sky-live-open", Name: c.Name, Enabled: true, Target: review.Code.ToString("N"),
                Channel: viewer.Channel, Instance: viewer.Instance, Lease: viewer.Lease, Binding: viewer.Binding,
                ViewerWindow: viewer.ViewerWindow, Version: viewer.Version, Child: review.Delegated ? c.Child : null) ||
            !WorkspaceDelegation.TryConfirmation(c.Name, AllowInput, _config.SkyPreferences.Control, out var mode))
            return Denied();
        if (review.Delegated && (!MayDelegate || !Guid.TryParseExact(c.Child, "N", out var op) ||
            c.Child != op.ToString("N") || !_delegation.Approve(op, review.Code, mode))) return Denied();
        var approved = _skyReview = review with { Approved = true, Started = Environment.TickCount64, ControlMode = mode };
        // A long confirmation dialog must not count as a missed live heartbeat.
        approved.BeginContact();
        var (_, failed) = await VideoStatusAsync(approved, ct);
        if (!failed && ReferenceEquals(_skyReview, approved) && _videoPipe is { } pipe)
        {
            try { return new(id, Position, LivePipe: pipe.LocalReader()); }
            catch (InvalidOperationException) { }
        }
        if (ReferenceEquals(_skyReview, approved)) EndSkyReview("revoked");
        return Denied();
    }
    private Task? StopVideoPipe()
    {
        var pipe = _videoPipe;
        _videoPipe = null;
        pipe?.Stop();
        return _videoDrain = pipe?.Completion ?? _videoOpening?.Task;
    }
    private static object VideoReceipt(SkyReceipt receipt) => new
    {
        stream = receipt.Code.ToString("N"),
        closed = receipt.VideoDrain == null || receipt.VideoDrain.IsCompletedSuccessfully,
        phase = receipt.VideoDrain switch
        {
            { IsCompleted: false } => "closing",
            { IsCompletedSuccessfully: false } => "release_unknown",
            _ => receipt.Phase
        }
    };

    // Called under the host gate. The reader can learn the pipe secret only after a
    // separate local approval. An opening that loses its review must retire before reuse.
    private async Task<(object, bool)> VideoStatusAsync(SkyReview review, CancellationToken ct)
    {
        static (object, bool) Denied() => (new { error = "unavailable" }, true);
        if (!review.Approved) return (SkyStatus(review), false);
        var stream = review.Code.ToString("N");
        if (_videoPipe != null) return (_videoPipe.Status(stream), false);
        if (_videoOpening != null) return (new { stream, phase = "opening" }, false);
        if (review is not { Viewer: { } viewer, Generation: { } generation, View: { Width: > 0, Height: > 0 } target } ||
            string.IsNullOrWhiteSpace(target.Program) ||
            (review.Desktop ? !review.LocalLive || review.Reference != null || target.Program != "Yomori.SessionDesktop"
                : string.IsNullOrWhiteSpace(review.Reference) ||
                    string.Equals(target.Program.Trim(), "Yomori.SessionDesktop", StringComparison.OrdinalIgnoreCase)) ||
            _agent?.All.SingleOrDefault(a => a.Channel == viewer.Channel) is not { } agent ||
            !_gpu.TryGetValue(viewer.Channel!, out var gpu) || gpu.ActiveAdapter == 0 ||
            !_inspecting.Add(viewer.Instance)) return Denied();
        var adapter = review.LiveAdapter;
        var fps = review.LocalLive ? 30 : review.Video?.Fps ?? 0;
        var opening = _videoOpening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Current() => ReferenceEquals(Volatile.Read(ref _skyReview), review) &&
            Environment.TickCount64 - review.Started >= 0 && Environment.TickCount64 - review.Started < review.Lifetime &&
            !review.ContactLost() && !ShuttingDown &&
            (review.LocalLive || review.Tool == "workspace_video" && review.Video?.Version == _config.Version &&
                McpMode != "off" && SkyConfigured && gpu.View is { Phase: "stream", Sequence: > 0, Error: null }) &&
            (review.ControlMode == null || AllowInput && _config.SkyPreferences.Control) &&
            (!review.Delegated || SkyConfigured && McpMode == "write" && _delegation.Running(review.Code)) &&
            !gpu.Retiring && gpu.Lease == viewer.Lease && gpu.ActiveAdapter == adapter && gpu.View.Binding == viewer.Binding &&
            ManualInput.Focused(viewer.ViewerWindow ?? 0, review.Peer);
        WorkspaceAgent.VideoPipe? opened = null;
        _gate.Release();
        try
        {
            var remaining = (int)(review.Lifetime - (Environment.TickCount64 - review.Started));
            if (review.Delegated) remaining = Math.Min(remaining, _delegation.RemainingMilliseconds(review.Code));
            // An expired offer must follow the normal opening cleanup without contacting the agent.
            if (remaining > 0 && Current())
            {
                opened = review.Desktop
                    ? await agent.OpenDesktopVideoAsync(review.ReaderPid, review.ReaderStarted, generation, adapter, target,
                        Current, remaining, ct)
                    : await agent.OpenVideoAsync(review.ReaderPid, review.ReaderStarted, generation, adapter, target,
                        review.Reference!, Current, remaining, fps, ct);
            }
        }
        catch (WorkspaceAgent.VideoReleaseException error)
        {
            opening.TrySetCanceled();
            Yomori.Services.FailureLog.Write("workspace.video-release-unknown", code: error.HResult, localOnly: true);
        }
        catch (Exception ex) { Yomori.Services.FailureLog.Write("workspace.video-open", code: ex.HResult, localOnly: true); }
        finally
        {
            await _gate.WaitAsync();
            _inspecting.Remove(viewer.Instance);
        }
        ExpireSkyReview();
        if (opened != null && !opened.Ended && !ct.IsCancellationRequested && Current())
        {
            _videoOpening = null;
            _videoPipe = opened;
            opening.TrySetResult();
            return (opened.Status(stream), false);
        }
        if (ReferenceEquals(_skyReview, review))
        {
            _videoPipe = opened;
            EndSkyReview("revoked");
        }
        _videoOpening = null;
        if (opened == null) opening.TrySetResult();
        else
        {
            opened.Stop();
            _ = opened.Completion.ContinueWith(done =>
            {
                if (done.IsCompletedSuccessfully) opening.TrySetResult();
                else opening.TrySetCanceled();
            }, TaskScheduler.Default);
        }
        return Denied();
    }
}
