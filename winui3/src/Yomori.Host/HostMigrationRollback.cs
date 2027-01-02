using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    private sealed record Stopped(string Install, string Build, Guid Target, Guid Epoch, string Digest, DateTimeOffset Time);
    private sealed record OfflineTransfer(Stopped Exit, MigrationPackage Package, string Snapshot, string Folder, string Projection);
    private sealed record Export(byte[] ConfigBytes, byte[]? CalendarBytes, byte[]? WizardBytes);
    private string StopReceipt => Path.Combine(_state, "stopped.bin");
    private string OfflineGate => Path.Combine(_state, "offline.bin");
    private static MigrationConflict NotStopped() => new("无法核实当前版本、数据归属和同一次正常停机记录。请重新接入并正常停止后台。");

    // Called after the shutdown response has been written and all listeners have completed,
    // while both the normal Host's .host.lock and the migration gate are still held.
    internal void RecordExit(Guid target, Guid epoch)
    {
        if (target == Guid.Empty || epoch == Guid.Empty || Bound(Binding) != target || Exists(Pending) || Exists(OfflineGate)) return;
        var owner = Read<Authority>(Owner);
        if (owner != null && (owner.Install != _key || owner.Target != target)) return;
        // A normal exit must remain possible with a locked journal. Do not mint
        // a rollback receipt until recovery has completed in the original Host.
        if (ProxyInputs(Workspace(target)).Any()) return;
        Ensure(_state);
        Seal(StopReceipt, new Stopped(_key, Build, target, epoch, Digest(Workspace(target), true), _clock.GetUtcNow()), false);
    }

    private MigrationLease OfflineLocks(Guid target)
    {
        var held = new MigrationLease();
        try
        {
            held.Add(Freeze());
            held.Add(Open(Path.Combine(_state, "transaction.lock"), FileShare.None));
            held.Add(Open(Path.Combine(_launch, _key + ".lock"), FileShare.None, create: true));
            var frontend = Path.Combine(_data, "FrontendSessions", target.ToString("N"));
            if (Exists(frontend, true))
            {
                Owned(frontend);
                held.Add(Open(Path.Combine(frontend, "launch.lock"), FileShare.None, create: true));
                if (Exists(Path.Combine(frontend, "pending"))) throw NotStopped();
            }
            if (Exists(Pending) || Bound(Binding) != target) throw NotStopped();
            var owner = Read<Authority>(Owner);
            if (owner != null && (owner.Install != _key || owner.Target != target)) throw NotStopped();
            foreach (var path in Directory.EnumerateDirectories(_workspaces).Order(Same))
            {
                Owned(path);
                string file = Path.Combine(path, Lock);
                if (Exists(file)) held.Add(Open(file, FileShare.None));
                else if (Same.Equals(path, Workspace(target))) throw NotStopped();
            }
            _checkStartup(target);
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    private static string InventoryHash(string path, bool skipHold = false) => Fingerprint(Files(path)
        .Where(file => !skipHold || !Same.Equals(file, Path.Combine(path, Hold)))
        .Select(file => new { Name = Path.GetRelativePath(path, file), Digest = Stamp(file) }));

    private static bool Unchanged(string path, OfflineTransfer transfer)
    {
        if (InventoryHash(path) == transfer.Snapshot) return true;
        string hold = Path.Combine(path, Hold);
        return !transfer.Package.Monolith && Exists(hold) &&
            File.ReadAllBytes(hold).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(transfer.Exit.Epoch)) &&
            InventoryHash(path, skipHold: true) == transfer.Snapshot;
    }

    private const string RollbackUploadKey = "telemetry_upload_enabled";
    private static readonly HashSet<string> RollbackUploadKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        RollbackUploadKey, "telemetry_enabled", "telemetry_script_logs", "telemetry_consented"
    };

    // LoadExisting defaults a missing choice to false, but initialized legacy startup defaults it to true.
    private static void VerifyUploadDisabled(JsonObject raw)
    {
        var keys = raw.Where(p => RollbackUploadKeys.Contains(p.Key)).ToArray();
        if (keys.Length != 1 || keys[0].Key != RollbackUploadKey ||
            keys[0].Value is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled) || enabled)
            throw new MigrationConflict("单体版副本未明确关闭上报，请重新核对回退数据。");
    }

    private static Export Reverse(string path)
    {
        RequireResolvedProxy(path);
        var raw = LegacyQueueSource.Capture(Path.Combine(path, Config)).ParseObject();
        RejectSecrets(raw);
        if (LegacyQueueRetirement.HasLegacy(raw) || raw["workspace_orphans"] is JsonArray { Count: > 0 })
            throw new MigrationConflict("存在尚未核对的旧队列或未绑定通道，不能交还执行权。");
        // The last single-process WinUI release reads V2 directly. Do not synthesize V1
        // queues, which cannot represent week/day overrides, explicit waits or receipts.
        raw.Remove("workspace_orphans");
        foreach (var key in raw.Select(p => p.Key).Where(RollbackUploadKeys.Contains).ToArray()) raw.Remove(key);
        raw[RollbackUploadKey] = false;
        foreach (string key in new[] { "windows_startup", "mcp_enabled", "shutdown_after_done", "auto_exit_after_done", "local_execution_enabled" })
            raw[key] = false;
        foreach (string key in new[] { "skydive", "skydrive" })
            if (raw[key] is JsonObject sky)
            {
                sky["enabled"] = false;
                sky["external_enabled"] = false;
                sky["control_enabled"] = false;
            }
        if (raw["rdp"] is JsonObject rdp)
        {
            rdp["enabled"] = false;
            rdp["credential_saved"] = false;
            if (rdp["channels"] is JsonArray channels)
                foreach (var row in channels.OfType<JsonObject>()) { row["enabled"] = false; row["credential_saved"] = false; }
        }
        VerifyUploadDisabled(raw);
        var config = ConfigManager.ProjectHistoricalQueue(raw);
        VerifyDisabled(config.Settings);
        var known = config.Rdp.Channels.Select(c => c.Id).Append(TaskScopePlanner.LocalScopeId).ToHashSet(Same);
        string file = Path.Combine(path, Calendar);
        byte[]? data = null;
        if (Exists(file))
        {
            var document = LegacyQueueSource.Capture(file).ParseObject();
            var calendar = new CalendarStore(file).Read();
            var tasks = calendar.Library.Select(t => t.Id).ToHashSet(Same);
            var slots = calendar.Daily.Concat(calendar.Week.Values.SelectMany(x => x)).Concat(calendar.Days.Values.SelectMany(x => x));
            if (calendar.Bindings.Any(b => !known.Contains(b.ChannelId) || !tasks.Contains(b.TaskId)) ||
                slots.SelectMany(s => s.Queues).Any(q => !known.Contains(q.ChannelId) || q.Entries.Any(e => e.TaskId.Length > 0 && !tasks.Contains(e.TaskId))))
                throw new MigrationConflict("存在旧版无法解析的任务或通道引用，暂不支持回退。");
            if (calendar.CalendarMode)
            {
                calendar.CalendarMode = false;
                calendar.Revision = checked(calendar.Revision + 1);
                document["CalendarMode"] = false;
                document["Revision"] = calendar.Revision;
            }
            data = JsonSerializer.SerializeToUtf8Bytes(document);
            var check = JsonSerializer.Deserialize<CalendarDocument>(data, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw Changed();
            check.Normalize();
            if (Fingerprint(check) != Fingerprint(calendar)) throw Changed();
        }
        string wizard = Path.Combine(path, Wizard);
        return new(JsonSerializer.SerializeToUtf8Bytes(raw), data, Exists(wizard) ? File.ReadAllBytes(wizard) : null);
    }

    private static void VerifyDisabled(AppConfig config)
    {
        if (config.TelemetryUploadChoice != false || config.WindowsStartup || config.McpEnabled ||
            config.ShutdownAfterDone || config.AutoExitAfterDone ||
            config.LocalExecutionEnabled || config.Rdp.Channels.Any(c => c.Enabled) || config.Skydive.Enabled)
            throw new MigrationConflict("无法证明旧版在接管时保持暂停，已保留两份数据。");
    }

    private MigrationResult Rollback(MigrationRequest request, Action? verifyClient)
    {
        if (request.Requested is not Guid target || target == Guid.Empty || request.ExitEpoch is not Guid epoch || epoch == Guid.Empty)
            throw NotStopped();
        verifyClient?.Invoke();
        using var held = OfflineLocks(target);
        var root = Workspace(target);
        RequireResolvedProxy(root);
        var stop = Read<Stopped>(StopReceipt) ?? throw NotStopped();
        if (stop.Install != _key || stop.Target != target || stop.Build != Build || stop.Epoch != epoch || Exists(OfflineGate)) throw NotStopped();
        var source = Inspect(root, target, "当前数据 · 正常停机后", DateOnly.FromDateTime(_clock.GetLocalNow().DateTime));
        if (source.NeedsUpgrade || source.View.Pending != 0 || source.Digest != stop.Digest) throw NotStopped();
        foreach (var entry in Files(Path.Combine(root, "operations")).Where(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            var state = LegacyQueueSource.Capture(entry).ParseObject()["State"]?.ToString();
            if (state is not ("completed" or "interrupted" or "rejected" or "acknowledged" or "desktop-exited" or "failed" or "cancelled"))
                throw new MigrationConflict("仍有无法认定为终态的操作，请重新接入原后台核对。");
        }
        Pin(source, held);
        var package = MigrationPackage.Check(request.PortableZip, request.TrustedSha256);
        var snapshot = InventoryHash(root);
        var preview = Fingerprint(new { stop, package.Sha256, snapshot });
        RequireResolvedProxy(root);
        var export = package.Monolith ? Reverse(root) : null;
        string explanation = package.Monolith
            ? "原单体版会沿用 V2 日历、任务身份及认领记录。自动执行、远程通道、登录启动和外部控制将关闭。导出的副本会关闭上报，回到单体版后需重新开启才会上传。密码和令牌不迁移。新增操作及历史单独加密保留。"
            : "配套后台继续使用原数据和操作记录。请用核验过的整包原位回退，重新核对前保持维护。";
        if (request.Action == "rollback-preview")
            return new(Build, "rollback-preview", explanation, Preview: preview, Sources: [source.View]);
        string stamp = stop.Time.UtcDateTime.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture);
        string offline = Path.Combine(_state, "Offline");
        string directory = Path.Combine(offline, stamp);
        string prepared = Path.Combine(directory, "prepared.bin");
        if (request.Action == "rollback-prepare")
        {
            if (request.Preview != preview) throw Changed();
            Ensure(offline);
            Ensure(directory);
            var previous = Read<OfflineTransfer>(prepared);
            if (previous == null)
            {
                string backup = Path.Combine(directory, "archive-" + Guid.NewGuid().ToString("N"));
                Archive(root, Files(root), backup);
                if (InventoryHash(root) != snapshot) throw Changed();
                verifyClient?.Invoke();
                RequireResolvedProxy(root);
                if (export != null) Seal(Path.Combine(backup, "projection.bin"), export, false);
                Seal(prepared, new OfflineTransfer(stop, package, snapshot, Path.GetFileName(backup), Fingerprint(export)), false);
            }
            var stored = Read<OfflineTransfer>(prepared) ?? throw Changed();
            if (stored.Exit != stop || stored.Snapshot != snapshot || stored.Package.Sha256 != package.Sha256 || stored.Projection != Fingerprint(export)) throw Changed();
            return new(Build, "rollback-prepared", "最新数据与操作记录已加密备份并回读。确认后当前后台将禁止启动。" + explanation,
                Preview: Fingerprint(stored), Sources: [source.View]);
        }
        var transfer = Read<OfflineTransfer>(prepared) ?? throw NotStopped();
        if (request.Action != "rollback-release" || request.Preview != Fingerprint(transfer) || transfer.Exit != stop ||
            transfer.Package.Sha256 != package.Sha256 || transfer.Snapshot != snapshot || transfer.Projection != Fingerprint(export)) throw Changed();
        VerifyArchive(Path.Combine(directory, transfer.Folder));
        if (InventoryHash(root) != snapshot || Read<Stopped>(StopReceipt) != stop || Bound(Binding) != target) throw Changed();
        _checkStartup(target);
        verifyClient?.Invoke();
        RequireResolvedProxy(root);
        Seal(OfflineGate, transfer, false);
        if (Fingerprint(Read<OfflineTransfer>(OfflineGate)) != Fingerprint(transfer)) throw Changed();
        _checkpoint?.Invoke("offline-frozen");
        return FinalizeOffline(transfer, directory, verifyClient, initial: true);
    }

    private MigrationResult OfflineStatus(MigrationRequest request, Action? verifyClient)
    {
        if (request.Action == "match") return new(Build, "unavailable");
        var transfer = Read<OfflineTransfer>(OfflineGate) ?? throw Changed();
        if (request.Action == "inspect")
            return new(Build, "offline", "已冻结当前数据。请核对之前确认的回退包。未完成前不会启动后台。", Preview: Fingerprint(transfer));
        if (request.Action != "rollback-verify" || request.Preview != Fingerprint(transfer) || transfer.Exit.Install != _key) throw Changed();
        using var locks = OfflineLocks(transfer.Exit.Target);
        if (Fingerprint(Read<OfflineTransfer>(OfflineGate)) != Fingerprint(transfer)) throw Changed();
        string stamp = transfer.Exit.Time.UtcDateTime.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture);
        return FinalizeOffline(transfer, Path.Combine(_state, "Offline", stamp), verifyClient, initial: false);
    }

    private MigrationResult FinalizeOffline(OfflineTransfer transfer, string directory, Action? verifyClient, bool initial)
    {
        string path = Workspace(transfer.Exit.Target);
        Owned(directory);
        RequireResolvedProxy(path);
        if (!Unchanged(path, transfer) || Bound(Binding) != transfer.Exit.Target || Exists(Pending)) throw Changed();
        if (!initial) VerifyArchive(Path.Combine(directory, transfer.Folder));
        verifyClient?.Invoke();
        RequireResolvedProxy(path);
        if (transfer.Package.Monolith)
        {
            if (transfer.Exit.Build != Build) throw NotStopped();
            string output = Path.Combine(directory, "原版数据");
            var export = Read<Export>(Path.Combine(directory, transfer.Folder, "projection.bin")) ?? throw Changed();
            if (Fingerprint(export) != transfer.Projection) throw Changed();
            if (!Exists(output, true))
            {
                string stage = Path.Combine(directory, "output-" + Guid.NewGuid().ToString("N"));
                Ensure(stage);
                Write(Path.Combine(stage, Config), export.ConfigBytes, false);
                if (export.CalendarBytes != null) Write(Path.Combine(stage, Calendar), export.CalendarBytes, false);
                if (export.WizardBytes != null) Write(Path.Combine(stage, Wizard), export.WizardBytes, false);
                VerifyUploadDisabled(LegacyQueueSource.Capture(Path.Combine(stage, Config)).ParseObject());
                VerifyDisabled(new ConfigManager(Path.Combine(stage, Config)).LoadExisting());
                if (new CalendarStore(Path.Combine(stage, Calendar)).Read().CalendarMode) throw Changed();
                if (!Unchanged(path, transfer) || Bound(Binding) != transfer.Exit.Target) throw Changed();
                _checkStartup(transfer.Exit.Target);
                verifyClient?.Invoke();
                RequireResolvedProxy(path);
                Directory.Move(stage, output);
            }
            Owned(output);
            var outputConfig = LegacyQueueSource.Capture(Path.Combine(output, Config));
            VerifyUploadDisabled(outputConfig.ParseObject());
            if (Fingerprint(new Export(outputConfig.Bytes!,
                LegacyQueueSource.Capture(Path.Combine(output, Calendar)).Bytes,
                LegacyQueueSource.Capture(Path.Combine(output, Wizard)).Bytes)) != transfer.Projection) throw Changed();
            return new(Build, "offline-complete", "当前后台已冻结。核对原版数据后，只能与已校验的单体整包配套使用。此副本已关闭上报，回到单体版后需重新开启才会上传。请先退出当前界面，不要覆盖原件。复制目录位于 " +
                Path.Combine(@"%LOCALAPPDATA%\Yomori\HostMigration\Offline", Path.GetFileName(directory), "原版数据"));
        }
        if (initial) return new(Build, "offline-complete", "当前后台已冻结。请退出界面，原位恢复刚核验的整套程序。再次打开后请核对回退结果。");
        transfer.Package.VerifyInstalled(_app);
        if (!Unchanged(path, transfer) || Bound(Binding) != transfer.Exit.Target) throw Changed();
        _checkStartup(transfer.Exit.Target);
        verifyClient?.Invoke();
        RequireResolvedProxy(path);
        string hold = Path.Combine(path, Hold);
        if (!Exists(hold)) Write(hold, JsonSerializer.SerializeToUtf8Bytes(transfer.Exit.Epoch), false);
        File.Delete(OfflineGate);
        return new(Build, "offline-complete", "已核对配套包和停机数据。请重新打开界面，在维护状态下复核权限和计划。");
    }
}
