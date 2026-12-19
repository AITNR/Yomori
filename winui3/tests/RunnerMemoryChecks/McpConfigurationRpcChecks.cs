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
            // This directory was created for this fresh fixture, never taken from a request.
            var path = Path.Combine(fixture.PackageRoot, "config-fixture.json");
            File.Delete(path);
            Directory.Delete(fixture.PackageRoot);
        }
    }

    private async Task ExerciseConfigurationAsync()
    {
        const string a = "alpha", b = "beta", c = "spare", d = "empty-target";
        var fixturePath = Path.Combine(PackageRoot, "config-fixture.json");
        _vm.ConfigStore = new ConfigManager(fixturePath);
        _vm.Config.McpAllowControl = true;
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
            Enabled = false, ChannelId = channelId, Order = order, ScriptPath = @"X:\fake-private-path\" + id + ".cmd",
            UseArgs = true, Args = "opaque-fixture-value",
        };
        var a1 = TaskFor("a1", a, 1);
        var a2 = TaskFor("a2", a, 2);
        var a3 = TaskFor("a3", a, 3);
        var b1 = TaskFor("b1", b, 4);
        _vm.Tasks.AddRange([a1, a2, a3, b1]);
        _vm.ConfigStore.Save(_vm.Config, "fixture");
        async Task<JsonElement> Read(object args) => Data(await ConfigReadAsync(JsonSerializer.SerializeToElement(args)));
        async Task<JsonElement> Edit(object args) => Data(await ConfigEditAsync(JsonSerializer.SerializeToElement(args)));
        static JsonElement Data(object reply)
        {
            var result = JsonSerializer.SerializeToElement(reply);
            if (result.TryGetProperty("structuredContent", out var data)) return data;
            return JsonSerializer.SerializeToElement(new { error = result.GetProperty("content")[0].GetProperty("text").GetString() });
        }
        static string Text(JsonElement result, string field) => result.GetProperty(field).GetString()!;
        static void Error(JsonElement result, string code)
            => Check(result.TryGetProperty("error", out var e) && e.GetString() == code, $"expected {code}: {result}");
        Task<JsonElement> Tasks(string id, int limit = 10)
            => Read(new { section = "tasks", channel_id = id, limit });
        Task<JsonElement> Detail(string id, string itemId)
            => Read(new { section = "tasks", channel_id = id, task_id = itemId });

        var s = await Read(new { section = "settings" });
        _syntheticOnline.Add(a);
        Error(await Edit(new { action = "settings_update", expected_revision = Text(s, "revision"), patch = new { client_mode = "direct_gpu" } }),
            "MCP_CONFIG_GRAPHICS_CHANNEL_ACTIVE");
        _syntheticOnline.Clear();
        var savedOptions = await Edit(new { action = "settings_update", expected_revision = Text(s, "revision"), patch = new
            { client_mode = "direct_gpu", event_line_limit = 222, audio_enabled = true, connect_timeout_seconds = 80 } });
        Check(Text(savedOptions.GetProperty("settings"), "render_backend") == "auto" &&
            _vm.ConfigStore.LoadExisting().Rdp.ClientMode == ClientModes.DirectGpu &&
            _vm.ConfigStore.LoadExisting().EventLineLimit == 222 && _vm.ConfigStore.LoadExisting().Rdp.ConnectTimeoutSeconds == 80
            && _vm.ConfigStore.LoadExisting().Rdp.AudioEnabled && _vm.RefreshDisplayCalls == 1, "new mode saved and normalized");
        Error(await Edit(new { action = "settings_update", expected_revision = Text(s, "revision"), patch = new { event_line_limit = 223 } }), "MCP_CONFIG_STALE");
        Error(await Edit(new { action = "settings_update", expected_revision = Text(savedOptions, "revision"), patch = new { gfx_enabled = false } }),
            "MCP_CONFIG_INVALID_SETTING");
        var look = await Read(new { section = "appearance" });
        var savedLook = await Edit(new { action = "appearance_update", expected_revision = Text(look, "revision"),
            patch = new { theme = "dark", backdrop = "mica", backdrop_opacity = 45 } });
        Check(Text(savedLook.GetProperty("appearance"), "theme") == "dark" && _vm.ConfigStore.LoadExisting().BackdropOpacity == 45
            && _vm.RefreshAppearanceCalls == 1, "UI appearance persisted");
        var notices = await Read(new { section = "notifications" });
        var savedNotices = await Edit(new { action = "notifications_update", expected_revision = Text(notices, "revision"),
            patch = new { notify_on_task_done = true, notify_on_channel_done = false } });
        Check(savedNotices.GetProperty("notifications").GetProperty("notify_on_task_done").GetBoolean()
            && !_vm.ConfigStore.LoadExisting().Rdp.NotifyOnChannelDone, "local notification choices persisted");
        var layout = await Read(new { section = "layout" });
        var savedLayout = await Edit(new { action = "layout_update", expected_revision = Text(layout, "revision"), patch = new
        {
            mode = "main", main_channel_id = b, slot_order = new[] { b, a }, ratios = new Dictionary<string,double> { ["main:vertical"] = 0.65 },
        } });
        Check(Text(savedLayout.GetProperty("layout"), "main_channel_id") == b &&
            _vm.ConfigStore.LoadExisting().Window.SurfaceLayoutRatios["main:vertical"] == 0.65 && _vm.RefreshDisplayCalls == 2, "layout saved and refreshed");
        Error(await Edit(new { action = "layout_update", expected_revision = Text(savedLayout, "revision"), patch = new { slot_order = new[] { "absent" } } }),
            "MCP_CONFIG_INVALID_LAYOUT");

        var channelPage = await Read(new { section = "channels", limit = 1 });
        var channel2 = await Read(new { section = "channels", limit = 1, cursor = Text(channelPage, "nextCursor") });
        Check(Text(channel2.GetProperty("items")[0], "id") == b, "channels can paginate across actual separate examples");
        var created = await Edit(new { action = "channel_create", expected_revision = Text(channelPage, "revision"), patch = new { name = "Draft" } });
        var draftId = Text(created.GetProperty("channel"), "id");
        Check(!_vm.ConfigStore.LoadExisting().Rdp.Channels.Single(ch => ch.Id == draftId).Enabled, "new draft is durably disabled");
        Error(await Read(new { section = "channels", limit = 1, cursor = Text(channelPage, "nextCursor") }), "MCP_CONFIG_INVALID_PAGE");
        var removeDraft = await Edit(new { action = "channel_remove", channel_id = draftId, expected_revision = Text(created, "revision") });
        var removed = await Edit(new { action = "channel_remove", channel_id = draftId, expected_revision = Text(created, "revision"),
            confirmation = Text(removeDraft, "confirmation") });
        Check(Text(removed, "status") == "removed" && _vm.ConfigStore.LoadExisting().Rdp.Channels.All(ch => ch.Id != draftId), "draft deletion must persist");

        var taskPage = await Tasks(a, 1);
        var task2 = await Read(new { section = "tasks", channel_id = a, limit = 1, cursor = Text(taskPage, "nextCursor") });
        Check(Text(task2.GetProperty("items")[0], "task_id") == "a2", "stable task ID on second page");
        var aDetail = await Detail(a, "a1");
        Check(Text(aDetail.GetProperty("details").GetProperty("task"), "task_id") == "a1" &&
            !aDetail.ToString().Contains("opaque-fixture-value") && !aDetail.ToString().Contains("fake-private-path"),
            "task detail uses stable ID and never serializes hidden bindings");
        Error(await Detail(a, "b1"), "MCP_CONFIG_INVALID_TASK");
        var reorder = await Edit(new { action = "task_reorder", channel_id = a, expected_revision = Text(aDetail, "revision"),
            task_ids = new[] { "a3", "a1", "a2" } });
        Check(Text(reorder.GetProperty("items")[0], "task_id") == "a3" &&
            _vm.ConfigStore.LoadExisting().Tasks.Where(t => t.ChannelId == a).OrderBy(t => t.Order).First().McpTaskId == "a3", "order must persist");
        Error(await Read(new { section = "tasks", channel_id = a, limit = 1, cursor = Text(taskPage, "nextCursor") }), "MCP_CONFIG_INVALID_PAGE");

        var target = await Tasks(d);
        var sourceRevision = Text(reorder, "revision");
        var targetRevision = Text(target, "revision");
        async Task<JsonElement> Move(string? confirmation = null, string? suppliedTarget = null)
            => confirmation is null
                ? await Edit(new { action = "task_move", channel_id = a, task_id = "a2", target_channel_id = d,
                    expected_revision = sourceRevision, target_revision = suppliedTarget ?? targetRevision })
                : await Edit(new { action = "task_move", channel_id = a, task_id = "a2", target_channel_id = d,
                    expected_revision = sourceRevision, target_revision = suppliedTarget ?? targetRevision, confirmation });
        Error(await Move(suppliedTarget: sourceRevision), "MCP_CONFIG_TARGET_STALE");
        var pin = Text(await Move(), "confirmation");
        Check(a2.ChannelId == a && _vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a2").ChannelId == a, "move preview must not mutate");
        _vm.CanEditScripts = false;
        Error(await Move(pin), "MCP_CONFIG_BUSY");
        _vm.CanEditScripts = true;
        _vm.SaveOk = false;
        Error(await Move(pin), "MCP_CONFIG_SAVE_FAILED");
        Check(a2.ChannelId == a && !_vm.Tasks.Any(t => t.ChannelId == d && t.IsFinishTask), "failed move restored scope and generated finish");
        _vm.SaveOk = true;
        Error(await Move(pin), "MCP_CONFIG_STALE_CONFIRMATION");
        Check(Text(await Move(Text(await Move(), "confirmation")), "status") == "moved", "approved move");
        var persisted = _vm.ConfigStore.LoadExisting();
        Check(persisted.Tasks.Single(t => t.McpTaskId == "a2").ChannelId == d &&
            persisted.Tasks.Any(t => t.ChannelId == d && t.IsFinishTask && t.PostTaskAction == SessionFinishModes.Keep),
            "approved move and safe default finish persisted");
        Error(await Detail(a, "a2"), "MCP_CONFIG_INVALID_TASK");

        aDetail = await Detail(a, "a1");
        var child1 = await Edit(new { action = "subtask_create", channel_id = a, task_id = "a1", expected_revision = Text(aDetail, "revision"),
            patch = new { name = "First", delay_seconds = 11 } });
        var id1 = Text(child1.GetProperty("items")[0], "id");
        Check(!child1.GetProperty("items")[0].GetProperty("enabled").GetBoolean() && !child1.GetProperty("items")[0].GetProperty("bound").GetBoolean(),
            "new child is unbound and disabled");
        var child2 = await Edit(new { action = "subtask_create", channel_id = a, task_id = "a1", expected_revision = Text(child1, "revision"),
            patch = new { name = "Second", delay_seconds = 12 } });
        var id2 = Text(child2.GetProperty("items")[1], "id");
        child2 = await Edit(new { action = "subtask_update", channel_id = a, task_id = "a1", subtask_id = id2,
            expected_revision = Text(child2, "revision"), patch = new { name = "Later", delay_seconds = 25 } });
        Check(_vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a1").Subtasks
            .Single(step => step.Id == id2) is { Name: "Later", DelaySeconds: 25 }, "child metadata saved through handler");
        Error(await Edit(new { action = "subtask_update", channel_id = a, task_id = "a1", subtask_id = id1,
            expected_revision = Text(child2, "revision"), patch = new { enabled = true } }), "MCP_CONFIG_SUBTASK_ACTIVATION_REQUIRES_UI");
        Error(await Edit(new { action = "subtask_update", channel_id = a, task_id = "a1", subtask_id = id1,
            expected_revision = Text(child2, "revision"), patch = new { script_path = "unapproved" } }), "MCP_CONFIG_INVALID_SUBTASK_FIELDS");
        Directory.CreateDirectory(McpMaterialRoot);
        const string goodId = "0123456789abcdef0123456789abcdef", badId = "aa11223344556677aa11223344556677";
        const string annotated = """
            {"version":2,"window":{"process":"notepad.exe","titleContains":"Synthetic fixture"},
             "imageSize":{"w":300,"h":200},"coordinateSpace":"windowRect",
             "steps":[{"kind":"annotated","xRel":0.5,"yRel":0.5,"ms":0}]}
            """;
        var goodPath = Path.Combine(McpMaterialRoot, goodId + ".json");
        var badPath = Path.Combine(McpMaterialRoot, badId + ".json");
        File.WriteAllText(goodPath, annotated);
        File.WriteAllText(badPath, annotated.Replace("\"ms\":0", "\"ms\":0,\"script\":\"unused\""));
        try
        {
            var materials = await Read(new { section = "materials", limit = 1 });
            Check(Text(materials.GetProperty("items")[0], "material_id") == goodId &&
                materials.GetProperty("total").GetInt32() == 1 && !materials.ToString().Contains("notepad.exe"),
                "whitelist material list omits path and private profile");
            var rev = Text(child2, "revision");
            Task<JsonElement> Bind(string materialId, string? confirmation = null)
            {
                var fields = new Dictionary<string, object> { ["action"] = "subtask_bind", ["channel_id"] = a,
                    ["task_id"] = "a1", ["subtask_id"] = id1, ["material_id"] = materialId, ["expected_revision"] = rev };
                if (confirmation is not null) fields["confirmation"] = confirmation;
                return Edit(fields);
            }
            Error(await Bind("../" + goodId), "MCP_CONFIG_INVALID_SUBTASK_MATERIAL");
            Error(await Bind(badId), "MCP_CONFIG_INVALID_SUBTASK_MATERIAL");
            var bind = await Bind(goodId);
            Check(Text(bind, "status") == "confirmation_required" && a1.Subtasks.All(step => step.ProfilePath.Length == 0),
                "binding preview did not persist");
            File.WriteAllText(goodPath, annotated.Replace("0.5", "0.6"));
            Error(await Bind(goodId, Text(bind, "confirmation")), "MCP_CONFIG_STALE_CONFIRMATION");
            bind = await Bind(goodId);
            var bound = await Bind(goodId, Text(bind, "confirmation"));
            var savedChild = _vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a1").Subtasks.Single(step => step.Id == id1);
            Check(savedChild.ProfilePath == goodPath && !savedChild.Enabled, "approved safe binding persisted, still disabled");
            var activate = await Edit(new { action = "subtask_enable", channel_id = a, task_id = "a1", subtask_id = id1,
                expected_revision = Text(bound, "revision") });
            var active = await Edit(new { action = "subtask_enable", channel_id = a, task_id = "a1", subtask_id = id1,
                expected_revision = Text(bound, "revision"), confirmation = Text(activate, "confirmation") });
            Check(_vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a1").Subtasks.Single(step => step.Id == id1).Enabled
                && !a1.Enabled, "only the child is enabled, parent remains disabled");
            child2 = await Edit(new { action = "subtask_update", channel_id = a, task_id = "a1", subtask_id = id1,
                expected_revision = Text(active, "revision"), patch = new { enabled = false } });
        }
        finally
        {
            File.Delete(goodPath);
            File.Delete(badPath);
            Directory.Delete(McpMaterialRoot);
        }
        var children = await Edit(new { action = "subtask_reorder", channel_id = a, task_id = "a1", expected_revision = Text(child2, "revision"),
            subtask_ids = new[] { id2, id1 } });
        var firstPage = await Read(new { section = "subtasks", channel_id = a, task_id = "a1", limit = 1 });
        var secondPage = await Read(new { section = "subtasks", channel_id = a, task_id = "a1", limit = 1, cursor = Text(firstPage, "nextCursor") });
        Check(Text(firstPage.GetProperty("items")[0], "id") == id2 && Text(secondPage.GetProperty("items")[0], "id") == id1, "child pagination and reorder");
        var removal = await Edit(new { action = "subtask_remove", channel_id = a, task_id = "a1", subtask_id = id1, expected_revision = Text(children, "revision") });
        Check(_vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a1").Subtasks.Count == 2, "subtask preview did not write");
        var remaining = await Edit(new { action = "subtask_remove", channel_id = a, task_id = "a1", subtask_id = id1,
            expected_revision = Text(children, "revision"), confirmation = Text(removal, "confirmation") });
        Check(remaining.GetProperty("total").GetInt32() == 1 &&
            _vm.ConfigStore.LoadExisting().Tasks.Single(t => t.McpTaskId == "a1").Subtasks.Single().Id == id2, "approved child deletion persisted");
    }
}
