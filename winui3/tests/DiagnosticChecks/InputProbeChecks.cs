using System.Diagnostics;
using Probe = Yomori.Models.RdpInputProbe;
using Flags = Yomori.Models.YcnPointerFlags;

internal static class InputProbeChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run()
    {
        Check(Probe.TryMap(400, 300, 800, 600, 1920, 1080, out var center) &&
            center.X == 960 && center.Y == 540, "uniform scale");
        Check(Probe.TryMap(0, 75, 800, 600, 1920, 1080, out var origin) && origin.X == 0 && origin.Y == 0, "top pixel");
        Check(Probe.TryMap(799.99, 524.99, 800, 600, 1920, 1080, out var edge) &&
            edge.X == 1919 && edge.Y == 1079, "last valid pixel");
        foreach (var (x, y) in new (double, double)[] { (0, 74.99), (0, 525), (800, 300), (-1, 400), (double.NaN, 100) })
            Check(!Probe.TryMap(x, y, 800, 600, 1920, 1080, out _), "black bar or invalid coordinate");
        Check(!Probe.TryMap(99, 10, 1000, 600, 800, 600, out _) &&
              !Probe.TryMap(900, 10, 1000, 600, 800, 600, out _) &&
              !Probe.TryMap(0, 0, 0, 100, 1, 1, out _), "pillarbox or missing layout");

        var sent = new List<(int Session, Probe.Packet Packet, long Id)>();
        var probe = new Probe(17, (session, packet, id) => { sent.Add((session, packet, id)); return true; });
        Check(probe.Matches(17) && !probe.Matches(18), "session replaced");
        long start = Stopwatch.GetTimestamp();
        Check(probe.Key(true, false, 42, start) && probe.Key(true, true, 72, start) &&
              probe.Key(true, true, 72, start), "held chord");
        Check(probe.Pointer(Probe.Kind.Button, Flags.Button1 | Flags.Down, 35, 20, start) &&
              probe.Pointer(Probe.Kind.Move, Flags.Move, 75, 45, start), "drag");
        Check(probe.Observe(sent[4].Id, -1) && probe.Observe(sent[0].Id, start + Stopwatch.Frequency) &&
              probe.Observe(sent[0].Id, 0) && probe.Pending == 3, "merge / duplicate result");
        long cancelled = 0;
        probe.Stop(id => { Check(sent.Count == 5, "cancel before cleanup"); cancelled = id; });
        probe.Stop(_ => throw new InvalidOperationException("double stop"));
        Check(cancelled == sent[4].Id && !probe.Matches(17) && !probe.Key(true, false, 42, start), "stop fence");
        Check(sent.Count == 8 && sent.All(p => p.Session == 17) && sent.Skip(5).All(p => p.Id > cancelled), "release once on original session");
        foreach (var release in sent.Skip(5)) Check(probe.Observe(release.Id, Stopwatch.GetTimestamp()), "cleanup send result");
        Check(sent[5].Packet == new Probe.Packet(Probe.Kind.Button, Flags.Button1, 75, 45) &&
              sent[6].Packet == Probe.Packet.Key(false, true, 72) && sent[7].Packet == Probe.Packet.Key(false, false, 42),
              "release at last point and reverse keys");
        Check(probe.Observe(sent[1].Id, -2) && !probe.Observe(sent[2].Id, 0) && probe.Pending == 1, "sent vs cancelled vs unknown");
        Check(probe.Report().Contains("1000.000/1000.000") && Probe.Percentiles(Enumerable.Range(1, 20).Select(i => (double)i)) == "10.000/19.000", "nearest rank");

        int attempts = 0;
        var failure = new Probe(31, (_, _, _) => ++attempts == 1);
        Check(failure.Key(true, true, 72, start) && !failure.Key(true, false, 42, start), "reject second key");
        failure.Stop(_ => { });
        Check(failure.CleanupFailures == 1 && attempts == 3, "failed down is not released, failed cleanup is visible");
        var normal = new Probe(32, (_, _, id) => id > 0);
        Check(normal.Key(true, true, 72, start) && normal.Key(false, true, 72, start) &&
              normal.Pointer(Probe.Kind.Button, Flags.Button2 | Flags.Down, 5, 9, start) &&
              normal.Pointer(Probe.Kind.Button, Flags.Button2, 5, 9, start), "normal release");
        normal.Stop(_ => { });
        Check(normal.CleanupFailures == 0 && normal.Pending == 4, "no duplicate release after regular up");
        Check(!normal.Observe(normal.LastId, 0), "queued button up failed during send");
        for (long id = normal.LastId - 3; id < normal.LastId; id++) normal.Observe(id, Stopwatch.GetTimestamp());
        Check(normal.Pending == 0 && normal.Uncertain, "failure must survive draining, no replay");

        var stalled = new Probe(33, (_, _, _) => true);
        for (ushort code = 1; code <= 16; code++) Check(stalled.Key(true, false, code, start), "hold keys");
        Check(stalled.Pointer(Probe.Kind.Button, Flags.Button1 | Flags.Down, 0, 0, start), "hold mouse");
        for (int i = 17; i < 46; i++) Check(stalled.Key(true, false, 1, start), "queue repeats");
        Check(!stalled.Key(true, false, 1, start), "reserve release slots");
        stalled.Stop(_ => { });
        Check(stalled.Pending == 63 && stalled.CleanupFailures == 0, "release all even when consumer stalls");

        int count = 0;
        var shared = new Probe(34, (session, _, _) => { count++; return session == 34; }, timed: false);
        for (int i = 0; i < 100; i++) Check(shared.Key(true, true, 72, start), "shared ABI repeat");
        shared.Stop(_ => throw new InvalidOperationException("shared bridge does not support cancellation"));
        Check(count == 101 && shared.Pending == 0 && shared.Uncertain, "shared cleanup cannot confirm release");
        Check(shared.Report().Contains("仅入队") && !shared.Report().Contains("转发="), "never invent send times");
    }
}
