using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class McpConfigurationChecks
{
    internal static Task Run()
    {
        var app = new AppConfig { McpEnabled = true };
        app.Rdp.ClientMode = ClientModes.DirectGpu;
        var before = McpConfiguration.Options.Capture(app);
        var updated = McpConfiguration.PatchOptions(before, Json("""{"show_embedded_rdp_fps":true,"event_line_limit":44,"shutdown_after_done":true}"""));
        Require(updated is { show_embedded_rdp_fps: true, event_line_limit: 44, shutdown_after_done: true }, "Options patch validates");
        Require(!app.ShowEmbeddedRdpFps && !app.ShutdownAfterDone, "Patch validation must not mutate live object");
        updated!.ApplyTo(app);
        Require(app.ShowEmbeddedRdpFps && app.EventLineLimit == 44 && app.ShutdownAfterDone && app.McpEnabled,
            "Patched settings apply cleanly");
        Require(McpConfiguration.PatchOptions(before, Json("""{"render_backend":"software"}""")) is null,
            "Software rendering cannot be written in direct GPU mode");
        Require(McpConfiguration.PatchOptions(before, Json("""{"event_line_limit":5001}""")) is null, "Reject out-of-range values");
        Require(McpConfiguration.PatchOptions(before, Json("""{"event_line_limit":"44"}""")) is null, "Reject typed coercion");
        Require(McpConfiguration.PatchOptions(before, Json("""{"show_embedded_rdp_fps":true,"show_embedded_rdp_fps":false}""")) is null,
            "Reject duplicate JSON fields");
        Require(!McpConfiguration.OptionalPage(Json("""{"limit":0}"""), out _, out _), "Validate page size");

        var channel = new RdpChannel { Id = "alpha", Name = "test", User = "demo-user", ExportPassword = "private-password",
            BridgePath = "private-bridge", Enabled = false };
        var summary = McpConfiguration.Channel.Capture(channel);
        var wire = JsonSerializer.Serialize(summary);
        Require(!wire.Contains("private-password") && wire.Contains("demo-user"),
            "Projection exposes channel user while never exposing passwords");
        var edited = McpConfiguration.PatchChannel(summary, Json("""{"desktop_width":1536,"name":"safe","enabled":true,"input_locked":false}"""), false);
        Require(edited is { desktop_width: 1536, name: "safe", enabled: true, input_locked: false } && channel.Name == "test", "Channel preview is pure");
        edited!.ApplyTo(channel);
        Require(channel.Name == "safe" && channel.Enabled && !channel.InputLocked, "Channel commit applies directly");
        Require(McpConfiguration.PatchChannel(summary, Json("""{"password":"x"}"""), false) is null, "No password writes");
        Require(McpConfiguration.FindExact(new[] { channel }, "ALPHA", c => c.Id) is null, "Exact stable channel ID only");
        Require(McpConfiguration.FindExact(new[] { channel, new RdpChannel { Id = "ALPHA" } }, "alpha", c => c.Id) is null,
            "Ambiguous channel ID is rejected");

        var a = new TaskConfig { McpTaskId = "a", Order = 1, ChannelId = "alpha", ScriptProjectId = "known",
            TaskKind = TaskKinds.Script, Enabled = true, Name = "a", ScriptPath = @"C:\Scripts\a.exe" };
        var b = a.Clone(); b.McpTaskId = "b"; b.Order = 2; b.Name = "b";
        var reordered = McpConfiguration.ValidateTaskOrder([a, b], Json("""["b","a"]"""));
        Require(reordered?.SequenceEqual([b, a]) == true && a.Order == 1 && b.Order == 2, "Enabled tasks can be reordered directly");
        Require(McpConfiguration.ValidateTaskOrder([a, b], Json("""["a","a"]""")) is null, "Duplicate task ID rejected");
        Require(McpConfiguration.ValidateTaskOrder([a, b], Json("""["a","different-channel"]""")) is null, "Unscoped task ID rejected");
        var patchedTask = McpConfiguration.PatchTask(a, "alpha", Json("""{"name":"renamed","script_path":"C:\\Scripts\\new.exe","args":"--run","timeout_minutes":45}"""));
        Require(patchedTask is { Name: "renamed", ScriptPath: @"C:\Scripts\new.exe", Args: "--run", UseArgs: true, TimeoutMinutes: 45 },
            "Full task fields editable via MCP");
        var createdSub = McpConfiguration.PatchSubtask(null, Json("""{"name":"step1","delay_seconds":10,"enabled":true,"script_path":"C:\\Scripts\\sub.exe","args":"-q"}"""));
        Require(createdSub is { Name: "step1", DelaySeconds: 10, Enabled: true, ScriptPath: @"C:\Scripts\sub.exe", Args: "-q" },
            "Subtasks can be created enabled with script path and args");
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
