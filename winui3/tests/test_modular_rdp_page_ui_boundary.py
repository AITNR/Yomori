"""Offline original-UI and Host projection boundaries. No native/C# execution."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
SOURCE = APP / "ViewModels/MainViewModel.RdpPageUiBoundary.cs"
CONTRACTS = APP / "ViewModels/SurfacePageContracts.cs"
HOST_GRAPHICS = APP / "ViewModels/HostPageModels.Graphics.cs"
HOST_LAYOUT = APP / "ViewModels/HostPageModels.Graphics.Layout.cs"


class RdpPageBoundaryChecks(unittest.TestCase):
    def test_channel_page_uses_value_projection_and_host_command(self):
        page = read_csharp(VIEWS / "RdpChannelPage.xaml.cs")
        contracts = read_csharp(CONTRACTS)
        host = read_csharp(HOST_GRAPHICS)
        layout = read_csharp(HOST_LAYOUT)
        self.assertNotIn("VM.Config.", page)
        self.assertNotIn("VM.RdpSettings.", page)
        self.assertNotIn("new RdpEmbeddedClient", page)
        compact = " ".join(page.split())
        self.assertIn("private static IRdpChannelPage VM => App.RemoteChannel;", compact)
        self.assertIn("ChannelName => VM.ChannelDisplayName(_channelId);", compact)
        self.assertIn("TargetText => VM.Channel(_channelId) is { } channel ?", compact)
        self.assertIn("VM.SurfaceRefreshRequested -= RefreshSurface;", page)
        self.assertIn("var generation = _pageGeneration;", page)
        self.assertIn("if (!_pageAlive || generation != _pageGeneration || ExternalLogList is null) return;", page)
        self.assertIn("await VM.OpenBridgeAsync(_channelId)", page)
        self.assertIn("await VM.ConnectChannelSurfaceAsync(_channelId)", page)
        release = method(page, "OnSplitterPointerReleased")
        self.assertIn("if (!await VM.SaveEventsWidthAsync(width)) SetEventsColumnWidth(ExpandedEventsTargetWidth());", release)
        for member in ("ChannelDisplayName", "ConnectChannelSurfaceAsync", "DisconnectAsync",
                       "OpenWindow", "OpenBridgeAsync", "Channel(string channelId)",
                       "ReadChannelHistoryAsync", "ShowShotsAsync", "SaveEventsWidthAsync"):
            self.assertIn(member, contracts)
        self.assertIn("Task ISurfacePage.ConnectChannelSurfaceAsync(string id) => RequestGraphicsAsync(id, null, navigate: false);", host)
        self.assertIn("Task IRdpChannelPage.OpenBridgeAsync(string id) => OpenChannelBridgeAsync(id);", host)
        self.assertIn("ProfileChannel? IRdpChannelPage.Channel(string id) => GraphicsChannel(id);", host)
        self.assertIn("Task<bool> IRdpChannelPage.SaveEventsWidthAsync(int width) => SaveGraphicsLayoutAsync", layout)

    def test_multiview_persists_one_transaction_before_animations_and_rolls_back_width_and_ratio(self):
        multi = read_csharp(VIEWS / "RdpMultiViewPage.xaml.cs")
        swap = read_csharp(VIEWS / "RdpMultiViewPage.Swap.cs")
        layout = read_csharp(HOST_LAYOUT)
        settings = read_csharp(APP / "ViewModels/HostPageModels.Settings.cs")
        for page in (multi, swap):
            self.assertNotIn("VM.Config.", page)
            self.assertNotIn("VM.SaveConfig(", page)
        self.assertIn("SaveLayoutChangeAsync(() => VM.SaveMainAsync(channelId))", method(multi, "PromoteToMain"))
        self.assertIn("SaveLayoutChangeAsync(() => VM.SaveLayoutAsync(mode))", method(multi, "ApplyLayoutMode"))
        self.assertIn("await VM.SaveRatioAsync(CurrentLayoutMode, axis, 0.5);", method(multi, "ResetSplitterRatio"))
        self.assertIn("SaveLayoutChangeAsync(() => VM.SwapAsync(CurrentLayoutMode, GridPageSize, _gridPage, visible, from, to))",
                      method(swap, "SwapSlots"))
        self.assertIn("private async Task<bool> SaveLayoutChangeAsync(Func<Task<bool>> save)", multi)
        self.assertIn("return await save() && _pageAlive && _pageGeneration == generation;", multi)
        self.assertIn("SaveGraphicsLayoutAsync(Func<WindowPreferences, WindowPreferences?> edit)", layout)
        self.assertIn("saved = await SaveWindowAsync(baseline, next);", layout)
        self.assertIn("if (Current?.Profile?.Window != expected && !SettingsWindowEqual(Current?.Profile?.Window, expected))", settings)
        self.assertIn('return SavePreferenceAsync("window-layout", JsonSerializer.Serialize(next));', settings)
        self.assertIn("SurfaceLayoutRatios = new Dictionary<string, double>(p.SurfaceLayoutRatios)", layout)
        self.assertIn("CaptureRdpSurfaceOrder(layout).Exchange(GraphicsIds, pageSize, pageIndex, visible, from, to)", layout)
