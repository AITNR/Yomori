"""Offline source and mutation checks. No app launch, workspace data or network."""
from pathlib import Path
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
VIEWS = APP / 'Views'
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)


def ordered(text, *tokens):
    start = 0
    for token in tokens:
        pos = text.find(token, start)
        if pos < 0:
            raise AssertionError(f'Missing or out of order: {token}')
        start = pos + len(token)


def check_source(code):
    ordered(method(code, 'CurrentSlotForEdit'),
            '!IsLoaded || _loadGeneration != source.Generation || !ReferenceEquals(_editor, source.Editor)',
            'Editable && source.Editor.Document.Revision == source.Revision && _day == source.Day',
            'RuleKey == source.Rule && source.Editor.SourceKey(source.Rule) == source.Origin',
            '_slotIndex == source.Index', 'slots.ElementAtOrDefault(source.Index)',
            'slot.Id == source.Id && slot.Time == source.Time && slots.Count(s => Ids.Equals(s.Id, source.Id)) == 1',
            'return slot;', 'return null;')


def check_move(code):
    move = method(code, 'MoveSlotAsync')
    ordered(move, 'CurrentSlotForEdit(source) is null', 'source.Rule != source.Origin',
            'await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || CurrentSlotForEdit(source) is null',
            'var to = source.Index + delta;', 'source.Editor.TryEdit(source.Rule, list =>',
            'if (to < 0 || to >= list.Count || list[source.Index].Id != source.Id) return false;',
            'var moving = list[source.Index]; list.RemoveAt(source.Index); list.Insert(to, moving); return true;',
            '_slotIndex = to;', 'Render();', 'RestoreSelectorFocus(focus);')
    if move.count('.TryEdit(') != 1 or 'Guid.NewGuid' in move or 'list.Clear()' in move:
        raise AssertionError('Moving preserves identity and edits one rule once')


def check_copy(code):
    copy = method(code, 'CopySlotAsync')
    ordered(copy, 'CurrentSlotForEdit(source) is null', 'await ChooseSlotCopyAsync(source)',
            'target is null || CurrentSlotForEdit(source) is not { } original',
            '!TryParseRoute(RouteForRule(target.Rule)', 'scope == PlanScope.Date && day < Today',
            'target.Rule != source.Rule && Dirty', 'source.Editor.IsInherited(target.Rule) != target.Inherited',
            'return;', 'var copy = original.Copy();', 'copy.Id = Guid.NewGuid().ToString("N");',
            'copy.Time = target.Time;', 'source.Editor.TryEdit(target.Rule, list =>',
            'if (target.Inherited && target.Rule != source.Rule) list.Clear();',
            'if (list.Any(s => s.Time == copy.Time)) return false;', 'list.Add(copy); return true;',
            'if (target.Rule != source.Rule)', '_scope = scope;', '_day = day;',
            '_slotIndex = CurrentSlots().FindIndex(s => s.Id == copy.Id);', 'Render();', 'RestoreSelectorFocus(focus);')
    if copy.count('.TryEdit(') != 1 or copy.count('list.Clear()') != 1 or 'list.Remove' in copy or 'Queues =' in copy:
        raise AssertionError('Never clear the source, discard queues, or split a copy into two undo steps')


def check_confirmation(code):
    form = method(code, 'ChooseSlotCopyAsync')
    ordered(form, 'dialog.DefaultButton = ContentDialogButton.Close;', 'rule.SelectionChanged', 'date.DateChanged',
            'trigger.SelectionChanged', 'clock.TimeChanged',
            'await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary ? choice : null;',
            'dialog.IsPrimaryButtonEnabled = false;', 'choice = null;', '0 => "daily"',
            '>= 1 and <= 7 => "w" + (rule.SelectedIndex - 1)', 'DateOnly.FromDateTime(value.Date) >= Today',
            'DailyCalendar.Key(DateOnly.FromDateTime(value.Date))', '_ => null', 'if (key is null)',
            'if (trigger.SelectedIndex is not (0 or 1))', 'key != source.Rule && source.Editor.IsDirty',
            'source.Editor.IsInherited(key)', 'source.Editor.Slots(key)',
            'trigger.SelectedIndex == 0 ? clock.Time.ToString', ' : null;',
            'if (inherited && key != source.Rule)', '只保留此次复制的时段',
            'else if (slots.Any(s => s.Time == time))', 'return;', 'else if (inherited)', '保留当前全部时段',
            'key != "daily" && slots.Count == 0', '休息日', 'choice = new SlotCopyTarget(key, time, inherited);',
            'dialog.IsPrimaryButtonEnabled = true;')


class SlotEditingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.code = read_csharp(VIEWS / 'DailyOrchestrationPage.SlotEditing.cs')
        cls.page = read_csharp(VIEWS / 'DailyOrchestrationPage.xaml.cs')
        cls.editor = read_csharp(APP / 'Services/CalendarEditor.cs')

    def test_visible_actions_on_real_strip(self):
        tree = ET.parse(VIEWS / 'DailyOrchestrationPage.xaml')
        strip, = [node for node in tree.iter() if 'SlotStrip' in node.attrib.values()]
        self.assertEqual(strip.get('Orientation'), 'Horizontal')
        plan = read_csharp(VIEWS / 'DailyOrchestrationPage.Plan.cs')
        bar = method(plan, 'RenderPlanBar')
        self.assertEqual(bar.count('RenderSlotActions(slots);'), 1)
        ordered(bar, 'SlotStrip.Children.Clear()', 'SlotStrip.Children.Add(button);', 'RenderSlotActions(slots);')
        ordered(method(self.code, 'RenderSlotActions'), 'slots.ElementAtOrDefault(_slotIndex) is not { } slot',
                'new SlotSource(_editor, _loadGeneration, _document.Revision, _day, RuleKey',
                '_editor.SourceKey(RuleKey), _slotIndex, slot.Id, slot.Time',
                '"BoardSlotMoveUp"', '_slotIndex > 0', 'MoveSlotAsync(source, -1)',
                '"BoardSlotMoveDown"', '_slotIndex + 1 < slots.Count', 'MoveSlotAsync(source, 1)',
                '"BoardSlotCopy"', 'CopySlotAsync(source)', 'available && Editable', 'SetName(button, name)',
                'SetAutomationId(button, id)', 'await WithDialog(action)', 'SlotStrip.Children.Add(button);')

    def test_editable_source_and_stale_selection(self):
        check_source(self.code)
        ordered(self.page, 'bool Editable => _ready && !History && !_conflict && VM.CanEdit', 'VM.IsCurrentEditor(_editor)')

    def test_same_rule_reorder(self):
        check_move(self.code)

    def test_copy_identity_and_explicit_override(self):
        check_copy(self.code)
        model = read_csharp(APP / 'Models/CalendarPlan.cs')
        ordered(model, 'CalendarSlot Copy()', 'Id = Id', 'Time = Time', 'Queues =', 'Select(item => item.Copy())',
                'CalendarQueue Copy()', 'ChannelId = ChannelId', 'Enabled = Enabled', 'Finish = Finish', 'Entries =',
                'Select(item => item.Copy())', 'CalendarEntry Copy()', 'TaskId = TaskId', 'Enabled = Enabled',
                'WaitSeconds = WaitSeconds', 'WaitTiming = WaitTiming')

    def test_day_week_daily_manual_clock_and_rest_confirmation(self):
        check_confirmation(self.code)

    def test_single_undo_before_or_after_save(self):
        self.assertEqual(self.code.count('.TryEdit('), 2)
        for forbidden in ('SaveAsync(', 'SaveCalendarAsync(', 'ReadCurrent(', 'SwitchTo(', '.Edit(', '.Update(',
                          '.Restore(', 'StartCalendar', 'SendAsync(', '.Save('):
            self.assertNotIn(forbidden, self.code)
        ordered(method(self.editor, 'TryEdit'), 'var working = Slots(rule.Key);', 'if (!change(working)) return false;',
                'var before = _document.Copy();', 'NormalizeSlots(working, rule.Key)', 'RecordUndo(rule.Key, before);')
        self.assertIn('const int UndoLimit = 20;', self.editor)
        ordered(method(self.editor, 'RecordUndo'), 'before.Copy()', '_undo.Count > UndoLimit', '_undo.RemoveAt(0)')
        ordered(method(self.editor, 'Undo'), 'entry.Snapshot.Copy()', 'restored.Runs = current.Runs;',
                'restored.Library = current.Library;', 'restored.CalendarMode = current.CalendarMode;', '_document = restored;')
        channels = read_csharp(VIEWS / 'DailyOrchestrationPage.Channels.cs')
        ordered(method(channels, 'UndoAsync'), 'if (!_editor.CanUndo)', 'VM.UndoSavedAsync', '_editor.Undo()')
        host = read_csharp(SRC / 'Yomori.Infrastructure.Windows/CalendarTaskEditor.cs')
        ordered(method(host, 'ApplyTaskEdit'), 'revision != command.Revision', 'case "rules":', 'ValidateEditorRules',
                'Persist(rules, revision);', 'undo.Steps.Add(', 'undo.Steps.Count > 20', 'undo.Steps.RemoveAt(0)')

    def test_conflict_keeps_draft(self):
        ordered(method(self.page, 'SaveAsync'), 'await VM.SaveCalendarAsync(_editor)', 'catch (Exception error)',
                'if (conflict) _conflict = true;', '_document = _editor.Document;', 'Render();')
        ordered(method(self.editor, 'AcceptSaved'), 'saved.Revision != revision', 'revision != submitted.Revision + 1',
                '!SameRules(saved, submitted)', 'throw new InvalidOperationException', 'AdoptSynced(saved)')

    def test_regressions_are_detected(self):
        for check, token, replacement in (
            (check_source, 'source.Editor.Document.Revision == source.Revision', 'true'),
            (check_source, '_loadGeneration != source.Generation', 'false'),
            (check_source, 'slot.Id == source.Id', 'true'),
            (check_move, 'to >= list.Count', 'to > list.Count'),
            (check_move, 'list.Insert(to, moving);', 'list.Add(moving);'),
            (check_move, 'CurrentSlotForEdit(source) is null) return;', 'false) return;'),
            (check_copy, 'target.Inherited && target.Rule != source.Rule', 'target.Inherited'),
            (check_copy, 'list.Clear();', ''),
            (check_copy, 'copy.Id = Guid.NewGuid().ToString("N");', ''),
            (check_copy, 'list.Add(copy);', 'list.RemoveAt(0); list.Add(copy);'),
            (check_copy, 'target.Rule != source.Rule && Dirty', 'false'),
            (check_copy, 'scope == PlanScope.Date && day < Today', 'false'),
            (check_copy, 'CurrentSlotForEdit(source) is not { } original', 'false'),
            (check_confirmation, 'ContentDialogResult.Primary ? choice : null', 'ContentDialogResult.None ? choice : null'),
            (check_confirmation, 'inherited && key != source.Rule', 'inherited'),
            (check_confirmation, 'slots.Any(s => s.Time == time)', 'false'),
        ):
            with self.subTest(token=token):
                self.assertIn(token, self.code)
                with self.assertRaises(AssertionError):
                    check(self.code.replace(token, replacement))


if __name__ == '__main__':
    unittest.main()
