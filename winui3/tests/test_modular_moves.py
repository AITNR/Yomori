"""Offline wiring and ordering invariants. Runtime behavior belongs to TaskMoveChecks."""

from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
RUNNER = WINUI / "tests/RunnerMemoryChecks"


def read(path):
    return path.read_text(encoding="utf-8-sig")


def method(source, signature):
    start = source.index(signature)
    return source[start:source.index("\n    }", start)]


class TaskMoveWiring(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.moves = read(APP / "Application/Editing/TaskMoves.cs")
        cls.page = read(APP / "Views/TasksPage.xaml.cs")
        cls.host = read(APP / "ViewModels/MainViewModel.TaskMoves.cs")
        cls.legacy = read(APP / "ViewModels/MainViewModel.LegacyTasks.cs")

    def test_runner_uses_production_sources(self):
        files = [part.replace("\\", "/") for node in ET.parse(RUNNER / "RunnerMemoryChecks.csproj").iter("Compile")
                 for part in node.get("Include", "").split(";")]
        for path in ["TaskMoveChecks.cs", "Application/Editing/TaskMoves.cs", "Models/TaskScopePlanner.cs",
                     "Application/Configuration/ConfigSaveCoordinator.cs"]:
            self.assertEqual(sum(item.endswith(path) for item in files), 1, path)
        self.assertEqual(read(RUNNER / "Program.cs").count("TaskMoveChecks.Run();"), 1)
        checks = read(RUNNER / "TaskMoveChecks.cs")
        run = method(checks, "public static void Run()")
        for case in re.findall(r"private static void (\w+)\(\)", checks):
            self.assertIn(case + "();", run)

    def test_single_coordinated_edit_and_narrow_host(self):
        self.assertIn("namespace Yomori.UseCases.Editing;", self.moves)
        self.assertNotRegex(self.moves, r"\b(Microsoft\.UI|MainViewModel|AppConfig|ConfigManager|File|DispatcherQueue|Window|MultiView)\b")
        self.assertEqual(self.moves.count("_save.TrySaveEdit("), 1)
        self.assertNotIn("TryMoveTaskToScope(", self.moves)
        self.assertNotIn("CaptureTaskLayout(", self.page)
        self.assertNotIn("RestoreTaskLayout(", self.page)
        self.assertNotIn("static () => { }", method(self.page, "private void RecordTaskMove("))
        apply = method(self.moves, "private TaskMoveResult Move(")
        self.assertLess(apply.index('Commit("task-edit.move"'), apply.index("TaskScopePlanner.MoveToScope("))
        self.assertLess(apply.index("IsCurrent(committed)"), apply.index('Commit("task-edit.undo-move"'))
        self.assertIn("EnsureFinishTask(", apply)
        self.assertIn("Tasks.Remove(created)", apply)
        self.assertIn("createdValues", apply)
        self.assertIn("created.Name", apply)
        self.assertIn("created.PostTaskAction", apply)
        self.assertIn("(created.Name, created.PostTaskAction) != createdValues", apply)
        self.assertIn("_host.Present(selection, across)", method(self.moves, "private bool Commit("))
        self.assertIn("RefreshChannelScopes()", self.host)
        self.assertIn("_dispatcher.HasThreadAccess", self.host)
        self.assertIn("Config.Rdp.Channels", self.host)
        self.assertNotIn("ChannelScopes", self.moves)

    def test_page_routes_and_drag_lifetime(self):
        xaml = ET.parse(APP / "Views/TasksPage.xaml")
        handlers = {value for element in xaml.iter() for value in element.attrib.values()}
        for handler in ("OnMoveUp", "OnMoveDown", "OnMoveToChannelClick", "OnTaskGripPointerPressed",
                        "OnSubtaskGripPointerPressed", "OnTasksPageKeyDown"):
            self.assertIn(handler, handlers)
            self.assertIn("void " + handler + "(", self.page)
        for action in ("ByOffset", "ToIndex", "AcrossScopes", "ReorderSubtask"):
            self.assertIn("LegacyTasks." + action + "(", self.page)
            self.assertIn("_vm.TaskMover." + action + "(actual,", self.legacy)
        self.assertNotIn("VM.TaskMover.", self.page)
        self.assertIn("ConditionalWeakTable<MoveSource, TaskMoveSource>", self.legacy)
        self.assertIn("ConditionalWeakTable<SubMoveSource, SubtaskMoveSource>", self.legacy)
        for prefix, release in (("Task", "OnTaskGripPointerReleased"), ("Subtask", "HandleSubtaskDragRelease")):
            press = method(self.page, "private void On" + prefix + "GripPointerPressed(")
            self.assertLess(press.index(".Capture("), press.index("CapturePointer("))
            self.assertIn("CurrentQueue(", method(self.page, "private void " + release + "("))
        sub = method(self.page, "private void HandleSubtaskDragRelease(")
        self.assertNotIn("parent.Subtasks[index]", sub)
        self.assertIn("TaskMoves.FindParent(LegacyTasks.Tasks, item)", self.page)
        self.assertIn("source.Siblings.SequenceEqual(", self.moves)
        self.assertIn("source.Revision == _host.TaskListRevision", self.moves)
        self.assertIn("VM.ChannelScopes.Contains(target)", self.page)
        self.assertIn("!target.IsMissing", self.page)

    def test_draft_undo_and_unloaded_page_guards(self):
        keyboard = method(self.page, "private void MoveEditingSubtask(")
        self.assertLess(keyboard.index("PrepareTaskMove()"), keyboard.index("MoveSubtaskWithUndo("))
        self.assertLess(keyboard.index("LibraryOwner is not null"), keyboard.index("MoveSubtaskWithUndo("))
        self.assertRegex(self.page, r"PrepareTaskMove\(\) => [^;]*CommitPendingFormEdits\(\)")
        undo = method(self.page, "private void UndoLastTaskEdit(")
        self.assertLess(undo.index("if (!FlushTaskToggles()) return;"), undo.index("_undoActions.TryUndo("))
        self.assertNotIn("EndSubtaskEdit(", undo)
        history = method(self.moves, "public bool TryUndo(")
        self.assertLess(history.index("if (!entry.Undo(correlation)) return false;"), history.index("_entries.RemoveAt("))
        self.assertIn("MaxUndoSteps = 20;", self.moves)
        self.assertIn(
            "private bool IsCurrentPage(long generation) =>\n"
            "        generation == _loadGeneration && _isPageLoaded;",
            self.page,
        )
        loaded = self.page[self.page.index("Loaded += (_, _) =>"):self.page.index("Unloaded += (_, _) =>")]
        self.assertLess(loaded.index("_loadGeneration++;"), loaded.index("_isPageLoaded = true;"))
        detach = method(self.page, "private void CommitAndDetachBeforeUnload(")
        self.assertLess(detach.index("_isPageLoaded = false;"), detach.index("_loadGeneration++;"))
        for name, control, callback in (
            ("OnViewModelConfigSaved", "SaveStatusText.Text", "OnViewModelConfigSaved();"),
            ("ShowToggleNotice", "ToggleNoticeBar.Message", "ShowToggleNotice(message, actionText, action);"),
            ("OnViewModelPropertyChanged", "SyncTaskSelection();", "OnViewModelPropertyChanged(sender, args);"),
        ):
            with self.subTest(method=name):
                body = method(self.page, "private void " + name + "(")
                dispatch = body.index("if (!DispatcherQueue.HasThreadAccess)")
                queued = body.index("if (generation == _loadGeneration) " + callback)
                guard = body.index("if (!IsCurrentPage(generation)) return;")
                self.assertLess(body.index("var generation = _loadGeneration;"), dispatch)
                self.assertLess(dispatch, queued)
                self.assertLess(queued, guard)
                self.assertLess(guard, body.index(control))

    def test_bottom_drop_contract_for_all_small_queues(self):
        # Independent index oracle for the visual drop line and the planner after removing the source.
        visual = method(self.page, "private void UpdateDropTarget(")
        self.assertLess(visual.index("ClampInsertIndex("), visual.index("_dropTarget ="))
        index = method(self.moves, "public TaskMoveResult ToIndex(")
        self.assertLess(index.index("!ReferenceEquals(t, source.Task)"), index.index("ClampInsertIndex(rest, targetIndex)"))
        for count in range(1, 21):
            for finish in (False, True):
                for start in range(count):
                    for gap in range(count + int(finish) + 1):
                        original = list(range(count)) + (["finish"] if finish else [])
                        before = min(gap, count)
                        target = before - int(before > start)
                        rows = original.copy()
                        rows.pop(start)
                        rows.insert(min(target, count - 1), start)
                        self.assertEqual(rows[-1] == "finish", finish)
                        self.assertEqual([row for row in rows if row != start], [row for row in original if row != start])
                        self.assertEqual(rows.index(start), len([row for row in original[:gap] if row not in (start, "finish")]))


if __name__ == "__main__":
    unittest.main()
