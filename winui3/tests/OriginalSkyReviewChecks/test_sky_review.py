"""K03/A12/A18. Read production source only, without starting WinUI or Host."""
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp
from OriginalA18Checks.test_a18 import ordered

SRC = TESTS.parent / 'src'
VIEWS = SRC / 'Yomori.App' / 'Views'
VM = SRC / 'Yomori.App' / 'ViewModels'
HOST = SRC / 'Yomori.Host'


def member(folder, file, name):
    return method(read_csharp(folder / (file + '.cs')), name)


def popup_keys(source):
    handler = source.split('_cell.KeyDown +=', 1)[1].split('};', 1)[0]
    # Limit the shortcut to the existing local stop. No ordinary task fallback.
    ordered(' '.join(handler.split()),
            'if (e.Key == VirtualKey.F8 && App.Shell.SkyBusy) { App.Shell.StopSky(); e.Handled = true; return; }',
            'if (e.Key == VirtualKey.F11 || e.Key == VirtualKey.Escape && IsFullScreen)',
            'if (!e.KeyStatus.WasKeyDown) ToggleFullScreen();')
    if 'StopAsync(' in handler or 'BeginStopPending(' in handler or handler.count('StopSky(') != 1:
        raise AssertionError('The popup must only stop the current Sky session')


def require_viewer_guard(guard, owner):
    # Look only in the rejection condition, not later command construction or logging.
    for field in ('Channel', 'Instance', 'Lease', 'Binding', 'ViewerWindow'):
        if not re.search(rf'\b{owner}\.{field} != c\.{field}\b', guard):
            raise AssertionError('Missing original viewer comparison: ' + field)


class SkyReviewChecks(unittest.TestCase):
    def test_header_reselection_and_unready_display(self):
        tree = ET.parse(VIEWS / 'MainWindow.xaml')
        names = {element.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name'): element for element in tree.iter()}
        self.assertEqual(names['CurrentChannelFlyout'].get('Opening'), 'OnCurrentChannelFlyoutOpening')
        self.assertTrue({'DriveStart', 'DriveStop', 'DriveInspect', 'DriveTargetFlyout'} <= names.keys())
        self.assertIn('AddSkydiveChoice()', member(VIEWS, 'MainWindow.xaml', 'OnCurrentChannelFlyoutOpening'))
        header = read_csharp(VIEWS / 'MainWindow.SkydiveHeader.cs')
        ordered(method(header, 'InitializeDriveHeader'), 'DriveTargetFlyout.Opening', 'button.Click',
                'VM.SkyBasis != basis', 'VM.AllInputLocked(id) || VM.SkyBusy) return;', 'VM.StopSky();',
                '_driveChannel = id;', '_driveEpoch = basis.Epoch;', 'DriveStart.Click', 'RunDriveAsync(inspect: false)',
                'DriveInspect.Click', 'RunDriveAsync(inspect: true)', 'DriveStop.Click', 'VM.StopSky()')
        ordered(method(header, 'RunDriveAsync'), '_driveEpoch != VM.SkyBasis?.Epoch', 'VM.AllInputLocked(id)',
                'GraphicsControl(id) == null', 'OpenSkyGraphicsAsync(id)', 'return;',
                'if (inspect) await VM.InspectSkyAsync(id);', 'else await VM.StartSkyAsync(id);')

    def test_popup_menu_rechecks_identity_after_manual_release(self):
        ordered(member(VIEWS, 'RdpChannelWindow', 'Refresh'), 'App.SurfaceCell.Identity(Key.Channel) != Key',
                '_cell.ShowSurface(this, popup: true)')
        cell = read_csharp(VIEWS / 'RdpSurfaceCell.xaml.cs')
        self.assertIn('EnableResponsiveToolbar();', method(cell, 'RdpSurfaceCell'))
        ordered(method(cell, 'ShowSurface'), '_multi = multi;', 'DisplayView.Attach(target, window, multi, popup)')
        toolbar = read_csharp(VIEWS / 'RdpSurfaceCell.Toolbar.cs')
        ordered(method(toolbar, 'EnableResponsiveToolbar'), '_toolbarMenu.Opening += OnToolbarMenuOpening',
                'MoreButton.Flyout = _toolbarMenu')
        ordered(method(toolbar, 'OnToolbarMenuOpening'), 'access() && !_multi && view.Mode == "direct_gpu"',
                'sky.SkyBusy', 'sky.StopSky()', 'sky.StartSkyAsync(channel)', 'sky.StartSkyAsync(channel, true)',
                'sky.InspectSkyAsync(channel)', 'item.Click', '_channelId != channel', 'key != VM.Identity(channel)',
                'DisplayView.Revoke()', 'await DisplayView.Releasing;', 'version == _menuVersion',
                'key == VM.Identity(channel)', 'await action()')

    def test_popup_f8_is_local_and_only_stops_a_busy_sky_session(self):
        popup = read_csharp(VIEWS / 'RdpChannelWindow.cs')
        popup_keys(popup)
        with self.assertRaises(AssertionError):
            popup_keys(popup.replace(' && App.Shell.SkyBusy', ''))
        capture = member(VIEWS, 'MstscaxCaptureView.xaml', 'OnKeyDownForHost')
        self.assertNotIn('VirtualKey.F8', capture)
        ordered(capture, 'if (!Active) return;', 'var key = (int)e.Key;',
                'if (key is not (8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90))) return;',
                'e.Handled = true;', 'await SendGestureAsync(')
        console = read_csharp(VIEWS / 'WorkspaceSkyConsole.cs')
        ordered(console, 'void KeyDown(', 'args.Key != VirtualKey.Enter || session.Composing) return;',
                'args.Handled = true;', 'input.KeyDown += KeyDown;')

    def test_confirmation_is_bound_before_and_after_dialog(self):
        viewer = member(VM, 'HostPageModels.SkyViewer', 'SkyViewAsync')
        ordered(viewer, 'GraphicsControl(channelId)', 'graphics.Tile.LiveBinding == Guid.Empty',
                'graphics.Tile.Target.Channel != channelId', 'var binding = tile.LiveBinding;',
                'ReferenceEquals(_skyRun, stop)', 'tile.Epoch == basis.Epoch', 'tile.LiveBinding == binding',
                'SkyCurrent(basis)', 'bool Valid() => !ct.IsCancellationRequested && Bound()',
                'if (!Valid()) throw', 'dialog.XamlRoot = root;', 'dialog.DefaultButton = ContentDialogButton.Close;',
                'await dialog.ShowAsync()', 'if (!Valid()) throw', 'return choice;',
                'window.Activated += FocusChanged', 'window.Closed += Closed', 'overlay.Unloaded += Detached',
                'GetWindowHandle(window)', 'SkyInspectAsync(tile, hwnd, binding, stop, Valid',
                'SkyLiveAsync(tile, hwnd, binding, basis, external, console, stop, Valid')
        # The shared method selector requires an explicit access modifier.
        sky = read_csharp(VM / 'HostPageModels.Sky.cs').replace('partial void RefreshSky()', 'private void RefreshSky()')
        ordered(method(sky, 'RefreshSky'), 'view.Active != null',
                '_skyExternal && profile.Policy?.Mcp != "write") _skyRun?.Cancel()',
                '_skyBasis.Epoch != next.Epoch', 'if (rebind) { _skyRun?.Cancel();')

    def test_observation_and_explicit_control_consent_are_separate(self):
        source = read_csharp(VM / 'HostPageModels.SkyLive.cs')
        ordered(method(source, 'SkyLiveAsync'), 'mode = WorkspaceLiveMode.Observe;', 'scope.SelectedIndex == 1',
                'tile.PrepareLiveAsync(', '!WorkspaceLiveApproval.MatchesScope(desktop, view)',
                'sky.Control && snapshot.Snapshot.AllowInput', 'InputLocked == false;',
                'choice == ContentDialogResult.Secondary && canControl', 'await ApproveLiveControlAsync(',
                'if (selected == null)', 'return;', 'mode = selected.Value;', 'choice != ContentDialogResult.Primary',
                'return;', 'Check();', 'tile.OpenLiveAsync(', 'if (mode != WorkspaceLiveMode.Observe)', 'tile.BindLiveControl(')
        ordered(method(source, 'ApproveLiveControlAsync'), 'WorkspaceLiveApproval.Allowed(mode, instruction)',
                'IsPrimaryButtonEnabled = false', 'await confirm(dialog) == ContentDialogResult.Primary && modes.SelectedIndex >= 0')

    def test_stop_keeps_original_binding_even_after_remount(self):
        tile = read_csharp(VIEWS / 'WorkspaceTile.cs')
        ordered(method(tile, 'BindLiveControl'), 'var basis = Intent("control.live")', 'Target = review.ToString("N")',
                'basis.Binding == LiveBinding', 'if (!Current()) throw', 'await ExchangeAsync(basis with',
                'if (!Current()) throw', 'result.OperationId != operation')
        revoke = method(tile, 'RevokeLiveAsync')
        self.assertNotIn('CanInput', revoke)
        ordered(revoke, 'Intent("sky-review")', 'Enabled = false', 'ViewerWindow = window',
                'Target = review.ToString("N")', 'Binding = originalBinding', 'await ExchangeAsync(command, Epoch)')
        for file, name in [('SkyLive', 'SkyLiveAsync'), ('SkyReview', 'SkyInspectAsync')]:
            body = member(VM, 'HostPageModels.' + file, name)
            ordered(body, 'revocation ??= tile.RevokeLiveAsync(window, ticket, binding)', 'ct.Register(', 'finally')

    def test_old_review_cannot_approve_or_stop_its_successor(self):
        source = ' '.join(read_csharp(HOST / 'HostState.cs').split())
        progress = source.split('case "sky-progress":')[1].split('case "sky-review":')[0]
        ordered(progress, 'ExpireSkyReview()', 'progress.Code != ticket', 'progress.Peer != peer',
                'ObjectId: "ended"', 'progress.Touch(')
        require_viewer_guard(progress.split('ObjectId: "ended"')[0], 'bound')
        review = source.split('case "sky-review":')[1].split('case "', 1)[0]
        ordered(review, 'ExpireSkyReview()', 'c.Enabled == false', '_skyReview?.Code != stopCode) return new(id, Position);',
                'review.Peer != peer', 'review.LocalLive || review.Approved', 'review.Paused',
                'c.Target != review.Code.ToString("N")', 'return Failure(id, "denied"',
                'if (c.Enabled == true) _skyReview = review with { Approved = true', 'else EndSkyReview(')
        require_viewer_guard(review.split('return Failure(')[0], 'viewer')

    def test_preview_matches_the_confirmed_target_before_and_after_capture(self):
        review = member(VM, 'HostPageModels.SkyReview', 'SkyInspectAsync')
        ordered(review, 'if (view.Review is not Guid ticket)', 'await confirm(SkyReviewPrompt(view))',
                'return;', 'decision != ContentDialogResult.Primary || !current()', 'return;',
                'tile.ReviewSkyAsync(window, ticket, true, view.Preview, view.Navigation, view.Frames, view.ReaderPid)',
                'await tile.SkyProgressAsync(window, ticket)', 'if (!current()) break;', 'await Revoke();')
        inspect = member(HOST, 'HostState.Sky', 'InspectSkyAsync')
        ordered(inspect, 'InputSurfaceReady(session, c.Lease, c.Binding)', 'ManualInput.Focused(',
                'agent.InspectionGeneration(session.Target) != generation', 'await agent.InspectForegroundAsync(',
                'delivery is { Approved: true, Preview: true, Paused: false }',
                'delivery.View == result && delivery.Reference == reference', 'ExpireSkyReview()',
                '!ReferenceEquals(delivery, _skyReview) || !Current()', 'await agent.PreviewForegroundAsync(',
                'await _gate.WaitAsync()', '!Current()', 'ExpireSkyReview()', '!ReferenceEquals(delivery, _skyReview)',
                'delivery.Generation != generation', 'delivery.Reference != reference', 'delivery.View != result',
                'ActiveAdapter != adapter', 'image?.Invoke(frame)')

    def test_host_expires_reviews_on_focus_identity_and_policy_changes(self):
        expire = member(HOST, 'HostState.Sky', 'ExpireSkyReview')
        ordered(expire, 'review.Delegated && (!MayDelegate', 'EndSkyReview("revoked")',
                'review.ControlMode != null && (!AllowInput || !_config.SkyPreferences.Control)',
                'EndSkyReview("revoked")', 'review.ContactLost()', 'EndSkyReview("expired")',
                'review.Lifetime', '!ManualInput.Focused(', '_viewers.GetValueOrDefault(c.Instance) != review.Peer',
                '!InputSurfaceReady(session, c.Lease, c.Binding)', 'session.Target.Version != _config.Version',
                'InspectionGeneration(session.Target) != review.Generation', 'EndSkyReview(')

    def test_old_open_and_delegation_are_bound_to_original_viewer(self):
        for file, name, command, owner in [('VideoPipe', 'OpenLocalLiveAsync', 'sky-live-open', 'review'),
                                           ('Delegation', 'LocalInstruction', 'sky-live-instruction', 'live')]:
            body = member(HOST, 'HostState.' + file, name)
            ordered(body, 'ExpireSkyReview()', '_skyReview is not', f'peer != {owner}.Peer',
                    f'c != new Command("{command}"', f'Target: {owner}.Code.ToString("N")',
                    'Channel: viewer.Channel', 'Instance: viewer.Instance', 'Lease: viewer.Lease',
                    'Binding: viewer.Binding', 'ViewerWindow: viewer.ViewerWindow', 'return Denied();')
        opened = member(HOST, 'HostState.VideoPipe', 'OpenLocalLiveAsync')
        ordered(opened, 'Approved: false', 'viewer.Version != _config.Version', 'TryConfirmation(',
                '_delegation.Approve(op, review.Code, mode)', 'Approved = true', 'await VideoStatusAsync(',
                'ReferenceEquals(_skyReview, approved)', 'pipe.LocalReader()')

    def test_host_rechecks_live_authority_and_drains_without_resending(self):
        source = read_csharp(HOST / 'HostState.LiveControl.cs')
        ordered(method(source, 'EndLiveReview'), '_skyReview = null;', '_liveStop?.Cancel();', 'StopVideoPipe();')
        control = method(source, 'ControlLiveAsync')
        guard = control.split('return Denied();', 1)[0]
        require_viewer_guard(guard, 'viewer')
        for field in ('Instance', 'Lease', 'Channel', 'Binding', 'ViewerWindow'):
            with self.subTest(field=field), self.assertRaises(AssertionError):
                require_viewer_guard(guard.replace(f'viewer.{field} != c.{field}', 'false'), 'viewer')
        ordered(control, 'ExpireSkyReview()', '_entries.ContainsKey(c.Operation)', 'Approved: true, Paused: false',
                'review.Peer != peer', 'review.Code.ToString("N") != c.Target', 'c.Version != viewer.Version',
                'c.Version != _config.Version', 'return Denied();', 'ReferenceEquals(Volatile.Read(ref _skyReview), review)',
                'gpu.View.Binding == c.Binding', 'ManualInput.Focused(', 'endpoint.InspectionGeneration(session.Target) != generation',
                'if (!Current())', 'Save(entry)', 'if (!Authorized()', 'endpoint.ControlLiveAsync(',
                'if (!Authorized()) { stop.Cancel(); break; }', 'outcome = await pending;', 'bool current = Current();',
                'if (uncertain) Block();', 'if (ReferenceEquals(_skyReview, review))')
        self.assertEqual(control.count('endpoint.ControlLiveAsync('), 1)
        self.assertEqual(control.count('pipe.ControlDesktopAsync('), 1)


if __name__ == '__main__':
    unittest.main()
