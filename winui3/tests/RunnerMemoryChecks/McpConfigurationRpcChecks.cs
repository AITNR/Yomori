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
        _vm.Tasks.AddRange([a1, a2, a3, b1]);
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
        _vm.Tasks.Add(draftTask);
        _vm.Tasks.Add(TaskConfig.CreateFinish(draftId, 2));
        var beforeRemove = _vm.Tasks.ToArray();
        _vm.ChannelRemovalBusy = true;
        Error(await Call(new { action = "channel_remove", channel_id = draftId }), "MCP_CONFIG_BUSY");
        _vm.ChannelRemovalBusy = false;
        _vm.SaveOk = false;
        Error(await Call(new { action = "channel_remove", channel_id = draftId }), "MCP_CONFIG_SAVE_FAILED");
        Check(beforeRemove.SequenceEqual(_vm.Tasks) && _vm.RdpSettings.Channels.Any(ch => ch.Id == draftId),
            "failed cascade restores tasks and channel");
        _vm.SaveOk = true;
        var removed = await Call(new { action = "channel_remove", channel_id = draftId });
        Check(removed.GetProperty("removed_tasks").GetInt32() == 2 && _vm.Tasks.All(t => t.ChannelId != draftId),
            "cascade includes finish row exactly once");
        Check(Text(removed, "status") == "removed" && _vm.ConfigStore.LoadExisting().Rdp.Channels.All(ch => ch.Id != draftId), "direct channel removal");

        // Task reading exposes real script_path and args.
        var aDetail = await Call(new { action = "get", section = "tasks", channel_id = a, task_id = "a1" });
        var detailTask = aDetail.GetProperty("details").GetProperty("task");
        Check(Text(detailTask, "script_path") == @"X:\scripts\a1.cmd" && Text(detailTask, "args") == "--daily",
            "task detail exposes script path and arguments");

        // Task creation, update, reorder, move and delete all work directly on enabled tasks.
        var createdTask = await Call(new { action = "task_create", channel_id = a, patch = new { name = "manual", script_path = @"C:\Tools\run.exe", args = "-v" } });
        var manualId = Text(createdTask.GetProperty("details").GetProperty("task"), "task_id");
        Check(_vm.Tasks.Any(t => t.McpTaskId == manualId && t.Enabled && t.ScriptPath == @"C:\Tools\run.exe"), "direct task creation");

        var updatedTask = await Call(new { action = "task_update", channel_id = a, task_id = "a1", patch = new { name = "A1-New", args = "--fast" } });
        Check(Text(updatedTask.GetProperty("details").GetProperty("task"), "name") == "A1-New" && a1.Args == "--fast", "direct enabled task update");

        var reordered = await Call(new { action = "task_reorder", channel_id = a, task_ids = new[] { "a3", "a1", "a2", manualId } });
        Check(Text(reordered.GetProperty("items")[0], "task_id") == "a3", "direct enabled task reorder");

        var moved = await Call(new { action = "task_move", channel_id = a, task_id = "a2", target_channel_id = d });
        Check(Text(moved, "status") == "moved" && a2.ChannelId == d, "direct enabled task move without confirmation");

        await Call(new { action = "task_remove", channel_id = a, task_id = manualId });
        Check(_vm.Tasks.All(t => t.McpTaskId != manualId), "direct task removal without confirmation");

        // Subtask create, update, bind and remove directly on enabled task and online channel.
        var subPage = await Call(new { action = "subtask_create", channel_id = a, task_id = "a1",
            patch = new { name = "click-ok", delay_seconds = 5, enabled = true, script_path = @"C:\Tools\sub.exe" } });
        var subId = Text(subPage.GetProperty("items")[0], "id");
        var subUpd = await Call(new { action = "subtask_update", channel_id = a, task_id = "a1", subtask_id = subId,
            patch = new { name = "click-ok-2", delay_seconds = 12 } });
        Check(Text(subUpd.GetProperty("items")[0], "name") == "click-ok-2", "direct subtask update");

        Directory.CreateDirectory(McpMaterialRoot);
        var materialGuid = Guid.NewGuid().ToString("N");
        var materialFile = Path.Combine(McpMaterialRoot, materialGuid + ".json");
        File.WriteAllText(materialFile, """{"version":2,"window":{"process":"game.exe","titleContains":"Game"},"imageSize":{"w":1920,"h":1080},"coordinateSpace":"windowRect","steps":[{"kind":"annotated","xRel":0.5,"yRel":0.5,"ms":0}]}""");
        var materials = await Call(new { action = "get", section = "materials" });
        var materialId = Text(materials.GetProperty("items")[0], "material_id");
        Check(materialId == materialGuid, "material discovery returns material_id");
        var bound = await Call(new { action = "subtask_bind", channel_id = a, task_id = "a1", subtask_id = subId, material_id = materialId });
        Check(bound.GetProperty("items")[0].GetProperty("bound").GetBoolean(), "direct subtask bind");

        var subRemoved = await Call(new { action = "subtask_remove", channel_id = a, task_id = "a1", subtask_id = subId });
        Check(subRemoved.GetProperty("total").GetInt32() == 0, "direct subtask removal");

        // Save failure still rolls back in-memory mutations.
        _vm.SaveOk = false;
        Error(await Call(new { action = "task_update", channel_id = a, task_id = "a1", patch = new { name = "ShouldRollback" } }), "MCP_CONFIG_SAVE_FAILED");
        Check(a1.Name == "A1-New", "failed save rolls back");
        _vm.SaveOk = true;
    }
}
