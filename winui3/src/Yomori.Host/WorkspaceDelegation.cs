using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Host;

// One instance per authorized MCP listener. HostState serializes all access with its gate
// and revokes the instance on shutdown or an authorization change.
internal sealed partial class WorkspaceDelegation(Func<long>? clock = null)
{
    // Host supplies only controllable secondary-session targets. Binding identifies the
    // exact viewer, lease, surface, agent generation and selected scope, never a channel alone.
    internal sealed record Target(string Channel, string Scope, [property: JsonIgnore] Guid Binding, long ListedAt)
    {
        internal bool Fresh(long now) => unchecked(now - ListedAt) is >= 0 and < 27_000;
        public override string ToString() => "Workspace delegation target";
    }

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Dictionary<Guid, (Guid Caller, Target Target)> _tickets = [];
    private readonly List<Run> _history = [];
    private volatile Run? _active;
    private volatile bool _revoked;

    // Called outside the host gate. Never expire, renew or follow a replacement run.
    // Read the caller heartbeat before sampling the clock.
    internal bool Running(Guid review) => RemainingMilliseconds(review) > 0;

    internal int RemainingMilliseconds(Guid review)
    {
        var run = _active;
        if (review == Guid.Empty || run == null || run.Target?.Binding != review) return 0;
        var remaining = RemainingMilliseconds(run.Started, run.LastContact, _clock());
        return run.Phase == "running" && ReferenceEquals(run, _active) && !_revoked ? remaining : 0;
    }

    // Heartbeats keep the caller present but cannot extend the original start deadline.
    private static int RemainingMilliseconds(long started, long lastContact, long now)
    {
        const int lifetime = 120_000;
        var elapsed = unchecked(now - started);
        if (unchecked(now - lastContact) is < 0 or >= 15_000 || elapsed is < 0 or >= lifetime) return 0;
        return lifetime - (int)elapsed;
    }

    internal Guid ActiveOperation => _active?.Operation ?? Guid.Empty;
    internal Target? ActiveTarget => _active?.Target;
    internal string? ActivePhase => _active?.Phase;
    internal string? TerminalPhase(Guid operation) =>
        _history.Find(run => run.Operation == operation && run.Terminal)?.Phase;
    internal bool IsTerminal(Guid operation) => TerminalPhase(operation) != null;

    internal void Revoke()
    {
        _revoked = true;
        _active = null;
        _tickets.Clear();
        _history.Clear();
    }

    // Call from the Host expiry sweep even when no more requests arrive. A listed target
    // must still be fresh at approval, but its 27 s listing deadline does not cap a live run.
    internal void Expire() => Expire(_clock());
    private void Expire(long now)
    {
        _history.RemoveAll(run => run.Terminal && unchecked(now - run.Finished) is < 0 or >= 120_000);
        foreach (var ticket in _tickets.Where(pair => !pair.Value.Target.Fresh(now)).Select(pair => pair.Key).ToArray())
            _tickets.Remove(ticket);
        if (_active is { } run && (RemainingMilliseconds(run.Started, run.LastContact, now) == 0 ||
            run.Phase == Pending && !run.Target!.Fresh(now))) End(run, "expired", now);
    }

    // targets is the trusted current set, including the active binding even when busy.
    // available gates new work only. Null means deny, with no argument or owner details.
    internal object? Execute(Guid caller, JsonElement args, IReadOnlyList<Target> targets, bool available = true, bool input = false)
    {
        if (_revoked || caller == Guid.Empty || Request.Parse(args, input) is not { } request) return null;
        var now = _clock();
        Expire(now);
        bool Current(Target target) => targets.Any(item => item.Binding == target.Binding &&
            item.Channel == target.Channel && item.Scope == target.Scope);
        foreach (var ticket in _tickets.Where(pair => !Current(pair.Value.Target)).Select(pair => pair.Key).ToArray())
            _tickets.Remove(ticket);
        if (_active is { Target: { } selected } active && !Current(selected)) End(active, "revoked", now);

        bool idle = available && _active == null && _history.Count < 64;
        switch (request.Action)
        {
            case "status":
                return new { busy = !idle, available = idle, voice = false, fps = 8, maxSteps = 60 };
            case "targets":
                if (!idle || _tickets.Count >= 96) return null;
                var choices = new List<object>();
                foreach (var item in targets)
                {
                    if (item.Binding == Guid.Empty || !item.Fresh(now) || item.Scope is not ("window" or "desktop") ||
                        string.IsNullOrWhiteSpace(item.Channel) || item.Channel.Length > 64 || item.Channel.Any(char.IsControl)) continue;
                    var ticket = Guid.NewGuid();
                    _tickets.Add(ticket, (caller, item));
                    choices.Add(new { channel = item.Channel, target = ticket.ToString("N"), scope = item.Scope,
                        expiresInMs = 27_000 - (now - item.ListedAt) });
                    if (choices.Count == 32 || _tickets.Count == 96) break;
                }
                return new { targets = choices };
            case "start":
                var prior = _history.Find(r => r.Caller == caller && r.StartRequest == request.Key);
                if (prior != null) return prior.Fingerprint.AsSpan().SequenceEqual(request.Fingerprint()) ? prior.Snapshot() : null;
                if (!idle || !_tickets.TryGetValue(request.Ticket, out var choice) || choice.Caller != caller ||
                    choice.Target.Channel != request.Channel || choice.Target.Scope != request.Scope) return null;
                _tickets.Clear();
                _active = new Run(caller, request, choice.Target, now);
                _history.Add(_active);
                return _active.Snapshot();
        }

        var run = _history.Find(r => r.Caller == caller && r.Operation == request.Operation);
        if (run == null) return null;
        if (run.Terminal) return request.Action is "progress" or "result" or "stop" or "handoff" ? run.Snapshot() : null;
        switch (request.Action)
        {
            case "stop" or "handoff":
                End(run, request.Action == "stop" ? "cancelled" : "handed_off", now);
                return run.Snapshot();
            case "progress" or "result": break;
            case "pause" when run.Pause(local: false): break;
            case "resume" when run.Resume(local: false): break;
            case "instruct" when run.Queue(request): break;
            default: return null;
        }
        run.LastContact = now;
        return run.Snapshot();
    }

    private void End(Run run, string phase, long now)
    {
        run.Finish(phase, now);
        _active = null;
    }
}
