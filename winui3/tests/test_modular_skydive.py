"""Production wiring shared by Skydive, desktop control and the task host."""
from pathlib import Path
import unittest

WIN = Path(__file__).resolve().parents[1]
APP = WIN / 'src/Yomori.App'


def read(name):
    return (APP / name).read_text(encoding='utf-8-sig')


class SkydiveIntegration(unittest.TestCase):
    def test_headless_sources_are_not_preview_consumers(self):
        selection = read('Application/Skydive/SkyTargetSelection.cs')
        capture = read('Services/WindowGpuCapture.cs')
        origin = read('Services/YomoriMcpServer.FrameOrigin.cs')
        for code in (selection, capture, origin):
            self.assertNotIn('.IsGpuActive', code)
            self.assertIn('WindowSessionActive', code)
        for guard in ('Client.Session == Native', 'Server.CaptureEpoch(Generation) == Epoch',
                      'Server.CurrentWindowsSession(Generation) == Session', 'ReferenceEquals(_desktop.GetSurfaceClient(id), origin.Client)'):
            self.assertIn(guard, origin)
        self.assertLess(capture.index('await target.BindAsync(ct)', capture.index('Task<List<CodexWindow>> ListAsync')),
                        capture.index('Op = "fullscreen_inspect"'))
        self.assertIn('previous != 0 && previous != adapter', capture)
        self.assertIn('FrameReplyValidation.CheckDesktopSnapshotProbe(reply)', capture)
        frames = read('Services/YomoriMcpServer.Frames.cs')
        independent = frames.split('origin = await FrameOriginAsync', 1)[1].split('else\n            {', 1)[0]
        self.assertIn('await ValidateOriginAsync', independent)
        self.assertNotIn('UpdatePreviewConsumer', independent)
        self.assertIn('control ? "control" : "observe"', independent)
        agent = (WIN / 'agent-rs/src/window_gpu.rs').read_text(encoding='utf-8')
        for op in ('gpu_desktop_stream_info_v1', 'gpu_desktop_stream_read_v1', 'gpu_desktop_stream_close_v1'):
            self.assertIn(op, capture + frames)
            self.assertIn(op, agent)
        self.assertIn('self.desktop_readers.clear()', (WIN / 'agent-rs/src/window_gpu_v2.rs').read_text(encoding='utf-8'))

    def test_short_poll_is_not_input_evidence(self):
        live = read('Services/SkydiveLive.cs')
        self.assertIn('drive.Bound == null ? 100 : 125', live)
        self.assertIn('fps = 8', read('Application/Skydive/SkyDelegation.cs'))
        branch = live.split('if (shortPoll && received == -1)', 1)[1].split('if (received == 0)', 1)[0]
        self.assertIn('return;', branch)
        for token in ('Published(', 'Commit(', 'Sent(', 'CancelAfter('):
            self.assertNotIn(token, branch)
        self.assertIn('if (yielded) return -1;', read('Services/WindowGpuCapture.cs'))
        self.assertIn('turn.Dispose();', read('Services/BoundControlExecutor.cs'))

    def test_one_calendar_and_control_gate(self):
        self.assertFalse((APP / 'ViewModels/MainViewModel.CalendarDispatch.cs').exists())
        dispatch = read('Application/Scheduling/CalendarDispatch.cs')
        self.assertLess(dispatch.index('BeforeChannelWork('), dispatch.index('CheckCalendarTargetAsync(target,'))
        self.assertIn('sharing.Allows(target.ChannelId)', dispatch)
        gate = read('Services/CodexObservationGuard.cs')
        for item in ('ChannelControlCoordinator.Gate', 'PendingMatches(t)', 'reader._controlling',
                     'ReferenceEquals(Server, other.Server)', 'LocalSession == other.LocalSession'):
            self.assertIn(item, gate)

    def test_no_ui_backdoors(self):
        for path in (APP / 'Services').glob('YomoriMcpServer*.cs'):
            self.assertNotRegex(path.read_text(encoding='utf-8-sig'), r'\b(?:MainViewModel|_vm)\b|App\.MainWindow', path.name)
        self.assertNotIn('App.ViewModel', read('Views/RdpView.InputProbe.cs'))
        self.assertNotIn('TrySaveToggle(', read('Views/SettingsPage.Skydive.cs'))
        self.assertNotIn('HeaderOwns =', read('Views/MainWindow.SkydiveHeader.cs'))
        self.assertFalse((APP / 'Services/CodexSessionCoordinator.cs').exists())
        coordinator = read('Application/Skydive/CodexSessionCoordinator.cs')
        self.assertNotRegex(coordinator, r'MainViewModel|Microsoft\.UI')
        self.assertIn('grant.TryControl()', coordinator)
        self.assertIn('grant.HoldUnconfirmed()', coordinator)

    def test_distinct_tools_and_default_checks(self):
        server = read('Services/YomoriMcpServer.cs')
        for call in ('DiscoverSkyToolsAsync(http, acceptedBy)', 'InputAsync(a, http, acceptedBy)',
                     'SkyAgentAsync(a, http, acceptedBy)'):
            self.assertIn(call, server)
        self.assertNotIn('InputAsync(ToolArgs', server)
        program = (WIN / 'tests/RunnerMemoryChecks/Program.cs').read_text(encoding='utf-8-sig')
        for check in ('SkydiveConfigChecks.Run', 'CheckSkyAgentAsync', 'RunSessionOwnerChecks.Run'):
            self.assertIn(check, program)

    def test_paired_payloads(self):
        check = (WIN / 'tools/verify_modular_artifacts.ps1').read_text(encoding='utf-8-sig')
        workflow = (WIN.parent / '.github/workflows/build.yml').read_text(encoding='utf-8-sig')
        for name in ('Yomori.Core.dll', 'Yomori.deps.json', 'YomoriSkydive.dll', 'yomori-skydive.exe', 'Skydive-NOTICES.txt'):
            self.assertIn(name, check)
        for gate in ('-VerifyDir', '-VerifyZip', 'sky_probe::', 'skydive_sandbox_smoke.py', 'skydive_encoder_smoke.py'):
            self.assertIn(gate, workflow)
        self.assertIn('YOMORI_SKY_TARGET_SHA256', workflow[workflow.index('python winui3/tools/ci_parallel.py'):])

    def test_revocation_and_transfer_order(self):
        code = read('ViewModels/MainViewModel.cs').split('private async Task RunChannelCoreAsync(', 1)[1]
        code = code.split('var acceptance = await ConfirmCommandAcceptedAsync', 1)[0]
        chain = ('Runs.AuthorizeRemote(batch, session, command.Id)', 'var owner = BeforeChannelWork([channel])',
                 'controlRevoked.IsCancellationRequested || !owner.Allows(channel.Id) || !session.TryAttachInputOwner(owner)',
                 'owner.Dispose();', 'calendar.MayHaveSent = true', 'bool TransportStillOwned()',
                 'Runs.CanWrite(batch, session) && !controlRevoked.IsCancellationRequested',
                 '!owner.Token.IsCancellationRequested && owner.Allows(channel.Id)',
                 'CalendarSessionOwnedBy(session, calendar, batch.Id)', 'calendar.CommandId == command.Id',
                 'WriteRemoteCommand(session, command,', 'calendarGeneration ?? stallGeneration, TransportStillOwned,')
        transport = read('Application/Runs/RemoteDispatch.cs')
        self.assertLess(transport.index('RunHostActions.AttemptCommandWrite('), transport.index('out transportWritten, stillOwned)'))
        def verify(text):
            pos = 0
            for part in chain:
                pos = text.index(part, pos) + len(part)
            self.assertEqual(text.count('session.TryAttachInputOwner('), 1)
            self.assertEqual(text.count('owner.Dispose();'), 1)
        verify(code)
        for part in chain:
            with self.subTest(part=part), self.assertRaises(ValueError):
                verify(code.replace(part, ''))
        session = read('Services/RdpChannelSession.cs')
        self.assertEqual(session.count('_inputOwner = null;'), 1)
        self.assertEqual(session.count('input?.Dispose();'), 1)
        finish = session.split('public void MarkCompletionReported()', 1)[1]
        self.assertLess(finish.index('_inputOwner = null;'), finish.index('input?.Dispose();'))

    def test_listener_bound_ports_and_no_ui_test_double(self):
        server = read('Services/YomoriMcpServer.cs')
        for call in ('WindowToolAsync(hasArgs ? a : EmptyObject, acceptedBy)', 'ScreenshotAsync(args, acceptedBy)',
                     'FramesAsync(a, acceptedBy)', 'FramePipeAsync(a, acceptedBy)', 'StartFrameAsync(acceptedBy,'):
            self.assertIn(call, server)
        for name in ('Input', 'Activation', 'Frames', 'FramePipe', 'DesktopSnapshot'):
            handler = read(f'Services/YomoriMcpServer.{name}.cs')
            self.assertNotIn('_listenerCts?.Token', handler)
            self.assertIn('SkyListenerCurrent(', handler)
        sky = read('Services/YomoriMcpServer.Skydive.cs')
        self.assertEqual(sky.count('SkyListenerCurrent(acceptedBy) && _sky.Enabled()'), 2)
        self.assertIn('_sky.ExecuteAsync(request, acceptedBy)', sky)
        self.assertIn('result == null || !SkyListenerCurrent(acceptedBy)', sky)
        runner = WIN / 'tests/RunnerMemoryChecks'
        project = (runner / 'RunnerMemoryChecks.csproj').read_text(encoding='utf-8-sig')
        self.assertEqual(project.count('Application/Skydive/SkyDelegation.cs'), 1)
        self.assertNotIn('MainWindow.SkyAgent.cs', project)
        self.assertNotIn('class MainWindow', (runner / 'SkyAgentLoopbackChecks.cs').read_text(encoding='utf-8-sig'))

    def test_owner_generation_and_target_identity(self):
        session = read('Application/Skydive/HeaderSession.cs')
        self.assertLess(session.index('if (generation != HeaderGeneration) return false;'), session.index('HeaderTarget = null;'))
        self.assertIn('ReferenceEquals(window, HeaderTarget) && ReferenceEquals(config, HeaderConfig)', session)
        self.assertIn('!SkyWindowChoices.MayStart(window, config, external, otherWork)', session)
        choices = read('Application/Skydive/SkyWindowChoices.cs')
        self.assertIn('!external || config.ExternalEnabled && window.Controlled && !window.Monitor', choices)
        self.assertIn('!external && window.Controlled || !otherWork && !window.ReferenceExpired', choices)
        self.assertIn('config.Enabled && (!window.Controlled || config.ControlEnabled) && window.Target.Current', choices)
        header = read('Views/MainWindow.SkydiveHeader.cs')
        for token in ('VM.SkyBasis != basis', '_driveEpoch != VM.SkyBasis?.Epoch', 'VM.AllInputLocked(id)',
                      'GraphicsControl(id)', 'await VM.InspectSkyAsync(id)', 'await VM.StartSkyAsync(id)'):
            self.assertIn(token, header)
        self.assertFalse((APP / 'Views/MainWindow.SkyAgent.cs').exists())
        self.assertNotIn('CodexSessionCoordinator(', read('App.xaml.cs'))
        viewer = read('ViewModels/HostPageModels.SkyViewer.cs')
        for token in ('tile.Epoch == basis.Epoch', 'tile.LiveBinding == binding', 'Current?.Active == null',
                      'WindowActivationState.Deactivated) stop.Cancel()', 'overlay.Unloaded += Detached',
                      '!basis.Settings.Control || !basis.Settings.External', 'Policy?.Mcp != "write"'):
            self.assertIn(token, viewer)
        live = read('ViewModels/HostPageModels.SkyLive.cs')
        for token in ('WorkspaceLiveApproval.MatchesScope(desktop, view)', 'external ? null : device?.Id',
                      'next != original', 'next.Operation != original.Operation', 'tile.RevokeLiveAsync(window, ticket, binding)'):
            self.assertIn(token, live)
        self.assertLess(live.index('tile.PrepareLiveAsync'), live.index('var choice = await ConfirmAsync'))
        self.assertLess(live.index('await ApproveLiveControlAsync'), live.index('tile.OpenLiveAsync'))
        self.assertLess(live.index('tile.OpenLiveAsync'), live.index('tile.BindLiveControl'))
        target = read('Application/Skydive/SkyTargetSelection.cs')
        for token in ('matches.Length != 1', 'session == facts.ControllerSession', 'facts.RunningAlias(key)',
                      'server.CaptureEpoch(generation)', 'target.Current ? target : null'):
            self.assertIn(token, target)
        self.assertNotIn('MainViewModel.SharingTarget', read('Services/RelativeMouseController.cs'))
        activated = read('Views/MainWindow.xaml.cs').split('private void OnWindowActivated(', 1)[1].split('private void ReleaseWindowedKeysInCurrentPage', 1)[0]
        self.assertIn('if (_windowDeactivated)', activated)
        self.assertLess(activated.index('VM.StopSky();'), activated.index('SetGraphicsSuspended(true);'))
        self.assertNotIn('if (LocalSharing) return;', activated)

    def test_stop_bound_to_listener_and_agent(self):
        server = read('Services/YomoriMcpServer.cs')
        self.assertIn('StopAsync(args, acceptedBy)', server)
        self.assertIn('TasksAsync(args, acceptedBy)', server)
        stop = server.split('private async Task<object> StopAsync(', 1)[1].split('ResolveChannelAsync(', 1)[0]
        self.assertNotIn('CancellationToken.None', stop)
        for part in ('SkyListenerCurrent(acceptedBy)', 'TryRevokeCaptures(generation, epoch)',
                     'CodexObservationGuard.BeginStop(', 'CallMcpAsync(generation,',
                     'server.CaptureEpoch(generation) == releaseEpoch', 'finally', 'hold.Dispose()'):
            self.assertIn(part, stop)
        agent = read('Services/AgentSessionServer.cs').split('internal bool TryRevokeCaptures(', 1)[1].split('internal ValueTask CommitObservation', 1)[0]
        self.assertLess(agent.index('lock (_gate)'), agent.index('CaptureEpoch(generation) != epoch'))
        self.assertLess(agent.index('CaptureEpoch(generation) != epoch'), agent.index('RevokeCaptures();'))

    def test_idle_proof_is_single_quarantine_only(self):
        guard = read('Services/CodexObservationGuard.cs')
        self.assertIn('Quarantined[target] = new object()', guard)
        self.assertIn('ReferenceEquals(current, proof)', guard)
        handler = read('Services/YomoriMcpServer.Input.cs')
        sequence = ('IdleProofFor(target)', 'VerifyIdleAsync(server, generation, epoch)',
                    'server.CaptureEpoch(generation) != epoch', '!CodexObservationGuard.VerifiedIdle(target, proof)',
                    'BeginMcp(target)', 'Quarantine(target)', 'grant.Dispose();')
        pos = 0
        for token in sequence:
            pos = handler.index(token, pos) + len(token)

    def test_open_failure_closes_only_original_binding(self):
        code = read('Services/WindowGpuCapture.cs')
        opening = code.split('internal static async Task<WindowGpuCapture> OpenAsync', 1)[1].split('internal bool IsTestWindow', 1)[0]
        self.assertIn('validateReply:', opening)
        self.assertLess(opening.index('pending = reply.WindowBinding'), opening.index('new WindowGpuCapture('))
        self.assertLess(opening.index('new WindowGpuCapture('), opening.index('pending = null;', opening.index('new WindowGpuCapture(')))
        self.assertIn('await CloseSourceAsync(window, pending)', opening)
        self.assertEqual(opening.count('Limit.Release();'), 1)
        self.assertIn('CallMcpAsync(t.Generation, new McpCallFrame { Op = "sky_close_v1", Key = binding }', code)
        drain = read('Services/AgentSessionServer.cs').split('if (reply.DeliveryUncertain) throw new CaptureUnconfirmedException();', 1)[1].split('cancellation.ThrowIfCancellationRequested();', 1)[0]
        self.assertIn('"gpu_v2_info"', drain)
        self.assertIn('validateReply', drain)

    def test_scoped_stop_before_registration(self):
        owner = read('Application/Runs/RunSessionOwner.cs')
        self.assertIn('internal bool Stop(string? id, bool scriptOnly)', owner)
        self.assertIn('_preflight?.Remove(id) == true', owner)
        start = owner.split('internal async Task StartCheckedAsync(', 1)[1].split('private void BeginBatch()', 1)[0]
        self.assertLess(start.index('_preflight ='), start.index('await effects.CheckAgents('))
        self.assertLess(start.index('await effects.CheckAgents('), start.index('pending.Contains('))
        self.assertIn('_preflight = null;', start)
        self.assertIn('(running() || pending()) && stop(channel, scriptOnly)', read('Application/Runs/McpLiveRuns.cs'))
