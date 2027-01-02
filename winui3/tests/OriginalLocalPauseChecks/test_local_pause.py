"""Check the WinUI/Host seam without launching a viewer, peer or input endpoint."""
from pathlib import Path
import sys
import unittest

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp
from OriginalA18Checks.test_a18 import ordered

APP = TESTS.parent / 'src/Yomori.App'
HOST = APP.parent / 'Yomori.Host'
VIEWS = APP / 'Views'
VM = APP / 'ViewModels'
SERVICES = APP / 'Services'


def member(folder, file, name):
    return method(read_csharp(folder / (file + '.cs')), name)


def continuation(body):
    ordered(body, 'CancellationTokenSource.CreateLinkedTokenSource(stop.Token)',
            'var ct = segment.Token;', 'bool Current() => !ct.IsCancellationRequested && Valid();',
            'revocation ??= tile.RevokeLiveAsync(window, ticket, binding)', 'ct.Register(',
            'if (ui.HasThreadAccess) _ = RevokeAsync();', 'finally { if (!ct.IsCancellationRequested) stop.Cancel(); }',
            'control.Attach(segment);', 'console.Bind(control, Current, () => stop.Cancel(), external: external);',
            'SkydiveLive.RunAsync(', 'if (Current()) Status(text);',
            'paused = control?.Paused == true && ct.IsCancellationRequested && Valid();',
            'finally { segment.Cancel();', 'var revoke = RevokeAsync();', 'console.Unbind();',
            'control?.Disconnect();', 'if (ack != null) await ack;', 'await revoke; revoked = true;',
            'if (heartbeat != null) await heartbeat;',
            'if (!paused || !revoked || !Valid() || control == null || executor?.Unconfirmed == true || executor?.AwaitingReleasedFrame == true) return;',
            'sequence.ResumeRequested = await console.WaitForResumeAsync(control, Valid, () => tile.Frames, stop.Token) && Valid();')
    if body.count('sequence.ResumeRequested =') != 1 or 'control.Attach(stop)' in body:
        raise AssertionError('Unexpected continuation or shared cancellation source')


def no_replay(body):
    ordered(body, 'bool continuing = sequence.Account != null;', 'mode = WorkspaceLiveMode.Observe;',
            'profiles = external || continuing ? null : await SkyProfilesAsync(',
            'if (continuing) { scope.SelectedIndex = sequence.Desktop ? 1 : 0; scope.IsEnabled = false;',
            'var local = !desktop && !external && !continuing && choose.SelectedIndex > 0',
            'account != sequence.Account || desktop != sequence.Desktop', 'tile.PrepareLiveAsync(',
            '!sequence.Reviews.Add(review.Value)', '!string.Equals(sequence.Program, view.Program',
            'sequence.Account = account;', 'sequence.Desktop = desktop;', 'sequence.Program = view.Program;',
            'original = await tile.InstructionAsync(window, review.Value, null, ct)',
            '!sequence.Operations.Add(original.Operation) || !sequence.Requests.Add(original.Request)',
            'var choice = await ConfirmAsync(', 'await ApproveLiveControlAsync(',
            'await client.RequireAccountAsync(account, ct); Check();', 'tile.OpenLiveAsync(',
            'WorkspaceLiveSource.ConnectAsync(', 'tile.BindLiveControl(', 'if (next != original) throw',
            'control = new(external ? null : device?.Id)', 'if (control?.Paused == true || !Current()) return;',
            'new SkydiveLive.Drive(source, null, original?.Text ?? local?.InstructionTemplate ?? "", control,')
    if 'Voice.Enable(' in body or 'ToggleMic(' in body:
        raise AssertionError('Opening a peer must never turn on a microphone')


class LocalPauseChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.viewer = member(VM, 'HostPageModels.SkyViewer', 'SkyViewAsync')
        cls.live = member(VM, 'HostPageModels.SkyLive', 'SkyLiveAsync')
        cls.session = read_csharp(VIEWS / 'WorkspaceSkyConsole.Session.cs')
        cls.voice = read_csharp(SERVICES / 'SkydiveVoice.cs')

    def test_button_rechecks_the_original_binding(self):
        body = member(VIEWS, 'WorkspaceSkyConsole', 'Bind')
        ordered(body, 'var pause = Add("暂停",', 'pause.IsEnabled = session.CanPause;',
                'void Click(', 'if (_session != session) return;',
                'if (ReferenceEquals(sender, pause)) session.Pause();',
                'pause, end];', 'button.Click += Click;', 'button.Click -= Click;')
        ordered(method(self.session, 'Pause'), 'if (!Check() || !CanPause) return false;',
                '_control.Pause();', 'Dispose();')
        ordered(method(self.session, 'Check'), '!_isCurrent() || _control.Paused || _connected && !_control.Connected',
                'Dispose();', 'return false;')
        self.assertIn('(_local || _external) && !_closed && _isCurrent()', self.session)

    def test_single_owner_deadline_and_f8(self):
        self.assertEqual(self.viewer.count('new CancellationTokenSource('), 1)
        ordered(self.viewer, 'TimeSpan.FromMinutes(external ? 2 : 5)',
                'void StopIfCurrent() { if (ReferenceEquals(_skyRun, stop)) stop.Cancel(); }',
                'end.Click += (_, _) => StopIfCurrent();', 'ReferenceEquals(_skyRun, stop)',
                'tile.Epoch == basis.Epoch', 'tile.LiveBinding == binding', 'SkyCurrent(basis)',
                'owner.Tile == tile && owner.Window == window && owner.Overlay == overlay',
                'if (!ReferenceEquals(_skyRun, stop)) return;', 'WindowActivationState.Deactivated) stop.Cancel();',
                'void Detached(object sender, RoutedEventArgs args) => StopIfCurrent();', 'if (!Valid()) throw',
                'await dialog.ShowAsync();', 'if (!Valid()) throw', '_skyRun = stop;',
                'overlay.Unloaded += Detached;', 'var sequence = new SkyLiveSequence();',
                'while (Valid())', 'sequence.ResumeRequested = false;', 'await SkyLiveAsync(',
                'if (!sequence.ResumeRequested) break;', 'finally { stop.Cancel(); _skyRun = null;')
        ordered(member(VIEWS, 'MainWindow.xaml', 'OnRootKeyDown'), 'VirtualKey.F8', 'VM.SkyBusy', 'VM.StopSky();')
        ordered(read_csharp(VIEWS / 'RdpChannelWindow.cs'), 'VirtualKey.F8 && App.Shell.SkyBusy', 'App.Shell.StopSky();')

    def test_revoke_and_release_evidence_precede_the_local_wait(self):
        continuation(self.live)
        ordered(method(self.voice, 'Pause'), '_resume = new(', 'Disconnect();', '_connection?.Cancel();')
        ordered(method(self.voice, 'Disconnect'), 'Connected = false;', 'PreparingMic =', 'DiscardQueued();',
                'InstructionStatus?.Invoke(id, "unknown")', '_sending = null;', 'Voice.Disconnect();')
        ordered(member(HOST, 'HostState.LiveControl', 'EndLiveReview'), '_skyReview = null;',
                '_liveStop?.Cancel();', 'StopVideoPipe();', '_delegation.Finish(')

    def test_continue_is_local_and_fresh(self):
        ui = member(VIEWS, 'WorkspaceSkyConsole.Pause', 'WaitForResumeAsync')
        ordered(ui, '_root.Child == resume && !wait.IsCancellationRequested && current()',
                'resume.IsEnabled = gate.CanResume(', 'void Continue(', 'if (_root.Child != resume) return;',
                'if (!Bound()) { wait.Cancel(); return; }', 'if (!gate.Resume(', 'requested = true;',
                'resume.Click += Continue;', 'resume.Click -= Continue;', 'control.WaitForResumeAsync(wait.Token)',
                'await pending;', 'return requested && Bound();', 'if (_root.Child == resume) Unbind();')
        ordered(method(self.session, 'CanResume'), '!control.CanResume || !current()', 'next < _frames',
                'next > _frames', 'now - fresh is >= 0 and < 1500')
        ordered(method(self.session, 'Resume'), 'if (!CanResume(now)) return false;', 'control.Resume();')
        self.assertIn('TimeSpan.FromSeconds(15)', method(self.voice, 'WaitForResumeAsync'))
        self.assertNotIn('ApplyMic(', ui)
        self.assertNotIn('Submit(', ui)

    def test_fresh_authorization_without_template_replay(self):
        no_replay(self.live)
        ordered(self.live, 'await tile.InstructionAsync(window, ticket, original.Operation, ct); Check();',
                '!sequence.Requests.Add(next.Request)', 'control.Enqueue(')
        ordered(member(SERVICES, 'SkydiveLive', 'RunAsync'), 'await Commit(\'V\'', 'drive.Bound?.Sent(',
                'drive.Control.PublishedVideo(', 'drive.Control.Ready();')

    def test_retired_operation_cannot_resume(self):
        ordered(member(HOST, 'WorkspaceDelegation', 'Execute'), 'r.Caller == caller && r.Operation == request.Operation',
                'if (run.Terminal) return request.Action is "progress" or "result" or "stop" or "handoff" ? run.Snapshot() : null;',
                'case "resume" when run.Resume(local: false)')
        ordered(read_csharp(HOST / 'WorkspaceDelegation.Run.cs'), 'internal bool Resume(bool local)',
                'if (Phase != "paused" || _localPause && !local) return false;', 'internal void Finish(', 'Terminal = true;')

    def test_guard_removals_are_detected(self):
        for guard in ('!revoked || ', 'executor?.Unconfirmed == true || ', ' || executor?.AwaitingReleasedFrame == true',
                      '&& ct.IsCancellationRequested && Valid()', 'segment.Cancel();'):
            with self.subTest(guard=guard), self.assertRaises(AssertionError):
                continuation(self.live.replace(guard, ''))
        for guard in ('!continuing && ', '!sequence.Operations.Add(original.Operation) || ',
                      ' || !sequence.Requests.Add(original.Request)', 'account != sequence.Account || '):
            with self.subTest(guard=guard), self.assertRaises(AssertionError):
                no_replay(self.live.replace(guard, ''))


if __name__ == '__main__':
    unittest.main()
