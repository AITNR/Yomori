namespace Yomori.Services;

// Preview yields to writers. Only a promoted, supervised test excludes competing writes.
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
    private static Target? _unconfirmed;
    private static bool _unknownLocal;
    internal static void RestoreUnconfirmed(Target? pending)
    {
        lock (Gate)
        {
            _unconfirmed = pending;
            _unknownLocal = pending == null;
        }
    }
    private static bool PendingMatches(Target target) => _unconfirmed?.Matches(target) == true ||
        _unknownLocal && (target.LocalAccount.Length != 0 || target.LocalSession > 0);
    internal void HoldUnconfirmed()
    {
        lock (Gate) if (_controlling && ReferenceEquals(this, _reading)) _unconfirmed = _target;
    }
    internal static void RecoveryVerified() { lock (Gate) { _unconfirmed = null; _unknownLocal = false; } }
    private readonly Target _target;
    private readonly CancellationTokenSource _revoked = new();
    private bool _controlling;
    internal const string BusyReason = "目标正在进行 SkyDrive 键鼠实测或等待输入回执，请停止并核实后重试。";
    internal bool TryControl()
    {
        lock (Gate)
        {
            if (_unknownLocal || _unconfirmed != null || !ReferenceEquals(this, _reading) || Token.IsCancellationRequested || _controlling ||
                Writers.Any(w => w.Targets.Any(_target.Matches))) return false;
            return _controlling = true;
        }
    }

    internal static bool InControl(Target target)
    {
        lock (Gate) return PendingMatches(target) || _reading is { _controlling: true } r && r._target.Matches(target);
    }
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

    internal sealed class Writer(Target[] targets, HashSet<string> denied) : IDisposable
    {
        internal readonly Target[] Targets = targets;
        internal bool Blocked => denied.Count != 0;
        internal bool Allows(string id) => !denied.Contains(id);
        public void Dispose() { lock (Gate) Writers.Remove(this); }
    }

    internal static Writer BeginWrite(params Target[] targets) => Register(false, targets);
    internal static Writer BeginManual(Target target) => Register(true, [target]);

    private static Writer Register(bool manual, Target[] targets)
    {
        lock (Gate)
        {
            var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets.Where(PendingMatches)) denied.Add(t.Id);
            if (_reading is { } reader && targets.Any(reader._target.Matches))
            {
                if (reader._controlling)
                    foreach (var t in targets.Where(reader._target.Matches)) denied.Add(t.Id);
                if (!reader._controlling || manual) reader.Revoke();
            }
            var writer = new Writer(targets.Where(t => !denied.Contains(t.Id)).ToArray(), denied);
            Writers.Add(writer);
            return writer;
        }
    }

    public void Dispose()
    {
        Revoke();
        lock (Gate) if (ReferenceEquals(this, _reading)) _reading = null;
    }
}
