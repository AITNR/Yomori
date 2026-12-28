"""Offline UI command and projection boundaries. No native/C# execution."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
SOURCE = APP / "ViewModels/MainViewModel.RdpPageUiBoundary.cs"


class RdpPageBoundaryChecks(unittest.TestCase):
    def test_channel_page_uses_value_projection_and_host_command(self):
        page = read_csharp(VIEWS / "RdpChannelPage.xaml.cs")
        vm = read_csharp(SOURCE)
        self.assertNotIn("VM.Config.", page)
        self.assertNotIn("VM.RdpSettings.", page)
        self.assertNotIn("RdpBridge.For(", page)
        compact = " ".join(page.split())
        self.assertIn("Channel => VM.CaptureRdpChannelPage(_session, _channelId);", compact)
        self.assertIn("HasPreviewChannel => VM.HasRdpPagePreview(_session, _channelId);", compact)
        self.assertIn("VM.OpenRdpPageBridge(_session, _channelId);", method(page, "OnOpenBridgeClicked"))
        projection = method(vm, "CaptureRdpChannelPage")
        self.assertIn("var channel = session?.Channel ?? Config.Rdp.Channels.FirstOrDefault", projection)
        self.assertIn("return new(channel.DisplayName, channel.Host, channel.User,", projection)
        self.assertIn("RdpChannelPaths.Resolve(channel.BridgePath, channel.User), channel.DesktopWidth, channel.DesktopHeight", projection)
        bridge = method(vm, "OpenRdpPageBridge")
        self.assertIn("var bridge = RdpBridge.For(directory); bridge.EnsureDirectory(); bridge.OpenBridgeFolder();", bridge)
        release = method(page, "OnSplitterPointerReleased")
        self.assertIn("if (!VM.TrySaveRdpChannelEventsWidth(width)) SetEventsColumnWidth(ExpandedEventsTargetWidth());", release)

    def test_multiview_persists_one_transaction_before_animations_and_rolls_back_width_and_ratio(self):
        multi = read_csharp(VIEWS / "RdpMultiViewPage.xaml.cs")
        swap = read_csharp(VIEWS / "RdpMultiViewPage.Swap.cs")
        vm = read_csharp(SOURCE)
        for page in (multi, swap):
            self.assertNotIn("VM.Config.", page)
            self.assertNotIn("VM.SaveConfig(", page)
        self.assertIn("if (!VM.TrySaveRdpSurfaceMainChannel(channelId)) return;", method(multi, "PromoteToMain"))
        self.assertIn("if (!VM.TrySaveRdpSurfaceLayoutMode(mode)) { SyncLayoutModeFromModel(); return; }",
                      method(multi, "ApplyLayoutMode"))
        self.assertIn("VM.TrySaveRdpSurfaceLayoutRatio(CurrentLayoutMode, axis, 0.5, MainViewModel.SurfaceRatioChange.Reset); "
                      "ApplyRatios();", method(multi, "ResetSplitterRatio"))
        self.assertIn("if (!VM.TrySwapRdpSurfaceSlots(CurrentLayoutMode, GridPageSize, _gridPage, visible, from, to)) return;",
                      method(swap, "SwapSlots"))
        commit = method(vm, "CommitRdpUiPreference")
        self.assertIn("ConfigSaveCoordinator.TrySaveAnnouncedEdit(operation, correlation, apply, rollback).Succeeded", commit)
        ratio = method(vm, "TrySaveRdpSurfaceLayoutRatio")
        self.assertIn("new Dictionary<string, double>(previous) { [key] = ratio };", ratio)
        self.assertIn("() => window.SurfaceLayoutRatios = updated, () => window.SurfaceLayoutRatios = previous", ratio)
        width = method(vm, "TrySaveRdpChannelEventsWidth")
        self.assertIn("() => window.ChannelEventsWidth = width, () => window.ChannelEventsWidth = previous", width)
        swap_command = method(vm, "TrySwapRdpSurfaceSlots")
        self.assertIn("CaptureRdpSurfaceOrder(layout).Exchange(SurfaceGridChannelIds, pageSize, pageIndex, visible, from, to)", swap_command)
        self.assertIn("window.SurfaceSlotOrder = formerOrder; window.SurfaceMainChannel = formerMain;", swap_command)
