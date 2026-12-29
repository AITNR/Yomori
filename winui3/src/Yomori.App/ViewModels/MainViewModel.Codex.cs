using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal CodexSessionCoordinator CodexSessions { get; } = new();

    private static CodexObservationGuard.Target SharingTarget(RdpChannel channel) =>
        new(channel.Id, RdpTargets.IsLocal(channel.Host) ? BareUserName(channel.User) : "");

    // Never open a connection during admission. When available, include the actual
    // server and WTS session so a second channel name cannot race the same owner.
    private CodexObservationGuard.Target WorkTarget(RdpChannel channel) =>
        RdpTargets.IsLocal(channel.Host) && FindExistingAgentServer(channel) is { } server
            ? SharingTarget(channel.Id, channel.User, true, server) : SharingTarget(channel);

    private CodexObservationGuard.Writer BeforeChannelWork(IEnumerable<RdpChannel> channels) =>
        CodexObservationGuard.BeginWrite(channels.Select(WorkTarget).ToArray());

    private static ExecutionPlan AllowedChannels(ExecutionPlan plan, CodexObservationGuard.Writer sharing) =>
        !sharing.Blocked ? plan : plan with
        {
            ToLaunch = plan.ToLaunch.Where(p => sharing.Allows(p.Channel.Id)).ToArray(),
            Skipped = plan.Skipped.Concat(plan.ToLaunch.Where(p => !sharing.Allows(p.Channel.Id))
                .Select(p => new SkippedChannelPlan(p.Channel, CodexObservationGuard.BusyReason, p.Tasks))).ToArray()
        };

    internal static CodexObservationGuard.Target SharingTarget(string id, string user, bool local, AgentSessionServer server) =>
        new(id, local ? BareUserName(user) : "", local ? server.CurrentWindowsSession(server.CurrentGeneration) : null, server);

    private void RefreshControlLocks() => ChannelControlCoordinator.ReplaceLocks(
        Config.Rdp.Channels.Where(c => c != null && c.AllInputLocked).Select(SharingTarget));

    internal bool AutomationBlocksManual(string? id) => SurfaceChannelPreference(id) is { } channel &&
        CodexObservationGuard.InControl(SharingTarget(channel));

    internal bool RefreshAutomationGates()
    {
        var safe = true;
        foreach (var id in _channelMstscax.Keys.ToArray())
            if (ApplyMstscaxInputGate(id) == null && AutomationBlocksManual(id)) safe = false;
        SurfaceRefreshRequested?.Invoke();
        return safe;
    }

    internal bool AllInputLocked(string? id) => SurfaceChannelPreference(id) is { } channel &&
        ChannelControlCoordinator.Locked(SharingTarget(channel));

    internal bool SetControlLock(RdpChannel channel, bool locked)
    {
        if (!Config.Rdp.Channels.Contains(channel)) return false;
        bool previous = channel.AllInputLocked;
        if (previous == locked) return true;
        if (locked)
        {
            // Revoke before touching the disk. A failed save never revives revoked authority.
            ChannelControlCoordinator.ReplaceLocks(Config.Rdp.Channels.Where(c => c.AllInputLocked || c == channel).Select(SharingTarget));
            foreach (var alias in Config.Rdp.Channels.Where(c => SharingTarget(channel).Matches(SharingTarget(c))))
                RelativeMouseController.Instance.ExitIfChannel(alias.Id);
        }
        var saved = TrySaveEdit("channel.control-lock", Guid.NewGuid().ToString("N"),
            () => channel.AllInputLocked = locked, () => channel.AllInputLocked = previous, syncStartup: false);
        RefreshControlLocks();
        foreach (var id in _channelMstscax.Keys)
            if (ApplyMstscaxInputGate(id) == null && AllInputLocked(id)) CloseMstscaxChannel(id);
        SurfaceRefreshRequested?.Invoke();
        return saved;
    }

    // UI thread only. Never create a new agent connection to satisfy a stale authorization.
    internal CodexTarget? CodexTargetFor(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || Environment.GetEnvironmentVariable("YOMORI_SKYDIVE_PROBE") == "1" ||
            !IsDirectGpuMode || IsSurfacePoppedOut(id) || ActiveRunForScope(id) != null ||
            RelativeMouseController.Instance.IsActiveFor(id)) return null;
        var channels = Config.Rdp.Channels.Where(c => c != null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (channels.Length != 1) return null;
        var channel = channels[0];
        if (channel.AllInputLocked || !channel.Enabled || !channel.IsConfigured || !RdpTargets.IsLocal(channel.Host) || _agentSessions.IsBusyForDailyPlan(channel) ||
            GetSurfaceClient(id) is not { State: RdpClientState.Connected, Session: > 0, DirectBridge: DirectGpuBridge bridge } client ||
            !bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0 || FindExistingAgentServer(channel) is not { } server ||
            server.CurrentGeneration is not string generation || server.CurrentWindowsSession(generation) is not int session ||
            server.CaptureEpoch(generation) is not int epoch) return null;
        using var host = Process.GetCurrentProcess();
        if (session == host.SessionId) return null;
        var key = SharingTarget(id, channel.User, true, server);
        if (ChannelControlCoordinator.Locked(key)) return null;
        if (_sessions.Any(run => !run.CompletionReported && run.Channel is { } actual && key.Matches(WorkTarget(actual)))) return null;
        foreach (var alias in Config.Rdp.Channels)
        {
            if (alias == null || ReferenceEquals(alias, channel) || !RdpTargets.IsLocal(alias.Host)) continue;
            var other = FindExistingAgentServer(alias);
            if ((key.Matches(SharingTarget(alias)) || ReferenceEquals(other, server) || other?.MatchesWindowSession((uint)session) == true) &&
                (ActiveRunForScope(alias.Id) != null || _agentSessions.IsBusyForDailyPlan(alias) || IsSurfacePoppedOut(alias.Id) ||
                 RelativeMouseController.Instance.IsActiveFor(alias.Id) || GetSurfaceClient(alias.Id) is { } otherClient && !ReferenceEquals(otherClient, client))) return null;
        }
        return new(id, channel.DisplayName, channel.Host, channel.User, client, client.Session, bridge, bridge.PreferredAdapterLuid,
            server, generation, epoch, session);
    }
}
