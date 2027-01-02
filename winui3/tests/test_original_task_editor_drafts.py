"""Compile-free checks for the two editors and their Host receipts."""
import unittest
from pathlib import Path

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

ROOT = Path(__file__).resolve().parent
APP = ROOT.parent / 'src/Yomori.App'
BACKEND = APP.parent / 'Yomori.Infrastructure.Windows'


def source(name):
    return read_csharp(APP / (name + '.cs'))


def ordered(body, *parts):
    start = 0
    for part in parts:
        index = body.find(part, start)
        if index < 0:
            raise AssertionError(f'Missing or out of order: {part}')
        start = index + len(part)


class HostEditorDraftChecks(unittest.TestCase):
    def setUp(self):
        self.model = source('ViewModels/HostPageModels.Tasks')
        self.library = source('Views/TaskWorkspacePage.Library')
        self.daily = source('Views/DailyOrchestrationPage.xaml')
        self.channels = source('Views/DailyOrchestrationPage.Channels')

    def test_saved_task_keeps_parent_and_child_objects_for_late_input(self):
        session = source('Services/TaskLibrarySession')
        body = method(session, 'AcceptSaved')
        for reset in ('LoadDefinition(', 'Draft =', 'Subtasks =', 'Reload('):
            self.assertNotIn(reset, body)
        ordered(body, '!ReferenceEquals(Draft, editing)', 'saved.Revision != revision',
                '!SameId(_selectedId, id)', 'definition.Version != _baselineVersion + 1',
                '!SameLibraryConfig(submitted, baseline)', 'SameActualConfig(editing, submitted)',
                'Document = saved;', '_baseline = baseline;', 'IsNew = false;')
        ordered(method(self.library, 'PersistDraftAsync'), '_savingLibrary = true;', 'await VM.SaveTaskAsync(_library)',
                '!ReferenceEquals(library, _library)', '_form.CommitLibraryFields()', '_library.IsDirty', 'return false;',
                'finally', '_savingLibrary = false;', 'TrackDraft();')
        form = source('Views/TaskEditorControl.LibraryEditor')
        ordered(method(form, 'CommitLibraryFields'), '!IsEditorTarget(_settingsTask)', '!CommitPendingFormEdits()',
                '_detailDirty = false;')
        self.assertIn('_settingsGroup != "subtask"', method(form, 'UndoLibraryEdit'))

    def test_calendar_receipt_uses_detached_rules_and_preserves_subsequent_edits(self):
        ordered(self.model, 'ICalendarPage.SaveCalendarAsync(', 'Bindings = doc.Bindings }.Copy()',
                'TaskEditorWire.Pack(rules)', 'TaskAdopt(editor, basis, r, rules)',
                'editor.AcceptSaved(rules, reply.Revision.Value)')
        accept = method(source('Services/CalendarEditor'), 'AcceptSaved')
        ordered(accept, '_saved.Revision != submitted.Revision', '!SameRules(saved, submitted)',
                'if (SameRules(_document, submitted))', 'AdoptSynced(saved); return;', '_saved = saved.Copy();',
                '_document.Revision = saved.Revision;', '_document.Runs = CloneRuns(saved.Runs);')
        save = method(self.daily, 'SaveAsync')
        ordered(save, 'await VM.SaveCalendarAsync(_editor);', 'generation != _loadGeneration',
                '_document = editor.Document;', 'if (!Dirty) return', 'return false;')
        self.assertNotIn('ReadCurrent(', save)
        ordered(self.daily, 'var restore = VM.CreateCalendarEditor();', 'restore.Restore(Key);',
                'if (restore.IsDirty) await VM.SaveCalendarAsync(restore);')

    def test_disconnect_fences_old_reads_and_does_not_rebase_dirty_forms(self):
        self.assertIn('TaskBasis(Guid Epoch, long Revision, string Version)', self.model)
        ordered(self.model, 'if (!TaskOnline)', '++_taskGeneration;', '_taskReading = null;', '_taskBasis = null;',
                '_taskPreview = null;', '_taskPackagePreview = null;', 'TaskPublish();', 'TaskObserveAsync(basis)')
        ordered(method(self.model, 'TaskReadAsync'), 'generation != _taskGeneration', 'part.Version != basis.Version',
                'TaskEditorWire.Digest(bytes)', 'generation != _taskGeneration', '_taskDocument = doc;', '_taskBasis = basis;')
        ordered(method(self.model, 'TaskWriteAsync'), 'TaskCheck(basis.Revision)', 'SendForEpochAsync(command, basis.Epoch)',
                'reply.Position.Epoch != basis.Epoch', 'await TaskEnsureReadAsync(current)',
                'current != _taskBasis', 'accept?.Invoke(reply)', 'finally', 'RefreshTasks()', 'TaskPublish()')
        self.assertNotIn('_taskEditors.AddOrUpdate', source('ViewModels/HostPageModels.Tasks.Scripts'))
        ordered(method(self.library, 'RefreshLibrarySession'), 'VM.IsCurrentEditor(_library)',
                '!_form.LibraryBusy && !LibraryDraft', 'LoadWorkspace()', 'UpdateLibraryActions()')
        self.assertIn('!VM.IsCurrentEditor(_editor)', method(self.daily, 'ReadCurrent'))
        ordered(method(self.daily, 'OnHostCalendarChanged'), '_calendarRefreshPending = true', '!VM.CalendarReady',
                '!VM.IsCurrentEditor(_editor)', 'ReadCurrent(keepDraft: Dirty, preserveSlot: true)')

    def test_both_undo_prompts_pin_the_editor_and_the_exact_head(self):
        for page, name in ((self.library, 'UndoSavedAsync'), (self.channels, 'UndoAsync')):
            body = method(page, name)
            ordered(body, 'VM.SavedUndoTarget(', 'is not { } operation', 'var editor =', 'await DialogHelper.',
                    '!ReferenceEquals(editor,', 'await VM.UndoSavedAsync(editor, operation)')
        ordered(self.model, 'ICalendarPage.UndoSavedAsync(CalendarEditor editor, Guid operation)',
                'TaskCheck(editor.Document.Revision, editor)', 'editor.IsDirty || Current?.LastEdit != operation',
                'operation.ToString("N")', 'Version: basis.Version')
        self.assertIn('!LibraryDraft && VM.SavedUndoTarget(_calendar).HasValue', self.library)
        self.assertIn('_editor.CanUndo || !Dirty && VM.SavedUndoTarget(_editor).HasValue', self.daily)
        self.assertIn('FocusManager.GetFocusedElement(XamlRoot) is not (TextBox or RichEditBox or PasswordBox)', self.daily)
        self.assertNotIn('CanUndoSaved', self.model + self.library + self.daily + self.channels)
        for check in ('TaskCheck(decisions.Revision, editor)', 'TaskCheck(editor.Document.Revision, editor)'):
            self.assertIn(check, self.model)

    def test_rejected_move_cannot_drop_the_source_or_consume_history(self):
        move = method(source('Models/CalendarEntryRules'), 'TryMoveAcross')
        ordered(move, '!string.IsNullOrWhiteSpace(taskId)', 'right.Any(entry => Same(entry.TaskId, taskId))',
                'return false;', 'left.RemoveAt(index)', 'InvalidBeforeConnectWaitCount(right)',
                'source.Entries = left;', 'destination.Entries = right;')
        host = method(read_csharp(BACKEND / 'CalendarTaskEditor.cs'), 'ApplyTaskEdit')
        ordered(host, 'SameEditorRules(before, rules)', 'Persist(rules, revision)',
                '!library.IsNew && !library.IsDirty', 'library.Save()', 'before.Runs.Clear()',
                'undo.Steps.Add(new(command.Operation, before))', 'undo.Steps.Count > 20')
        edit = method(read_csharp(BACKEND / 'CalendarEdits.cs'), 'Edit')
        ordered(edit, 'configVersion != config.Version', 'case "undo":', 'last.Operation.ToString("N") != target',
                'previous.CalendarMode = before.CalendarMode', 'previous.Runs.Clear()', 'unchanged ? current!.Version',
                'Persist(previous, revision, stillCurrent)', 'undo.Steps.RemoveAt(undo.Steps.Count - 1)')


if __name__ == '__main__':
    unittest.main()
