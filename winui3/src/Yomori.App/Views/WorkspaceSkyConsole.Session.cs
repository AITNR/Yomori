using Yomori.Services;

namespace Yomori;

// One instance per binding. Delayed events must never switch to a newer control.
internal sealed class WorkspaceSkyConsoleSession : IDisposable
{
    internal enum MicAction { None, Open, Close, Cancel }

    private readonly SkyRunControl _control;
    private readonly Func<bool> _isCurrent;
    private readonly Action _stop;
    private readonly Action<Action> _dispatch;
    private readonly bool _local, _external;
    private bool _connected, _closed, _stopping, _submitting;
    private string? _pending;
    private int _revision, _submitted;
    private string? _notice;
    private long _noticeUntil;

    internal WorkspaceSkyConsoleSession(SkyRunControl control, Func<bool> isCurrent, Action stop,
        bool external, Action<Action> dispatch)
    {
        _control = control;
        _isCurrent = isCurrent;
        _stop = stop;
        _dispatch = dispatch;
        _external = external;
        _local = !external && control.LocalConsole;
        _connected = control.Connected;
        if (_external) Silence();
        control.Changed += Changed;
        if (_local) control.InstructionStatus += Receipt;
    }

    internal event Action? Updated;
    internal string Draft { get; private set; } = "";
    internal bool Composing { get; private set; }
    internal bool CanEdit => _local && !_closed && _isCurrent();
    internal bool CanStop => !_closed;
    // The person at the viewer may interrupt either kind of share. An external
    // binding still has no local text or microphone permission.
    internal bool CanPause => (_local || _external) && !_closed && _isCurrent() &&
        _control is { Connected: true, Paused: false, MediaReady: true, WaitingForFrame: false, WaitingAfterRelease: false };
    internal bool Preparing => !_connected && !_closed;
    private bool Live => CanEdit && _control.Connected && !_control.Paused;
    private bool Ready => Live && !_control.WaitingForFrame && !_control.ClosingRound;
    internal bool CanSend => Ready && !_control.Sending && _pending == null && !Composing &&
        Draft.Length <= 800 && !string.IsNullOrWhiteSpace(Draft) && !Draft.Any(char.IsControl);

    // A staged microphone may already be preparing on a non-interactive control.
    // Permit cancelling it, but only a local console can initiate capture here.
    internal MicAction Microphone => _closed || _external || !_isCurrent() || !_control.Connected || _control.Paused ? MicAction.None :
        _control.PreparingMic ? MicAction.Cancel : _control.Voice.Enabled ? MicAction.Close :
        Ready && _control.VoiceAllowed && !_control.VoiceFailure ? MicAction.Open : MicAction.None;

    internal string Status => _stopping ? "正在停止…" : _control.Paused ? "正在撤回共享和输入权限…" : _closed ? "连接已结束" :
        _external ? "外部委派 · 文字和麦克风已禁用" : Preparing ? "正在准备连接…" :
        _control.PreparingMic ? "正在准备麦克风" : _control.Voice.Enabled ? _control.Voice.Status :
        !_local ? "当前会话不接受本地指令" :
        _control.WaitingForFrame ? "等待新画面" : _control.ClosingRound ? "本轮收尾中" :
        _control.HasInstruction ? "文字已排队，等待画面" : _control.Sending ? "正在发送文字…" :
        _control.CurrentMicNotice ?? (Environment.TickCount64 < _noticeUntil ? _notice : null) ??
        _control.Progress ?? (!_control.VoiceAllowed || _control.VoiceFailure ? "麦克风不可用，可发送文字" : "已连接 · 麦克风已关闭");

    // Disconnect does not raise Changed. Check the live identity again on every user action.
    private bool Check()
    {
        if (_closed) return false;
        if (!_isCurrent() || _control.Paused || _connected && !_control.Connected)
        {
            Dispose();
            return false;
        }
        _connected |= _control.Connected;
        return true;
    }

    internal void Refresh()
    {
        Check();
        Updated?.Invoke();
    }

    private void Changed() => _dispatch(Refresh);

    internal void Edit(string draft, bool composing)
    {
        if (!CanEdit || Draft == draft && Composing == composing || !Check()) return;
        Draft = draft;
        Composing = composing;
        ++_revision;
        // Editing while waiting for a usable video frame revokes this unsent draft.
        if (_pending != null && _control.HasInstruction) _control.DiscardQueued();
        Refresh();
    }

    internal bool Submit()
    {
        if (!Check() || !CanSend) return false;
        _submitting = true;
        try { return _control.SubmitLocal(Draft.Trim()); }
        finally { _submitting = false; Refresh(); }
    }

    private void Receipt(string id, string phase)
    {
        // SubmitLocal raises queued synchronously. Only observe text submitted by this binding.
        if (phase == "queued" && _submitting)
        {
            _pending = id;
            _submitted = _revision;
            return;
        }
        _dispatch(() =>
        {
            if (_closed || id != _pending) return;
            if (phase is "sent" or "discarded" or "unknown")
            {
                _pending = null;
                if (phase == "sent" && _submitted == _revision && !Composing) Draft = "";
                _notice = phase switch
                {
                    "sent" => "文字已发送",
                    "discarded" => "文字未发送，已保留草稿",
                    _ => "发送结果未确认，不会自动重发"
                };
                _noticeUntil = Environment.TickCount64 + 3000;
            }
            Refresh();
        });
    }

    internal bool ApplyMic(MicAction requested)
    {
        // A stale close click after an audio error must never become a request to open.
        if (!Check() || requested == MicAction.None || Microphone != requested) return false;
        if (requested == MicAction.Close)
        {
            _control.Voice.MuteByUser();
            _control.MicMessage("已静音 · 仍在共享");
        }
        else _control.ToggleMic(Environment.TickCount64);
        Refresh();
        return true;
    }

    internal bool Pause()
    {
        if (!Check() || !CanPause) return false;
        // Disconnect clears the draft, pending audio and command queue. Never
        // rebind this session when continuing, even on the same viewer.
        _control.Pause();
        Dispose();
        return true;
    }

    internal bool Stop()
    {
        if (!Check()) return false;
        _stopping = true;
        Dispose();
        // DiscardQueued may synchronously notify the owner and end the binding.
        if (_isCurrent()) _stop();
        return true;
    }

    private void Silence()
    {
        // PreparingMic transitions and ToggleMic are serialized on the UI thread.
        // Do not toggle an active device: it could already have muted after a capture error.
        if (_control.PreparingMic) _control.ToggleMic(Environment.TickCount64);
        if (_control.Voice.Enabled) _control.Voice.Mute();
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _control.Changed -= Changed;
        if (_local) _control.InstructionStatus -= Receipt;
        Silence();
        if (_pending != null && _control.HasInstruction) _control.DiscardQueued();
        Draft = "";
        Composing = false;
        _pending = null;
    }
}

// One local gesture can release one wait. A static picture or a stalled UI is
// insufficient. The new media peer must still publish its own first frame.
internal sealed class WorkspaceSkyResume(SkyRunControl control, Func<bool> current, Func<long> frames)
{
    private long _frames = frames();
    private long? _sample, _fresh;

    internal bool CanResume(long now)
    {
        if (!control.CanResume || !current()) return false;
        var next = frames();
        if (_sample is not long previous || now - previous is < 0 or >= 1500 || next < _frames) _fresh = null;
        else if (next > _frames) _fresh = now;
        _frames = next;
        _sample = now;
        return _fresh is long fresh && now - fresh is >= 0 and < 1500;
    }

    internal bool Resume(long now)
    {
        if (!CanResume(now)) return false;
        control.Resume();
        return true;
    }
}
