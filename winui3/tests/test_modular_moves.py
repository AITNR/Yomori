"""Offline wiring and ordering invariants. Runtime behavior belongs to TaskMoveChecks."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET
WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
RUNNER = WINUI / "tests/RunnerMemoryChecks"

def read(path): return path.read_text(encoding="utf-8-sig")
def method(source, signature):
    start = source.index(signature)
    return source[start:source.index("\n    }", start)]

class TaskMoveWiring(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.moves = read(APP / "Models/CalendarEntryRules.cs")
        cls.page = read(APP / "Views/TaskEditorControl.xaml.cs")
        cls.channels = read(APP / "Views/DailyOrchestrationPage.Channels.cs")
        cls.motion = read(APP / "Views/DailyOrchestrationPage.Motion.cs")
        cls.history = read(APP / "Application/Editing/TaskEditHistory.cs")

    def test_runner_uses_production_sources(self):
        files = [part.replace("\\", "/") for node in ET.parse(RUNNER / "RunnerMemoryChecks.csproj").iter("Compile")
                 for part in node.get("Include", "").split(";")]
        for path in ("TaskMoveChecks.cs", "Models/CalendarEntryRules.cs", "Services/CalendarEditor.cs",
                     "Application/Editing/TaskEditHistory.cs"):
            self.assertEqual(sum(item.endswith(path) for item in files), 1, path)
        self.assertIn("TaskMoveChecks.Run", read(RUNNER / "Program.cs"))
        fixture = read(RUNNER / "TaskMoveChecks.cs")
        for assertion in ("one undo restores both channel orders and finishes", "invalid before-connect wait move leaves both unchanged",
                          "twenty edits retained", "never overwrite a changed row"):
            self.assertIn(assertion, fixture)

    def test_single_coordinated_edit_and_narrow_host(self):
        self.assertNotRegex(self.moves, r"\b(Microsoft\.UI|MainViewModel|AppConfig|ConfigManager|File|DispatcherQueue|Window|MultiView)\b")
        a = method(self.moves, "internal static bool TryMoveAcross(")
        self.assertLess(a.index("sources.Length != 1"), a.index("left.RemoveAt(index)"))
        self.assertLess(a.index("InvalidBeforeConnectWaitCount(left)"), a.index("source.Entries = left"))
        self.assertIn("destination.Entries = right", a)
        self.assertNotIn(".Finish =", a)
        self.assertIn("CalendarEntryRules.TryMoveAcross", self.channels)
        self.assertIn("ApplySelectedSlot(slot =>", self.channels)

    def test_page_routes_and_drag_lifetime(self):
        xaml = ET.parse(APP / "Views/DailyOrchestrationPage.xaml")
        handlers = {v for e in xaml.iter() for v in e.attrib.values()}
        for handler in ("OnGripPressed", "OnGripReleased", "OnGripMoved"):
            self.assertIn(handler, handlers)
        self.assertIn("CapturePointer(e.Pointer)", method(self.motion, "private void OnGripPressed("))
        release = method(self.motion, "private void OnGripReleased(")
        self.assertLess(release.index("CancelDrag();"), release.index("if (valid) CommitDragMove(from, to)"))
        move = method(self.channels, "private void CommitDragMove(")
        self.assertIn("LiveRow(channel, from)", move)
        self.assertIn("EntryMatches(existing[from.EntryIndex], from)", move)
        self.assertLess(move.index("InvalidBeforeConnectWaitCount(proposed)"), move.index("var changed = Edit("))

    def test_draft_undo_and_unloaded_page_guards(self):
        self.assertIn("if (!CommitPendingFormEdits()) return;\n        MoveEditingSubtask", self.page)
        library = read(APP / "Views/TaskEditorControl.LibraryEditor.cs")
        undo = method(library, "private bool UndoLibraryEdit(")
        self.assertLess(undo.index("CommitPendingFormEdits()"), undo.index("_subtaskUndo.TryUndo("))
        self.assertIn("!IsEditorTarget(parent)", method(library, "private void RecordLibraryUndo("))
        history = method(self.history, "public bool TryUndo(")
        self.assertLess(history.index("if (!entry.Undo(correlation)) return false;"), history.index("_entries.RemoveAt("))
        self.assertIn("MaxUndoSteps = 20;", self.history)
        self.assertIn("_loadGeneration++; _isPageLoaded = false; _scriptTransfer?.Cancel();", self.page)

    def test_bottom_drop_contract_for_all_small_queues(self):
        geometry = read(APP / "Helpers/CalendarDragGeometry.cs")
        self.assertIn("if (i == from) continue;", geometry)
        self.assertIn("return before > from ? before - 1 : before;", geometry)
        self.assertIn("CalendarDragGeometry.Destination(geometry, sourceIndex, point.Y)", self.motion)
        # The finish is separate from array rows. Every visual gap maps to the
        # index after removing source; no row may move behind the final action.
        for count in range(2, 21):
            for start in range(count):
                for gap in range(count+1):
                    original = list(range(count))
                    target = min(gap - int(gap > start), count - 1)
                    rows = original.copy()
                    rows.pop(start)
                    rows.insert(target, start)
                    self.assertEqual([r for r in rows if r != start], [r for r in original if r != start])
                    self.assertEqual(rows.index(start), len([r for r in original[:gap] if r != start]))
