using System.Text;
using Yomori.Models;

namespace Yomori.Services;

// Paired test windows only. It cannot be constructed from a model response.
internal sealed class FreeRdpChannelInput
{
    private readonly WindowGpuCapture _slot;
    private readonly CodexTarget _target;
    private readonly CodexObservationGuard _grant;
    private readonly RdpEmbeddedClient.SkyDesktop _desktop;
    private readonly SkyReceipt _initial;
    private readonly int _cx, _cy;
    private readonly SkyTestRun _run;
    private static readonly string Marker = Path.Combine(AppPaths.BaseDir, ".sky-test-pending");
    internal static bool HasPending => File.Exists(Marker);
    internal const string UncertainMessage = "上次输入结果未确认。请人工检查并注销原副会话，再重新选窗预览；仅断开或重连无效。";

    private static readonly object MarkerGate = new();
    internal static bool CheckRecovery()
    {
        lock (MarkerGate)
        {
            if (!HasPending) return true;
            CodexObservationGuard.Target? pending = null;
            try
            {
                if (new FileInfo(Marker).Length != 96) return false;
                var data = File.ReadAllText(Marker);
                if (!SkyPendingMarker.Valid(data)) return false;
                var sessions = RdpSessionService.EnumerateSessions(out var complete);
                var original = sessions.FirstOrDefault(s => SkyPendingMarker.Matches(data, s.Id));
                if (original != null)
                {
                    if (original.Id is > 0 and <= int.MaxValue && !string.IsNullOrWhiteSpace(original.UserName))
                        pending = new("", original.UserName, (int)original.Id);
                    return false;
                }
                if (!SkyPendingMarker.CanRecover(data, complete, sessions.Select(s => s.Id).ToArray())) return false;
                bool retired = SkyPendingMarker.Retire(Marker, data) && !HasPending;
                FailureLog.Write("sky.pending-recovery", code: retired ? 1 : 0, localOnly: true,
                    level: retired ? FailureLog.Level.Info : FailureLog.Level.Warning);
                return retired;
            }
            catch (Exception ex)
            {
                FailureLog.Write("sky.pending-check", code: ex.HResult, level: FailureLog.Level.Warning);
                return false;
            }
            finally
            {
                if (HasPending) CodexObservationGuard.RestoreUnconfirmed(pending);
            }
        }
    }

    private string? _probeMarker;
    private void Reserve() => _probeMarker = Reserve(_target.WindowsSession);
    private void FinishProbe()
    {
        if (_probeMarker == null || !CompleteMarker(_probeMarker)) throw SkyReceipt.Invalid();
        _probeMarker = null;
    }
    internal static bool CompleteMarker(string expected, string? correlation = null)
    {
        lock (MarkerGate)
        {
            int stage = 0;
            try
            {
                if (SkyPendingMarker.Retire(Marker, expected, out stage))
                {
                    if (!HasPending) return true;
                    stage = 7;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("sky.marker-io", correlation: correlation, code: stage,
                    localOnly: true, level: FailureLog.Level.Warning);
                return false;
            }
            FailureLog.Write("sky.marker-retire", correlation: correlation, code: stage,
                localOnly: true, level: FailureLog.Level.Warning);
            return false;
        }
    }
    internal static string Reserve(int windowsSession)
    {
        lock (MarkerGate)
        {
            string data = SkyPendingMarker.Create(windowsSession);
            var temporary = Marker + "." + data[..32];
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(Encoding.ASCII.GetBytes(data));
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, Marker);
                return data;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    internal FreeRdpChannelInput(WindowGpuCapture slot, CodexObservationGuard grant, CodexFrame frame, SkyReceipt initial)
    {
        _slot = slot;
        _grant = grant;
        _target = slot.Window.Target;
        _desktop = _target.Client.ProbeDesktop ?? throw SkyReceipt.Invalid();
        _initial = initial;
        _cx = frame.ClientWidth / 2;
        _cy = frame.ClientHeight / 2;
        frame.RequireFresh();
        if (!slot.IsTestWindow || _desktop.Session != _target.NativeSession || initial.Width != _desktop.Width ||
            initial.Height != _desktop.Height || !initial.Complete(0, _cx, _cy) || !WindowGpuCapture.MatchesProbe(frame, 0))
            throw SkyReceipt.Invalid();
        _run = new(initial, _cx, _cy);
    }

    internal int Confirmed => _run.Confirmed;
    internal bool Resumable => _run.Resumable;
    internal bool Challenge => _initial.State.Pattern != null;

    internal async Task<string> VerifyDriveFrameAsync(CodexFrame frame, CancellationToken ct)
    {
        frame.RequireFresh();
        if (!WindowGpuCapture.MatchesProbe(frame, Confirmed)) throw SkyReceipt.Invalid();
        return await VerifyLiveTargetAsync(ct);
    }

    internal async Task<string> VerifyLiveTargetAsync(CancellationToken ct)
    {
        var receipt = await Task.Run(() => _slot.CheckProbeAsync(ct), ct);
        receipt.SameTarget(_initial);
        if (!ReferenceEquals(_target.Client.ProbeDesktop, _desktop) || !receipt.Complete(Confirmed, _cx, _cy) ||
            receipt.State.Proof is not { Length: 6 } code) throw SkyReceipt.Invalid();
        return code;
    }

    internal async Task RunAsync(bool single, Action validate, Func<CodexFrame, CancellationToken, Task> show,
        Action<string> status, CancellationToken stop, SkyStep? requested = null, CodexFrame? observation = null)
    {
        if (requested.HasValue != (observation != null)) throw SkyReceipt.Invalid();
        var client = _target.Client;
        void Verify()
        {
            stop.ThrowIfCancellationRequested();
            _grant.Token.ThrowIfCancellationRequested();
            validate();
            if (!_target.Current || !ReferenceEquals(client.ProbeDesktop, _desktop)) throw SkyReceipt.Invalid();
        }
        async Task<SkyReceipt> Inspect(int index, CancellationToken token)
        {
            // A submitted action may finish after Stop. Only local evidence may be read at that point.
            if (!_run.Pending)
            {
                Verify();
                if (index > 0 && !requested.HasValue) await Task.Delay(600, token);
                Verify();
            }
            while (true)
            {
                if (_run.Pending) await Task.Delay(65, token);
                var frame = await Task.Run(() => _slot.ReadAsync(token), token);
                frame.RequireFresh();
                var receipt = await Task.Run(() => _slot.CheckProbeAsync(token), token);
                receipt.SameTarget(_initial);
                if (!ReferenceEquals(client.ProbeDesktop, _desktop)) throw SkyReceipt.Invalid();
                if (receipt.Complete(index, _cx, _cy) && WindowGpuCapture.MatchesProbe(frame, index))
                {
                    if (!requested.HasValue && !stop.IsCancellationRequested && !_grant.Token.IsCancellationRequested && _run.Pending)
                        await show(frame, stop);
                    return receipt;
                }
                if (!_run.Pending) throw SkyReceipt.Invalid();
            }
        }
        void Submit(SkyStep step, SkyReceipt r, bool move)
        {
            Verify();
            observation?.RequireFresh();
            if (!move && step != SkyStep.Right && !r.AtPoint) throw SkyReceipt.Invalid();
            var key = RdpInputMapper.MapKey(0, true, 0x27);
            bool attempted = false;
            Reserve();
            try
            {
                Verify();
                observation?.RequireFresh();
                bool accepted = client.SubmitProbe(this, _desktop, stop, session =>
                {
                    if (Environment.TickCount64 - r.Started >= 500 || _grant.Token.IsCancellationRequested) return false;
                    attempted = true;
                    return SkyWire.Enqueue(step, move,
                        flags => RdpNativeInterop.ycn_rdp_send_mouse(session, flags, checked((ushort)r.X), checked((ushort)r.Y)) == 0,
                        down => RdpNativeInterop.ycn_rdp_send_key(session, down ? 1 : 0, key.Extended ? 1 : 0, key.ScanCode) == 0);
                });
                if (!accepted) throw SkyReceipt.Invalid();
            }
            finally { if (!attempted) FinishProbe(); }
        }
        Verify();
        if (HasPending || !client.BeginProbe(this, _desktop)) throw SkyReceipt.Invalid();
        try
        {
            if (requested is SkyStep action)
                await _run.DriveOnceAsync(action, Inspect, Submit, FinishProbe, status, stop);
            else await _run.RunAsync(single, Inspect, Submit, FinishProbe, status, stop);
        }
        finally { client.EndProbe(this); }
    }
}
