"""Offline fixtures for the package drivers. No desktop, network, package, or Host is launched."""
from contextlib import ExitStack
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_workspace_rollback as rollback
import check_workspace_ui as ui


class DriverTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def test_hosted_guard_precedes_all_ui(self):
        with patch.dict(os.environ, {}, clear=True), patch('subprocess.Popen') as launch:
            with self.assertRaises(SystemExit):
                ui.check_default_launch(self.root)
            with self.assertRaises(SystemExit):
                ui.exercise(self.root)
            with self.assertRaises(SystemExit):
                rollback.verify(self.root)
            launch.assert_not_called()

    def test_reject_token_and_wrong_branch(self):
        for key, value in [('GH_TOKEN', 'fixture'), ('GITHUB_REF_NAME', 'main'), ('RUNNER_ENVIRONMENT', 'local')]:
            env = dict(GITHUB_ACTIONS='true', GITHUB_REF_NAME='codex/host-split-test', RUNNER_ENVIRONMENT='github-hosted')
            env[key] = value
            with patch.dict(os.environ, env, clear=True), self.assertRaises(SystemExit):
                ui.hosted_scratch()

    def test_original_only_binary_and_contract(self):
        types = {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'}
        self.assertEqual(rollback.package_role(types, 'x', 'x'), 'compatible')
        self.assertEqual(rollback.package_role(types | {'WorkspaceWindow'}, 'x', 'x'), 'upgrade-only')
        self.assertEqual(rollback.package_role(types, 'old', 'new'), 'incompatible')
        for missing in types:
            self.assertEqual(rollback.package_role(types - {missing}, 'x', 'x'), 'incompatible')

    def test_source_and_success_ancestor_selection(self):
        run = dict(head_branch='test', workflow_id=1, head_repository={'id': 3}, repository={'id': 3},
                   run_number=8, head_sha='now', event='push', conclusion='success')
        old = dict(run, run_number=7, head_sha='legacy')
        previous = dict(run, run_number=6, head_sha='compatible')
        bad = [dict(previous, **change) for change in (dict(conclusion='failure'), dict(event='pull_request'),
               dict(head_branch='other'), dict(head_repository={'id': 2}), dict(workflow_id=9), dict(run_number=8))]
        with patch.object(rollback, 'api', return_value={'status': 'ahead'}) as api, patch.object(
                rollback, 'source_contract', side_effect=lambda sha: (sha == 'legacy', ('v1',))):
            choose = lambda rows: rollback.select_predecessor(run, rows, lambda _: 'package', ('v1',))
            self.assertIsNone(choose(bad))
            api.assert_not_called()
            self.assertEqual(choose([old])[0], 'upgrade-source')
            self.assertEqual(choose([old, previous])[1], previous)
            api.return_value = {'status': 'diverged'}
            self.assertIsNone(choose([old, previous]))

    def test_legacy_only_blocks_cold_and_runs_both_upgrades(self):
        env = dict(GITHUB_RUN_ID='1', GITHUB_SHA='head')
        (self.root / 'eligibility.json').write_text(json.dumps(dict(head='head', run=1, role='upgrade-source', contract=['x']*4)))
        (self.root / 'upgrade-source').mkdir()
        types = {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'}
        with patch.dict(os.environ, env), patch.object(ui, 'hosted_scratch', return_value=self.root), patch.object(
                rollback, 'unpack', side_effect=lambda path: (path, None, {path: 1})), patch.object(
                rollback, 'package_types', side_effect=[types, {'WorkspaceWindow'}]), patch.object(
                rollback, 'exercise') as exercise, patch.object(rollback, 'portable_faults') as faults:
            self.assertEqual(rollback.verify(self.root), 2)
            self.assertEqual([c.args[-1] for c in exercise.call_args_list], [False, True])
            self.assertTrue(all(c.kwargs['upgrade_only'] for c in exercise.call_args_list))
            faults.assert_not_called()
            (self.root / 'previous').mkdir()
            with self.assertRaises(AssertionError):
                rollback.rollback_available(self.root)

    def test_lock_and_unresolved_operation_stop_cold(self):
        data = self.root / 'HostWorkspaces' / uuid.uuid4().hex
        (data / 'operations').mkdir(parents=True)
        with self.assertRaises(FileNotFoundError):
            rollback.require_cold(data)
        (data / '.host.lock').touch()
        rollback.require_cold(data)
        with patch.object(Path, 'open', side_effect=PermissionError), self.assertRaises(PermissionError):
            rollback.require_cold(data)
        journal = self.root / 'HostMigration' / 'pending.bin'
        journal.parent.mkdir()
        journal.touch()
        with self.assertRaises(RuntimeError):
            rollback.require_cold(data)
        journal.unlink()
        offline = journal.parent / 'offline.bin'
        offline.touch()
        with self.assertRaises(RuntimeError):
            rollback.require_cold(data)
        offline.unlink()
        op = uuid.uuid4()
        record = data / 'operations' / (op.hex + '.json')
        for state in ('pending', 'running', 'uncertain', 'desktop-open', 'transferring', 'unrecognized'):
            record.write_text(json.dumps(dict(Intent={'Operation': str(op)}, State=state)))
            with self.assertRaises(RuntimeError):
                rollback.require_cold(data)

    def test_review_and_revert_require_exact_claim_and_backup(self):
        target, tx = uuid.uuid4(), uuid.uuid4()
        root = self.root / 'HostWorkspaces' / target.hex
        root.mkdir(parents=True)
        binding = self.root / 'default.id'
        binding.write_text(target.hex)
        state = self.root / 'HostMigration'
        folder = state / tx.hex
        source = folder / 'attempt' / 'source'
        source.mkdir(parents=True)
        for path in (source / 'index.bin', source.parent / 'binding.bin', state / 'owner.bin', state / 'pending.bin',
                     *(source / f'{i}.bin' for i in range(4))):
            path.write_bytes(b'fixture')
        (root / 'recovery-hold.json').write_text(json.dumps(str(tx)))
        with ExitStack() as cleanup:
            rollback.migration_fixture(root, False, cleanup)
            calendar = root / 'daily_orchestration.v2.json'
            data = json.loads(calendar.read_text())
            with self.assertRaises(AssertionError):
                rollback.check_review(self.root, binding)
            data['CalendarMode'] = False
            calendar.write_text(json.dumps(data))
            review = rollback.check_review(self.root, binding)
            for path in root.iterdir():
                (folder / 'withdrawn').mkdir(exist_ok=True)
                (folder / 'withdrawn' / path.name).write_bytes(path.read_bytes())
        (root / 'recovery-hold.json').unlink()
        root.rmdir()
        for path in (binding, state / 'pending.bin', state / 'owner.bin'):
            path.unlink()
        (folder / 'reverted.bin').write_bytes(b'proof')
        (folder / 'rollback-copy').mkdir()
        (folder / 'rollback-copy' / 'index.bin').write_bytes(b'proof')
        rollback.check_reverted(self.root, review)
        (source / 'index.bin').write_bytes(b'corruption')
        with self.assertRaises(AssertionError):
            rollback.check_reverted(self.root, review)

    def test_page_evidence_is_complete_and_redacted(self):
        driver = Mock(stdout=io.StringIO(''.join(f'BEGIN {p} 1\nEND {p}\n' for p in ui.PAGES)), stdin=io.StringIO())
        def pixels(_, handle):
            return 64, 64, bytes((i + pixels.n) % 256 for i in range(256)) * 64
        def next_frame(pid, handle):
            pixels.n += 1
            return pixels(pid, handle)
        pixels.n = 0
        with patch.object(ui, 'frame', side_effect=next_frame), patch.object(ui.time, 'sleep'), patch.object(
                ui.time, 'monotonic', side_effect=[0, .1, .2, 2] * 8):
            result = ui.capture_pages(driver, 1, self.root / 'capture')
        self.assertEqual(set(result), {'home', 'multiview', 'tasks', 'board', 'channels', 'stats', 'logs', 'settings'})
        for page, item in result.items():
            self.assertEqual(set(item), {'width', 'height', 'frames', 'sha256'})
            self.assertEqual(item['frames'], 3)
            self.assertEqual(rollback.digest(self.root / 'capture' / (page + '.png')), item['sha256'])
        with self.assertRaises(AssertionError):
            ui.encode_page(64, 64, bytes(64 * 64 * 4))

    def test_authorization_requires_new_epoch_and_local_only(self):
        denied = ('AgentEnabled', 'DesktopEnabled', 'Replay', 'AgentReplay', 'AgentRepair', 'Shots', 'SessionFinish', 'AutoConnect')
        policy = dict.fromkeys(denied, False)
        policy.update(Mcp='off', WizardPending=False)
        before = dict(Position={'Epoch': 'first'}, Tasks=[{'Name': 'synthetic'}], Revision=1)
        after = dict(before, Position={'Epoch': 'new'}, Profile={'Policy': policy}, CanRunLocal=True, AllowGraphics=False,
                     AllowInput=False, Automatic=False, Active=None, Unresolved=None, Warning=None)
        ui.assert_local_only(after, before)
        for change in (dict(Position=before['Position']), dict(Tasks=[]), dict(CanRunLocal=False), dict(AllowInput=True),
                       dict(Automatic=True), dict(Active='busy'), dict(Unresolved='missing'), dict(Warning='没有已核准的启动程序')):
            with self.assertRaises(AssertionError):
                ui.assert_local_only(dict(after, **change), before)
        for grant in denied:
            with self.assertRaises(AssertionError):
                ui.assert_local_only(dict(after, Profile={'Policy': dict(policy, **{grant: True})}), before)

    def test_changed_worker_rejected_before_ui(self):
        scratch = self.root / 'scratch'
        worker = self.root / 'ui-worker'
        data = self.root / 'Yomori' / 'HostWorkspaces' / uuid.uuid4().hex
        worker.mkdir()
        (data / 'scripts').mkdir(parents=True)
        (worker / 'HostWorker.exe').write_bytes(b'fixture')
        image = data / 'scripts' / 'HostWorker.exe'
        image.write_bytes(b'changed')
        with patch.dict(os.environ, LOCALAPPDATA=str(self.root)), patch.object(ui, 'hosted_scratch', return_value=scratch), \
                patch('subprocess.Popen') as launch:
            with self.assertRaises(AssertionError):
                ui.authorize_worker(scratch, worker, data, None, None)
            image.write_bytes(b'fixture')
            (data / 'scripts' / 'extra.exe').write_bytes(b'unexpected')
            with self.assertRaises(AssertionError):
                ui.authorize_worker(scratch, worker, data, None, None)
            launch.assert_not_called()

    def test_metadata_mismatch_stops_before_any_replacement(self):
        (self.root / 'previous').mkdir()
        info = dict(head='head', run=2, role='previous', contract=['same']*4, predecessor=['changed']*4)
        (self.root / 'eligibility.json').write_text(json.dumps(info), encoding='ascii')
        types = {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'}
        with patch.dict(os.environ, GITHUB_RUN_ID='2', GITHUB_SHA='head'), patch.object(ui, 'hosted_scratch', return_value=self.root), \
                patch.object(rollback, 'unpack', side_effect=lambda path: (path, None, {path: 1})), \
                patch.object(rollback, 'package_types', return_value=types), patch.object(rollback, 'exercise') as exercise, \
                patch.object(rollback, 'portable_faults') as faults, self.assertRaises(AssertionError):
            rollback.verify(self.root)
        exercise.assert_not_called()
        faults.assert_not_called()

    def test_no_ancestor_still_verifies_installed_candidate(self):
        info = dict(head='head', run=2, role='none', contract=['same']*4, predecessor=None)
        (self.root / 'eligibility.json').write_text(json.dumps(info), encoding='ascii')
        types = {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'}
        target = self.root / '工作区 installed'
        with patch.dict(os.environ, GITHUB_RUN_ID='2', GITHUB_SHA='head'), patch.object(ui, 'hosted_scratch', return_value=self.root), \
                patch.object(rollback, 'unpack', return_value=(self.root, None, {})), \
                patch.object(rollback, 'package_types', return_value=types), patch.object(rollback, 'install', side_effect=lambda *_: target.mkdir()), \
                patch.object(ui, 'check_default_launch') as launch:
            self.assertEqual(rollback.verify(self.root), 2)
            launch.assert_called_once_with(target)
        self.assertEqual((target / 'config.json').read_bytes(), rollback.LATEST)

    def test_missing_transition_fails(self):
        driver = Mock(stdout=io.StringIO('BEGIN multiview 1\nEND multiview\n'), stdin=io.StringIO())
        with patch.object(ui, 'frame', return_value=(64, 64, bytes(16384))), patch.object(
                ui.time, 'monotonic', side_effect=[0, 2]), self.assertRaisesRegex(AssertionError, 'intermediate'):
            ui.capture_pages(driver, 1, self.root / 'capture')


if __name__ == '__main__':
    unittest.main()
