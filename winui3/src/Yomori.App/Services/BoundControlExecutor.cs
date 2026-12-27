using System.Text.Json;

namespace Yomori.Services;

internal sealed class BoundControlExecutor(WindowGpuCapture slot, InputPolicy policy, Action check) : IControlExecutor
{
    private readonly InputModeResolver _mode = new(policy);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private long _sentAt;
    private long _sceneSince;
    private long _sceneEpoch;
    private bool _pending;
    private byte[]? _before;
    private ControlAction? _turn;
    internal readonly byte[] Luma = new byte[256];
    internal int Confirmed { get; private set; }
    internal bool AwaitingMotion => _turn != null;
    internal bool Resumable => !_pending && _turn == null && Confirmed < 5;
    internal string Strategy => policy.Strategy;
    internal void Reset() { _mode.Reset(); _sentAt = _sceneSince = 0; }
    internal bool HasScene => _mode.Stable && _sentAt != 0 && Environment.TickCount64 - _sentAt is >= 0 and < 1500;
    private long _lastDispatch;
    private long _lastGroup;

    internal void EndRound()
    {
        if (_pending || _turn != null || FreeRdpChannelInput.HasPending) throw SkyReceipt.Invalid();
        Reset();
        Confirmed = 0;
    }

    // Keep the frame, mode and target local. No challenge is painted on ordinary video.
    internal void Sent()
    {
        if (slot.ForegroundChanged)
        {
            Reset();
            // Never compare an in-flight camera turn against another window's pixels.
            if (_turn != null) throw new CodexFailure("前台已切换，无法核对原窗口的视角变化，已停止。", CodexIssue.Target);
        }
        _mode.Sample(slot.FrameSequence, slot.CursorMode);
        _sentAt = Environment.TickCount64;
        if (!_mode.Stable || _sceneEpoch != _mode.Epoch || _sceneSince == 0)
        {
            _sceneSince = _sentAt;
            _sceneEpoch = _mode.Epoch;
        }
        if (_turn is { } turn && _before is { } before)
        {
            // A coarse motion sanity check, not a claim of achieved aim or application consumption.
            if (!CameraFeedback.Consistent(before, Luma, turn.X, turn.Y))
                throw new CodexFailure("无法确认视角变化方向，已停止，请人工核对。");
            _turn = null;
            _before = null;
        }
    }

    internal ControlAction Parse(SkyCommandGroup batch, SkydiveCommands.Ready command, int width, int height)
    {
        if (!_seen.Add(command.Id) || _pending || AwaitingMotion) throw SkydiveCommands.Invalid();
        if (!HasScene || command.Received < _sceneSince || batch.Scene.HasValue && batch.Scene != _sceneEpoch)
            throw new SkyRefusal(SkyDeny.Mode);
        if (batch.Number != _lastGroup && command.Received <= _lastDispatch) throw new SkyRefusal(SkyDeny.Stale);
        batch.Scene ??= _sceneEpoch;
        _lastGroup = batch.Number;
        return SkydiveCommands.Project(command, _mode, policy, slot.FrameSequence, width, height,
            slot.ClientWidth, slot.ClientHeight, slot.Pointer, 5 - Confirmed);
    }

    public Task<ControlReceipt> ExecuteAsync(ControlAction action, CancellationToken ct) =>
        ExecuteCheckedAsync(action, static () => true, ct);

    internal async Task<ControlReceipt> ExecuteCheckedAsync(ControlAction action, Func<bool> authorized, CancellationToken ct)
    {
        check();
        ct.ThrowIfCancellationRequested();
        if (!Resumable || !HasScene || action.Mode != _mode.Mode || action.Epoch != _mode.Epoch ||
            slot.FrameSequence != action.Frame || action.Received < _sceneSince) throw SkydiveCommands.Invalid();
        if (Environment.TickCount64 - action.Received is < 0 or >= 3000) throw new SkyRefusal(SkyDeny.Stale);
        if (action.Cost is < 1 or > 5 || action.Cost > 5 - Confirmed) throw new SkyRefusal(SkyDeny.Budget);
        _sentAt = 0;
        var target = slot.Window.Target;
        string origin = Guid.NewGuid().ToString("N")[..12];
        string? lease = null;
        bool attempted = false;
        FreeRdpChannelInput.Reserve(target.WindowsSession);
        _pending = true;
        try
        {
            lease = (await slot.ControlAsync("acquire", null, null, ct, origin)).Data;
            if (string.IsNullOrWhiteSpace(lease)) throw SkyReceipt.Invalid();
            check();
            ct.ThrowIfCancellationRequested();
            bool superseded = !authorized();
            if (superseded || Environment.TickCount64 - action.Received is < 0 or >= 3000)
            {
                if ((await slot.ControlAsync("sky_drop_empty", lease, null, ct, origin)).Data != "unused") throw SkyReceipt.Invalid();
                FreeRdpChannelInput.CompleteMarker();
                _pending = false;
                throw new SkyRefusal(superseded ? SkyDeny.Superseded : SkyDeny.Stale);
            }
            attempted = true;
            var reply = await slot.ControlAsync("sky_step", lease, action, ct);
            using var data = JsonDocument.Parse(reply.Data);
            var sequence = data.RootElement.GetProperty("input_sequence").GetInt64();
            var released = data.RootElement.GetProperty("released_at_100ns").GetInt64();
            check();
            await Task.Run(() => slot.ReadAsync(ct, lease, sequence), ct);
            if (slot.FrameSequence <= action.Frame || (await slot.ControlAsync("sky_end", lease, null, ct)).Data != "released")
                throw SkyReceipt.Invalid();
            FreeRdpChannelInput.CompleteMarker();
            _pending = false;
            _lastDispatch = Environment.TickCount64;
            Confirmed += action.Cost;
            if (action.Kind == "relative") { _before = Luma.ToArray(); _turn = action; }
            return new(sequence, released, slot.FrameSequence);
        }
        finally
        {
            if (_pending)
            {
                // A release acknowledgement alone cannot establish the outcome of an attempted step.
                bool released = await slot.AbortAsync(origin, lease);
                if (released && !attempted) { FreeRdpChannelInput.CompleteMarker(); _pending = false; }
                if (!released) FailureLog.Write("sky.release-unconfirmed", code: (int)CodexIssue.Cleanup,
                    level: FailureLog.Level.Warning, localOnly: true);
            }
        }
    }
}
