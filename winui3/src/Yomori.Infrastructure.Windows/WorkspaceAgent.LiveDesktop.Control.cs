using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    private sealed partial class DesktopStream
    {
        internal async Task<LiveOutcome> ControlAsync(ControlLiveRequest request, Func<bool> approved, CancellationToken cancel)
        {
            if (LiveWindowBatch.Read(request.Commands, request.Width, request.Height, request.Relative) is not { } batch ||
                cancel.IsCancellationRequested || !Valid() || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return DesktopRejected;
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel, stop.Token);
                lifetime.CancelAfter(TimeSpan.FromSeconds(20));
                var token = lifetime.Token;
                bool Live() => !token.IsCancellationRequested && Valid() && agent.Readiness(generation) == "ready" && approved();
                var progress = new AgentWriteProgress(() => { });
                string delivery = "rejected";
                bool released = true;
                int completed = 0;
                long release = 0, evidence = 0;
                Task<long>? proof = null;
                try
                {
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (!Live() || _last is not { } last || Binding is not { } binding ||
                            _history.Focus(request.Sequence, request.CapturedAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                is not { } focus || last.WindowBinding != focus) return DesktopRejected;
                        bool Writable() => Live() && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - request.CapturedAtMs is >= 0 and < 1500;
                        var scene = new McpCallFrame { Op = "window_input", Text = UnifiedInputSession.Capability,
                            WindowInput = new() { Action = "sky_scene", ControlSource = binding, Binding = focus, FrameSeq = last.FrameSeq } };
                        var pointer = await agent._server.WindowInputAsync(generation, scene, token, Writable).ConfigureAwait(false);
                        if (!CleanWindowReply(scene, pointer) || !DesktopFrameHistory.MatchesScene(pointer.Data,
                                last.Width, last.Height, batch) || !Writable()) return DesktopRejected;
                        // r5 has no per-call timeout. Bound both opening and executing with
                        // the request lifetime, and retire the source on a cancelled serial.
                        using var retire = token.Register(stop.Cancel);
                        if (_owner == null)
                        {
                            // Rust grants a single-use ticket for this sky3:live source. Keep its r5 owner
                            // for subsequent serials and end it before closing the monitor.
                            _owner = new(agent._server, generation, epoch, "sky-monitor", binding, stop.Token) { LocalConsole = true, StrictWindowReceipts = true };
                            try
                            {
                                if (!await _owner.OpenAsync().ConfigureAwait(false)) throw new InvalidOperationException();
                            }
                            catch
                            {
                                stop.Cancel();
                                // EndAsync runs during teardown even after a lost open reply.
                                // Do not assert release until the original owner acknowledges it.
                                return new("unknown", false, false, 0, 0, 0);
                            }
                        }
                        if (!_owner.Current)
                        {
                            stop.Cancel();
                            return new("unknown", false, false, 0, 0, 0);
                        }
                        if (!Writable()) return DesktopRejected;
                        long dispatched = WindowTicks();
                        _history.Consume();
                        var pending = _owner.ExecuteAsync(batch.Payload, batch.Costs.Length, focus, request.Width, request.Height,
                            last.Width, last.Height, batch.Relative, batch.Costs.Sum(), progress: progress, voiceCurrent: () => progress.Started ? Live() : Writable());
                        while (!pending.IsCompleted && await Task.WhenAny(pending, Task.Delay(50, token)).ConfigureAwait(false) != pending)
                        {
                            if (!Live() || !_owner.Current) { stop.Cancel(); break; }
                        }
                        var (report, error) = await pending.ConfigureAwait(false);
                        if (!_owner.Current || token.IsCancellationRequested) throw new InvalidOperationException();
                        if (report == null)
                        {
                            if (progress.Started && error is not ("INPUT_NOT_DISPATCHED" or "INPUT_NOT_SENT" or "VOICE_RETIRED"))
                                throw new InvalidOperationException();
                            return DesktopRejected;
                        }
                        int prefix = report.MatchedPrefix(batch.Costs);
                        if (!progress.Flushed || prefix < 0 || report.Held != 0 || report.Ticks <= _ticks ||
                            report.Ticks < dispatched || report.Ticks > WindowTicks()) throw new InvalidOperationException();
                        release = report.Ticks;
                        completed = Math.Min(prefix, batch.Requested);
                        delivery = report.Attempted ? "unknown" : prefix == batch.Costs.Length ? "delivered" : prefix == 0 ? "rejected" : "partial";
                        if (delivery is "delivered" or "partial") proof = _proof.Arm(focus, release);
                        else if (delivery == "unknown") stop.Cancel();
                    }
                    finally { _gate.Release(); }
                    // Waiting must never hold the producer gate or depend on a reader borrowing the next frame.
                    if (proof != null)
                    {
                        evidence = await DesktopEvidence.WaitAsync(proof, TimeSpan.FromMilliseconds(1500), token).ConfigureAwait(false);
                        if (!Live() || _owner?.Current != true) evidence = 0;
                    }
                }
                catch (Exception error)
                {
                    if ((progress.Started || stop.IsCancellationRequested && _owner != null) && release == 0)
                    {
                        delivery = "unknown";
                        released = false;
                        stop.Cancel();
                    }
                    evidence = 0;
                    FailureLog.Write("workspace.live-desktop", code: error.HResult, localOnly: true);
                }
                return new(delivery, released, evidence > release && release > 0, completed, release, evidence);
            }
            catch (ObjectDisposedException) { return DesktopRejected; }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }
}
