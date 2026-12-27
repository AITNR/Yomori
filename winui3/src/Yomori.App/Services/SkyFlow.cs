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
    internal void Request() { Version++; Pending = true; }
    internal void Observed(char ack, long version)
    {
        if (ack == 'F') Request();
        else if (ack == 'J' && version == Version) Pending = false;
    }
}
