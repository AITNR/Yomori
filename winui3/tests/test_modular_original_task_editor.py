"""Desktop-only task editor boundaries. Run with Python; runtime checks are in HostTaskEditorChecks."""
import copy
import unittest
from pathlib import Path
import xml.etree.ElementTree as ET

SRC = Path(__file__).resolve().parents[1] / 'src'
APP = SRC / 'Yomori.App'


def source(path):
    return (SRC / path).read_text(encoding='utf-8-sig')


def views(pattern):
    return ''.join(f.read_text(encoding='utf-8-sig') for f in sorted((APP / 'Views').glob(pattern))
                   if not f.name.endswith('.Workspace.cs'))


class OriginalTaskEditor(unittest.TestCase):
    def test_desktop_is_required_before_shortcuts(self):
        host = source('Yomori.Host/HostState.cs')
        dispatch = host[host.index('internal async Task<Reply> DispatchAsync'):]
        for guard in ['!IsTaskEditorPeer(peer)', '!TaskEditorWire.ValidEnvelope(editorRequest)']:
            for branch in ['IsMirrorRequest(request.Command)', 'ManualAsync(request', 'ReadTaskEditor(id, c)']:
                self.assertLess(dispatch.index(guard), dispatch.index(branch))
        peer = source('Yomori.Host/HostState.TaskEditor.cs')
        for term in ['peer <= 0', 'Process.GetProcessById(peer)', 'process.MainModule?.FileName', '"Yomori.exe"', '!process.HasExited']:
            self.assertIn(term, peer)
        write = host[host.index('private Reply Write('):]
        self.assertIn('automatic || web != null || !TaskEditorWire.ValidEnvelope(c) || !IsTaskEditorPeer(peer)', write)
        self.assertLess(write.index('TaskEditorWire.Journal(c)'), write.index('new Entry(intent, "pending")'))
        wire = source('Yomori.Contracts/TaskEditor.cs')
        for term in ['TaskEdit = null, Target = Digest(', 'return c.TaskEdit == null', 'c != new Command(',
                     'output.Length + n > Limit', 'c.Instance != Guid.Empty', 'change.Kind != "replace"']:
            self.assertIn(term, wire)

    def test_actual_preflight_and_start_share_the_rule(self):
        host = source('Yomori.Host/HostState.cs')
        self.assertIn('_calendar.Preflight(c.Target, c.Revision, _clock.GetLocalNow(), c.Channel, c.Scope, c.Name)', host)
        self.assertIn('c.Channel, c.Scope, c.Name', host[host.index('private Reply Write('):])
        calendar = source('Yomori.Infrastructure.Windows/LocalCalendar.cs')
        self.assertIn('SelectQueues(slot, revision, false, now, channel, day, rule)', calendar)
        self.assertIn('SelectQueues(slot, revision, automatic, now, channel, day, rule)', calendar)
        for term in ['null or "date" => CalendarExecutionScope.Date', '"weekly" when !automatic => CalendarExecutionScope.Weekly',
                     '"daily" when !automatic => CalendarExecutionScope.Daily', '_ => throw new InvalidOperationException']:
            self.assertIn(term, calendar)
        self.assertIn('calendar.Claim(batch, slot, revision, automatic, clock.GetLocalNow(), channel, day, rule)',
                      source('Yomori.Application/RunOwner.cs'))

    def test_pages_never_save_a_local_store(self):
        pages = views('TaskWorkspacePage*.cs') + views('DailyOrchestrationPage*.cs')
        for stale in ['_workspaceAction', '_workspaceView', 'new CalendarStore(', 'OrchestrationBackup.RestoreCalendarV2',
                      '_library.Save()', '_editor.Save()', '_calendar.Save()', 'VM.RefreshCalendarClock()', 'MainViewModel']:
            self.assertNotIn(stale, pages)
        for term in ['await VM.SaveTaskAsync(_library)', 'await VM.SaveCalendarAsync(_editor)', 'await VM.UndoSavedAsync(',
                     'await VM.RestoreCalendarAsync(', 'await VM.CheckCalendarSlotAsync(', 'await VM.ImportHistoricalQueueAsync(',
                     'VM.TrackTaskDraft(', 'CalendarEntryRules.TryMoveAcross', 'if (!_editor.CanUndo)']:
            self.assertIn(term, pages)
        model = source('Yomori.App/ViewModels/HostPageModels.Tasks.cs')
        self.assertLess(model.index('CheckTaskReply(await _session.SendForEpochAsync'), model.index('accept?.Invoke(reply)'))
        for term in ['TaskEditorWire.Digest(bytes) != first.Digest', 'part.Offset != offset', 'part.Version != basis.Version',
                     'generation != _taskGeneration', 'original != basis', 'Current?.LastEdit', 'TaskLibrarySession.FromSnapshot']:
            self.assertIn(term, model)

    def test_install_uses_the_confirmed_host_entry(self):
        page = views('TaskEditorControl.ScriptCatalog.cs')
        for term in ['ScriptPackageService.ApplyArchiveUpdate(', 'ScriptPackageTransfer.DownloadAsync(',
                     'ScriptPackageWorkspace.Create(', 'OpenManualScriptInstaller(']:
            self.assertNotIn(term, page)
        self.assertIn('VM.ManagePackageAsync(project.Id, selected, result', page)
        self.assertIn('TaskNameBox.Focus', views('TaskEditorControl.LibraryEditor.cs'))
        packages = source('Yomori.Infrastructure.Windows/WorkspacePackages.cs')
        for term in ['selected != preview.Selected', 'EntryDigest(current[0].Path) == preview.Digest',
                     'recheckInstalled: path => path == preview.Installed?.Path && Valid()', 'install && !canReplace']:
            self.assertIn(term, packages)
        installer = source('Yomori.App/Services/ScriptPackageInstall.cs')
        self.assertLess(installer.index('!recheckInstalled(installed)'), installer.index('ScriptPackageService.ApplyArchiveUpdate('))
        self.assertIn('roots.Count != 1', installer)
        self.assertIn('UpdateRollbackException', installer)
        self.assertIn('ScriptSetup.LocalPath(selected)', source('Yomori.Infrastructure.Windows/WorkspacePackages.TaskEditor.cs'))

    def test_history_limit_and_cross_queue_fixture(self):
        draft = source('Yomori.App/Services/CalendarEditor.cs')
        host = source('Yomori.Infrastructure.Windows/CalendarTaskEditor.cs')
        self.assertIn('const int UndoLimit = 20', draft)
        self.assertIn('if (undo.Steps.Count > 20) undo.Steps.RemoveAt(0)', host)
        self.assertIn('before.Runs.Clear()', host)
        self.assertIn('rules.Library = before.Library', host)
        # Independent acceptance fixture for alternating drag directions with equal names and a wait.
        state = {'A': ['wait', 'a', 'b'], 'B': ['c']}
        steps = []
        for i in range(21):
            steps = (steps + [copy.deepcopy(state)])[-20:]
            src, dst = ('A', 'B') if i % 2 == 0 else ('B', 'A')
            state[dst].append(state[src].pop())
        self.assertEqual(len(steps), 20)
        while steps:
            state = steps.pop()
        self.assertEqual(state, {'A': ['wait', 'a'], 'B': ['c', 'b']})

    def test_backup_and_assembly_ownership(self):
        backup = source('Yomori.App/Services/OrchestrationBackup.cs')
        for term in ['SHA256.HashData(stream)', 'current.Revision != expectedRevision', 'next.CalendarMode = current.CalendarMode',
                     'next.Runs.Clear()', 'stream.Position = 0']:
            self.assertIn(term, backup)
        projects = ['Yomori.App', 'Yomori.Shared.Windows', 'Yomori.Infrastructure.Windows']
        roots = {p: ET.parse(SRC / p / (p + '.csproj')).getroot() for p in projects}
        for file, owner in [('ProcessAudioMute.cs', projects[1]), ('OrchestrationBackup.cs', projects[2])]:
            self.assertTrue(any(n.get('Remove', '').endswith('/' + file) for n in roots[projects[0]].iter('Compile')))
            self.assertEqual([p for p in projects if any(n.get('Include', '').endswith('/' + file)
                                                        for n in roots[p].iter('Compile'))], [owner])
        friends = {n.get('Include') for n in roots[projects[1]].iter('InternalsVisibleTo')}
        self.assertTrue({'Yomori', 'Yomori.Infrastructure.Windows'} <= friends)


if __name__ == '__main__':
    unittest.main()
