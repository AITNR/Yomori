using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Skydive;

namespace Yomori.ViewModels;

internal interface ISkydivePage
{
    CodexSessionCoordinator CodexSessions { get; }
    SkydiveConfig SkySettings { get; }
    IReadOnlyList<RdpChannel> SkyChannels { get; }
    CodexTarget? CodexTargetFor(string id);
    bool IsSurfaceInputLocked(string? channelId);
}

public sealed partial class MainViewModel
{
    CodexSessionCoordinator ISkydivePage.CodexSessions => CodexSessions;
    SkydiveConfig ISkydivePage.SkySettings => Config.Skydive;
    IReadOnlyList<RdpChannel> ISkydivePage.SkyChannels => Config.Rdp.Channels;
    CodexTarget? ISkydivePage.CodexTargetFor(string id) => CodexTargetFor(id);
    string IWindowShell.SkyMainChannel => Config.Window.SurfaceMainChannel;
    bool IWindowShell.AllInputLocked(string? id) => AllInputLocked(id);
    bool IMultiViewPage.SkydiveEnabled => Config.Skydive.Enabled;
    Func<bool> ISurfaceCell.CaptureSkydiveAccess()
    {
        var access = Config.Skydive;
        return () => ReferenceEquals(access, Config.Skydive) && access.Enabled;
    }
    bool ISurfaceCell.AllInputLocked(string? id) => AllInputLocked(id);
    bool ICaptureView.AutomationBlocksManual(string? id) => AutomationBlocksManual(id);
    bool IChannelsPage.SetControlLock(RdpChannel channel, bool locked) => SetControlLock(channel, locked);
    (string Host, string User, string Generation)? IRdpChannelPage.InputProbeTarget(string id) => InputProbeTarget(id);

    bool ISettingsPage.SaveSkydive(SkydiveConfig previous, SkydiveConfig next, string correlation)
    {
        if (!ReferenceEquals(previous, Config.Skydive) || ReferenceEquals(previous, next)) return false;
        bool toggle = previous.Enabled != next.Enabled;
        if (!toggle && !previous.Enabled) return false;
        return TrySaveEdit(toggle ? "settings.skydive-enabled" : "settings.skydive", correlation,
            () => Config.Skydive = next, () => Config.Skydive = previous, syncStartup: toggle);
    }
}
