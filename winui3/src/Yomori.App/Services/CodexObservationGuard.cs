namespace Yomori.Services;

internal enum SkyStopReason
{
    None = 0, User = 1, Emergency = 2, ProbeLock = 3, TotalLock = 4, Focus = 5,
    Navigation = 6, Target = 7, External = 8, Service = 9, Timeout = 10,
    ManualInput = 11, Exit = 12, Unknown = 13, Connection = 14, Configuration = 15
}

// No logging or UI callbacks under the ownership lock. Report the first cause at unwind.
internal sealed class SkyStopTrace
{
    private int _reason;
    internal string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    internal SkyStopReason Reason => (SkyStopReason)Volatile.Read(ref _reason);
    internal void Mark(SkyStopReason reason) => Interlocked.CompareExchange(ref _reason, (int)reason, 0);
    internal static bool Blocked(bool controlled, bool manualLock, bool totalLock) => totalLock || (!controlled && manualLock);
    internal static bool StopForManualLock(bool locked, bool testing, bool controlled, bool sameChannel) =>
        testing && sameChannel && Blocked(controlled, locked, false);
    internal string? Message => Reason switch
    {
        SkyStopReason.TotalLock => "通道已禁止全部控制输入，已停止共享。",
        SkyStopReason.ProbeLock => "画面输入已锁定，专用测试已停止。",
        SkyStopReason.Emergency => "已紧急停止或交还控制。",
        SkyStopReason.ManualInput => "目标开始接收人工输入，已停止共享。",
        SkyStopReason.External => "外部授权已撤销，已停止共享。",
        SkyStopReason.Connection => "原通道连接或显存源已变化，已停止共享。",
        SkyStopReason.Configuration => "本轮配置已变化，已停止共享。",
        _ => null
    };
}

// Lock state and ownership share one gate: no gap between checking an alias and registering a writer.
internal interface IChannelControlLease : IDisposable
{
    CancellationToken Token { get; }
    bool Blocked { get; }
    bool Allows(string id);
}

internal static class ChannelControlCoordinator
{
    internal enum Owner { Dispatch, Mcp, Manual, Relative }
    internal static readonly object Gate = new();
    private static CodexObservationGuard.Target[] _locked = [];

    internal static void ReplaceLocks(IEnumerable<CodexObservationGuard.Target> targets)
    {
        var snapshot = targets.ToArray();
        lock (Gate)
        {
            _locked = snapshot;
            CodexObservationGuard.RevokeLocked();
        }
    }

    internal static bool Locked(CodexObservationGuard.Target target)
    {
        lock (Gate) return _locked.Any(target.Matches);
    }
}

// A revoked grant retains ownership until all in-flight work has drained.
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

    private static object Gate => ChannelControlCoordinator.Gate;
    private static readonly HashSet<Writer> Writers = new();
    private static CodexObservationGuard? _reading;
    private static readonly Dictionary<Target, object> Quarantined = new();
    internal static void Quarantine(Target target) { lock (Gate) Quarantined[target] = new object(); }
    internal static object? IdleProofFor(Target target) { lock (Gate) return Quarantined.GetValueOrDefault(target); }
    internal static bool VerifiedIdle(Target target, object proof)
    {
        lock (Gate) return Quarantined.TryGetValue(target, out var current) &&
            ReferenceEquals(current, proof) && Quarantined.Remove(target);
    }

    // Pin the target until release_all settles. The predicate only compares and advances
    // the agent epoch, never dispatches work or runs callbacks under the ownership lock.
    internal static Writer? BeginStop(Target target, Func<bool> revokeCaptures)
    {
        lock (Gate)
        {
            if (!revokeCaptures()) return null;
            StopAutomation(target);
            var hold = new Writer([target], new(StringComparer.OrdinalIgnoreCase), ChannelControlCoordinator.Owner.Mcp);
            Writers.Add(hold);
            return hold;
        }
    }
    internal static bool StopAutomation(Target? target = null)
    {
        lock (Gate)
        {
            bool found = false;
            foreach (var writer in Writers)
                if (writer.Owner == ChannelControlCoordinator.Owner.Mcp && writer.Targets.Length > 0 &&
                    (target == null || writer.Targets.Any(target.Value.Matches))) { writer.Revoke(); found = true; }
            if (_reading is { _controlling: true } reader && (target == null || reader._target.Matches(target.Value)))
            { reader.Cancel(target == null ? SkyStopReason.Emergency : SkyStopReason.External); found = true; }
            return found;
        }
    }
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
    private static bool PendingMatches(Target target) => Quarantined.Keys.Any(target.Matches) || _unconfirmed?.Matches(target) == true ||
        _unknownLocal && (target.LocalAccount.Length != 0 || target.LocalSession > 0);
    internal void HoldUnconfirmed()
    {
        lock (Gate) if (_controlling && ReferenceEquals(this, _reading)) _unconfirmed = _target;
    }
    internal static void RecoveryVerified() { lock (Gate) { _unconfirmed = null; _unknownLocal = false; } }
    private readonly Target _target;
    private readonly CancellationTokenSource _revoked = new();
    private bool _controlling;
    internal const string BusyReason = "本通道禁止全部控制输入、已有控制者或正在等待释放回执。请先核实通道状态。";
    internal bool TryControl()
    {
        lock (Gate)
        {
            if (ChannelControlCoordinator.Locked(_target) || Quarantined.Keys.Any(_target.Matches) || _unknownLocal || _unconfirmed != null || !ReferenceEquals(this, _reading) || Token.IsCancellationRequested || _controlling ||
                Writers.Any(w => w.Targets.Any(_target.Matches))) return false;
            return _controlling = true;
        }
    }

    internal static bool InControl(Target target)
    {
        lock (Gate) return ChannelControlCoordinator.Locked(target) || PendingMatches(target) ||
            Writers.Any(w => w.Owner == ChannelControlCoordinator.Owner.Mcp && w.Targets.Any(target.Matches)) || _reading is { _controlling: true } r && r._target.Matches(target);
    }
    private readonly SkyStopTrace? _trace;
    private CodexObservationGuard(Target target, SkyStopTrace? trace) => (_target, _trace) = (target, trace);
    internal void ManualInput() => Cancel(SkyStopReason.ManualInput);
    private void Cancel(SkyStopReason reason) { _trace?.Mark(reason); Revoke(); }
    internal CancellationToken Token => _revoked.Token;
    internal void Revoke() => _ = _revoked.CancelAsync(); // Marks cancellation synchronously; callbacks run outside the caller.

    internal static CodexObservationGuard? TryObserve(Target target, SkyStopTrace? trace = null)
    {
        lock (Gate)
        {
            if (ChannelControlCoordinator.Locked(target) || _reading != null || Writers.Any(w => w.Targets.Any(target.Matches))) return null;
            return _reading = new(target, trace);
        }
    }

    internal static void RevokeLocked()
    {
        lock (Gate)
        {
            if (_reading is { } reader && ChannelControlCoordinator.Locked(reader._target)) reader.Cancel(SkyStopReason.TotalLock);
            foreach (var writer in Writers)
                if (writer.Targets.Any(ChannelControlCoordinator.Locked)) writer.Revoke();
        }
    }

    internal sealed class Writer(Target[] targets, HashSet<string> denied, ChannelControlCoordinator.Owner owner) : IChannelControlLease
    {
        internal readonly Target[] Targets = targets;
        internal readonly ChannelControlCoordinator.Owner Owner = owner;
        private readonly CancellationTokenSource _stop = new();
        public CancellationToken Token => _stop.Token;
        internal void Revoke() => _ = _stop.CancelAsync();
        public bool Blocked => denied.Count != 0;
        public bool Allows(string id) => !denied.Contains(id) && Targets.Any(t =>
            string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase) && !ChannelControlCoordinator.Locked(t));
        public void Dispose() { lock (Gate) Writers.Remove(this); }
    }

    internal static Writer BeginWrite(params Target[] targets) => Register(ChannelControlCoordinator.Owner.Dispatch, targets);
    internal static Writer BeginMcp(Target target) => Register(ChannelControlCoordinator.Owner.Mcp, [target]);
    internal static Writer BeginRelative(Target target) => Register(ChannelControlCoordinator.Owner.Relative, [target]);
    internal static Writer BeginManual(Target target) => Register(ChannelControlCoordinator.Owner.Manual, [target]);

    // A transfer borrows exactly one live dispatch writer. All other owners,
    // aliases, manual input, locks and outstanding release proofs still veto it.
    internal static Writer BeginHandoff(Target target, Writer parent) =>
        Register(ChannelControlCoordinator.Owner.Mcp, [target], parent);

    private static Writer Register(ChannelControlCoordinator.Owner owner, Target[] targets, Writer? parent = null)
    {
        lock (Gate)
        {
            var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manual = owner is ChannelControlCoordinator.Owner.Manual or ChannelControlCoordinator.Owner.Relative;
            var admittedTargets = new List<Target>();
            foreach (var t in targets)
            {
                if (parent != null && (owner != ChannelControlCoordinator.Owner.Mcp || !Writers.Contains(parent) ||
                    parent.Owner != ChannelControlCoordinator.Owner.Dispatch || parent.Token.IsCancellationRequested ||
                    !parent.Allows(t.Id) || !parent.Targets.Any(p => p.Id == t.Id && p.Server == t.Server && p.LocalSession == t.LocalSession)) ||
                    ChannelControlCoordinator.Locked(t) || PendingMatches(t) || admittedTargets.Any(t.Matches))
                { denied.Add(t.Id); continue; }
                foreach (var writer in Writers)
                {
                    // Planning and dispatch re-enter for the same channel, not a second alias.
                    if (!writer.Targets.Any(t.Matches)) continue;
                    if (ReferenceEquals(writer, parent)) continue;
                    if (owner == writer.Owner && (owner is ChannelControlCoordinator.Owner.Dispatch or ChannelControlCoordinator.Owner.Manual) &&
                        writer.Targets.Any(other => string.Equals(other.Id, t.Id, StringComparison.OrdinalIgnoreCase))) continue;
                    // The user can operate an unlocked view while its script is running.
                    if (manual && writer.Owner == ChannelControlCoordinator.Owner.Dispatch &&
                        writer.Targets.Any(other => string.Equals(other.Id, t.Id, StringComparison.OrdinalIgnoreCase))) continue;
                    if (owner == ChannelControlCoordinator.Owner.Manual && writer.Owner == ChannelControlCoordinator.Owner.Relative &&
                        writer.Targets.Any(other => other.Id == t.Id)) continue; // keyboard while F9 owns the mouse
                    denied.Add(t.Id);
                }
                if (!denied.Contains(t.Id)) admittedTargets.Add(t);
            }
            if (_reading is { } reader && targets.Any(reader._target.Matches))
            {
                if (reader._controlling)
                    foreach (var t in targets.Where(reader._target.Matches)) denied.Add(t.Id);
                if (!reader._controlling) reader.Cancel(SkyStopReason.Target);
            }
            var admitted = new Writer(targets.Where(t => !denied.Contains(t.Id)).ToArray(), denied, owner);
            Writers.Add(admitted);
            return admitted;
        }
    }

    public void Dispose()
    {
        Revoke();
        lock (Gate) if (ReferenceEquals(this, _reading)) _reading = null;
    }
}
