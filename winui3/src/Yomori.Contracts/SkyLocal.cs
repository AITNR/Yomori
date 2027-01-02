namespace Yomori.Contracts;

// Local desktop pipe only. Agent references, bindings and probe receipts stay in Host.
public sealed record SkyLocalWindow(Guid Id, string Program, int Width, int Height, bool Foreground, long Expires)
{
    public bool Probe => string.Equals(Program, "WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase);
    public override string ToString() => "Local window";
}

public sealed record SkyLocalResult(Guid Round, SkyLocalWindow[] Windows, bool Partial = false,
    Guid Ticket = default, int Confirmed = 0, int Events = 0)
{
    public override string ToString() => "Local window result";
}

public static class SkyLocalRequest
{
    public static bool IsStep(string? scope) => scope is "one" or "five" or "next";
    public static bool Valid(Command c)
    {
        if (!Guid.TryParseExact(c.Name, "N", out var round) || round == Guid.Empty || c.Name != round.ToString("N") ||
            c.Instance == Guid.Empty || c.Lease == Guid.Empty || c.Binding == Guid.Empty || c.ViewerWindow is null or 0 ||
            string.IsNullOrWhiteSpace(c.Channel) || string.IsNullOrEmpty(c.Version) || c.Revision < 0) return false;
        bool step = IsStep(c.Scope);
        if (c.Scope is "list" or "cancel")
        {
            if (c.Target != null) return false;
        }
        else if ((!step && c.Scope != "preview") || !Guid.TryParseExact(c.Target, "N", out var target) ||
            target == Guid.Empty || c.Target != target.ToString("N")) return false;
        return (c.Operation != Guid.Empty) == step && c == new Command("sky-local", c.Operation, c.Revision,
            c.Target, c.Name, Enabled: step ? true : null, Channel: c.Channel, Scope: c.Scope, Version: c.Version,
            Instance: c.Instance, Lease: c.Lease, Binding: c.Binding, ViewerWindow: c.ViewerWindow);
    }

    public static bool SameViewer(Command list, Command action) => list == action with
    {
        Scope = "list", Target = null, Enabled = null, Operation = Guid.Empty
    };

    public static bool MayAdvance(Guid expected, Guid ticket, int confirmed, int total, string? scope) =>
        expected != Guid.Empty && expected == ticket && (confirmed == 0 ? total == 0 && scope is "one" or "five" :
            total == 5 && confirmed is >= 1 and < 5 && scope == "next");
}
