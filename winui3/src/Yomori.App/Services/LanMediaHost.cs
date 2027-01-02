using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.Services;

// Remember only the Host that this desktop actually started. Never infer rights from a
// later attachment, a task grant, local input or the presence of media files on disk.
internal readonly record struct LanMediaHost(int Pid, Guid Epoch, LanMediaAccess Access)
{
    internal static LanMediaAccess Package =>
#if YOMORI_WEB_OBSERVATION_VERIFIED && YOMORI_WEB_INPUT_VERIFIED
        new(true, true);
#elif YOMORI_WEB_OBSERVATION_VERIFIED
        new(true, false);
#else
        default;
#endif

    internal LanMediaAccess Current(int? pid, Guid epoch) =>
        Pid > 0 && Pid == pid && Epoch != Guid.Empty && Epoch == epoch ? Access : default;

    // Display-only arguments from a local snapshot. Match the selector's channel grammar.
    internal string? SelectionArguments(Guid workspace, int? pid, Guid epoch, string? channel,
        AgentInfo[]? agents, SurfaceView[]? surfaces, Func<Guid, bool> hasLocalDisplay)
    {
        if (!Current(pid, epoch).Observation || workspace == Guid.Empty || channel is not { Length: > 0 and <= 64 } ||
            !channel.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            agents?.Any(a => a.Channel == channel && a.Online) != true ||
            surfaces?.Where(s => s.Channel == channel).ToArray() is not
                [{ Mode: "direct_gpu", Mounted: true, Viewers: 1, State: "connected", Error: null } surface] ||
            surface.Instance == Guid.Empty || !hasLocalDisplay(surface.Instance)) return null;
        return FormattableString.Invariant($"--select-web-window {workspace:N} {channel} {Pid}");
    }
}

// Permission to offer task grants and media belongs to this launch only. An attachment
// can still ask the existing bridge for read-only access, subject to the Host's own check.
internal readonly record struct LanLaunchGrant(Guid Workspace, LanMediaHost Host, bool Tasks)
{
    internal static LanLaunchGrant Capture(Guid workspace, int pid, Guid epoch, Guid? launchedEpoch,
        IReadOnlyCollection<string> grants)
    {
        bool Has(string name) => grants.Contains("--allow-" + name, StringComparer.Ordinal);
        if (workspace == Guid.Empty || pid <= 0 || epoch == Guid.Empty || launchedEpoch != epoch || !Has("web"))
            return default;
        var observation = Has("web-observation");
        var available = LanMediaHost.Package.LaunchOptions(true, Has("graphics"), Has("agent"), observation);
        if (observation && !available.Observation || Has("web-input") && !available.Input) return default;
        return new(workspace, new(pid, epoch, available.Select(observation, Has("web-input"))), Has("web-tasks"));
    }

    internal bool Matches(Guid workspace, int? pid, Guid epoch, Guid? launchedEpoch) =>
        workspace != Guid.Empty && Workspace == workspace && Host.Pid > 0 && pid == Host.Pid &&
        epoch != Guid.Empty && Host.Epoch == epoch && launchedEpoch == epoch;
}
