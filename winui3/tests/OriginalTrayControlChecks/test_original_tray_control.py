"""C02 source contracts and menu interleavings. No Host, shell icon or device."""
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

SRC = TESTS.parent / 'src'
HOST = SRC / 'Yomori.Host'
PROGRAM = read_csharp(HOST / 'Program.cs')
STATE = read_csharp(HOST / 'HostState.cs')
TRAY = read_csharp(HOST / 'HostState.Tray.cs')
WORKSPACE = read_csharp(SRC / 'Yomori.Infrastructure.Windows/WorkspaceTray.cs')
ICON = read_csharp(SRC / 'Yomori.App/Services/TrayIcon.cs')
OWNER = read_csharp(SRC / 'Yomori.Application/RunOwner.cs')
MENU = method(ICON, 'ShowMenu')
STOP = method(TRAY, 'TryStopFromTray')


def block(text, first, last):
    begin = text.index(first)
    return ' '.join(text[begin:text.index(last, begin + len(first))].split())


READ = block(TRAY, 'ReadTrayMenu()', 'private (string Status, TrayTarget?')
CHECK = block(TRAY, 'private (string Status, TrayTarget?', 'private bool TryStopFromTray(')


class TrayControlTests(unittest.TestCase):
    def test_single_workspace_menu_and_idle_exit(self):
        self.assertEqual(PROGRAM.count('new WorkspaceTray('), 1)
        self.assertIn('args.Contains("--tray") ? new WorkspaceTray(workspaceId, state.ReadTrayMenu, () =>', PROGRAM)
        self.assertIn('if (!state.TryExitWhenIdle()) return false;', PROGRAM)
        self.assertIn('state.AttachNotifications(tray)', PROGRAM)
        self.assertEqual(WORKSPACE.count('new TrayIcon('), 1)
        self.assertIn('WorkspaceMenu = true, WorkspaceControls = ReadControls', WORKSPACE)
        self.assertIn('if (!exitWhenIdle())', WORKSPACE)
        self.assertIn('if (!CanRequestExit()', method(STATE, 'TryExitWhenIdle'))

    def test_popup_captures_once_before_modal_loop(self):
        self.assertEqual(MENU.count('WorkspaceControls?.Invoke()'), 1)
        branch = block(MENU, 'if (WorkspaceMenu)', '} else {')
        self.assertIn('stopBatch = controls?.Stop;', branch)
        self.assertRegex(branch, r'CommandWorkspaceStatus, controls\?\.Status .*enabled: false\)')
        self.assertIn('CommandStopBatch, "紧急停止当前批次（全部通道）", enabled: stopBatch != null', branch)
        self.assertNotIn('CommandStartStop', branch)
        self.assertLess(MENU.index('WorkspaceControls?.Invoke()'), MENU.index('TrayNative.TrackPopupMenu('))
        self.assertIn('var iconId = _trayIconId;', MENU)
        self.assertIn('case CommandStopBatch when WorkspaceMenu && _installed && !_disposed && '
                      '_trayIconId == iconId: stopBatch?.Invoke(); break;', MENU)
        self.assertIn('case CommandStartStop when !WorkspaceMenu:', MENU)
        self.assertIn('case CommandCloseBehavior when !WorkspaceMenu:', MENU)

    def test_callback_is_bound_and_never_retargets(self):
        self.assertIn('record struct TrayTarget(Guid Operation, string Batch)', TRAY)
        self.assertIn('if (target is not { } expected) return (status, null);', READ)
        self.assertIn('return (status, () => TryStopFromTray(expected));', READ)
        for action in (READ, STOP):
            self.assertRegex(action, r'if \(!_gate\.Wait\(0\)\) return .*?; try \{ .*?TrayStateLocked\(\)')
            self.assertTrue(action.endswith('finally { _gate.Release(); } }') or
                            action.endswith('finally { _gate.Release(); }'))
        self.assertIn('if (TrayStateLocked().Target != expected || !_owner.Stop(expected.Batch, null)) '
                      'return false; Changed("stop-requested", expected.Batch); return true;', STOP)
        self.assertEqual(TRAY.count('_owner.Stop('), 1)
        self.assertNotIn('await ', TRAY)
        self.assertNotIn('Task.Run', TRAY)

    def test_matching_active_run_is_not_an_unresolved_or_exit_check(self):
        unresolved = block(STATE, 'private bool Unresolved(', 'private Guid? FirstUnresolved')
        self.assertIn('entry.State == "running" && _active != entry.Intent.Operation', unresolved)
        self.assertIn('_blocked || _entries.Values.Any(Unresolved)', CHECK)
        self.assertIn('if (!_active.HasValue && _owner.ActiveBatch == null)', CHECK)
        for guard in ('_active is not Guid op', 'op == Guid.Empty', '!_entries.TryGetValue(op, out var entry)',
                      'entry.Intent.Operation != op', 'entry.State != "running"',
                      'State: "running", Finished: null', 'Channels: { Length: > 0 } lanes',
                      'run.Operation != op', 'run.Batch != _owner.ActiveBatch', 'string.IsNullOrWhiteSpace(run.Batch)'):
            self.assertIn(guard, CHECK)
        for invalid in ('ExitBusy', 'CanRequestExit', 'ExitWorkInProgress', 'ProjectActiveRun(',
                        'if (_active.HasValue', 'if (_owner.ActiveBatch != null', 'PauseState.Unavailable'):
            self.assertNotIn(invalid, CHECK)
        self.assertIn('new TrayTarget(op, run.Batch)', CHECK)

    def test_unsettled_or_busy_disables_action(self):
        for guard in ('ShuttingDown', 'ShutdownPending', '_autoExit.HasValue', '_maintenance', '_blocked',
                      '_repairOperation.HasValue', '_inputOperation.HasValue', '_modelImport.HasValue',
                      '_packages.Busy', '_readingReplay', 'lane.State == "uncertain"', 'lane.State != "running"',
                      'case PauseState.Unconfirmed:', 'pending == 0 || stopping == pending'):
            self.assertRegex(CHECK, re.escape(guard) + r'[^;]*return \("[^"]+", null\);')
        self.assertIn('switch (ControlState(run.Batch, lane))', CHECK)
        self.assertIn('case PauseState.Stopping: stopping++;', CHECK)
        self.assertIn('case PauseState.Paused: paused++;', CHECK)
        self.assertIn('paused == pending ? "当前批次已暂停" : "当前批次运行中"', CHECK)
        self.assertIn('if (stop.IsCancellationRequested) return PauseState.Stopping;', OWNER)

    def test_acceptance_is_not_settlement(self):
        stop = method(OWNER, 'Stop')
        self.assertIn('active.Id != batch) return false;', stop)
        self.assertIn('if (channel == null) { foreach (var session in active.Pending.Values)', stop)
        self.assertIn('session.ScriptOnly = false; session.Stop.Cancel();', stop)
        self.assertIn('_owner.Settle(work, result, out var final)', method(STATE, 'FinishAsync'))
        for forbidden in ('_owner.Start(', 'StartStopRequested', 'StopScript(', 'Grant', 'Save(',
                          'Settle(', 'DispatchAsync(', 'CancelAutoExit(', 'ShuttingDown =', '_active ='):
            self.assertNotIn(forbidden, TRAY)
        self.assertNotIn('$"', TRAY)
        self.assertNotRegex(READ + CHECK, r'\.(?:Name|Account|Host|Slot|Channel|Reason)\b')

    def test_failure_keeps_recovery_and_notifications(self):
        controls = block(WORKSPACE, 'ReadControls()', 'using var tray')
        self.assertEqual(controls.count('readMenu()'), 1)
        self.assertIn('if (stop == null) return (status, null);', controls)
        self.assertIn('if (_stop.WaitOne(0)) return;', controls)
        self.assertIn('if (stop()) return;', controls)
        self.assertIn('未能确认停止请求', controls)
        self.assertIn('return ("无法读取批次状态", null);', controls)
        self.assertNotIn('Open(', controls)
        for path in ('tray.ShowRequested += (_, _) => Open(null)', 'if (clicked && batch != null) Open(batch)',
                     'tray.RetireWorkspaceBalloon()', 'tray.NotifyWorkspace(', 'tray.RegistrationLost +='):
            self.assertIn(path, WORKSPACE)
        self.assertIn('case CommandStopSkydive when _skydive:', MENU)
        self.assertIn('StopSkydiveRequested?.Invoke', method(ICON, 'WndProc'))

    def test_offline_fixture_links_production_stop_path_only(self):
        folder = Path(__file__).resolve().parent
        project = ET.parse(folder / 'OriginalTrayControlChecks.csproj')
        linked = {(folder / item.attrib['Include']).resolve() for item in project.iter('Compile')}
        self.assertEqual(linked, {HOST / 'HostState.Tray.cs', HOST / 'HostState.RunControl.cs'})
        references = {Path(item.attrib['Include']).stem for item in project.iter('ProjectReference')}
        self.assertEqual(references, {'Yomori.Application', 'Yomori.Contracts'})
        fixture = read_csharp(folder / 'Program.cs')
        for unsafe in ('new TrayIcon(', 'new WorkspaceTray(', 'Process.Start(', 'DllImport(', 'LocalPipe.'):
            self.assertNotIn(unsafe, fixture)
        for case in ('!first(), "new run while menu open"', '!next(), "operation changed"',
                     '!next(), "batch changed"', '_owner.Settle(work, result, out var final)'):
            self.assertIn(case, fixture)


if __name__ == '__main__':
    unittest.main()
