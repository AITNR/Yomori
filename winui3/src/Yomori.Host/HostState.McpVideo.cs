using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // A preference permits a request only. It never substitutes for the local sky-review.
    private sealed record McpVideoPreference(string Version, int Fps);

    private McpVideoPreference? ReadMcpVideoPreference() =>
        _config.Preferences is { WindowVideo: true, WindowVideoFps: >= 1 and <= 60 } prefs
            ? new(_config.Version, prefs.WindowVideoFps) : null;

    private static bool ValidMcpVideoEdit(Command c, int peer) => IsTaskEditorPeer(peer) &&
        c == new Command("profile", c.Operation, c.Revision, c.Target, c.Name, Enabled: c.Enabled, Version: c.Version) &&
        (c.Target == "mcp_window_video_enabled" ? c.Enabled.HasValue && c.Name == null :
            c.Target == "video-fps" && c.Enabled == null && int.TryParse(c.Name, out int fps) && fps is >= 1 and <= 60);

    // Under _gate, including after an asynchronous inspection/open. Recheck the reader's
    // creation time as well as its PID before handing out any connection information.
    private bool McpVideoCurrent(SkyReview review)
    {
        try
        {
            if (review.Video == null || review.Video != ReadMcpVideoPreference() || review.Caller == Guid.Empty ||
                review.Request == Guid.Empty || review.ReaderPid <= 0 || review.ReaderStarted <= 0 || !SkyAvailable)
                return false;
            if (review.Viewer is { } viewer && (viewer.Channel == null || review.LiveAdapter == 0 ||
                _gpu.GetValueOrDefault(viewer.Channel)?.ActiveAdapter != review.LiveAdapter)) return false;
            _config.CheckCurrent();
            return WorkspaceAgent.CheckVideoReader(review.ReaderPid) == review.ReaderStarted;
        }
        catch (Exception) { return false; }
    }
}
