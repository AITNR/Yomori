"""Exercise the hosted driver's actual wire requests without starting any process."""

from __future__ import annotations

from collections import Counter
from contextlib import ExitStack
from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch
import uuid

import check_original_batch_recovery as driver
from check_original_batch_recovery import BATCH_COUNT, PAGE_SIZE, CheckFailed, validate_evidence


TESTS = Path(__file__).resolve().parent
WINUI = TESTS.parent
SRC = WINUI / "src"
ROOT = WINUI.parent
EXPECTED = {
    "schema": 1, "batches": 100, "launches": 100, "settled": 100,
    "historyRows": 100, "historyUnique": True, "snapshotRows": 100,
    "snapshotPageSize": 50, "changeCapacity": 128,
    "staleCursorRejected": True, "lostReplyLookedUp": True,
    "duplicateStartRejected": True, "conflictRejected": True,
    "notices": 100, "noticesUnique": True, "settlementState": "completed",
}


class FakeControl:
    """A subprocess.run replacement for Control request, including its exit status.

    Script a single local worker per target. Only the driver can release finish.flag.
    All responses cross JSON, so no shared Python references can mask a change.
    """

    def __init__(self, root: Path):
        self.scripts = root / "scripts"
        self.scripts.mkdir()
        self.logs = root / "logs"
        self.logs.mkdir()
        self.epoch = str(uuid.uuid4())
        self.client = root / "Yomori.Control.exe"
        self.workspace = uuid.uuid4().hex
        self.host_pid = 4321
        self.profile = dict(Version="initial", Policy=dict(WizardPending=True, HostPid=self.host_pid),
                            ChannelNotices=False, Preferences=dict(NotifyLocalTaskDone=False))
        self.tasks, self.slots, self.changes = [], [], []
        self.runs, self.commands = {}, {}
        self.notices = []
        self.events = []
        self.revision = 0
        self.mutate = lambda event, reply: None
        self.discard_exit = 0
        self.defer_settlement = 0
        self.active = None

    def position(self):
        return dict(Epoch=self.epoch, Sequence=len(self.changes))

    def change(self, kind, ident):
        self.changes.append(dict(Kind=kind, Id=ident, Sequence=len(self.changes) + 1))

    def snapshot(self, offset):
        view = dict(Position=self.position(), Revision=self.revision, Profile=self.profile,
                    TodayKey="2027-01-02", TodayScope="daily", Settings=dict(Notifications=True),
                    Active=self.active, Unresolved=None, CanRunLocal=True, Automatic=False,
                    Tasks=self.tasks[offset:offset + 50], Today=self.slots[offset:offset + 50],
                    Latest=next(reversed(self.runs.values()), None), Archived=[])
        return dict(Snapshot=view, More=max(len(self.tasks), len(self.slots)) > offset + 50)

    def launch(self, command):
        assert self.active is None and not (self.scripts / "finish.flag").exists()
        assert command["Revision"] == self.revision and command["Version"] == self.profile["Version"]
        assert command["Target"] == self.slots[len(self.runs)]["Id"]
        operation = command["Operation"]
        batch = uuid.uuid4().hex
        channel = dict(Channel="", Claim=uuid.uuid4().hex, CommandId=None, Generation=None,
                       State="running", Finished=None, ExitCode=None, Reason=None)
        self.active = dict(channel, Operation=operation, Batch=batch, Slot=command["Target"],
                           Channels=[channel], Started="2027-01-02T14:00:00+00:00")
        self.commands[operation] = command
        self.runs[operation] = self.active
        self.change("started", batch)
        # Simulate PID reuse after process exit. The append count and batch still change.
        with (self.scripts / "starts.txt").open("a", encoding="utf8") as stream:
            stream.write("1234\n")
        stamp = dict(Batch=batch, Pid=1234, StartedUtc=len(self.runs), Session=1)
        (self.logs / f"{batch}.steps.processes.json").write_text(json.dumps([stamp]), encoding="utf8")

    def settle(self):
        run = self.active
        batch = run["Batch"]
        for row in (run, run["Channels"][0]):
            row.update(State="completed", Finished="2027-01-02T14:00:01+00:00", ExitCode=0)
        self.change("settled", batch)
        task = self.tasks[len(self.runs) - 1]["Name"]
        for title, message in (("任务已完成", f"本机 · {task}"), ("通道已完成", "本机"), ("批次已完成", batch)):
            self.notices.insert(0, dict(Id=uuid.uuid4().hex[:12], Title=title, Message=message,
                                        Batch=batch, Kind="info", Read=False))
        del self.notices[50:]
        self.active = None

    def answer(self, command):
        method = command["Method"]
        offset = command.get("Offset", 0)
        if self.active and (self.scripts / "finish.flag").exists():
            if self.defer_settlement:
                self.defer_settlement -= 1
            else:
                self.settle()
        if method in ("prepare-shutdown", "shutdown"):
            return method, {}
        if method == "snapshot":
            return method, self.snapshot(offset)
        if method == "changes":
            after = command["After"]
            assert after["Epoch"] == self.epoch
            if len(self.changes) - after["Sequence"] > 128:
                return "resync", dict(Error=dict(Code="resync", MayHaveApplied=False))
            return method, dict(Changes=self.changes[after["Sequence"]:])
        if method == "history":
            records = list(reversed(self.runs.values()))
            return method, dict(History=records[offset:offset + 50], More=len(records) > offset + 50)
        if method == "notices":
            return method, dict(Notices=self.notices)
        if method == "totals":
            return method, dict(Totals=[dict(Channel="", Completed=len(self.runs), Failed=0, Stopped=0, Uncertain=0)])
        operation = command["Operation"]
        assert str(uuid.UUID(operation)) == operation
        if method in ("operation", "start"):
            if method == "operation":
                assert set(command) == {"Method", "Operation"}
                assert operation in self.runs
            elif operation not in self.runs:
                self.launch(command)
            elif self.commands[operation] == command:
                method = "replay"
            else:
                assert command == dict(self.commands[operation], Target=command["Target"])
                assert command["Target"] in {s["Id"] for s in self.slots}
                return "conflict", dict(Error=dict(Code="conflict", MayHaveApplied=False))
            run = self.runs[operation]
            return method, dict(Run=run, ObjectId=run["Batch"], Revision=self.revision)
        assert command["Revision"] == self.revision
        ident = None
        if method in ("complete-wizard", "profile"):
            assert command["Enabled"] is True and command["Version"] == self.profile["Version"]
            if method == "complete-wizard":
                assert command["Name"] == "manual"
                self.profile["Policy"]["WizardPending"] = False
            elif command["Target"] == "notify_local_task_done":
                self.profile["Preferences"]["NotifyLocalTaskDone"] = True
            else:
                assert command["Target"] == "channel-notices"
                self.profile["ChannelNotices"] = True
            self.profile["Version"] = uuid.uuid4().hex
        elif method in ("save-task", "save-slot"):
            ident = uuid.uuid4().hex
            self.revision += 1
            if method == "save-task":
                assert command["Executable"] == "HostWorker.exe"
                self.tasks.append(dict(Id=ident, Name=command["Name"], Enabled=True, Executable=command["Executable"]))
            else:
                assert command["Name"] == self.tasks[-1]["Id"]
                assert command["Channel"] == "" and command["Scope"] == "daily"
                queue = dict(Channel="", Tasks=[command["Name"]], Enabled=True, EnabledEntries=[True])
                self.slots.append(dict(Id=ident, Channels=[""], Tasks=queue["Tasks"], Queues=[queue]))
        else:
            raise AssertionError(method)
        self.change(method, ident)
        return method, dict(ObjectId=ident, Revision=self.revision)

    def __call__(self, args, **kwargs):
        assert args == [str(self.client), self.workspace, "request"] + ([self.epoch] if self.events else [])
        assert kwargs["stderr"] == subprocess.DEVNULL and 0 < kwargs["timeout"] <= 20
        assert kwargs["input"].endswith("\n") and kwargs["encoding"] == "utf-8"
        command = json.loads(kwargs["input"])
        event, data = self.answer(command)
        discard = kwargs["stdout"] == subprocess.DEVNULL
        if discard:
            assert event == "start"
            event = "discard"
        self.events.append((event, command))
        reply = dict(Error=None, More=False, Position=self.position(), Run=None)
        reply.update(deepcopy(data))
        self.mutate(event, reply)
        if discard:
            return subprocess.CompletedProcess(args, self.discard_exit, None)
        return subprocess.CompletedProcess(args, 3 if event in ("conflict", "resync") else 0, json.dumps(reply))


class OriginalBatchRecoveryChecks(unittest.TestCase):
    def wire(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        wire = FakeControl(Path(temp.name))
        control = driver.LiveControl(wire.client, wire.workspace, {})
        return wire, control

    def drive(self, wire, control):
        with patch.object(driver.subprocess, "run", new=wire), patch.object(control, "progress"), \
                patch.object(driver.time, "sleep", side_effect=AssertionError("unexpected wait")):
            return driver.run_batches(control, wire.scripts, wire.host_pid)

    def test_real_orchestration_100_batches_and_three_notices_per_batch(self):
        wire, control = self.wire()
        self.assertEqual(self.drive(wire, control), EXPECTED)
        self.assertEqual(len(wire.notices), 50)
        self.assertEqual(len(wire.runs), 100)
        self.assertEqual(len({r["Batch"] for r in wire.runs.values()}), 100)
        counts = Counter(e for e, _ in wire.events)
        self.assertEqual([counts[k] for k in ("start", "discard", "replay", "conflict", "operation")],
                         [99, 1, 100, 100, 101])
        self.assertEqual(counts["resync"], 2)
        after = [c["After"]["Sequence"] for e, c in wire.events if e in ("resync", "changes")]
        self.assertEqual([after[3] - seq for seq in after[:3]], [200, 128, 129])
        self.assertEqual(counts["notices"], 101)
        self.assertEqual([c["Offset"] for e, c in wire.events if e == "history"], [0, 50, 100])
        offset = next(i for i, (e, _) in enumerate(wire.events) if e == "resync")
        self.assertEqual([c["Offset"] for e, c in wire.events[offset:] if e == "snapshot"], [0, 50, 100] * 2)
        lost = next(i for i, (e, _) in enumerate(wire.events) if e == "discard")
        sequence = wire.events[lost:lost + 5]
        self.assertEqual([e for e, _ in sequence], ["discard", "operation", "replay", "conflict", "operation"])
        self.assertEqual(sequence[0][1], sequence[2][1])
        self.assertEqual(len({c["Operation"] for _, c in sequence}), 1)
        self.assertEqual(sequence[0][1]["Target"], wire.slots[50]["Id"])
        self.assertNotEqual(sequence[0][1]["Target"], sequence[3][1]["Target"])
        self.assertLess(control.requests, 750)

    def test_delayed_completion_polls_operation_without_relaunch(self):
        wire, control = self.wire()
        # Replay, the conflicting probe and the first lookup all see a running worker.
        wire.defer_settlement = 3
        with patch.object(driver.subprocess, "run", new=wire), patch.object(driver.time, "sleep") as wait:
            fixtures, revision = driver._create_fixtures(control, 0)
            command = dict(Operation=str(uuid.uuid4()), Target=fixtures[0].slot, Revision=revision,
                           Version=wire.profile["Version"])
            run, launches = driver._execute(control, wire.scripts, command, fixtures[1].slot, [], False)
        self.assertEqual(run["State"], "completed")
        self.assertEqual(launches, [1234])
        self.assertEqual([e for e, _ in wire.events[-5:]],
                         ["start", "replay", "conflict", "operation", "operation"])
        wait.assert_called_once()

    def test_snapshot_restarts_on_mixed_basis_but_preserves_first_cursor(self):
        for key in ("Revision", "TodayKey", "TodayScope", "Version"):
            with self.subTest(key=key):
                wire, control = self.wire()
                with patch.object(driver.subprocess, "run", new=wire):
                    fixtures, revision = driver._create_fixtures(control, 0)
                    index = len(wire.events)

                    def change(_, reply):
                        if len(wire.events) == index + 2:
                            page = reply["Snapshot"]
                            (page["Profile"] if key == "Version" else page)[key] = "changed"
                        wire.change("activity", None)

                    wire.mutate = change
                    result = driver._snapshot_pages(control, fixtures, revision)
                    self.assertEqual(result["Position"]["Sequence"], 202)
                    self.assertEqual([c["Offset"] for _, c in wire.events[index:]], [0, 50, 0, 50, 100])

    def test_rejects_mixed_or_incomplete_projection(self):
        for label, mutate in (
            ("snapshot-kept-changing", lambda r: r["Snapshot"].update(TodayKey="changed")),
            ("snapshot-more", lambda r: r.update(More=True)),
            ("snapshot-more", lambda r: r.pop("More")),
            ("snapshot-page-size", lambda r: r["Snapshot"]["Today"].pop()),
            ("snapshot-task", lambda r: r["Snapshot"]["Tasks"][0].update(Executable="other")),
            ("snapshot-slot", lambda r: r["Snapshot"]["Today"][0].update(Tasks=["other"])),
            ("snapshot-queue", lambda r: r["Snapshot"]["Today"][0]["Queues"][0].update(Channel="other")),
        ):
            with self.subTest(label=label):
                wire, control = self.wire()
                def change(event, reply):
                    if event == "snapshot" and wire.events[-1][1]["Offset"] == PAGE_SIZE:
                        mutate(reply)
                wire.mutate = change
                with self.assertRaisesRegex(CheckFailed, label):
                    self.drive(wire, control)
                self.assertFalse(wire.runs)

    def test_rejects_wrong_intent_and_false_settlements(self):
        for event, label, mutate in (
            ("start", "run-intent", lambda r: r["Run"].update(Operation=str(uuid.uuid4()))),
            ("start", "run-reply", lambda r: r.update(ObjectId=uuid.uuid4().hex)),
            ("replay", "run-intent", lambda r: r["Run"].update(Slot=uuid.uuid4().hex)),
            ("replay", "run-identity", lambda r: r["Run"].update(Batch=uuid.uuid4().hex)),
            ("replay", "run-identity", lambda r: r["Run"].update(Claim=uuid.uuid4().hex)),
            ("operation", "channel-settlement", lambda r: r["Run"]["Channels"][0].update(State="running")),
            ("operation", "local-command", lambda r: r["Run"]["Channels"][0].update(CommandId="wrong")),
            ("operation", "failed-settlement", lambda r: r["Run"].update(ExitCode=1)),
            ("operation", "terminal-changed", lambda r: r["Run"].update(State="running")),
            ("conflict", "unexpected-error-start", lambda r: r["Error"].update(Code="busy")),
            ("resync", "unexpected-error-changes", lambda r: r["Error"].update(MayHaveApplied=True)),
            ("changes", "batch-settlement-events", lambda r: r["Changes"][1].update(Kind="started")),
            ("changes", "change-gap", lambda r: r["Changes"].pop()),
            ("notices", "notice-window", lambda r: r["Notices"].pop()),
            ("notices", "notice-identity", lambda r: r["Notices"][1].update(Title="批次已完成")),
            ("notices", "notice-identity", lambda r: r["Notices"][2].update(Batch=uuid.uuid4().hex)),
            ("notices", "notice-duplicate", lambda r: r["Notices"][2].update(Id=r["Notices"][0]["Id"])),
        ):
            with self.subTest(event=event, label=label):
                wire, control = self.wire()
                def inject(e, reply):
                    if e == event and (e != "changes" or wire.runs):
                        mutate(reply)
                wire.mutate = inject
                with self.assertRaisesRegex(CheckFailed, label):
                    self.drive(wire, control)

    def test_rejects_duplicate_launch_and_wrong_process_stamp(self):
        for label in ("worker-launch-count", "worker-launch-stamp", "worker-pid"):
            with self.subTest(label=label):
                wire, control = self.wire()
                def corrupt(event, reply):
                    if event != "start":
                        return
                    if label == "worker-launch-stamp":
                        file = next(wire.logs.iterdir())
                        record, = json.loads(file.read_bytes())
                        file.write_text(json.dumps([dict(record, Pid=555)]), encoding="utf8")
                    else:
                        (wire.scripts / "starts.txt").write_text(
                            "1234\n1234\n" if label == "worker-launch-count" else "invalid\n", encoding="utf8")
                wire.mutate = corrupt
                with self.assertRaisesRegex(CheckFailed, label):
                    self.drive(wire, control)
                self.assertTrue((wire.scripts / "finish.flag").is_file())

    def test_no_replay_when_discarded_command_or_lookup_is_unconfirmed(self):
        for label in ("discarded-start-not-accepted", "control-exit-operation", "run-intent"):
            with self.subTest(label=label):
                wire, control = self.wire()
                if label == "discarded-start-not-accepted":
                    wire.discard_exit = 5
                elif label == "control-exit-operation":
                    answer = wire.answer
                    wire.answer = lambda c: (("conflict", dict(Error=dict(Code="unknown", MayHaveApplied=False)))
                                             if c["Method"] == "operation" else answer(c))
                else:
                    wire.mutate = lambda e, r: r["Run"].update(Slot="wrong") if e == "operation" else None
                with patch.object(driver, "LOST_REPLY_INDEX", 0), self.assertRaisesRegex(CheckFailed, label):
                    self.drive(wire, control)
                self.assertFalse(any(e == "replay" for e, _ in wire.events))
                self.assertTrue((wire.scripts / "finish.flag").is_file())

    def test_same_size_wrong_history_and_late_notices_fail_real_driver(self):
        for event, label, mutate in (
            ("history", "history-batches", lambda r: r["History"][0].update(Batch=uuid.uuid4().hex)),
            ("history", "run-intent", lambda r: r["History"][0].update(Slot=r["History"][1]["Slot"])),
            ("history", "history-pagination", lambda r: r.update(More=False)),
            ("totals", "settlement-totals", lambda r: r["Totals"][0].update(Completed=99)),
            ("notices", "notice-window", lambda r: r["Notices"][-1].update(Id="late")),
        ):
            with self.subTest(label=label):
                wire, control = self.wire()
                def change(actual, reply):
                    if actual == event and len(wire.runs) == 100 and wire.events[-1][1].get("Offset", 0) == 0:
                        mutate(reply)
                wire.mutate = change
                with self.assertRaisesRegex(CheckFailed, label):
                    self.drive(wire, control)

    def test_evidence_rejects_coercion_missing_extra_and_wrong_values(self):
        self.assertEqual(validate_evidence(EXPECTED), EXPECTED)
        invalid = [None, {}, [], {**EXPECTED, "extra": "value"}]
        for key, value in EXPECTED.items():
            invalid.append({k: v for k, v in EXPECTED.items() if k != key})
            bad = [False, 1, "true", "false"] if type(value) is bool else [True, 0, str(value), 1.0]
            invalid.extend({**EXPECTED, key: item} for item in bad if type(item) is not type(value) or item != value)
        for record in invalid:
            with self.assertRaises(CheckFailed):
                validate_evidence(record)

    def test_control_rejects_epoch_drift_and_time_budget_expiry(self):
        wire, control = self.wire()
        with patch.object(driver.subprocess, "run", new=wire):
            control.call("snapshot")
            wire.mutate = lambda e, r: r["Position"].update(Epoch=str(uuid.uuid4()))
            with self.assertRaisesRegex(CheckFailed, "host-epoch-changed"):
                control.call("snapshot")
            control.started -= driver.LIVE_BUDGET_SECONDS
            with self.assertRaisesRegex(CheckFailed, "batch-time-budget"):
                control.call("snapshot")
        self.assertEqual(len(wire.events), 2)

    def test_live_entry_uses_approved_worker_and_writes_only_after_clean_shutdown(self):
        for code in (0, 1):
            with self.subTest(exit_code=code), TemporaryDirectory() as temp:
                base = Path(temp).resolve()
                backend, worker = base / "backend", base / "worker"
                evidence = backend / "original-batch-recovery" / "evidence.json"
                server, client = backend / "server/Yomori.Host.exe", backend / "client/Yomori.Control.exe"
                fixture = base / "program-fixture/HostProgramFixture.exe"
                for file in (server, client, fixture, worker / "HostWorker.exe"):
                    file.parent.mkdir(parents=True, exist_ok=True)
                    file.touch()
                wire = FakeControl(base)
                process = Mock(pid=wire.host_pid)
                process.wait.return_value = process.poll.return_value = code

                def approved(command, **kwargs):
                    root = kwargs["workspace_root"]
                    self.assertEqual(command, [str(server), "--workspace", root.name, "--allow-local"])
                    self.assertEqual(kwargs["programs"], ("HostWorker.exe",))
                    self.assertEqual(kwargs["client"], client)
                    self.assertEqual(kwargs["worker"], worker)
                    wire.scripts, wire.logs = root / "scripts", root / "logs"
                    wire.logs.mkdir()
                    wire.workspace, wire.client = root.name, client
                    self.assertTrue((wire.scripts / "fixture.flag").is_file())
                    return process

                with ExitStack() as stack:
                    guard = stack.enter_context(patch.object(driver, "_hosted_guard"))
                    stack.enter_context(patch("check_workspace_input_recovery.workspace_base", return_value=base))
                    stack.enter_context(patch("check_workspace_input_recovery.plain"))
                    launch = stack.enter_context(patch("backend_programs.start_approved_host", side_effect=approved))
                    stack.enter_context(patch.object(driver.subprocess, "Popen", side_effect=AssertionError("process forbidden")))
                    stack.enter_context(patch.object(driver.subprocess, "run", new=wire))
                    stack.enter_context(patch.object(driver.LiveControl, "progress"))
                    if code:
                        with self.assertRaisesRegex(CheckFailed, "host-shutdown"):
                            driver.run_live(backend, worker, fixture, evidence)
                        self.assertFalse(evidence.exists())
                    else:
                        driver.run_live(backend, worker, fixture, evidence)
                        self.assertEqual(json.loads(evidence.read_bytes()), EXPECTED)
                        self.assertFalse(wire.scripts.parent.exists())
                    guard.assert_called_once()
                    launch.assert_called_once()
                    self.assertEqual([e for e, _ in wire.events[-2:]], ["prepare-shutdown", "shutdown"])
                    process.kill.assert_not_called()
                    process.stdout.close.assert_called_once()

    def test_script_is_hosted_only_and_does_not_launch_in_local_mode(self):
        script = TESTS / "check_original_batch_recovery.py"
        with patch.dict(os.environ, {}, clear=True):
            from check_original_batch_recovery import _hosted_guard
            with self.assertRaises(CheckFailed):
                _hosted_guard()
        source = script.read_text("utf-8")
        self.assertNotIn("subprocess.Popen([str(server)", source)
        self.assertIn("start_approved_host", source)

    def test_live_entry_keeps_the_existing_three_argument_backend_shape(self):
        source = (TESTS / "check_original_batch_recovery.py").read_text("utf-8")
        self.assertIn('parser.add_argument("backend", type=Path)', source)
        self.assertIn('parser.add_argument("worker", type=Path)', source)
        self.assertIn('parser.add_argument("agent", nargs="?", type=Path', source)
        self.assertIn('programs=("HostWorker.exe",)', source)
        self.assertIn('worker.parent / "program-fixture" / "HostProgramFixture.exe"', source)
        self.assertNotIn("Yomori.App", source)
        self.assertNotIn("Process.Start", source)

    def test_backend_workflow_runs_the_live_check_and_uploads_redacted_evidence(self):
        workflow = (ROOT / ".github/workflows/verify-host-split.yml").read_text("utf-8")
        self.assertIn("check_original_batch_recovery.py", workflow)
        self.assertIn("HostProgramFixture.exe", workflow)
        self.assertIn("original-batch-recovery", workflow)
        self.assertIn("evidence.json", workflow)
        self.assertIn("$record.snapshotPageSize -ne 50", workflow)
        self.assertIn("$record.changeCapacity -ne 128", workflow)
        self.assertIn("$record.notices -ne 100", workflow)
        self.assertIn("$field.Value.GetBoolean()", workflow)
        self.assertIn("$field.Value.GetInt64()", workflow)
        self.assertIn("[string]::IsNullOrWhiteSpace($json)", workflow)

    def test_source_keeps_paging_change_and_no_replay_contracts(self):
        client = (SRC / "Yomori.Client/HostClient.cs").read_text("utf-8")
        session = (SRC / "Yomori.App/ViewModels/HostSession.cs").read_text("utf-8")
        commands = (SRC / "Yomori.App/ViewModels/HostSession.Commands.cs").read_text("utf-8")
        host = (SRC / "Yomori.Host/HostState.cs").read_text("utf-8")
        self.assertIn("Protocol.PageSize", client)
        self.assertIn("page.Revision != basis.Revision", client)
        self.assertIn('reply.Error?.Code == "resync"', client)
        self.assertIn("reply.Changes is not { Length: 0 }", session)
        self.assertIn("Deliberately no automatic replay", client)
        self.assertIn("Endpoint.Journal.Save(_pending)", commands)
        self.assertIn("if (_entries.TryGetValue(c.Operation, out var prior))", host)
        self.assertIn("return prior.Intent == intent ? Describe(id, prior)", host)
        self.assertIn("if (_tail.Count == MaxChanges) _tail.Dequeue()", host)
        owner = (SRC / "Yomori.Application/RunOwner.cs").read_text("utf-8")
        self.assertIn("TryAcceptHostResult", owner)
        self.assertIn("if (active.Pending.Count == 0)", owner)
        self.assertIn("if (_active is not Guid operation", host)


if __name__ == "__main__":
    unittest.main()
