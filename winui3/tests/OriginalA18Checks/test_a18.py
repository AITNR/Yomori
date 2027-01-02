"""Offline A18 source guards. Run with python -B, no application or service required."""
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
VM = APP / 'ViewModels'
VIEWS = APP / 'Views'
HOST = SRC / 'Yomori.Host'


def code(folder, name):
    return read_csharp(folder / (name + '.cs'))


def host_method(name, member):
    # The common selector expects no parentheses in a member's return type.
    source = re.sub(r'Task<\(object(?: Result)?, bool(?: Failed)?\)>', 'Task<Result>', code(HOST, name))
    return method(source, member)


def ordered(body, *parts):
    offset = 0
    for part in parts:
        index = body.find(part, offset)
        if index == -1:
            raise AssertionError('Missing or misplaced guard: ' + part)
        offset = index + len(part)


def control(page, name):
    node = ET.parse(VIEWS / (page + '.xaml'))
    return next(e for e in node.iter() if e.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name') == name)


def direct(body):
    for forbidden in ('SerializedAsync(', '_gate.', 'AttachAsync(', 'ClearPending(', 'RefreshCoreAsync(', 'ExchangeAsync(', 'Journal.'):
        if forbidden in body:
            raise AssertionError('Emergency dispatch uses ordinary operation: ' + forbidden)
    if body.count('Endpoint.SendAsync(') != 1:
        raise AssertionError('Expected exactly one dispatch')
    ordered(body, 'RequireConnection(target)', 'Validate(command, current)', 'CheckEmergency(command, target.Basis, current)',
            'if (!_inFlight.Add(key)) throw', 'retired?.Cancel()', 'Endpoint.SendAsync(command, epoch, token)', 'token.ThrowIfCancellationRequested()',
            'RequireConnection(target)', 'reply.Position.Epoch != epoch', 'CheckEmergency(command, target.Basis, current, receipt: true)',
            'reply.Error != null', 'reply.ObjectId != command.Target',
            'command.Target == "all" && reply.ObjectId != "off"', 'LimitAccess(current, reply.ObjectId)', 'finally', '_inFlight.Remove(key)')


class OriginalA18(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.session = code(VM, 'HostSession')
        cls.urgent = code(VM, 'HostSession.Emergency')
        cls.network = code(VM, 'HostPageModels.Settings.Network')
        cls.settings = code(VIEWS, 'SettingsPage.xaml')
        cls.access = code(VIEWS, 'SettingsPage.Host')
        cls.close = code(VIEWS, 'MainWindow.Close')
        cls.shell = code(VM, 'HostPageModels.ShellCommands')

    def test_original_buttons_and_f8_remain_reachable_while_busy(self):
        main = code(VIEWS, 'MainWindow.xaml')
        button = control('MainWindow', 'StopButton')
        self.assertEqual(button.get('Click'), 'OnStopClicked')
        self.assertIn('VM.CanStop', button.get('IsEnabled'))
        ordered(main, 'OnStopClicked(', 'BeginStopPending()', 'IsTextEntry(', '!VM.CanStop', 'BeginStopPending();',
                'private async void BeginStopPending', 'var attempt = ++_stopAttempt', 'await VM.StopAsync(', 'attempt == _stopAttempt')
        ordered(main, 'SameMenuTarget() && VM.GetChannelRunControls(scope.Id).CanStop', 'VM.StopScope(scope.Id)',
                'VM.StopScope(scope.Id, stopScriptOnly: true)', 'stop.IsEnabled = state.CanStop;')
        ordered(method(code(VIEWS, 'MainWindow.Host'), 'OnHostChanged'), '_stopPending', '!session.Connected',
                '!HostShellProjection.SameRun(_stopBasis, view)', 'EndStop(null)')
        model = code(VM, 'HostPageModels.Shell')
        self.assertIn('ShellStopAvailable => !_detached && _session.Connected && SameRun(_shellPublished, Current)', model)
        self.assertIn('ShellControllable => !_shellBusy && ShellStopAvailable', model)
        self.assertIn('IWindowRunPanel.CanStop => ShellStopAvailable &&', model)
        self.assertEqual(self.shell.count('true, ShellStopAvailable)'), 3)
        ordered(method(self.shell, 'ShellControlAsync'), 'stopping ? ShellStopAvailable : ShellControllable',
                'if (!stopping) _shellBusy = true;', 'RunCommand(run, method, id)', 'EmergencyFor(basis)',
                'method == "stop-script"', 'ContentDialogResult.Primary', '_detached || !SameRun(basis, Current)',
                'RunCommand(current, method, id) != command', 'stopping ? await _session.SendEmergencyAsync(command, target)',
                'await _session.SendForEpochAsync(command, basis.Position.Epoch)', 'if (!stopping) { _shellBusy = false;')

    def test_reduce_only_and_pending_journal_is_untouched(self):
        self.assertEqual(control('SettingsPage', 'McpRevokeWrite').get('Click'), 'OnMcpRevokeWrite')
        self.assertEqual(control('SettingsPage', 'McpEnabledSwitch').get('Toggled'), 'OnMcpEnabledToggled')
        sync = method(self.settings, 'SyncMcpControlsUnsafe')
        ordered(sync, 'McpRevokeWrite.IsEnabled = !snapshot.Locked', 'Policy?.Mcp == "write"',
                'McpEnabledSwitch.IsEnabled = !snapshot.Locked')
        ordered(method(self.access, 'OnMcpRevokeWrite'), 'ConfirmHostSettingsAsync(', 'IsCurrentLoad(load)',
                'interaction != App.Session.InteractionGeneration', 'VM.LimitAccessAsync(true, 0)')
        ordered(self.network, 'ConfirmHostSettingsAsync("关闭本次 MCP', 'interaction != _session.InteractionGeneration',
                'RevokeMcpAsync(now, new("revoke-mcp", Target: "all", Enabled: false)',
                'RevokeMcpAsync(Current, new("revoke-mcp", Target: "write", Enabled: false)',
                'SendSettingsAsync(Current, new("limit-mcp"')
        revoke = method(self.network, 'RevokeMcpAsync')
        self.assertNotIn('HasPending', revoke + sync)
        ordered(revoke, '_detached', 'EmergencyFor(basis)', 'SendEmergencyAsync(command, target)', '!_detached', 'reply.Error == null')
        direct(method(self.urgent, 'SendEmergencyAsync'))
        ordered(method(self.urgent, 'CheckEmergency'), 'command == new Command("revoke-mcp"', 'Enabled: false',
                'original.Operation == live.Operation', 'original.Batch == live.Batch', 'command == new Command("stop", Target: live.Batch)',
                'before.Claim == lane.Claim', 'before.Generation == lane.Generation', 'before.CommandId == lane.CommandId',
                'command == new Command("stop", Target: live.Batch, Channel: id)', 'command == new Command("stop-script"',
                'Name: lane.CommandId, Enabled: true)', 'throw new InvalidOperationException')

    def test_negative_mutations_fail_before_reaching_a_service(self):
        body = method(self.urgent, 'SendEmergencyAsync')
        for remove in ('Validate(command, current)', '_inFlight.Add(key)', '_inFlight.Remove(key)', 'retired?.Cancel()', 'reply.Position.Epoch != epoch',
                       'reply.ObjectId != command.Target', 'LimitAccess(current, reply.ObjectId)'):
            with self.subTest(remove=remove), self.assertRaises(AssertionError):
                direct(body.replace(remove, ''))
        for extra in ('await _gate.WaitAsync(token);', 'ClearPending();', 'await Endpoint.SendAsync(command, epoch, token);'):
            with self.subTest(extra=extra), self.assertRaises(AssertionError):
                direct(extra + body)

    def test_cancel_review_across_dialog_program_consent_and_both_start_paths(self):
        ordered(method(self.access, 'RequestHostPermissionsAsync'), 'App.Session.PermissionReview', 'DialogHelper.ShowAsync(dialog)',
                'consent.IsCancellationRequested', 'page.IsCurrentLoad(load)', 'vm.AuthorizeAsync(', 'null, consent)')
        ordered(self.network, 'ISettingsPage.AuthorizeAsync(', 'consent == _session.PermissionReview', 'if (!CurrentReview()) return false;',
                'Target: "programs", Enabled: true), consent', 'if (!CurrentReview()', 'SelectProgramsAsync(', 'if (!CurrentReview()',
                'Instance: offer.Ticket, Name: value), consent', 'if (!CurrentReview()', 'ShutdownAsync(consent)', 'if (!CurrentReview())',
                'StartWithMcpAsync(grants, port, token!, consent)', 'StartAsync(grants: grants, ct: consent)', 'if (!CurrentReview()')
        ordered(self.session, 'StartWithMcpAsync(', 'StartApprovedMcpAsync(', 'StartCoreAsync(', 'SerializedAsync(', 'endpoint.AttachAsync(')
        ordered(method(self.urgent, 'StartApprovedMcpAsync'), 'CreateLinkedTokenSource(ct, PermissionReview)', 'StartCoreAsync(', 'review.Token')
        ordered(code(VM, 'HostSession.Windows'),
                'var info = LaunchInfo(', 'ct.ThrowIfCancellationRequested();', 'Process.Start(info)')

    def test_page_leave_window_close_and_local_cancel_are_scoped(self):
        editor = code(VIEWS, 'SettingsPage.Skydive')
        ordered(editor, 'OnNavigatedFrom(', 'App.Session.CancelPermissionReview();', 'LeaveSkydive();', 'base.OnNavigatedFrom(e)')
        ordered(self.settings, '_currentSection == "developer") App.Session.CancelPermissionReview()', 'Unloaded +=',
                '_unloaded = true;', 'App.Session.CancelPermissionReview();', 'LeaveSkydive();')
        ordered(method(editor, 'LeaveSkydive'), '_skyActive = false;', 'EndLocalSky();', '++_skyGeneration', '_skyOperation?.Cancel()')
        local = code(VIEWS, 'SettingsPage.SkyLocal')
        ordered(method(local, 'EndLocalSky'), '_skyLocal = null;', 'round.Stop.Cancel();', 'RevokeLocalSkyAsync(round.Basis, list)', 'SkyLocalDisplay.Detach()')
        ordered(method(local, 'ShowLocalFrameAsync'), 'await image.SetSourceAsync', 'token.ThrowIfCancellationRequested()',
                '!LocalSkyCurrent(round)', 'SkyImage.Source = image')
        ordered(method(self.close, 'HandleCloseRequestAsync'), 'CancelPermissionReview()', 'VM.StopSky()', 'ChooseCloseAsync()')
        release = method(self.close, 'ReleaseWindowCoreAsync')
        ordered(release, 'CancelPermissionReview()', 'VM.StopSky', 'ReleaseGraphicsAsync()', 'App.Session.DisposeAsync()')
        for wrong in ('ShutdownAsync(', 'VM.StopAsync(', 'revoke-mcp', 'StartAsync('):
            self.assertNotIn(wrong, release + method(editor, 'LeaveSkydive'))
        sky = code(VM, 'HostPageModels.Sky')
        ordered(sky, 'ISkydivePage.StopSky()', '_skyRun?.Cancel()', 'LocalSkyStopped?.Invoke()', 'ISkydivePage.LocalSkyAsync(',
                'request.Scope != "cancel" && !CurrentViewer()', 'GraphicsClient.SendAsync(request, basis.Epoch, token)',
                'token.ThrowIfCancellationRequested()', 'reply.Position.Epoch != basis.Epoch')
        host = code(HOST, 'HostState.SkyLocal')
        ordered(method(host, 'CloseLocalSky'), '!ReferenceEquals(_localSky, round)', '_localSky = null;', 'round.Active?.Cancel()')
        ordered(method(host, 'LocalSkyAsync'), 'c.Scope == "cancel"', 'round.Peer == peer && SkyLocalRequest.SameViewer(round.List, c)',
                'CloseLocalSky(round)', 'LocalSkyCurrent(round)', 'round.Ticket = Guid.Empty', 'await _gate.WaitAsync(token)',
                '!LocalSkyCurrent(round)', 'delivery = write()', '_gate.Release()', 'await round.Agent.LocalStepAsync(',
                'await _gate.WaitAsync()', 'if (!LocalSkyCurrent(round)) return Denied()', 'if (uncertain) Block()')

    def test_old_snapshots_cannot_regrant_and_external_stop_requires_original_caller(self):
        ordered(method(self.session, 'Publish'), 'PublishConnection(next)', 'Changed?.Invoke()')
        ordered(method(self.urgent, 'PublishConnection'), 'last.View?.Position.Epoch != next.View?.Position.Epoch',
                '++_connection', 'if (!changed', 'LimitAccess(view, prior.Mcp)', '_state = next')
        ordered(method(self.urgent, 'LimitAccess'), 'Access(policy.Mcp) <= Access(mode)', 'Mcp = mode', 'ListeningMcpPort = null')
        ordered(method(code(HOST, 'WorkspaceMcp'), 'RpcAsync'), 'name.ValueEquals("yomori_stop")',
                '!_write || sky == Guid.Empty || args.EnumerateObject().Count() != 1', 'SkyTargetsAsync(sky,', 'writeOnly: route is "yomori_stop"')
        ordered(host_method('HostState.Sky', 'SkyTargetsAsync'), 'await _gate.WaitAsync(ct)', 'McpMode == "off"',
                'writeOnly && (!write || McpMode != "write")', 'active.Caller != caller || active.Code != code', '_navigationStop.Cancel()')
        ordered(host_method('HostState.Navigation', 'NavigateSkyAsync'), '_navigationStop = cancel', '_gate.Release()',
                'await endpoint.NavigateAsync(', 'await _gate.WaitAsync()', '!outcome.Released')
        ordered(host_method('HostState.Mcp', 'McpAsync'), 'await _gate.WaitAsync(ct)', 'McpMode == "off"',
                'write = write && McpMode == "write"', 'tool == "yomori_stop" && write', 'Has("channel") == Has("all_channels")',
                'StopBatch(Id("batch_id")')

    def test_session_projects_include_the_partial_once_without_ui(self):
        self.assertNotIn('Microsoft.UI', self.urgent)
        self.assertNotIn('HostShellProjection', self.urgent)
        for project in ('HostSessionChecks', 'OriginalUiStartupChecks', 'OriginalA18Checks'):
            spec = ET.parse(TESTS / project / (project + '.csproj'))
            paths = [node for node in spec.iter('Compile') if Path(node.get('Include', '')).name.startswith('HostSession')]
            self.assertEqual(len(paths), 1)
            self.assertTrue(paths[0].get('Include').endswith('/HostSession*.cs'))
            self.assertTrue(paths[0].get('Exclude').endswith('/HostSession.Dispatcher.cs'))
            self.assertTrue(any(e.get('Include', '').endswith('/Yomori.Client.csproj') for e in spec.iter('ProjectReference')))
        client = ET.parse(SRC / 'Yomori.Client/Yomori.Client.csproj')
        self.assertTrue(any(e.get('Include', '').endswith('/Yomori.Contracts.csproj') for e in client.iter('ProjectReference')))

    def test_ci_registers_the_executable_once_and_keeps_the_session_scratch_private(self):
        ci = (TESTS.parent / 'tools/ci_checks.ps1').read_text(encoding='utf-8-sig')
        self.assertEqual(ci.count("'OriginalA18Checks'"), 1)
        ordered(ci, 'foreach ($project in @(', "'HostNoticeMatrixChecks',", "'OriginalA18Checks',", ')) {',
                "if ($project -eq 'HostSessionChecks')", '} else {',
                'dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release',
                'if ($LASTEXITCODE -ne 0) { throw')
        program = code(TESTS / 'OriginalA18Checks', 'Program')
        ordered(program, 'var id = Guid.NewGuid();', 'new Fixture(Path.Combine(Path.GetTempPath(), id.ToString("N")), id)',
                'new HostSession(id, notify => notify(), _ => endpoint', 'session.StartAsync(allowLaunch: false)')
        for marker in ('Directory.CreateDirectory', 'Journal.Save', 'Process.Start', 'WindowsEndpoint(', 'HostClient('):
            self.assertNotIn(marker, program)
        main = method(program, 'Main')
        for case in ('BusyAndPending()', 'RejectedShapesAndTargets()', 'ConcurrentRevocation()',
                     'FullStopOvertakesScriptOnly()', 'ConcurrentChannelStops()', 'CancelApprovals(true)', 'CancelApprovals(false)',
                     'FreshApprovalAfterExit(true)', 'FreshApprovalAfterExit(false)', 'ReplacedStopTarget(true)',
                     'ReplacedStopTarget(false)', 'LateReply(cause)'):
            self.assertIn('await ' + case, main)


if __name__ == '__main__':
    unittest.main()
