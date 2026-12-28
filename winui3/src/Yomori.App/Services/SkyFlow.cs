using System.Buffers.Binary;

namespace Yomori.Services;

// T v1: anonymous totals for a single peer. Session events are not per-task ACKs.
internal sealed class SkyFlow
{
    internal const int Bytes = 80;
    private int[]? _last;
    internal int[]? Latest => Volatile.Read(ref _last);
    internal bool Accept(ReadOnlySpan<byte> data)
    {
        if (data.Length != Bytes) return false;
        int[] v = new int[20];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(i * 4)..]);
            if (v[i] < 0) return false;
        }
        if (v[0] != 1 || v[1] == 0 || v[2] > 15 || v[9] > v[8] || v[10] > v[8] ||
            v[17] > v[15] || v[18] > v[17] || v[3] == 0 && (v[4] != 0 || v[5] != 0 || v[6] != 0 || v[7] != 0)) return false;
        if (Latest is { } old)
        {
            if (v[1] <= old[1] || (v[2] & 1) != (old[2] & 1) || v[3] < old[3]) return false;
            for (int i = 8; i < v.Length; i++) if (v[i] < old[i]) return false;
            if ((v[2] & 8) == 0 && (v[5] < old[5] || v[6] < old[6] || v[7] < old[7])) return false;
        }
        Volatile.Write(ref _last, v);
        return true;
    }
    internal int Accepted => Latest?[13] ?? 0;
    internal int Commands => Latest?[15] ?? 0;
    internal int AppendCount => Latest?[12] ?? 0;
    internal void Report(string id)
    {
        void Pair(string name, int a, int b, long? age = null) => FailureLog.Write(name, correlation: id,
            code: a, observations: b, elapsedMs: age, localOnly: true, level: FailureLog.Level.Info);
        if (Latest is not { } v) { Pair("sky.rtc-missing", 0, 0); return; }
        Pair("sky.rtc-state", v[2], v[3], v[3] > 0 ? v[4] : null);
        if (v[3] > 0) { Pair("sky.rtc-sent", v[5], v[6]); Pair("sky.rtc-kib", v[7], v[1]); }
        Pair("sky.rtc-video", v[8], v[9]);
        Pair("sky.rtc-request", v[10], v[11]);
        Pair("sky.rtc-text", v[12], v[13]);
        Pair("sky.rtc-events", v[14], v[19]);
        Pair("sky.rtc-commands", v[15], v[16]);
        Pair("sky.rtc-groups", v[17], v[18]);
    }
}

// Local readiness only. A nonzero RTC sender snapshot is not a remote decode ACK.
// Keep this on the video/command UI context; only SkyFlow.Latest crosses threads.
internal sealed class SkyTextStart
{
    private int _consecutive;
    private long _last, _capture;
    private long? _started;
    internal bool Waiting => _started.HasValue;
    internal void Begin(long now) => _started ??= now;
    internal void End() => _started = null;
    internal void Gap() => _consecutive = 0;
    internal bool Expired(long now) => _started is long start && (now < start || now - start >= 8000);

    internal void Published(long now, long captureMs)
    {
        _consecutive = _consecutive > 0 && now - _last is >= 0 and <= 550 && captureMs > _capture
            ? Math.Min(4, _consecutive + 1) : 1;
        _last = now;
        _capture = captureMs;
    }

    internal bool Ready(SkyFlow flow, long now, long utcMs) => Waiting && !Expired(now) &&
        _consecutive == 4 && now - _last is >= 0 and < 500 && utcMs - _capture is >= 0 and < 500 &&
        flow.Latest is { } totals && (totals[2] & 7) == 6 && totals[3] > 0 && totals[5] > 0;

    // Called only after account verification and acquiring the writer. No await,
    // UI callbacks or Task.Run between final admission and initiating the packet.
    internal (string Id, ValueTask Write)? TryWrite(SkyRunControl control, SkyFlow flow, long now, long utcMs,
        Func<ReadOnlyMemory<byte>, ValueTask> beginWrite)
    {
        if (Waiting && !Ready(flow, now, utcMs) || !control.DraftCurrent ||
            control.TakeInstruction() is not { } instruction) return null;
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "input.text.append", event_id = "evt_" + instruction.Id, source = "typed", text = instruction.Text
        });
        var packet = new byte[5 + payload.Length];
        packet[0] = (byte)'I';
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), payload.Length);
        payload.CopyTo(packet, 5);
        return (instruction.Id, beginWrite(packet));
    }
}

// One pending request survives intermediate P frames and failed codec calls. An
// older in-flight IDR must not satisfy a newer inspect or text request.
internal sealed class SkyKeyframes
{
    internal long Version { get; private set; }
    internal bool Pending { get; private set; }
    private long _lastIdr = -1;
    private long _lastAttempt = -1000;
    internal int MaxGapMs { get; private set; }
    internal int Actual { get; private set; }
    internal bool Due(long now, bool streaming) => now - _lastAttempt >= 500 &&
        (Pending || streaming && _lastIdr >= 0 && now - _lastIdr >= 500);
    internal void Attempted(long now) => _lastAttempt = now;
    internal void Request() { Version++; Pending = true; }
    internal void Observed(char ack, long version, long now = 0)
    {
        if (ack == 'F') Request();
        else if (ack == 'J')
        {
            if (_lastIdr >= 0) MaxGapMs = Math.Max(MaxGapMs, (int)Math.Clamp(now - _lastIdr, 0L, int.MaxValue));
            _lastIdr = now;
            Actual++;
            if (version == Version) Pending = false;
        }
    }
}

// Capture time is checked independently of the main pump's receipt time. A
// display refresh is an observation, never evidence for an unconfirmed action.
internal sealed class SkyInspect
{
    private readonly long _started, _captureFloor;
    private readonly int _previous;
    internal SkyInspect(long started, long utc, int previous) =>
        (_started, _captureFloor, _previous) = (started, utc + 88, previous);
    internal bool Fresh(long now, int sequence, long capture, long push) =>
        now - _started is >= 88 and <= 1500 && sequence > _previous && capture >= _captureFloor && push >= capture;
    internal static bool ValidReceipt(long utc, long capture, long push) =>
        capture > 0 && capture <= push && push <= utc && utc - capture <= 2500;
    internal bool Expired(long now) => now < _started || now - _started > 1500;
}
