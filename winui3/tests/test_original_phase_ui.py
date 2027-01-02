"""Offline-only lifecycle simulation. No Windows UI, executable, agent or network is used."""
import ast
from contextlib import nullcontext
from copy import deepcopy
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
import uuid

import check_workspace_ui as ui
from OriginalPhaseUiChecks import driver, evidence


HERE = Path(__file__).resolve().parent
PACKAGE = dict(runId=11, attempt=1, artifactId=22, version='1.0.0', headSha='a' * 40, artifactSha256='b' * 64)


class Simulation:
    def __init__(self, directory):
        self.directory = directory
        self.scripts = directory / 'scripts'
        self.scripts.mkdir(parents=True)
        (directory / 'logs').mkdir()
        (directory / '.host.lock').touch()
        self.server = Mock(pid=87)
        self.server.poll.return_value = None
        self.server.wait.return_value = 0
        self.apps, self.probes, self.calls = [], [], []
        self.target = uuid.uuid4().hex
        policy = dict.fromkeys(('WizardPending', 'AgentEnabled', 'DesktopEnabled', 'AutoConnect', 'Replay',
                                'AgentReplay', 'AgentRepair', 'Shots', 'SessionFinish'), False)
        policy.update(Mcp='off', HostPid=self.server.pid, Started='2027-01-01T00:00:00+00:00', Viewers=0, Pending=0)
        self.view = dict.fromkeys(('Maintenance', 'Automatic', 'AllowInput', 'AllowGraphics'), False)
        self.view.update(Active=None, Latest=None, Unread=0, CanRunLocal=True, Position=dict(Epoch=str(uuid.uuid4()), Sequence=1),
                         Tasks=[driver.TASK], TodayKey='2027-01-01', TodayScope='daily', Today=[dict(Id=self.target)],
                         Revision=9, Profile=dict(Policy=policy, Version='stable', AutoExit=False),
                         Desktop=None, Surfaces=[], ShutdownBatch=None, AutoExitBatch=None, Unresolved=None)
        self.basis = deepcopy(self.view)
        self.run, self.history, self.rows, self.steps, self.notices = None, [], [], [], []
        self.stamp = dict(Pid=31, StartedUtc=12345, Session=1)
        self.persist()

    def persist(self):
        path = self.directory / 'daily_orchestration.v2.json'
        path.write_text(json.dumps(dict(Runs=self.rows)), encoding='utf-8')

    def launch(self, args, **kwargs):
        app = Mock(pid=100 + len(self.apps), args=args)
        app.poll.return_value = None
        app.kill.side_effect = lambda: setattr(app.poll, 'return_value', 1)
        app.wait.side_effect = lambda timeout: app.poll()
        self.apps.append(app)
        return app

    def probe(self, app, workspace, label, batch=''):
        assert workspace == self.directory.name and app is self.apps[-1] and app.poll() is None
        if batch:
            assert app.args[-2:] == ['--show-run', self.run['Batch']] and batch == self.run['Batch']
        if label == 'reopen':
            app.poll.return_value = 0
        self.probes.append((app.pid, label, batch))

    def step(self, index, state):
        self.steps.insert(0, dict(Index=index, Name=driver.WAIT if index == 1 else driver.TASK, State=state,
                                  Channel='', Child=None, DurationMs=123 if state == 'completed' else None,
                                  ExitCode=0 if index == 2 and state == 'completed' else None))

    def admit(self, intent):
        batch, claim = uuid.uuid4().hex, uuid.uuid4().hex
        lane = dict(Channel='', Claim=claim, CommandId=None, Generation=None, State='running', ExitCode=None,
                    Finished=None, CanPause=False, CanResume=False)
        self.run = dict(Operation=intent['Operation'], Slot=intent['Target'], Batch=batch, Channels=[lane],
                        Started='2027-01-01T00:00:01+00:00', **{k: v for k, v in lane.items() if not k.startswith('Can')})
        self.rows = [dict(BatchId=batch, Token=claim, Status='dispatched', SlotId=self.target, Day=self.view['TodayKey'],
                          ChannelId='', TaskNames=[driver.WAIT, driver.TASK])]
        self.persist()
        self.step(1, 'started')
        self.history = [self.run]
        self.view.update(Latest=self.run, Active=ui.local_projection(self.run))

    def worker(self):
        self.step(1, 'completed')
        self.step(2, 'started')
        self.stamp['Batch'] = self.run['Batch']
        driver.stamp_path(self.directory, self.run['Batch']).write_text(json.dumps([self.stamp]))
        (self.scripts / 'starts.txt').write_text(str(self.stamp['Pid']))
        self.view.update(Active=ui.local_projection(self.run))

    def poll(self, timeout=0):
        return 0 if (self.scripts / 'finish.flag').exists() else None

    def finish(self):
        ended = dict(State='completed', Finished='2027-01-01T00:00:22+00:00', ExitCode=0)
        self.run = dict(self.run, Channels=[dict(self.run['Channels'][0], **ended)], **ended)
        self.step(2, 'completed')
        self.history = [self.run]
        self.view.update(Active=None, Latest=self.run, Unread=3)
        self.notices = [dict(Title=name + '已完成', Id=i, Batch=self.run['Batch'], Read=False)
                        for i, name in enumerate(('任务', '通道', '批次'))]

    def call(self, method, **fields):
        self.calls.append((method, fields))
        if method == 'snapshot':
            return dict(Snapshot=deepcopy(self.view))
        if method == 'preflight':
            assert fields['Target'] == self.target and 'Operation' not in fields
            return dict(Checks=[dict(Channel='', Steps=2, Problem=None, AgentWaitSeconds=0)])
        if method == 'start':
            if self.run is None:
                self.admit(fields)
            else:
                assert fields == next(f for m, f in self.calls if m == 'start')
        if method in ('pause-run', 'resume-run', 'activity', 'stats-page'):
            assert fields['Target'] == self.run['Batch']
        if method == 'pause-run':
            self.view['Active'] = ui.local_projection(self.run, paused=True)
            return dict(Run=self.view['Active'])
        if method == 'resume-run':
            if self.poll() is None:
                self.worker()
            else:
                resumed = ui.local_projection(self.run)
                self.finish()
                return dict(Run=resumed)
            return dict(Run=self.view['Active'])
        if method == 'operation':
            assert self.run['Operation'] == fields['Operation']
        if method == 'shutdown':
            self.server.poll.return_value = 0
        return deepcopy(dict(Run=self.run, ObjectId=self.run and self.run['Batch'], History=self.history,
                             Activity=self.steps[:1] if method == 'stats-page' else self.steps, Notices=self.notices,
                             Totals=[dict(Channel='', Completed=1, Failed=0, Stopped=0, Uncertain=0)]))

    def scenario(self, mode, call=None, run_case=driver.scenario):
        host = nullcontext((self.server, call or self.call, self.basis))
        with patch.object(driver, 'local_host', return_value=host), patch.object(driver, 'check_target'), \
                patch.object(driver, 'observe_worker', return_value=nullcontext((self.stamp, self.poll))), \
                patch.object(driver.subprocess, 'Popen', side_effect=self.launch), \
                patch.object(ui, 'probe', side_effect=self.probe), patch.object(driver.time, 'sleep', side_effect=AssertionError):
            return run_case(self.directory.parent, self.directory, {}, mode)


class PhaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def fixture(self):
        return Simulation(self.root / uuid.uuid4().hex)

    def receipt(self):
        cases = {}
        for mode in evidence.MODES:
            sim = self.fixture()
            case = sim.scenario(mode)
            case['final']['bindingReleased'] = 1
            case['elapsedMs'] = 9000
            cases[mode] = case
        return dict(package=deepcopy(PACKAGE), cases=cases)

    def test_hosted_guard_before_any_launch_or_package_access(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(driver.subprocess, 'Popen') as launch, \
                patch.object(evidence, 'identity') as identify:
            with self.assertRaises(SystemExit):
                driver.exercise_phases(self.root)
            with self.assertRaises(SystemExit):
                evidence.export()
            launch.assert_not_called()
            identify.assert_not_called()

    def test_wrong_worker_and_replaced_binding_stop_before_start(self):
        scratch = self.root / 'scratch'
        root = scratch / 'candidate' / 'portable'
        for part in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'):
            path = root / part
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b'inert')
        worker = self.root / 'ui-worker'
        worker.mkdir()
        for part in ('HostWorker.exe', 'HostWorker.dll', 'HostWorker.deps.json', 'HostWorker.runtimeconfig.json'):
            (worker / part).write_bytes(b'inert')
        (self.root / 'Yomori/HostWorkspaces').mkdir(parents=True)
        with (patch.dict(os.environ, LOCALAPPDATA=str(self.root), clear=True),
              patch.object(ui, 'hosted_scratch', return_value=scratch),
              patch.object(driver.subprocess, 'Popen') as launch,
              patch('OriginalPlanUiChecks.evidence.identity', return_value=PACKAGE)):
            with driver.isolated(root) as (directory, hashes, _):
                (directory / 'scripts/HostWorker.dll').write_bytes(b'changed')
                with self.assertRaises(AssertionError), driver.local_host(root, directory, hashes):
                    self.fail('accepted changed worker')
            binding = ui.binding_path(self.root / 'Yomori', root)
            with self.assertRaises(AssertionError), driver.isolated(root):
                binding.write_bytes(b'replaced')
            self.assertEqual(binding.read_bytes(), b'replaced')
            launch.assert_not_called()

    def test_pinned_control_refuses_changed_epoch_and_cleans_its_own_host(self):
        sim = self.fixture()
        initial, restarted = Mock(pid=1), sim.server
        initial.poll.return_value = None
        expected = sim.basis['Position']['Epoch']
        sim.basis.update(Settings=dict(Notifications=True), Tasks=[dict(Id='one', Enabled=True, Name=driver.TASK,
                         Executable='HostWorker.exe', Children=[], WaitMode='direct_process')])
        sim.basis['Profile'].update(Preferences=dict(NotifyLocalTaskDone=True), ChannelNotices=True)
        sim.basis['Today'][0].update(Time=None, Queues=[dict(Channel='', Enabled=True, Tasks=['', 'one'],
            Waits=[driver.DELAY, 0], EnabledEntries=[True, True], BeforeConnect=[True, False], Finish='keep')])
        def send(args, **kwargs):
            position = dict(Epoch=str(uuid.uuid4()), Sequence=1)
            reply = dict(Error=None, More=False, Position=position, Snapshot=dict(Position=position))
            return Mock(stdout=json.dumps(reply))
        with (patch.object(driver, 'check_target'), patch.object(ui, 'hosted_scratch', return_value=self.root),
              patch.object(driver, 'worker_hashes', return_value={}), patch.object(driver, 'restricted'),
              patch.object(driver, 'prepare', return_value=('one', sim.target, 9)),
              patch.object(ui, 'authorize_worker', return_value=(restarted, sim.basis)),
              patch.object(driver.subprocess, 'CREATE_NO_WINDOW', 0, create=True),
              patch.object(driver.subprocess, 'Popen', return_value=initial),
              patch.object(driver.subprocess, 'run', side_effect=send) as wire):
            with driver.local_host(self.root, sim.directory, {}) as (_, call, _):
                with self.assertRaises(AssertionError):
                    call('start', Operation=str(uuid.uuid4()))
        self.assertEqual(len(wire.call_args_list), 2)
        self.assertEqual(wire.call_args.args[0][-2:], ['request', expected])
        initial.kill.assert_not_called()
        restarted.kill.assert_called_once_with()

    def test_failed_cleanup_never_writes_a_phase_receipt(self):
        sim = self.fixture()
        with (patch.object(driver.rollback, 'require_cold', side_effect=PermissionError),
              patch.object(ui, 'hosted_scratch', return_value=self.root),
              patch.object(driver, 'isolated', return_value=nullcontext((sim.directory, {}, PACKAGE))),
              patch.object(driver, 'scenario', side_effect=lambda *args: sim.scenario('normal'))):
            with self.assertRaises(PermissionError):
                driver.exercise_phases(self.root)
            self.assertFalse((self.root / 'phase-counts.json').exists())

    def test_chained_reopen_keeps_one_batch_and_only_the_owned_ui_is_terminated(self):
        for mode in evidence.MODES:
            sim = self.fixture()
            case = sim.scenario(mode)
            self.assertEqual(tuple(case['points']), evidence.PHASES)
            self.assertEqual(len(sim.apps), 5)
            self.assertEqual([a.kill.call_count for a in sim.apps], [int(mode == 'crash')] * 4 + [0])
            sim.server.kill.assert_not_called()
            expected = ['phase-confirm'] + (['phase-cancel', 'reopen'] if mode == 'normal' else [])
            self.assertEqual([p for i, p, _ in sim.probes if i == 100], expected)
            self.assertEqual([p for _, p, b in sim.probes if b],
                             ['phase-paused', 'phase-running', 'phase-running', 'phase-paused', 'phase-paused'])
            self.assertEqual([m for m, _ in sim.calls if m in ('start', 'pause-run', 'resume-run')],
                             ['start', 'pause-run', 'resume-run', 'pause-run', 'resume-run', 'start'])
            self.assertEqual(len(sim.history), 1)
            self.assertEqual(sim.calls[-2:], [('prepare-shutdown', {}), ('shutdown', {})])

    def test_reject_identity_drift_pending_work_or_an_unexpected_capability(self):
        for key, value in [('Maintenance', True), ('Unresolved', 'unknown'), ('Automatic', True),
                           ('AllowInput', True), ('Surfaces', [{}]), ('AllowGraphics', True), ('CanRunLocal', False),
                           ('Position', {'Epoch': str(uuid.uuid4())}), ('Revision', 17), ('Tasks', []), ('Today', []),
                           ('TodayKey', '2027-01-02'), ('HostPid', 88), ('Started', 'changed'), ('Viewers', 1),
                           ('AgentEnabled', True), ('Pending', 1), ('AutoConnect', True)]:
            with self.subTest(key=key):
                sim = self.fixture()
                (sim.view if key in sim.view else sim.view['Profile']['Policy'])[key] = value
                with self.assertRaises(AssertionError):
                    sim.scenario('crash')
                self.assertNotIn('start', [m for m, _ in sim.calls])

    def test_reject_wrong_stage_before_during_and_after_detach(self):
        for fault in ('denied', 'earlyClaim', 'beforeWait', 'duplicateClaim', 'rewrittenClaim', 'lateWorker', 'staleStamp',
                      'wrongBatch', 'lostPause', 'earlyResult', 'wrongExit', 'duplicateStart', 'uncertain',
                      'extraHistory', 'badTerminal', 'missingNotice', 'doubleSettlement', 'missingStats'):
            with self.subTest(fault=fault):
                sim = self.fixture()
                def corrupt(method, **fields):
                    result = sim.call(method, **fields)
                    run = sim.run
                    if fault == 'denied' and method == 'preflight':
                        result['Checks'][0]['Problem'] = 'denied'
                    if fault == 'earlyClaim' and method == 'preflight':
                        sim.rows = [{}]
                        sim.persist()
                    if run is None:
                        return result
                    if fault == 'beforeWait' and method == 'pause-run' and len(sim.steps) == 1:
                        (sim.scripts / 'starts.txt').write_text('1')
                    if fault == 'duplicateClaim' and method == 'pause-run':
                        sim.rows.append(sim.rows[0])
                        sim.persist()
                    if fault == 'rewrittenClaim' and method == 'pause-run':
                        sim.rows[0]['ClaimedAt'] = 'changed'
                        sim.persist()
                    if fault == 'lateWorker' and method == 'resume-run' and len(sim.steps) == 3:
                        sim.steps.pop(0)
                    if fault == 'staleStamp' and method == 'resume-run':
                        sim.stamp['StartedUtc'] += 1
                    if fault == 'wrongBatch' and method == 'activity' and len(sim.steps) == 3:
                        result['ObjectId'] = uuid.uuid4().hex
                    if fault == 'lostPause' and method == 'snapshot' and len(sim.apps) == 3 and len(sim.steps) == 1:
                        result['Snapshot']['Active'] = ui.local_projection(run)
                    if fault == 'earlyResult' and sim.poll() == 0 and method == 'snapshot':
                        result['Snapshot']['Active'] = None
                        result['Snapshot']['Latest'] = dict(run, State='completed')
                    if fault == 'duplicateStart' and method == 'resume-run':
                        (sim.scripts / 'starts.txt').write_text('31\n31')
                    if run['State'] == 'completed':
                        if fault == 'uncertain' and method == 'operation':
                            result['Run']['State'] = 'uncertain'
                        if fault == 'extraHistory' and method == 'history':
                            result['History'].append(run)
                        if fault == 'badTerminal' and method == 'operation':
                            result['Run']['Channels'][0]['Claim'] = uuid.uuid4().hex
                        if fault == 'missingNotice' and method == 'notices':
                            result['Notices'].pop()
                        if fault == 'doubleSettlement' and method == 'totals':
                            result['Totals'][0]['Completed'] = 2
                        if fault == 'missingStats' and method == 'stats-page':
                            result['Activity'] = []
                    return result
                if fault == 'wrongExit':
                    observed = sim.poll
                    sim.poll = lambda timeout=0: 3 if observed(timeout) == 0 else None
                with self.assertRaises((AssertionError, ValueError)):
                    sim.scenario('crash', corrupt)
                self.assertNotIn('shutdown', [m for m, _ in sim.calls])

    def test_failed_exit_or_reopen_is_not_a_pass(self):
        for mode, fault in [('normal', 'hung'), ('crash', 'clean'), ('normal', 'reused'), ('crash', 'gone')]:
            with self.subTest(mode=mode, fault=fault), patch.object(ui, 'probe'):
                app = Mock(pid=17)
                app.poll.return_value = None
                app.wait.return_value = {'hung': 1, 'clean': 0}.get(fault, int(mode == 'crash'))
                fresh = Mock(pid=17 if fault == 'reused' else 18)
                fresh.poll.return_value = 0 if fault == 'gone' else None
                with self.assertRaises(AssertionError):
                    driver.exit_and_reopen(mode, driver.RUNNING, app, lambda batch: fresh, lambda: {}, 'isolated', 'a'*32)
                self.assertEqual(app.kill.call_count, int(mode == 'crash'))

    def test_only_active_view_projects_controls_in_all_four_existing_comparisons(self):
        sim = self.fixture()
        sim.admit(dict(Operation=str(uuid.uuid4()), Target=sim.target))
        running = deepcopy(sim.run)
        projected = deepcopy(running)
        projected['Channels'][0]['CanPause'] = True
        self.assertEqual(ui.local_projection(running), projected)
        self.assertEqual(running, sim.run)
        self.assertIsNone(ui.local_projection(None))
        # Bind the negative samples to these call sites without importing the executing backend driver.
        source = Path(ui.__file__).read_text('utf-8')
        assertions = [n for n in ast.walk(ast.parse(source)) if isinstance(n, ast.Compare) and
                      isinstance(n.left, ast.Subscript) and ast.unparse(n.left.slice) == "'Active'" and
                      isinstance(n.comparators[0], ast.Call) and ast.unparse(n.comparators[0].func) == 'local_projection']
        self.assertEqual({ast.unparse(n.left.value) for n in assertions}, {'pending', 'shared', 'after'})
        self.assertEqual(len(assertions), 3)
        for node in assertions:
            self.assertEqual(ast.unparse(node), ast.unparse(node.left) + ' == local_projection(running)')
        backend = (HERE / 'check_backend.py').read_text('utf-8')
        target = 'assert call("snapshot")["Snapshot"]["Active"] == dict(running, Channels=[dict(lane, CanPause=True)])'
        self.assertEqual(backend.count(target), 1)
        self.assertIn('assert write("start", 3, op=op, Target=slot)["Run"] == running', backend)
        self.assertIn("assert call('history')['History'] == [running]", source)
        self.assertIn("for mode in ('normal', 'crash', 'reopen')", source)
        self.assertLess(source.index('exercise_plans(app.parent)'), source.index('exercise_phases(app.parent)'))
        self.assertLess(source.index('exercise_phases(app.parent)'), source.index('if not compatible:'))
        for key, bad in [('CanPause', False), ('CanResume', True), ('State', 'paused'), ('Claim', 'stale'),
                         ('CommandId', 'foreign'), ('Finished', 'early')]:
            stale = deepcopy(projected)
            stale['Channels'][0][key] = bad
            self.assertNotEqual(stale, ui.local_projection(running))
            standalone = dict(running, Channels=[dict(running['Channels'][0], CanPause=True)])
            self.assertEqual(standalone, projected)
            self.assertNotEqual(stale, standalone)

    def test_receipt_is_two_local_batches_and_exports_no_process_or_run_identifiers(self):
        receipt = self.receipt()
        report = evidence.validate(receipt, PACKAGE)
        self.assertEqual(report['coverage'], dict(batches=2, preflightInFlight=0, twoChannels=0, mediaAndInputRelease=0))
        for mode, case in receipt['cases'].items():
            self.assertEqual(set(report['localUi'][mode]['points']), set(evidence.PHASES))
            for key in ('host', 'epoch', 'operation', 'worker', 'workerStarted', 'claim', 'batch', 'opened', 'closed'):
                self.assertNotIn('"' + key + '"', json.dumps(report))
            self.assertNotIn(case['epoch'], json.dumps(report))
        scratch = self.root / 'scratch'
        scratch.mkdir()
        path = scratch / 'phase-counts.json'
        target = self.root / 'original-phases.json'
        with patch.object(ui, 'hosted_scratch', return_value=scratch), patch.object(evidence, 'identity', return_value=PACKAGE):
            path.write_text('{"package":{},"package":{}}')
            with self.assertRaises(ValueError):
                evidence.export()
            self.assertFalse(target.exists())
            path.write_text(json.dumps(receipt))
            evidence.export()
            self.assertEqual(json.loads(target.read_text()), report)
            with self.assertRaises(FileExistsError):
                evidence.export()

    def test_receipt_rejects_missing_mixed_or_malformed_evidence(self):
        source = self.receipt()
        for fault in ('missing', 'crossMode', 'wrongSha', 'wrongArtifact', 'wrongAttempt', 'bool', 'float',
                      'notReleased', 'workerAlive', 'lostUi', 'leak', 'mislabel', 'zeroId', 'extra', 'elapsed'):
            with self.subTest(fault=fault):
                data = deepcopy(source)
                case = data['cases']['crash']
                points = case['points']
                if fault == 'missing': del points[driver.WAITING]
                if fault == 'crossMode': case['batch'] = data['cases']['normal']['batch']
                if fault == 'wrongSha': data['package']['headSha'] = 'c' * 40
                if fault == 'wrongArtifact': data['package']['artifactId'] = 23
                if fault == 'wrongAttempt': data['package']['attempt'] = 2
                if fault == 'bool': case['final']['starts'] = True
                if fault == 'float': points[driver.RUNNING]['counts']['claims'] = 1.0
                if fault == 'notReleased': case['final']['lockReleased'] = 0
                if fault == 'workerAlive': points[driver.FINISHING]['counts']['workerExited'] = 0
                if fault == 'lostUi': points[driver.WAITING]['closed'] += 27
                if fault == 'leak': case['path'] = 'private'
                if fault == 'mislabel': points[driver.PREFLIGHT]['counts']['frontendExit'] = 0
                if fault == 'zeroId': case['host'] = 0
                if fault == 'elapsed': case['elapsedMs'] = True
                if fault == 'extra': data['cases']['simulated'] = case
                with self.assertRaises(ValueError):
                    evidence.validate(data, PACKAGE)


if __name__ == '__main__':
    unittest.main()
