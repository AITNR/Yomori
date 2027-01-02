"""Offline source and mutation checks for the original WinUI board. No app/config access."""
from pathlib import Path
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
APP = TESTS.parent / 'src' / 'Yomori.App'
VIEWS = APP / 'Views'
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)


def ordered(source, *steps):
    pos = 0
    for step in steps:
        start = source.find(step, pos)
        if start < 0:
            raise AssertionError(f'Missing or out of order: {step}')
        pos = start + len(step)


def once(source, token):
    if source.count(token) != 1:
        raise AssertionError(f'Expected exactly one {token}')


def check_picker(channels, markup):
    button, = [e for e in ET.fromstring(markup).iter() if e.get('Click') == 'OnAdd']
    if button.get('IsEnabled') != '{x:Bind CanOpenPicker}' or button.get('Tag') != '{x:Bind Id}':
        raise AssertionError('The channel picker must be available even with zero candidates')
    ordered(channels, 'CanOpenPicker => CanConfigure;', 'available > 0, expanded, Show(known && Editable)',
            'scripts, known && Editable, queue is not null')
    ordered(method(channels, 'OnAdd'), 'Tag: string id', 'await WithDialog(', 'CaptureManualTarget(id)',
            'ManualSearchRow(search', 'manual = true; dialog.Hide();',
            'dialog.Closed += (_, args) => openManual = manual && args.Result == ContentDialogResult.None;',
            'if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;',
            'if (manual || generation != _loadGeneration) return;', 'CandidateDefinitions(id)',
            'if (!openManual || !IsLoaded || generation != _loadGeneration) return;',
            'await WithDialog(', 'await AddManualTaskAsync(target, channel);',
            'if (IsLoaded && generation == _loadGeneration) ReportManualResult(manualResult);')
    ordered(channels, 'c.CanAdd && !Ids.Equals(c.Id, from.Channel)', 'c.CanAdd && Ids.Equals(c.Id, target)')


def check_target(code):
    ordered(method(code, 'CaptureManualTarget'), '!Editable || Dirty', 'slots.ElementAtOrDefault(_slotIndex)',
            '_loadGeneration, _editor, _document.Revision, _day, RuleKey, _editor.SourceKey(RuleKey)',
            'slot?.Id, slot?.Time, id, VM.CalendarTargetKey(id)', 'FindQueue(slot, id) != null')
    ordered(method(code, 'MatchesManualSlot'), 'target.SlotId is null', 'slots.Count == 0 && !target.HasQueue',
            'slot.Id != target.SlotId', 'slot.Time != target.Time', 'Ids.Equals(item.Id, target.SlotId)) != 1',
            'slot.Queues.Count(', 'target.Channel', 'target.HasQueue ? 1 : 0')
    ordered(method(code, 'ManualTargetCurrent'), 'IsLoaded && _loadGeneration == target.Generation',
            'ReferenceEquals(_editor, target.Editor)', '!_conflict && !History && !Dirty && VM.CanEdit',
            '_day == target.Day && RuleKey == target.Rule', 'target.Editor.Document.Revision == target.Revision',
            'target.Editor.SourceKey(target.Rule) == target.Source', 'MatchesManualSlot(target, CurrentSlots(), _slotIndex)',
            'target.TargetKey.Length != 0', 'VM.CalendarTargetKey(target.Channel) == target.TargetKey',
            'target.Channel.Length == 0 ||',
            'VM.CaptureCalendarPageChannels().Count(c => Ids.Equals(TaskScopePlanner.NormalizeId(c.Id), target.Channel)) == 1')


def check_commit(code):
    add = method(code, 'AddManualTaskAsync')
    ordered(add, '!ManualTargetCurrent(target)', 'VM.CreateTaskLibrary()', 'library.Create(new TaskConfig { Name = "" })',
            'var draft = library.Draft!', 'name.Focus(FocusState.Programmatic)', 'draft.Name = name.Text.Trim()',
            'dialog.PrimaryButtonClick', 'args.Cancel = true;', 'if (submitted || string.IsNullOrWhiteSpace(draft.Name)) return;',
            'args.GetDeferral()', 'submitted = true;', 'dialog.IsPrimaryButtonEnabled = false;',
            '!ManualTargetCurrent(target)', '!VM.IsCurrentEditor(target.Editor)', '!VM.IsCurrentEditor(library)',
            'library.Document.Revision != target.Revision', '!library.IsNew', '!ReferenceEquals(library.Draft, draft)',
            'return;', 'await VM.SaveTaskAsync(library);', 'accepted = true;', 'args.Cancel = false;',
            'finally { deferral.Complete(); }', 'await DialogHelper.ShowAsync(dialog)',
            'if (!accepted || !IsLoaded || _loadGeneration != target.Generation) return ManualResult.None;',
            'if (result != ContentDialogResult.Primary) return ManualResult.LibraryOnly;',
            'if (!TryAppendManualTask(target, library, draft)) return ManualResult.LibraryOnly;', 'return ManualResult.Added;')
    append = method(code, 'TryAppendManualTask')
    ordered(append, 'var id = library.SelectedId;', '!ManualTargetCurrent(target)', '!VM.IsCurrentEditor(library)',
            '!ReferenceEquals(library.Draft, draft)', 'library.IsNew || library.IsDirty || string.IsNullOrWhiteSpace(id)',
            'library.Document.Revision != target.Revision + 1', 'target.Editor.Document.Library.Any(', 'return false;',
            'VM.CreateCalendarEditor()', '!VM.IsCurrentEditor(next)', 'next.Document.Revision != library.Document.Revision',
            'next.SourceKey(target.Rule) != target.Source', 'next.Document.Library.Count(task => Ids.Equals(task.Id, id)) != 1',
            '!task.Archived && task.Task.IsScriptTask', 'return false;', 'next.TryEdit(target.Rule, slots =>',
            'if (!MatchesManualSlot(target, slots, _slotIndex)) return false;',
            'if (target.SlotId is null) slots.Add(new CalendarSlot());', 'FindQueue(slot, target.Channel)',
            'new CalendarQueue { ChannelId = target.Channel }', 'queue.Entries.Any(entry => Ids.Equals(entry.TaskId, id))',
            'return false;', 'queue.Entries.Add(new CalendarEntry { TaskId = id, Enabled = true });',
            'if (!changed) return false;', '_editor = next;', '_document = next.Document;')
    for token in ('VM.SaveTaskAsync(', 'accepted = true;', 'TryAppendManualTask(target, library, draft)',
                  '.TryEdit(', '.Entries.Add('):
        once(code, token)
    for token in ('SaveCalendarAsync(', 'SaveAsync(', 'TaskLibrarySession(', 'CalendarStore', 'VM.Navigate(', 'VM.Start'):
        if token in code:
            raise AssertionError(f'Unexpected secondary operation: {token}')


class ManualTaskChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.channels = read_csharp(VIEWS / 'DailyOrchestrationPage.Channels.cs')
        cls.manual = read_csharp(VIEWS / 'DailyOrchestrationPage.ManualTask.cs')
        cls.markup = (VIEWS / 'DailyOrchestrationPage.xaml').read_text(encoding='utf-8-sig')

    def test_live_route_and_empty_candidate_picker_leave_move_rules_intact(self):
        window = read_csharp(VIEWS / 'MainWindow.xaml.cs')
        ordered(window, 'case "task-library":', 'ContentFrame.Navigate(typeof(Views.TaskWorkspacePage), tag)',
                'ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage))')
        check_picker(self.channels, self.markup)
        ordered(method(self.manual, 'ManualSearchRow'), 'Grid.SetColumn(button, 1)',
                'row.Children.Add(search)', 'row.Children.Add(button)')

    def test_standalone_library_never_infers_a_channel(self):
        picker = method(read_csharp(VIEWS / 'TaskEditorControl.ScriptCatalog.cs'), 'ShowScriptCatalogAsync')
        create = method(read_csharp(VIEWS / 'TaskWorkspacePage.Library.cs'), 'CreateDraft')
        ordered(picker, 'addManually && result == ContentDialogResult.None', 'LibraryOwner?.CreateDraft(')
        ordered(create, '_library.Create(task)', 'OpenGroup("script"')
        for token in ('ManualTarget', 'TryAppendManualTask', 'Entries.Add(', 'CaptureCalendarPageChannels('):
            self.assertNotIn(token, picker + create)

    def test_selection_and_preconditions(self):
        check_target(self.manual)
        check_commit(self.manual)

    def test_host_confirms_identity_revision_and_contents(self):
        host = read_csharp(APP / 'ViewModels/HostPageModels.Tasks.cs')
        ordered(method(host, 'TaskWriteAsync'), 'SendForEpochAsync(', 'current.Epoch != basis.Epoch',
                'reply.Revision != current.Revision', 'current.Version != basis.Version', 'TaskEnsureReadAsync(', 'accept?.Invoke(reply)')
        # Explicit interface members have no visibility keyword for the shared method extractor.
        save = host.partition('Task ICalendarPage.SaveTaskAsync(')[2].partition('Task ICalendarPage.ArchiveTaskAsync(')[0]
        ordered(save, 'TaskCheck(library.Document.Revision, library)',
                'reply.Revision != basis.Revision + 1', 'string.IsNullOrWhiteSpace(reply.ObjectId)',
                'library.AcceptSaved(editing, submitted, reply.ObjectId', '_taskEditors.AddOrUpdate(library, TaskCurrentBasis())')
        store = read_csharp(APP / 'Services/TaskLibrarySession.cs')
        ordered(method(store, 'AcceptSaved'), 'ReferenceEquals(Draft, editing)', 'saved.Revision != revision',
                'FindDefinition(Document, id)', 'RequireDefinition(saved, id)', '!SameLibraryConfig(submitted, baseline)',
                '_selectedId = definition.Id;', 'IsNew = false;')

    def test_two_save_boundaries_and_undo(self):
        page = read_csharp(VIEWS / 'DailyOrchestrationPage.xaml.cs')
        ordered(method(page, 'SaveAsync'), 'if (!CanSave', 'await VM.SaveCalendarAsync(_editor)', 'generation != _loadGeneration')
        ordered(method(self.manual, 'ReportManualResult'), 'ManualResult.LibraryOnly', '未添加到队列',
                'ManualResult.Added', '请保存排期以生效')
        editor = read_csharp(APP / 'Services/CalendarEditor.cs')
        ordered(method(editor, 'TryEdit'), 'if (!change(working)) return false;', 'RecordUndo(rule.Key, before);')
        ordered(method(editor, 'Undo'), 'restored.Library = current.Library;', '_document = restored;')
        self.assertIn('UndoLimit = 20', editor)
        self.assertIn('_editor.Undo()', method(self.channels, 'UndoAsync'))

    def test_reject_disabled_picker_or_cancel_treated_as_manual(self):
        with self.assertRaises(AssertionError):
            check_picker(self.channels, self.markup.replace('CanOpenPicker', 'CanAdd'))
        with self.assertRaises(AssertionError):
            check_picker(self.channels.replace('manual && args.Result', 'args.Result'), self.markup)

    def test_reject_lost_target_guards(self):
        for condition in ('!Editable || Dirty', 'slot.Id != target.SlotId', 'slot.Time != target.Time',
                          'slots.Count == 0 && !target.HasQueue', 'target.HasQueue ? 1 : 0',
                          '_loadGeneration == target.Generation', '_day == target.Day', 'RuleKey == target.Rule',
                          'target.Editor.SourceKey(target.Rule) == target.Source',
                          'VM.CalendarTargetKey(target.Channel) == target.TargetKey',
                          'Ids.Equals(TaskScopePlanner.NormalizeId(c.Id), target.Channel)) == 1'):
            with self.subTest(condition=condition), self.assertRaises(AssertionError):
                check_target(self.manual.replace(condition, 'true'))

    def test_reject_stale_receipts_duplicate_writes_and_wrong_channel(self):
        for old, new in (
            ('submitted || string.IsNullOrWhiteSpace', 'string.IsNullOrWhiteSpace'),
            ('!VM.IsCurrentEditor(target.Editor)', 'false'),
            ('library.Document.Revision != target.Revision + 1', 'false'),
            ('_loadGeneration != target.Generation', 'false'),
            ('!accepted || !IsLoaded', '!IsLoaded'),
            ('next.Document.Revision != library.Document.Revision', 'false'),
            ('!MatchesManualSlot(target, slots, _slotIndex)', 'false'),
            ('FindQueue(slot, target.Channel)', 'FindQueue(slot, "")'),
            ('queue.Entries.Any(entry => Ids.Equals(entry.TaskId, id))', 'false'),
            ('accepted = true;', 'await VM.SaveTaskAsync(library); accepted = true;'),
            ('return ManualResult.Added;', 'await VM.SaveCalendarAsync(_editor); return ManualResult.Added;'),
        ):
            with self.subTest(guard=old), self.assertRaises(AssertionError):
                check_commit(self.manual.replace(old, new))


if __name__ == '__main__':
    unittest.main()
