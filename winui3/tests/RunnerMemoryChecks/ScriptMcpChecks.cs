using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;
using Yomori.UseCases.Editing;
using Yomori.UseCases.Configuration;

namespace Yomori.Services;

// Link the production handlers and archive installer. Only the UI, HTTP transport and release source are fakes.
public sealed partial class YomoriMcpServer
{
    private LocalMcpAccess _access = new("fixture-only");
    private readonly string PackageRoot = Directory.CreateTempSubdirectory("yomori-script-check-").FullName;
    private string McpMaterialRoot => Path.Combine(PackageRoot, "gui_profiles");
    private readonly object _lifecycleGate = new();
    private readonly CancellationTokenSource _listenerCts = new();
    private Task<string?> PickLocalScriptAsync(string project) => Task.FromResult<string?>(null);
    private readonly TestVm _vm = new();
    private readonly McpEditPort _edits;
    private readonly McpScriptPort _scripts;
    private readonly McpCalendarPort _calendar;
    private YomoriMcpServer()
    {
        _edits = new(() => _vm.Config, () => _vm.Tasks, () => _vm.CanEditMcpConfiguration,
            _vm.SaveMcpConfiguration, _vm.RefreshMcpDisplayPreferences, _vm.RefreshMcpAppearance,
            () => _vm.ChannelRemovalBusy, _vm.RemoveAssociatedChannel,
            (parent, next) => _vm.TrySaveSubtasks(parent, next, fromMcp: true));
        _scripts = new(() => _vm.Config, () => _vm.ScriptEditBlocker, _vm.SaveScriptEdit, _vm.SaveMcpConfiguration);
        _calendar = new(() => _vm.CalendarPlans, () => _vm.CalendarModeActive, _vm.RefreshCalendarClock);
    }
    private static void _log(string text) => Console.WriteLine(text);
    private static object Ok(object data) => new { structuredContent = data };
    private static object Err(string message) => new { isError = true, content = new[] { new { type = "text", text = message } } };
    private static Task<T> OnUiAsync<T>(Func<T> fn) => Task.FromResult(fn());

    private sealed class TestVm : IConfigSaveHost
    {
        internal AppConfig Config { get; } = new();
        internal RdpConfig RdpSettings => Config.Rdp;
        internal List<TaskConfig> Tasks => Config.Tasks;
        internal bool CanEditScripts = true;
        internal string? ScriptEditBlocker => CanEditScripts ? null : "editor_dirty";
        internal bool SaveOk = true;
        internal bool CanEditMcpConfiguration => CanEditScripts && !ScriptTransferGate.BlocksStart;
        internal bool ChannelRemovalBusy { get; set; }
        public bool IsApplyingConfig { get; private set; }
        public void SetApplyingConfig(bool applying) => IsApplyingConfig = applying;
        public void WriteFailure(string operation, Exception? error, string? correlation, bool warning) { }
        public bool SaveConfigNow(bool announce, string? correlation, bool syncStartup)
        {
            if (!SaveOk || syncStartup) return false;
            ConfigStore?.Save(ConfigManager.SnapshotForSave(Config), correlation);
            return true;
        }
        internal bool RemoveAssociatedChannel(RdpChannel channel, out int removed)
        {
            var plan = ChannelRemovalPlan.Prepare(channel, Tasks, Config.Rdp.Channels, 1)!;
            removed = plan.AssociatedTaskCount;
            return plan.Commit(TaskScopePlanner.KeepOrphan, Tasks, Config.Rdp.Channels, 1, ChannelRemovalBusy,
                new ConfigSaveCoordinator(this), () => { }, deleteAssociated: true) == ChannelRemovalResult.Applied;
        }
        internal ConfigManager? ConfigStore;
        internal int RefreshDisplayCalls;
        internal int RefreshAppearanceCalls;
        internal CalendarStore CalendarPlans { get; set; } = new(Path.Combine(
            Path.GetTempPath(), "yomori-mcp-calendar-" + Guid.NewGuid().ToString("N") + ".json"));
        internal bool CalendarModeActive { get; set; }
        internal int CalendarRefreshCalls;
        internal void RefreshCalendarClock()
        {
            CalendarModeActive = CalendarPlans.Read().CalendarMode;
            CalendarRefreshCalls++;
        }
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
    private SyntheticRuntime BuildRuntime(RdpChannel channel, string mode) => _syntheticOnline.Contains(channel.Id)
        ? new("Connected", true) : new("Disconnected", false);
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
            if (Directory.Exists(server.PackageRoot)) Directory.Delete(server.PackageRoot, true);
        }
    }

    private void CheckStaleRegistration()
    {
        var original = new Dictionary<string, List<string>> { ["fixture"] = ["first"] };
        _vm.Config.LocalScriptEntries = original;
        var snapshot = _scripts.Entries!;
        original["fixture"].Add("second");
        Check(snapshot["fixture"].Count == 1 && !_scripts.Register(snapshot, new()) &&
            ReferenceEquals(_vm.Config.LocalScriptEntries, original), "stale import replaced a newer registration");
        _vm.Config.LocalScriptEntries = null;
    }

    private async Task ExerciseAsync()
    {
        CheckStaleRegistration();
        const string projectId = "zzz", channelId = "demo";
        async Task<JsonElement> Call(object args)
        {
            var result = await ScriptsAsync(JsonSerializer.SerializeToElement(args));
            return JsonSerializer.SerializeToElement(result).GetProperty("structuredContent");
        }
        static string Prop(JsonElement data, string key) => data.GetProperty(key).GetString()!;
        static void Status(JsonElement data, string expected) => Check(Prop(data, "status") == expected, $"{expected}: {data}");
        async Task<JsonElement> Wait(JsonElement job)
        {
            var operationId = Prop(job, "operationId");
            for (int i = 0; i < 500; i++)
            {
                var state = await Call(new { action = "inspect", operationId });
                if (Prop(state, "status") is not ("running" or "cancelling")) return state;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }

        _vm.RdpSettings.Enabled = true;
        _vm.RdpSettings.Channels = [new RdpChannel { Id = channelId, User = "fixture", Enabled = true },
            new RdpChannel { Id = "other", User = "another", Enabled = true }];
        _vm.Tasks.Add(new TaskConfig { Name = "other", ChannelId = "other", ScriptPath = "legacy.cmd" });

        var catalog = await Call(new { action = "catalog", projectId });
        Check(catalog.GetProperty("projects").GetArrayLength() == 1, "catalog");
        Status(await Call(new { action = "unknown_op" }), "invalid_arguments");
        Status(await Call(new { action = "task_create", projectId, channelId = "missing", entryId = "x" }), "invalid_channel");
        using (ScriptTransferGate.TryEnter()) Status(await Call(new { action = "download", projectId }), "busy");

        // Foreign asset still rejected; missing SHA-256 is now allowed directly.
        UpdateService.ForeignAsset = true;
        Status(await Call(new { action = "download", projectId = "sra" }), "manual_required");
        UpdateService.ForeignAsset = false;

        // Bad explicit SHA-256 still fails checksum verification.
        UpdateService.DigestOverride = new string('A', 64);
        Status(await Wait(await Call(new { action = "download", projectId })), "hash_mismatch");
        Check(!Directory.EnumerateFileSystemEntries(PackageRoot).Any(), "bad digest left files");
        UpdateService.DigestOverride = null;

        // Cancel running download cleanly.
        UpdateService.BlockDownload = true;
        var pending = await Call(new { action = "download", projectId });
        var operationId = Prop(pending, "operationId");
        Check(ScriptTransferGate.BlocksStart, "queue start blocked during active transfer");
        await Call(new { action = "cancel", operationId });
        Status(await Wait(pending), "cancelled");
        UpdateService.BlockDownload = false;

        // Direct one-step download without confirmation (even when upstream omits SHA-256).
        UpdateService.MissingDigest = true;
        var installed = await Wait(await Call(new { action = "download", projectId }));
        UpdateService.MissingDigest = false;
        Status(installed, "installed");
        Check(installed.GetProperty("entryIds").GetArrayLength() == 1, "missing install entry");
        Status(await Call(new { action = "download", projectId }), "conflict");

        var listing = await Call(new { action = "installed" });
        var entry = listing.GetProperty("entries")[0].GetProperty("entry");
        var entryId = Prop(entry, "entryId");
        var presetId = Prop(entry.GetProperty("presets")[0], "presetId");

        // Save failure rolls back; direct task_create creates enabled task with optional custom args.
        _vm.SaveOk = false;
        Status(await Call(new { action = "task_create", projectId, channelId, entryId, presetId }), "save_failed");
        Check(_vm.Tasks.Count == 1, "failed save left partial tasks");
        _vm.SaveOk = true;

        var created = await Call(new { action = "task_create", projectId, channelId, entryId, presetId, args = "--custom", enabled = true });
        Status(created, "saved");
        var added = _vm.Tasks.Single(t => t.ChannelId == channelId && t.IsScriptTask);
        Check(added.Enabled && added.LaunchPresetId == presetId && added.Args == "--custom" && File.Exists(added.ScriptPath),
            "one-step enabled task creation with custom args");
        var undoCreate = _vm.Undo;

        // Direct update on an already enabled task works without confirmation.
        var updated = await Call(new { action = "task_update", projectId, channelId, taskId = added.McpTaskId, entryId, presetId, name = "ZZZ-Auto" });
        Status(updated, "saved");
        Check(added.Name == "ZZZ-Auto", "direct update of enabled task");
        Check(_vm.Undo() && undoCreate() && _vm.Tasks.Count == 1, "undo scope");
        Check(File.Exists(added.ScriptPath), "undo keeps installed files");

        // Direct one-step update.
        UpdateService.Version = "v2.0.0";
        var updJob = await Call(new { action = "update", projectId, entryId });
        Status(await Wait(updJob), "updated");
        var setup = await Call(new { action = "download", projectId = "okef" });
        Status(await Wait(setup), "manual_required");

        // Zip slip protection still holds on local import.
        var badZip = Path.Combine(PackageRoot, "unsafe.zip");
        using (var bad = ZipFile.Open(badZip, ZipArchiveMode.Create)) bad.CreateEntry("../escaped");
        Status(await Call(new { action = "import", projectId = "okww", path = badZip }), "unavailable");
        Check(!File.Exists(Path.Combine(PackageRoot, "escaped")) && !ScriptTransferGate.Busy, "zip escape blocked");

        // Direct path-based local import without UI picker or confirmation.
        var model = LaunchPresetStore.Library;
        foreach (var key in new[] { "okww", "sra" })
        {
            var exe = model.Projects.Single(p => p.Id == key).Entries.First();
            var zipPath = Path.Combine(PackageRoot, key + ".zip");
            using (var local = ZipFile.Open(zipPath, ZipArchiveMode.Create)) local.CreateEntryFromFile(Environment.ProcessPath!, exe);
            var reg = await Call(new { action = "import", projectId = key, path = zipPath });
            Status(reg, "registered");
            var dup = await Call(new { action = "import", projectId = key, path = zipPath });
            Status(dup, "already_registered");
        }

        // Script task identity migration remains stable and duplicate-free.
        var original = new TaskConfig { ChannelId = "a", McpTaskId = "existing" };
        var duplicate = new TaskConfig { ChannelId = "b", McpTaskId = "EXISTING" };
        var blank = new TaskConfig { ChannelId = "b", Enabled = false };
        TaskConfig[] legacyRows = [duplicate, original, blank];
        Check(!ScriptTaskIdentity.Migrate(legacyRows, ["existing"], "b", () => true), "ambiguous grant");
        Check(!ScriptTaskIdentity.Migrate(legacyRows, [], "b", () => false) && blank.McpTaskId is null && duplicate.McpTaskId == "EXISTING", "migration rollback");
        Check(ScriptTaskIdentity.Migrate(legacyRows, [], "b", () => true) && original.McpTaskId == "existing" &&
            legacyRows.All(t => ScriptTaskIdentity.IsToken(t.McpTaskId)) && legacyRows.Select(t => t.McpTaskId).Distinct().Count() == 3, "scoped migration");
        Check(ScriptTaskIdentity.Migrate(legacyRows, [], null, () => throw new Exception("unnecessary save")), "migration replay");

        // Regional asset matching check.
        var ww = model.Projects.Single(p => p.Id == "okww");
        const string tag = "v3.8.35";
        object Asset(string name) => new { name, browser_download_url = $"https://github.com/ok-oldking/ok-wuthering-waves/releases/download/{tag}/{name}", digest = "sha256:" + new string('a', 64) };
        var full = Asset($"ok-ww-win32-China-full-{tag}.zip");
        var release = ScriptPackageService.ReadRelease(ww, JsonSerializer.SerializeToElement(new { tag_name = tag,
            assets = new[] { Asset($"ok-ww-win32-China-update-{tag}.zip"), Asset($"ok-ww-win32-Global-full-{tag}.zip"), full } }), null);
        Check(release?.Package?.Name == $"ok-ww-win32-China-full-{tag}.zip", "regional full build");
        Check(ScriptPackageService.ReadRelease(ww, JsonSerializer.SerializeToElement(new { tag_name = tag, assets = new[] { full, full } }), null)?.Failure == "ambiguous_asset", "duplicate assets");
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
        if (mirrorDelivery is not false)
            throw new InvalidOperationException("An upstream transfer must not be marked as a mirror download.");
        await File.WriteAllBytesAsync(path, Payload(url.EndsWith(".exe", StringComparison.Ordinal)), token);
        return (true, "");
    }
}
