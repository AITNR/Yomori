"""Offline source checks for the original WinUI settings and existing Web bridge."""
from pathlib import Path
import re
import unittest
from xml.etree import ElementTree

from _csharp_checks import method, read_csharp


APP = Path(__file__).resolve().parents[1] / 'src' / 'Yomori.App'
VIEWS = APP / 'Views'
MODELS = APP / 'ViewModels'


class OriginalLanSettings(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.page = read_csharp(VIEWS / 'SettingsPage.Lan.cs')
        cls.desktop = read_csharp(VIEWS / 'SettingsPage.Lan.Desktop.cs')
        cls.observation = read_csharp(VIEWS / 'SettingsPage.Lan.Observation.cs')
        cls.input_ui = read_csharp(VIEWS / 'SettingsPage.Lan.Input.cs')

    def ordered(self, source, *parts):
        offset = 0
        for part in parts:
            found = source.find(part, offset)
            self.assertGreaterEqual(found, 0, f'Missing or out of order: {part}')
            offset = found + len(part)

    def test_original_section_owns_loaded_lifetime_only(self):
        page = read_csharp(VIEWS / 'SettingsPage.xaml.cs')
        self.ordered(page, 'InitializeComponent();', 'InitializeLanSettings(LanSection);')
        root = ElementTree.parse(VIEWS / 'SettingsPage.xaml').getroot()
        name = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
        self.assertEqual(sum(node.get(name) == 'LanSection' for node in root.iter()), 1)
        self.ordered(self.page, 'Loaded +=', 'current ??= new LanSettings(', 'Unloaded +=',
                     'current?.Close()', 'current = null', 'panel.Children.Clear()')
        self.ordered(method(self.page, 'Close'), '_session.Changed -= HostChanged', '_owner.Closed -= OwnerClosed',
                     '_lanPoll.Stop()', '_closed.Cancel()', 'StopLanAsync(')
        self.ordered(method(self.page, 'ReadSnapshotAsync'), 'ct.ThrowIfCancellationRequested()',
                     '_session.RefreshAsync().WaitAsync(ct)', 'ct.ThrowIfCancellationRequested()', 'return View')
        changed = method(self.page, 'HostChanged')
        self.ordered(changed, '_starting.Cancel()', '!MatchesLanHost(desktop)', 'StopLanAsync(')
        sources = self.page + self.desktop + self.observation + self.input_ui
        self.assertNotRegex(sources, r'WorkspaceWindow|WorkspaceDisplay|Process\.Start|new HostClient|new HostSession|TcpListener\(')
        self.assertEqual(sources.count('LanDesktop.StartAsync('), 1)

    def test_package_only_exposes_verified_combinations(self):
        path = APP / 'Services' / 'LanMediaHost.cs'
        for observation, remote_input, expected in ((False, False, 'default'), (False, True, 'default'),
                                                    (True, False, 'new(true, false)'), (True, True, 'new(true, true)')):
            with self.subTest(observation=observation, remote_input=remote_input):
                source = read_csharp(path, symbols={'YOMORI_WEB_OBSERVATION_VERIFIED': observation,
                                                    'YOMORI_WEB_INPUT_VERIFIED': remote_input})
                self.assertEqual(re.findall(r'LanMediaAccess\s+Package\s*=>\s*([^;]+);', source), [expected])
        choices = method(self.page, 'AddLanGrantOptions')
        self.ordered(choices, 'Add("web",', 'Add("web-tasks",', 'package.Observation ? Add("web-observation",',
                     'package.Input ? Add("web-input",', 'tasks.IsEnabled = web.IsOn', 'tasks.IsOn = false',
                     'package.LaunchOptions(web.IsOn, boxes["graphics"].IsOn, boxes["agent"].IsOn, observation?.IsOn == true)',
                     'input.IsOn = false', 'observation.IsOn = false')
        self.assertNotIn('boxes["input"]', choices)
        checks = Path(__file__).parent / 'LanChecks' / 'LanChecks.csproj'
        includes = [node.get('Include') for node in ElementTree.parse(checks).iter('Compile')]
        self.assertEqual([p for p in includes if p.endswith('LanMediaHost.cs')], ['../../src/Yomori.App/Services/LanMediaHost.cs'])

    def test_confirmed_launch_does_not_transfer_to_existing_or_replaced_host(self):
        endpoint = read_csharp(MODELS / 'HostSession.Windows.cs')
        self.ordered(endpoint, 'Process.Start(info)', 'view.Profile?.Policy?.HostPid == process.Id && !process.HasExited')
        session = read_csharp(MODELS / 'HostSession.cs')
        self.assertIn('LaunchedEpoch = attachment.Launched ? attachment.View.Position.Epoch : null', session)
        self.assertIn('LaunchedEpoch = null', method(session, 'Offline'))
        settings = read_csharp(MODELS / 'HostPageModels.Settings.Network.cs')
        self.ordered(settings, 'ISettingsPage.AuthorizeAsync(', '_session.LaunchedEpoch != now.Position.Epoch',
                     'return false;', 'RememberLanGrants(now, grants);', 'return true;')
        rights = read_csharp(MODELS / 'HostPageModels.Lan.cs')
        self.ordered(rights, 'LanLaunchGrant.Capture(', '_session.LaunchedEpoch, grants)',
                     '_lanGrant.Matches(_session.WorkspaceId, view.Profile?.Policy?.HostPid, view.Position.Epoch, _session.LaunchedEpoch)')
        self.assertIn('_models.LanGrantFor(view).Tasks', self.desktop)
        self.assertIn('_models.LanGrantFor(view).Host.Access', self.desktop)

    def test_private_network_and_certificate_before_bridge_and_revocation_before_ui(self):
        self.ordered(method(self.desktop, 'OpenLanAsync'), 'network.AdapterId, network.NetworkId', 'cert.Sha256',
                     'LanEndpoint.ResolveEndpoint(options)', 'ReadSnapshotAsync(ct)', '_id != options.Workspace',
                     'View.Position.Epoch != options.Epoch', 'LanDesktop.StartAsync(options, ct, CanGrantLanTasks(View), media)',
                     'ct.ThrowIfCancellationRequested()', '!MatchesLanHost(desktop)', '_lan = desktop', '_lanPoll.Start()')
        self.ordered(method(self.desktop, 'StopLanAsync'), '_lan = null', 'desktop.DisposeAsync()', '_lanPoll.Stop()',
                     'ResetLanInput(false)', 'ResetObservation(false)', '_lanTaskSummaries.Clear()', '_lanQr.Source = null', 'await stopped')
        self.ordered(method(self.desktop, 'CreateLanCertificateAsync'), 'ContentDialogButton.Close',
                     'ContentDialogResult.Primary', '_closed.IsCancellationRequested', 'LanCertificates.CreateLocal(')

    def test_pairing_and_task_scope_rechecked_after_confirmation(self):
        self.ordered(method(self.desktop, 'RenderLan'), 'c.IsChecked == true', 'ReadSnapshotAsync(', 'active != _lan',
                     'latest.Profile?.Version != profile', 'channels.Except(Channels(latest)', 'active.ApproveAsync(')
        self.ordered(method(self.desktop, 'ChooseLanTasksAsync'), 'TasksEnabled: true', '!CanGrantLanTasks(basis)',
                     'device.Channels.Contains(queue.Channel)', 'ContentDialogButton.Close', 'ContentDialogResult.Primary',
                     'ReadSnapshotAsync(', '!CanGrantLanTasks(latest)', 'latest.Position.Epoch != basis.Position.Epoch',
                     'latest.TodayKey != basis.TodayKey', 'latest.TodayScope != scope', 'latest.Revision != basis.Revision',
                     'latest.Profile?.Version != basis.Profile.Version', 'expires < device.ExpiresAt', 'desktop.GrantTasksAsync(')
        for call in ('RevokeTasksAsync(', 'RevokeAsync('):
            self.assertIn(call, self.desktop)

    def test_observation_does_not_enable_input(self):
        self.ordered(method(self.observation, 'AddObservationSettings'), 'if (!enabled)', 'DismissInputPanel()',
                     'desktop.SetInputEnabledAsync(false', 'desktop.SetObservationEnabledAsync(enabled')
        self.assertNotIn('SetInputEnabledAsync(true', self.observation)
        self.ordered(method(self.observation, 'SelectionArguments'), 'ObservationConnected(desktop)',
                     '_models.LanGrantFor(view).Host.SelectionArguments', 'view.Agents', 'view.Surfaces', 'LocalDisplay(')
        self.ordered(method(self.observation, 'AddObservationSettings'), '_copySelection.Click +=',
                     'SelectionArguments() is not { } arguments', 'package.SetText(arguments)',
                     'IsAllowedInHistory = false', 'IsRoamable = false', 'Clipboard.SetContentWithOptions(package, options)')
        self.ordered(method(self.observation, 'ApproveObservationAsync'), 'ReadSnapshotAsync(limit.Token)',
                     'CurrentLanMedia(snapshot).Observation', 'snapshot.Position.Epoch == review.Epoch',
                     'review.Workspace == _id', 'review.ExpiresAt > DateTimeOffset.UtcNow',
                     'lifetime.IsCancellationRequested', 'desktop.DecideObservationAsync(review, valid,')
        self.assertIn('desktop.StopObservationAsync(review,', method(self.observation, 'ShowObservation'))

    def test_input_stays_on_original_foreground_single_view(self):
        self.ordered(method(self.input_ui, 'LocalDisplay'), 'GraphicsControl(channel)', 'is not RdpChannelWindow',
                     'display.Overlay.IsLoaded', 'display.Tile.Epoch != epoch', 'display.Tile.Target.Instance != instance',
                     'display.Tile.LiveBinding == Guid.Empty')
        self.ordered(method(self.input_ui, 'InputDisplay'), 'review.Workspace != _id', '!CurrentLanMedia(view).Input',
                     '!_observationRequestsEnabled', 'view.Position.Epoch != review.Epoch', 'review.ConfigVersion',
                     '!c.InputLocked', 's.Viewers == 1', 'display.Tile.LiveBinding != review.Binding', 'GetForegroundWindow()')
        self.ordered(method(self.input_ui, 'ApproveInputAsync'), 'ReadSnapshotAsync(limit.Token)', 'InputDisplay(review, snapshot)',
                     'InputDisplay(review, _view)', 'lifetime.IsCancellationRequested', 'desktop.DecideInputAsync(review, valid,')
        for handle in ('InputDisplayActivated', 'InputDisplayClosed', 'InputOverlayUnloaded'):
            self.assertIn('+= ' + handle, method(self.input_ui, 'ShowInputPanel'))
            self.assertIn('-= ' + handle, method(self.input_ui, 'DismissInputPanel'))
            self.assertIn('StopLocalInput()', method(self.input_ui, handle))
        self.assertIn('desktop.VerifyInputReleaseAsync(review,', method(self.input_ui, 'AddLanInputSettings'))


if __name__ == '__main__':
    unittest.main()
