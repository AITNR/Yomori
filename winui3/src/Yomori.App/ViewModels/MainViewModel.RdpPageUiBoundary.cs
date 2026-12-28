using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record RdpChannelPageSnapshot(
        string DisplayName, string Host, string User, string BridgeDirectory, int DesktopWidth, int DesktopHeight);

    internal RdpChannelPageSnapshot? CaptureRdpChannelPage(RdpChannelSession? session, string channelId)
    {
        var channel = session?.Channel ?? Config.Rdp.Channels.FirstOrDefault(c =>
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null) return null;
        return new(channel.DisplayName, channel.Host, channel.User,
            RdpChannelPaths.Resolve(channel.BridgePath, channel.User), channel.DesktopWidth, channel.DesktopHeight);
    }

    internal bool HasRdpPagePreview(RdpChannelSession? session, string channelId) =>
        Config.Rdp.Channels.Any(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase)) ||
        channelId == "__settings__" || session?.Channel is not null;

    internal void OpenRdpPageBridge(RdpChannelSession? session, string channelId)
    {
        var directory = CaptureRdpChannelPage(session, channelId)?.BridgeDirectory ?? RdpChannelPaths.Resolve(null, null);
        var bridge = RdpBridge.For(directory);
        bridge.EnsureDirectory();
        bridge.OpenBridgeFolder();
    }

    internal int RdpChannelEventsWidth => Config.Window.ChannelEventsWidth;
    internal string RdpSurfaceLayoutMode => WindowConfig.NormalizeSurfaceLayoutMode(Config.Window.SurfaceLayoutMode);
    internal string RdpSurfaceMainChannel => Config.Window.SurfaceMainChannel;

    internal double? ReadRdpSurfaceLayoutRatio(string layout, string axis) =>
        Config.Window.SurfaceLayoutRatios.TryGetValue($"{layout}:{axis}", out var ratio) ? ratio : null;

    internal enum SurfaceRatioChange
    {
        Drag,
        Keyboard,
        Reset,
    }

    private bool CommitRdpUiPreference(string operation, Action apply, Action rollback)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            if (ConfigSaveCoordinator.TrySaveAnnouncedEdit(operation, correlation, apply, rollback).Succeeded) return true;
            FailureLog.Write(operation, correlation: correlation);
        }
        catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        return false;
    }

    internal bool TrySaveRdpChannelEventsWidth(int width)
    {
        var window = Config.Window;
        var previous = window.ChannelEventsWidth;
        if (previous == width) return true;
        return CommitRdpUiPreference("rdp-channel.save-events-width", () => window.ChannelEventsWidth = width,
            () => window.ChannelEventsWidth = previous);
    }

    internal bool TrySaveRdpSurfaceLayoutMode(string mode)
    {
        mode = WindowConfig.NormalizeSurfaceLayoutMode(mode);
        var window = Config.Window;
        var previous = window.SurfaceLayoutMode;
        if (mode == previous) return true;
        return CommitRdpUiPreference("surface-layout.save-mode", () => window.SurfaceLayoutMode = mode,
            () => window.SurfaceLayoutMode = previous);
    }

    internal bool TrySaveRdpSurfaceMainChannel(string channelId)
    {
        var window = Config.Window;
        var previous = window.SurfaceMainChannel;
        if (string.Equals(previous, channelId, StringComparison.OrdinalIgnoreCase)) return true;
        return CommitRdpUiPreference("surface-layout.save-main-channel", () => window.SurfaceMainChannel = channelId,
            () => window.SurfaceMainChannel = previous);
    }

    internal bool TrySaveRdpSurfaceLayoutRatio(string layout, string axis, double ratio, SurfaceRatioChange change)
    {
        var key = $"{layout}:{axis}";
        var operation = change switch
        {
            SurfaceRatioChange.Drag => "surface-layout.save-drag-ratio",
            SurfaceRatioChange.Keyboard => "surface-layout.save-keyboard-ratio",
            SurfaceRatioChange.Reset => "surface-layout.save-reset-ratio",
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        // Preserve the entire prior dictionary on failure. Never mutate the live collection in-place.
        var window = Config.Window;
        var previous = window.SurfaceLayoutRatios;
        var updated = new Dictionary<string, double>(previous) { [key] = ratio };
        return CommitRdpUiPreference(operation, () => window.SurfaceLayoutRatios = updated,
            () => window.SurfaceLayoutRatios = previous);
    }

    internal SurfacePageOrder CaptureRdpSurfaceOrder(string layout) => new(Config.Window.SurfaceSlotOrder.ToArray(),
        layout == WindowConfig.SurfaceLayoutMain ? Config.Window.SurfaceMainChannel : null);

    internal bool TrySwapRdpSurfaceSlots(string layout, int pageSize, int pageIndex, IReadOnlyList<string> visible, int from, int to)
    {
        var swap = CaptureRdpSurfaceOrder(layout).Exchange(SurfaceGridChannelIds, pageSize, pageIndex, visible, from, to);
        if (swap is not { } result) return false;
        var window = Config.Window;
        var formerOrder = window.SurfaceSlotOrder;
        var formerMain = window.SurfaceMainChannel;
        // Swapping two slots (including a possible new main slot) is one persisted transaction.
        return CommitRdpUiPreference("surface-layout.save-slot-order", () =>
        {
            window.SurfaceSlotOrder = result.Order;
            if (result.NewMain != null) window.SurfaceMainChannel = result.NewMain;
        }, () =>
        {
            window.SurfaceSlotOrder = formerOrder;
            window.SurfaceMainChannel = formerMain;
        });
    }
}
