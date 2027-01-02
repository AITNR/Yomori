"""Hosted 100-batch acceptance for the original backend, also driven offline by a fake Control.

One start discards Control's stdout after a successful request. This simulates a
caller missing a reply, not an interrupted Host pipe. Transport disconnects have
separate coverage in the backend suite.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
from typing import Any, Callable, Dict, Optional, Sequence
import uuid


PAGE_SIZE = 50
CHANGE_CAPACITY = 128
NOTICE_CAPACITY = 50
BATCH_COUNT = 100
LOST_REPLY_INDEX = BATCH_COUNT // 2
LIVE_BUDGET_SECONDS = 300
EVIDENCE_COUNTS = {
    "schema": 1, "batches": BATCH_COUNT, "launches": BATCH_COUNT, "settled": BATCH_COUNT,
    "historyRows": BATCH_COUNT, "snapshotRows": BATCH_COUNT, "snapshotPageSize": PAGE_SIZE,
    "changeCapacity": CHANGE_CAPACITY, "notices": BATCH_COUNT,
}
EVIDENCE_FLAGS = {
    "historyUnique", "staleCursorRejected", "lostReplyLookedUp", "duplicateStartRejected",
    "conflictRejected", "noticesUnique",
}
EVIDENCE_KEYS = EVIDENCE_COUNTS.keys() | EVIDENCE_FLAGS | {"settlementState"}


class CheckFailed(RuntimeError):
    """A public, redacted check label."""


def require(condition: bool, label: str) -> None:
    if not condition:
        raise CheckFailed(label)


def validate_evidence(data: dict) -> dict:
    require(type(data) is dict and data.keys() == EVIDENCE_KEYS, "evidence-fields")
    require(all(type(data[k]) is int and data[k] == v for k, v in EVIDENCE_COUNTS.items()),
            "evidence-counts")
    require(all(data[k] is True for k in EVIDENCE_FLAGS), "evidence-flags")
    require(data["settlementState"] == "completed", "evidence-settlement")
    return data


def write_evidence(path: Path, data: Dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(validate_evidence(data), sort_keys=True) + "\n", encoding="ascii")


def _hosted_guard() -> None:
    require(sys.platform == "win32", "hosted-windows-only")
    require(os.getenv("GITHUB_ACTIONS") == "true", "actions-only")
    require(os.getenv("RUNNER_ENVIRONMENT") == "github-hosted", "github-hosted-only")
    require(os.getenv("GITHUB_REF_NAME", "").startswith("codex/host-split-"), "branch-not-isolated")
    require(not os.getenv("GH_TOKEN"), "token-present")
    require(__debug__, "optimized-python-disabled")


def _safe_environment() -> Dict[str, str]:
    allowed = {
        "SYSTEMROOT", "WINDIR", "PATH", "TEMP", "TMP", "LOCALAPPDATA", "APPDATA",
        "USERPROFILE", "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432",
        "DOTNET_ROOT", "DOTNET_ROOT_X64",
    }
    return {key: value for key, value in os.environ.items() if key.upper() in allowed}


def _guid(value: str, *, compact: bool = True) -> str:
    try:
        ident = uuid.UUID(value)
    except (TypeError, ValueError, AttributeError):
        raise CheckFailed("invalid-guid") from None
    require(ident.int != 0 and value == (ident.hex if compact else str(ident)), "invalid-guid-format")
    return value


class LiveControl:
    """One paired request per process. Keep the first Host epoch across reconnects."""

    def __init__(self, client: Path, workspace: str, env: Dict[str, str]) -> None:
        self.client = client
        self.workspace = workspace
        self.env = env
        self.epoch = None
        self.sequence = -1
        self.started = time.monotonic()
        self.requests = 0

    def _request(self, payload: dict, *, discard: bool = False) -> subprocess.CompletedProcess:
        remaining = LIVE_BUDGET_SECONDS - (time.monotonic() - self.started)
        require(remaining > 0, "batch-time-budget")
        self.requests += 1
        args = [str(self.client), self.workspace, "request"]
        if self.epoch is not None:
            args.append(self.epoch)
        return subprocess.run(
            args, input=json.dumps(payload, separators=(",", ":")) + "\n", encoding="utf-8",
            stdout=subprocess.DEVNULL if discard else subprocess.PIPE, stderr=subprocess.DEVNULL,
            cwd=self.client.parent, env=self.env, timeout=min(20, remaining),
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )

    def call(self, method: str, *, expected_error: Optional[str] = None, **fields: Any) -> dict:
        require("Method" not in fields, "ambiguous-command")
        result = self._request({"Method": method, **fields})
        require(result.returncode == (3 if expected_error else 0), f"control-exit-{method}")
        reply = json.loads(result.stdout)
        require(isinstance(reply, dict) and "Error" in reply, "control-reply")
        error = reply["Error"]
        if expected_error:
            require(isinstance(error, dict) and error.get("Code") == expected_error and
                    error.get("MayHaveApplied") is False and reply.get("Run") is None,
                    f"unexpected-error-{method}")
        else:
            require(error is None, f"unexpected-error-{method}")
        position = reply["Position"]
        epoch = _guid(position["Epoch"], compact=False)
        require(self.epoch in (None, epoch), "host-epoch-changed")
        sequence = position["Sequence"]
        require(type(sequence) is int and sequence >= 0 and sequence >= self.sequence, "control-cursor")
        self.epoch, self.sequence = epoch, sequence
        return reply

    def start_without_reply(self, **fields: Any) -> None:
        # Control exits 0 only after SendAsync received a successful Reply. Its
        # body never reaches the caller. Never retry a timeout or an unknown write.
        result = self._request({"Method": "start", **fields}, discard=True)
        require(result.returncode == 0, "discarded-start-not-accepted")

    def progress(self, stage: str) -> None:
        print(f"batch recovery {stage} requests={self.requests} "
              f"elapsed_s={time.monotonic() - self.started:.1f}", flush=True)


def _write(control: LiveControl, method: str, revision: int, **fields: Any) -> dict:
    return control.call(method, Operation=str(uuid.uuid4()), Revision=revision, **fields)


def _snapshot(control: LiveControl, offset: int = 0) -> dict:
    reply = control.call("snapshot", Offset=offset)
    require(reply["Snapshot"]["Position"] == reply["Position"], "snapshot-cursor")
    return reply


@dataclass(frozen=True)
class Fixture:
    task: str
    slot: str
    name: str


def _prepare(control: LiveControl, host_pid: int) -> dict:
    view = _snapshot(control)["Snapshot"]
    if view["Profile"]["Policy"]["WizardPending"]:
        _write(control, "complete-wizard", view["Revision"],
               Name="automatic" if view["Automatic"] else "manual",
               Version=view["Profile"]["Version"], Enabled=True)
        view = _snapshot(control)["Snapshot"]
    require(view["Profile"]["Policy"]["WizardPending"] is False and
            view["Profile"]["Policy"]["HostPid"] == host_pid and view["CanRunLocal"] is True and
            not view["Tasks"] and not view["Today"] and view["Latest"] is None, "initial-workspace")
    for target in ("notify_local_task_done", "channel-notices"):
        _write(control, "profile", view["Revision"], Version=view["Profile"]["Version"],
               Target=target, Enabled=True)
        view = _snapshot(control)["Snapshot"]
    require(view["Profile"]["Preferences"]["NotifyLocalTaskDone"] is True and
            view["Profile"]["ChannelNotices"] is True and view["Settings"]["Notifications"] is True,
            "notification-settings")
    return view


def _create_fixtures(control: LiveControl, revision: int) -> tuple[list[Fixture], int]:
    fixtures = []
    ids = set()
    for index in range(BATCH_COUNT):
        name = f"batch-fixture-{index:03d}"
        task = _write(control, "save-task", revision, Name=name, Executable="HostWorker.exe")
        task_id = _guid(task["ObjectId"])
        require(task["Revision"] == revision + 1 and task_id not in ids, "save-task-identity")
        ids.add(task_id)
        slot = _write(control, "save-slot", task["Revision"], Name=task_id, Channel="", Scope="daily")
        slot_id = _guid(slot["ObjectId"])
        require(slot["Revision"] == revision + 2 and slot_id not in ids, "save-slot-identity")
        ids.add(slot_id)
        revision = slot["Revision"]
        fixtures.append(Fixture(task_id, slot_id, name))
    return fixtures, revision


def _snapshot_pages(control: LiveControl, fixtures: list[Fixture], revision: int) -> dict:
    # Like HostClient.ReadSnapshotAsync, keep the first cursor. Activity may
    # advance Sequence without changing the identity of the calendar projection.
    for _ in range(3):
        tasks, slots = [], []
        for offset in range(0, BATCH_COUNT + 1, PAGE_SIZE):
            reply = _snapshot(control, offset)
            page = reply["Snapshot"]
            key = (page["Revision"], page["TodayKey"], page["TodayScope"], page["Profile"]["Version"])
            if offset == 0:
                first, basis = page, key
            elif key != basis:
                break
            size = min(PAGE_SIZE, BATCH_COUNT - offset)
            require(reply.get("More") is (offset + size < BATCH_COUNT), "snapshot-more")
            require(len(page["Tasks"]) == len(page["Today"]) == size and not page["Archived"],
                    "snapshot-page-size")
            tasks.extend(page["Tasks"])
            slots.extend(page["Today"])
        else:
            require(first["Revision"] == revision and first["TodayScope"] == "daily" and
                    first["TodayKey"] and first["Profile"]["Version"], "snapshot-basis")
            require([(t["Id"], t["Name"]) for t in tasks] == [(f.task, f.name) for f in fixtures] and
                    all(t["Enabled"] is True and t["Executable"] == "HostWorker.exe" for t in tasks),
                    "snapshot-task")
            require(len(slots) == len(fixtures), "snapshot-slot-count")
            for slot, fixture in zip(slots, fixtures):
                require(slot["Id"] == fixture.slot and slot["Tasks"] == [fixture.task] and
                        slot["Channels"] == [""] and len(slot["Queues"]) == 1, "snapshot-slot")
                queue = slot["Queues"][0]
                require(queue["Channel"] == "" and queue["Enabled"] is True and
                        queue["Tasks"] == [fixture.task] and queue["EnabledEntries"] == [True],
                        "snapshot-queue")
            return {**first, "Tasks": tasks, "Today": slots}
    raise CheckFailed("snapshot-kept-changing")


def _history_pages(control: LiveControl) -> list[dict]:
    rows = []
    for offset in range(0, BATCH_COUNT + 1, PAGE_SIZE):
        reply = control.call("history", Offset=offset)
        size = min(PAGE_SIZE, BATCH_COUNT - offset)
        require(reply.get("More") is (offset + size < BATCH_COUNT) and
                len(reply["History"]) == size, "history-pagination")
        rows.extend(reply["History"])
    return rows


def _wait_for(read: Callable, accepted: Callable, label: str, seconds: float = 20) -> Any:
    deadline = time.monotonic() + seconds
    while True:
        value = read()
        if accepted(value):
            return value
        require(time.monotonic() < deadline, label)
        time.sleep(.05)


def _launches(scripts: Path) -> list[int]:
    path = scripts / "starts.txt"
    if not path.exists():
        return []
    lines = path.read_text(encoding="utf-8").splitlines()
    require(all(line.isascii() and line.isdecimal() and int(line) > 0 for line in lines), "worker-pid")
    # A PID can be reused after exit. Count append records, not distinct PID values.
    return [int(line) for line in lines]


def _await_launch(scripts: Path, batch: str, prior: list[int]) -> list[int]:
    stamp = scripts.parent / "logs" / f"{batch}.steps.processes.json"

    def observe():
        try:
            pids = _launches(scripts)
            require(pids[:len(prior)] == prior and len(pids) <= len(prior) + 1, "worker-launch-count")
            if pids == prior or not stamp.exists():
                return None
            records = json.loads(stamp.read_bytes())
        except PermissionError:  # HostWorker can still be appending its PID.
            return None
        require(len(records) == 1 and records[0]["Batch"] == batch and
                records[0]["Pid"] == pids[-1] and records[0]["StartedUtc"] > 0, "worker-launch-stamp")
        return pids

    return _wait_for(observe, bool, "worker-launch-missing")


def _check_run(run: dict, command: dict, prior: Optional[dict] = None) -> dict:
    require(isinstance(run, dict) and run["Operation"] == command["Operation"] and
            run["Slot"] == command["Target"], "run-intent")
    _guid(run["Batch"])
    _guid(run["Claim"])
    require(run["Started"] and run["State"] in ("running", "completed"), "run-state")
    if prior is not None:
        require(all(run[k] == prior[k] for k in ("Batch", "Claim", "Started")), "run-identity")
        if prior["State"] == "completed":
            require(run["State"] == "completed" and run["Finished"] == prior["Finished"], "terminal-changed")
    require(len(run["Channels"]) == 1, "channel-count")
    channel = run["Channels"][0]
    require(channel["Claim"] == run["Claim"] and channel["State"] == run["State"] and
            channel["Finished"] == run["Finished"], "channel-settlement")
    # LocalCalendar assigns CommandId and Generation only for agent channels.
    for row in (run, channel):
        require(row["Channel"] == "" and row["CommandId"] is None and row["Generation"] is None,
                "local-command")
        if run["State"] == "completed":
            require(row["Finished"] and type(row["ExitCode"]) is int and row["ExitCode"] == 0 and
                    row["Reason"] is None, "failed-settlement")
        else:
            require(row["Finished"] is None and row["ExitCode"] is None, "premature-settlement")
    return run


def _read_run(reply: dict, command: dict, prior: Optional[dict] = None) -> dict:
    run = _check_run(reply["Run"], command, prior)
    require(reply["ObjectId"] == run["Batch"] and reply["Revision"] == command["Revision"], "run-reply")
    return run


def _execute(control: LiveControl, scripts: Path, command: dict, conflict_slot: str,
             launches: list[int], drop: bool) -> tuple[dict, list[int]]:
    finish = scripts / "finish.flag"
    finish.unlink(missing_ok=True)
    operation = command["Operation"]
    try:
        if drop:
            control.start_without_reply(**command)
            reply = control.call("operation", Operation=operation)
        else:
            reply = control.call("start", **command)
        first = _read_run(reply, command)
        require(first["State"] == "running", "worker-finished-before-release")
        launches = _await_launch(scripts, first["Batch"], launches)
        if not drop:
            finish.touch()
        # Intentional idempotence probe after acceptance, never a recovery retry.
        replay = _read_run(control.call("start", **command), command, first)
        if drop:
            require(replay["State"] == "running", "lost-reply-barrier")
    finally:
        finish.touch()
    control.call("start", expected_error="conflict", **{**command, "Target": conflict_slot})
    completed = _wait_for(
        lambda: _read_run(control.call("operation", Operation=operation), command, replay),
        lambda run: run["State"] == "completed", "batch-not-settled")
    require(_launches(scripts) == launches, "worker-launch-count")
    return completed, launches


class NoticeAudit:
    """HistoryNotices exposes the batch and Info severity, but not the action suffix."""

    def __init__(self) -> None:
        self.ids = set()
        self.batches = set()
        self.window = []

    def observe(self, notices: list[dict], batch: str, task_name: str) -> None:
        # Inbox inserts each notice at the front, then trims to MaxItems. The
        # retained suffix must still be the exact prefix of the previous poll.
        expected = [("批次已完成", batch), ("通道已完成", "本机"), ("任务已完成", f"本机 · {task_name}")]
        require(batch not in self.batches and len(notices) >= 3 and
                notices[3:] == self.window[:NOTICE_CAPACITY - 3], "notice-window")
        for notice, (title, message) in zip(notices[:3], expected):
            require(notice["Batch"] == batch and notice["Kind"] == "info" and
                    notice["Title"] == title and notice["Message"] == message, "notice-identity")
            ident = notice["Id"]
            require(isinstance(ident, str) and ident and ident not in self.ids, "notice-duplicate")
            self.ids.add(ident)
        self.batches.add(batch)
        self.window = notices


def _changes(control: LiveControl, cursor: dict) -> dict:
    reply = control.call("changes", After=cursor)
    changes = reply["Changes"]
    require(len(changes) == reply["Position"]["Sequence"] - cursor["Sequence"] <= CHANGE_CAPACITY and
            all(c["Sequence"] == index for index, c in enumerate(changes, cursor["Sequence"] + 1)),
            "change-gap")
    return reply


def _settlements(control: LiveControl, cursor: dict, batches: list[str]) -> dict:
    reply = _changes(control, cursor)
    changes = reply["Changes"]
    events = [(c["Kind"], c["Id"]) for c in changes if c["Kind"] in ("started", "settled")]
    require(events == [(kind, batch) for batch in batches for kind in ("started", "settled")],
            "batch-settlement-events")
    return reply["Position"]


def run_batches(control: LiveControl, scripts: Path, host_pid: int) -> dict:
    """Shared live/offline orchestration. Only Control's process boundary is faked in tests."""
    require(not _launches(scripts), "worker-already-launched")
    initial = _prepare(control, host_pid)
    fixtures, revision = _create_fixtures(control, initial["Revision"])
    stale = initial["Position"]
    require(control.sequence - stale["Sequence"] > CHANGE_CAPACITY, "insufficient-changes")
    control.call("changes", After=stale, expected_error="resync")
    # The fresh workspace is idle. Check both sides of the retained window.
    boundary = dict(Epoch=control.epoch, Sequence=control.sequence - CHANGE_CAPACITY)
    retained = _changes(control, boundary)["Changes"]
    require(len(retained) == CHANGE_CAPACITY, "change-capacity")
    expired = dict(boundary, Sequence=boundary["Sequence"] - 1)
    rejected = control.call("changes", After=expired, expected_error="resync")
    snapshot = _snapshot_pages(control, fixtures, revision)
    cursor = snapshot["Position"]
    control.progress("calendar")
    launches, pending = [], []
    runs, claims, operations = {}, set(), set()
    notices = NoticeAudit()
    recovered = None
    for index, fixture in enumerate(fixtures):
        operation = str(uuid.uuid4())
        command = dict(Revision=revision, Version=snapshot["Profile"]["Version"],
                       Operation=operation, Target=fixture.slot)
        other = fixtures[(index + 1) % BATCH_COUNT].slot
        completed, launches = _execute(control, scripts, command, other, launches, index == LOST_REPLY_INDEX)
        batch = completed["Batch"]
        if index == LOST_REPLY_INDEX:
            recovered = batch
        require(batch not in runs and operation not in operations and completed["Claim"] not in claims,
                "duplicate-run-identity")
        operations.add(operation)
        claims.add(completed["Claim"])
        runs[batch] = (command, completed)
        notices.observe(control.call("notices")["Notices"], batch, fixture.name)
        pending.append(batch)
        if len(pending) == 10 or index + 1 == BATCH_COUNT:
            cursor = _settlements(control, cursor, pending)
            pending.clear()
        if (index + 1) % 25 == 0:
            control.progress(f"settled={index + 1}")

    final = _snapshot_pages(control, fixtures, revision)
    require(final["Active"] is None and final["Unresolved"] is None and
            final["Profile"]["Policy"]["HostPid"] == host_pid, "host-not-idle")
    history = _history_pages(control)
    history_ids = {row["Batch"] for row in history}
    require(len(history) == len(history_ids) == BATCH_COUNT and
            history_ids == runs.keys() == notices.batches, "history-batches")
    for row in history:
        _check_run(row, *runs[row["Batch"]])
    totals = control.call("totals")
    require(totals["More"] is False and len(totals["Totals"]) == 1, "settlement-totals")
    local = totals["Totals"][0]
    require(local["Channel"] == "" and local["Completed"] == len(runs) and
            local["Failed"] == local["Stopped"] == local["Uncertain"] == 0, "settlement-totals")
    require(control.call("notices")["Notices"] == notices.window, "late-notice")
    _settlements(control, cursor, [])
    require(_launches(scripts) == launches, "late-worker-launch")
    return validate_evidence({
        "schema": 1, "batches": len(runs), "launches": len(launches), "settled": local["Completed"],
        "historyRows": len(history), "historyUnique": len(history_ids) == len(history),
        "snapshotRows": len(final["Tasks"]), "snapshotPageSize": PAGE_SIZE, "changeCapacity": len(retained),
        "staleCursorRejected": rejected["Error"]["Code"] == "resync", "lostReplyLookedUp": recovered in runs,
        "duplicateStartRejected": len(launches) == len(operations),
        "conflictRejected": True, "notices": len(notices.batches), "noticesUnique": len(notices.ids) == 3 * len(runs),
        "settlementState": "completed",
    })


def run_live(backend: Path, worker: Path, program_fixture: Optional[Path] = None,
             evidence: Optional[Path] = None) -> None:
    _hosted_guard()
    try:
        from check_workspace_input_recovery import plain, workspace_base
        from backend_programs import start_approved_host
    except ImportError as error:
        raise CheckFailed("approved-host-fixtures-missing") from error

    backend = backend.resolve(strict=True)
    worker = worker.resolve(strict=True)
    server = (backend / "server" / "Yomori.Host.exe").resolve(strict=True)
    client = (backend / "client" / "Yomori.Control.exe").resolve(strict=True)
    require(backend.is_dir() and worker.is_dir(), "backend-worker-directory")
    require(server.is_file() and client.is_file(), "backend-pair")
    plain(worker)
    expected_fixture = (worker.parent / "program-fixture" / "HostProgramFixture.exe").resolve()
    fixture = (program_fixture or expected_fixture).resolve(strict=True)
    require(fixture == expected_fixture and fixture.name == "HostProgramFixture.exe" and fixture.is_file(),
            "program-fixture")

    base = workspace_base()
    workspace = uuid.uuid4().hex
    root = (base / workspace).resolve()
    scripts = root / "scripts"
    process = None
    success = False
    env = _safe_environment()
    try:
        root.mkdir()
        shutil.copytree(worker, scripts)
        (scripts / "fixture.flag").touch()
        process = start_approved_host(
            [str(server), "--workspace", workspace, "--allow-local"],
            client=client, workspace_root=root, worker=worker, programs=("HostWorker.exe",),
        )
        control = LiveControl(client, workspace, env)
        data = run_batches(control, scripts, process.pid)
        control.call("prepare-shutdown")
        control.call("shutdown")
        require(process.wait(timeout=20) == 0, "host-shutdown")
        require(len(_launches(scripts)) == data["launches"], "post-shutdown-launch")
        if evidence is not None:
            evidence_path = evidence.resolve()
            require(backend in evidence_path.parents, "evidence-outside-backend")
            write_evidence(evidence_path, data)
        success = True
        control.progress("PASS 100 batches, 100 notices per category, caller discarded Control output")
    finally:
        if process is not None:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
            process.stdout.close()
        if success and root.exists() and root.parent == base:
            shutil.rmtree(root)


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Hosted original WinUI backend batch recovery check")
    parser.add_argument("backend", type=Path)
    parser.add_argument("worker", type=Path)
    parser.add_argument("agent", nargs="?", type=Path, help=argparse.SUPPRESS)
    parser.add_argument("--program-fixture", type=Path, default=None, help=argparse.SUPPRESS)
    parser.add_argument("--evidence", type=Path, default=None, help=argparse.SUPPRESS)
    args = parser.parse_args(argv)
    run_live(args.backend, args.worker, args.program_fixture, args.evidence)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except CheckFailed as error:
        raise SystemExit(f"Original batch recovery rejected ({error})") from None
    except Exception as error:
        # Never include paths, raw replies, process arguments or workspace IDs in uploaded logs.
        raise SystemExit(f"Original batch recovery rejected ({type(error).__name__})") from None
