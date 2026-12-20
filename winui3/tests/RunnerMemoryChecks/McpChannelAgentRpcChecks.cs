using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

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
            if (Directory.Exists(fixture.PackageRoot)) Directory.Delete(fixture.PackageRoot, true);
        }
    }

    private async Task ExerciseChannelAgentAsync()
    {
        _vm.RdpSettings.Channels = [
            new() { Id = "mcp-local", Host = "127.0.0.1", User = "target-user", AgentPort = 23155, Enabled = true },
            new() { Id = "mcp-remote", Host = "other.example", User = "remote-user", AgentPort = 23156, Enabled = true },
        ];
        async Task<JsonElement> Call(object args) => JsonSerializer.SerializeToElement(
            await ConfigToolAsync(JsonSerializer.SerializeToElement(args)));
        static JsonElement Data(JsonElement result) => result.GetProperty("structuredContent");
        static string Text(JsonElement result, string key) => result.GetProperty(key).GetString()!;
        static string Error(JsonElement result) => Text(result.GetProperty("content")[0], "text");

        var read = Data(await Call(new { action = "agent_check", channel_id = "mcp-local" }));
        Check(Text(read, "deployment") == "can_register" && read.GetProperty("windows_session_id").GetUInt32() == 124,
            "agent check returns deployment state");
        var remote = Data(await Call(new { action = "agent_check", channel_id = "mcp-remote" }));
        Check(Text(remote, "deployment") == "remote_requires_local_check", "remote machine is not probed");
        Check(Error(await Call(new { action = "agent_check", channel_id = "mcp-local", path = "unused" })) ==
            "MCP_AGENT_INVALID_ARGUMENTS", "reject unknown parameters");

        // Direct one-step deploy works without confirmation or mandatory revision, even when online.
        _syntheticOnline.Add("mcp-local");
        var deployed = Data(await Call(new { action = "agent_deploy", channel_id = "mcp-local" }));
        Check(Text(deployed, "status") == "registered" && _fixtureLoginWrites == 1, "one-step direct deploy");

        // Repeated deploy is idempotent.
        var same = Data(await Call(new { action = "agent_deploy", channel_id = "mcp-local" }));
        Check(Text(same, "status") == "already_registered" && _fixtureLoginWrites == 1, "repeat deploy is idempotent");
    }
}
