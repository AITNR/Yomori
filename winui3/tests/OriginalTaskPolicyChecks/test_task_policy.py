"""Offline source and XAML contracts for T07. Does not launch a Host or execute a task."""
from pathlib import Path
import re
import sys
import unittest
from xml.etree import ElementTree

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
VM = APP / 'ViewModels'
VIEWS = APP / 'Views'
WIN = SRC / 'Yomori.Infrastructure.Windows'
XNAME = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'


def ordered(text, *tokens):
    pos = 0
    for token in tokens:
        found = text.find(token, pos)
        if found < 0:
            raise AssertionError(f'Expected {token!r} after position {pos}')
        pos = found + len(token)


class PolicyChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.library = read_csharp(VIEWS / 'TaskWorkspacePage.Library.cs')
        cls.ui = read_csharp(VIEWS / 'TaskWorkspacePage.TaskPolicy.cs')
        cls.draft = read_csharp(VIEWS / 'TaskWorkspacePage.TaskPolicyDraft.cs')
        cls.form = read_csharp(VIEWS / 'TaskEditorControl.xaml.cs')
        cls.model = read_csharp(VM / 'HostPageModels.Tasks.TaskPolicy.cs')
        cls.flow = read_csharp(VM / 'TaskPolicyFlow.cs')
        cls.page = method(cls.ui, 'ReviewTaskPolicyAsync')
        cls.bind = method(cls.flow, 'Bind')
        cls.build = method(cls.flow, 'Build')
        cls.view = ElementTree.parse(VIEWS / 'TaskEditorControl.xaml')
        cls.boxes = {node.get(XNAME): node for node in cls.view.iter() if node.get(XNAME)}
        cls.steps = read_csharp(WIN / 'StepEdits.cs')
        cls.edits = read_csharp(WIN / 'CalendarEdits.cs')
        cls.execution = read_csharp(WIN / 'LocalCalendar.cs')

    def test_overview_is_live_and_separate_from_step_permissions(self):
        ordered(method(self.library, 'ShowOverview'), 'AddTaskPolicy(host)', 'AddStepPermissions(host)', 'Card(host')
        self.assertIn('ReviewTaskPolicyAsync', method(self.ui, 'AddTaskPolicy'))
        for forbidden in ('TaskLibrarySession', 'CalendarEditor', 'TaskEditorControl', 'MainViewModel', 'grant-replay', 'grant-arguments'):
            self.assertNotIn(forbidden, self.model + self.flow)
        self.assertNotIn('_form.LibraryEnvironment', self.page)
        ordered(self.page, 'LibraryDraft', 'ReferenceEquals(library, _library)', 'ReferenceEquals(Draft, draft)',
                'VM.IsCurrentEditor(calendar)', 'queues.SelectedIndex = -1', 'Tag: string key', 'policies.ReviewPolicyAsync')

    def test_numbers_use_host_limits_and_no_implicit_rounding(self):
        for box, field, low, high in [('TimeoutBox', 'TimeoutMinutes', 0, 10080), ('StallSecondsBox', 'PreviewStallSeconds', 60, 3600)]:
            element = self.boxes[box]
            self.assertEqual([element.get('Minimum'), element.get('Maximum')], [str(low), str(high)])
            self.assertEqual(element.get('ValidationMode'), 'Disabled')
            self.assertIn(f'TryPolicyNumber({box}, {low}, {high},', method(self.form, 'CommitPendingFormEdits'))
            self.assertIn(f'draft.{field} is < {low} or > {high}', self.draft)
        self.assertIn('int.TryParse', method(self.form, 'TryPolicyNumber'))
        self.assertNotIn('Round(', method(self.form, 'OnTimeoutChanged'))
        self.assertIn('task.TimeoutMinutes is < 0 or > 10080', self.execution)
        self.assertIn('当前通道队列', self.form)
        self.assertIn('其他通道继续执行', self.form)

    def test_all_save_paths_check_the_same_proposal(self):
        for method_name in ('SaveLibraryAsync', 'LeaveLibraryAsync'):
            self.assertIn('await PersistDraftAsync()', method(self.library, method_name))
        ordered(method(self.library, 'PersistDraftAsync'), 'ConfirmDraftPolicyAsync', 'generation != _loadGeneration',
                '!ReferenceEquals(library, _library)', '!CanEditLibrary', 'await VM.SaveTaskAsync(_library)')
        ordered(method(self.draft, 'ConfirmDraftPolicyAsync'), 'var reviewed = JsonSerializer.Serialize(draft)',
                'ContentDialogButton.Close', 'await DialogHelper.ShowAsync', '!ReferenceEquals(draft, Draft)',
                '!_form.CommitLibraryFields()', 'JsonSerializer.Serialize(draft) != reviewed', 'draft.PreviewStallForceStop = false')
        self.assertNotIn('TaskWriteAsync', self.draft)
        writer = read_csharp(WIN / 'CalendarTaskEditor.cs')
        for grant in ('_grants', '_replays', '_gameGrants', '_stallGrants'):
            self.assertIn(grant + '.Clear()', writer)
        self.assertIn('清除旧的参数、回放、退出清理及静止强停授权', self.library)

    def test_command_vocabulary_reaches_the_same_host_handlers(self):
        journal = read_csharp(VM / 'HostSession.Commands.cs')
        host = read_csharp(SRC / 'Yomori.Host' / 'HostState.cs')
        for command in ('task-game', 'task-picture', 'task-stall', 'wait-mode', 'wait-keep-game', 'replace-monitor',
                        'replace-monitor-keep', 'remove-watchdog'):
            with self.subTest(command=command):
                for source in (journal, host, self.steps, self.edits, self.build, self.model):
                    self.assertIn('"' + command + '"', source)
        for name in ('confirm-owned-game', 'confirm-task-stall', 'replace-force-stop', 'confirm-remove'):
            self.assertIn(name, self.build)
            self.assertIn(name, self.steps + self.edits)

    def test_wait_conversion_and_keep_matrix(self):
        labels = re.search(r'convert \? \(keep \? "([^"]+)" : "([^"]+)"\) : \(keep \? "([^"]+)" : "([^"]+)"\)', self.build)
        self.assertIsNotNone(labels)
        self.assertEqual(labels.groups(), ('replace-monitor-keep', 'replace-monitor', 'wait-keep-game', 'wait-mode'))
        self.assertIn('mode == "direct_process" && task.CloseGameOnScriptExit', self.build)
        self.assertIn('"fire_and_continue" => convert || value != null', self.build)
        self.assertIn('mode != "direct_process" && task.Children?.Any(c => c.Enabled)', self.build)
        self.assertIn('value.Length > 100 || value.Any(char.IsControl)', self.build)
        self.assertIn('替换并保留游戏', self.page)
        self.assertIn('不会结束已脱离的脚本', self.page)
        self.assertIn('parent.WindowProcessKeyword = null', self.steps)
        self.assertIn('parent.CloseGameOnScriptExit = false', self.steps)

    def test_game_choice_is_owned_and_scoped(self):
        ordered(self.model, '"read-task-paths"', '"scripts"', 'await BindAsync()', 'await choose(preview)',
                'await confirm(choice, preview)', 'await ProgramsAsync()', 'await BindAsync() != binding', 'await TaskWriteAsync(')
        for token in ('view.CanRunLocal', 'policy.AgentEnabled', 'CleanupGeneration.Length: > 0', 'CleanupTarget.Length: > 0',
                      'Readiness: "ready"', 'paths.Changed', 'paths.Program ?? task.Executable'):
            self.assertIn(token, self.bind)
        self.assertIn('programs.Contains(value, StringComparer.Ordinal)', self.build)
        self.assertIn('!string.Equals(value, binding.Script, StringComparison.OrdinalIgnoreCase)', self.build)
        self.assertIn('仅授权', self.page)
        self.assertIn('本次脚本作业中路径匹配', self.page)

    def test_picture_removal_and_stall_authorization_are_distinct(self):
        toggles = [n for n in self.view.iter() if 'PreviewStallForceStop' in n.get('IsOn', '')]
        self.assertEqual(len(toggles), 1)
        self.assertEqual(toggles[0].get('IsEnabled'), 'False')
        self.assertIn('Mode=OneWay', toggles[0].get('IsOn'))
        self.assertIn('task.PictureForceStop ? "replace-force-stop" : null', self.build)
        self.assertIn('移除强停并保存', self.page)
        self.assertIn('确认授权强停', self.page)
        for token in ('task.CloseGameOnScriptExit', 'c.Kind == "gui_click"', 's.Mode == "embedded"', 's.BackgroundPicture',
                      'PictureFresh: true', 'surface.Instance == Guid.Empty', 'surface.Observation == Guid.Empty'):
            self.assertIn(token, self.bind)
        for token in ('Instance: binding?.Instance', 'Binding: binding?.Observation', 'CleanupGeneration: binding?.Generation',
                      'choice.Seconds is >= 60 and <= 3600'):
            self.assertIn(token, self.build)

    def test_revalidate_then_send_once_and_check_receipt(self):
        self.assertEqual(self.model.count('await TaskWriteAsync('), 1)
        ordered(self.model, 'await choose(preview)', 'TaskPolicyFlow.Build', 'await confirm(choice, preview)', 'Check();',
                'await _session.RefreshAsync', 'await BindAsync() != binding', 'Check();', 'await TaskWriteAsync(',
                'reply.ObjectId != task.Id', 'basis.Revision + (unchanged ? 0 : 1)', 'task.Version + (unchanged ? 0 : 1)',
                '!Applied(item.Task, command)', '"read-task-paths"', 'after.Position.Epoch != basis.Epoch',
                'TaskPolicyFlow.Bind(after, updated, selection, paths.Paths) != binding', 'return TaskPolicyResult.Granted')
        self.check_policy_failure_paths(self.model, self.page)
        self.assertIn('review.IsCancellationRequested', self.model)
        self.assertIn('_session.InteractionGeneration != interaction', self.model)
        self.assertIn('结果待核实', self.page)

    def check_policy_failure_paths(self, model, page):
        # An uncertain write returns normally. Only escaping exceptions reach the dialog catch.
        model = ' '.join(model.split())
        self.assertIn(
            'return TaskPolicyResult.Granted; } catch (Exception error) { '
            'if (!review.IsCancellationRequested && '
            'error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true } && '
            'TaskOnline && _session.InteractionGeneration == interaction && Current?.Position.Epoch == basis.Epoch) '
            'FailureLog.Write("tasks.review-policy", level: FailureLog.Level.Warning, localOnly: true, coalesce: true); '
            'return TaskPolicyResult.Unknown; }', model)
        self.assertEqual(model.count('FailureLog.Write('), 1)
        self.assertNotIn('"tasks.review-policy"', page)
        self.assertEqual(page.count('"tasks.review-policy-dialog"'), 1)
        result = page.split('await policies.ReviewPolicyAsync(', 1)[-1].split('catch (', 1)[0]
        self.assertNotIn('FailureLog.', result)
        self.assertNotIn('throw ', result)
        ordered(result, 'result == TaskPolicyResult.Cancelled) return;', 'result == TaskPolicyResult.Unknown)',
                'Inform("操作结果待核实"')
        self.assertIn('catch (Exception error) { if (SamePage()) { '
                      'if (error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true }) '
                      'FailureLog.Write("tasks.review-policy-dialog",', page)

    def test_policy_failure_paths_reject_mutations(self):
        cases = [
            ('model', '!review.IsCancellationRequested &&', ''),
            ('model', 'TaskOnline &&', ''),
            ('model', 'error is not OperationCanceledException', 'error is OperationCanceledException'),
            ('model', '"tasks.review-policy", level:', '"tasks.review-policy", error, level:'),
            ('model', 'coalesce: true', 'coalesce: false'),
            ('model', 'return TaskPolicyResult.Unknown;', 'throw new InvalidOperationException();'),
            ('page', 'result == TaskPolicyResult.Unknown)', 'result == TaskPolicyResult.Unknown) FailureLog.Write("duplicate");'),
            ('page', 'if (error is not OperationCanceledException', 'if (error is OperationCanceledException'),
        ]
        for layer, old, new in cases:
            with self.subTest(layer=layer, old=old):
                model, page = self.model, self.page
                self.assertIn(old, model if layer == 'model' else page)
                if layer == 'model':
                    model = model.replace(old, new)
                else:
                    page = page.replace(old, new)
                with self.assertRaises(AssertionError):
                    self.check_policy_failure_paths(model, page)


if __name__ == '__main__':
    unittest.main()
