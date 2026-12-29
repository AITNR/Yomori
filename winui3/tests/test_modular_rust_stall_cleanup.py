"""P8 Rust job exit evidence guards. No Rust, process or Windows API is executed."""

from pathlib import Path
import re
import unittest

if __package__:
    from . import test_modular_script_lifecycle as lifecycle
else:
    import test_modular_script_lifecycle as lifecycle

AGENT = Path(__file__).resolve().parents[1] / "agent-rs/src"


def mask_rust(text):
    return re.sub(r'''//[^\n]*|/\*.*?\*/|'(?:\\.|[^'\\\n])'|"(?:\\.|[^"\\])*"''', ' ', text, flags=re.S)


def compact(text):
    return "".join(text.split())


def method(code, name):
    return lifecycle.method(mask_rust(code), name)


class RustStallExitEvidence(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.job = (AGENT / "proc_stall.rs").read_text(encoding="utf-8-sig")
        cls.runner = (AGENT / "runner.rs").read_text(encoding="utf-8-sig")

    def check_members(self, code):
        text = compact(mask_rust(code))
        self.assertIn("constMAX_MEMBER_PINS:usize=1024;", text)
        self.assertIn("member_pins:Mutex<HashMap<u32,OwnedHandle>>", text)
        self.assertEqual(text.count("member_pins:Default::default()"), 1)
        self.assertIn("fnIsProcessInJob(process:isize,job:isize,result:*muti32)->i32;", text)
        pin = method(code, "pin_member")
        lifecycle.ordered(pin, "OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid)",
                          "let process_handle = raw(&process);", "GetProcessId(process_handle) } != pid",
                          "IsProcessInJob(process_handle, raw(&self.handle), &mut in_job) } == 0",
                          "if in_job == 0", "GetProcessTimes(process_handle, &mut created, &mut exited, &mut kernel, &mut user)",
                          "if created == 0 || created > observed_at", "Ok(process)")
        for token in ("PROCESS_TERMINATE", "TerminateProcess(", "TerminateJobObject(", "kill_by_pid("):
            self.assertNotIn(token, pin)
        capture = method(code, "capture_members")
        lifecycle.ordered(capture, "let ids = match self.list()", "Err(error) => { if deadline.is_some() { self.invalidate(); }",
                          "return Err(", "let observed_at = file_time_now();", "let roots = self.roots.lock().unwrap();",
                          "let mut members = self.member_pins.lock().unwrap();", "for pid in ids.iter().copied()",
                          "if roots.contains_key(&pid) || members.contains_key(&pid) { continue; }",
                          "if deadline.is_some_and(|end| Instant::now() >= end)", "if members.len() >= MAX_MEMBER_PINS",
                          "match self.pin_member(pid, observed_at)", "Ok(process) => { members.insert(pid, process); }",
                          "Err(error) => { first_error.get_or_insert_with(", "if let Some(error) = first_error { self.invalidate(); Err(error) } else { Ok(ids) }")
        self.assertEqual(capture.count("member_pins.lock()"), 1)
        for token in ("members.clear()", "members.remove(", "TerminateProcess(", "TerminateJobObject(", "PROCESS_TERMINATE"):
            self.assertNotIn(token, capture)
        self.assertNotIn("member_pins.lock().unwrap().clear()", text)

    def test_exact_job_membership_pins_are_bounded_and_uncertainty_is_sticky(self):
        self.check_members(self.job)

    def check_barrier(self, code, runner):
        self.assertEqual(method(code, "exit_signals_ready"), "remaining_empty&&roots_exited&&members_exited")
        self.assertEqual(method(code, "summarize_pin_waits"),
                         "letmutall_exited=true;letmutknown=true;forwaitinwaits{matchwait{WAIT_OBJECT_0=>{},"
                         "WAIT_TIMEOUT=>{all_exited=false;}_=>{all_exited=false;known=false;}}}(all_exited,known)")
        wait = method(code, "pins_signaled")
        lifecycle.ordered(wait, "summarize_pin_waits(pins.values().map(|process| unsafe { WaitForSingleObject(raw(process), 0)",
                          "if !known { self.invalidate(); }", "all_exited")
        barrier = method(code, "empty")
        lifecycle.ordered(barrier, "if !self.complete() { return false; }", "let Ok(remaining) = self.capture_members(None) else { return false; };",
                          "let roots_exited = self.pins_signaled(&self.roots.lock().unwrap());",
                          "let members_exited = self.pins_signaled(&self.member_pins.lock().unwrap());",
                          "self.complete() && exit_signals_ready(remaining.is_empty(), roots_exited, members_exited)")
        for token in ("TerminateProcess(", "TerminateJobObject(", "PROCESS_TERMINATE", "cleanup()"):
            self.assertNotIn(token, barrier)
        runner_code = mask_rust(runner)
        impl_runner = re.search(r"\bimpl\s+Runner\s*\{", runner_code)
        self.assertIsNotNone(impl_runner)
        runner_body = lifecycle.block(runner_code, impl_runner.start(), compact=False)
        lifecycle.ordered(lifecycle.method(runner_body, "has_stall_barrier"),
                          "j.as_ref().is_some_and(|j|j.empty()) && w.as_ref().is_none_or(|w|w.is_finished())",
                          "*blocked=None", "blocked.is_some()")
        self.assertIn("prior.retain(|p|!p.as_ref().is_some_and(|j|j.empty()))", compact(runner_body))

    def test_retained_and_cross_command_barriers_require_original_signaled_handles(self):
        self.check_barrier(self.job, self.runner)

    def check_cleanup(self, code):
        cleanup = method(code, "cleanup")
        lifecycle.ordered(cleanup, "self.seal();", "let _launch = self.launching.lock().unwrap();",
                          "let deadline = Instant::now() + Duration::from_secs(10);",
                          "let mut evidence_error = self.capture_members(Some(deadline)).err();",
                          "let termination_error = if unsafe { TerminateJobObject(raw(&self.handle), 1) } == 0",
                          "for root in self.roots.lock().unwrap().values() { unsafe { TerminateProcess(raw(root), 1) }; }",
                          "if let Some(error) = termination_error { return Err(error); }", "loop {",
                          "let remaining = match self.capture_members(Some(deadline))", "Err(error) => { evidence_error.get_or_insert(error); None }",
                          "let roots_exited = self.pins_signaled(&self.roots.lock().unwrap());",
                          "let members_exited = self.pins_signaled(&self.member_pins.lock().unwrap());",
                          "if exit_signals_ready(remaining.as_ref().is_some_and(|ids| ids.is_empty()), roots_exited, members_exited) && Instant::now() < deadline",
                          "return if self.complete() { Ok(()) } else { Err(evidence_error.unwrap_or_else(",
                          "if Instant::now() >= deadline { return Err(",
                          "Duration::from_millis(25).min(deadline.saturating_duration_since(Instant::now()))")
        self.assertEqual(cleanup.count("TerminateProcess("), 1)
        self.assertEqual(cleanup.count("TerminateJobObject("), 1)
        self.assertEqual(cleanup.count("Ok(())"), 1)
        self.assertEqual(cleanup.count("Duration::from_secs(10)"), 1)
        fixture = method(code, "cleanup_terminates_descendants_started_during_the_attempt")
        lifecycle.ordered(fixture, "let result = job.cleanup();", "assert!(result.is_ok()", "assert!(root.try_wait().unwrap().is_some());",
                          "assert!(job.member_pins.lock().unwrap().contains_key(&child_pid)",
                          "assert_eq!(unsafe { WaitForSingleObject(raw(&child), 0) }, WAIT_OBJECT_0);", "assert!(job.empty());")
        matrix = method(code, "empty_job_accounting_is_not_process_exit_evidence")
        lifecycle.ordered(matrix, "summarize_pin_waits([WAIT_OBJECT_0, WAIT_TIMEOUT])", "assert!(!pending && known)",
                          "!exit_signals_ready(true, true, pending)", "summarize_pin_waits([WAIT_OBJECT_0, WAIT_OBJECT_0])",
                          "later && known && exit_signals_ready(true, true, later)", "summarize_pin_waits([WAIT_OBJECT_0, WAIT_FAILED])",
                          "assert!(!unknown && !known)", "job.invalidate();", "assert!(!job.empty()")

    def test_cleanup_captures_before_termination_and_uses_one_deadline(self):
        self.check_cleanup(self.job)

    def test_rust_stall_proof_mutations_are_rejected(self):
        mutations = (
            ("OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid)",
             "OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE | PROCESS_TERMINATE, 0, pid)", self.check_members),
            ("IsProcessInJob(process_handle, raw(&self.handle), &mut in_job)", "GetProcessId(process_handle)", self.check_members),
            ("if deadline.is_some() { self.invalidate(); }", "self.invalidate();", self.check_members),
            ("if let Some(error) = first_error {\n            self.invalidate();", "if let Some(error) = first_error {", self.check_members),
            ("remaining_empty && roots_exited && members_exited", "remaining_empty && roots_exited", lambda code: self.check_barrier(code, self.runner)),
            ("WAIT_TIMEOUT => { all_exited = false; }", "WAIT_TIMEOUT => {}", lambda code: self.check_barrier(code, self.runner)),
            ("self.complete() && exit_signals_ready(remaining.is_empty(), roots_exited, members_exited)",
             "self.complete() && remaining.is_empty()", lambda code: self.check_barrier(code, self.runner)),
            ("let mut evidence_error = self.capture_members(Some(deadline)).err();", "let mut evidence_error = None;", self.check_cleanup),
            ("for root in self.roots.lock().unwrap().values() {\n            unsafe { TerminateProcess(raw(root), 1) };\n        }",
             "for root in self.member_pins.lock().unwrap().values() { unsafe { TerminateProcess(raw(root), 1) }; }", self.check_cleanup),
            ("WaitForSingleObject(raw(&child), 0) }, WAIT_OBJECT_0", "WaitForSingleObject(raw(&child), 5000) }, WAIT_OBJECT_0", self.check_cleanup),
        )
        for before, after, check in mutations:
            with self.subTest(mutation=before):
                self.assertEqual(self.job.count(before), 1)
                with self.assertRaises(AssertionError):
                    check(self.job.replace(before, after))


if __name__ == "__main__":
    unittest.main()
