using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// Actual request-side handler with synthetic Windows checks. No task is registered on the host.
public sealed partial class YomoriMcpServer
{
    private bool _fixtureRegistered;
    private int _fixtureLoginWrites;
    private string _fixturePayloadDigest = "first";
    private AgentInspection InspectAgent(AgentTarget target) => !target.Local
        ? new("remote_requires_local_check", null, null, null, null, null, null, null, null)
        : new(_fixtureRegistered ? "registered" : "can_register", true, true, true, "fixture-private-product-path",
            _fixturePayloadDigest, 124, "Disconnected", "fixture-private-arguments");

    private bool CreateAgentLogin(AgentTarget target, string payload, string arguments)
    {
        if (_fixtureRegistered || target.Id != "mcp-local" || payload != "fixture-private-product-path")
            throw new InvalidOperationException("unexpected or repeated login task");
        _fixtureLoginWrites++;
        _fixtureRegistered = true;
        return true;
    }

    internal static async Task CheckChannelAgentAsync()
    {
        var fixture = new YomoriMcpServer();
        try { await fixture.ExerciseChannelAgentAsync(); }
        finally
        {
            fixture._listenerCts.Dispose();
            Directory.Delete(fixture.PackageRoot);
        }
    }

    private async Task ExerciseChannelAgentAsync()
    {
        _vm.Config.McpAllowControl = true;
        _vm.RdpSettings.Channels = [
            new() { Id = "mcp-local", Host = "127.0.0.1", User = "private-target-user", AgentPort = 23155, Enabled = true },
            new() { Id = "mcp-remote", Host = "other.example", User = "private-remote-user", AgentPort = 23156, Enabled = true },
        ];
        async Task<JsonElement> Call(object args) => JsonSerializer.SerializeToElement(
            await ChannelAgentAsync(JsonSerializer.SerializeToElement(args)));
        static JsonElement Data(JsonElement result) => result.GetProperty("structuredContent");
        static string Text(JsonElement result, string key) => result.GetProperty(key).GetString()!;
        static string Error(JsonElement result) => Text(result.GetProperty("content")[0], "text");
        Task<JsonElement> CheckLocal() => Call(new { action = "check", channel_id = "mcp-local" });
        var read = Data(await CheckLocal());
        Check(Text(read, "deployment") == "can_register" && read.GetProperty("windows_session_id").GetUInt32() == 124
            && !read.ToString().Contains("private"), "readiness reports facts, not users, paths, or commands");
        var remote = Data(await Call(new { action = "check", channel_id = "mcp-remote" }));
        Check(Text(remote, "deployment") == "remote_requires_local_check" &&
            (!remote.TryGetProperty("payload_verified", out var evidence) || evidence.ValueKind == JsonValueKind.Null), "remote machine is not probed");
        Check(Error(await Call(new { action = "check", channel_id = "mcp-local", path = "unused" })) ==
            "MCP_AGENT_INVALID_ARGUMENTS", "caller cannot provide a path");
        var old = Text(read, "revision");
        _vm.Config.McpAllowControl = false;
        Check(Error(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = old })) ==
            "MCP_AGENT_CONTROL_DISABLED", "read-only control lock honored");
        _vm.Config.McpAllowControl = true;
        _syntheticOnline.Add("mcp-local");
        Check(Error(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = old })) ==
            "MCP_AGENT_CHANNEL_ACTIVE", "cannot touch an active channel");
        _syntheticOnline.Clear();
        var plan = Data(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = old }));
        Check(Text(plan, "status") == "confirmation_required" && _fixtureLoginWrites == 0, "preview is read-only");
        _fixturePayloadDigest = "changed";
        Check(Error(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = old,
            confirmation = Text(plan, "confirmation") })) == "MCP_AGENT_STALE", "old plan cannot use changed verified payload");
        var revised = Text(Data(await CheckLocal()), "revision");
        var fresh = Data(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = revised }));
        var result = Data(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = revised,
            confirmation = Text(fresh, "confirmation") }));
        Check(Text(result, "status") == "registered" && !result.GetProperty("immediate_start").GetBoolean()
            && _fixtureLoginWrites == 1, "only the approved scoped logon entry is created, not launched");
        var after = Text(Data(await CheckLocal()), "revision");
        var same = Data(await Call(new { action = "deploy", channel_id = "mcp-local", expected_revision = after }));
        Check(Text(same, "status") == "already_registered" && _fixtureLoginWrites == 1, "repeat never rewrites");
    }
}
