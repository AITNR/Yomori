using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    // UI thread only. Never create a new agent connection to satisfy a stale authorization.
    internal CodexTarget? CodexTargetFor(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !IsDirectGpuMode || IsSurfacePoppedOut(id) || !CanActivateWindow(id)) return null;
        var channels = Config.Rdp.Channels.Where(c => c != null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (channels.Length != 1) return null;
        var channel = channels[0];
        if (!channel.Enabled || !channel.IsConfigured || !RdpTargets.IsLocal(channel.Host) || _agentSessions.IsBusyForDailyPlan(channel) ||
            GetSurfaceClient(id) is not { State: RdpClientState.Connected, Session: > 0, DirectBridge: DirectGpuBridge bridge } client ||
            !bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0 || FindExistingAgentServer(channel) is not { } server ||
            server.CurrentGeneration is not string generation || server.CurrentWindowsSession(generation) is not int session ||
            server.CaptureEpoch(generation) is not int epoch) return null;
        using var host = Process.GetCurrentProcess();
        if (session == host.SessionId) return null;
        foreach (var alias in Config.Rdp.Channels)
        {
            if (alias == null || ReferenceEquals(alias, channel) || !RdpTargets.IsLocal(alias.Host)) continue;
            var other = FindExistingAgentServer(alias);
            if ((string.Equals(channel.User, alias.User, StringComparison.OrdinalIgnoreCase) || other?.MatchesWindowSession((uint)session) == true) &&
                (!CanActivateWindow(alias.Id) || _agentSessions.IsBusyForDailyPlan(alias) || IsSurfacePoppedOut(alias.Id))) return null;
        }
        return new(id, channel.DisplayName, channel.Host, channel.User, client, client.Session, bridge, bridge.PreferredAdapterLuid,
            server, generation, epoch, session);
    }
}
