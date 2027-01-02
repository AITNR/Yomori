"""Positive and negative P0 fixtures. Mutations never touch the project files."""
import unittest
from unittest.mock import patch

import baseline as p0


class OriginalBehaviorBaseline(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.doc = p0.MANIFEST.read_text(encoding='utf-8')
        cls.index = p0.load_index()

    def test_live_tree_and_fixed_index_without_git(self):
        with patch.object(p0.subprocess, 'check_output', side_effect=AssertionError('unexpected Git')):
            self.assertEqual(p0.verify(self.doc, p0.load_index()), (68, 60, 139))

    def test_corrupt_index(self):
        with patch.object(p0.Path, 'read_text', return_value='{}'):
            with self.assertRaisesRegex(ValueError, 'digest'):
                p0.load_index()

    def test_missing_and_duplicate_scenarios(self):
        row = next(line for line in self.doc.splitlines() if line.startswith('| T08 |'))
        with self.assertRaisesRegex(ValueError, 'scenario coverage'):
            p0.verify(self.doc.replace(row, ''), self.index)
        with self.assertRaisesRegex(ValueError, 'duplicate row'):
            p0.verify(self.doc + '\n' + row, self.index)

    def test_incorrect_trial_anchor(self):
        self.reject_edit('WorkspaceWindow.cs#ShowRunAsync', 'WorkspaceWindow.cs#Other', 'old trace')

    def test_duplicate_command_and_omitted_command(self):
        self.reject_edit('start@R02', 'start@R02 start@R02', 'duplicate command')
        self.reject_edit('stop@R04 stop-script@R04', 'stop@R04', 'dispatch mismatch')

    def test_resource_and_owner_are_mandatory(self):
        self.reject_edit('| tray win |', '| absent win |', 'unresolved resources')
        self.reject_edit('WorkspaceTray.cs#Run | - |', 'WorkspaceTray.cs#Run,Dispose | - |', 'need one owner')

    def test_unreviewed_gap_cannot_be_marked_as_covered(self):
        self.reject_edit('| 缺口 |', '| 可查 |', 'unreviewed gap')

    def test_disconnected_command_scenario(self):
        self.reject_edit('stop-script@R04', 'stop-script@N01', 'bad command trace')

    def test_real_navigation_target_changed(self):
        self.reject_source(p0.WINDOW + '.cs', 'typeof(Views.LogsPage)', 'typeof(Views.StatsPage)', 'navigation')

    def test_command_added_to_early_branch(self):
        self.reject_source(p0.HOST + '.Channels.cs', '"channels-inspect"',
                           '"extra-test-command" or "channels-inspect"', 'dispatch mismatch')

    def test_comment_and_call_do_not_count_as_declaration(self):
        self.assertNotIn('Old', p0.declarations('// public void Old()\n   Old();\n/* private void Old() */'))
        self.reject_source(p0.WINDOW + '.cs', 'void OnRootKeyDown(', 'void MissingHandler(', 'missing current')

    def test_maintenance_resume_is_not_task_resume(self):
        self.reject_source('Yomori.App/ViewModels/HostPageModels.ShellCommands.cs',
                           'ShellControlAsync("resume-run", null)', 'ShellControlAsync("resume", null)',
                           'wrong task control')

    def test_old_trial_commands_and_navigation_are_pinned(self):
        self.assertEqual(len(self.index['commands']), 115)
        self.assertEqual(len(self.index['files']), 72)
        self.assertEqual(len(self.index['navigation']['targets']), 9)
        trial = self.index['files']['Yomori.App/Views/WorkspaceWindow.Graphics.cs']
        self.assertTrue({'surface-invite', 'decline-invite'} <= set(trial['trialLiterals']))

    def test_ambient_write_command_cannot_become_read_only(self):
        self.reject_source(p0.SESSION, '"health" or "snapshot"',
                           '"start" or "health" or "snapshot"', 'wrong session route ReadOnly')

    def test_dedicated_exit_path_cannot_disappear(self):
        self.reject_source('Yomori.App/ViewModels/HostSession.Shutdown.cs', '"prepare-shutdown"',
                           '"unrecognized"', 'missing special command')

    def test_misreported_command_delta(self):
        self.reject_edit('- Added | adaptation-check', '- Added | health', 'baseline command delta')

    def reject_edit(self, before, after, reason):
        self.assertTrue(before in self.doc, before)
        with self.assertRaisesRegex(ValueError, reason):
            p0.verify(self.doc.replace(before, after, 1), self.index)

    def reject_source(self, path, before, after, reason):
        original = p0.current(path)
        self.assertTrue(before in original, path)
        changed = original.replace(before, after, 1)
        with self.assertRaisesRegex(ValueError, reason):
            p0.verify(self.doc, self.index, lambda name: changed if name == path else p0.current(name))


if __name__ == '__main__':
    unittest.main()
