"""C02 guards. Read source and project links only, including rejection paths."""
from pathlib import Path
import sys
import unittest
from xml.etree import ElementTree as ET

HERE = Path(__file__).resolve().parent
TESTS = HERE.parent
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'
ROUTE = read_csharp(APP / 'StartupRouting.cs')
STATE = read_csharp(HOST / 'HostState.TrayStart.cs')
WINDOW = read_csharp(APP / 'Views/MainWindow.TrayStart.cs')
LAUNCH = read_csharp(APP / 'App.xaml.cs')
WORKSPACE = read_csharp(SRC / 'Yomori.Infrastructure.Windows/WorkspaceTray.cs')


def linked(project):
    return {(project.parent / n.attrib['Include']).resolve() for n in ET.parse(project).iter('Compile')
            if 'Include' in n.attrib}


class ReviewChecks(unittest.TestCase):
    def ordered(self, body, *terms):
        offset = 0
        for term in terms:
            pos = body.find(term, offset)
            self.assertGreaterEqual(pos, 0, term)
            offset = pos + len(term)

    def test_no_execution_authority_or_io_in_menu(self):
        for forbidden in ('_calendar.', 'HasActivePlanApproval', 'AllowsScheduledStart', '_owner.Start(',
                          'DispatchAsync(', 'Task.Run(', 'Changed(', 'Save(', 'Process.', 'await '):
            self.assertNotIn(forbidden, STATE)
        for guard in ('!ExitBusy', '!_maintenance', '!ShutdownPending', '!_autoExit.HasValue',
                      '!_autoClosing.HasValue', '!_config.WizardPending', '(_allowLocal || _agent != null)'):
            self.assertIn(guard, STATE)
        shutdown = ' '.join(read_csharp(HOST / 'HostState.Shutdown.cs').split())
        self.assertIn('ExitProtectionActive => ExitWorkInProgress || FirstUnresolved.HasValue', shutdown)
        self.assertIn('ExitBusy => _blocked || ShuttingDown || _active.HasValue || _owner.ActiveBatch != null || '
                      '_inputOperation.HasValue || _packages.Busy || ExitProtectionActive', shutdown)
        body = method(STATE, 'ReadTrayStartReview')
        self.ordered(body, '_gate.Wait(0)', 'if (!CanReviewTodayLocked()) return null;', 'var position = Position;',
                     'var version = _config.Version;', 'var day = Today;', 'Interlocked.Exchange(ref used, 1)',
                     '_gate.Wait(0)', '!CanReviewTodayLocked()', 'Position != position', '_config.Version != version',
                     'Today != day', 'return null;', 'return position.Epoch;', '_gate.Release()', '_gate.Release()')

    def test_menu_cannot_become_stop_or_retained_icon_click(self):
        menu = method(read_csharp(APP / 'Services/TrayIcon.cs'), 'ShowMenu')
        self.ordered(menu, 'var iconId = _trayIconId;', 'if (WorkspaceMenu)', 'if (stopBatch == null)',
                     'WorkspaceStartReview?.Invoke()', 'CommandReviewToday, "开始执行…（在主窗口确认）"',
                     'enabled: reviewToday != null', 'TrayNative.TrackPopupMenu(',
                     'case CommandReviewToday when WorkspaceMenu && _installed && !_disposed && _trayIconId == iconId:',
                     'reviewToday?.Invoke(); break;', 'case CommandStopBatch')
        self.assertEqual(menu.count('WorkspaceStartReview?.Invoke()'), 1)
        run = method(WORKSPACE, 'Run')
        self.ordered(run, 'readStartReview?.Invoke()', 'if (review == null) return null;', '_stop.WaitOne(0)',
                     'review() is Guid epoch && epoch != Guid.Empty', 'Open(null, epoch);', 'UseShellExecute = false',
                     '"--host-workspace"', '"--show-run"', 'else if (reviewEpoch is Guid epoch)',
                     '"--review-today"', 'epoch.ToString("N")', 'Process.Start(info)')
        self.assertEqual(run.count('Process.Start('), 1)
        self.assertIn('state.ReadTrayStartReview) : null;', read_csharp(HOST / 'Program.cs'))

    def test_decode_rejects_mixed_targets_and_wrong_shape(self):
        self.assertIn('const int Size = 34;', ROUTE)
        self.assertIn('(!ReviewEpoch.HasValue || Workspace.HasValue && !Batch.HasValue)', ROUTE)
        self.assertIn('ReviewEpoch != Guid.Empty', ROUTE)
        self.assertIn('(!Legacy || !Workspace.HasValue)', ROUTE)
        encode = method(ROUTE, 'Encode')
        self.ordered(encode, 'if (!IsValid)', 'ReviewEpoch.HasValue ? 4', '(ReviewEpoch ?? Batch)?.TryWriteBytes')
        decode = method(ROUTE, 'TryDecode')
        self.ordered(decode, 'bytes.Length != Size || bytes[0] != 1 || bytes[1] > 4',
                     '(bytes[1] >= 2) != (workspace != Guid.Empty)', '(bytes[1] >= 3) != (target != Guid.Empty)',
                     'bytes[1] == 3 ? target : null', 'bytes[1] == 4 ? target : null')
        parser = method(ROUTE, 'TryParseDesktop')
        self.ordered(parser, 'args.Length is not (2 or 4)', 'workspace == Guid.Empty', 'args[2] == "--review-today"',
                     'args[3].Length != 32', 'Guid.TryParseExact(args[3], "N", out var epoch)', 'epoch == Guid.Empty',
                     'new(workspace, ReviewEpoch: epoch)', 'args[2] != "--show-run"')

    def test_review_not_queued_or_retried_in_other_session(self):
        wake = method(LAUNCH, 'WakeWindow')
        self.assertIn('if (intent != default && !intent.ReviewEpoch.HasValue) _pendingLink = intent;', wake)
        self.assertIn('if (!intent.ReviewEpoch.HasValue) MainWindow?.ActivateRun(null);', wake)
        activate = method(LAUNCH, 'ActivateAsync')
        self.ordered(activate, 'if (retry || intent.ReviewEpoch.HasValue)', 'if (!_activationGate.Wait(0)) return;',
                     'else await _activationGate.WaitAsync(ct)', '!intent.IsValid', 'PrepareTrayStartReview()',
                     'HostMigration.ResolveAsync', 'HostMigration.MatchesAsync', 'allowLaunch: intent.Workspace == null',
                     'if (intent.ReviewEpoch is Guid reviewEpoch)', 'Session.WorkspaceId != intent.Workspace',
                     'Session.Current?.Position.Epoch != reviewEpoch', 'return;',
                     'await window.ReviewTodayFromTrayAsync(reviewEpoch, ct); return;', '_activationGate.Release();')
        for bypass in ('VM.Start(', 'StartCalendarSlotAsync(', 'SendForEpochAsync(', 'SendAsync(', '"start"',
                       'SaveScriptSettingsDraftAsync(', 'Grant('):
            self.assertNotIn(bypass, STATE + WORKSPACE + activate + WINDOW)

    def test_accepting_review_not_blocked_by_its_own_preflight(self):
        current = method(WINDOW, 'TrayReviewCurrent')
        for guard in ('_windowQueue.HasThreadAccess', 'ReferenceEquals(this, App.MainWindow)', '!TrayReviewClosing',
                      '!_retryingHost', '!_checkingPending',
                      '!GraphicsHardPaused', 'MstscaxCaptureView.IsForeground(this)', '!TryGetTaskSettingsDraftPage',
                      'planner.ExternalExecutionClean', '!session.HasPending', '!session.HasDrafts',
                      'WizardPending: false, Pending: 0', 'AutoExitBatch: null, ShutdownBatch: null',
                      'current.CanRunLocal || policy.AgentEnabled', 'HostShellProjection.StillCurrent(basis, current)'):
            self.assertIn(guard, current)
        for busy in ('CalendarRequestClean', 'StartBlocked', 'VM.CanStart', '_headerStarting', '_shellBusy'):
            self.assertNotIn(busy, current)
        entry = method(WINDOW, 'ReviewTodayFromTrayAsync')
        self.ordered(entry, 'basis.Position.Epoch != epoch', '!TrayReviewCurrent(basis)', 'return;',
                     'await App.Session.RefreshAsync(ct);', 'ct.ThrowIfCancellationRequested()',
                     '!TrayReviewCurrent(basis) || !CalendarRequestClean || !VM.CanStart', 'return;',
                     'await StartTodayFromHeaderAsync(reviewCurrent: () => TrayReviewCurrent(basis))')
        header = method(read_csharp(APP / 'Views/MainWindow.CalendarHeader.cs'), 'StartTodayFromHeaderAsync')
        self.ordered(header, '_headerStarting = true;', 'bool SameContext()', 'reviewCurrent == null || reviewCurrent()',
                     'if (!SameContext())', 'reviewCurrent != null || !await GuardScriptSettingsSaveAsync(draft)',
                     'await App.Calendar.ReloadCalendarAsync()', '!SameContext()', 'bool StillCurrent() => SameContext()',
                     'automatic: false, stillCurrent: StillCurrent', '_headerStarting = false;')

    def test_same_confirmation_and_final_epoch_admission(self):
        # Explicit interface implementations have no accessibility modifier.
        commands = read_csharp(APP / 'ViewModels/HostPageModels.ShellCommands.cs')
        start = commands.index('async Task<string> IWindowRunPanel.StartCalendarSlotAsync(')
        shell = ' '.join(commands[start:commands.index('\n    }', start)].split())
        self.ordered(shell, 'bool Valid()', 'stillCurrent()', 'StillCurrent(basis, Current)', '_shellBusy = true;',
                     'new Command("preflight"', 'await _session.QueryAsync(check)', '!Valid()', 'reply.Position.Epoch',
                     'bool ready = rows.All', 'DefaultButton = ContentDialogButton.Close',
                     'await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !ready',
                     'if (!Valid()) return stale;', 'SendForEpochAsync(check with { Method = "start", Operation = Guid.NewGuid()',
                     'basis.Position.Epoch', '_shellBusy = false;')
        send = method(read_csharp(APP / 'ViewModels/HostSession.Commands.cs'), 'SendForEpochAsync')
        self.ordered(send, 'RequireOnline().Position.Epoch != epoch', 'SerializedAsync', 'view.Position.Epoch != epoch',
                     'Validate(command, view)', 'Endpoint.Journal.Save(pending)', 'var reply = await ExchangeAsync')
        self.assertIn('!_allowLocal && _agent == null && !AllowsScheduledStart(c, automatic)', read_csharp(HOST / 'HostState.cs'))

    def test_production_links_remain_available_in_all_projects(self):
        icon = APP / 'Services/TrayIcon.cs'
        for name in ('StartupRoutingChecks', 'OriginalUiStartupChecks'):
            self.assertIn(APP / 'StartupRouting.cs', linked(TESTS / name / (name + '.csproj')))
        shared = SRC / 'Yomori.Shared.Windows/Yomori.Shared.Windows.csproj'
        self.assertIn(icon, linked(shared))
        self.assertIn(icon, linked(TESTS / 'HostSplitChecks/HostSplitChecks.csproj'))
        self.assertIn('Yomori.Infrastructure.Windows', [n.get('Include') for n in ET.parse(shared).iter('InternalsVisibleTo')])
        self.assertEqual(linked(HERE / 'OriginalTrayStartChecks.csproj'),
                         {APP / 'StartupRouting.cs', HOST / 'HostState.TrayStart.cs', APP / 'Views/MainWindow.TrayStart.cs',
                          APP / 'ViewModels/HostPageModels.ShellProjection.cs'})
        for name in ('Program.cs', 'WindowFixture.cs'):
            self.assertNotRegex(read_csharp(HERE / name), r'Process\.Start|DllImport|new WorkspaceTray|LocalPipe\.|new TrayIcon')


if __name__ == '__main__':
    unittest.main()
