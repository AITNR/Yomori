"""G04 offline source contracts and deterministic event replays. No WinUI or Host process."""
from dataclasses import dataclass, replace
from pathlib import Path
import re
import sys
import unittest

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)

APP = TESTS.parent / "src" / "Yomori.App"
VIEWS = APP / "Views"
MODEL = read_csharp(APP / "ViewModels/HostPageModels.Graphics.cs")
PORTS = read_csharp(APP / "ViewModels/SurfacePageContracts.cs")
WINDOW = read_csharp(VIEWS / "RdpChannelWindow.cs")
REGISTRY = read_csharp(VIEWS / "MstscaxCaptureWindow.cs")
MAIN = read_csharp(VIEWS / "MainWindow.xaml.cs")
CAPTURE = read_csharp(VIEWS / "MstscaxCaptureView.xaml.cs")
MULTI = read_csharp(VIEWS / "RdpMultiViewPage.FullScreen.cs")
TOOLBAR = read_csharp(VIEWS / "RdpSurfaceCell.Toolbar.cs")


def explicit(member):
    """Explicit interface implementations have no access modifier for method()."""
    block = MODEL.split(' ' + member + '(', 1)[1].split('\n    }', 1)[0]
    return ' '.join(block.split())


def ordered(case, text, *markers):
    start = 0
    for marker in markers:
        pos = text.find(marker, start)
        case.assertGreaterEqual(pos, 0, marker)
        start = pos + len(marker)


@dataclass(frozen=True)
class Identity:
    epoch: int = 1
    channel: str = "A"
    instance: int = 1
    mode: str = "embedded"
    pid: int = 42


@dataclass(eq=False)
class Popup:
    key: Identity
    page: object = None
    standalone: bool = False
    full: bool = True

    def show(self, full, fail=False):
        previous, self.full = self.full, full
        if fail:
            self.full = previous
            return
        self.standalone |= not full

    def owned_by(self, page):
        return self.page is page and self.full and not self.standalone


class Focus:
    """Foreground samples and activation notifications are deliberately independent."""
    def __init__(self, *windows):
        self.windows = {w.key.channel: w for w in windows}
        self.current = {w.key.channel: w.key for w in windows}
        self.main = self.foreground = self.display = object()
        self.generation = 0
        self.granted = True
        self.hidden = self.hard = False

    def sync(self, inactive, hard=False):
        hidden = hard or inactive or self.foreground is not self.main
        if (hidden, hard) != (self.hidden, self.hard):
            self.hidden, self.hard = hidden, hard
            if hidden:
                self.revoke()
        self.refresh()

    def revoke(self):
        self.granted = False
        self.generation += 1

    def reply(self, generation, display):
        if generation == self.generation and display is not None and display is self.display:
            self.granted = True

    def refresh(self):
        target = self.foreground
        if self.hard or (target is self.main and self.hidden):
            target = None
        elif target is not self.main and not (isinstance(target, Popup) and
                self.windows.get(target.key.channel) is target and self.current.get(target.key.channel) == target.key):
            target = None
        if target is not self.display:
            self.revoke()
            self.display = target

    def closed(self, window):
        if self.windows.get(window.key.channel) is window:
            del self.windows[window.key.channel]
        self.refresh()

    def replace_popup(self, new, close, show):
        channel = new.key.channel
        old = self.windows.get(channel)
        if old:
            if old.key == new.key:
                show(old)
                return
            close(old)
            if channel in self.windows or self.current[channel] != new.key:
                return
        self.windows[channel] = new
        if not show(new):
            self.closed(new)


class SurfaceTransfer(unittest.TestCase):
    def test_f11_and_click_keep_lease_when_not_ready(self):
        policy = PORTS.split('bool CanPopOut(', 1)[1].split(';', 1)[0]
        modes, states = policy.split('State:')
        self.assertEqual(set(re.findall(r'"([a-z_]+)"', modes)), {'embedded', 'mstscax_capture', 'direct_gpu'})
        self.assertEqual(set(re.findall(r'"([a-z_]+)"', states)), {'connected', 'presenting'})
        self.assertIn('Error: null', states)
        entry = explicit('ISurfacePage.OpenWindow')
        ordered(self, entry, 'GraphicsKey(id)', '!GraphicsCurrent(key)', '_graphicsPaused.Contains(key)',
                '_graphicsUnconfirmed.ContainsKey(key)', 'SurfaceIdentityKey.CanPopOut(GraphicsSurface(id))',
                'if (!CanOpen())', 'return;', 'MstscaxCaptureWindow.Open(')
        self.assertNotIn('.Detach()', entry)
        ordered(self, method(CAPTURE, 'OnKeyDownForHost'), 'VirtualKey.F11', 'WasKeyDown', 'Revoke()', 'FullScreenRequested')
        ordered(self, method(WINDOW, 'Show'), 'App.SurfaceCell.Identity(Key.Channel) != Key',
                'if (fullScreen &&', 'SurfaceIdentityKey.CanPopOut(', 'SetPresentation(fullScreen)')

    def test_menu_cannot_follow_a_replacement_in_the_same_slot(self):
        ordered(self, method(TOOLBAR, 'OnToolbarMenuOpening'), 'var display = _key ?? VM.Identity(channel)',
                'Add(layout.PopOut', 'Add(layout.FullScreen', 'source == PopOutButton || source == FullScreenButton',
                'display == null || display != VM.Identity(channel)', 'return;', 'click(source, args)')
        self.assertIn('SurfaceIdentityKey(Guid Epoch, string Channel, Guid Instance, string Mode, int Pid)', PORTS)

    def test_board_exit_only_closes_its_temporary_windows(self):
        ordered(self, MULTI, 'object _fullScreenOwner = new()', 'VM.OpenWindow(channelId, true, _fullScreenOwner)',
                'MstscaxCaptureWindow.CloseFullScreens(_fullScreenOwner)')
        self.assertIn('CloseMatching(window => window.IsFullScreenFor(owner))', REGISTRY)
        self.assertIn('!_standalone && ReferenceEquals(FullScreenOwner, owner) && IsFullScreen', WINDOW)
        ordered(self, method(WINDOW, 'Show'), 'SetPresentation(fullScreen)', 'Activate()', '_timer.Start()',
                '_standalone |= !fullScreen', 'catch', 'IsRegistered(this)', 'SetPresentation(wasFullScreen)')
        page = object()
        temporary, other, standalone = (Popup(Identity(), p) for p in (page, object(), None))
        standalone.show(False)
        standalone.show(True)
        temporary.show(False, fail=True)
        self.assertEqual([w for w in (temporary, other, standalone) if w.owned_by(page)], [temporary])
        temporary.show(False)
        temporary.show(True)
        self.assertFalse(temporary.owned_by(page))
        self.assertTrue(Popup(temporary.key, page).owned_by(page))

    def test_failed_reuse_pending_close_and_late_closed_are_scoped(self):
        opening = method(REGISTRY, 'Open')
        ordered(self, opening, 'created = null', 'try', 'existing.Show(fullScreen)', 'existing.Close()',
                'if (Windows.ContainsKey(key.Channel) || !canOpen()) return;', 'new RdpChannelWindow(',
                'FullScreenOwner = fullScreen ? fullScreenOwner : null', 'created = window',
                'Windows.ContainsKey(key.Channel) || !canOpen()', 'Windows.Add(', 'window.Closed +=',
                'if (Windows.GetValueOrDefault(key.Channel) != window) return;', 'Windows.Remove(',
                'window.Show(fullScreen)', 'created = null', 'catch (Exception error)',
                'created != null && ReferenceEquals(Windows.GetValueOrDefault(key.Channel), created)',
                '?.Close()', 'catch (Exception cleanup)',
                'if (ReferenceEquals(Windows.GetValueOrDefault(key.Channel), created)) Windows.Remove(',
                'created.CancelFailedOpen()')
        ordered(self, method(WINDOW, 'CancelFailedOpen'), '_timer.Stop()', '-= Refresh', '_cell.Detach()')
        ordered(self, method(REGISTRY, 'CloseMatching'), 'foreach', 'try', 'IsRegistered(window)', 'window.Close()', 'catch')
        for changed in ({}, {'epoch': 2}, {'instance': 2}, {'pid': 43}, {'mode': 'direct_gpu'}):
            old = Popup(Identity())
            new = Popup(replace(old.key, **changed))
            state = Focus(new)
            state.foreground = old
            state.sync(True)
            self.assertIsNone(state.display)
            state.foreground = new
            state.refresh()
            state.closed(old)
            self.assertIs(state.display, new)
            state.current['A'] = replace(new.key, instance=99)
            state.refresh()
            self.assertIsNone(state.display)

    def test_foreground_exception_is_bound_to_view_window_and_full_identity(self):
        guard = method(MODEL, 'GraphicsCanDisplay')
        ordered(self, guard, '_detached', '_graphicsClosing', '!GraphicsCurrent(key)', 'GraphicsHardPaused: false',
                'if (owner.IsPopup)', '_graphicsPopupOnly', 'MstscaxCaptureWindow.IsForeground(key, owner)',
                '!_graphicsHidden && MstscaxCaptureView.IsForeground(main)')
        ordered(self, method(REGISTRY, 'IsForeground'), 'Windows.TryGetValue(key.Channel', '!window.IsClosed',
                'window.Key == key', 'ReferenceEquals(host, window)', 'root == window.Content?.XamlRoot',
                'MstscaxCaptureView.IsForeground(window)')
        ordered(self, method(CAPTURE, 'Attach'), 'target.Key != key', '!MstscaxCaptureWindow.IsRegistered(target)', 'Detach()',
                'VM.Attach(this, key, observer)')
        ordered(self, method(CAPTURE, 'IsForeground'), 'GetForegroundWindow()', 'foreground != 0',
                'foreground == WinRT.Interop.WindowNative.GetWindowHandle(window)', 'IsWindowVisible(foreground)')
        self.assertIn('!GraphicsCanDisplay(owner, key)', explicit('ICaptureView.Attach'))
        self.assertIn('!GraphicsCanDisplay(owner, SurfaceIdentityKey.Of(tile.Epoch, tile.Target))) owner.Detach()', MODEL)
        self.assertIn('GraphicsCanDisplay(owner, SurfaceIdentityKey.Of(tile.Epoch, tile.Target));', MODEL)

    def test_reentrant_close_and_failed_show_leave_the_successor_intact(self):
        old = Popup(Identity())
        state = Focus(old)
        state.replace_popup(Popup(old.key), self.fail, lambda window: False)
        self.assertIs(state.windows['A'], old)
        next_key = state.current['A'] = replace(old.key, instance=2)
        requested, successor = Popup(next_key), Popup(next_key)
        state.replace_popup(requested, lambda old: None, self.fail)  # close failed or still pending
        self.assertIs(state.windows['A'], old)

        def supersede(window):
            state.closed(window)
            state.windows['A'] = successor
            return False

        state.replace_popup(requested, supersede, self.fail)
        self.assertIs(state.windows['A'], successor)
        state.closed(successor)
        state.replace_popup(requested, self.fail, supersede)
        state.closed(requested)
        self.assertIs(state.windows['A'], successor)

    def test_focus_event_order_and_hard_pause_transitions(self):
        for term in ('_windowSubscriptionsClosed', '_releaseWindow != null', '_exiting', '_closingHost',
                     '_hiddenToTray', 'OverlappedPresenterState.Minimized', 'IsIconic(NativeHandle)'):
            self.assertIn(term, MAIN.split('bool GraphicsHardPaused =>', 1)[1].split(';', 1)[0])
        ordered(self, method(MAIN, 'SetGraphicsSuspended'), 'hard = GraphicsHardPaused',
                'hard || suspended || !MstscaxCaptureView.IsForeground(this)', '_graphicsHardPaused == hard',
                'if (hard) App.PageModels.SuspendGraphics()', 'else if (suspended) App.PageModels.SuspendMainGraphics()',
                'else App.PageModels.ResumeGraphics()')
        for foreground_first in (True, False):
            a, b = Popup(Identity()), Popup(Identity(channel='B'))
            state = Focus(a, b)
            if foreground_first:
                state.foreground = a
            state.sync(True)
            state.foreground = a
            state.refresh()
            self.assertIs(state.display, a)
            self.assertFalse(state.granted)
            state.sync(True, hard=True)
            self.assertIsNone(state.display)
            state.foreground = b
            state.refresh()
            self.assertIsNone(state.display)
            state.sync(True, hard=False)
            self.assertIs(state.display, b)
            state.foreground = a
            state.refresh()
            self.assertIs(state.display, a)
            state.foreground = object()
            state.sync(False)  # late main activation while another process is foreground
            self.assertIsNone(state.display)
            state.foreground = state.main
            state.sync(False)
            self.assertIs(state.display, state.main)
            self.assertFalse(state.granted)

    def test_late_input_reply_cannot_restore_manual_control(self):
        ordered(self, method(MODEL, 'SuspendMainGraphics'), '_graphicsHidden = true', 'owner.Revoke()', 'RefreshGraphics()')
        ordered(self, method(CAPTURE, 'Revoke'), '++_generation', '_grant = null', 'ReleaseAsync(tile, prior)')
        ordered(self, method(CAPTURE, 'ToggleControlAsync'), 'generation = ++_generation', 'await tile.ClaimAsync',
                'generation != _generation || !CanSend(tile)', 'await ReleaseAsync(tile, token)', 'return;', '_grant = token')
        self.assertNotIn('ClaimAsync', MODEL + REGISTRY + WINDOW)
        popup = Popup(Identity())
        state = Focus(popup)
        state.foreground = popup
        state.sync(True)
        pending = state.generation
        state.foreground = None
        state.refresh()
        state.foreground = popup
        state.refresh()
        state.reply(pending, popup)
        self.assertFalse(state.granted)
        state.reply(state.generation, popup)
        self.assertTrue(state.granted)
        state.closed(popup)
        self.assertFalse(state.granted)


if __name__ == '__main__':
    unittest.main()
