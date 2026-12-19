using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal static async Task CheckManagedScriptSettingsAsync()
    {
        var fixture = new YomoriMcpServer();
        try { await fixture.ExerciseManagedScriptSettingsAsync(); }
        finally
        {
            fixture._listenerCts.Dispose();
            File.Delete(Path.Combine(fixture.PackageRoot, "managed-settings-config.json"));
            Directory.Delete(fixture.PackageRoot);
        }
    }

    private async Task ExerciseManagedScriptSettingsAsync()
    {
        var local = new LocalMcpAccess(null);
        var locked = new LocalMcpAccess("fixture");
        foreach (var tool in new[] { "yomori_config_edit", "yomori_conditional_queue", "yomori_channel_agent" })
        {
            Check(local.ControlError(tool, true, null) == null && locked.ControlError(tool, true, "Bearer fixture") == null,
                "optional local token and configured bearer: " + tool);
            Check(locked.ControlError(tool, true, null) != null && locked.ControlError(tool, true, "Bearer wrong") != null
                && local.ControlError(tool, false, null) != null, "malformed or unauthorized call rejected: " + tool);
        }
        Check(!LocalMcpAccess.QueueActionAllowed(false, "start") && !LocalMcpAccess.QueueActionAllowed(false, "group_start")
            && LocalMcpAccess.QueueActionAllowed(false, "receipt") && LocalMcpAccess.QueueActionAllowed(false, "cancel")
            && LocalMcpAccess.QueueActionAllowed(true, "start"), "disabled queue can still reconcile receipts");
        var endpointCheck = new IPEndPoint(IPAddress.Loopback, 23100);
        Check(!LocalMcpAccess.Accept(endpointCheck, endpointCheck, 23100, "other:23100", null)
            && !LocalMcpAccess.Accept(endpointCheck, endpointCheck, 23100, "localhost:23100", "null")
            && !LocalMcpAccess.Accept(endpointCheck, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 80), 23100, "localhost:23100", null),
            "anonymous mode remains local without browser origins");
        var adapter = new ScriptSettingsAdapter("fixture", "2", ["simple"], "quality", ["low", "high"], (v, _) => v);
        Check(adapter.TryRead(JsonSerializer.SerializeToElement(new { quality = "high" }), out var q) && q == "high"
            && !adapter.TryRead(JsonSerializer.SerializeToElement(new { quality = "high", path = "bad" }), out _), "adapter-owned field");
        var binary = Environment.ProcessPath ?? throw new InvalidOperationException("Fixture apphost missing.");
        Check(Path.GetFileName(binary).Contains("RunnerMemoryChecks", StringComparison.OrdinalIgnoreCase), "fixture must use its own benign Windows apphost");
        const string c = "fixture-chan", t = "fixture-task";
        const string script = "okww-dualpc", preset = "daily-activity-v1";
        string version = "1.0.0", path = Path.Combine(PackageRoot, "managed-settings-config.json");
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(binary))).ToLowerInvariant();
        var enrolled = new ManagedScriptProfile(c, t, script, preset, version, hash, "chenxin", null);
        _vm.ConfigStore = new(path);
        _vm.Config.McpAllowControl = true;
        _vm.Config.Rdp.Channels = [new() { Id = c, User = "fixture-account", Host = "localhost", Enabled = true }];
        _vm.Config.ManagedScriptProfiles = [enrolled];
        _vm.Tasks.Add(new() { ChannelId = c, McpTaskId = t, ScriptPath = binary, WaitMode = WaitModes.DirectProcess, CloseGameOnScriptExit = false });
        _vm.ConfigStore.Save(_vm.Config, "isolated-managed-settings-fixture");
        var original = await File.ReadAllBytesAsync(path);
        // A private ephemeral TCP transport links the actual C# read/edit handlers. No WinUI window or game is involved.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mcp/");
        async Task<JsonElement> Rpc(string name, object arguments)
        {
            var wire = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
            var responseTask = http.PostAsync(endpoint, new StringContent(wire, System.Text.Encoding.UTF8, "application/json"));
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            var length = -1;
            for (int i = 0; i < 32; i++)
            {
                var header = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (string.IsNullOrEmpty(header)) break;
                if (header.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(header.AsSpan(16), System.Globalization.CultureInfo.InvariantCulture);
            }
            Check(length is > 0 and < 16384, "fixture uses Content-Length HTTP transport");
            var request = new char[length];
            Check(await reader.ReadBlockAsync(request.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == length, "received whole request");
            using var parsed = JsonDocument.Parse(request);
            var p = parsed.RootElement.GetProperty("params");
            var a = p.GetProperty("arguments");
            var reply = p.GetProperty("name").GetString() == "yomori_config" ? await ConfigReadAsync(a) : await ConfigEditAsync(a);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, result = reply });
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(bytes);
            using var response = await responseTask;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("result");
        }
        Task<JsonElement> Read(string scope = c, string selectedPreset = preset) => Rpc("yomori_config", new
            { section = "script_settings", channel_id = scope, task_id = t, script_id = script, preset_id = selectedPreset });
        Task<JsonElement> Edit(string rev, string action, object? patch = null, string? confirmation = null)
        {
            var fields = new Dictionary<string, object> { ["action"] = action, ["channel_id"] = c, ["task_id"] = t,
                ["script_id"] = script, ["preset_id"] = preset, ["expected_revision"] = rev };
            if (patch is not null) fields.Add("patch", patch);
            if (confirmation is not null) fields.Add("confirmation", confirmation);
            return Rpc("yomori_config_edit", fields);
        }
        static JsonElement Data(JsonElement body) => body.GetProperty("structuredContent");
        static string Field(JsonElement data, string key) => data.GetProperty(key).GetString()!;
        static bool IsError(JsonElement body, string code) => body.TryGetProperty("isError", out var e) && e.GetBoolean()
            && Field(body.GetProperty("content")[0], "text") == code;
        const string update = "script_settings_update", rollback = "script_settings_rollback";
        var initial = Data(await Read());
        Check(initial.GetProperty("confirm_edits").GetBoolean() && Field(initial, "applies_to") == "conditional_queue",
            "legacy profiles keep confirmations and disclose scope");
        var rev0 = Field(initial, "revision");
        Check(Field(initial.GetProperty("settings"), "tacet_domain") == "chenxin"
            && !initial.GetRawText().Contains(binary, StringComparison.OrdinalIgnoreCase)
            && !initial.GetRawText().Contains(hash, StringComparison.Ordinal)
            && !initial.GetRawText().Contains("fixture-account", StringComparison.Ordinal), "thin initial read contains no raw path, entry hash or account");
        Check(IsError(await Read("other"), "MCP_SCRIPT_SETTINGS_NOT_ENROLLED")
            && IsError(await Read(c, "other"), "MCP_SCRIPT_SETTINGS_NOT_ENROLLED"), "reject cross-scope and mismatched preset");
        Check(IsError(await Edit(rev0, update, new { use_stamina_cubes = true }), "MCP_SCRIPT_SETTINGS_FIELD_NOT_ALLOWED")
            && IsError(await Edit(rev0, update, new { tacet_domain = "chenxin && cmd" }), "MCP_SCRIPT_SETTINGS_FIELD_NOT_ALLOWED"), "unknown and unsafe typed options denied");
        var change = new { tacet_domain = "fangqing-xifeng" };
        var task = _vm.Tasks.Single(x => x.McpTaskId == t);
        task.UseArgs = true;
        Check(IsError(await Edit(rev0, update, change), "MCP_SCRIPT_SETTINGS_CONFLICT_ARGUMENTS"), "reject before preview");
        task.UseArgs = false;
        _vm.Config.McpAllowControl = false;
        Check(IsError(await Edit(rev0, update, change), "MCP_CONFIG_CONTROL_DISABLED"), "read-only still enforced");
        _vm.Config.McpAllowControl = true;
        var preview = Data(await Edit(rev0, update, change));
        Check(Field(preview, "status") == "confirmation_required" && (await File.ReadAllBytesAsync(path)).SequenceEqual(original), "preview does not save or execute");
        await File.AppendAllTextAsync(path, " ");
        Check(IsError(await Edit(rev0, update, change, Field(preview, "confirmation")), "MCP_CONFIG_STALE_CONFIRMATION"), "confirmation refused if actual disk changed");
        var preview2 = Data(await Edit(rev0, update, change));
        var changed = Data(await Edit(rev0, update, change, Field(preview2, "confirmation")));
        var rev1 = Field(changed, "revision");
        Check(rev1 != rev0 && Field(changed.GetProperty("settings"), "tacet_domain") == "fangqing-xifeng"
            && _vm.ConfigStore.LoadExisting().ManagedScriptProfiles?.Single().Domain == "fangqing-xifeng", "save confirmed typed value and read actual config back");
        Check(IsError(await Edit(rev0, update, change, Field(preview2, "confirmation")), "MCP_SCRIPT_SETTINGS_STALE"), "stale writer cannot replay");
        var frozen = _vm.Config.ManagedScriptProfiles!.Single();
        var renewed = ManagedScriptSettings.Reauthorize(enrolled, frozen);
        Check(renewed.Domain == frozen.Domain && renewed.PreviousDomain == "chenxin" && renewed.RevisionSequence > frozen.RevisionSequence,
            "reauthorizing preserves rollback");
        List<ManagedScriptProfile> duplicates = [enrolled, renewed with { TaskId = t.ToUpperInvariant() }];
        Check(ManagedScriptSettings.Revoke(duplicates, t) == 2 && duplicates.Count == 0, "revocation removes all aliases");
        var archive = Path.Combine(PackageRoot, "outer");
        var inner = Directory.CreateDirectory(Path.Combine(archive, "nested", "release")).FullName;
        try { Check(ScriptPackageService.UpdateArchiveRoot(archive, default) == inner, "upgrade binding strips nested archive wrappers"); }
        finally { Directory.Delete(archive, true); }
        var back = Data(await Edit(rev1, rollback));
        var restored = Data(await Edit(rev1, rollback, confirmation: Field(back, "confirmation")));
        Check(Field(restored, "revision") != rev0 && Field(restored.GetProperty("settings"), "tacet_domain") == "chenxin"
            && _vm.ConfigStore.LoadExisting().ManagedScriptProfiles?.Single().Domain == "chenxin", "explicit rollback restores value but not obsolete revision");
        Check(ManagedScriptSettings.CheckEntry(frozen, binary)
            && !ManagedScriptSettings.CheckEntry(frozen with { EntrySha256 = new string('0', 64) }, binary)
            && !ManagedScriptSettings.CheckEntry(frozen, binary + ":alternate"), "no changed executable or alternate stream");
        using var benign = Process.Start(new ProcessStartInfo(binary, ManagedScriptSettings.Arguments(frozen))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        using var observation = JsonDocument.Parse(await benign.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await benign.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(benign.ExitCode == 0 && Field(observation.RootElement, "domain") == "fangqing-xifeng"
            && Field(observation.RootElement, "revision") == rev1
            && observation.RootElement.GetProperty("fixture").GetBoolean(), "approved frozen revision reaches only benign process even after later rollback");

        var active = _vm.Config.ManagedScriptProfiles!.Single();
        _vm.Config.McpConfirmScriptEdits = false;
        _vm.Config.McpConditionalQueue = true;
        _vm.Config.ManagedScriptProfiles.AddRange(Enumerable.Range(1, 34).Select(i => active with { TaskId = "other-" + i }));
        _vm.ConfigStore.Save(_vm.Config, "bulk-profile-test");
        var page = Data(await Rpc("yomori_config", new { section = "script_settings", channel_id = c, limit = 2 }));
        Check(page.GetProperty("total").GetInt32() == 35 && page.GetProperty("items").GetArrayLength() == 2, "profiles page beyond 32");
        var direct = Data(await Edit(Field(restored, "revision"), update, change));
        var saved = _vm.ConfigStore.LoadExisting();
        Check(!saved.McpConfirmScriptEdits && saved.McpConditionalQueue && saved.ManagedScriptProfiles?.Count == 35
            && Field(direct.GetProperty("settings"), "tacet_domain") == "fangqing-xifeng", "direct typed edit and reload");
        Check(!RefreshManagedBindings(new(script, "99.0.0", binary, hash, hash))
            && !RefreshManagedBindings(new(script, version, binary, new string('0', 64), hash)), "no implicit incompatible upgrade");
        Check(RefreshManagedBindings(new(script, version, binary, hash, hash))
            && IsError(await Edit(Field(direct, "revision"), rollback), "MCP_SCRIPT_SETTINGS_STALE"), "compatible refresh invalidates old revision");
        var large = Path.Combine(PackageRoot, "large.exe");
        try
        {
            using (var stream = File.Create(large)) { stream.Write("MZ"u8); stream.SetLength(33 * 1024 * 1024); }
            Check(ManagedScriptSettings.EntryDigest(large) is { Length: 64 }, "large wrapper digest streams");
            task.ScriptPath = large;
            Check(IsError(await Read(), "MCP_SCRIPT_SETTINGS_ENTRY_CHANGED"), "changed wrapper requires local review");
        }
        finally { File.Delete(large); }
    }
}
