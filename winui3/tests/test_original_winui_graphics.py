"""Offline contracts for the original WinUI Host display. No real desktop, account or Host."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

SRC = Path(__file__).resolve().parents[1] / "src"
APP = SRC / "Yomori.App"
VIEWS = APP / "Views"
VM = APP / "ViewModels"


def read(path):
    return path.read_text(encoding="utf-8-sig")


def combine(directory, pattern):
    return " ".join(read(p) for p in sorted(directory.glob(pattern)))


MODEL = combine(VM, "HostPageModels.Graphics*.cs")
TILE = read(VIEWS / "WorkspaceTile.cs")
CONTROL = read(VIEWS / "MstscaxCaptureView.xaml.cs")
MULTI = combine(VIEWS, "RdpMultiViewPage*.cs")
CELL = combine(VIEWS, "RdpSurfaceCell*.cs")
SINGLE = read(VIEWS / "RdpChannelPage.xaml.cs")
CONTRACTS = read(VM / "SurfacePageContracts.cs")
HOST = combine(SRC / "Yomori.Host", "HostState*.cs")


class OriginalWinUiGraphics(unittest.TestCase):
    def ordered(self, text, *markers):
        at = 0
        for marker in markers:
            start = text.find(marker, at)
            self.assertNotEqual(start, -1, marker)
            at = start + len(marker)

    def test_only_host_ports_and_explicit_implementations(self):
        # Split at namespace-level closing braces. Member accessors have inline braces.
        ports = [part.split(chr(10) + "}", 1)[0] for part in CONTRACTS.split("internal interface ")[1:]]
        self.assertEqual(len(ports), 6)
        for port in ports:
            name = port.split()[0]
            for declaration in port.splitlines()[2:]:
                head = declaration.split("(", 1)[0] if "Task<(" not in declaration else declaration.rsplit("(", 1)[0]
                method = head.split("{")[0].strip().split()[-1].rstrip(";")
                self.assertIn(name + "." + method, MODEL)
            self.assertNotIn(name + ".", read(VM / "MainViewModel.PageBindings.cs"))
        for token in ("MainViewModel", "RdpChannelSession", "GetSurfaceClient(", "App.ViewModel", "WorkspaceWindow.", "new RdpEmbeddedClient"):
            self.assertNotIn(token, CONTRACTS + SINGLE + MULTI + CONTROL + CELL + MODEL + TILE)
        self.assertIn("partial void RefreshGraphics()", MODEL)
        self.assertIn("RefreshGraphics();", read(VM / "HostPageModels.cs"))

    def test_page_calls_reference_declared_ports(self):
        bases = {"IRenderView": (), "ISurfacePage": ("IRenderView",), "ICaptureView": ("IRenderView",),
                 "ISurfaceCell": ("IRenderView",), "IMultiViewPage": ("IRenderView", "ISurfacePage"),
                 "IRdpChannelPage": ("IRenderView", "ISurfacePage")}
        for name, source in (("IMultiViewPage", MULTI), ("IRdpChannelPage", SINGLE), ("ISurfaceCell", CELL), ("ICaptureView", CONTROL)):
            declarations = " ".join(CONTRACTS.split("internal interface " + port, 1)[1].split(chr(10) + "}", 1)[0]
                                    for port in (name, *bases[name]))
            for member in re.findall("VM[.]([A-Za-z0-9_]+)", source):
                self.assertIn(member, declarations, name + "." + member)

    def test_xaml_handlers_and_original_chrome(self):
        for name in ("RdpSurfaceCell", "RdpChannelPage", "RdpMultiViewPage", "MstscaxCaptureView"):
            root = ET.parse(VIEWS / (name + ".xaml")).getroot()
            code = combine(VIEWS, name + "*.cs")
            for element in root.iter():
                for value in element.attrib.values():
                    if re.fullmatch("On[A-Z][A-Za-z0-9]+", value):
                        self.assertIn(" " + value + "(", code)
        for token in ("RelayoutWithFlip", "PlayPromoteAnimation", "UpdateSplitterVisibility", "FreezeWithCache", "SwapAsync", "SurfaceLayoutMain", "cell.IsPromoteTarget"):
            self.assertIn(token, MULTI)
        markup = read(VIEWS / "RdpSurfaceCell.xaml")
        self.assertGreaterEqual(markup.count('Stretch="Uniform"'), 2)
        self.assertIn("FreezeFrameEncoder.Encode", read(VIEWS / "SurfacePopOut.cs"))
        self.assertIn("WorkspaceLayout.Fit", TILE)
        self.assertIn("SaveWindowAsync(baseline, next)", MODEL)
        self.assertIn("new Dictionary<string, double>(p.SurfaceLayoutRatios)", MODEL)

    def test_connection_lifecycle_and_target_pinning(self):
        for mode in ("mstsc", "mstscax", "mstscax_capture", "embedded", "direct_gpu"):
            self.assertIn('("' + mode + '",', MODEL)
        self.ordered(MODEL, "current.State !=", "GraphicsDesktopMatches", '"desktop-prompt"', '"surface-prompt"',
                     "GraphicsConfirmAsync(GraphicsRoot", "CheckTarget();", '"open-desktop"', '"surface-prepare"',
                     'State: "ready"', "prepared.Instance == instance", '"surface-connect"', '"operation", instance')
        for evidence in ("s.Profile?.Version != profile.Version", "s.Position.Epoch != epoch", "s.Revision != snapshot.Revision",
                         "GraphicsChannel(id) != target", "desktop.Port == port", "_session.SendForEpochAsync"):
            self.assertIn(evidence, MODEL)
        self.assertNotIn('"surface-connect"', TILE + MULTI + CONTROL + SINGLE)
        self.assertNotIn('"surface-close"', TILE + CONTROL + read(VIEWS / "RdpChannelWindow.cs"))

    def test_expired_lease_does_not_authorize_replacement(self):
        self.ordered(TILE, 'Intent(_mounted ? "surface-renew" : "surface-mount")', "view.Pid != _target.Pid",
                     "view.Instance != _target.Instance", "view.Channel != _target.Channel", "view.Mode != _target.Mode", "_mounted = true")
        self.ordered(TILE, 'Intent("surface-unmount")', 'Intent("surface-released")', 'response.ObjectId != "released"', 'Released = true;')
        for evidence in ("Guid.NewGuid()", "GetWindowThreadProcessId(source", "TryCreateDirectPresentation", "_renderer.AdapterLuid == 0",
                         "_binding != gpu.Binding", "DirectGpuBridge.IsUsableFirstFrame", "_capture.Bind(_panel)"):
            self.assertIn(evidence, TILE)
        self.assertIn("_graphicsUnconfirmed.ContainsKey(key)", MODEL)
        self.assertIn("_graphicsRetiring.ContainsKey(key.Channel)", MODEL)
        self.assertIn("_graphicsRechecking.Add(key)", MODEL)
        self.assertIn("mount.Owner == owner && mount.Tile == tile", MODEL)
        self.assertIn("_session.Connected && Current?.Position.Epoch == key.Epoch", MODEL)

    def test_manual_input_is_exclusive_and_never_replayed(self):
        self.assertIn("cell.ShowSurface(window, multi: true)", MULTI)
        self.assertIn("!owner.Observer && GraphicsOwns", MODEL)
        self.assertIn("!((ISkydivePage)this).SkyBusy", MODEL)
        self.assertIn("!GraphicsLocked(tile.Target.Channel)", MODEL)
        for evidence in ("WindowActivationState.Deactivated", "LostFocus", "VirtualKey.Escape", "GetForegroundWindow()",
                         "tile.ClaimAsync", "tile.ReleaseControlAsync", "panel.ActualWidth", "panel.ActualHeight",
                         "RasterizationScale", '"relative"', '"hold-left"', '"ctrl-key"', '"shift-key"', '"release" : "track"'):
            self.assertIn(evidence, CONTROL)
        self.ordered(CONTROL, "private void FailInput", "_frozen = true", "Revoke();")
        self.assertNotIn("Retry", CONTROL)
        self.assertIn("!session.Owns(c.Lease)", HOST)
        self.assertIn("ExpireManualGrant();", HOST)

    def test_muting_is_bound_to_worker_and_reports_failure(self):
        session = read(SRC / "Yomori.Infrastructure.Windows" / "GraphicsSession.cs")
        self.ordered(session, "void SetMuted", "_child.HasExited", "ProcessAudioMute.TrySetMute(_pid, muted", "throw new InvalidOperationException", "_child.HasExited", "_muted = muted")
        self.assertIn('case "surface-mute":', HOST)
        self.assertIn("session.SetMuted(muted)", HOST)
        self.assertIn("updated.Muted == view.Muted", MODEL)

    def test_batch_scope_and_chunk_bounds(self):
        self.ordered(MODEL, 'new("activity", Target: batch)', 'new("script-lines", Target: batch)', 'new("shots", Target: batch)',
                     "shot.Size is < 45 or > 9 * 1024 * 1024", 'new("shot-part", Target: batch, Channel: shot.Channel, Name: shot.Stage, Offset: offset)',
                     "part.Length > shot.Size - offset", "offset += part.Length", "GraphicsSnapshot?.Position.Epoch != epoch")
        self.assertIn("row.Channel == id", MODEL)
        self.assertIn("_renderedCommandId != batch", SINGLE)


if __name__ == "__main__":
    unittest.main()
