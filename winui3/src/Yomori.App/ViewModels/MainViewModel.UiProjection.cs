using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly record struct WindowPlacementSnapshot(int? X, int? Y, int Width, int Height, bool Maximized);

    internal WindowPlacementSnapshot CaptureWindowPlacement()
    {
        var window = Config.Window;
        return new(window.X, window.Y, window.Width, window.Height, window.Maximized);
    }

    internal string WindowWallpaperPath => (Config.HomeBannerPath ?? string.Empty).Trim();
    internal string WindowCloseAction => WindowConfig.NormalizeCloseAction(Config.Window.CloseAction);

    // The initial legacy scope uses the existing persisted task projection, not a separately edited list.
    internal bool HasLegacyLocalTasks => Config.Tasks.Any(t => !t.IsFinishTask && string.IsNullOrEmpty(t.ChannelId));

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
