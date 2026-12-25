using System.Diagnostics;

namespace Yomori.Models;

// One UI-thread experiment, one immutable native session. No claim about external input identity.
internal sealed class RdpInputProbe(int session, Func<int, RdpInputProbe.Packet, long, bool> enqueue, bool timed = true)
{
    internal enum Kind { Move, Button, Wheel, Key }
    internal readonly record struct Packet(Kind Type, uint Flags, ushort X, ushort Y)
    {
        internal static Packet Key(bool down, bool extended, ushort code) =>
            new(Kind.Key, down ? 1u : 0u, code, (ushort)(extended ? 1 : 0));
    }

    private static long _nextId;
    private readonly List<(ushort Code, bool Extended)> _keys = new();
    private readonly Dictionary<long, (Kind Type, long Start, long Queued, bool Cleanup)> _pending = new();
    private readonly Dictionary<Kind, List<(double QueueMs, double SendMs)>> _samples = new();
    private int _merged, _cancelled, _failed, _overflow;
    private ushort _x, _y;
    internal uint Button { get; private set; }
    internal long LastId { get; private set; }
    internal int Pending => _pending.Count;
    internal bool Stopped { get; private set; }
    internal int CleanupFailures { get; private set; }
    private bool _unverifiedRelease;
    internal bool Uncertain => _unverifiedRelease || _failed != 0 || CleanupFailures != 0 || Pending != 0;
    internal bool Matches(int current) => !Stopped && session > 0 && session == current;

    internal static bool TryMap(double x, double y, double width, double height, double rw, double rh,
        out (ushort X, ushort Y) point)
    {
        point = default;
        if (!(rw >= 1 && rw <= 65536 && rh >= 1 && rh <= 65536)) return false;
        var (scale, left, top) = RdpInputMapper.ComputeLetterbox(width, height, rw, rh);
        if (!(scale > 0 && x >= left && y >= top && x < left + rw * scale && y < top + rh * scale)) return false;
        point = RdpInputMapper.MapPointerToRemote(x, y, width, height, rw, rh);
        return true;
    }

    internal bool Pointer(Kind kind, uint flags, ushort x, ushort y, long start)
    {
        if (Stopped) return false;
        if (kind == Kind.Button)
        {
            var button = flags & ~YcnPointerFlags.Down;
            bool down = flags != button;
            if (button == 0 || (down ? Button != 0 : Button != button)) return false;
            if (!Send(new(kind, flags, x, y), start)) return false;
            Button = down ? button : 0;
        }
        else if (!Send(new(kind, flags, x, y), start)) return false;
        (_x, _y) = (x, y);
        return true;
    }

    internal bool Key(bool down, bool extended, ushort code, long start)
    {
        if (Stopped || code == 0) return false;
        int index = _keys.IndexOf((code, extended));
        if (!down && index < 0) return true; // e.g. Space used to start the probe
        if (down && index < 0 && _keys.Count >= 16) { _overflow++; return false; }
        if (!Send(Packet.Key(down, extended, code), start)) return false;
        if (!down) _keys.RemoveAt(index);
        else if (index < 0) _keys.Add((code, extended));
        return true;
    }

    private bool Send(Packet packet, long start, bool cleanup = false)
    {
        // Each native ring has 63 usable slots. Reserve room for 16 held keys and a button.
        if (!cleanup && Pending >= 46) { _overflow++; return false; }
        long id = LastId = Interlocked.Increment(ref _nextId);
        if (!enqueue(session, packet, id)) { _failed++; return false; }
        long queued = Stopwatch.GetTimestamp();
        if (timed) _pending.Add(id, (packet.Type, start, queued, cleanup));
        else if (!cleanup) Record(packet.Type, start, queued, 0);
        return true;
    }

    // Timestamp is taken on the FreeRDP thread, not when the UI drains the result.
    internal bool Observe(long id, long qpc)
    {
        if (!_pending.Remove(id, out var sample)) return true; // late result of another round
        if (qpc == -1) { _merged++; return true; }
        if (qpc == -2) { _cancelled++; return true; }
        if (qpc <= 0 || qpc < sample.Start) { _failed++; return false; }
        if (sample.Cleanup) return true;
        Record(sample.Type, sample.Start, sample.Queued, qpc);
        return true;
    }

    private void Record(Kind type, long start, long queued, long sent)
    {
        if (!_samples.TryGetValue(type, out var list)) _samples.Add(type, list = new());
        if (list.Count >= 16384) { _overflow++; return; }
        list.Add((Stopwatch.GetElapsedTime(start, queued).TotalMilliseconds,
                  sent > 0 ? Stopwatch.GetElapsedTime(start, sent).TotalMilliseconds : double.NaN));
    }

    internal void Stop(Action<long> cancel)
    {
        if (Stopped) return;
        Stopped = true;
        if (timed) cancel(LastId);
        else _unverifiedRelease = Button != 0 || _keys.Count != 0;
        // Track release results too; never replay a release whose delivery is unknown.
        if (Button != 0 && !Send(new(Kind.Button, Button, _x, _y), Stopwatch.GetTimestamp(), true)) CleanupFailures++;
        Button = 0;
        for (int i = _keys.Count - 1; i >= 0; i--)
            if (!Send(Packet.Key(false, _keys[i].Extended, _keys[i].Code), Stopwatch.GetTimestamp(), true)) CleanupFailures++;
        _keys.Clear();
    }

    internal static string Percentiles(IEnumerable<double> samples)
    {
        var values = samples.Order().ToArray();
        if (values.Length == 0) return "—";
        double Pick(double p) => values[(int)Math.Ceiling(p * values.Length) - 1];
        return FormattableString.Invariant($"{Pick(.5):F3}/{Pick(.95):F3}");
    }

    internal string Report()
    {
        var rows = _samples.Select(pair => $"{pair.Key} n={pair.Value.Count} " +
            $"入队={Percentiles(pair.Value.Select(x => x.QueueMs))}" +
            (timed ? $" 转发={Percentiles(pair.Value.Select(x => x.SendMs))}" : ""));
        if (!timed) return $"P50/P95 ms（仅入队，原生发送、合并和释放无回执） {string.Join("；", rows)}；" +
            $"入队失败={_failed} 超限={_overflow} 清理入队失败={CleanupFailures}";
        return $"P50/P95 ms（非远端回执） {string.Join("；", rows)}；合并={_merged} 取消={_cancelled} " +
            $"失败={_failed} 未知={Pending} 超限={_overflow} 清理入队失败={CleanupFailures}";
    }
}
