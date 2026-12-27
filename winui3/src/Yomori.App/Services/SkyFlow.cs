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
