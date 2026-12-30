using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal static async Task CheckConfigurationAsync()
    {
        var fixture = new YomoriMcpServer();
        try { await fixture.ExerciseConfigurationAsync(); }
        finally
        {
            fixture._listenerCts.Dispose();
            var path = Path.Combine(fixture.PackageRoot, "config-fixture.json");
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(fixture.PackageRoot)) Directory.Delete(fixture.PackageRoot, true);
        }
    }

    private async Task ExerciseConfigurationAsync()
    {
        const string a = "alpha", b = "beta", c = "spare", d = "empty-target";
        var fixturePath = Path.Combine(PackageRoot, "config-fixture.json");
        _vm.ConfigStore = new ConfigManager(fixturePath);
        _vm.RdpSettings.Enabled = true;
        _vm.RdpSettings.ClientMode = ClientModes.Embedded;
        _vm.RdpSettings.RenderBackend = RenderBackends.Software;
        _vm.RdpSettings.Channels = [
            new() { Id = a, Name = "Alpha", User = "fixture-account-a" },
            new() { Id = b, Name = "Beta", User = "fixture-account-b" },
            new() { Id = c, Name = "Spare", Enabled = false },
            new() { Id = d, Name = "Empty target", User = "fixture-account-d" }
        ];
        TaskConfig TaskFor(string id, string channelId, int order) => new()
        {
            McpTaskId = id, TaskKind = TaskKinds.Script, Name = id, ScriptProjectId = "fixture-" + id,
            Enabled = true, ChannelId = channelId, Order = order, ScriptPath = @"X:\scripts\" + id + ".cmd",
            UseArgs = true, Args = "--daily",
        };
        var a1 = TaskFor("a1", a, 1);
        var a2 = TaskFor("a2", a, 2);
        var a3 = TaskFor("a3", a, 3);
        var b1 = TaskFor("b1", b, 4);
        _vm.HistoricalSource.AddRange([a1, a2, a3, b1]);
        _vm.ConfigStore.Save(_vm.Config, "fixture");

        async Task<JsonElement> Call(object args) => Data(await ConfigToolAsync(JsonSerializer.SerializeToElement(args)));
        static JsonElement Data(object reply)
        {
            var result = JsonSerializer.SerializeToElement(reply);
            if (result.TryGetProperty("structuredContent", out var data)) return data;
            return JsonSerializer.SerializeToElement(new { error = result.GetProperty("content")[0].GetProperty("text").GetString() });
        }
        static string Text(JsonElement result, string field) => result.GetProperty(field).GetString()!;
        static void Error(JsonElement result, string code)
            => Check(result.TryGetProperty("error", out var e) && e.GetString() == code, $"expected {code}: {result}");

        // Settings update works directly without expected_revision and even when channels are online.
        _syntheticOnline.Add(a);
        var savedOptions = await Call(new { action = "settings_update", patch = new
            { client_mode = "direct_gpu", event_line_limit = 222, audio_enabled = true, connect_timeout_seconds = 80 } });
        Check(Text(savedOptions.GetProperty("settings"), "render_backend") == "auto" &&
            _vm.ConfigStore.LoadExisting().Rdp.ClientMode == ClientModes.DirectGpu &&
            _vm.ConfigStore.LoadExisting().EventLineLimit == 222 && _vm.RefreshDisplayCalls == 1, "direct settings save");

        // Optional expected_revision still detects stale writes when explicitly provided.
        Error(await Call(new { action = "settings_update", expected_revision = new string('0', 64), patch = new { event_line_limit = 223 } }), "MCP_CONFIG_STALE");
        Error(await Call(new { action = "settings_update", patch = new { gfx_enabled = false } }), "MCP_CONFIG_INVALID_SETTING");

        var savedLook = await Call(new { action = "appearance_update", patch = new { theme = "dark", backdrop = "mica", backdrop_opacity = 45 } });
        Check(Text(savedLook.GetProperty("appearance"), "theme") == "dark" && _vm.ConfigStore.LoadExisting().BackdropOpacity == 45
            && _vm.RefreshAppearanceCalls == 1, "UI appearance persisted");

        var savedNotices = await Call(new { action = "notifications_update", patch = new { notify_on_task_done = true, notify_on_channel_done = false } });
        Check(savedNotices.GetProperty("notifications").GetProperty("notify_on_task_done").GetBoolean()
            && !_vm.ConfigStore.LoadExisting().Rdp.NotifyOnChannelDone, "notification choices persisted");

        var savedLayout = await Call(new { action = "layout_update", patch = new
        {
            mode = "main", main_channel_id = b, slot_order = new[] { b, a }, ratios = new Dictionary<string, double> { ["main:vertical"] = 0.65 },
        } });
        Check(Text(savedLayout.GetProperty("layout"), "main_channel_id") == b &&
            _vm.ConfigStore.LoadExisting().Window.SurfaceLayoutRatios["main:vertical"] == 0.65 && _vm.RefreshDisplayCalls == 2, "layout saved");

        // Channel create and direct removal without confirmation.
        var created = await Call(new { action = "channel_create", patch = new { name = "Draft", user = "draft-user" } });
        var draftId = Text(created.GetProperty("channel"), "id");
        var draftTask = TaskFor("draft-task", draftId, 1);
        _vm.HistoricalSource.Add(draftTask);
        _vm.HistoricalSource.Add(TaskConfig.CreateFinish(draftId, 2));
        var beforeRemove = _vm.HistoricalSource.ToArray();
        _vm.ChannelRemovalBusy = true;
        Error(await Call(new { action = "channel_remove", channel_id = draftId }), "MCP_CONFIG_BUSY");
        _vm.ChannelRemovalBusy = false;
        _vm.SaveOk = false;
        var denied = await Call(new { action = "channel_remove", channel_id = draftId });
        Check(denied.TryGetProperty("error", out _), "failed channel removal");
        _vm.SaveOk = true;
        var removed = await Call(new { action = "channel_remove", channel_id = draftId });
        Check(removed.GetProperty("removed_definitions").GetInt32() == 0 && beforeRemove.SequenceEqual(_vm.HistoricalSource),
            "channel removal never deletes definitions or historical rows");
        var rev = _vm.CalendarPlans.Read().Revision;
        foreach (var section in new[] { "tasks", "subtasks" })
        {
            var retired = await Call(new { action = "get", section, channel_id = a, task_id = "a1" });
            Check(retired.GetProperty("error").GetString()!.StartsWith("LEGACY_QUEUE_RETIRED"), "retired reads explain replacement");
        }
        foreach (var action in new[] { "task_create", "task_update", "task_move", "task_reorder", "task_remove",
            "subtask_create", "subtask_update", "subtask_reorder", "subtask_bind", "subtask_remove" })
        {
            var retired = await Call(new { action, channel_id = a, task_id = "a1", patch = new { name = "never" } });
            Check(retired.GetProperty("error").GetString()!.StartsWith("LEGACY_QUEUE_RETIRED"), "retired writes explain replacement");
        }
        Check(rev == _vm.CalendarPlans.Read().Revision && beforeRemove.SequenceEqual(_vm.HistoricalSource),
            "no shadow queue or implicit migration from old API");
        _vm.SaveOk = false;
        var originalHost = _vm.RdpSettings.Channels.Single(c => c.Id == a).Host;
        Error(await Call(new { action = "channel_update", channel_id = a, patch = new { host = "no-save" } }), "MCP_CONFIG_SAVE_FAILED");
        Check(_vm.RdpSettings.Channels.Single(c => c.Id == a).Host == originalHost, "failed settings edit rolls back");
        _vm.SaveOk = true;
    }
}
