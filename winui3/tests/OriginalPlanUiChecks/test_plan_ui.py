"""In-process simulations only. No real process, window, network or approval file."""
from contextlib import ExitStack
from datetime import datetime, timedelta
import json
import os
from pathlib import Path
from types import SimpleNamespace
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from OriginalPlanUiChecks import driver


class PlanTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        temp = Path(stack.enter_context(tempfile.TemporaryDirectory())).resolve()
        self.scratch = temp / 'rollback-7-3'
        self.root = self.scratch / 'candidate/app'
        self.counts = self.scratch / 'plan-counts.json'
        self.worker = temp / 'ui-worker'
        self.worker.mkdir()
        for name in driver.WORKER:
            (self.worker / name).write_text(name)
        for name in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'):
            file = self.root / name
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_text('inert')
        self.base = temp / 'Yomori'
        (self.base / 'HostWorkspaces').mkdir(parents=True)
        env = dict(LOCALAPPDATA=str(temp), PACKAGE_VERSION='1.2.3', PACKAGE_ID='42', GITHUB_SHA='b' * 40,
                   GITHUB_RUN_ID='7', GITHUB_RUN_ATTEMPT='3', PACKAGE_DIGEST='a' * 64)
        stack.enter_context(patch.dict(os.environ, env, clear=True))
        candidate = self.root.parent
        for name in driver.delivery.package_names('1.2.3').values():
            (candidate / name).write_text('fixture')
        (candidate / 'app-package.zip').write_text('zip')
        env['PACKAGE_DIGEST'] = driver.delivery.digest(candidate / 'app-package.zip')
        manifest = driver.delivery.record(candidate, env)
        (temp / 'original-delivery.json').write_text(json.dumps(manifest))
        (candidate / 'verified.json').write_text(json.dumps({k: v['sha256'] for k, v in manifest['files'].items()}))
        self.guard = stack.enter_context(patch.object(driver.ui, 'hosted_scratch', return_value=self.scratch))
        self.launch = stack.enter_context(patch.object(driver.subprocess, 'Popen', side_effect=self.open_process))
        stack.enter_context(patch.object(driver.subprocess, 'CREATE_NO_WINDOW', 0, create=True))
        stack.enter_context(patch.object(driver.subprocess, 'run', side_effect=self.request))
        stack.enter_context(patch.object(driver.ui, 'probe', side_effect=self.probe))
        self.now = datetime(2027, 1, 2, 23, 57, 37)
        self.first, self.due = driver.slots(self.now)
        clock = stack.enter_context(patch.object(driver, 'datetime', wraps=datetime))
        clock.now.side_effect = lambda: self.now
        stack.enter_context(patch.object(driver, 'time', SimpleNamespace(sleep=self.advance,
                                                                         monotonic=lambda: self.now.timestamp())))
        digest, ordinary = driver.delivery.digest, driver.ordinary
        # Model the read-only result in memory. Never construct or copy an approval record.
        self.grant = None
        self.authority = lambda path: path.name == 'scheduled-plans.protected'
        stack.enter_context(patch.object(driver, 'ordinary', lambda p: p if self.authority(p) else ordinary(p)))
        stack.enter_context(patch.object(driver.delivery, 'digest', lambda p: self.grant if self.authority(p) else digest(p)))
        self.host = self.app = None
        self.boots = self.denials = 0
        self.revision = self.sequence = 0
        self.slots, self.tasks, self.runs = [], [], []
        self.warning = self.latest = self.active = None
        self.window = dict(Maximized=False, PlacementVersion=None)
        self.pending, self.automatic = True, False
        self.modes = []
        self.fault = ''

    def open_process(self, cmd, **options):
        child = Mock(pid=100 + self.boots)
        child.poll.return_value = None
        child.wait.return_value = 0
        if cmd[0] == str(self.root / 'Yomori.exe'):
            self.assertIsNone(self.host.poll())
            self.app = child
            return child
        self.assertEqual(cmd[:2], [str(self.root / 'server/Yomori.Host.exe'), '--workspace'])
        self.assertEqual(len(cmd), 3)
        self.assertTrue(self.host is None or self.host.poll() == 0)
        self.boots += 1
        self.directory = self.base / 'HostWorkspaces' / cmd[2]
        self.starts = self.directory / 'scripts/starts.txt'
        self.config = self.directory / 'config.json'
        self.calendar = self.directory / 'daily_orchestration.v2.json'
        if self.boots == 1:
            self.config.write_text('unchanged')
            self.calendar.write_text(json.dumps(dict(Runs=[])))
        self.host = child
        self.epoch = str(uuid.uuid4())
        self.warning = driver.DISABLED if self.boots == 3 and self.fault != 'restored' else None
        return child

    def probe(self, app, workspace, mode, extra=''):
        self.assertIs(app, self.app)
        self.assertEqual(workspace, self.directory.name)
        self.modes.append(mode)
        if mode == 'plan-select':
            self.assertEqual(extra, '23:59,00:00')
            self.grant = 'digest'
            self.warning = '长期计划授权已保存，当前未生效。'
            if self.fault == 'late':
                self.now = self.first + timedelta(seconds=1)
            return
        if mode == 'plan-close':
            record = dict(Revision=str(uuid.uuid4()), X=0, Y=0, Width=900, Height=600, Maximized=True)
            path = self.directory / 'window-placement.json'
            path.write_text(json.dumps(record))
            self.window = dict(record, PlacementVersion=driver.delivery.digest(path).upper())
            if self.fault == 'config':
                self.config.write_text('changed')
            if self.fault == 'grant':
                self.grant = 'changed'
            if self.fault == 'dll':
                (self.directory / 'scripts/HostWorker.dll').write_text('changed')
        else:
            self.assertEqual(mode, 'plan-revoke')
            self.assertEqual(extra, '23:59,00:00,' + self.latest['Batch'])
            self.grant = None
            self.warning = driver.DISABLED
        app.poll.return_value = 0

    def advance(self, seconds):
        self.assertEqual(self.app.poll(), 0)
        self.assertEqual(self.boots, 2)
        old = self.now
        self.now += timedelta(seconds=seconds)
        if old < self.first <= self.now:
            if self.fault != 'missed':
                self.warning = driver.REFUSED
                self.sequence += 1
            if self.fault == 'wrong-epoch':
                self.epoch = str(uuid.uuid4())
            if self.fault == 'premature':
                self.starts.write_text('1')
        if self.fault == 'exit' and self.now > self.first + timedelta(seconds=35):
            self.host.poll.return_value = 1
        if old < self.due <= self.now:
            self.starts.write_text('123\n' * (2 if self.fault == 'duplicate' else 1))
            stamp = self.now.astimezone().isoformat()
            self.active = dict(Operation=str(uuid.uuid4()), Slot='00:00', Batch=uuid.uuid4().hex,
                               State='running', Started=stamp, Claim='valid')
            row = dict(ChannelId='', Day=self.now.date().isoformat(), Time='00:00', SlotId='00:00',
                       Token='wrong' if self.fault == 'claim' else 'valid', BatchId=self.active['Batch'],
                       TaskNames=[driver.TASK], Status='dispatched', ClaimedAt=stamp)
            self.calendar.write_text(json.dumps(dict(Runs=[row])))

    def request(self, cmd, **options):
        self.assertEqual(cmd, [str(self.root / 'client/Yomori.Control.exe'), self.directory.name, 'request'])
        c = json.loads(options['input'])
        method = c['Method']
        position = dict(Epoch=self.epoch, Sequence=self.sequence)
        reply = dict(Position=position, Error=None, ObjectId=None, Run=None)
        if method == 'snapshot':
            if self.active and (self.directory / 'scripts/finish.flag').exists():
                lane = dict(Channel='', Claim='valid', State='completed')
                self.latest = dict(self.active, Channel='', Channels=[lane], Finished=self.now.isoformat(), State='completed')
                self.runs.append(self.latest)
                self.active = None
            policy = dict(HostPid=self.host.pid, Mcp='off', WizardPending=self.pending, AgentEnabled=False,
                          DesktopEnabled=False, Replay=False, AgentReplay=False, AgentRepair=False, Shots=False,
                          AutoConnect=False, SessionFinish=False)
            profile = dict(Version='fixed', Policy=policy, Window=self.window)
            reply['Snapshot'] = dict(Position=position, Profile=profile, Revision=self.revision, Automatic=self.automatic,
                                     Active=self.active, Latest=self.latest, Warning=self.warning, Tasks=self.tasks,
                                     Today=self.slots, TodayScope='daily', TodayKey=self.now.date().isoformat(),
                                     CanRunLocal=self.boots == 2 and self.fault == 'broad', AllowInput=False,
                                     AllowGraphics=False, Maintenance=False, Unresolved=None)
        elif method == 'start':
            self.denials += 1
            reply['Error'] = dict(Code='denied', Stage='preflight', MayHaveApplied=False)
        elif method in ('complete-wizard', 'save-task', 'save-slot', 'automatic'):
            self.assertEqual(c['Revision'], self.revision)
            if method == 'complete-wizard':
                self.pending = False
            elif method == 'save-task':
                self.tasks.append(dict(Id='only', Name=c['Name'], Executable=c['Executable'], Enabled=True, Children=[]))
                reply['ObjectId'] = 'only'
            elif method == 'save-slot':
                queue = dict(Channel='', Enabled=True, Tasks=[c['Name']], Finish='keep')
                self.slots.append(dict(Id=c['Time'], Time=c['Time'], Queues=[queue]))
                reply['ObjectId'] = c['Time']
            else:
                self.automatic = c['Enabled']
            self.revision += 1
            reply['Revision'] = self.revision
        elif method == 'history':
            reply['History'] = self.runs
        elif method == 'stats-page':
            reply.update(ObjectId=c['Target'], Run=self.latest, More=False,
                         Activity=[dict(Channel='', Name=driver.TASK, State='completed')])
        elif method == 'shutdown':
            self.assertEqual(self.app.poll(), 0)
            self.host.poll.return_value = 0
        else:
            self.assertEqual(method, 'prepare-shutdown')
        return SimpleNamespace(returncode=3 if reply['Error'] else 0, stdout=json.dumps(reply))

    def test_midnight_lifecycle_numbers_only(self):
        driver.exercise_plans(self.root)
        self.assertEqual(self.modes, ['plan-select', 'plan-close', 'plan-revoke'])
        self.assertEqual(self.denials, 4)
        driver.reports.export()
        exported = json.loads((self.scratch.parent / 'original-plan.json').read_text())
        self.assertEqual(exported, json.loads(self.counts.read_text()))
        self.assertEqual(exported['counts'], dict(unselectedClaims=0, selectedClaims=1, starts=1,
                                                                  settlements=1, taskStats=1, epochs=3,
                                                                  revokedRestartClaims=0))
        self.assertFalse(driver.ui.binding_path(self.base, self.root).exists())
        self.assertFalse((self.directory / 'scheduled-plans.protected').exists())

    def test_unhosted_stops_before_launch(self):
        self.guard.side_effect = SystemExit
        with self.assertRaises(SystemExit):
            driver.exercise_plans(self.root)
        self.launch.assert_not_called()

    def test_export_rejects_missing_extra_mismatched_or_non_integer_evidence(self):
        output = self.scratch.parent / 'original-plan.json'
        with self.assertRaises(FileNotFoundError):
            driver.reports.export()
        data = dict(driver.reports.identity(self.scratch), counts=driver.reports.EXPECTED)
        cases = [dict(data, **{k: v}) for k, v in dict(runId=8, attempt=1, headSha='c' * 40, version='2.0.0',
                 artifactId=43, artifactSha256='d' * 64, path='extra').items()]
        cases += [dict(data, counts=dict(data['counts'], **{k: v})) for k, v in (
            ('starts', 2), ('starts', True), ('epochs', 3.0), ('unselectedClaims', 1), ('selectedClaims', 0),
            ('revokedRestartClaims', 1), ('taskStats', 0), ('settlements', 0), ('batch', 1))]
        cases.append(dict(data, counts={}))
        for index, case in enumerate(cases):
            self.counts.write_text(json.dumps(case))
            with self.subTest(index=index), self.assertRaises(ValueError):
                driver.reports.export()
            self.assertFalse(output.exists())
        self.counts.write_text('{"counts":{},"counts":{}}')
        with self.assertRaises(ValueError):
            driver.reports.export()
        self.counts.write_text(json.dumps(data))
        (self.root.parent / 'app-package.zip').write_text('changed')
        with self.assertRaises(ValueError):
            driver.reports.export()
        self.assertFalse(output.exists())

    def test_checkout_mismatch(self):
        os.environ['GITHUB_SHA'] = 'f' * 40
        with self.assertRaises(ValueError):
            driver.exercise_plans(self.root)
        self.launch.assert_not_called()

    def test_inherited_launch_approval_rejected(self):
        os.environ['YOMORI_PROGRAM_APPROVAL'] = 'unexpected'
        with self.assertRaises(AssertionError):
            driver.exercise_plans(self.root)
        self.launch.assert_not_called()

    def test_foreign_image_not_staged(self):
        (self.worker / 'Other.exe').touch()
        with self.assertRaises(AssertionError):
            driver.exercise_plans(self.root)
        self.launch.assert_not_called()

    def rejected(self, fault, boots):
        self.fault = fault
        with self.assertRaises((AssertionError, ValueError)):
            driver.exercise_plans(self.root)
        self.assertEqual(self.boots, boots)
        self.assertFalse(self.counts.exists())
        self.assertFalse(driver.ui.binding_path(self.base, self.root).exists())

    def test_main_config_changed_on_close(self):
        self.rejected('config', 1)

    def test_grant_rewritten_on_close(self):
        self.rejected('grant', 1)

    def test_managed_payload_replaced_before_restart(self):
        self.rejected('dll', 1)

    def test_manual_privilege_widened(self):
        self.rejected('broad', 2)

    def test_restart_after_first_minute(self):
        self.rejected('late', 2)

    def test_no_explicit_refusal(self):
        self.rejected('missed', 2)

    def test_epoch_changed_before_refusal(self):
        self.rejected('wrong-epoch', 2)

    def test_early_start(self):
        self.rejected('premature', 2)

    def test_exit_between_slots(self):
        self.rejected('exit', 2)

    def test_duplicate_start(self):
        self.rejected('duplicate', 2)

    def test_wrong_claim(self):
        self.rejected('claim', 2)

    def test_missing_revocation_after_restart(self):
        self.rejected('restored', 3)


if __name__ == '__main__':
    unittest.main()
