using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// Link the production handlers and archive installer. Only the UI, HTTP transport and release source are fakes.
public sealed partial class YomoriMcpServer
{
    private readonly string PackageRoot = Directory.CreateTempSubdirectory("yomori-script-check-").FullName;
    private string McpMaterialRoot => Path.Combine(PackageRoot, "gui_profiles");
    private readonly object _lifecycleGate = new();
    private readonly CancellationTokenSource _listenerCts = new();
    private string? _selectedLocalScript;
    private Task<string?> PickLocalScriptAsync(string project) => Task.FromResult(_selectedLocalScript);
    private readonly TestVm _vm = new();
    private static void _log(string text) => Console.WriteLine(text);
    private static object Ok(object data) => new { structuredContent = data };
    private static object Err(string message) => new { isError = true, content = new[] { new { type = "text", text = message } } };
    private static Task<T> OnUiAsync<T>(Func<T> fn) => Task.FromResult(fn());
    private sealed class TestVm
    {
        internal AppConfig Config { get; } = new();
        internal RdpConfig RdpSettings => Config.Rdp;
        internal List<TaskConfig> Tasks => Config.Tasks;
        internal bool CanEditScripts = true;
        internal string? ScriptEditBlocker => CanEditScripts ? null : "editor_dirty";
        internal bool SaveOk = true;
        internal bool CanEditMcpConfiguration => CanEditScripts && !ScriptTransferGate.BlocksStart;
        internal ConfigManager? ConfigStore;
        internal byte[]? ReadManagedScriptSettingsBaseline() => ConfigStore is { } store && Config.ManagedScriptProfiles is { } profiles
            ? ManagedScriptSettingsStore.Capture(store.ConfigPath, profiles) : null;
        internal bool SaveManagedScriptSettings(byte[] baseline, ManagedScriptProfile current, ManagedScriptProfile next)
        {
            if (!SaveOk || ConfigStore is not { } store || Config.ManagedScriptProfiles is not { } profiles) return false;
            var index = profiles.IndexOf(current);
            if (index < 0) return false;
            var updated = profiles.ToList();
            updated[index] = next;
            if (!ManagedScriptSettingsStore.Commit(store.ConfigPath, baseline, updated)) return false;
            Config.ManagedScriptProfiles = updated;
            return true;
        }
        internal int RefreshDisplayCalls;
        internal int RefreshAppearanceCalls;
        internal void RefreshMcpDisplayPreferences(bool clientModeChanged) => RefreshDisplayCalls++;
        internal void RefreshMcpAppearance() => RefreshAppearanceCalls++;
        internal bool TrySaveSubtasks(TaskConfig parent, List<SubtaskConfig> draft, bool fromMcp)
        {
            if (!fromMcp || parent.IsFinishTask || !Tasks.Contains(parent)) return false;
            var before = parent.Subtasks;
            return SaveMcpConfiguration(() => parent.Subtasks = draft, () => parent.Subtasks = before, tasksChanged: true);
        }
        internal bool SaveMcpConfiguration(Action apply, Action rollback, bool channelsChanged = false, bool tasksChanged = false)
        {
            var orders = Tasks.Select(t => (t, t.Order)).ToArray();
            apply();
            TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
            if (SaveOk)
            {
                ConfigStore?.Save(Config, "fixture");
                return true;
            }
            rollback();
            foreach (var (task, order) in orders) task.Order = order;
            return false;
        }
        internal Func<bool> Undo = () => false;
        internal bool SaveScriptEdit(TaskConfig? current, TaskConfig draft, string diagnosticId) => ScriptSetup.SaveEdit(
            Tasks, Config.Rdp.Channels, current, draft, () => SaveOk, out Undo);
    }
    private readonly HashSet<string> _syntheticOnline = new(StringComparer.Ordinal);
    private sealed record SyntheticRuntime(string State, bool AgentOnline, bool McpReady = false);
    private SyntheticRuntime BuildRuntime(RdpChannel channel, string mode, bool createAgent = true) => _syntheticOnline.Contains(channel.Id)
        ? new("Connected", true) : new("Disconnected", false);
    private IEnumerable<SyntheticRuntime> ListRuntimesUnsafe() => _vm.Config.Rdp.Channels.Select(c => BuildRuntime(c, _vm.RdpSettings.ClientMode));
    private static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }
    internal static async Task CheckAsync()
    {
        var server = new YomoriMcpServer();
        try { await server.ExerciseAsync(); }
        finally
        {
            server._listenerCts.Cancel();
            server._listenerCts.Dispose();
            Directory.Delete(server.PackageRoot, true);
        }
    }
    private async Task ExerciseAsync()
    {
        const string query = "yomori_scripts", package = "yomori_script_package", task = "yomori_script_task";
        const string projectId = "zzz", channelId = "demo";
        async Task<JsonElement> Call(string tool, object args)
        {
            var result = await ScriptsAsync(tool, JsonSerializer.SerializeToElement(args));
            return JsonSerializer.SerializeToElement(result).GetProperty("structuredContent");
        }
        static string Prop(JsonElement data, string key) => data.GetProperty(key).GetString()!;
        static void Status(JsonElement data, string expected) => Check(Prop(data, "status") == expected, $"{expected}: {data}");
        async Task<JsonElement> Wait(JsonElement job)
        {
            var operationId = Prop(job, "operationId");
            for (int i = 0; i < 500; i++)
            {
                var state = await Call(query, new { action = "inspect", operationId });
                if (Prop(state, "status") is not ("running" or "cancelling")) return state;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }
        _vm.RdpSettings.Enabled = true;
        _vm.RdpSettings.Channels = [new RdpChannel { Id = channelId, User = "fixture", Enabled = true },
            new RdpChannel { Id = "other", User = "another", Enabled = true }];
        _vm.Tasks.Add(new TaskConfig { Name = "other", ChannelId = "other", ScriptPath = "legacy.cmd" });
        _vm.Config.McpAllowControl = false;
        var catalog = await Call(query, new { action = "catalog", projectId });
        Check(catalog.GetProperty("projects").GetArrayLength() == 1, "catalog");
        Status(await Call(package, new { action = "download", projectId }), "read_only");
        Status(await Call(query, new { action = "create" }), "invalid_arguments");
        _vm.Config.McpAllowControl = true;
        Status(await Call(package, new { action = "download", projectId, url = "ignored" }), "invalid_arguments");
        Status(await Call(task, new { action = "create", projectId, channelId, entryId = "x", args = "ignored" }), "invalid_arguments");
        Status(await Call(task, new { action = "create", projectId, channelId = "missing", entryId = "x" }), "invalid_channel");
        using (ScriptTransferGate.TryEnter()) Status(await Call(package, new { action = "download", projectId }), "busy");
        var sra = await Call(package, new { action = "download", projectId = "sra" });
        Status(sra, "confirmation_required");
        var sraPreview = sra.GetProperty("preview");
        Check(Prop(sraPreview, "asset") == "StarRailAssistant_v1.0.0.zip"
            && Prop(sraPreview, "sha256").Length == 64, "official SRA full package");
        UpdateService.ForeignAsset = true;
        Status(await Call(package, new { action = "download", projectId = "sra" }), "manual_required");
        UpdateService.ForeignAsset = false;
        UpdateService.MissingDigest = true;
        Status(await Call(package, new { action = "download", projectId }), "unverified_package");
        UpdateService.MissingDigest = false;
        var firstPin = Prop(await Call(package, new { action = "download", projectId }), "confirmation");
        UpdateService.DigestOverride = new string('A', 64);
        Status(await Call(package, new { action = "download", projectId, confirmation = firstPin }), "stale");
        var badPin = Prop(await Call(package, new { action = "download", projectId }), "confirmation");
        Status(await Wait(await Call(package, new { action = "download", projectId, confirmation = badPin })), "hash_mismatch");
        Check(!Directory.EnumerateFileSystemEntries(PackageRoot).Any(), "bad digest left files");
        UpdateService.DigestOverride = null;
        _vm.Config.PreferMirrorChyanForScripts = true;
        var mirror = await Call(package, new { action = "download", projectId = "sra" });
        Status(mirror, "confirmation_required");
        Check(!MirrorChyanUpdate.RequestedDelivery, "preview requested delivery");
        _vm.Config.PreferMirrorChyanForScripts = false;
        var proposal = await Call(package, new { action = "download", projectId });
        Status(proposal, "confirmation_required");
        Check(!Directory.EnumerateFileSystemEntries(PackageRoot).Any(), "preview created files");
        var confirmation = Prop(proposal, "confirmation");
        UpdateService.BlockDownload = true;
        var pending = await Call(package, new { action = "download", projectId, confirmation });
        var operationId = Prop(pending, "operationId");
        Check(ScriptTransferGate.BlocksStart, "queue start during download");
        await Call(package, new { action = "cancel", operationId });
        Status(await Wait(pending), "cancelled");
        UpdateService.BlockDownload = false;
        confirmation = Prop(await Call(package, new { action = "download", projectId }), "confirmation");
        var installed = await Wait(await Call(package, new { action = "download", projectId, confirmation }));
        Status(installed, "installed");
        Check(installed.GetProperty("entryIds").GetArrayLength() == 1, "missing install entry");
        Status(await Call(package, new { action = "download", projectId, confirmation }), "conflict");
        var listing = await Call(query, new { action = "installed" });
        Check(!listing.ToString().Contains(PackageRoot) && !listing.ToString().Contains("fixture"), "private data");
        var entry = listing.GetProperty("entries")[0].GetProperty("entry");
        var entryId = Prop(entry, "entryId");
        var presetId = Prop(entry.GetProperty("presets")[0], "presetId");
        var create = new { action = "create", projectId, channelId, entryId, presetId };
        async Task<JsonElement> Submit(string id) => await Call(task, new { action = "create", projectId, channelId, entryId, presetId, confirmation = id });
        var pin = Prop(await Call(task, create), "confirmation");
        _vm.Tasks[0].Name = "edited";
        Status(await Submit(pin), "stale");
        _vm.SaveOk = false;
        Status(await Submit(Prop(await Call(task, create), "confirmation")), "save_failed");
        Check(_vm.Tasks.Count == 1, "failed save left partial tasks");
        _vm.SaveOk = true;
        Status(await Submit(Prop(await Call(task, create), "confirmation")), "saved");
        var added = _vm.Tasks.Single(t => t.ChannelId == channelId && t.IsScriptTask);
        Check(!added.Enabled && added.LaunchPresetId == presetId && File.Exists(added.ScriptPath), "disabled verified task");
        Check(JsonSerializer.Deserialize<TaskConfig>(JsonSerializer.Serialize(added))?.ScriptPath == added.ScriptPath, "reload");
        var undoCreate = _vm.Undo;
        var old = _vm.Tasks[0];
        old.Enabled = false;
        old.UseArgs = true;
        old.Args = "custom";
        var legacy = (await Call(query, new { action = "installed", channelId = "other" })).GetProperty("tasks")[0];
        Check(Prop(legacy, "type") == "wrapper", "legacy entry classification");
        Status(await Call(task, new { action = "update", projectId, channelId = "other", entryId,
            taskRef = Prop(legacy, "taskRef"), presetId }), "manual_required");
        Check(old.ScriptPath == "legacy.cmd" && old.Args == "custom", "wrapper modified");
        Status(await Call(task, create), "conflict");
        var all = await Call(query, new { action = "installed" });
        var scoped = await Call(query, new { action = "installed", channelId });
        var taskRef = Prop(all.GetProperty("tasks")[1], "taskRef");
        Check(taskRef == Prop(scoped.GetProperty("tasks")[0], "taskRef"), "filter changed task ref");
        var change = await Call(task, new { action = "update", projectId, channelId, entryId, taskRef, presetId });
        Status(await Call(task, new { action = "update", projectId, channelId, entryId, taskRef, presetId,
            confirmation = Prop(change, "confirmation") }), "saved");
        Check(_vm.Undo() && undoCreate() && _vm.Tasks.Count == 1 && _vm.Tasks[0].Name == "edited", "undo scope");
        Check(File.Exists(added.ScriptPath), "undo removed installation");
        UpdateService.Version = "v2.0.0";
        var update = await Call(package, new { action = "update", projectId, entryId });
        var job = await Call(package, new { action = "update", projectId, entryId, confirmation = Prop(update, "confirmation") });
        Status(await Wait(job), "updated");
        var setup = await Call(package, new { action = "download", projectId = "okef" });
        Status(await Wait(await Call(package, new { action = "download", projectId = "okef",
            confirmation = Prop(setup, "confirmation") })), "manual_required");
        var after = File.ReadAllBytes(added.ScriptPath);
        var model = LaunchPresetStore.Library;
        var project = model.Projects.Single(p => p.Id == projectId);
        var archive = new ScriptPackageService.Package("v3.0.0", "fixture.zip", "fixture");
        Task<string> Stage(Func<string, Task<bool>> make, bool valid = true, CancellationToken token = default) =>
            ScriptPackageInstall.StageAsync(model, project, PackageRoot, archive, added.ScriptPath, null, make,
                () => Task.FromResult(valid), token);
        Check(await Stage(_ => Task.FromResult(false)) == "download_failed", "network error");
        try
        {
            await Stage(path => { File.WriteAllText(path, "invalid"); return Task.FromResult(true); });
            throw new Exception("corrupt package accepted");
        }
        catch (InvalidDataException) { }
        using var cancel = new CancellationTokenSource();
        try
        {
            await Stage(_ => { cancel.Cancel(); return Task.FromResult(true); }, token: cancel.Token);
            throw new Exception("cancel ignored");
        }
        catch (OperationCanceledException) { }
        Check(await Stage(path =>
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(Environment.ProcessPath!, OneDragonInstallation.RuntimeLauncher);
            return Task.FromResult(true);
        }, valid: false) == "stale", "owner changed while downloading");
        Check(await ScriptPackageInstall.StageAsync(model, project, PackageRoot, archive with { Name = "setup.exe" },
            added.ScriptPath, null, path => { File.Copy(Environment.ProcessPath!, path); return Task.FromResult(true); },
            () => Task.FromResult(true), default) == "manual_required", "installers must not be executed");
        // Lock the last replacement (version marker) so the already replaced entry must roll back.
        using (File.Open(Path.Combine(Path.GetDirectoryName(added.ScriptPath)!, ScriptInstalledVersion.Marker),
            FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                await Stage(path =>
                {
                    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                    using var file = zip.CreateEntry(OneDragonInstallation.RuntimeLauncher).Open();
                    file.Write(after);
                    file.WriteByte(1);
                    return Task.FromResult(true);
                });
                throw new Exception("expected file sharing failure");
            }
            catch (IOException) { }
        }
        Check(after.SequenceEqual(File.ReadAllBytes(added.ScriptPath)), "failure changed the installed entry");
        Check(!Directory.EnumerateDirectories(PackageRoot, ".staging-*").Any(), "staging leak");
        Check(!ScriptSetup.LocalPath("relative.exe"), "relative source accepted");
        Check(!ScriptSetup.LocalPath(Path.Combine(PackageRoot, "..", "unrelated")), "outside directory");
        var pins = new ScriptConfirmations();
        var id = pins.Issue("a");
        Check(!pins.Consume(id, "b") && !pins.Consume(id, "a"), "stale confirmation reused");
        id = pins.Issue("a");
        Check(pins.Consume(id, "a") && !pins.Consume(id, "a"), "confirmation replay");

        var original = new TaskConfig { ChannelId = "a", McpTaskId = "existing" };
        var duplicate = new TaskConfig { ChannelId = "b", McpTaskId = "EXISTING" };
        var blank = new TaskConfig { ChannelId = "b", Enabled = false };
        TaskConfig[] legacyRows = [duplicate, original, blank];
        Check(!ScriptTaskIdentity.Migrate(legacyRows, ["existing"], "b", () => true), "ambiguous grant");
        Check(!ScriptTaskIdentity.Migrate(legacyRows, [], "b", () => false) && blank.McpTaskId is null && duplicate.McpTaskId == "EXISTING", "migration rollback");
        Check(ScriptTaskIdentity.Migrate(legacyRows, [], "b", () => true) && original.McpTaskId == "existing" &&
            legacyRows.All(t => ConditionalQueueJournal.Token(t.McpTaskId)) && legacyRows.Select(t => t.McpTaskId).Distinct().Count() == 3, "scoped migration");
        Check(ScriptTaskIdentity.Migrate(legacyRows, [], null, () => throw new Exception("unnecessary save")), "migration replay");
        Check(ConditionalQueueScope.ValidSelection(["a", "b"]) && !ConditionalQueueScope.ValidSelection(["a", "A"])
            && !ConditionalQueueScope.ValidSelection([]) && !ConditionalQueueScope.ValidSelection(["bad id"]), "selection validation");
        var wrapper = new TaskConfig { Name = "legacy", ScriptPath = "run-sra.cmd" };
        var hint = JsonSerializer.SerializeToElement(ScriptSetup.ProjectHint(model, wrapper));
        Check(Prop(hint, "project_id") == "sra" && !hint.GetProperty("verified").GetBoolean() && wrapper.ScriptProjectId is null, "display hint changed binding");
        wrapper.ScriptPath = "run-sra-zzz.cmd";
        Check(ScriptSetup.ProjectHint(model, wrapper) is null, "ambiguous wrapper");
        var ww = model.Projects.Single(p => p.Id == "okww");
        const string tag = "v3.8.35";
        object Asset(string name) => new { name, browser_download_url = $"https://github.com/ok-oldking/ok-wuthering-waves/releases/download/{tag}/{name}", digest = "sha256:" + new string('a', 64) };
        var full = Asset($"ok-ww-win32-China-full-{tag}.zip");
        var release = ScriptPackageService.ReadRelease(ww, JsonSerializer.SerializeToElement(new { tag_name = tag,
            assets = new[] { Asset($"ok-ww-win32-China-update-{tag}.zip"), Asset($"ok-ww-win32-Global-full-{tag}.zip"), full } }), null);
        Check(release?.Package?.Name == $"ok-ww-win32-China-full-{tag}.zip", "regional full build");
        Check(ScriptPackageService.ReadRelease(ww, JsonSerializer.SerializeToElement(new { tag_name = tag, assets = new[] { full, full } }), null)?.Failure == "ambiguous_asset", "duplicate assets");
        _vm.CanEditScripts = false;
        Check(Prop(await Call(package, new { action = "download", projectId }), "reason") == "editor_dirty", "edit protection");
        _vm.CanEditScripts = true;
        Status(await Call(package, new { action = "import_preview", projectId, path = "not-allowed" }), "invalid_arguments");
        _selectedLocalScript = Path.Combine(PackageRoot, "unsafe.zip");
        using (var bad = ZipFile.Open(_selectedLocalScript, ZipArchiveMode.Create)) bad.CreateEntry("../escaped");
        Status(await Call(package, new { action = "import_preview", projectId = "okww" }), "unavailable");
        Check(!File.Exists(Path.Combine(PackageRoot, "escaped")) && !ScriptTransferGate.Busy, "zip escape or gate leak");
        foreach (var key in new[] { "okww", "okef", "sra", "zzz" })
        {
            if (key != "zzz")
            {
                var exe = model.Projects.Single(p => p.Id == key).Entries.First();
                _selectedLocalScript = Path.Combine(PackageRoot, key + ".zip");
                using (var local = ZipFile.Open(_selectedLocalScript, ZipArchiveMode.Create)) local.CreateEntryFromFile(Environment.ProcessPath!, exe);
                var preview = await Call(package, new { action = "import_preview", projectId = key });
                Status(preview, "confirmation_required");
                var import = new { action = "import", projectId = key, confirmation = Prop(preview, "confirmation") };
                Status(await Call(package, import), "registered");
                Status(await Call(package, import), "stale");
            }
            var info = (await Call(query, new { action = "installed", projectId = key })).GetProperty("entries")[0];
            Check(Prop(info.GetProperty("readiness"), "runnable") == "unknown", "inferred readiness");
            var activeEntry = info.GetProperty("entry");
            var fields = new Dictionary<string, string> { ["action"] = "create", ["projectId"] = key, ["channelId"] = channelId,
                ["entryId"] = Prop(activeEntry, "entryId") };
            if (activeEntry.GetProperty("presets").GetArrayLength() > 0) fields["presetId"] = Prop(activeEntry.GetProperty("presets")[0], "presetId");
            var edit = await Call(task, fields);
            Status(edit, "confirmation_required");
            fields["confirmation"] = Prop(edit, "confirmation");
            Status(await Call(task, fields), "saved");
            Check(!ScriptTransferGate.Busy, "edit left transfer busy");
        }
    }
}

internal static class MirrorChyanUpdate
{
    internal const string WindowsX64 = "x64";
    internal static bool RequestedDelivery;
    internal sealed record ScriptRelease(string Version, string Platform, string? Url, string? Sha256);
    internal static string? ReadCdk() { RequestedDelivery = true; return null; }
    internal static Task<(ScriptRelease?, string?)> QueryScriptAsync(string id, UpdateNetworkSettings network,
        string? cdk, CancellationToken token, string? platform) =>
        Task.FromResult<(ScriptRelease?, string?)>((new("v1.0.0", "x64", null, null), null));
}

internal static class UpdateService
{
    internal static string Version = "v1.0.0";
    internal static bool BlockDownload, ForeignAsset, MissingDigest;
    internal static string? DigestOverride;

    private static byte[] Payload(bool executable)
    {
        if (executable) return File.ReadAllBytes(Environment.ProcessPath!);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(OneDragonInstallation.RuntimeLauncher);
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var output = entry.Open();
            using var input = File.OpenRead(Environment.ProcessPath!);
            input.CopyTo(output);
        }
        return stream.ToArray();
    }
    internal static HttpClient NetworkClient(UpdateNetworkSettings network, bool allowAutoRedirect = true) =>
        throw new InvalidOperationException("Runner checks do not fetch adaptation releases.");

    internal static int CompareVersions(string a, string b) => string.CompareOrdinal(a, b);
    internal static Task<JsonDocument?> GetLatestGitHubReleaseAsync(string repository,
        UpdateNetworkSettings network, CancellationToken token, string? correlation = null)
    {
        var name = repository switch
        {
            "AliceJump/ok-end-field" => $"ok-ef-win32-China-setup-{Version}.exe",
            "OneDragon-Anything/ZenlessZoneZero-OneDragon" => $"ZenlessZoneZero-OneDragon-{Version}-WithRuntime-Full.zip",
            "Shasnow/StarRailAssistant" => $"StarRailAssistant_{Version}.zip",
            _ => throw new InvalidOperationException("Unexpected repository"),
        };
        var url = $"https://github.com/{(ForeignAsset ? "another/project" : repository)}/releases/download/{Version}/{name}";
        var sha = DigestOverride ?? Convert.ToHexString(SHA256.HashData(Payload(name.EndsWith(".exe", StringComparison.Ordinal))));
        var digest = MissingDigest ? null : "sha256:" + sha;
        if (repository == "Shasnow/StarRailAssistant")
        {
            var variant = $"StarRailAssistant_Core_{Version}.zip";
            return Task.FromResult<JsonDocument?>(JsonSerializer.SerializeToDocument(new
            {
                tag_name = Version,
                assets = new[] { new { name = variant, browser_download_url = $"https://github.com/{repository}/releases/download/{Version}/{variant}", digest },
                    new { name, browser_download_url = url, digest } }
            }));
        }
        return Task.FromResult<JsonDocument?>(JsonSerializer.SerializeToDocument(new
            { tag_name = Version, assets = new[] { new { name, browser_download_url = url, digest } } }));
    }
    internal static async Task<(bool Ok, string Message)> DownloadAsync(string url, string path,
        UpdateNetworkSettings network, IProgress<double> progress, CancellationToken token, TimeSpan timeout,
        string? expectedSha256, string? correlation = null, bool? mirrorDelivery = null)
    {
        if (BlockDownload) await Task.Delay(Timeout.Infinite, token);
        if (expectedSha256 is null || mirrorDelivery is not false)
            throw new InvalidOperationException("An upstream transfer must be pinned and not be marked as a mirror download.");
        await File.WriteAllBytesAsync(path, Payload(url.EndsWith(".exe", StringComparison.Ordinal)), token);
        return (true, "");
    }
}
