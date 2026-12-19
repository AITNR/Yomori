using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly SemaphoreSlim _mcpAgentProbe = new(1, 1);
    private sealed record AgentTarget(string Id, string User, int Port, string ConfigRevision, string Desktop,
        bool AgentOnline, bool Ready, bool CredentialConfigured, bool Local, bool Configured, bool Enabled);

    private sealed record AgentInspection(string State, bool? UserExists, bool? RdpEnabled, bool? PayloadVerified,
        string? Payload, string? PayloadDigest, uint? WindowsSession, string? SessionState, string? Arguments);

    private AgentTarget? AgentTargetFor(string? id)
    {
        if (FindConfigChannel(id) is not { } channel) return null;
        var runtime = BuildRuntime(channel, ClientModes.Normalize(_vm.RdpSettings.ClientMode), createAgent: false);
        return new(channel.Id, channel.User, channel.AgentPort, McpConfiguration.ScopeRevision(channel, []),
            runtime.State, runtime.AgentOnline, runtime.McpReady, channel.CredentialSaved,
            RdpTargets.IsLocal(channel.Host), channel.IsConfigured, channel.Enabled);
    }

    private async Task<object> ChannelAgentAsync(JsonElement args)
    {
        var action = McpConfiguration.Text(args, "action");
        if (action is not ("check" or "deploy") ||
            !(action == "check" ? McpConfiguration.Fields(args, "action", "channel_id") :
                McpConfiguration.Fields(args, "action", "channel_id", "expected_revision", "confirmation")) ||
            !ConditionalQueueJournal.Token(McpConfiguration.Text(args, "channel_id"))) return Err("MCP_AGENT_INVALID_ARGUMENTS");
        if (!_mcpAgentProbe.Wait(0)) return Err("MCP_AGENT_BUSY");
        try
        {
            var id = McpConfiguration.Text(args, "channel_id");
            var target = await OnUiAsync(() => AgentTargetFor(id)).ConfigureAwait(false);
            if (target is null) return Err("MCP_CONFIG_INVALID_CHANNEL");
            var probe = await Task.Run(() => InspectAgent(target)).ConfigureAwait(false);
            var revision = ConditionalQueueJournal.Digest(new { target.ConfigRevision, probe.State, probe.PayloadDigest });
            if (action == "check")
                return Ok(new { channel_id = target.Id, revision, scope = target.Local ? "local" : "remote", configured = target.Configured,
                    desktop = target.Desktop, agent_online = target.AgentOnline, mcp_ready = target.Ready,
                    credential_configured_hint = target.CredentialConfigured, user_exists = probe.UserExists,
                    rdp_enabled = probe.RdpEnabled, windows_session_id = probe.WindowsSession, windows_session_state = probe.SessionState,
                    payload_verified = probe.PayloadVerified, deployment = probe.State });

            var gate = await OnUiAsync(() => !_vm.Config.McpAllowControl ? "MCP_AGENT_CONTROL_DISABLED" :
                !_vm.CanEditMcpConfiguration ? "MCP_AGENT_BUSY" :
                AgentTargetFor(id) != target ? "MCP_AGENT_STALE" : null).ConfigureAwait(false);
            if (gate is not null) return Err(gate);
            if (revision != McpConfiguration.Text(args, "expected_revision")) return Err("MCP_AGENT_STALE");
            if (probe.State == "registered") return Ok(new { channel_id = target.Id, status = "already_registered", immediate_start = false });
            if (probe.State != "can_register" || probe.Payload is null || probe.Arguments is null)
                return Err("MCP_AGENT_" + probe.State.ToUpperInvariant());
            if (target.Desktop != "Disconnected" || target.AgentOnline) return Err("MCP_AGENT_CHANNEL_ACTIVE");
            var preview = new { action, channel_id = target.Id, revision, effect = "create_owned_yomori_login_task",
                immediate_start = false, replaces_agents = false };
            if (ConfirmConfigChange(preview, args) is { } pending) return pending;
            var installed = await Task.Run(() =>
            {
                // Re-check fixed payload and owner; the Windows API below cannot overwrite
                // a same-name task. The caller cannot supply a path, username or command.
                if (InspectAgent(target) != probe) return false;
                return CreateAgentLogin(target, probe.Payload, probe.Arguments);
            }).ConfigureAwait(false);
            if (!installed) return Err("MCP_AGENT_CREATE_NOT_CONFIRMED");
            var verified = await Task.Run(() => InspectAgent(target)).ConfigureAwait(false);
            return Ok(new { channel_id = target.Id, status = verified.State == "registered" ? "registered" : "created_needs_verification",
                immediate_start = false });
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp.channel-agent", code: error.HResult, localOnly: true, coalesce: true);
            return Err("MCP_AGENT_UNAVAILABLE");
        }
        finally { _mcpAgentProbe.Release(); }
    }

}
