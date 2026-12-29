using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Skydive;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : ISkyTargetFacts
{
    internal CodexSessionCoordinator CodexSessions { get; }

    private static CodexObservationGuard.Target SharingTarget(RdpChannel channel) =>
        new(channel.Id, RdpTargets.IsLocal(channel.Host) ? BareUserName(channel.User) : "");

    // Never open a connection during admission. When available, include the actual
    // server and WTS session so a second channel name cannot race the same owner.
    private CodexObservationGuard.Target WorkTarget(RdpChannel channel) =>
        RdpTargets.IsLocal(channel.Host) && FindExistingAgentServer(channel) is { } server
            ? ChannelControlTarget.Resolve(channel.Id, channel.User, true, server) : SharingTarget(channel);

    private CodexObservationGuard.Writer BeforeChannelWork(IEnumerable<RdpChannel> channels) =>
        CodexObservationGuard.BeginWrite(channels.Select(WorkTarget).ToArray());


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

    internal CodexTarget? CodexTargetFor(string id) => SkyTargetSelection.Resolve(this, id);

    bool ISkyTargetFacts.Available => IsDirectGpuMode && Environment.GetEnvironmentVariable("YOMORI_SKYDIVE_PROBE") != "1";
    int ISkyTargetFacts.ControllerSession
    {
        get { using var host = Process.GetCurrentProcess(); return host.SessionId; }
    }
    IReadOnlyList<RdpChannel> ISkyTargetFacts.Channels => Config.Rdp.Channels;
    bool ISkyTargetFacts.Occupied(RdpChannel channel) => ActiveRunForScope(channel.Id) != null ||
        _agentSessions.IsBusyForDailyPlan(channel) || IsSurfacePoppedOut(channel.Id) ||
        RelativeMouseController.Instance.IsActiveFor(channel.Id);
    bool ISkyTargetFacts.RunningAlias(CodexObservationGuard.Target target) =>
        _sessions.Any(run => !run.CompletionReported && run.Channel is { } actual && target.Matches(WorkTarget(actual)));
    AgentSessionServer? ISkyTargetFacts.Server(RdpChannel channel) => FindExistingAgentServer(channel);
    RdpEmbeddedClient? ISkyTargetFacts.Client(string id) => GetSurfaceClient(id);
}
