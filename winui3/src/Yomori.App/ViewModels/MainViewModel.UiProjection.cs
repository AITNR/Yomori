using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal WindowPlacementSnapshot CaptureWindowPlacement()
    {
        var window = Config.Window;
        return new(window.X, window.Y, window.Width, window.Height, window.Maximized);
    }

    internal string WindowWallpaperPath => (Config.HomeBannerPath ?? string.Empty).Trim();
    internal string WindowCloseAction => WindowConfig.NormalizeCloseAction(Config.Window.CloseAction);

    internal IDisposable WatchWindowChannels(Action changed) => new PageCollectionSubscription(Channels, changed);

    internal bool RdpSurfaceSoftwareOnly => RenderBackends.Normalize(RdpSettings.RenderBackend) == RenderBackends.Software;

    internal List<(string Id, string Name, string Tooltip)> CaptureChannelMenuEntries()
    {
        var configured = Config.Rdp.Channels.Select(channel => new ChannelMenuChannel(
            channel.Id, channel.DisplayName, channel.Host, channel.User, channel.Enabled)).ToArray();
        var sessions = Sessions.Select(session => new ChannelMenuSession(
            session.ChannelId, session.DisplayName, session.TargetHost, session.TargetUser,
            session.StatusText, session.IsRemote, session.CompletionReported)).ToArray();
        // The policy returns new immutable-value entries; no AppConfig or session objects escape.
        return ChannelMenuPolicy.BuildEntries(configured, sessions);
    }

    internal (Task<string> Result, string Correlation) CheckScriptAdaptations(string correlation) =>
        ScriptAdaptationUpdates.CheckAsync(UpdateNetworkSettings.FromConfig(Config), correlation);
}
