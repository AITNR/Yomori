using System.IO.Compression;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// Link the production handlers and archive installer. Only the UI, HTTP transport and release source are fakes.
public sealed partial class YomoriMcpServer
{
    private readonly string PackageRoot = Directory.CreateTempSubdirectory("yomori-script-check-").FullName;
    private readonly object _lifecycleGate = new();
    private readonly CancellationTokenSource _listenerCts = new();
    private readonly TestVm _vm = new();
    private static void _log(string text) => Console.WriteLine(text);
    private static object Ok(object data) => new { structuredContent = data };
    private static Task<T> OnUiAsync<T>(Func<T> fn) => Task.FromResult(fn());
    private sealed class TestVm
    {
        internal AppConfig Config { get; } = new();
        internal RdpConfig RdpSettings => Config.Rdp;
        internal List<TaskConfig> Tasks => Config.Tasks;
        internal bool CanEditScripts = true;
        internal bool SaveOk = true;
        internal Func<bool> Undo = () => false;
        internal bool SaveScriptEdit(TaskConfig? current, TaskConfig draft, string diagnosticId) => ScriptSetup.SaveEdit(
            Tasks, Config.Rdp.Channels, current, draft, () => SaveOk, out Undo);
    }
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
        Status(await Call(package, new { action = "download", projectId = "sra" }), "manual_required");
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
    internal static bool BlockDownload;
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
            _ => throw new InvalidOperationException("Unexpected repository"),
        };
        var url = $"https://github.com/{repository}/releases/download/{Version}/{name}";
        return Task.FromResult<JsonDocument?>(JsonSerializer.SerializeToDocument(new
            { tag_name = Version, assets = new[] { new { name, browser_download_url = url } } }));
    }
    internal static async Task<(bool Ok, string Message)> DownloadAsync(string url, string path,
        UpdateNetworkSettings network, IProgress<double> progress, CancellationToken token, TimeSpan timeout,
        string? expectedSha256, string? correlation = null)
    {
        if (BlockDownload) await Task.Delay(Timeout.Infinite, token);
        if (url.EndsWith(".exe", StringComparison.Ordinal)) File.Copy(Environment.ProcessPath!, path);
        else
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(Environment.ProcessPath!, OneDragonInstallation.RuntimeLauncher);
        }
        return (true, "");
    }
}
