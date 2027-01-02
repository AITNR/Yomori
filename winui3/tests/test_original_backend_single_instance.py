"""Offline regression checks for the full backend driver's production single-instance cases."""
import ast
from datetime import datetime, timedelta
import json
from pathlib import Path
import shutil
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock
import uuid


DRIVER = Path(__file__).with_name("check_backend.py").read_text(encoding="utf-8-sig")
TREE = ast.parse(DRIVER)
# Importing the integration driver would start real binaries and reserve a socket.
HELPERS = {"until", "count", "close", "check_session_exclusion", "next_rule_minute", "check_clock_claim",
           "unattended_rules", "competing_rules"}
SOURCE = "\n\n".join("\n".join(DRIVER.splitlines()[f.lineno - 1:f.end_lineno])
                     for f in TREE.body if isinstance(f, ast.FunctionDef) and f.name in HELPERS)


class BackendSingleInstance(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name)
        worker = self.base / "worker"
        worker.mkdir()
        self.main = uuid.uuid4().hex
        self.root = self.base / self.main
        (self.root / "scripts").mkdir(parents=True)
        self.receipt = self.root / "scripts" / "starts.txt"
        self.receipt.write_text("101\n102\n")
        self.now = datetime(2027, 1, 3, 23, 58, 20)  # Sunday. The weekly case must select Monday.
        self.events = []
        self.new_owner(self.main)
        self.records = [{"Token": "manual1"}, {"Token": "manual2"}]
        self.launch = Mock(return_value=SimpleNamespace(returncode=4))
        self.env = dict(base=self.base, worker=worker, root=self.root, starts=self.receipt, workspace=self.main,
                        process=self.owner, server="server", client="client", WORKER=("HostWorker.exe",),
                        start_approved_host=self.start_host, subprocess=SimpleNamespace(run=self.launch),
                        call=self.call, write=self.write, print=Mock(), uuid=uuid, shutil=shutil, json=json,
                        time=SimpleNamespace(monotonic=lambda: self.now.timestamp(), sleep=self.advance),
                        datetime=SimpleNamespace(now=lambda: self.now, fromisoformat=datetime.fromisoformat),
                        timedelta=timedelta)
        exec(SOURCE, self.env)

    def new_owner(self, ident):
        self.ident = ident
        self.owner = Mock(pid=1000 + len(self.events))
        self.owner.poll.return_value = None
        self.owner.wait.side_effect = self.wait
        self.mode = "daily" if ident == self.main else None
        self.scopes, self.records, self.history = [], [], []
        self.due = None
        self.automatic = self.maintenance = self.stopping = self.rest_day = False

    def start_host(self, command, *, client, workspace_root, worker, programs):
        self.assertIsNone(self.owner, "the previous Host must exit before another is started")
        self.assertEqual(command, ["server", "--workspace", workspace_root.name, "--allow-local"])
        self.assertEqual((client, programs), ("client", ("HostWorker.exe",)))
        self.assertNotEqual(workspace_root, self.root)
        for flag in ("fixture.flag", "finish.flag"):
            self.assertTrue((workspace_root / "scripts" / flag).is_file())
        self.new_owner(workspace_root.name)
        return self.owner

    def write(self, method, revision=0, *, workspace_id=None, **fields):
        self.assertEqual(workspace_id or self.main, self.ident)
        self.assertFalse(self.automatic)
        if method == "save-task":
            self.mode = fields["Name"].removeprefix("rule-")
            self.assertEqual(fields["Executable"], "HostWorker.exe")
        elif method in ("save-slot", "rest-day"):
            self.scopes.append(fields.get("Scope", "daily"))
            if method == "save-slot":
                due = (self.now + timedelta(seconds=90)).replace(second=0, microsecond=0)
                self.assertEqual(fields["Time"], due.strftime("%H:%M"))
                self.due = due
            else:
                self.assertEqual(self.mode, "rest")
                self.assertTrue(fields["Enabled"])
                self.rest_day = True
        elif method == "automatic":
            self.assertTrue(fields["Enabled"])
            self.automatic = True
            self.events.append((self.mode, self.due, tuple(self.scopes)))
        else:
            self.assertEqual(method, "complete-wizard")
        return dict(Revision=revision + 1, ObjectId=f"slot-{len(self.scopes)}")

    def advance(self, seconds):
        self.now += timedelta(seconds=seconds)
        if self.due and self.now >= self.due and not self.history and not self.rest_day:
            slot = f"slot-{len(self.scopes)}"
            self.history.append(dict(Slot=slot, Claim="auto", State="completed", Started=self.now.isoformat()))
            self.records.append(dict(SlotId=slot, Day=self.now.date().isoformat(), Token="auto"))
            with (self.base / self.ident / "scripts" / "starts.txt").open("a") as out:
                out.write("103\n")

    def call(self, method, *, workspace_id=None):
        self.assertEqual(workspace_id or self.main, self.ident)
        if self.automatic:
            self.assertGreaterEqual(self.now, self.due + timedelta(seconds=3 if self.mode == "rest" else 0),
                                    "Control must remain disconnected through the scheduled tick")
        if method == "snapshot":
            return dict(Snapshot=dict(Revision=0, Active=None, Maintenance=self.maintenance, Automatic=self.automatic, Today=[],
                                      TodayScope=self.scopes[-1] if self.scopes else "daily",
                                      Profile=dict(Version="v", Policy=dict(HostPid=self.owner.pid))))
        if method == "history":
            return dict(History=self.history)
        if method == "prepare-shutdown":
            self.maintenance = self.stopping = True
        else:
            self.assertEqual(method, "shutdown")
            self.assertTrue(self.stopping)
            self.owner.poll.return_value = 0

    def wait(self, seconds):
        self.assertTrue(self.stopping or self.owner.kill.called)
        path = self.base / self.ident / "daily_orchestration.v2.json"
        path.write_text(json.dumps(dict(Runs=self.records, Library=[dict(Id=self.mode)])))
        self.owner = None
        return 0

    def test_full_driver_enforces_all_four_conflicts_and_exercises_rules(self):
        checks = [ast.unparse(n.test) for n in ast.walk(TREE) if isinstance(n, ast.Assert)]
        for name, limit in (("command", 10), ("second_command", 15), ("first_command", 15)):
            self.assertIn(f"subprocess.run({name}, timeout={limit}).returncode == 4", checks)
        statements = [ast.unparse(n) for t in TREE.body if isinstance(t, ast.Try) for n in t.body
                      if isinstance(n, (ast.Expr, ast.Assign)) and isinstance(n.value, ast.Call)]
        self.assertEqual(statements.count("check_session_exclusion(initial)"), 1)
        self.assertEqual(statements.count("doc = unattended_rules(task)"), 1)

    def test_distinct_workspace_is_denied_with_the_same_live_owner(self):
        self.env["check_session_exclusion"](self.call("snapshot")["Snapshot"])
        self.launch.assert_called_once()
        command, = self.launch.call_args.args
        self.assertEqual(command[:2], ["server", "--workspace"])
        self.assertNotEqual(uuid.UUID(command[2]).hex, self.main)
        self.owner.poll.assert_called()

    def test_failure_or_success_cannot_stand_in_for_busy(self):
        for code in (0, 2, 5):
            self.launch.return_value.returncode = code
            with self.subTest(code=code), self.assertRaises(AssertionError):
                self.env["check_session_exclusion"](self.call("snapshot")["Snapshot"])

    def test_busy_cannot_hide_dead_or_replaced_owner(self):
        initial = self.call("snapshot")["Snapshot"]
        self.owner.poll.return_value = 0
        with self.assertRaises(AssertionError):
            self.env["check_session_exclusion"](initial)
        self.owner.poll.return_value = None
        self.env["call"] = lambda _: dict(Snapshot=dict(initial, Profile=dict(Policy=dict(HostPid=9999))))
        with self.assertRaises(AssertionError):
            self.env["check_session_exclusion"](initial)

    def test_close_preserves_recovery_hold(self):
        self.maintenance = True
        before = self.now
        self.env["close"]()
        self.assertEqual(self.now, before)
        self.assertTrue(self.maintenance)
        self.assertIsNone(self.owner)

    def prompt_client(self, replies):
        # Exercise the real CLI result checks without starting Control or a Host.
        requests = []

        def run(command, *, input, **kwargs):
            method = json.loads(input)["Method"]
            requests.append((method, command[3:]))
            if method == "snapshot":
                body = dict(Error=None, Snapshot=dict(Active=None))
            elif method == "prepare-shutdown":
                code, error = next(replies)
                return SimpleNamespace(returncode=code, stdout=json.dumps(dict(Error=error)))
            else:
                self.assertEqual(method, "shutdown")
                body = dict(Error=None)
            return SimpleNamespace(returncode=0, stdout=json.dumps(body))

        self.env["subprocess"] = SimpleNamespace(run=run, PIPE=-1)
        self.owner.wait.side_effect = None
        self.owner.wait.return_value = 0
        exec(ast.get_source_segment(DRIVER, next(f for f in TREE.body if isinstance(f, ast.FunctionDef)
                                                 and f.name == "call")), self.env)
        return requests

    def test_close_after_prompt_waits_for_expiry_on_the_same_host(self):
        busy = dict(Code="busy", Stage="admission", MayHaveApplied=False)
        requests = self.prompt_client(iter([(3, busy)] * 30 + [(0, None)]))
        self.env["close"](prompt_epoch="original")
        self.assertEqual(requests, [("snapshot", [])] + [("prepare-shutdown", ["original"])] * 31 +
                         [("shutdown", ["original"])])
        self.owner.wait.assert_called_once_with(10)

    def test_prompt_close_does_not_repeat_unknown_or_unrelated_failures(self):
        busy = dict(Code="busy", Stage="admission", MayHaveApplied=False)
        for result in ((3, dict(busy, Stage="desktop")), (3, dict(busy, MayHaveApplied=True)),
                       (3, dict(busy, Code="stale")), (5, None), (0, busy), (3, None)):
            with self.subTest(result=result):
                requests = self.prompt_client(iter([result]))
                with self.assertRaises(AssertionError):
                    self.env["close"](prompt_epoch="original")
                self.assertEqual(len(requests), 2)
                self.owner.wait.assert_not_called()

    def test_prompt_close_times_out_and_normal_close_never_retries(self):
        busy = dict(Code="busy", Stage="admission", MayHaveApplied=False)
        requests = self.prompt_client(iter([(3, busy)] * 70))
        with self.assertRaises(AssertionError):
            self.env["close"]()
        self.assertEqual(len(requests), 2)
        with self.assertRaisesRegex(AssertionError, "after expiry"):
            self.env["close"](prompt_epoch="original")
        self.assertNotIn("shutdown", [method for method, _ in requests])
        self.owner.wait.assert_not_called()

    def test_serial_wall_clock_precedence_across_midnight(self):
        doc = self.env["unattended_rules"]("task")
        self.assertEqual(doc["Library"], [{"Id": "daily"}])
        self.assertEqual(len(doc["Runs"]), 3)
        self.assertEqual(self.events, [
            ("daily", datetime(2027, 1, 3, 23, 59), ("daily",)),
            ("weekly", datetime(2027, 1, 4), ("daily", "week-0")),
            ("date", datetime(2027, 1, 4, 0, 1), ("daily", "week-0", "2027-01-04")),
            ("rest", datetime(2027, 1, 4, 0, 2), ("daily", "week-0", "2027-01-04")),
        ])
        self.assertIsNone(self.owner)
        self.assertEqual(set(self.base.iterdir()), {self.root, self.base / "worker"})

    def test_mismatched_claim_or_extra_start_rejected(self):
        run = dict(Claim="id", Slot="weekly", Started=self.now.isoformat())
        row = dict(Token="id", SlotId="weekly", Day=self.now.date().isoformat())
        for record, count in ((dict(row, Token="other"), 2), (dict(row, SlotId="daily"), 2), (row, 1)):
            with self.subTest(record=record, count=count), self.assertRaises(AssertionError):
                self.env["check_clock_claim"](run, self.now, [record], self.receipt, count)

    def test_rest_day_rejects_late_claim_even_without_worker(self):
        self.owner = None
        original = self.wait

        def late_claim(seconds):
            self.records.append(dict(Token="unexpected"))
            return original(seconds)

        self.wait = late_claim
        with self.assertRaises(AssertionError):
            self.env["competing_rules"]("rest")
        self.assertIsNone(self.owner)

    def test_rest_day_rejects_worker_and_cleans_up_on_failure(self):
        self.owner = None

        def stray_worker(seconds):
            self.advance(seconds)
            if self.now >= self.due:
                (self.base / self.ident / "scripts" / "starts.txt").touch()

        self.env["time"].sleep = stray_worker
        with self.assertRaises(AssertionError):
            self.env["competing_rules"]("rest")
        self.assertIsNone(self.owner)
        self.assertFalse((self.base / self.ident).exists())


if __name__ == "__main__":
    unittest.main()
