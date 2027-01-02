"""Offline only. No product process, real workspace, network, or Actions credentials."""
from contextlib import contextmanager, nullcontext, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
import types
import unittest
from unittest.mock import Mock, patch
import uuid
import zipfile

from OriginalFaultRecovery import __main__ as driver, ancestor, evidence, observers, scenarios

HEAD, OLD = 'a' * 40, 'b' * 40
SOURCE = dict(headSha=HEAD, runId=108, attempt=2)
PRIOR = dict(headSha=OLD, runId=107, attempt=1, artifactId=101, size=400, sha256='c' * 64)
BRANCH = 'codex/host-split-test'
IDENTITY = dict(head_sha=HEAD, run_id=108, attempt=2)


def report(case):
    return dict(**SOURCE, checkout=HEAD, job='original-fault-recovery', schema=1, mode='hosted-isolated',
                scenario=case, status='passed', reason='', observations=evidence.EXPECTED[case].copy(),
                ancestor=PRIOR.copy() if case == 'ack_recovery' else None)


class Isolated(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.work = Path(scratch.name).resolve()
        self.out = self.work / 'out'
        self.out.mkdir()
        # Any accidentally reached external interface is a test failure.
        for target in ('subprocess.Popen', 'socket.create_connection', 'socket.socket',
                       'check_workspace_input_recovery.workspace_base'):
            blocked = patch(target, side_effect=AssertionError('external access'))
            mock = blocked.start()
            self.addCleanup(blocked.stop)
            self.addCleanup(mock.assert_not_called)


class Offline(Isolated):
    def test_contract_and_strict_rejection(self):
        for case in evidence.SCENARIOS:
            row = report(case)
            data = json.dumps(row)
            self.assertEqual(row, evidence.read_report(data.encode(), scenario=case, **IDENTITY))
            for invalid in ('', '[]', '{}', data.replace('"schema": 1', '"schema": 1, "schema": 1'),
                            data.replace('"schema": 1', '"schema": NaN'),
                            data.replace('"schema": 1', '"schema": true'),
                            data.replace('"schema": 1', '"schema": 1.0')):
                with self.assertRaises(ValueError):
                    evidence.read_report(invalid, scenario=case, **IDENTITY)
            for change in (dict(status='blocked'), dict(status='failed'), dict(checkout=OLD),
                           dict(runId=1), dict(attempt=1), dict(job='backend'), dict(extra=0),
                           dict(observations={}), dict(ancestor=None if row['ancestor'] else PRIOR)):
                with self.assertRaises(ValueError):
                    evidence.validate_report(dict(row, **change), scenario=case, **IDENTITY)
            for key, value in row['observations'].items():
                with self.assertRaises(ValueError):
                    evidence.validate_report(dict(row, observations=dict(row['observations'], **{key: float(value)})),
                                             scenario=case, **IDENTITY)

    def test_guard_never_accepts_a_local_replay_or_ambient_grant(self):
        env = dict(GITHUB_ACTIONS='true', RUNNER_ENVIRONMENT='github-hosted', RUNNER_OS='Windows',
                   GITHUB_JOB=evidence.JOB, GITHUB_EVENT_NAME='push', GITHUB_REPOSITORY=ancestor.REPO,
                   GITHUB_REF_NAME=BRANCH, GITHUB_REF='refs/heads/' + BRANCH, GITHUB_SHA=HEAD,
                   GITHUB_WORKFLOW_REF=f'{ancestor.REPO}/{ancestor.WORKFLOW}@refs/heads/{BRANCH}',
                   GITHUB_RUN_ID='108', GITHUB_RUN_ATTEMPT='2', GITHUB_REPOSITORY_ID='7', GITHUB_WORKFLOW_SHA=HEAD)
        with patch.object(driver.sys, 'platform', 'win32'), patch.object(driver.sys, 'version_info', (3, 12)):
            self.assertEqual(driver.guard(env, 'ack_recovery'), SOURCE)
            for change in (dict(GITHUB_ACTIONS='false'), dict(RUNNER_ENVIRONMENT='self-hosted'),
                           dict(GITHUB_REF_NAME='main'), dict(GITHUB_WORKFLOW_SHA=OLD), dict(GITHUB_RUN_ID='0'),
                           dict(GITHUB_REPOSITORY='other/fork'), dict(GITHUB_EVENT_NAME='pull_request'),
                           dict(GH_TOKEN='present'), dict(GITHUB_TOKEN='present'), dict(YOMORI_PROGRAM_APPROVAL='present')):
                with self.assertRaises(ValueError):
                    driver.guard(dict(env, **change), 'input_recovery')
            for action in ('--local-replay', 'fetch', 'custom'):
                with self.assertRaises(ValueError):
                    driver.guard(env, action)
            with patch.object(driver.sys, 'version_info', (3, 11)), self.assertRaises(ValueError):
                driver.guard(env, 'ack_recovery')
        with patch.dict(os.environ, dict(PATH='test', GH_TOKEN='present', GITHUB_TOKEN='present',
                                         YOMORI_PROGRAM_APPROVAL='present', ACTIONS_RUNTIME_TOKEN='present'), clear=True):
            driver.clean_environment()
            self.assertEqual(dict(os.environ), {'PATH': 'test'})

    def test_independent_reports_and_blocked_ack(self):
        (self.work / 'manifest.json').write_text('{}')
        (self.work / 'ancestor.json').write_text(json.dumps(dict(source=SOURCE, ancestor=None)))
        with patch.object(driver, 'clean_environment'), patch.object(driver, 'manifest', return_value={}), \
                patch.object(driver, 'known_base', return_value=self.work), \
                patch.object(scenarios, 'execute', side_effect=[ValueError('private-detail'),
                    evidence.EXPECTED['input_recovery'], {}]) as execute, redirect_stdout(io.StringIO()):
            for key, status, code in [('locked_terminal_check', 'failed', 1), ('ack_recovery', 'blocked', 0),
                                      ('input_recovery', 'passed', 0), ('concurrent_control_checks', 'failed', 1)]:
                self.assertEqual(driver.run_case(key, self.work, SOURCE, HEAD, self.out), code)
                data = (self.out / (key + '.json')).read_text()
                self.assertNotIn('private-detail', data)
                row = json.loads(data)
                self.assertEqual(row['status'], status)
                if status != 'passed':
                    with self.assertRaises(ValueError):
                        evidence.validate_report(row, scenario=key, **IDENTITY)
            self.assertEqual(execute.call_count, 3)

    def test_exact_workflow_steps_and_isolation(self):
        workflow = (Path(__file__).resolve().parents[2] / '.github/workflows/verify-host-split.yml').read_text('utf-8')
        job = workflow.split(chr(10) + '  original-fault-recovery:' + chr(10), 1)[1].split(chr(10) + '  backend:', 1)[0]
        self.assertIn("python-version: '3.12'", job)
        self.assertIn('actions: read', job)
        self.assertIn('persist-credentials: false', job)
        self.assertIn('-m unittest -v test_original_fault_recovery', job)
        self.assertIn('original-fault-recovery/*.json', job)
        self.assertNotIn('--local-', job)
        self.assertNotIn('check_backend.py', job)
        self.assertEqual(job.count('GH_TOKEN:'), 1)
        for action in evidence.SCENARIOS:
            step = job.split('- name: ' + action + chr(10), 1)[1].split('- name:', 1)[0]
            self.assertIn('!cancelled() && steps.publish.outcome', step)
            self.assertIn('-m OriginalFaultRecovery ' + action, step)
            self.assertNotIn('GH_TOKEN', step)


class Ancestry(Isolated):
    def setUp(self):
        super().setUp()
        repo = dict(full_name=ancestor.REPO, id=7)
        self.current = dict(repository=repo, head_repository=repo, head_branch=BRANCH, path=ancestor.WORKFLOW,
                            name='验证前后端分离试验',
                            event='push', id=108, run_attempt=2, run_number=27, workflow_id=55, head_sha=HEAD)
        self.old = dict(self.current, id=107, run_attempt=1, run_number=26, head_sha=OLD, status='completed', conclusion='success')
        self.item = dict(name=f'backend-107-1-{OLD}', expired=False, workflow_run=dict(id=107, head_sha=OLD,
            head_branch=BRANCH, repository_id=7, head_repository_id=7), digest='sha256:' + PRIOR['sha256'],
            size_in_bytes=PRIOR['size'], id=101)
        self.compare = dict(status='ahead', base_commit=dict(sha=OLD), merge_base_commit=dict(sha=OLD),
                            commits=[dict(sha=HEAD)], ahead_by=1, behind_by=0, total_commits=1)

    def choose(self, prior=None, artifact=None, compare=None, contract=None):
        calls = [self.current, dict(workflow_runs=[prior or self.old]),
                 dict(artifacts=[artifact or self.item]), compare or self.compare]
        current = (False, ('c' * 40,) * 4)
        with patch.object(ancestor.rollback, 'api', side_effect=calls), \
                patch.object(ancestor.rollback, 'source_contract', side_effect=[current, contract or current]):
            return ancestor.select(SOURCE, BRANCH, 7)

    def test_only_strict_compatible_ancestor(self):
        self.assertEqual(self.choose(), PRIOR)
        for change in (dict(head_sha=HEAD), dict(head_branch='main'), dict(head_repository=dict(full_name='fork', id=1)),
                       dict(event='pull_request'), dict(workflow_id=56), dict(run_number=27), dict(conclusion='failure')):
            self.assertIsNone(self.choose(prior=dict(self.old, **change)))
        self.assertIsNone(self.choose(artifact=dict(self.item, expired=True)))
        self.assertIsNone(self.choose(contract=(True, ('c' * 40,) * 4)))
        self.assertIsNone(self.choose(contract=(False, ('e' * 40,) * 4)))
        self.assertIsNone(self.choose(compare=dict(self.compare, status='diverged')))
        for change in (dict(name='backend-old'), dict(digest='sha256:invalid'), dict(id=True),
                       dict(workflow_run=dict(self.item['workflow_run'], head_sha=HEAD))):
            with self.assertRaises(ValueError):
                self.choose(artifact=dict(self.item, **change))
        with self.assertRaises(ValueError):
            self.choose(compare=dict(self.compare, merge_base_commit=dict(sha=HEAD)))
        with self.assertRaises(ValueError):
            self.choose(compare=dict(self.compare, total_commits=2))

    def package(self, folder, mutate=None):
        files = {'source.txt': f'sha={OLD} run=107 attempt=1'.encode()}
        for role, app in ancestor.files.ROLES.items():
            for leaf in [app + ext for ext in ancestor.files.SUFFIXES] + ['Yomori.Contracts.dll', 'Yomori.Transport.dll']:
                files[role + '/' + leaf] = b'inert'
        if mutate:
            mutate(files)
        archive = folder / 'ancestor.zip'
        with zipfile.ZipFile(archive, 'w') as z:
            for name, payload in files.items():
                z.writestr(name, payload)
        meta = dict(PRIOR, size=archive.stat().st_size, sha256=hashlib.sha256(archive.read_bytes()).hexdigest())
        (folder / 'ancestor.json').write_text(json.dumps(dict(source=SOURCE, ancestor=meta)))
        return meta

    def test_archive_digest_source_paths_members_and_pair(self):
        meta = self.package(self.work)
        self.assertEqual(ancestor.stage(self.work, SOURCE), meta)
        self.assertFalse((self.work / 'previous/source.txt').exists())
        for i, mutate in enumerate([lambda f: f.pop('client/Yomori.Control.dll'),
                                    lambda f: f.update({'server/../bad': b'x'}),
                                    lambda f: f.update({'server/yomori.host.EXE': b'x'}),
                                    lambda f: f.update({'server/HostWorker.exe': b'x'}),
                                    lambda f: f.update({'server/Yomori.Contracts.dll': b'mixed'}),
                                    lambda f: f.update({'source.txt': b'wrong'}), None]):
            folder = self.work / str(i)
            folder.mkdir()
            self.package(folder, mutate)
            if mutate is None:
                with (folder / 'ancestor.zip').open('ab') as stream:
                    stream.write(b'changed')
            with self.assertRaises((ValueError, KeyError)):
                ancestor.stage(folder, SOURCE)


class Observers(Isolated):
    def test_four_persistent_readers_and_torn_snapshots(self):
        settings = dict(Revision=5, Notifications=False)
        eye = types.SimpleNamespace(epoch='epoch')
        current = settings.copy()
        requests = []

        def snapshot():
            return dict(Position=dict(Epoch=eye.epoch), Settings=current.copy())

        def write(method, **kwargs):
            self.assertEqual(method, 'settings')
            self.assertEqual(current['Revision'], kwargs['Revision'])
            current.update(Revision=current['Revision'] + 1, Notifications=kwargs['Enabled'])

        eye.snapshot, eye.call = snapshot, write

        @contextmanager
        def reader(control, mode):
            self.assertEqual(mode, 'view-requests')
            def read():
                view = snapshot()
                return json.dumps(dict(Error=None, Position=view['Position'], Snapshot=view))
            lines = []
            requests.append(lines)
            stdin = types.SimpleNamespace(write=lines.append, flush=lambda: None, close=lambda: None)
            yield types.SimpleNamespace(stdin=stdin, stdout=types.SimpleNamespace(readline=read), wait=lambda timeout: 0)

        with patch.object(observers, 'viewer', reader):
            result = observers.concurrent_control_checks(eye, snapshot())
        self.assertEqual(result, evidence.EXPECTED['concurrent_control_checks'])
        self.assertEqual([len(lines) for lines in requests], [1020] * 4)
        view = snapshot()
        row = dict(Error=None, Position=view['Position'], Snapshot=view)
        for epoch, version, enabled, previous in [('other', 5, False, 5), ('epoch', 6, False, 5),
                                                   ('epoch', 5, False, 6), ('epoch', 14, True, 5)]:
            view['Settings'].update(Revision=version, Notifications=enabled)
            with self.assertRaises(ValueError):
                observers.sample(row, epoch, settings, previous)

    def test_disconnect_order_identity_and_duplicate_terminal(self):
        log, history = [], []
        control = types.SimpleNamespace(epoch='epoch', launches=lambda: [], snapshot=lambda: dict(Active=None))
        state = {}
        duplicate = False

        def call(method, **fields):
            if method == 'start' and state.get('Operation') != fields['Operation']:
                state.update(Operation=fields['Operation'], Channel='test', Claim='q', CommandId=str(len(history) + 1),
                             Batch='b' + str(len(history)), Generation='g', State='running')
            if method == 'history':
                return dict(History=history + history[:1] if duplicate else history)
            return dict(Run=state.copy())

        def send(kind, ident, **fields):
            self.assertEqual(ident, state['CommandId'])
            log.append(kind)
            if kind == 'status':
                state.update(State='completed')
                history.append(state.copy())

        @contextmanager
        def viewer(_, mode):
            self.assertEqual(mode, 'watch')
            rows = iter([json.dumps(dict(Active=None, Position=dict(Epoch='epoch'), Revision=1)), None])
            def read():
                return next(rows) or json.dumps(dict(Active=state))
            yield types.SimpleNamespace(stdout=types.SimpleNamespace(readline=read), poll=lambda: None,
                                        kill=lambda: log.append('kill'), wait=lambda timeout: None)

        reader = types.SimpleNamespace(readline=lambda: json.dumps(dict(type='command', id=state['CommandId'], tasks=[{}])))
        control.call, control.wait = call, scenarios.Control.wait
        with patch.object(observers, 'viewer', viewer):
            result = observers.disconnect(control, 'slot', reader, send)
            self.assertEqual(log, ['kill', 'ack', 'status', 'ack', 'status', 'kill'])
            self.assertEqual(result, evidence.EXPECTED['disconnect_during_dispatch'])
            duplicate = True
            history.clear()
            with self.assertRaisesRegex(ValueError, 'duplicate-history'):
                observers.disconnect(control, 'slot', reader, send)

    def test_locked_terminal_real_files_and_denied_second_launch(self):
        (self.work / 'scripts').mkdir()
        (self.work / 'operations').mkdir()
        launches = []
        control = types.SimpleNamespace(launches=lambda: launches.copy(), wait=scenarios.Control.wait)
        state = dict(Revision=1, AutoExitBatch=None, Unresolved=None, Tasks=[], Today=[], Maintenance=False,
                     Profile=dict(Version='1', Policy=dict(WizardPending=True), ChannelNotices=True,
                                  Preferences=dict(NotifyLocalTaskDone=True)), Settings=dict(Notifications=True))
        control.snapshot = lambda: state
        seen = []
        current = {}

        def edit(method, **fields):
            if method == 'complete-wizard':
                state['Profile']['Policy']['WizardPending'] = False
            if method == 'profile' and fields['Target'] == 'notify_local_task_done':
                state['Profile']['Preferences']['NotifyLocalTaskDone'] = fields['Enabled']
            if method == 'start':
                if fields.get('error'):
                    self.assertEqual(fields['error'], 'busy')
                    return {}
                launches.append('1')
                state['AutoExitBatch'] = 'first'
                return dict(Run=dict(Batch='first'))
            return dict(ObjectId=method)

        def call(method, error=None, **fields):
            if method == 'notices':
                return dict(Notices=[dict(Batch='first', Id='channel'), dict(Batch='first', Id='batch')])
            if method != 'start':
                return {}
            path = self.work / 'operations' / (uuid.UUID(fields['Operation']).hex + '.json')
            if error == 'storage':
                self.assertTrue(path.is_dir())
                return dict(Error=dict(Stage='journal'))
            if error == 'uncertain':
                seen.append(fields['Operation'])
                return dict(Run=dict(current, State='uncertain', Finished=None, ExitCode=None,
                                     Channels=[dict(State='uncertain')]))
            launches.append('2')
            state.update(Unresolved=fields['Operation'])
            current.update(Operation=fields['Operation'], Batch='second', Claim='claim', State='running')
            path.write_text(json.dumps(current))
            return dict(Run=current.copy())

        @contextmanager
        def boot(epochs, scope=None):
            self.assertEqual(scope, None if epochs else 'local')
            epochs.add(len(epochs))
            yield None, control, state

        control.edit, control.call = edit, call
        self.assertEqual(scenarios.locked_terminal_check(boot, self.work), evidence.EXPECTED['locked_terminal_check'])
        self.assertEqual(seen, [current['Operation']] * 2)
        control.launches = lambda: launches + ['3']
        with self.assertRaisesRegex(ValueError, 'duplicate-or-notice'):
            scenarios.verify_uncertain(control, dict(Operation=current['Operation'], Target='slot'), current, launches)


class Recovery(Isolated):
    def test_input_probe_runs_all_phases_without_input_commands(self):
        probe = scenarios.inputs.Probe
        methods = []
        base = self.work

        def boot(p):
            p.host = types.SimpleNamespace(pid=8)
            p.epochs.add(uuid.uuid4())
            p.report['boots'] += 1
            return p.snap()

        def close(p):
            p.call('prepare-shutdown')
            p.call('shutdown')
            p.host = None
            p.report['clean_exits'] += 1

        def call(p, method, error=None, **kw):
            methods.append(method)
            self.assertIn(method, scenarios.inputs.ALLOWED)
            p.report['requests'] += 1
            if method == 'snapshot':
                unresolved = min(p.rows.keys() - p.acked, default=None)
                policy = dict.fromkeys(('DesktopEnabled', 'Replay', 'AgentRepair', 'AutoConnect', 'SessionFinish',
                                        'Shots', 'AgentReplay', 'AgentEnabled'), False)
                policy.update(HostPid=8, Mcp='off')
                return dict(Snapshot=dict(Unresolved=str(unresolved) if unresolved else None, Maintenance=p.hold.exists(),
                    Active=None, AllowInput=False, AllowGraphics=False, CanRunLocal=False, Agents=[], Automatic=False,
                    Surfaces=[], Tasks=[], Revision=1, Profile=dict(Policy=policy), Position=dict(Epoch='e')))
            if method == 'operation':
                key = uuid.UUID(kw['Operation'])
                self.assertEqual(error, 'interrupted' if key in p.acked else 'uncertain')
                fault = dict(Stage='recovery' if key in p.acked else 'input-recovery', MayHaveApplied=True, Action='断开按键')
                return dict(Run=None, Error=fault)
            if method == 'acknowledge-interruption' and not error:
                key = uuid.UUID(kw['Operation'])
                self.assertTrue(kw['Enabled'])
                p.hold.write_text(json.dumps(str(key)))
                entry = dict(p.rows[key], State='acknowledged', Error=dict(Code='interrupted'))
                (p.ops / (key.hex + '.json')).write_text(json.dumps(entry))
            if method == 'resume' and not error:
                p.hold.unlink()
            return dict(History=[], Changes=[])

        with patch.object(scenarios.inputs, 'workspace_base', return_value=base), patch.object(scenarios.inputs, 'plain'), \
                patch.object(probe, 'boot', boot), patch.object(probe, 'close', close), patch.object(probe, 'call', call):
            result = scenarios.input_recovery(self.work, base)
        self.assertEqual(result, evidence.EXPECTED['input_recovery'])
        self.assertFalse(set(methods) & set(scenarios.inputs.METHODS))
        self.assertEqual(methods.count('acknowledge-interruption'), 11)
        self.assertEqual(len(methods), 86)

    def test_ack_four_epochs_and_approval_only_at_first_launch(self):
        base = self.work / 'Yomori/HostWorkspaces'
        worker = self.work / 'worker'
        worker.mkdir()
        for ext in ancestor.files.SUFFIXES:
            (worker / ('HostWorker' + ext)).write_bytes(b'inert')
        log, pids = [], []
        running = dict(State='running', Batch='b', Claim='q', Finished=None, ExitCode=None)
        ack = dict(running, State='acknowledged')
        unconfirmed = dict(running, State='uncertain')
        operation = None

        @contextmanager
        def host(app, root, worker, epochs, scope, *, interrupt):
            nonlocal operation
            index = len(epochs)
            self.assertEqual(interrupt, index < 2)
            epochs.add(index)
            log.append((app.name, scope))
            self.assertEqual(root.parent, base)
            hold = root / 'recovery-hold.json'
            state = dict(Maintenance=hold.exists(), Unresolved=operation if index in (1, 2) else None,
                         Revision=1, Tasks=[], Profile=dict(Version='1'))

            def call(method, error=None, **fields):
                nonlocal operation
                if method == 'start' and not error:
                    self.assertEqual(index, 0)
                    operation = fields['Operation']
                    (root / 'operations').mkdir()
                    (root / 'logs').mkdir()
                    (root / 'operations' / (uuid.UUID(operation).hex + '.json')).write_text(json.dumps(running))
                    (root / 'scripts/starts.txt').write_text('77')
                    stamp = [dict(Pid=77, Batch='b', StartedUtc=1)]
                    (root / 'logs/b.steps.processes.json').write_text(json.dumps(stamp))
                    pids.append(77)
                    return dict(Run=running)
                if method == 'acknowledge-interruption':
                    self.assertEqual(fields, dict(Operation=operation, Target='b', Enabled=True))
                    if index == 1:
                        self.assertEqual(error, 'storage')
                        hold.write_text(json.dumps(operation))
                    return dict(Run=ack, Error=dict(Stage='data'))
                if method == 'resume' and not error:
                    self.assertEqual(index, 3)
                    hold.unlink()
                row = unconfirmed if index < 3 else ack
                return dict(Snapshot=state, ObjectId='obj', Revision=1, Notices=[], Run=row, History=[row])

            yield Mock(), types.SimpleNamespace(call=call), state

        win = types.SimpleNamespace(OpenProcess=Mock(return_value=7), CloseHandle=Mock(),
                                    WaitForSingleObject=Mock(side_effect=[258, 0, 0]), GetExitCodeProcess=lambda _: 0)
        # The isolated discovery job also runs on 3.11. Simulate 3.12's junction API only there.
        junction = nullcontext() if hasattr(Path, 'is_junction') else patch.object(
            Path, 'is_junction', lambda path: bool(getattr(path.lstat(), 'st_file_attributes', 0) & 0x400), create=True)
        with junction, patch.dict(os.environ, LOCALAPPDATA=str(self.work)), patch.dict('sys.modules', _winapi=win), \
                patch.object(scenarios, 'host', host):
            self.assertEqual(scenarios.ack_recovery(self.work, base), evidence.EXPECTED['ack_recovery'])
        self.assertEqual(pids, [77])
        self.assertEqual(log, [('backend', 'local'), ('backend', None), ('previous', None), ('backend', None)])
        self.assertEqual(list(base.iterdir()), [])
        win.CloseHandle.assert_called_once_with(7)

    def test_legacy_cli_still_requires_two_complete_apps(self):
        with patch.object(scenarios.ack, '_exercise') as exercise:
            with self.assertRaises(AssertionError):
                scenarios.ack.check(self.work, self.work, self.work)
            with self.assertRaises(AssertionError):
                scenarios.ack.check(self.work, self.out, self.work)
            exercise.assert_not_called()


if __name__ == '__main__':
    unittest.main()
