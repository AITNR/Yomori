using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class McpConfigurationChecks
{
    internal static Task Run()
    {
        var app = new AppConfig { McpEnabled = true, McpAllowControl = false };
        app.Rdp.ClientMode = ClientModes.DirectGpu;
        var before = McpConfiguration.Options.Capture(app);
        var updated = McpConfiguration.PatchOptions(before, Json("""{"show_embedded_rdp_fps":true,"event_line_limit":44}"""));
        Require(updated is { show_embedded_rdp_fps: true, event_line_limit: 44 }, "Public fields must validate");
        Require(!app.ShowEmbeddedRdpFps, "Patch validation must not mutate the live object");
        updated!.ApplyTo(app);
        Require(app.ShowEmbeddedRdpFps && app.EventLineLimit == 44 && !app.McpAllowControl && app.McpEnabled,
            "Only approved settings may be applied");
        Require(McpConfiguration.PatchOptions(before, Json("""{"render_backend":"software"}""")) is null,
            "Software rendering cannot be written in direct GPU mode");
        Require(McpConfiguration.PatchOptions(before, Json("""{"event_line_limit":5001}""")) is null, "Reject out-of-range values");
        Require(McpConfiguration.PatchOptions(before, Json("""{"event_line_limit":"44"}""")) is null, "Reject typed coercion");
        Require(McpConfiguration.PatchOptions(before, Json("""{"show_embedded_rdp_fps":true,"show_embedded_rdp_fps":false}""")) is null,
            "Reject duplicate JSON fields");
        Require(McpConfiguration.PatchOptions(before, Json("""{"mcp_allow_control":true}""")) is null, "No privilege changes");
        Require(McpConfiguration.PatchOptions(before, Json("""{"shutdown_after_done":true}""")) is null, "No shutdown changes");
        Require(!McpConfiguration.OptionalPage(Json("""{"limit":0}"""), out _, out _), "Validate page size");

        var channel = new RdpChannel { Id = "alpha", Name = "test", User = "hidden-user", ExportPassword = "private-example",
            BridgePath = "private-bridge", Enabled = false };
        var summary = McpConfiguration.Channel.Capture(channel);
        var wire = JsonSerializer.Serialize(summary);
        Require(!wire.Contains("hidden-user") && !wire.Contains("private-example") && !wire.Contains("private-bridge"),
            "Projection contains no account, credentials or bridge path");
        var edited = McpConfiguration.PatchChannel(summary, Json("""{"desktop_width":1536,"name":"safe"}"""), false);
        Require(edited is { desktop_width: 1536, name: "safe" } && channel.Name == "test", "Channel preview is pure");
        edited!.ApplyTo(channel);
        Require(channel.Name == "safe" && channel.InputLocked == summary.input_locked && channel.User == "hidden-user",
            "Channel commit leaves identity and input protection untouched");
        Require(McpConfiguration.PatchChannel(summary, Json("""{"password":"x"}"""), false) is null, "No password writes");
        Require(McpConfiguration.PatchChannel(summary, Json("""{"input_locked":false}"""), false) is null, "No bypass of input lock");
        Require(McpConfiguration.PatchChannel(summary with { configured = false }, Json("""{"enabled":true}"""), false) is null,
            "An unconfigured channel cannot be enabled");
        Require(McpConfiguration.FindExact(new[] { channel }, "ALPHA", c => c.Id) is null, "Exact stable channel ID only");
        Require(McpConfiguration.FindExact(new[] { channel, new RdpChannel { Id = "ALPHA" } }, "alpha", c => c.Id) is null,
            "Ambiguous channel ID is rejected");

        var a = new TaskConfig { McpTaskId = "a", Order = 1, ChannelId = "alpha", ScriptProjectId = "known",
            TaskKind = TaskKinds.Script, Enabled = false, Name = "a" };
        var b = a.Clone(); b.McpTaskId = "b"; b.Order = 2; b.Name = "b";
        Require(!McpConfiguration.CanRemoveChannel(summary, true, []), "Never delete an active channel");
        Require(!McpConfiguration.CanRemoveChannel(summary, false, [a]), "Never cascade to referenced tasks");
        Require(McpConfiguration.CanRemoveChannel(summary, false, []), "An unreferenced disabled channel passes reference gate");
        var reordered = McpConfiguration.ValidateTaskOrder([a, b], Json("""["b","a"]"""));
        Require(reordered?.SequenceEqual([b, a]) == true && a.Order == 1 && b.Order == 2, "Reorder validation is pure");
        Require(McpConfiguration.ValidateTaskOrder([a, b], Json("""["a","a"]""")) is null, "Duplicate task ID rejected");
        Require(McpConfiguration.ValidateTaskOrder([a, b], Json("""["a","different-channel"]""")) is null, "Unscoped task ID rejected");
        Require(McpConfiguration.PatchTask(a, Json("""{"command":"blocked"}""")) is null, "No arbitrary command writes");
        Require(McpConfiguration.PatchTask(a, Json("""{"enabled":true}""")) is null, "No activation without an entry");
        b.Enabled = true;
        Require(McpConfiguration.ValidateTaskOrder([a, b], Json("""["b","a"]""")) is null, "Never reorder an enabled task");
        return Task.CompletedTask;
    }

    private static JsonElement Json(string value)
    {
        using var doc = JsonDocument.Parse(value);
        return doc.RootElement.Clone();
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
