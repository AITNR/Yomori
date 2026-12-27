using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

internal sealed class BoundControlExecutor(WindowGpuCapture slot, InputPolicy policy, Action check) : IControlExecutor
{
    private readonly InputModeResolver _mode = new(policy);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<int> _issued = [];
    private int _code;
    private long _issuedAt, _sentAt, _transitionAt;
    private bool _pending;
    private byte[]? _before;
    private ControlAction? _turn;
    internal readonly byte[] Luma = new byte[256];
    internal int Confirmed { get; private set; }
    internal bool AwaitingMotion => _turn != null;
    internal bool Resumable => !_pending && _turn == null && Confirmed < 5;
    internal string Strategy => policy.Strategy;
    internal void Reset() { _mode.Reset(); _code = 0; _transitionAt = 0; }

    internal bool HasScene => _mode.Stable && _code != 0 && _sentAt != 0 && Environment.TickCount64 - _issuedAt < 4500;
    internal void RotateProof() { _code = 0; _sentAt = 0; }
    internal bool CurrentScene(SkydiveCommands.Ready command) => HasScene && command.Received >= _sentAt;
    internal bool FinishLabel(SkydiveCommands commands, SkydiveCommands.Ready command) => CurrentScene(command) &&
        commands.AcceptFinishLabel(command, _code.ToString(CultureInfo.InvariantCulture), _mode.Epoch);
    internal bool Finish(SkydiveCommands commands, SkydiveCommands.Ready command) => CurrentScene(command) &&
        commands.ConsumeFinish(command, _code.ToString(CultureInfo.InvariantCulture), _mode.Epoch);
    internal bool RetiredLabel(SkydiveCommands.Ready command)
    {
        if (command.Kind != "label" || command.Body["text"]?.GetValue<string>() is not { Length: >= 6 } value) return false;
        return int.TryParse(value.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
            id != _code && _issued.Contains(id);
    }

    internal void EndRound()
    {
        if (_pending || _turn != null || FreeRdpChannelInput.HasPending) throw SkyReceipt.Invalid();
        Reset();
        Confirmed = 0;
    }

    // Invoked inside the serialized capture/encode operation, before committing this particular texture.
    internal int Stamp()
    {
        long now = Environment.TickCount64;
        _mode.Sample(slot.FrameSequence, slot.CursorMode);
        if (!_mode.Stable)
        {
            if (_transitionAt == 0) _transitionAt = now;
            if (now - _transitionAt >= 1800) throw new CodexFailure("无法确认菜单或视角模式，请人工接管。");
            return _code = 0;
        }
        _transitionAt = 0;
        if (_code == 0 || now - _issuedAt >= 4500)
        {
            do { _code = RandomNumberGenerator.GetInt32(100000, 1000000); } while (!_issued.Add(_code));
            _issuedAt = now;
            _sentAt = 0;
        }
        return _code;
    }

    internal void Sent()
    {
        if (_code != 0 && _sentAt == 0) _sentAt = Environment.TickCount64;
        if (_turn is { } turn && _before is { } before)
        {
            // A coarse motion sanity check, not a claim of achieved aim or application consumption.
            if (!CameraFeedback.Consistent(before, Luma, turn.X, turn.Y))
                throw new CodexFailure("无法确认视角变化方向，已停止，请人工核对。");
            _turn = null;
            _before = null;
        }
    }

    internal ControlAction? Parse(SkydiveCommands commands, SkydiveCommands.Ready command, int width, int height)
    {
        if (_code == 0 || _sentAt == 0 || command.Received < _sentAt || Environment.TickCount64 - _issuedAt >= 4500 ||
            !_seen.Add(command.Id) || !Resumable) throw SkydiveCommands.Invalid();
        return commands.Interpret(command, _code.ToString(CultureInfo.InvariantCulture), _mode, policy,
            slot.FrameSequence, width, height, slot.ClientWidth, slot.ClientHeight);
    }

    public async Task<ControlReceipt> ExecuteAsync(ControlAction action, CancellationToken ct)
    {
        check();
        ct.ThrowIfCancellationRequested();
        if (!Resumable || !_mode.Stable || action.Mode != _mode.Mode || action.Epoch != _mode.Epoch ||
            slot.FrameSequence != action.Frame || _code == 0 || Environment.TickCount64 - _issuedAt >= 4500) throw SkydiveCommands.Invalid();
        _code = 0;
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
            Confirmed++;
            if (action.Kind == "relative") { _before = Luma.ToArray(); _turn = action; }
            return new(sequence, released, slot.FrameSequence);
        }
        finally
        {
            if (_pending)
            {
                // A release acknowledgement alone cannot establish the outcome of an attempted step.
                bool released = await slot.AbortAsync(origin, lease);
                if (released && !attempted) FreeRdpChannelInput.CompleteMarker();
                if (!released) FailureLog.Write("sky.release-unconfirmed", code: (int)CodexIssue.Cleanup,
                    level: FailureLog.Level.Warning, localOnly: true);
            }
        }
    }
}
