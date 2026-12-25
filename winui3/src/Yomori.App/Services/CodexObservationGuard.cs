namespace Yomori.Services;

// Read-only sharing yields to existing operations, never the reverse. Writers are not serialized here.
internal sealed class CodexObservationGuard : IDisposable
{
    internal readonly record struct Target(string Id, string LocalAccount, int? LocalSession = null, object? Server = null)
    {
        internal bool Matches(Target other) =>
            string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase) ||
            (Server != null && ReferenceEquals(Server, other.Server)) ||
            (LocalSession > 0 && LocalSession == other.LocalSession) ||
            (LocalAccount.Length != 0 && string.Equals(LocalAccount, other.LocalAccount, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly object Gate = new();
    private static readonly HashSet<Writer> Writers = new();
    private static CodexObservationGuard? _reading;
    private readonly Target _target;
    private readonly CancellationTokenSource _revoked = new();
    private CodexObservationGuard(Target target) => _target = target;
    internal CancellationToken Token => _revoked.Token;
    internal void Revoke() => _ = _revoked.CancelAsync(); // Marks cancellation synchronously; callbacks run outside the caller.

    internal static CodexObservationGuard? TryObserve(Target target)
    {
        lock (Gate)
        {
            if (_reading != null || Writers.Any(w => w.Targets.Any(target.Matches))) return null;
            return _reading = new(target);
        }
    }

    private sealed class Writer(Target[] targets) : IDisposable
    {
        internal readonly Target[] Targets = targets;
        public void Dispose() { lock (Gate) Writers.Remove(this); }
    }

    internal static IDisposable BeginWrite(params Target[] targets)
    {
        var writer = new Writer(targets);
        lock (Gate)
        {
            Writers.Add(writer);
            if (_reading is { } reader && targets.Any(reader._target.Matches)) reader.Revoke();
        }
        return writer;
    }

    public void Dispose()
    {
        Revoke();
        lock (Gate) if (ReferenceEquals(this, _reading)) _reading = null;
    }
}
