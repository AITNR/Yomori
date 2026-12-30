"""Cross-boundary invariants for transfer and release. No real desktop input."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
RUST = ROOT / 'agent-rs/src'
APP = ROOT / 'src/Yomori.App/Services'


class TransferBoundaries(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runner = (RUST / 'runner.rs').read_text(encoding='utf-8-sig')
        cls.transfer = (RUST / 'runner_handoff.rs').read_text(encoding='utf-8-sig')

    def test_ticket_is_not_cleanup_proof(self):
        stop = self.runner.split('fn cleanup_for_stop(', 1)[1].split('fn cleanup_script_only(', 1)[0]
        self.assertNotIn('if self.stop.transfer_pending() { return;', stop)
        self.assertIn('if transfer && self.state.lock().unwrap().transfer_cleaned', stop)
        self.assertIn('if transfer || self.stop.is_script_only()', stop)
        self.assertLess(self.transfer.index('self.cleanup_script_only('), self.transfer.index('state.transfer_cleaned = true'))
        cleanup = self.runner.split('fn cleanup_script_only(', 1)[1].split('fn close_games_after_script_exit(', 1)[0]
        self.assertIn('stop_owned_script(', cleanup)
        self.assertNotIn('terminate_process_tree(', cleanup)

    def test_relay_keeps_original_until_verified_exit(self):
        relay = self.runner.split('self.track(worker, worker_pid', 1)[1].split('pid = worker_pid;', 1)[0]
        self.assertLess(relay.index('Some(ProcessStatus::Exited(_))'), relay.index('self.untrack(pid)'))
        self.assertIn('pending_launcher = Some(pid)', relay)
        self.assertIn('self.poll_tracked(launcher), Some(ProcessStatus::Exited(_))', self.runner)
        self.assertIn('state.tracked.len() == 1 && state.tracked[0].pid == pid', self.runner)

    def test_delayed_enter_cannot_outlive_normal_completion(self):
        tail = self.runner.split('if let Some(w)=worker {', 1)[1].split('self.record_candidates(task, &before);', 1)[0]
        self.assertNotIn('if seconds.is_some()', tail)
        self.assertLess(tail.index('enter_lock.lock()'), tail.index('cancel.store(true'))
        timer = self.runner.split('fn schedule_press_enter(', 1)[1]
        self.assertLess(timer.index('gate.lock()'), timer.index('if cancel.load('))
        self.assertLess(timer.index('if cancel.load('), timer.index('press_enter();'))

    def test_recovery_compares_quarantine_before_acquiring_writer(self):
        code = (APP / 'YomoriMcpServer.Handoff.cs').read_text(encoding='utf-8-sig')
        points = ['IdleProofFor(target)', 'VerifyIdleAsync(', 'CaptureEpoch(lease.Generation) != epoch',
                  'VerifiedIdle(target, proof)', 'BeginHandoff(target, lease.Parent)', 'VerifyIdleAsync(', 'Op = "task_handoff_v1"']
        at = 0
        for part in points:
            at = code.index(part, at) + len(part)

    def test_review_must_still_be_live(self):
        self.assertIn('t.item.0 == index && t.live()', self.transfer)
        self.assertIn('state.transfer.review = None;', self.transfer)
        self.assertIn('runner::handoff::', (ROOT / 'tools/ci_agent.ps1').read_text(encoding='utf-8-sig'))
