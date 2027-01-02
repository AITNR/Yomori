"""Offline ordering model and source checks. No Host, pipe or system power API."""
from itertools import permutations
from pathlib import Path
import unittest


TESTS = Path(__file__).resolve().parents[1]
SRC = TESTS.parent / 'src'
VM = SRC / 'Yomori.App' / 'ViewModels'
HOST = SRC / 'Yomori.Host'


def read(folder, name):
    return (folder / name).read_text(encoding='utf-8-sig')


def section(source, start, end):
    return source.split(start, 1)[1].split(end, 1)[0]


class DraftVeto(unittest.TestCase):
    def test_deadline_with_history_reply_outstanding(self):
        # Host has already released history. The frontend gate is held until the reply.
        for remaining in (1, 500, 2299):
            observed, proof, history, draft = 0, 50, 100, 200
            tick = draft + remaining
            release = 3000
            self.assertTrue(observed < proof < history < draft < tick < release)
            self.assertLess(tick - observed, 2500)
            self.assertGreater(max(draft, release), tick)
            self.assertLess(draft, tick)

    def test_interleavings_after_a_successful_first_veto(self):
        # Same batch and observation. Compare an untouched proof, clearing just its
        # confirmation and invalidating the observation as well. No OS calls.
        def deadline(order, confirmed, invalidate):
            pending = {'power', 'exit'}
            observed = True
            for action in order:
                if action == 'proof' and observed:
                    confirmed = True
                elif action in pending:
                    pending.remove(action)
                    if invalidate != 'none':
                        confirmed = False
                    if invalidate == 'observation':
                        observed = False
                elif action == 'tick':
                    if confirmed and pending:
                        return 'power' if 'power' in pending else 'exit'
                    return None

        for initial in (False, True):
            for order in permutations(('power', 'exit', 'proof', 'tick')):
                first = min(order.index('power'), order.index('exit'))
                if order.index('tick') > first:
                    self.assertIsNone(deadline(order, initial, 'observation'), order)
                else:
                    self.assertEqual(deadline(order, initial, 'observation'), deadline(order, initial, 'none'), order)
        for first, remaining in permutations(('power', 'exit')):
            self.assertEqual(deadline((first, 'tick'), True, 'none'), remaining)
            self.assertEqual(deadline((first, 'proof', 'tick'), False, 'confirmation'), remaining)
            self.assertIsNone(deadline((first, 'proof', 'tick'), False, 'observation'))

    def test_production_veto_is_private_and_pinned(self):
        session = read(VM, 'HostSession.cs')
        fast = read(VM, 'HostSession.DraftVeto.cs')
        normal = read(VM, 'HostSession.Countdown.cs')
        self.assertIn('if (first) ProtectNewDraft()', session)
        self.assertLess(session.index('ValidateSnapshot(view, Current)'), session.index('ObserveCountdowns(view)'))
        self.assertLess(session.index('ObserveCountdowns(view)'), session.index('await ConfirmIdleAsync('))
        for marker in ('_shutdown.BeginVeto', '_autoExit.BeginVeto', 'session._countdownConnection == veto.Connection',
                       'veto.Matches(live, Batch(live))', 'Cancel(veto.Batch), veto.Position.Epoch',
                       'reply.Position.Sequence >= veto.Position.Sequence', 'reply.Position.Epoch == veto.Position.Epoch',
                       'reply.Error == null', '_pid == current.HostPid', '_started == current.Started'):
            self.assertIn(marker, fast)
        self.assertEqual(fast.count('CurrentVeto(session, veto)'), 2)
        for forbidden in ('_gate.', 'RefreshAsync(', 'AttachAsync(', 'ReadAsync(', 'confirm-idle', 'Journal.', 'SendEmergencyAsync('):
            self.assertNotIn(forbidden, fast)
        self.assertIn('return (fresh, Warning)', normal)
        self.assertIn('可能已提交', normal)
        self.assertIn('next = PublishCountdowns(next)', read(VM, 'HostSession.Emergency.cs'))

    def test_real_dispatch_invalidates_only_after_validation(self):
        host = read(HOST, 'HostState.cs')
        power = read(HOST, 'HostState.Shutdown.cs')
        self.assertIn('return CancelShutdown(id, c, peer)', host)
        exit_branch = section(host, 'case "cancel-auto-exit":', 'case "changes":')
        power_branch = section(power, 'private Reply CancelShutdown(', 'private void ClearCountdown(')
        for body, mutation in ((exit_branch, 'CancelAutoExit();'), (power_branch, 'ClearCountdown(')):
            self.assertLess(body.index('"invalid"'), body.index('"stale"'))
            self.assertLess(body.index('"stale"'), body.index('InvalidateIdleObservation(peer,'))
            self.assertLess(body.index('InvalidateIdleObservation(peer,'), body.index(mutation))
            self.assertNotIn('CancelPostRunActions()', body)
        invalidate = section(power, 'private void InvalidateIdleObservation(', 'private Reply CancelShutdown(')
        for marker in ('_frontends.TryGetValue(peer', 'view.Batch == batch', 'ReadFrontend(peer) == view.Created',
                       'Batch = null, Confirmed = null'):
            self.assertIn(marker, invalidate)
        self.assertNotIn('.Remove(', invalidate)
        self.assertIn('view.Batch != c.Target', power)
        self.assertIn('view.Batch != batch || view.Confirmed is not long proof', power)
        self.assertLess(power.index('ClearCountdown("shutdown-submitted")'), power.index('RequestPowerOff()'))

    def test_both_fixture_entries_are_live(self):
        for folder, call in (('HostSessionChecks', 'await DraftVetoChecks.RunAsync(root, Check);'),
                             ('HostShutdownChecks', 'CheckIdleObservationVeto();')):
            self.assertEqual(read(TESTS / folder, 'Program.cs').count(call), 1)
            self.assertIn("'" + folder + "'", read(TESTS.parent / 'tools', 'ci_checks.ps1'))


if __name__ == '__main__':
    unittest.main()
