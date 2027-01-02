"""Offline checks for the A09 verifier. No application, UI automation or hosted evidence."""
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
import sys
import tempfile
import time
import unittest
from unittest.mock import Mock, patch
import uuid

TESTS = Path(__file__).resolve().parents[1]
if str(TESTS) not in sys.path:
    sys.path.insert(0, str(TESTS))
from OriginalUndoJourneyChecks import driver, evidence


def fixture():
    def queue(channel, seconds, tasks, waits):
        return dict(Channel=channel, Enabled=True, Tasks=tasks, Waits=[seconds] + waits,
                    EnabledEntries=[True] * len(tasks), BeforeConnect=[False] * len(tasks), Finish='keep')
    profile = dict(Policy=dict(HostPid=15, WizardPending=False), Version='config',
                   Channels=[dict(Id='remote')], Window={key: {} for key in driver.LAYOUT})
    task = dict(Id='main', Version=7, Children=[dict(Id='one', Name='same'), dict(Id='two', Name='same')])
    slot = dict(Id='slot', Time=None, Channels=['', 'remote'], Tasks=['', 'main', ''],
                Queues=[queue('', 7, ['', 'main'], [0]), queue('remote', 13, [''], [])])
    return dict(Revision=9, LastEdit=str(uuid.UUID(int=99)), Tasks=[task], Today=[slot], TodayScope='daily',
                Profile=profile, Position=dict(Epoch='epoch'), Active=None, Latest=None, Unresolved=None,
                Agents=[], Automatic=False)


def transitions():
    # Independent forward mutation and bounded snapshot stack, with equal child display names.
    before, stack = fixture(), []
    for index in range(1, 42):
        operation = uuid.UUID(int=index)
        intent = dict(Method='task-edit', Operation=str(operation), Revision=before['Revision'], Version='config')
        after = deepcopy(before)
        result = None
        if index <= 21:
            stack.append((str(operation), before))
            stack = stack[-20:]
            if index % 2:
                slot, = after['Today']
                source, target = sorted(slot['Queues'], key=lambda q: -len(q['Tasks']))
                for field in ('Tasks', 'Waits', 'EnabledEntries', 'BeforeConnect'):
                    target[field].append(source[field].pop())
                slot['Tasks'] = [x for q in slot['Queues'] for x in q['Tasks']]
            else:
                result = 'main'
                after['Tasks'][0]['Children'].reverse()
        else:
            head, saved = stack.pop()
            intent.update(Method='undo', Target=uuid.UUID(head).hex)
            after = deepcopy(saved)
        changed = after['Tasks'][0]['Children'] != before['Tasks'][0]['Children']
        after['Tasks'][0]['Version'] = before['Tasks'][0]['Version'] + int(changed)
        after.update(Revision=before['Revision'] + 1, LastEdit=stack[-1][0] if stack else None)
        entry = dict(Intent=intent, Revision=after['Revision'], ObjectId=result, State='completed', Error=None, Run=None)
        yield before, after, entry, operation.hex, index
        before = after


class JourneyChecks(unittest.TestCase):
    def replay(self, corrupt=None, at=28):
        heads, counts = [], Counter()
        for before, after, entry, op, i in transitions():
            if corrupt and i == at:
                corrupt(after, entry)
            counts[driver.check_step(fixture(), before, after, entry, op, heads, i)] += 1
        self.assertEqual(counts, dict(moves=11, childReorders=10, undoSteps=20))
        self.assertEqual(heads, [uuid.UUID(int=1).hex])
        self.assertIsNone(after['LastEdit'])

    def test_independent_21_save_20_pop_model(self):
        self.replay()

    def test_reject_lost_identity_location_or_order_even_with_correct_revision(self):
        for change in (lambda v, r: v['Tasks'][0]['Children'].reverse(),
                       lambda v, r: v['Tasks'][0]['Children'][0].update(Id='other'),
                       lambda v, r: v['Tasks'][0].update(Version=1),
                       lambda v, r: v['Today'][0]['Queues'].reverse(),
                       lambda v, r: v['Today'][0]['Queues'][1]['Tasks'].reverse(),
                       lambda v, r: v['Today'][0]['Queues'][1].update(Channel='other'),
                       lambda v, r: v['Today'][0]['Queues'][0].update(Finish='disconnect'),
                       lambda v, r: v['Today'][0]['Queues'][0].update(Waits=[0]),
                       lambda v, r: v['Profile']['Window'].update(SurfaceMainChannel='remote'),
                       lambda v, r: v['Profile']['Policy'].update(HostPid=17),
                       lambda v, r: v['Position'].update(Epoch='second'),
                       lambda v, r: v.update(Latest={'batch': 1}),
                       lambda v, r: v.update(Automatic=True)):
            with self.subTest(line=change.__code__.co_firstlineno), self.assertRaises(ValueError):
                self.replay(change)

    def test_reject_wrong_operation_head_or_no_eviction(self):
        for at, change in ((1, lambda v, r: r['Intent'].update(Method='move-entry')),
                           (2, lambda v, r: r['Intent'].update(Method='move-child')),
                           (2, lambda v, r: r.update(ObjectId='unrelated')),
                           (12, lambda v, r: v.update(Revision=500)),
                           (21, lambda v, r: v.update(LastEdit=str(uuid.UUID(int=20)))),
                           (22, lambda v, r: r.update(State='pending')),
                           (23, lambda v, r: r['Intent'].update(Operation=str(uuid.UUID(int=3)))),
                           (30, lambda v, r: r['Intent'].update(Target=uuid.UUID(int=10).hex)),
                           (39, lambda v, r: r['Intent'].update(Version='stale')),
                           (40, lambda v, r: v.update(LastEdit=None)),
                           (41, lambda v, r: v.update(LastEdit=str(uuid.UUID(int=1))))):
            with self.subTest(index=at), self.assertRaises(ValueError):
                self.replay(change, at)

    def test_journey_will_not_retry_a_missing_ui_action_or_write_through_control(self):
        call = Mock(return_value={'Snapshot': fixture()})
        with tempfile.TemporaryDirectory() as folder, patch.object(driver, 'probe', side_effect=TimeoutError) as action:
            with self.assertRaises(TimeoutError):
                driver.journey(None, Path(folder), call, fixture(), time.monotonic() + 30)
            call.assert_called_once_with('snapshot')
            action.assert_called_once()

    def test_deadline_cannot_emit_proof(self):
        with self.assertRaises(ValueError):
            driver.remaining(time.monotonic() - 1)

    def test_original_controls_and_entry_order(self):
        probe = Path(__file__).with_name('probe.ps1').read_text('utf-8')
        for marker in ('../check_workspace_ui.ps1', 'BoardDailyMode', 'BoardEntry-daily-', '移动到其他通道',
                       'BoardSave', '下移', '保存更改', '更新共享任务？', '撤销上次保存的编排或任务调整',
                       '撤销上次保存的调整？', 'Invoke-Control $savedUndo', '$button.Current.IsEnabled'):
            self.assertIn(marker, probe)
        self.assertNotIn('Yomori.Control', probe)
        source = (TESTS / 'check_workspace_ui.py').read_text('utf-8')
        self.assertLess(source.index('exercise_phases(app.parent)'), source.index('exercise_undo(app.parent)'))
        self.assertLess(source.index('exercise_undo(app.parent)'), source.index('if not compatible:'))


class ReceiptChecks(unittest.TestCase):
    def setUp(self):
        self.package = dict(runId=1, attempt=1, artifactId=8, artifactSha256='a' * 64, headSha='f' * 40, version='1.2.3')
        self.report = dict(self.package, counts=evidence.EXPECTED.copy())

    def test_exact_whitelist_and_primitive_types(self):
        evidence.validate(self.report, self.package)
        for fields in (dict(undoSteps=19), dict(checkedRevisions=40), dict(moves=10), dict(childReorders=10.0),
                       dict(exhausted=1), dict(exhausted=False), dict(unexpectedStarts=False),
                       dict(unexpectedStarts=1), dict(extra='unapproved')):
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                evidence.validate(dict(self.report, counts=dict(evidence.EXPECTED, **fields)), self.package)
        for fields in (dict(attempt=True), dict(runId=1.0), dict(artifactId=9), dict(headSha='c' * 40), dict(extra=0)):
            with self.assertRaises(ValueError):
                evidence.validate(dict(self.report, **fields), self.package)

    def test_reject_stale_input_or_output_and_duplicate_keys(self):
        with tempfile.TemporaryDirectory() as folder:
            scratch = Path(folder).resolve() / 'scratch'
            scratch.mkdir()
            source = scratch / 'undo-counts.json'
            target = scratch.parent / 'original-undo.json'
            with patch.object(evidence, 'hosted_scratch', return_value=scratch), patch.object(evidence, 'identity', return_value=self.package):
                source.write_text('{"attempt":1,"attempt":1}', encoding='ascii')
                with self.assertRaisesRegex(ValueError, 'duplicate'):
                    evidence.export()
                self.assertFalse(target.exists())
                with self.assertRaises(ValueError):
                    evidence.record(scratch, self.package, evidence.EXPECTED)
                source.write_text(json.dumps(self.report), encoding='ascii')
                target.write_text('older', encoding='ascii')
                with self.assertRaises(FileExistsError):
                    evidence.export()
                self.assertEqual(target.read_text('ascii'), 'older')


if __name__ == '__main__':
    unittest.main()
