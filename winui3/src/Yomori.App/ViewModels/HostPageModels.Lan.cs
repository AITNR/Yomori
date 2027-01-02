using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private LanLaunchGrant _lanGrant;

    // Called only after the common permissions dialog has verified the new Host.
    private void RememberLanGrants(Snapshot now, IReadOnlyCollection<string> grants)
    {
        _lanGrant = _session.Connected && now.Profile?.Policy is { } policy
            ? LanLaunchGrant.Capture(_session.WorkspaceId, policy.HostPid, now.Position.Epoch, _session.LaunchedEpoch, grants)
            : default;
    }

    internal LanLaunchGrant LanGrantFor(Snapshot view) => _session.Connected &&
        _lanGrant.Matches(_session.WorkspaceId, view.Profile?.Policy?.HostPid, view.Position.Epoch, _session.LaunchedEpoch)
        ? _lanGrant : default;
}
