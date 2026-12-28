"""Offline old TasksPage detached projection boundaries; no C# execution."""
from pathlib import Path
import re
import unittest

if __package__:
    from . import verify_tasks_script_settings as cs
else:
    import verify_tasks_script_settings as cs

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
SESSION = APP / "ViewModels/MainViewModel.LegacyTasks.cs"


def compact(source):
    return " ".join(source.split())


class LegacyTaskProjectionChecks(unittest.TestCase):
    def test_views_bind_only_detached_legacy_rows(self):
        for path in VIEWS.glob("TasksPage*"):
            if path.suffix not in (".cs", ".xaml"):
                continue
            text = path.read_text(encoding="utf-8-sig")
            for forbidden in ("VM.Tasks", "VM.ScopeTasks", "VM.SelectedTask", "VM.TaskMover.",
                              "VM.TrySaveSubtasks(", "VM.TrySaveTaskToggles(", "VM.AddTaskRelativeToSelection(",
                              "VM.DeleteSelectedTask(", "VM.RestoreTask("):
                self.assertNotIn(forbidden, text, str(path))
        xaml = (VIEWS / "TasksPage.xaml").read_text(encoding="utf-8-sig")
        self.assertIn('ItemsSource="{x:Bind LegacyScopeRows, Mode=OneTime}"', xaml)
        self.assertIn('yc:SafeToggle.Model="{Binding}"', xaml)
        adapter = (VIEWS / "TasksPage.LibraryEditor.cs").read_text(encoding="utf-8-sig")
        self.assertIn("LibraryOwner is null ? LegacyTasks.SelectedTask : LibraryOwner.Draft", adapter)
        page = (VIEWS / "TasksPage.xaml.cs").read_text(encoding="utf-8-sig")
        self.assertIn("FormHost.DataContext = task;", page)
        self.assertIn("var task = EditorTask;", page)

    def test_source_identity_private_and_move_objects_have_no_live_references(self):
        text = SESSION.read_text(encoding="utf-8-sig")
        self.assertIn("Row = live.Clone();", text)
        self.assertIn("Baseline = live.Clone();", text)
        self.assertIn("HasPendingDrafts => _invalidatedDraft || _all.Any(row => _byRow.TryGetValue(row, out var state) && DraftFields.Any(draftField => !draftField.Same(row, state.Baseline)));", compact(text))
        self.assertIn("Dictionary<TaskConfig, RowState> _byLive", text)
        self.assertIn("Dictionary<TaskConfig, RowState> _byRow", text)
        self.assertIn("_revision == _vm.TaskListRevision", text)
        self.assertIn("_vm.Tasks.Count(item => ReferenceEquals(item, found.Live)) == 1", text)
        self.assertIn("ReadOnlyObservableCollection<TaskConfig> ScopeTasks", text)
        self.assertIn("ReadOnlyCollection<TaskConfig> Tasks", text)
        self.assertIn("ConditionalWeakTable<MoveSource, TaskMoveSource>", text)
        self.assertIn("Distinct<TaskConfig>(ReferenceEqualityComparer.Instance)", text)
        self.assertIn("state.CurrentLiveSubtasks.Distinct<SubtaskConfig>(ReferenceEqualityComparer.Instance).Count()", text)
        self.assertIn("ConditionalWeakTable<SubMoveSource, SubtaskMoveSource>", text)
        self.assertIn("source.Rows.SequenceEqual(ScopeTasks)", text)
        self.assertIn("source.Siblings.SequenceEqual(source.Parent.Task.Subtasks)", text)
        self.assertIn("_vm.TaskMover.IsCurrent(actual)", text)
        self.assertIn("_vm.TaskMover.ReorderSubtask(actual, target, correlation)", text)
        self.assertIn("ClearPropertyChangedHandlers()", (APP / "Models/TaskConfig.cs").read_text(encoding="utf-8-sig"))

    def test_draft_whitelist_and_three_way_commit_use_actual_rollback(self):
        text = SESSION.read_text(encoding="utf-8-sig")
        fields = text.split("private static readonly IDraftField[] DraftFields =", 1)[1].split("];", 1)[0]
        names = re.findall(r"nameof\(TaskConfig\.(\w+)\)", fields)
        self.assertEqual(len(set(names)), len(names))
        self.assertIn("Name", names)
        self.assertIn("ScriptPath", names)
        self.assertIn("WaitSeconds", names)
        self.assertIn("PreviewStallForceStop", names)
        self.assertIn("ExternalLogKeywords", names)
        for forbidden in ("McpTaskId", "DailyPlanId", "ChannelId", "Order", "ScopeOrder", "Enabled",
                          "TaskKind", "MasProfileJson", "MasPlugin", "Subtasks", "IsSelected", "TogglePending"):
            self.assertNotIn(forbidden, names)
        self.assertIn("items => new List<string>(items)", fields)
        commit = compact(cs.method_body(text, "CommitDrafts"))
        for term in ("field.Same(row, state.Baseline)", "field.Same(row, state.Live)",
                     "field.Same(state.Live, state.Baseline)", "state.Live.Clone()", "state.Row.Clone()",
                     "_vm.TrySaveEdit(", "field.Copy(entry.Requested, entry.State.Live)",
                     "field.Copy(entry.Previous, entry.State.Live)", "RestoreEach("):
            self.assertIn(term, commit)

    def test_existing_transactions_own_actual_collection_edits_and_undo(self):
        text = SESSION.read_text(encoding="utf-8-sig")
        list_edit = compact(cs.method_body(text, "SaveListEdit"))
        shared = (SESSION.parents[1] / 'Application/Editing/TaskListEdits.cs').read_text(encoding='utf-8-sig')
        self.assertIn('TaskListEdits.CaptureRestore(_vm.Tasks)', list_edit)
        self.assertIn('tasks.Select(t => (Task: t, t.Order, t.ScopeOrder, t.ChannelId, t.ChannelDisplay)).ToArray()', shared)
        self.assertIn("_vm.TrySaveEdit(operation, correlation, apply,", list_edit)
        self.assertIn('new List<Action> { restoreTasks }', list_edit)
        self.assertIn('Restore(tasks.Clear)', shared)
        self.assertIn('Restore(() => tasks.Add(item.Task))', shared)
        self.assertIn("_vm.SelectedTask = selected", list_edit)
        subtask = compact(cs.method_body(text, "TrySaveSubtasks"))
        self.assertIn("state.Live.Subtasks.SequenceEqual(baseline.Items)", subtask)
        self.assertIn("subtasks.Distinct<SubtaskConfig>(ReferenceEqualityComparer.Instance).Count() != subtasks.Count", subtask)
        self.assertIn("baseline.Revision != _revision", subtask)
        self.assertIn("baseline.ChannelId != state.Live.ChannelId", subtask)
        self.assertIn("baseline.TaskKind != state.Live.TaskKind", subtask)
        self.assertIn("TaskEditHistory.SameSubtask", subtask)
        self.assertIn("state.RowToLive.TryGetValue", subtask)
        self.assertIn("state.RemovedRowToLive.TryGetValue", subtask)
        self.assertIn("_vm.TrySaveSubtasks(state.Live, actual, correlation)", subtask)
        adapter = text.split("ILegacyTaskToggleEditor.ApplyRows(", 1)[1].split("internal sealed record MoveSource", 1)[0]
        self.assertIn("!AllowedEdit() || IsSynchronizing", adapter)
        self.assertIn("TryResolve(row, out var state) ? state.Live : null", adapter)
        self.assertIn("finally { CompleteChange(); }", adapter)
        self.assertNotIn("_vm.TrySaveTaskToggles(", text)
        editor = (APP / "Application/Editing/ApplyTaskToggles.cs").read_text(encoding="utf-8-sig")
        toggle = compact(cs.method_body(editor, "ApplyProjected"))
        self.assertIn("if (previous == item.Enabled) continue;", toggle)
        self.assertIn("if (previous != item.Previous)", toggle)
        self.assertIn("!unique.Add(live)", toggle)
        self.assertIn("actual.Add(new TaskToggleChange(live, item.Enabled, previous))", toggle)
        self.assertEqual(toggle.count("Apply(actual, correlation)"), 1)
        self.assertIn("if (result.Succeeded) appliedRows = applied.ToArray();", toggle)
        page = (VIEWS / "TasksPage.xaml.cs").read_text(encoding="utf-8-sig")
        action = cs.method_body(page, "ApplyTaskToggles")
        self.assertNotIn("VM.", action)
        self.assertEqual(action.count("editor.ApplyRows("), 2)
        self.assertIn("appliedRows.Contains(item.Task)", action)
        self.assertIn("_vm.RemoveTaskForUndo(state.Live)", text)
        self.assertIn("_vm.DeleteSelectedTask", text)
        self.assertIn("_vm.RestoreTask(state.Live, absoluteIndex)", text)

    def test_pending_drafts_do_not_cross_page_close_or_start(self):
        text = SESSION.read_text(encoding="utf-8-sig")
        start = compact(cs.method_body(text, "Start"))
        stop = compact(cs.method_body(text, "Stop"))
        self.assertIn("_suspendedDrafts[state] = state.Row.Clone()", stop)
        self.assertIn("state.Row.PropertyChanged -= OnDraftChanged", stop)
        self.assertIn("ConditionalWeakTable<TaskConfig, RowState> _removedRows", text)
        self.assertIn("ConditionalWeakTable<SubtaskConfig, SubtaskConfig> RemovedRowToLive", text)
        self.assertIn("field.Copy(retained ?? state.Baseline, state.Row)", start)
        lifecycle = (VIEWS / "TasksPage.LegacyProjection.cs").read_text(encoding="utf-8-sig")
        self.assertIn("!IsCurrentPage(generation)", lifecycle)
        self.assertIn("LegacyTasks.DraftChanged -= QueueLegacyDraftCommit", lifecycle)
        self.assertIn("tasks.Stop();", lifecycle)
        page = (VIEWS / "TasksPage.xaml.cs").read_text(encoding="utf-8-sig")
        self.assertIn("if (!CommitPendingFormEdits()) { SyncTaskSelection(); return; }", page)
        self.assertIn("return LibraryOwner is not null || CommitLegacyDrafts();", page)
        self.assertIn("LegacyTasks.HasPendingDrafts ? ", page)
        self.assertIn("_pendingTaskTogglePrevious.TryAdd(task, task.Enabled)", page)
        self.assertIn("Previous: _pendingTaskTogglePrevious[item.Key]", page)
        self.assertIn("var retryBase = (expected ?? current).Clone();", page)
        self.assertIn("LegacyTasks.TrySaveSubtasks(parent, updated, correlation, token)", page)
        legacy = (VIEWS / "TasksPage.LegacyRun.cs").read_text(encoding="utf-8-sig")
        self.assertIn("!LegacyTasks.HasPendingDrafts", legacy)
        saved = compact(cs.method_body(page, "OnViewModelConfigSaved"))
        self.assertIn("LegacyTasks.IsSynchronizing", saved)
        self.assertIn("if (IsCurrentPage(generation)) OnViewModelConfigSaved();", saved)
        self.assertLess(saved.index("LegacyTasks.HasPendingDrafts"), saved.index("✓ 已保存"))
        self.assertIn("ShowLegacyUnsavedStatus();", saved)
        self.assertIn("有未保存的修改", lifecycle)
