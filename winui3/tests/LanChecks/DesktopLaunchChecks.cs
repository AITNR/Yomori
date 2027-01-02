using Yomori.Services;
using Yomori.Contracts;
using Yomori.Lan;

internal static class DesktopLaunchChecks
{
    internal static void Run(LanEndpointOptions options, Action<bool, string> check)
    {
        check(LanMediaHost.Package == default, "ordinary-desktop-has-no-media-entry");
        var full = new LanMediaAccess(true, true);
        var observation = new LanMediaAccess(true, false);
        check(full.LaunchOptions(true, true, true, false) == observation &&
            full.LaunchOptions(true, true, true, true).Select(false, false) == default,
            "neither-prerequisites-nor-package-select-options");
        foreach (var package in new[] { default, new LanMediaAccess(false, true), observation, full })
        foreach (bool web in new[] { false, true })
        foreach (bool graphics in new[] { false, true })
        foreach (bool agent in new[] { false, true })
        foreach (bool observe in new[] { false, true })
        foreach (bool input in new[] { false, true })
        {
            var enabled = package.LaunchOptions(web, graphics, agent, observe);
            bool canObserve = package.Observation && web && graphics;
            bool canInput = canObserve && observe && agent && package.Input;
            bool valid = (!observe || canObserve) && (!input || canInput);
            bool accepted;
            try { accepted = enabled.Select(observe, input) == new LanMediaAccess(observe, input); }
            catch (InvalidOperationException) { accepted = false; }
            check(enabled == new LanMediaAccess(canObserve, canInput) && accepted == valid,
                "explicit-desktop-launch-and-prerequisites");
        }
        check(full.Restrict(false, true) == default && full.Restrict(true, false) == observation &&
            observation.Restrict(true, true) == observation && default(LanMediaAccess).Restrict(true, true) == default &&
            full.Restrict(true, true) == full, "bridge-can-only-narrow-matching-launch-rights");

        const int pid = 123;
        var host = new LanMediaHost(pid, options.Epoch, full);
        var epoch = options.Epoch;
        var workspace = options.Workspace;
        LanLaunchGrant Capture(Guid? launched, params string[] grants) =>
            LanLaunchGrant.Capture(workspace, pid, epoch, launched, grants);
        var tasks = Capture(epoch, "--allow-web", "--allow-web-tasks");
        check(tasks.Tasks && tasks.Host.Access == default && tasks.Matches(workspace, pid, epoch, epoch),
            "confirmed-task-grant-does-not-imply-observation-or-input");
        check(!tasks.Matches(Guid.NewGuid(), pid, epoch, epoch) && !tasks.Matches(workspace, pid + 1, epoch, epoch) &&
            !tasks.Matches(workspace, pid, Guid.NewGuid(), epoch) && !tasks.Matches(workspace, pid, epoch, null) &&
            !tasks.Matches(workspace, pid, epoch, Guid.NewGuid()), "launch-does-not-survive-detach-or-retarget");
        check(Capture(null, "--allow-web", "--allow-web-tasks") == default &&
            Capture(Guid.NewGuid(), "--allow-web", "--allow-web-tasks") == default &&
            Capture(epoch, "--allow-web-tasks") == default && !Capture(epoch, "--allow-web").Tasks &&
            Capture(epoch, "--allow-web", "--allow-input", "--allow-graphics", "--allow-agent").Host.Access == default &&
            Capture(epoch, "--allow-web", "--allow-graphics", "--allow-agent", "--allow-web-observation", "--allow-web-input") == default,
            "no-web-rights-from-attachment-or-local-input-or-unverified-package");
        check(host.Current(pid, options.Epoch) == full && host.Current(pid + 1, options.Epoch) == default &&
            host.Current(null, options.Epoch) == default && host.Current(pid, Guid.NewGuid()) == default &&
            default(LanMediaHost).Current(pid, options.Epoch) == default, "same-host-pid-and-epoch-only");

        const string channel = "test_A-1";
        var agentInfo = new AgentInfo(channel, true);
        var surface = new SurfaceView(Guid.NewGuid(), channel, "direct_gpu", "connected", 456, null, true, true, null, 1);
        string? Show(SurfaceView[]? surfaces, AgentInfo[]? agents, bool local = true) =>
            host.SelectionArguments(options.Workspace, pid, options.Epoch, channel, agents, surfaces,
                instance => local && instance == surface.Instance);
        check(Show([surface], [agentInfo]) == $"--select-web-window {options.Workspace:N} {channel} {pid}",
            "local-selection-displays-host-pid-not-surface-pid");
        check(Show([surface], [agentInfo], false) == null && Show([surface], null) == null &&
            Show([surface], [agentInfo with { Online = false }]) == null && Show([surface, surface], [agentInfo]) == null &&
            Show(null, [agentInfo]) == null, "selector-requires-one-local-view-and-online-agent");
        foreach (var invalid in new[] { surface with { Instance = Guid.NewGuid() }, surface with { Mode = "embedded" },
            surface with { Mounted = false }, surface with { State = "connecting" }, surface with { Error = "lost" },
            surface with { Viewers = 2 }, surface with { Channel = "other" } })
            check(Show([invalid], [agentInfo]) == null, "selector-rejects-stale-or-shared-display");
        foreach (var invalid in new[] { "", "a b", "x\ny", "a&b", "-a;test", "a/dir", "设备", new string('a', 65) })
            check(host.SelectionArguments(options.Workspace, pid, options.Epoch, invalid,
                [agentInfo with { Channel = invalid }], [surface with { Channel = invalid }], _ => true) == null,
                "selector-accepts-only-host-channel-grammar");
        check(host.SelectionArguments(options.Workspace, pid, Guid.NewGuid(), channel, [agentInfo], [surface], _ => true) == null &&
            host.SelectionArguments(options.Workspace, pid + 1, options.Epoch, channel, [agentInfo], [surface], _ => true) == null &&
            host.SelectionArguments(Guid.Empty, pid, options.Epoch, channel, [agentInfo], [surface], _ => true) == null,
            "selector-never-reuses-arguments-after-host-change");
    }
}
