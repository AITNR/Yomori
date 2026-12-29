using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Skydive;

// Only live, already-connected resources. Checking eligibility cannot create a gateway.
internal interface ISkyTargetFacts
{
    bool Available { get; }
    int ControllerSession { get; }
    IReadOnlyList<RdpChannel> Channels { get; }
    bool Occupied(RdpChannel channel);
    bool RunningAlias(CodexObservationGuard.Target target);
    AgentSessionServer? Server(RdpChannel channel);
    RdpEmbeddedClient? Client(string id);
}

internal static class SkyTargetSelection
{
    internal static CodexTarget? Resolve(ISkyTargetFacts facts, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !facts.Available) return null;
        var channels = facts.Channels;
        var matches = channels.Where(c => c != null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var channel = matches[0];
        if (channel.AllInputLocked || !channel.Enabled || !channel.IsConfigured || !RdpTargets.IsLocal(channel.Host) || facts.Occupied(channel) ||
            facts.Client(id) is not { State: RdpClientState.Connected, Session: > 0, DirectBridge: DirectGpuBridge bridge } client ||
            !bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0 || facts.Server(channel) is not { } server ||
            server.CurrentGeneration is not string generation || server.CurrentWindowsSession(generation) is not int session ||
            server.CaptureEpoch(generation) is not int epoch || session == facts.ControllerSession) return null;
        var key = new CodexObservationGuard.Target(id, ChannelControlTarget.BareUserName(channel.User), session, server);
        if (ChannelControlCoordinator.Locked(key) || facts.RunningAlias(key)) return null;
        foreach (var alias in channels)
        {
            if (alias == null || ReferenceEquals(alias, channel) || !RdpTargets.IsLocal(alias.Host)) continue;
            var other = facts.Server(alias);
            if ((key.Matches(new(alias.Id, ChannelControlTarget.BareUserName(alias.User))) || ReferenceEquals(other, server) ||
                 other?.MatchesWindowSession((uint)session) == true) &&
                (facts.Occupied(alias) || facts.Client(alias.Id) is { } otherClient && !ReferenceEquals(otherClient, client))) return null;
        }
        var target = new CodexTarget(id, channel.DisplayName, channel.Host, channel.User, client, client.Session, bridge,
            bridge.PreferredAdapterLuid, server, generation, epoch, session);
        return target.Current ? target : null;
    }
}
