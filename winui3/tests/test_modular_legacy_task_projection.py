"""Retired queue boundaries: only detached V2 drafts and explicit migration may access legacy input."""
from pathlib import Path
import unittest
if __package__:
    from . import verify_tasks_script_settings as cs
else:
    import verify_tasks_script_settings as cs
APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
def read(path):
    return path.read_text(encoding="utf-8-sig")
def body(path, name):
    return cs.method_code(read(path), name)

class LegacyTaskProjectionChecks(unittest.TestCase):
    def test_views_bind_only_detached_legacy_rows(self):
        self.assertFalse(list(VIEWS.glob("TasksPage*")))
        for path in VIEWS.glob("TaskEditorControl*"):
            for forbidden in ("VM.Tasks", "VM.ScopeTasks", "VM.SelectedTask", "LegacyTasks.", "VM.TrySaveSubtasks(", "CalendarPlans.Save("):
                self.assertNotIn(forbidden, read(path), path.name)
        self.assertIn("EditorTask => LibraryOwner?.Draft;", read(VIEWS / "TaskEditorControl.LibraryEditor.cs"))
        self.assertIn('FormHost.DataContext = task;', read(VIEWS / "TaskEditorControl.xaml.cs"))

    def test_source_identity_private_and_move_objects_have_no_live_references(self):
        lib = APP / "Services/TaskLibrarySession.cs"
        self.assertIn("var task = source.Clone();", body(lib, "NormalizeForLibrary"))
        self.assertIn("_baseline = draft.Clone();", body(lib, "LoadDefinition"))
        self.assertIn("ReferenceEquals(task, EditorTask)", read(VIEWS / "TaskEditorControl.LibraryEditor.cs"))
        migration = read(APP / "Services/LegacyQueueIdentity.cs")
        for anchor in ("decisions.SourceHash != view.SourceHash", "decisions.Revision != initial.Revision", "view.SourceHash +", "duplicate.Any(r => !chosen.ContainsKey(r.Row))"):
            self.assertIn(anchor, migration)
        self.assertIn("ClearPropertyChangedHandlers()", read(APP / "Models/TaskConfig.cs"))

    def test_draft_whitelist_and_three_way_commit_use_actual_rollback(self):
        lib = APP / "Services/TaskLibrarySession.cs"
        normalize = body(lib, "NormalizeForLibrary")
        for field in ("ChannelId", "Order", "ScopeOrder", "ConcurrentGroup", "IsCurrent", "TogglePending"):
            self.assertIn("task." + field + " =", normalize)
        self.assertNotIn("source.ChannelId =", normalize)
        save = body(lib, "Save")
        cs.require_in_order(save, "Document.Copy()", "if (attempt > 0 && HasDefinitionConflict", "if (!TrySave(candidate, expectedRevision)) continue;", "Document = candidate;", "_baseline = savedTask.Clone();", where="library detached save")
        self.assertIn("Task = savedTask.Clone()", save)
        self.assertIn("LegacyId = latest.LegacyId", save)

    def test_existing_transactions_own_actual_collection_edits_and_undo(self):
        form = VIEWS / "TaskEditorControl.xaml.cs"
        save = body(form, "SaveSubtasksWithUndo")
        self.assertIn("!IsEditorTarget(parent)", save)
        self.assertIn("!ReferenceEquals(token, _editingSubtaskToken)", save)
        self.assertIn("RecordLibraryUndo(parent", save)
        history = read(APP / "Application/Editing/TaskEditHistory.cs")
        self.assertIn("MaxUndoSteps = 20", history)
        self.assertIn("expected.Zip(values, SameSubtask).All", history)
        self.assertIn("if (!entry.Undo(correlation)) return false;", history)
        self.assertIn("CalendarEntryRules.TryMoveAcross", read(VIEWS / "DailyOrchestrationPage.Channels.cs"))

    def test_pending_drafts_do_not_cross_page_close_or_start(self):
        workspace = read(VIEWS / "TaskWorkspacePage.xaml.cs")
        self.assertIn("HeaderStartAvailable => IsLoaded", workspace)
        self.assertIn("!_library.IsDirty && !_form.PendingLibraryInput", workspace)
        self.assertIn("!_calendar.IsDirty && !_library.IsNew", workspace)
        self.assertIn("_form.CommitLibraryFields()", read(VIEWS / "TaskWorkspacePage.Library.cs"))
        dispatch = read(APP / "Application/Scheduling/CalendarDispatch.cs")
        self.assertIn("!effects.ConfigurationTransitionPending", dispatch)
        self.assertNotIn("effects.ReadLegacy()", dispatch)
        self.assertIn("CalendarRequestClean", read(VIEWS / "MainWindow.ScriptSettings.cs") + read(VIEWS / "MainWindow.xaml.cs"))
