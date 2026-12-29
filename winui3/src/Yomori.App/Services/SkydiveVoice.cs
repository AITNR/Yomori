using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Yomori.Services;

// These flags are metadata, never permission to record. A line input is always opt-in.
internal sealed record SkyAudioInput(string Id, string Name, int Flags)
{
    internal bool Communications => (Flags & 1) != 0;
    internal bool SystemDefault => (Flags & 2) != 0;
    internal bool Line => (Flags & 4) != 0;
    public override string ToString() => Name + (Line ? " · 声卡线路输入" : "") +
        (SystemDefault ? " · 系统默认" : "") + (Communications ? " · 通讯默认" : "");

    internal static SkyAudioInput? Select(SkyAudioInput[] devices, string remembered)
    {
        var matches = devices.Where(d => remembered.Length != 0 ? d.Id == remembered : d.Communications).Take(2).ToArray();
        return matches.Length == 1 && (remembered.Length != 0 || !matches[0].Line) ? matches[0] : null;
    }

    internal static bool Requested(bool external, bool open, bool prepared, bool preference) =>
        !external && (open || prepared && preference);
}

// A turn fences command timestamps, not the lifetime of an interactive session.
internal sealed class SkyConsoleRound(Func<long> clock)
{
    private long _published;
    internal bool Active { get; private set; }
    internal bool HasText { get; private set; }
    internal void Start()
    {
        if (Active) return;
        Active = true;
        _published = long.MaxValue;
        HasText = false;
    }
    internal void Published(bool text, long? submitted = null)
    {
        if (!Active) throw new InvalidOperationException("指令已过期。");
        _published = submitted ?? clock();
        if (_published > clock()) throw new InvalidOperationException("指令提交时间异常。");
        HasText = text; // A newly opened mic cannot borrow a preceding typed grant.
    }
    internal bool Allows(long received) => Active && received > _published;
    internal void End() { Active = HasText = false; _published = long.MaxValue; }
}

// One control per explicitly authorized run. Each resume creates a new peer, never reuses queued actions.
internal sealed class SkyRunControl(string? deviceId)
{
    private CancellationTokenSource? _connection;
    private TaskCompletionSource? _resume;
    internal bool VoiceAllowed => !string.IsNullOrWhiteSpace(deviceId);
    internal bool LineInput { get; init; }
    internal bool LocalConsole { get; init; }
    internal bool MediaReady { get; set; }
    internal bool WaitingForFrame { get; private set; }
    internal bool WaitingAfterRelease { get; set; }
    internal bool StaticSharing { get; private set; }
    internal bool PreparingMic { get; private set; }
    private long _micRequested, _previousVideo;
    internal int MicRequests { get; private set; }
    internal int MicStarts { get; private set; }
    internal int MicStalls { get; private set; }
    internal string? MicNotice { get; private set; }
    private long _micNoticeUntil;
    internal string? CurrentMicNotice => Environment.TickCount64 < _micNoticeUntil ? MicNotice : null;
    internal void MicMessage(string? message)
    {
        MicNotice = message;
        _micNoticeUntil = message == null ? 0 : Environment.TickCount64 + 4000;
        Changed?.Invoke();
    }
    internal void MicError(int hr)
    {
        Voice.Mute();
        MicMessage(hr == unchecked((int)0x80070005) ? "录音权限被拒绝" : "录音设备不可用");
    }

    private long _boostUntil;
    private bool _initialConsidered;
    internal Func<bool>? InitialDraftCurrent { get; set; }
    internal Func<bool>? QueuedDraftCurrent { get; set; }
    internal string? Progress { get; private set; }
    internal void ShowProgress(string? step)
    {
        if (Progress == step) return;
        Progress = step;
        Changed?.Invoke();
    }
    internal void BoostFrames() => _boostUntil = Environment.TickCount64 + 2500;
    // Staged only in the controller. A resumed segment gets an empty TaskText and
    // cannot re-arm an instruction already considered by this authorization.
    internal bool BeginInitial(string text)
    {
        if (_initialConsidered || Connected || Paused || Sending || InstructionStatus == null ||
            text.Length is 0 or > 800 || text.Any(char.IsControl) || string.IsNullOrWhiteSpace(text) ||
            (LocalConsole ? InitialDraftCurrent?.Invoke() != true : VoiceAllowed)) return false;
        _initialConsidered = true;
        QueueText(text);
        return true;
    }
    private void QueueText(string text)
    {
        var id = Guid.NewGuid().ToString("N");
        _needFrame = true;
        _queued = (id, text);
        if (LocalConsole) InstructionStatus?.Invoke(id, "queued");
    }
    internal bool DraftCurrent => !LocalConsole || QueuedDraftCurrent?.Invoke() != false;
    private bool _needFrame;
    internal bool WantFastFrame()
    {
        bool request = _needFrame;
        _needFrame = false;
        return request || Environment.TickCount64 < _boostUntil || PreparingMic || Voice.Enabled;
    }
    internal void ToggleMic(long now)
    {
        if (PreparingMic || Voice.Enabled)
        {
            bool cancelled = PreparingMic;
            PreparingMic = false;
            if (LocalConsole) Voice.MuteByUser(); else Voice.Mute();
            MicMessage(cancelled ? "已取消开麦" : "已静音 · 仍在共享");
            return;
        }
        if (!Connected || !VoiceAllowed || Paused) return;
        if (LocalConsole)
        {
            MicRequests++;
            if (Voice.Enable() != 0) MicStarts++;
            MicMessage(null);
            BoostFrames();
            return;
        }
        if (!MediaReady || ClosingRound || WaitingForFrame || Sending) return;
        _micRequested = now;
        MicRequests++;
        MicNotice = null;
        _needFrame = true;
        BoostFrames();
        PreparingMic = true;
    }
    internal void CheckMic(long now)
    {
        if (LocalConsole) return;
        if (PreparingMic && now - _micRequested >= 2400 || !LocalConsole && Voice.Enabled && now - _previousVideo > 350)
        {
            PreparingMic = false;
            Voice.Mute();
            MicStalls++;
            MicMessage("画面刷新不足 · 已静音");
            Hint("画面刷新不足，麦克风已关闭。请使用文字或待画面恢复后再开麦。", false);
        }
    }
    internal void PublishedVideo(bool sampled, long now)
    {
        CheckMic(now);
        bool changed = StaticSharing != sampled || Voice.Suspended;
        StaticSharing = sampled;
        bool prepared = PreparingMic && _previousVideo > _micRequested && now - _previousVideo is >= 0 and <= 350;
        _previousVideo = now;
        Voice.VideoPublished();
        FrameReady();
        if (prepared && PreparingMic && Connected && !ClosingRound && !Paused)
        {
            PreparingMic = false;
            if (Voice.Enable() != 0) MicStarts++;
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }
    internal void WaitForFrame(bool keepUnsent = false)
    {
        if (WaitingForFrame) return;
        WaitingForFrame = true;
        if (!LocalConsole && (PreparingMic || Voice.Enabled)) MicStalls++;
        PreparingMic = StaticSharing = _needFrame = false;
        MediaReady = false;
        if (!LocalConsole) Voice.Disconnect();
        // Only an unsent start may survive a gap, never a correction or an in-flight write.
        if (!keepUnsent) DiscardQueued();
        Changed?.Invoke();
    }
    internal void FrameReady()
    {
        bool resume = WaitingForFrame;
        WaitingAfterRelease = WaitingForFrame = false;
        MediaReady = Sharing = true;
        if (!resume) return;
        if (Connected && VoiceAllowed && !LocalConsole) Voice.SetReady();
        Changed?.Invoke();
    }
    private long _hintUntil;
    private string? _hint;
    internal string? LiveHint => Connected && Environment.TickCount64 < _hintUntil ? _hint : null;
    internal void Hint(string text, bool ai = true)
    {
        if (!Connected) return;
        _hint = text.Length == 0 ? null : (ai ? "AI · " : "") + text;
        _hintUntil = Environment.TickCount64 + 12000;
        Changed?.Invoke();
    }
    internal bool HasInstruction => _queued != null;
    internal bool Sending => _queued != null || _sending != null;
    internal bool Sharing { get; set; }
    internal bool ClosingRound { get; private set; }
    internal void BeginClosing()
    {
        ClosingRound = true;
        if (!LocalConsole) { PreparingMic = false; DiscardQueued(); }
        Changed?.Invoke();
    }
    internal void Idle()
    {
        ClosingRound = false;
        Changed?.Invoke();
    }
    private string? _sending;
    internal bool SubmitLocal(string text)
    {
        if (!LocalConsole || !Connected || WaitingForFrame || Paused || ClosingRound || Sending || string.IsNullOrWhiteSpace(text) ||
            text.Length > 800 || text.Any(char.IsControl) || InstructionStatus == null) return false;
        MicNotice = null;
        QueueText(text);
        return true;
    }
    internal void Sent(string id)
    {
        if (_sending != id) return;
        _sending = null;
        BoostFrames();
        InstructionStatus?.Invoke(id, "sent");
    }
    internal string DeviceId => deviceId ?? throw new InvalidOperationException();
    internal bool Paused => _resume != null;
    internal bool CanResume { get; private set; }
    internal bool Connected { get; private set; }
    internal bool VoiceFailure { get; set; }
    internal SkyVoiceGate Voice { get; } = new();
    internal Action? Changed { get; set; }

    // Single UI-thread producer/consumer. No cross-segment queue and no retransmit.
    private (string Id, string Text)? _queued;
    internal Action<string, string>? InstructionStatus { get; set; }
    internal Action<int>? StepReleased { get; set; }
    internal bool Enqueue(string id, string text)
    {
        if (LocalConsole || !Connected || WaitingForFrame || Paused || VoiceAllowed || Sending || InstructionStatus == null ||
            !Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl)) return false;
        _needFrame = true;
        _queued = (id, text);
        return true;
    }
    internal (string Id, string Text)? TakeInstruction()
    {
        if (!Connected || !MediaReady || Paused || WaitingForFrame || ClosingRound || _sending != null) return null;
        var item = _queued;
        _queued = null;
        if (item.HasValue) _sending = item.Value.Id;
        return item;
    }

    internal void DiscardQueued()
    {
        var item = _queued;
        _queued = null;
        if (item.HasValue) InstructionStatus?.Invoke(item.Value.Id, "discarded");
    }

    internal void Pause()
    {
        if (Paused || !Connected) return;
        _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Disconnect();
        _connection?.Cancel();
        Changed?.Invoke();
    }
    internal void Resume()
    {
        if (!CanResume || _resume == null) return;
        CanResume = false;
        _resume.TrySetResult();
    }
    internal void Attach(CancellationTokenSource connection) => _connection = connection;
    internal void Ready()
    {
        if (Paused || _connection?.IsCancellationRequested != false) throw new OperationCanceledException();
        Connected = true;
        if (VoiceAllowed) { Voice.Interactive = LocalConsole; Voice.SetReady(); }
        Changed?.Invoke();
    }
    internal void Disconnect()
    {
        Connected = false;
        Progress = null;
        _boostUntil = 0;
        _hint = null;
        PreparingMic = StaticSharing = _needFrame = false;
        _previousVideo = 0;
        MicNotice = null;
        WaitingAfterRelease = WaitingForFrame = ClosingRound = MediaReady = Sharing = false;
        DiscardQueued();
        if (_sending is { } id) InstructionStatus?.Invoke(id, "unknown");
        _sending = null;
        Voice.Disconnect();
    }
    internal async Task WaitForResumeAsync(CancellationToken token)
    {
        _connection = null;
        CanResume = true;
        Changed?.Invoke();
        try
        {
            if (LocalConsole) await _resume!.Task.WaitAsync(token);
            else await _resume!.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        }
        finally { CanResume = false; _resume = null; }
    }
}

// No persisted consent. Session and toggle generations fence delayed callbacks and in-flight writes.
internal sealed class SkyVoiceGate(Func<long>? clock = null)
{
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    private readonly object _sync = new();
    private readonly Queue<byte[]> _frames = new();
    private long _epoch, _sequence, _discardThrough, _writtenThrough, _acknowledged;
    internal bool Interactive { get; set; }
    internal bool AudioDelivered { get { lock (_sync) return Enabled && _delivered > 0; } }
    private long _acceptedEpoch, _acceptedSince = long.MaxValue;
    private bool _suspended;
    private bool _ready, _enabled;
    private int _level, _activeFrames;
    private long _previousActive;
    internal const int Samples = 960, Size = 24 + Samples * 2 + 1;
    internal bool Enabled { get { lock (_sync) return _enabled; } }
    internal bool Suspended { get { lock (_sync) return _suspended; } }
    internal int Level { get { lock (_sync) return _level; } }
    private long _audibleSince = long.MaxValue;
    private long _videoAt = -1;
    private int _delivered, _failed, _lastDrop;
    private int _captured;
    internal int Captured => Volatile.Read(ref _captured);
    internal int Accepted { get; private set; }
    internal int AudibleSegments { get; private set; }
    internal int[] Drops { get; } = new int[5];
    internal void VideoPublished() { lock (_sync) { _videoAt = Now; _suspended = false; } }
    private bool FreshVideo => Interactive || !_suspended && (_videoAt < 0 || Now - _videoAt is >= 0 and <= 350);
    private void DiscardAudio()
    {
        _discardThrough = _sequence;
        _activeFrames = _level = 0;
        while (_frames.TryDequeue(out var frame)) Array.Clear(frame);
    }
    internal bool SuspendAudio()
    {
        lock (_sync)
        {
            if (!_enabled || _suspended) return false;
            _suspended = true;
            DiscardAudio();
            return true;
        }
    }
    internal bool NonSilentAudioSent { get { lock (_sync) return !Interactive && Enabled && FreshVideo && _audibleSince != long.MaxValue; } }
    internal bool AfterVoice(long received) { lock (_sync) return (Interactive ? AudioDelivered : NonSilentAudioSent) && received > _audibleSince; }
    internal string Status
    {
        get
        {
            lock (_sync)
            {
                if (!Enabled) return "已静音";
                if (_suspended) return "等待画面 · 暂停送音";
                if (_sequence == 0) return "启动录音";
                if (_failed >= 5) return _lastDrop == 3 ? "音频未就绪" : "音频未送达";
                if (Interactive) return AudioDelivered ? "音频发送中" : "正在采音";
                if (NonSilentAudioSent) return "语音已发送";
                return _delivered >= 25 ? "未检测到说话声" : "正在采音";
            }
        }
    }
    internal void Dropped(byte[] frame, int reason)
    {
        if (reason is < 1 or > 4) throw new InvalidDataException();
        lock (_sync)
        {
            Drops[reason]++;
            if (frame.Length != Size || !Current(BinaryPrimitives.ReadInt64LittleEndian(frame)) ||
                BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(8)) <= _discardThrough) return;
            _activeFrames = 0;
            _lastDrop = reason;
            _failed++;
        }
    }
    internal bool Authorized(long epoch, long received)
    {
        lock (_sync) return Current(epoch) && AfterVoice(received) ||
            !_enabled && _ready && FreshVideo && epoch > 0 && epoch == _acceptedEpoch && received > _acceptedSince;
    }
    // A deliberate mute stops audio. Only a command already accepted for this
    // task may continue; stale callbacks and a new mic never inherit that grant.
    internal void AcceptCommand(long epoch, long received)
    {
        lock (_sync)
        {
            if (!Current(epoch) || !AfterVoice(received)) return;
            _acceptedEpoch = epoch;
            _acceptedSince = _audibleSince;
        }
    }
    // Live audio does not serialize capture behind each ACK. The media pipe is
    // ordered; correlate just the sequence, never retain audio waiting for ACK.
    internal void Acknowledge(SkyAudioAck ack)
    {
        lock (_sync)
        {
            if (ack.Epoch < _epoch || ack.Epoch == _epoch && ack.Sequence <= _discardThrough) return;
            if (!Interactive || ack.Epoch > _epoch || ack.Epoch == _epoch && ack.Sequence > _writtenThrough)
                throw new InvalidDataException();
            if (!Current(ack.Epoch) || ack.Sequence <= Math.Max(_acknowledged, _discardThrough)) return;
            _acknowledged = ack.Sequence;
            if (ack.Reason != 0)
            {
                Drops[ack.Reason]++;
                _lastDrop = ack.Reason;
                _failed++;
                return;
            }
            Accepted++;
            _failed = 0;
            if (_delivered++ == 0) _audibleSince = Now;
        }
    }
    internal void MarkSent(byte[] frame)
    {
        lock (_sync)
        {
            if (!Valid(frame)) return;
            Accepted++;
            _delivered++;
            _failed = 0;
            if (NonSilentAudioSent) return;
            // Never let silence or an isolated pop satisfy the voice-only input prerequisite.
            // Energy is not proof of intent: the confirmed window, visual code and action guards still apply.
            long energy = 0, sum = 0;
            for (int i = 24; i < Size - 1; i += 2)
            {
                int x = BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(i));
                sum += x;
                energy += (long)x * x;
            }
            if (energy - sum * sum / Samples < 100L * 100 * Samples) { _activeFrames = 0; return; }
            var stamp = BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(16));
            if (stamp - _previousActive is < 0 or > 100) _activeFrames = 0;
            _previousActive = stamp;
            if (++_activeFrames >= 6) { _audibleSince = Now; AudibleSegments++; }
        }
    }
    internal void EndRound()
    {
        lock (_sync)
        {
            // Keep the device and the monotonic sequence. A delayed ACK for
            // an earlier task cannot authorize the next one.
            DiscardAudio();
            ResetEvidence();
        }
    }
    internal void SetReady() { lock (_sync) { _audibleSince = long.MaxValue; _ready = true; } }
    internal long Enable()
    {
        lock (_sync)
        {
            if (!_ready || Enabled) return 0;
            _enabled = true;
            _discardThrough = 0;
            _suspended = false;
            ResetEvidence();
            _writtenThrough = _acknowledged = _sequence = 0;
            return ++_epoch;
        }
    }
    private void ResetEvidence()
    {
        _acceptedEpoch = 0;
        _acceptedSince = _audibleSince = long.MaxValue;
        _previousActive = 0;
        _activeFrames = _delivered = _failed = _lastDrop = 0;
    }
    internal void MuteByUser()
    {
        lock (_sync)
        {
            var epoch = _acceptedEpoch;
            var since = _acceptedSince;
            Mute();
            _acceptedEpoch = epoch;
            _acceptedSince = since;
        }
    }
    internal void Mute()
    {
        lock (_sync)
        {
            _enabled = _suspended = false;
            ResetEvidence();
            ++_epoch;
            DiscardAudio();
        }
    }
    internal void Disconnect() { lock (_sync) { _ready = false; _videoAt = -1; Mute(); } }
    internal long ActiveEpoch { get { lock (_sync) return Enabled ? _epoch : 0; } }
    internal bool Current(long epoch) { lock (_sync) return epoch > 0 && epoch == _epoch && Enabled; }
    internal bool Push(long epoch, IntPtr samples, uint count)
    {
        lock (_sync)
        {
            if (!Current(epoch)) return false;
            if (count == 0) return samples == IntPtr.Zero;
            if (count != Samples || samples == IntPtr.Zero) return false;
            if (!FreshVideo) return true; // never queue speech across a video gap
            _captured++;
            var frame = new byte[Size];
            BinaryPrimitives.WriteInt64LittleEndian(frame, epoch);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(8), ++_sequence);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(16), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Marshal.Copy(samples, frame, 24, Samples * 2);
            int peak = 0;
            for (int i = 24; i < Size - 1; i += 2)
                peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(i))));
            _level = Math.Min(100, peak * 100 / 32768);
            // A stalled writer must not accumulate a recording. Discard the
            // backlog as a unit rather than playing it into the next live turn.
            if (Interactive && _frames.Count >= 50)
            {
                while (_frames.TryDequeue(out var old)) { Array.Clear(old); Drops[2]++; }
            }
            else if (!Interactive && _frames.Count == 4) Array.Clear(_frames.Dequeue());
            _frames.Enqueue(frame);
            return true;
        }
    }
    internal byte[]? Take()
    {
        lock (_sync)
        {
            while (_frames.TryDequeue(out var frame))
            {
                if (Valid(frame)) return frame;
                Array.Clear(frame);
            }
            return null;
        }
    }
    private bool Valid(byte[] frame) => frame.Length == Size && FreshVideo && Current(BinaryPrimitives.ReadInt64LittleEndian(frame)) &&
        BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(8)) > _discardThrough &&
        (Interactive || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(16)) is >= 0 and <= 150);
    internal bool CanQueue(byte[] frame) { lock (_sync) return Valid(frame); }
    // Serialize the final byte with mute/revoke; the large body is never written under this lock.
    internal void Commit(byte[] frame, Action<byte> write)
    {
        lock (_sync)
        {
            bool valid = Valid(frame);
            if (Interactive && valid) _writtenThrough = BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(8));
            write(valid ? (byte)1 : (byte)0);
        }
    }
}

// Local-only correlation. The legacy mode waits for each packet. A late ACK for a
// muted/timed-out epoch never satisfies a later microphone request.
internal readonly record struct SkyAudioAck(long Epoch, long Sequence, byte Reason)
{
    internal static SkyAudioAck Read(char kind, ReadOnlySpan<byte> payload)
    {
        if (kind is not ('m' or 'x') || payload.Length != (kind == 'm' ? 16 : 17)) throw new InvalidDataException();
        var ack = new SkyAudioAck(BinaryPrimitives.ReadInt64LittleEndian(payload),
            BinaryPrimitives.ReadInt64LittleEndian(payload[8..]), kind == 'm' ? (byte)0 : payload[16]);
        if (ack.Epoch <= 0 || ack.Sequence <= 0 || kind == 'x' && ack.Reason is not (>= 1 and <= 4)) throw new InvalidDataException();
        return ack;
    }
    internal bool Matches(long epoch, long sequence)
    {
        if (Epoch > epoch || Epoch == epoch && Sequence > sequence) throw new InvalidDataException();
        return Epoch == epoch && Sequence == sequence;
    }
}
