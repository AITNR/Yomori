using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.Contracts;
using Yomori.Models;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    private sealed record Authority(string Install, Guid Target, Guid Transaction, string Others, string? Manual);
    private sealed record Transfer(Guid Transaction, string Install, Guid Target, Guid? Previous, Authority? Prior,
        Origin? Source, string? Manual, string Others, DateOnly Day, string Stage = "frozen",
        string? Candidate = null, string? Verified = null, string? OldDigest = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HistoryIndex = null)
    {
        internal bool Replace => Source is { Id: not null, NeedsUpgrade: true };
        internal bool Copy => Source?.Id == null || Replace;
        internal bool New => Source == null;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ApprovedQueue? Queue { get; init; }
        [JsonIgnore] internal LegacyStatsSnapshot? History { get; init; }
    }

    private string Transaction(Transfer job) => Path.Combine(_state, job.Transaction.ToString("N"));
    private string Parked(Transfer job) => Path.Combine(Transaction(job), "previous");
    private string MutexName => _credentials ? @"Local\Yomori.MainWindow" : @"Local\Yomori.MigrationTest." + _key;

    private Mutex Freeze()
    {
        var mutex = new Mutex(false, MutexName, out bool created);
        if (created) return mutex;
        mutex.Dispose();
        throw new MigrationMutexBusy();
    }

    // One current owner across installation paths. Keep the legacy named object alive for
    // the whole Host lifetime. The old controller uses createdNew, not mutex wait ownership.
    internal IDisposable Enter(Guid id, string[] arguments)
    {
        var lease = new MigrationLease();
        try
        {
            lease.Add(Freeze());
            if (Bound(Binding) == id && !Exists(_state, true)) Ensure(_state);
            if (Exists(_state, true)) lease.Add(Open(Path.Combine(_state, "transaction.lock"), FileShare.None, create: true));
            if (Exists(OfflineGate)) throw new MigrationConflict("当前数据已冻结，请先核对回退状态。");
            if (Exists(Pending)) throw new MigrationConflict("切换尚未确认，请打开主界面完成核对。");
            if (Exists(StopReceipt)) File.Delete(StopReceipt);
            var owner = Read<Authority>(Owner);
            var bound = Bound(Binding);
            if (bound.HasValue && (bound != id || !Exists(Workspace(id), true) || !Exists(Path.Combine(Workspace(id), Config))))
                throw new MigrationConflict("启动绑定与现有数据不一致，请在主界面重新核对。");
            if (owner != null)
            {
                if (owner.Install != _key || owner.Target != id || bound != id) throw Changed();
                Owned(Workspace(id));
                if (!Exists(Path.Combine(Workspace(id), Config))) throw Changed();
                if (Exists(Path.Combine(Workspace(id), Hold)) && arguments.Any(a => a.StartsWith("--allow-", StringComparison.Ordinal)))
                    throw new MigrationConflict("当前数据仍在维护中，请先无授权接入并核对计划。");
                _checkStartup(id);
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static MigrationResult Ready(Guid id) => new(Build, "ready", Target: id);
    private MigrationResult PendingView(Transfer job)
    {
        if (job.Install != _key) throw new MigrationConflict("另一份程序有未完成的切换。请从发起切换的程序恢复。");
        bool review = job.Stage == "bound";
        var source = review ? Inspect(Workspace(job.Target), job.Target, "切换后的本机数据", job.Day).View : job.Source?.View;
        return new(Build, review ? "review" : "recover", review ?
            "请核对切换后的通道、任务、认领记录和后续计划。进入后仍处于维护状态，须手动确认未来的执行权限。" :
            "上次切换尚未完成。继续将复核原件和暂存数据。撤回只恢复已核实的原绑定，保留两份数据。",
            Preview: Fingerprint(job), Sources: source == null ? [] : [source], CanRevert: true);
    }

    internal MigrationResult Handle(MigrationRequest request, Action? verifyClient = null)
    {
        if (request.Build != Build) throw new InvalidDataException();
        if (request.Action is "map" or "preview-map" || request.Queue != null || request.QueueProof != null)
        {
            if (request.Action is not ("map" or "preview-map" or "select") || request.Requested != null ||
                request.ExitEpoch != null || request.PortableZip != null || request.TrustedSha256 != null ||
                request.Choice is not { Length: 64 } || request.Preview is not { Length: 64 } ||
                (request.Action == "map") != (request.Queue == null) ||
                (request.Action == "select") != (request.QueueProof != null) || request.QueueProof is { Length: not 64 } ||
                request.Queue != null && (request.Queue.Source != request.Choice || request.Queue.SourceHash is not { Length: 64 } ||
                    request.Queue.Choices is not { Length: > 0 and <= MaxQueueRows } ||
                    request.Queue.Choices.Any(c => c == null || c.Row < 0 || c.Target is not ("new" or { Length: 64 }))))
                throw Changed();
        }
        var pending = Read<Transfer>(Pending);
        var owner = Read<Authority>(Owner);
        var bound = Bound(Binding);
        if (request.Action is "rollback-preview" or "rollback-prepare" or "rollback-release")
            return Rollback(request, verifyClient);
        if (Exists(OfflineGate)) return OfflineStatus(request, verifyClient);
        string? manual = request.Folder ?? (owner?.Install == _key ? owner.Manual : null);
        if (request.Action is "map" or "preview-map")
        {
            if (pending != null) throw Changed();
            return ReviewQueue(request, manual, bound, owner);
        }
        if (request.Action == "match")
        {
            if (pending != null || request.Requested is not Guid wanted || wanted == Guid.Empty || wanted != bound ||
                owner != null && (owner.Install != _key || owner.Target != wanted)) return new(Build, "unavailable");
            string target = Workspace(wanted);
            Owned(target);
            var current = Inspect(target, wanted, "", DateOnly.FromDateTime(_clock.GetLocalNow().DateTime));
            return !current.NeedsUpgrade && !Exists(Pending) && Bound(Binding) == wanted ? Ready(wanted) : new(Build, "unavailable");
        }
        if (request.Action == "inspect")
        {
            if (pending != null) return PendingView(pending);
            var found = Discover(manual);
            var active = found.Sources.SingleOrDefault(s => s.Id.HasValue && s.Id == bound);
            if (request.Folder == null && active is { Empty: false, NeedsUpgrade: false } &&
                (owner == null && found.Sources.Length == 1 || owner != null && owner.Install == _key && owner.Target == bound &&
                 owner.Others == found.Other(owner.Target)))
            {
                if (Exists(Pending) || Bound(Binding) != bound) throw Changed();
                return Ready(active.Id!.Value);
            }
            if (found.Sources.Length == 0 && owner != null) throw Changed();
            // Do not revisit shared statistics on a normal start after the cutover.
            found = WithHistory(found);
            return new(Build, found.Sources.Length == 0 ? "new" : "choose", Preview: found.Preview,
                Sources: found.Sources.Select(s => LeavesUnresolvedProxy(found.BoundId, owner?.Target, s.Id)
                    ? s.View with { Selectable = false, Details = ProxyReview } : s.View).ToArray());
        }
        if (request.Action is not ("initialize" or "select" or "continue" or "accept" or "revert")) throw new InvalidDataException();
        verifyClient?.Invoke();
        using var legacy = Freeze();
        if (pending != null && (pending.Install != _key || request.Preview != Fingerprint(pending))) throw Changed();
        if ((pending != null) != (request.Action is "continue" or "accept" or "revert")) throw Changed();
        Inventory? scan = null;
        Origin? selected = null;
        if (pending == null)
        {
            scan = Discover(manual);
            scan = WithHistory(scan);
            if (request.Preview != scan.Preview) throw Changed();
            if (request.Action == "initialize")
            {
                if (scan.Sources.Length != 0 || bound != null || owner != null || request.Folder != null) throw Changed();
            }
            else
            {
                selected = scan.Sources.SingleOrDefault(s => s.View.Choice == request.Choice && s.View.Selectable);
                if (selected == null || selected.Empty) throw Changed();
                if (selected.View.NeedsMapping != (request.Queue != null)) throw Changed();
            }
        }
        var id = pending?.Target ?? selected?.Id ?? Guid.NewGuid();
        if (pending == null && LeavesUnresolvedProxy(bound, owner?.Target, id)) throw new MigrationConflict(ProxyReview);
        _checkStartup(id);
        Ensure(_data);
        Ensure(_state);
        Ensure(_launch);
        using var gate = Open(Path.Combine(_state, "transaction.lock"), FileShare.None, create: true);
        using var bindingLock = Open(Path.Combine(_launch, _key + ".lock"), FileShare.None, create: true);
        if (Exists(OfflineGate)) throw Changed();
        Ensure(Path.GetDirectoryName(Binding)!);
        Ensure(_workspaces);
        if (Bound(Binding) != bound || Read<Authority>(Owner) != owner || Fingerprint(Read<Transfer>(Pending)) != Fingerprint(pending)) throw Changed();
        using var locks = new MigrationLease();
        foreach (string path in Directory.EnumerateDirectories(_workspaces).Order(Same))
        {
            Owned(path);
            var hostLock = Path.Combine(path, Lock);
            if (Exists(hostLock)) locks.Add(Open(hostLock, FileShare.None));
        }
        if (pending != null)
        {
            if (request.Action == "revert" || pending.Stage == "reverting") return Revert(pending, locks, verifyClient);
            if (request.Action == "accept")
            {
                if (pending.Source is { Id: null } original) Pin(original, locks);
                var history = RecheckHistory(pending, locks);
                VerifyHistoryBackup(pending, history);
                return Accept(pending with { History = history }, verifyClient);
            }
            if (pending.Stage == "bound") return PendingView(pending);
        }
        if (pending == null)
        {
            var current = WithHistory(Discover(manual));
            if (current.Preview != request.Preview || current.Day != scan!.Day || current.BoundId != bound) throw Changed();
            var old = bound.HasValue ? scan.Sources.SingleOrDefault(s => s.Id == bound) : null;
            if (old?.View.Pending > 0) throw new MigrationConflict("当前数据存在未决运行。请先核对原有批次。");
            string? oldDigest = old is { Empty: false } ? old.Digest : null;
            var approved = ConfirmQueue(request, current, selected);
            pending = new(Guid.NewGuid(), _key, id, bound, owner, selected, manual, scan.Other(id), scan.Day, OldDigest: oldDigest)
            {
                Queue = approved
            };
            verifyClient?.Invoke();
            CheckProxyTransfer(pending);
            // Do not persist a transaction we cannot back up or withdraw. A
            // discovery-only digest may represent an unreadable proxy journal.
            if (oldDigest != null && bound != id && Digest(old!.Path, true) != oldDigest) throw Changed();
            if (selected != null && Digest(selected.Path, selected.Id.HasValue) != selected.Digest) throw Changed();
            if (selected?.HistoryDigest != null) RecheckHistory(pending, locks);
            if (approved != null && DailyCalendar.Today(_clock.GetUtcNow(), _clock.LocalTimeZone) != pending.Day) throw Changed();
            Save(pending, first: true);
        }
        return Publish(pending, locks, verifyClient);
    }

    private void Save(Transfer job, bool first = false)
    {
        Seal(Pending, job, replace: !first);
        if (Fingerprint(Read<Transfer>(Pending)) != Fingerprint(job)) throw Changed();
        _checkpoint?.Invoke(job.Stage);
    }

    private static void Pin(Origin source, MigrationLease leases)
    {
        Owned(source.Path);
        foreach (string file in new[] { Config + ".write.lock", Calendar + ".lock", Legacy + ".lock" })
            if (Exists(Path.Combine(source.Path, file))) leases.Add(Open(Path.Combine(source.Path, file), FileShare.None));
        foreach (var file in Inputs(source.Path, source.Id.HasValue)) leases.Add(Open(file));
        if (source.Digest != Digest(source.Path, source.Id.HasValue)) throw Changed();
    }

    private MigrationResult Publish(Transfer job, MigrationLease leases, Action? verifyClient)
    {
        string target = Workspace(job.Target);
        Ensure(Transaction(job));
        if (job.Stage is not ("frozen" or "prepared" or "published")) throw new InvalidDataException();
        CheckProxyTransfer(job);
        if (job.Source != null && !job.Replace && job.Source.Id == null) Pin(job.Source, leases);
        var history = RecheckHistory(job, leases);
        if (job.Stage != "frozen") VerifyHistoryBackup(job, history);
        if (job.Stage == "frozen")
        {
            if (job.Source != null && job.Source.Digest != Digest(job.Source.Path, job.Source.Id.HasValue)) throw Changed();
            if (job.New && Discover(null, job.Day).Sources.Length != 0) throw Changed();
            if (job.Copy && !job.Replace && Exists(target, true)) throw Changed();
            string attempt = Guid.NewGuid().ToString("N");
            string area = Path.Combine(Transaction(job), attempt);
            Ensure(area);
            if (job.Source != null)
            {
                var src = job.Source;
                Archive(src.Path, src.Id.HasValue ? Files(src.Path) : LegacyArchive(src.Path), Path.Combine(area, "source"));
                if (history is { Files.Length: > 0 })
                {
                    string backup = Path.Combine(area, "statistics");
                    Archive(history.Root, history.Files, backup);
                    job = job with { HistoryIndex = Stamp(Path.Combine(backup, "index.bin")) };
                }
                if (src.Digest != Digest(src.Path, src.Id.HasValue)) throw Changed();
            }
            if (job.OldDigest != null && job.Previous != job.Source?.Id)
            {
                var old = Workspace(job.Previous!.Value);
                if (Digest(old, true) != job.OldDigest) throw Changed();
                Archive(old, Files(old), Path.Combine(area, "prior"));
            }
            Seal(Path.Combine(area, "binding.bin"), job, false);
            _checkpoint?.Invoke("backed-up");
            CheckProxyTransfer(job);
            string candidate = job.Copy ? Path.Combine(area, "data") : target;
            if (job.Copy)
            {
                job = job with { History = history };
                Prepare(job, candidate);
                RequireResolvedProxy(candidate);
                CheckProxyTransfer(job);
            }
            else if (job.Source!.Digest != Digest(target, true)) throw Changed();
            job = job with { Stage = "prepared", Candidate = attempt, Verified = Digest(candidate, true) };
            Save(job);
        }
        if (job.Stage == "prepared")
        {
            verifyClient?.Invoke();
            _checkStartup(job.Target);
            if (Bound(Binding) != job.Previous || Read<Authority>(Owner) != job.Prior) throw Changed();
            if (!job.Replace && Discover(job.Manual, job.Day, job.Target).Other(job.Target) != job.Others) throw Changed();
            CheckHistory(job);
            if (job.Copy)
            {
                CheckProxyTransfer(job);
                string candidate = Path.Combine(Transaction(job), job.Candidate!, "data");
                if (Exists(candidate, true))
                {
                    if (Digest(candidate, true) != job.Verified) throw Changed();
                    if (job.Replace && !Exists(Parked(job), true))
                    {
                        if (Digest(target, true) != job.Source!.Digest) throw Changed();
                        // Directory moves cannot retain the old file lock. The legacy mutex,
                        // durable pending record and transaction gate remain held across both moves.
                        leases.Dispose();
                        Directory.Move(target, Parked(job));
                        _checkpoint?.Invoke("parked");
                        CheckProxyTransfer(job);
                    }
                    if (Exists(target, true)) throw Changed();
                    Directory.Move(candidate, target);
                    _checkpoint?.Invoke("moved");
                }
                if (Digest(target, true) != job.Verified) throw Changed();
            }
            else
            {
                string hold = Path.Combine(target, Hold);
                if (!Exists(hold))
                {
                    if (Digest(target, true) != job.Verified) throw Changed();
                    Write(hold, JsonSerializer.SerializeToUtf8Bytes(job.Transaction), false);
                }
                else if (Digest(target, true) != job.Verified &&
                    (!OwnHold(target, job) || Digest(target, true, ignoreHold: true) != job.Verified)) throw Changed();
                job = job with { Verified = Digest(target, true) };
            }
            job = job with { Stage = "published" };
            Save(job);
        }
        CheckPublished(job);
        verifyClient?.Invoke();
        CheckProxyTransfer(job);
        var authority = new Authority(_key, job.Target, job.Transaction, job.Others, job.Manual);
        var previous = Read<Authority>(Owner);
        if (previous != authority && previous != job.Prior) throw Changed();
        if (previous != authority) Seal(Owner, authority);
        _checkpoint?.Invoke("owner");
        if (Read<Authority>(Owner) != authority) throw Changed();
        verifyClient?.Invoke();
        CheckProxyTransfer(job);
        CheckHistory(job);
        var current = Bound(Binding);
        if (current != job.Target)
        {
            if (current != job.Previous) throw Changed();
            Write(Binding, Encoding.ASCII.GetBytes(job.Target.ToString("N")), current.HasValue);
        }
        _checkpoint?.Invoke("binding");
        CheckProxyTransfer(job);
        CheckHistory(job);
        if (Bound(Binding) != job.Target) throw Changed();
        job = job with { Stage = "bound" };
        Save(job);
        if (job.New) return Accept(job, verifyClient);
        return PendingView(job);
    }

    private void CheckPublished(Transfer job)
    {
        CheckProxyTransfer(job);
        CheckHistory(job);
        if (Digest(Workspace(job.Target), true) != job.Verified) throw Changed();
        if (job.Source is { Id: null } old && Digest(old.Path, false) != old.Digest) throw Changed();
        if (job.Replace && Digest(Parked(job), true) != job.Source!.Digest) throw Changed();
        if (job.OldDigest != null && job.Previous != job.Target && Digest(Workspace(job.Previous!.Value), true) != job.OldDigest) throw Changed();
    }

    private MigrationResult Accept(Transfer job, Action? verifyClient)
    {
        if (job.Stage != "bound" || Bound(Binding) != job.Target || Read<Authority>(Owner)?.Transaction != job.Transaction) throw Changed();
        CheckPublished(job);
        var verified = Inspect(Workspace(job.Target), job.Target, "", job.Day);
        if (verified.NeedsUpgrade || verified.View.Pending != 0) throw Changed();
        verifyClient?.Invoke();
        CheckPublished(job);
        VerifyHistoryBackup(job, job.History);
        Seal(Path.Combine(Transaction(job), "completed.bin"), job);
        File.Delete(Pending);
        return Ready(job.Target);
    }

    private static bool OwnHold(string path, Transfer job) => Exists(Path.Combine(path, Hold)) &&
        File.ReadAllBytes(Path.Combine(path, Hold)).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(job.Transaction));

    private MigrationResult Revert(Transfer job, MigrationLease locks, Action? verifyClient)
    {
        var bound = Bound(Binding);
        if (bound != job.Previous && bound != job.Target) throw Changed();
        var owner = Read<Authority>(Owner);
        if (owner != job.Prior && owner?.Transaction != job.Transaction) throw Changed();
        if (job.OldDigest != null && job.Previous != job.Target && !OriginalForRevert(Workspace(job.Previous!.Value), job.OldDigest)) throw Changed();
        string path = Workspace(job.Target);
        Ensure(Transaction(job));
        var archive = Path.Combine(Transaction(job), "withdrawn");
        if (Exists(path, true))
        {
            bool original = !job.Copy || job.Replace && !Exists(Parked(job), true);
            if (job.Verified != null && Digest(path, true) != job.Verified &&
                !(original && (job.Replace || job.Stage is "prepared" or "reverting") && OriginalForRevert(path, job.Source!.Digest)) &&
                !(!job.Copy && OwnHold(path, job) && OriginalForRevert(path, job.Source!.Digest, ignoreHold: true)))
                throw new MigrationConflict("切换后数据已经变化，请保留两份数据，离线核对新增记录后再回退。");
            Archive(path, Files(path), Path.Combine(Transaction(job), "rollback-" + Guid.NewGuid().ToString("N")));
        }
        verifyClient?.Invoke();
        Save(job with { Stage = "reverting" });
        if (job.Copy) locks.Dispose();
        if (job.Copy && Exists(path, true) && job.Verified != null && Digest(path, true) == job.Verified)
            Directory.Move(path, archive);
        if (job.Replace && !Exists(path, true) && Exists(Parked(job), true)) Directory.Move(Parked(job), path);
        if (!job.Copy && OwnHold(path, job)) File.Delete(Path.Combine(path, Hold));
        if (job.Prior == null) File.Delete(Owner); else Seal(Owner, job.Prior);
        if (job.Previous == null) File.Delete(Binding);
        else if (bound != job.Previous) Write(Binding, Encoding.ASCII.GetBytes(job.Previous.Value.ToString("N")));
        if (Bound(Binding) != job.Previous || Read<Authority>(Owner) != job.Prior) throw Changed();
        Seal(Path.Combine(Transaction(job), "reverted.bin"), job);
        File.Delete(Pending);
        return new(Build, "reverted", "已撤回本次切换并保留数据。未启动任务，请重新打开程序核对来源。");
    }
}
