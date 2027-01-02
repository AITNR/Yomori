using Yomori.Backend.Windows;

internal static class HeldGestureProbe
{
    public static void Run()
    {
        // Only a fake clock and a list of events. Never post input to Windows.
        var events = new List<(string Kind, double X, double Y)>();
        bool current = true;
        HeldGesture Start(string? fail = null)
        {
            events.Clear();
            return new(Guid.NewGuid(), 0, 0, 0, () => current, (action, x, y) =>
            {
                events.Add((action, x, y));
                return action != fail;
            });
        }
        void Require(bool success)
        {
            if (!success) throw new InvalidOperationException("Unexpected pointer sequence: " + string.Join(",", events));
        }
        var desktop = new Yomori.Host.DesktopPrompt(Guid.NewGuid(), 23, 4, 100);
        Require(desktop.Matches(desktop.Operation, 23, 4, 60099));
        Require(!desktop.Matches(desktop.Operation, 23, 4, 60100) && !desktop.Current(99));
        Require(!desktop.Matches(desktop.Operation, 24, 4, 101) && !desktop.Matches(desktop.Operation, 23, 5, 101));
        Require(!desktop.Matches(Guid.NewGuid(), 23, 4, 101));
        Console.WriteLine("PASS desktop prompt expiry, owner, revision and operation");
        var surface = desktop with { Instance = Guid.NewGuid(), Channel = "test", Mode = "embedded", Version = "version" };
        bool Accept(Yomori.Host.DesktopPrompt value) => value.Matches(desktop.Operation, 23, 4, 101,
            surface.Instance, "test", "embedded", "version");
        Require(Accept(surface) && !Accept(desktop) && !surface.Matches(desktop.Operation, 23, 4, 101));
        Require(!Accept(surface with { Instance = Guid.NewGuid() }) && !Accept(surface with { Version = "other" }));
        Require(!Accept(surface with { Channel = "other" }) && !Accept(surface with { Mode = "mstscax" }));
        Console.WriteLine("PASS surface prompt instance, channel, mode, version and desktop separation");
        var grant = new Yomori.Host.ManualGrant(Guid.NewGuid(), 12, 34, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100);
        var token = grant.Token.ToString("N");
        bool Valid(Yomori.Host.ManualGrant candidate, long now = 60099) =>
            candidate.Matches(token, 12, 34, grant.Instance, grant.Lease, grant.Binding, now);
        Require(Valid(grant) && !Valid(grant, 99) && !Valid(grant, 60100));
        Require(!Valid(grant with { Peer = 45 }) && !Valid(grant with { Window = 67 }));
        Require(!Valid(grant with { Lease = Guid.NewGuid() }) && !Valid(grant with { Instance = Guid.NewGuid() }));
        Require(!Valid(grant with { Binding = Guid.NewGuid() }) && !Valid(grant with { Token = Guid.NewGuid() }));
        Console.WriteLine("PASS manual grant expiry, peer, window, binding, instance and lease");
        var motion = grant with { MotionGeneration = "agent", Sequence = 3 };
        Require(!grant.AcceptMotion(1, 1, 2) && motion.AcceptMotion(4, -2048, 2048));
        Require(!motion.AcceptMotion(3, 1, 2) && !motion.AcceptMotion(5, 1, 2));
        Require(!motion.AcceptMotion(4, double.NaN, 0) && !motion.AcceptMotion(4, 2049, 0));
        Require(!motion.AcceptMotion(4, .5, 1) && !motion.AcceptMotion(4, 0, 0));
        Console.WriteLine("PASS relative movement sequence, bounds and grant isolation");
        var held = Start();
        Require(held.Begin() == null && held.Update(40, 40, .5, .6, false) == null);
        Require(held.Update(50, 10, 0, 0, false) == null && events.Count == 2);
        Require(held.Update(90, 80, 1, .8, true) == "queued" && held.Finish() == null);
        Require(events.SequenceEqual(new[] { ("down", 0d, 0d), ("move", .5, .6), ("move", 1d, .8), ("up", 1d, .8) }));
        held = Start();
        Require(held.Begin() == null && held.Check(399) == null && held.Check(400) == "cancelled");
        Require(held.Update(401, 401, 1, 1, true) == null && events.Count == 2 && events[^1].Kind == "up");
        held = Start();
        Require(held.Begin() == null);
        current = false;
        Require(held.Check(1) == "cancelled" && events[^1].Kind == "up");
        Require(Start().Begin() == "rejected" && events.Count == 0);
        current = true;
        held = Start();
        Require(held.Begin() == null);
        for (int i = 100; i < 6000; i += 100) Require(held.Update(i, i, 0, 0, false) == null);
        Require(held.Check(6000) == "cancelled" && events.Count == 2);
        foreach (var fault in new[] { "down", "move", "up" })
        {
            held = Start(fault);
            Require((held.Begin() ?? held.Update(30, 30, 1, 1, true)) == "unknown" && held.Finish() == null);
            Require(events.Count(e => e.Kind == "up") == 1);
        }
        Console.WriteLine("PASS pointer drag, final coordinates, stale move, focus loss, expiry, hard limit, failed down/move/up");
        held = Start();
        Require(held.Begin() == null && held.Update(40, 40, 0, 0, false) == null);
        Require(held.Update(60, 60, 0, 0, true) == "queued" && held.Finish() == null);
        Require(events.Select(e => e.Kind).SequenceEqual(new[] { "down", "up" }));
        var keys = new List<string>();
        string Chord(string? fault = null)
        {
            keys.Clear();
            bool Send(string action) { keys.Add(action); return action != fault; }
            return HeldGesture.Chord(() => fault != "unfocused" && (keys.Count == 0 || fault != "blur"),
                down => Send(down ? "mod+" : "mod-"), down => Send(down ? "key+" : "key-"));
        }
        Require(Chord("unfocused") == "rejected" && keys.Count == 0);
        foreach (var fault in new[] { "mod+", "blur" })
            Require(Chord(fault) == "unknown" && keys.SequenceEqual(new[] { "mod+", "mod-" }));
        foreach (var fault in new string?[] { null, "key+", "key-", "mod-" })
            Require(Chord(fault) == (fault == null ? "queued" : "unknown") &&
                keys.SequenceEqual(new[] { "mod+", "key+", "key-", "mod-" }));
        Console.WriteLine("PASS held key, modifier order, focus change, partial delivery, reverse release");
    }
}
