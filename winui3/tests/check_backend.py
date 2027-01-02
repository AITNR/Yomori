"""Windows CI integration test of the shipped binaries in a disposable data root."""
from contextlib import contextmanager
from datetime import datetime, timedelta
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import time
import tempfile
import uuid

try:
    from backend_programs import start_approved_host, start_unapproved_host
except ModuleNotFoundError as exc:
    if exc.name != "backend_programs":
        raise
    raise SystemExit("Missing backend_programs.py. Run the GitHub Actions verify-host-split backend job.") from None

WORKER = ("HostWorker.exe",)
STEPS = WORKER + ("FirstStep.exe", "SecondStep.exe")
CLEANUP = WORKER + ("CleanupLauncher.exe", "CleanupGame.exe")
soak = sys.argv[1:2] == ["--local-soak"]
catalog = sys.argv[1:2] == ["--local-catalog"]
local_replay = soak or catalog or sys.argv[1:2] == ["--local-replay"]
if not __debug__ or sys.platform != "win32" or (not local_replay and os.getenv("GITHUB_ACTIONS") != "true"):
    raise SystemExit("Full integration requires Windows Actions. Use --local-replay for the isolated failure fixture.")

if local_replay:
    if soak:
        from prepare_host_soak import copy_soak_inputs, verify_soak
        build, soak_mode, soak_files, soak_source = verify_soak(sys.argv[2:])
    else:
        build = Path(sys.argv[2]).resolve(strict=True)
    scratch = tempfile.TemporaryDirectory(prefix="yomori-replay-check-")
    if soak:
        package, worker = copy_soak_inputs(build, Path(scratch.name), soak_files)
        print("SOAK_SOURCE", json.dumps(soak_source, sort_keys=True), flush=True)
    else:
        package = Path(scratch.name)
        for role in ("server", "client"):
            shutil.copytree(build / "backend" / role, package / role)
        worker = build / "worker"
else:
    package, worker, agent_program = map(lambda p: Path(p).resolve(), sys.argv[1:])
server = package / "server" / "Yomori.Host.exe"
client = package / "client" / "Yomori.Control.exe"
assert server.is_file() and client.is_file()
assert not any(p.name.lower() in {"yomori.exe", "yomori.dll", "microsoft.ui.xaml.dll", "yomori.app.dll"}
               for p in package.rglob("*"))
workspace = uuid.uuid4().hex
base = Path(os.environ["LOCALAPPDATA"]) / "Yomori" / "HostWorkspaces"
root = base / workspace
assert not root.exists()
scripts = root / "scripts"
shutil.copytree(worker, scripts)
(scripts / "fixture.flag").touch()
starts = scripts / "starts.txt"
finish = scripts / "finish.flag"
command = [str(server), "--workspace", workspace]
process = None


import http.client
import socket

with socket.socket() as reserve:
    reserve.bind(("127.0.0.1", 0))
    mcp_port = reserve.getsockname()[1]
mcp_token = uuid.uuid4().hex + uuid.uuid4().hex


def rpc(method, params=None, status=200, path="/mcp/", **headers):
    conn = http.client.HTTPConnection("127.0.0.1", mcp_port, timeout=15)
    try:
        conn.request("POST", path, json.dumps(dict(jsonrpc="2.0", id=17, method=method, params=params or {})),
                     {"Content-Type": "application/json", "Authorization": "Bearer " + mcp_token, **headers})
        reply = conn.getresponse()
        assert reply.status == status, (reply.status, method)
        if status == 200:
            result = json.loads(reply.read())
            assert result["id"] == 17 and mcp_token not in str(result)
            return result
    finally:
        conn.close()


def invoke(tool, fail=False, **args):
    result = rpc("tools/call", dict(name=tool, arguments=args))["result"]
    assert result["isError"] is fail, result
    return json.loads(result["content"][0]["text"])


@contextmanager
def held_mcp_reads(total):
    # Leave the final byte unsent until after the stop is accepted on another transport.
    connections = []
    body = json.dumps(dict(jsonrpc="2.0", id=47, method="tools/call",
                           params=dict(name="yomori_status", arguments={}))).encode()
    try:
        for _ in range(total):
            conn = http.client.HTTPConnection("127.0.0.1", mcp_port, timeout=12)
            connections.append(conn)
            conn.putrequest("POST", "/mcp/")
            conn.putheader("Content-Type", "application/json")
            conn.putheader("Authorization", "Bearer " + mcp_token)
            conn.putheader("Content-Length", str(len(body)))
            conn.endheaders(body[:-1])
        yield
        for conn in connections:
            conn.send(body[-1:])
        for conn in connections:
            reply = json.loads(conn.getresponse().read())
            assert reply["id"] == 47 and not reply["result"]["isError"]
    finally:
        for conn in connections:
            conn.close()


def boot(allow=True, mcp=None, *, programs=None):
    global process
    flags = ["--allow-local"] if allow else []
    env = os.environ.copy()
    if mcp:
        flags.append("--allow-mcp")
        if mcp == "write":
            flags.append("--allow-mcp-write")
        env.update(YOMORI_WORKSPACE_MCP_PORT=str(mcp_port), YOMORI_WORKSPACE_MCP_TOKEN=mcp_token)
    if programs is None:
        programs = WORKER if allow else ()
    if programs:
        process = start_approved_host(command + flags, client=client, workspace_root=base / workspace,
                                      worker=worker, programs=programs, env=env)
    else:
        process = start_unapproved_host(command + flags, env=env)
    print(f"ready pid={process.pid} workers={len(programs)}", flush=True)


def call(method, error=None, epoch=None, *, workspace_id=None, redact=False, **fields):
    if "Operation" in fields:
        fields["Operation"] = str(uuid.UUID(fields["Operation"]))
    payload = json.dumps(dict(Method=method, **fields)) + "\n"
    result = subprocess.run([str(client), workspace_id or workspace, "request"] + ([epoch] if epoch else []),
                            input=payload, encoding="utf-8", stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE if redact else None, timeout=18)
    expected = error if isinstance(error, tuple) else (error,)
    assert result.returncode in (0, 3), (method, result.returncode, None if redact else result.stdout[:700])
    reply = json.loads(result.stdout)
    code = None if reply["Error"] is None else reply["Error"]["Code"]
    assert code in expected and result.returncode == (3 if code else 0), (method, code if redact else reply)
    return reply


def write(method, revision=0, op=None, **fields):
    return call(method, Operation=op or uuid.uuid4().hex, Revision=revision, **fields)


def sample_reopen(view, lease):
    # New client process each time. Never connect the fixture desktop or issue input.
    # A retained host and graphics worker must return to zero viewer leases on each cycle.
    host, worker_pid = process.pid, view["Pid"]
    epoch, samples, costs = None, [], []
    def resources(cycle):
        code = (f"Get-Process -Id {host},{worker_pid} -ErrorAction Stop | "
                "Select-Object Id,HandleCount,PrivateMemorySize64,WorkingSet64,"
                "@{Name='Threads';Expression={$_.Threads.Count}},@{Name='Start';Expression={$_.StartTime.ToFileTimeUtc()}} | "
                "ConvertTo-Json -Compress")
        rows = json.loads(subprocess.check_output(["pwsh", "-NoProfile", "-NonInteractive", "-Command", code], timeout=20))
        assert sorted(row["Id"] for row in rows) == sorted([host, worker_pid])
        assert all(row["HandleCount"] > 0 and row["Threads"] > 0 and row["PrivateMemorySize64"] > 0 for row in rows)
        by_pid = {row["Id"]: row for row in rows}
        if samples:
            assert all(row["Start"] == samples[0]["processes"][pid]["Start"] for pid, row in by_pid.items())
        samples.append(dict(cycle=cycle, processes=by_pid, at_ns=time.perf_counter_ns()))
    for cycle in range(1, 56):
        owner = dict(lease, Lease=str(uuid.uuid4()))
        observer = dict(lease, Lease=str(uuid.uuid4()), Name="observer")
        messages = [dict(owner, Method="surface-mount")]
        if cycle % 2 == 0:
            messages.append(dict(observer, Method="surface-mount"))
        messages += [dict(Method="snapshot"), dict(owner, Method="surface-unmount")]
        if cycle % 2 == 0:
            messages.append(dict(lease, Lease=observer["Lease"], Method="surface-unmount"))
        messages.append(dict(Method="snapshot"))
        started = time.perf_counter_ns()
        output = subprocess.run([str(client), workspace, "view-requests"], timeout=20, check=True,
            input="".join(json.dumps(m) + "\n" for m in messages), encoding="utf8", stdout=subprocess.PIPE)
        elapsed = time.perf_counter_ns() - started
        replies = [json.loads(line) for line in output.stdout.splitlines()]
        assert len(replies) == len(messages) and all(not r["Error"] for r in replies), replies
        epoch = epoch or replies[0]["Position"]["Epoch"]
        assert all(r["Position"]["Epoch"] == epoch for r in replies)
        for reply, expected in zip([r for r in replies if r.get("Snapshot")], [1 if cycle % 2 else 2, 0], strict=True):
            state = reply["Snapshot"]
            surface, = state["Surfaces"]
            policy = state["Profile"]["Policy"]
            assert policy["HostPid"] == host and policy["Viewers"] == surface["Viewers"] == expected
            assert surface["Pid"] == worker_pid and surface["Instance"] == view["Instance"] and surface["Mounted"] == bool(expected)
            assert surface["State"] == "ready" and not state["Active"]
        if cycle > 5:
            costs.append(elapsed)
        if cycle % 10 == 5:
            resources(cycle - 5)
    assert len(costs) == 50 and len(samples) == 6
    time.sleep(2)
    resources(50)
    idle = samples.pop()
    print("REOPEN_IDLE", json.dumps(dict(worker=worker_pid, elapsed_ns=idle["at_ns"] - samples[-1]["at_ns"],
        handles=[row["processes"][worker_pid]["HandleCount"] for row in [*samples, idle]],
        idle=idle), separators=(",", ":")), flush=True)
    print("REOPEN_RESOURCES", json.dumps(dict(host=host, worker=worker_pid, epoch=epoch, warmup=5, cycles=50,
          cycle_ns=costs, p95_ns=sorted(costs)[47], samples=samples), separators=(",", ":")), flush=True)


def sample_control_latency(view, lease):
    # Include Control's stdio framing and each fresh authenticated Host pipe. Avoid
    # measuring Python JSON parsing or confusing renew admission with frame delivery.
    import threading
    viewer = subprocess.Popen([str(client), workspace, "view-requests"], stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, encoding="utf8")
    watchdog = threading.Timer(70, viewer.kill)
    watchdog.start()
    try:
        epoch = None
        def exchange(method):
            nonlocal epoch
            payload = dict(Method=method) if method == "snapshot" else dict(lease, Method=method)
            line = json.dumps(payload) + "\n"
            start = time.perf_counter_ns()
            viewer.stdin.write(line)
            viewer.stdin.flush()
            response = viewer.stdout.readline()
            elapsed = time.perf_counter_ns() - start
            assert response, (method, viewer.poll())
            result = json.loads(response)
            assert not result["Error"], result["Error"]
            epoch = epoch or result["Position"]["Epoch"]
            assert result["Position"]["Epoch"] == epoch
            if method == "snapshot":
                state = result["Snapshot"]
                assert state["Profile"]["Policy"]["HostPid"] == process.pid and state["Active"] is None
                surface, = state["Surfaces"]
            else:
                surface = result["Surface"]
            assert surface["Pid"] == view["Pid"] and surface["Instance"] == view["Instance"]
            assert surface["State"] == "ready" and surface["Viewers"] == int(method != "surface-unmount")
            return elapsed
        exchange("surface-mount")
        for run in range(1, 4):
            samples = {"snapshot": [], "surface-renew": []}
            for index in range(210):
                for method, values in samples.items():
                    elapsed = exchange(method)
                    if index >= 10:
                        values.append(elapsed)
                time.sleep(.015)
            for method, values in samples.items():
                ordered = sorted(values)
                assert len(ordered) == 200
                print("CONTROL_TIMING", json.dumps(dict(round=run, method=method, host=process.pid,
                      client=viewer.pid, worker=view["Pid"], p50_ns=ordered[99], p95_ns=ordered[189],
                      max_ns=ordered[-1], samples_ns=values), separators=(",", ":")), flush=True)
        exchange("surface-unmount")
        viewer.stdin.close()
        assert viewer.wait(8) == 0
    finally:
        watchdog.cancel()
        if viewer.poll() is None:
            viewer.kill()
            viewer.wait(8)
        viewer.stdin.close()
        viewer.stdout.close()


def finish_wizard():
    view = call("snapshot")["Snapshot"]
    profile = view["Profile"]
    policy = profile["Policy"]
    assert policy["WizardPending"] and not policy["UploadActive"]
    revision = view["Revision"]
    name = "automatic" if view["Automatic"] else "manual"
    operation = uuid.uuid4().hex
    args = dict(Name=name, Version=profile["Version"], Enabled=True)
    write("complete-wizard", revision, op=operation, **args)
    state = call("snapshot")["Snapshot"]
    assert not state["Profile"]["Policy"]["WizardPending"]
    assert state["Profile"]["Policy"]["UploadChoice"] == policy["UploadChoice"]
    assert state["Revision"] == revision and state["Automatic"] == view["Automatic"]
    return revision, operation, args


def until(read, ok, seconds=12):
    end = time.monotonic() + seconds
    while True:
        value = read()
        if ok(value):
            return value
        assert time.monotonic() < end, value
        time.sleep(.15)


def check_session_exclusion(initial):
    # A distinct workspace cannot be blocked by the first workspace's .host.lock.
    other = uuid.uuid4().hex
    assert other != workspace and not (base / other).exists()
    assert subprocess.run([str(server), "--workspace", other], timeout=10).returncode == 4
    assert process.poll() is None and not (base / other).exists()
    current = call("snapshot")["Snapshot"]
    assert current["Profile"]["Policy"]["HostPid"] == process.pid and current == initial
    print("PASS session excludes another workspace, original host still responsive", flush=True)


def next_rule_minute():
    return (datetime.now() + timedelta(seconds=90)).replace(second=0, microsecond=0)


def check_clock_claim(run, due, records, receipt, starts_expected):
    assert datetime.fromisoformat(run["Started"]).timestamp() >= due.timestamp()
    matches = [row for row in records if row["Token"] == run["Claim"]]
    assert len(matches) == 1, "history must match exactly one persisted calendar claim"
    assert matches[0]["SlotId"] == run["Slot"] and matches[0]["Day"] == due.date().isoformat()
    pids = receipt.read_text().splitlines()
    assert len(pids) == starts_expected and all(int(pid) > 0 for pid in pids)


def unattended_rules(task):
    # Keep the daily case on the original host. Release its session mutex before
    # starting any additional Host, without disturbing the recovery fixture.
    due = next_rule_minute()
    timed = write("save-slot", 3, Name=task, Time=due.strftime("%H:%M"))["ObjectId"]
    write("automatic", 4, Enabled=True)
    assert (due - datetime.now()).total_seconds() > 3
    until(count, lambda n: n == 3, 105)  # No client is connected while the timer fires.
    result = until(lambda: call("history")["History"][0], lambda r: r["State"] == "completed")
    assert result["Slot"] == timed and result["Claim"]
    view = call("snapshot")["Snapshot"]
    assert view["Profile"]["Policy"]["HostPid"] == process.pid and view["Automatic"] and view["TodayScope"] == "daily"
    close()
    doc = json.loads((root / "daily_orchestration.v2.json").read_text(encoding="utf-8-sig"))
    assert len(doc["Runs"]) == 3 and len({r["Token"] for r in doc["Runs"]}) == 3
    check_clock_claim(result, due, doc["Runs"], starts, 3)
    print("PASS headless real clock, starts=3 results=3 claims=3", flush=True)
    for mode in ("weekly", "date", "rest"):
        competing_rules(mode)
    return doc  # The later import and pagination cases reuse the original daily calendar.


def competing_rules(mode):
    ident = uuid.uuid4().hex
    folder = base / ident / "scripts"
    folder.parent.mkdir()
    host = None
    try:
        shutil.copytree(worker, folder)
        (folder / "fixture.flag").touch()
        (folder / "finish.flag").touch()
        host = start_approved_host([str(server), "--workspace", ident, "--allow-local"], client=client,
                                   workspace_root=folder.parent, worker=worker, programs=WORKER)
        initial = call("snapshot", workspace_id=ident)["Snapshot"]
        write("complete-wizard", initial["Revision"], workspace_id=ident, Name="manual", Enabled=True,
              Version=initial["Profile"]["Version"])
        saved = write("save-task", workspace_id=ident, Name="rule-" + mode, Executable="HostWorker.exe")
        revision = saved["Revision"]
        due = next_rule_minute()
        day, week = due.date().isoformat(), f"week-{due.weekday()}"
        scopes = ("daily", week) if mode == "weekly" else ("daily", week, day)
        for scope in scopes:
            if scope == day and mode == "rest":
                result = write("rest-day", revision, workspace_id=ident, Scope=scope, Enabled=True)
            else:
                result = write("save-slot", revision, workspace_id=ident, Name=saved["ObjectId"],
                               Scope=scope, Time=due.strftime("%H:%M"))
                expected = result["ObjectId"]
            revision = result["Revision"]
        write("automatic", revision, workspace_id=ident, Enabled=True)
        assert (due - datetime.now()).total_seconds() > 3
        # No Control requests across the boundary. A rest day has no worker to
        # signal it, so allow several one-second ticks before checking absence.
        observe = due + timedelta(seconds=3 if mode == "rest" else 0)
        until(datetime.now, lambda now: now >= observe, 105)
        receipt = folder / "starts.txt"
        if mode != "rest":
            until(lambda: receipt.exists() and receipt.stat().st_size > 0, bool, 15)
            until(lambda: call("snapshot", workspace_id=ident)["Snapshot"]["Active"], lambda active: active is None)
        view = call("snapshot", workspace_id=ident)["Snapshot"]
        assert view["Profile"]["Policy"]["HostPid"] == host.pid and view["Automatic"]
        assert view["TodayScope"] == (week if mode == "weekly" else day)
        runs = call("history", workspace_id=ident)["History"]
        if mode == "rest":
            assert not receipt.exists() and not view["Today"] and not runs
        else:
            run, = runs
            assert run["Slot"] == expected and run["Claim"] and run["State"] == "completed"
        call("prepare-shutdown", workspace_id=ident)
        call("shutdown", workspace_id=ident)
        assert host.wait(15) == 0
        calendar = folder.parent / "daily_orchestration.v2.json"
        records = json.loads(calendar.read_text(encoding="utf-8-sig"))["Runs"]
        if mode == "rest":
            assert not records and not receipt.exists()
        else:
            assert len(records) == 1
            check_clock_claim(run, due, records, receipt, 1)
        print("PASS unattended wall clock", mode, due.isoformat(), "claims", len(runs), flush=True)
    finally:
        if host is not None:
            if host.poll() is None:
                host.kill()
                host.wait(15)
            host.stdout.close()
        if folder.parent.resolve() == base.resolve() / ident:
            shutil.rmtree(folder.parent)


def count():
    return len(starts.read_text().splitlines()) if starts.exists() else 0


def close(*, prompt_epoch=None):
    # Wait for the last task to settle. A recovery hold keeps Maintenance true
    # across restarts, so let prepare-shutdown decide whether exit is allowed.
    deadline = time.monotonic() + 15
    while True:
        view = call("snapshot")["Snapshot"]
        if view["Active"] is None:
            break
        assert time.monotonic() < deadline, ("prepare-shutdown", "busy")
        time.sleep(.1)
    if prompt_epoch is None:
        call("prepare-shutdown")
        call("shutdown")
    else:
        # A one-shot Control owns the prompt. Other PIDs cannot dismiss it.
        # Allow the 60 s DesktopPrompt lifetime and the Host's next sweep.
        deadline = time.monotonic() + 65
        while True:
            reply = call("prepare-shutdown", epoch=prompt_epoch, error=(None, "busy"))
            error = reply["Error"]
            if error is None:
                break
            assert error["Stage"] == "admission" and error["MayHaveApplied"] is False, error
            assert time.monotonic() < deadline, "desktop prompt still blocking shutdown after expiry"
            time.sleep(2)
        call("shutdown", epoch=prompt_epoch)
    assert process.wait(10) == 0


def local_edit(method, **fields):
    return write(method, call("snapshot")["Snapshot"]["Revision"], **fields)


def set_task_notifications(*, local, remote):
    profile = call("snapshot")["Snapshot"]["Profile"]
    for target, enabled in (("notify_local_task_done", local), ("task-notices", remote)):
        local_edit("profile", Version=profile["Version"], Target=target, Enabled=enabled)
        profile = call("snapshot")["Snapshot"]["Profile"]
    assert profile["Preferences"]["NotifyLocalTaskDone"] is local and profile["TaskNotices"] is remote
    return profile


def replay_checks(timed_task, timeout_slot, marker):
    # The full timeout queue also contains FirstStep. Local replay has only its parent.
    programs = WORKER if local_replay else WORKER + ("FirstStep.exe",)
    boot(programs=programs)
    replay = dict(Target=timed_task, Name="回放", Executable="plan.json", Seconds=2, Enabled=True, Destination=0)
    local_edit("save-replay", **dict(replay, Executable="../plan.json"), error="rejected")
    change = uuid.uuid4().hex
    local_edit("save-replay", **replay, op=change)
    projected = next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == timed_task)
    gui, = projected["Children"]
    assert gui["Kind"] == "gui_click" and gui["Locator"] == "annotated" and gui["Executable"] == "plan.json"
    call("preview-replay", Target=timed_task, Child=gui["Id"], Channel="", error="denied")
    prior_count = count()
    local_edit("start", Target=timeout_slot, error="rejected")
    assert count() == prior_count
    close()
    media = package / "agent-rust" / "gui"
    media.mkdir(parents=True, exist_ok=True)
    for leaf in ("GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs"):
        if local_replay:
            (media / leaf).write_text("exit 8\n")
        else:
            shutil.copyfile(Path(__file__).resolve().parents[1] / "tools" / leaf, media / leaf)
    command.append("--allow-replay")
    boot(programs=programs)
    view = call("snapshot")["Snapshot"]
    permissions = view["Profile"]["Policy"]
    assert permissions["Replay"] and not any(permissions[k] for k in ("AgentRepair", "SessionFinish", "AutoConnect", "Shots"))
    selection = dict(Revision=view["Revision"], Target=timed_task, Channel="", Child=gui["Id"])
    replay_path = scripts / "plan.json"
    for invalid in [dict(version=2), dict(version=2, window=dict(process="Other"), steps=[dict(kind="annotated", xRel=0, yRel=0)]),
                    dict(version=2, window=dict(process="HostWorker"), steps=[dict(kind="annotated", xRel=1, yRel=0)])]:
        replay_path.write_text(json.dumps(invalid))
        call("preview-replay", **selection, error="invalid")
    replay_path.write_text(json.dumps(dict(version=2, window=dict(process="HostWorker"), steps=[dict(kind="annotated", xRel=.3, yRel=.4)])))
    offer = call("preview-replay", **selection)["Arguments"]
    assert not offer["Approved"] and offer["Program"] == "HostWorker.exe"
    # The next Control process cannot use the offer issued to a different PID.
    call("grant-replay", **selection, Instance=offer["Confirmation"], Enabled=True, error="invalid")
    call("grant-replay", **selection, Enabled=False)
    assert count() == prior_count
    local_edit("undo", Target=change)
    change = uuid.uuid4().hex
    local_edit("save-replay", **dict(replay, Destination=2), op=change)
    view = call("snapshot")["Snapshot"]
    control, = next(t for t in view["Tasks"] if t["Id"] == timed_task)["Children"]
    assert control["Locator"] == "uia"
    selection.update(Revision=view["Revision"], Child=control["Id"])
    window = dict(c="Window", n="fixture", a="", i=0)
    button = dict(c="Button", n="", a="ok", i=0)
    action = dict(kind="click", button="left", path=[window, button], ms=10)
    def profile(step):
        replay_path.write_text(json.dumps(dict(version=1, window=dict(process="HostWorker"), actions=[step])))
    for bad in [dict(action, kind="key"), dict(action, button="right"), dict(action, path=[window]),
                dict(action, path=[window, dict(button, a="")]), dict(action, path=[window, dict(button, i=-1)])]:
        profile(bad)
        call("preview-replay", **selection, error="invalid")
    profile(action)
    offer = call("preview-replay", **selection)["Arguments"]
    assert not offer["Approved"] and offer["Confirmation"]
    local_edit("start", Target=timeout_slot, error="rejected")
    assert count() == prior_count
    # Deliberately inert component. No desktop API or real input even if the file-change check regresses.
    fixture = media / "GuiReplay.ps1"
    original_script = fixture.read_bytes()
    fixture.write_text("exit 7\n")
    import threading
    confirmer = subprocess.Popen([str(client), workspace, "replay-requests"], stdin=subprocess.PIPE,
                                 stdout=subprocess.PIPE, encoding="utf8")
    watchdog = threading.Timer(100, confirmer.kill)
    watchdog.start()
    def confirmation(method, **extra):
        confirmer.stdin.write(json.dumps(dict(Method=method, **selection, **extra)) + "\n")
        confirmer.stdin.flush()
        return json.loads(confirmer.stdout.readline())
    try:
        token = confirmation("preview-replay")["Arguments"]["Confirmation"]
        profile(dict(action, ms=20))
        assert confirmation("grant-replay", Enabled=True, Instance=token)["Error"]["Code"] == "invalid"
        profile(action)
        assert confirmation("grant-replay", Enabled=True, Instance=token)["Error"]["Code"] == "invalid"
        token = confirmation("preview-replay")["Arguments"]["Confirmation"]
        assert confirmation("grant-replay", Enabled=True, Instance=token)["Arguments"]["Approved"]
        assert confirmation("grant-replay", Enabled=True, Instance=token)["Error"]["Code"] == "invalid"
        finish.unlink(missing_ok=True)
        marker.touch()
        began = time.monotonic()
        failed = local_edit("start", Target=timeout_slot)["Run"]
        until(count, lambda n: n == prior_count + 1)
        terminal = until(lambda: call("operation", Operation=failed["Operation"])["Run"],
                         lambda r: r["State"] != "running", 55)
        print("replay terminal seconds", round(time.monotonic() - began, 2), flush=True)
        assert terminal["State"] == "failed", terminal
        events = call("activity", Target=failed["Batch"])["Activity"]
        assert [e["State"] for e in reversed(events)] == ["started", "started", "failed", "failed"], events
        assert all(e["Index"] == 1 for e in events), events
        pid = int(starts.read_text().splitlines()[-1])
        subprocess.run(["pwsh", "-NoProfile", "-Command", f"if (Get-Process -Id {pid} -ErrorAction SilentlyContinue) {{exit 1}};exit 0"],
                       check=True, timeout=10)
        if local_replay:
            wait_op = uuid.uuid4().hex
            local_edit("append-wait", Target=timeout_slot, Seconds=3, Destination=0, Enabled=True, op=wait_op)
            selection.update(Revision=call("snapshot")["Snapshot"]["Revision"])
            waiting = local_edit("start", Target=timeout_slot)["Run"]
            profile(dict(action, ms=25))
            try:
                blocked = until(lambda: call("operation", Operation=waiting["Operation"])["Run"],
                                lambda r: r["State"] != "running", 20)
                assert blocked["State"] == "failed" and "未启动父程序" in blocked["Reason"], blocked
                assert count() == prior_count + 1
            finally:
                profile(action)
            print("PASS changed replay during pre-connect wait blocked before parent start", flush=True)
        assert not confirmation("grant-replay", Enabled=False)["Arguments"]["Approved"]
        if local_replay:
            local_edit("undo", Target=wait_op)
        print("PASS same-client approval, file replacement, single use, replay failure stops owned parent", flush=True)
    finally:
        finish.touch()
        marker.unlink(missing_ok=True)
        confirmer.stdin.close()
        confirmer.wait(10)
        watchdog.cancel()
        confirmer.stdout.close()
    close()
    fixture.write_bytes(original_script)
    command.remove("--allow-replay")
    boot(programs=programs)
    assert not call("snapshot")["Snapshot"]["Profile"]["Policy"]["Replay"]
    local_edit("undo", Target=change)
    print("PASS unapproved GUI subtask denied before parent launch and undo", flush=True)


def check_sky_schema(tool, write, allow_input):
    fields = tool["inputSchema"]["properties"]
    enabled = write and allow_input
    assert ("execute" in fields["action"]["enum"]) == enabled
    assert {"key", "keys", "step"}.intersection(fields) == ({"key", "keys", "step"} if enabled else set())
    assert ("foreground_sequence" in tool["description"]) == enabled
    assert ("instruct" in fields["action"]["enum"]) == write
    scopes = {"foreground_metadata", "foreground_preview"}
    if enabled:
        scopes.update(("foreground_navigation", "foreground_sequence"))
    if write:
        scopes.update(("window", "desktop"))
        strategies = ["absolute", "auto", "relative"] if enabled else ["auto"]
        assert sorted(fields["strategy"]["enum"]) == strategies
    else:
        assert "strategy" not in fields
    assert sorted(fields["scope"]["enum"]) == sorted(scopes)


def sky_checks(imported):
    sky_config = imported / "config.json"
    before_review = sky_config.read_bytes()
    preferences = json.loads(before_review.decode("utf-8-sig"))
    preferences["skydive"] = dict(enabled=True, control_enabled=True, external_enabled=True)
    sky_config.write_text(json.dumps(preferences))
    command.append("--allow-graphics")
    boot(False, mcp="read")
    tool, = (t for t in rpc("tools/list")["result"]["tools"] if t["name"] == "yomori_config")
    assert tool["annotations"]["readOnlyHint"] and tool["inputSchema"]["properties"]["action"]["enum"] == ["get"]
    summary = invoke("yomori_config", action="get", section="calendar")
    revision = summary["revision"]
    assert revision == call("snapshot")["Snapshot"]["Revision"]
    assert set(summary) == {"section", "revision", "calendar_mode", "counts"}
    query = dict(action="get", section="task_library")
    page = invoke("yomori_config", **query, limit=1)
    assert page["revision"] == revision and summary["counts"]["library"] >= 1
    row, = page["tasks"]["items"]
    assert set(row) == {"id", "archived", "version"}
    assert invoke("yomori_config", **query, task_id=row["id"])["item"] == row
    cursor = page["tasks"]["next_cursor"]
    if summary["counts"]["library"] > 1:
        assert cursor == "1"
        assert invoke("yomori_config", **query, cursor=cursor, expected_revision=revision)["tasks"]["items"][0] != row
    else:
        assert cursor is None
        cursor = "1"
        assert not invoke("yomori_config", **query, cursor=cursor, expected_revision=revision)["tasks"]["items"]
    assert invoke("yomori_config", True, **query, cursor=cursor, expected_revision=revision+1) == {"error": "stale"}
    for invalid in (dict(query, cursor=cursor), dict(query, task_id=row["id"], limit=1), dict(query, section="channels"),
                    dict(query, section="tasks"), dict(query, action="settings_update"), dict(query, path="hidden")):
        assert rpc("tools/call", dict(name="yomori_config", arguments=invalid))["error"]["code"] == -32602
    print("PASS redacted calendar and task library metadata, revision-bound pages and denied configuration writes", flush=True)
    header = "X-Yomori-Skydive-Client"
    caller = uuid.uuid4().hex
    def available_for(who):
        return {t["name"] for t in rpc("tools/list", **{header: who})["result"]["tools"]}
    assert "yomori_skydive" not in available_for("invalid") and "yomori_skydive" in available_for(caller)
    def scoped(name, who=caller, **args):
        return rpc("tools/call", dict(name="yomori_" + name, arguments=args), **{header: who})
    def value(response):
        assert not response["result"]["isError"], response
        return json.loads(response["result"]["content"][0]["text"])
    views = {"yomori_window", "yomori_screenshot", "yomori_frames"}
    assert views <= available_for(caller) and not views.intersection(available_for("invalid"))
    assert "yomori_input" not in available_for(caller)
    for tool_name, scope in (("window", "foreground_metadata"), ("screenshot", "foreground_preview"), ("frames", "foreground_frames")):
        params = dict(action="open" if tool_name == "frames" else "start", request=uuid.uuid4().hex)
        assert scoped(tool_name, **params, scope="foreground_navigation")["error"]["code"] == -32602
        assert scoped(tool_name, **params, channel="secret")["error"]["code"] == -32602
        begun = value(scoped(tool_name, **params))
        assert begun["phase"] == "pending_local_preview" and begun["scope"] == scope
        ticket = begun["review"]
        assert scoped(tool_name, uuid.uuid4().hex, action="progress", review=ticket)["result"]["isError"]
        for other in ("window", "screenshot", "skydive", "frames"):
            if other != tool_name:
                assert scoped(other, action="progress", review=ticket)["result"]["isError"]
        if tool_name == "frames":
            assert begun["step"] is None and begun["total"] == 5
            assert scoped(tool_name, action="acquire", review=ticket)["error"]["code"] == -32602
            assert scoped(tool_name, action="acquire", review=ticket, step=uuid.uuid4().hex)["result"]["isError"]
            assert scoped("screenshot", **dict(params, action="start"))["result"]["isError"]
            call("sky-review", Target=ticket, Enabled=True, Name="confirm-five-previews", error="denied")
        else:
            assert value(scoped(tool_name, action="poll", review=ticket))["phase"] == "pending_local_preview"
        ended = value(scoped(tool_name, action="close" if tool_name == "frames" else "stop", review=ticket))
        assert ended["phase"] == "cancelled" and ended["scope"] == scope and ended["delivered"] == 0
        assert value(scoped(tool_name, **params)) == ended
        assert scoped("skydive", action="result", review=ticket)["result"]["isError"]
    print("PASS scoped window, screenshot and frame tools, caller and receipt isolation, no preview without local approval", flush=True)
    def ask_sky(who, **args):
        return rpc("tools/call", dict(name="yomori_skydive", arguments=args), **{header: who})
    for args in [dict(action="start"), dict(action="targets", channel="test")]:
        assert ask_sky(caller, **args)["error"]["code"] == -32602
    pending = ask_sky(caller, action="targets")["result"]
    review = json.loads(pending["content"][0]["text"])
    assert not pending["isError"] and set(review) == {"phase", "review", "expires_in_ms"}, pending
    assert review["phase"] == "pending_local_preview" and 0 < review["expires_in_ms"] <= 30000
    assert ask_sky(uuid.uuid4().hex, action="targets")["result"]["isError"]
    call("sky-review", Target=review["review"], Enabled=True, error="denied")
    again = ask_sky(caller, action="targets")["result"]
    assert json.loads(again["content"][0]["text"])["review"] == review["review"]
    code = review["review"]
    for action in ("poll", "cancel"):
        for bad in (None, "0" * 32, "A" * 32, 42):
            assert ask_sky(caller, action=action, review=bad)["error"]["code"] == -32602
        assert ask_sky(caller, action=action)["error"]["code"] == -32602
        assert ask_sky(caller, action=action, review=code, extra=True)["error"]["code"] == -32602
        assert ask_sky(uuid.uuid4().hex, action=action, review=code)["result"]["isError"]
        assert ask_sky(caller, action=action, review=uuid.uuid4().hex)["result"]["isError"]
    def sky_reply(action, key):
        response = ask_sky(caller, action=action, review=key)["result"]
        assert not response["isError"]
        return json.loads(response["content"][0]["text"])
    assert sky_reply("poll", code)["review"] == code
    assert sky_reply("cancel", code) == {"phase": "cancelled", "review": code}
    assert ask_sky(caller, action="poll", review=code)["result"]["isError"]
    fresh = json.loads(ask_sky(caller, action="targets")["result"]["content"][0]["text"])["review"]
    assert fresh != code
    for action in ("poll", "cancel"):
        assert ask_sky(caller, action=action, review=code)["result"]["isError"]
    assert sky_reply("poll", fresh)["review"] == fresh
    assert sky_reply("cancel", fresh)["phase"] == "cancelled"
    observation = ask_sky(caller, action="observe")["result"]
    assert not observation["isError"]
    token = json.loads(observation["content"][0]["text"])["review"]
    assert token not in (fresh, code)
    assert ask_sky(caller, action="targets")["result"]["isError"]
    assert ask_sky(caller, action="observe", review=token)["error"]["code"] == -32602
    assert ask_sky(uuid.uuid4().hex, action="poll", review=token)["result"]["isError"]
    call("sky-review", Target=fresh, Enabled=False)
    call("sky-review", Target=token, Enabled=True, error="denied")
    status = sky_reply("poll", token)
    assert status["phase"] == "pending_local_preview" and set(status) == {"phase", "review", "expires_in_ms"}
    assert sky_reply("cancel", token)["phase"] == "cancelled"
    assert ask_sky(caller, action="poll", review=token)["result"]["isError"]
    def metadata(**fields):
        response = ask_sky(caller, **fields)["result"]
        assert not response["isError"], response
        return json.loads(response["content"][0]["text"])
    start = dict(action="start", request=uuid.uuid4().hex, scope="foreground_metadata")
    assert metadata(action="status") == dict(available=True, scope="foreground_metadata", control=False, maxSamples=5)
    for bad in [dict(start, scope="desktop"), dict(start, request="0" * 32), dict(start, text="private"),
                dict(start, request=42), dict(start, scope=None)]:
        assert ask_sky(caller, **bad)["error"]["code"] == -32602
    begun = metadata(**start)
    ticket = begun["review"]
    assert begun["phase"] == "pending_local_preview" and begun["delivered"] == 0
    assert not metadata(action="status")["available"]
    assert metadata(**start)["review"] == ticket
    assert ask_sky(uuid.uuid4().hex, **start)["result"]["isError"]
    assert ask_sky(caller, action="observe")["result"]["isError"]
    assert ask_sky(caller, **dict(start, request=uuid.uuid4().hex))["result"]["isError"]
    for action in ("progress", "result", "pause", "resume", "stop", "handoff"):
        assert ask_sky(uuid.uuid4().hex, action=action, review=ticket)["result"]["isError"]
        assert ask_sky(caller, action=action, review=token)["result"]["isError"]
        assert ask_sky(caller, action=action, review=ticket, extra=1)["error"]["code"] == -32602
    for action in ("pause", "poll", "progress", "pause", "result"):
        state = sky_reply(action, ticket)
        assert state["phase"] == "paused" and state["expires_in_ms"] <= begun["expires_in_ms"]
    assert sky_reply("resume", ticket)["phase"] == "pending_local_preview"
    call("sky-review", Target=ticket, Enabled=True, error="denied")
    call("sky-progress", Target=ticket, Enabled=True, error="invalid")
    assert call("sky-progress", Target=ticket)["ObjectId"] == "ended"
    terminal = sky_reply("handoff", ticket)
    assert terminal == dict(phase="handed_off", review=ticket, scope="foreground_metadata", delivered=0, expires_in_ms=0)
    assert metadata(**start) == terminal
    successor = metadata(**dict(start, request=uuid.uuid4().hex))["review"]
    assert successor != ticket
    for action in ("progress", "result", "stop", "handoff"):
        assert sky_reply(action, ticket) == terminal
        assert ask_sky(uuid.uuid4().hex, action=action, review=ticket)["result"]["isError"]
    for action in ("resume", "pause", "poll"):
        assert ask_sky(caller, action=action, review=ticket)["result"]["isError"]
    assert sky_reply("progress", successor)["phase"] == "pending_local_preview"
    assert sky_reply("stop", successor)["phase"] == "cancelled"
    preview = dict(start, scope="foreground_preview", request=uuid.uuid4().hex)
    assert ask_sky(caller, **dict(preview, request=start["request"]))["result"]["isError"]
    requested = metadata(**preview)
    assert requested["scope"] == "foreground_preview" and requested["phase"] == "pending_local_preview"
    assert ask_sky(caller, **dict(preview, scope="foreground_metadata"))["result"]["isError"]
    image_code = requested["review"]
    call("sky-review", Target=image_code, Enabled=True, Name="confirm-window-preview", error="denied")
    assert sky_reply("poll", image_code)["phase"] == "pending_local_preview"
    assert sky_reply("pause", image_code)["phase"] == "paused"
    assert sky_reply("poll", image_code)["phase"] == "paused"
    assert sky_reply("handoff", image_code)["delivered"] == 0
    assert metadata(**preview)["phase"] == "handed_off"
    assert ask_sky(caller, action="poll", review=image_code)["result"]["isError"]
    print("PASS independent window preview scope, no media without focused approval, pause and handoff")
    assert metadata(action="status")["available"]
    print("PASS Sky scoped start, pause, resume, handoff, receipt isolation and stale stop", flush=True)
    print("PASS Sky bounded observation separated from one-shot approval and stale local stop", flush=True)
    print("PASS Sky poll and cancellation isolated by caller and review", flush=True)
    if local_replay:
        for mode in ("embedded", "mstscax_capture"):
            snapshot = call("snapshot")["Snapshot"]
            version = snapshot["Profile"]["Version"]
            instance = uuid.uuid4()
            write("surface-prepare", snapshot["Revision"], op=instance.hex, Name=mode, Channel="test", Version=version, Enabled=True)
            def surfaces():
                return call("snapshot")["Snapshot"]["Surfaces"]
            ready, = until(surfaces, lambda rows: rows and rows[0]["State"] == "ready", 18)
            assert not ready["BackgroundPicture"] and not ready["PictureFresh"] and not ready["PictureQuiet"]
            target = dict(Instance=str(instance), Channel="test")
            call("surface-observe", **target, Enabled=True, Version=version, error="stale")
            call("surface-observe", **target, Enabled=True, Version="stale", error="stale")
            if mode == "embedded":
                assert not call("surface-observe", **target, Enabled=False)["Surface"]["BackgroundPicture"]
            assert surfaces() == [ready]
            call("surface-close", **target, Enabled=True)
            until(surfaces, lambda rows: not rows)
            call("surface-observe", **target, Enabled=True, Version=version, error="stale")
        print("PASS background observation denied on unconnected, wrong-mode and retired workers", flush=True)
        expiring = dict(start, request=uuid.uuid4().hex)
        code = metadata(**expiring)["review"]
        paused = sky_reply("pause", code)
        time.sleep(paused["expires_in_ms"] / 1000 + 0.2)
        expired = sky_reply("result", code)
        assert expired["phase"] == "expired" and expired["delivered"] == 0 and metadata(**expiring) == expired
        assert ask_sky(caller, action="resume", review=code)["result"]["isError"]
        print("PASS Sky paused deadline and expired request replay", flush=True)
    close()
    navigation = dict(action="start", scope="foreground_navigation", request=uuid.uuid4().hex, key="left")
    replay_enabled = "--allow-agent-replay" in command
    if replay_enabled:
        command.remove("--allow-agent-replay")
    try:
        for access, allow in (("read", True), ("write", False), ("write", True)):
            if allow:
                command.append("--allow-input")
            boot(False, mcp=access)
            enabled = access == "write" and allow
            sequence = dict(action="start", scope="foreground_sequence", request=uuid.uuid4().hex, keys=["up", "left", "left"])
            assert metadata(action="status")["control"] == enabled
            tools = rpc("tools/list", **{header: caller})["result"]["tools"]
            tool, = (t for t in tools if t["name"] == "yomori_skydive")
            assert ("yomori_input" in {t["name"] for t in tools}) == enabled
            assert ("yomori_connect" in {t["name"] for t in tools}) == (access == "write")
            invite = dict(action="request", request=uuid.uuid4().hex, channel="test", mode="mstscax_capture", disconnect=False)
            if access == "read":
                assert scoped("connect", **invite)["error"]["code"] == -32602
            elif local_replay:
                before = call("snapshot")["Snapshot"]
                assert not before["Surfaces"]
                assert scoped("connect", **dict(invite, disconnect=True))["result"]["isError"]
                for bad in (dict(invite, password="private"), dict(invite, channel=""), dict(invite, disconnect=1),
                            dict(invite, mode="other"), dict(invite, request="0" * 32)):
                    assert scoped("connect", **bad)["error"]["code"] == -32602
                invited = value(scoped("connect", **invite))
                review_id = invited["review"]
                assert invited["phase"] == "pending_local_confirmation" and set(invited) == {"review", "phase", "disconnect", "expires_in_ms"}
                assert value(scoped("connect", **invite))["review"] == review_id
                assert scoped("connect", **dict(invite, mode="embedded"))["result"]["isError"]
                assert scoped("connect", uuid.uuid4().hex, action="cancel", review=review_id)["result"]["isError"]
                claim = dict(Revision=before["Revision"], Instance=str(uuid.uuid4()), Channel="test", Name="mstscax_capture", Version=before["Profile"]["Version"])
                call("surface-invite", error="unavailable", **dict(claim, Name="embedded"))
                assert call("surface-invite", **claim)["ObjectId"] == "connect:" + review_id
                call("surface-invite", error="unavailable", **claim)
                call("surface-prompt", error="stale", Target=review_id, **claim)
                ended = value(scoped("connect", action="cancel", review=review_id))
                assert ended["phase"] == "cancelled" and value(scoped("connect", **invite)) == ended
                assert not call("snapshot")["Snapshot"]["Surfaces"]
                print("PASS connection invitation bound to target, caller and viewer, no automatic connection or credential exposure", flush=True)
            assert ("yomori_stop" in {t["name"] for t in tools}) == (access == "write")
            check_sky_schema(tool, access == "write", allow)
            if not enabled:
                assert ask_sky(caller, **navigation)["result"]["isError"]
                assert ask_sky(caller, **sequence)["result"]["isError"]
            else:
                click = dict(action="start", request=uuid.uuid4().hex, x=0, y=359, width=640, height=360)
                for bad in (dict(x=-1), dict(y=360), dict(x=640), dict(x=True), dict(width=0), dict(height=16385),
                            dict(key="left"), dict(button="right"), dict(x=0.5), dict(keys=["up", "left"])):
                    assert scoped("input", **dict(click, **bad))["error"]["code"] == -32602
                held = value(scoped("input", **click))
                assert held["scope"] == "foreground_click" and value(scoped("input", **click))["review"] == held["review"]
                assert scoped("input", **dict(click, x=1))["result"]["isError"]
                assert scoped("input", action="execute", review=held["review"])["result"]["isError"]
                ended = value(scoped("input", action="stop", review=held["review"]))
                assert ended["scope"] == "foreground_click" and ended["phase"] == "cancelled" and ended["delivered"] == 0
                assert value(scoped("input", **click)) == ended
                print("PASS click coordinates, immutable request, no unapproved input and no replay", flush=True)
                for direction in (dict(key="left"), dict(keys=["up", "left"])):
                    delegated = value(scoped("input", action="start", request=uuid.uuid4().hex, **direction))
                    delegated_id = delegated["review"]
                    assert delegated["phase"] == "pending_local_preview"
                    assert scoped("input", action="execute", review=delegated_id)["result"]["isError"]
                    assert scoped("skydive", action="stop", review=delegated_id)["result"]["isError"]
                    assert value(scoped("input", action="stop", review=delegated_id))["phase"] == "cancelled"
                for invalid in ("ctrl", "LEFT", "left+right", 1, None):
                    assert ask_sky(caller, **dict(navigation, key=invalid))["error"]["code"] == -32602
                assert ask_sky(caller, **dict(navigation, scope="foreground_preview"))["error"]["code"] == -32602
                pending = metadata(**navigation)
                code = pending["review"]
                assert pending["phase"] == "pending_local_preview" and pending["scope"] == navigation["scope"]
                assert metadata(**navigation)["review"] == code
                assert ask_sky(caller, **dict(navigation, key="right"))["result"]["isError"]
                call("sky-review", Target=code, Enabled=True, Name="confirm-key-left", error="denied")
                assert sky_reply("poll", code)["delivered"] == 0
                assert ask_sky(caller, action="execute", review=code)["result"]["isError"]
                assert sky_reply("pause", code)["phase"] == "paused"
                assert ask_sky(caller, action="execute", review=code)["result"]["isError"]
                final = sky_reply("handoff", code)
                assert final["phase"] == "handed_off" and final["delivered"] == 0
                assert sky_reply("result", code) == final
                assert metadata(**navigation) == final and "key" not in final
                for other in ("right", "up", "down"):
                    assert ask_sky(caller, **dict(navigation, key=other))["result"]["isError"]
                assert ask_sky(caller, action="execute", review=code)["result"]["isError"]
                assert ask_sky(uuid.uuid4().hex, action="result", review=code)["result"]["isError"]
                for invalid in (None, "left,right", [], ["left"], ["left"] * 6, ["up", 1], ["left", "enter"]):
                    assert ask_sky(caller, **dict(sequence, keys=invalid))["error"]["code"] == -32602
                pending = metadata(**sequence)
                code = pending["review"]
                assert pending["step"] is None and pending["delivered"] == 0 and pending["total"] == 3
                assert pending["scope"] == "foreground_sequence" and pending["phase"] == "pending_local_preview"
                changed = dict(sequence, keys=["left", "up", "left"])
                assert ask_sky(caller, **changed)["result"]["isError"]
                assert ask_sky(caller, **dict(sequence, key="up"))["error"]["code"] == -32602
                call("sky-review", Target=code, Enabled=True, Name="confirm-key-up,left,left", error="denied")
                for action in ("pause", "resume", "progress"):
                    assert sky_reply(action, code)["step"] is None
                    assert ask_sky(caller, action="execute", review=code, step=uuid.uuid4().hex)["result"]["isError"]
                assert ask_sky(caller, action="execute", review=code)["result"]["isError"]
                assert ask_sky(caller, action="execute", review=code, step="")["error"]["code"] == -32602
                assert ask_sky(uuid.uuid4().hex, action="handoff", review=code)["result"]["isError"]
                ended = sky_reply("handoff", code)
                assert ended["phase"] == "handed_off" and ended["delivered"] == 0 and "step" not in ended
                assert metadata(**sequence) == ended and ask_sky(caller, **changed)["result"]["isError"]
                assert ask_sky(caller, action="execute", review=code, step=uuid.uuid4().hex)["result"]["isError"]
                print("PASS sequence bounds, ordering, missing focus, pause, handoff and stale step rejection", flush=True)
                current = metadata(**dict(sequence, request=uuid.uuid4().hex))["review"]
                def emergency(who, **fields):
                    return rpc("tools/call", dict(name="yomori_stop", arguments=fields), **{header: who})
                assert emergency(uuid.uuid4().hex, review=current)["result"]["isError"]
                assert emergency(caller, review=current, stop_queue=True)["error"]["code"] == -32602
                assert not emergency(caller, review=code)["result"]["isError"]
                assert sky_reply("progress", current)["phase"] == "pending_local_preview"
                assert not emergency(caller, review=current)["result"]["isError"]
                assert sky_reply("result", current)["phase"] == "cancelled"
                orphan = dict(sequence, request=uuid.uuid4().hex)
                orphan_id = metadata(**orphan)["review"]
                assert sky_reply("pause", orphan_id)["phase"] == "paused"
                time.sleep(8)
                assert sky_reply("progress", orphan_id)["phase"] == "paused"
                time.sleep(8)
                assert ask_sky(uuid.uuid4().hex, action="progress", review=orphan_id)["result"]["isError"]
                assert metadata(**orphan)["phase"] == "paused"
                time.sleep(7.3)
                expired = sky_reply("progress", orphan_id)
                assert expired["phase"] == "expired" and expired["delivered"] == 0
                assert metadata(**orphan) == expired
                assert ask_sky(caller, action="resume", review=orphan_id)["result"]["isError"]
                print("PASS navigation expires after lost caller, no renewal by stranger, duplicate start or late progress", flush=True)
                second = metadata(**dict(navigation, request=uuid.uuid4().hex))["review"]
                mode_epoch = call("snapshot")["Position"]["Epoch"]
                assert call("revoke-mcp", epoch=mode_epoch, Target="write", Enabled=False)["ObjectId"] == "read"
                assert sky_reply("result", second)["phase"] == "revoked"
                assert not metadata(action="status")["control"]
                assert ask_sky(caller, action="execute", review=second)["result"]["isError"]
            close()
            if allow:
                command.remove("--allow-input")
        print("PASS navigation write/input gates, immutable direction, no focus, pause, handoff and no retry", flush=True)
    finally:
        if replay_enabled:
            command.append("--allow-agent-replay")
    command.remove("--allow-graphics")
    sky_config.write_bytes(before_review)
    print("PASS private Sky target review, caller isolation, no approval without foreground lease", flush=True)


def legacy_monitor_checks(task, slot):
    close()
    calendar = root / "daily_orchestration.v2.json"
    doc = json.loads(calendar.read_text(encoding="utf-8-sig"))
    item = next(t for t in doc["Library"] if t["Id"] == task)
    item["Task"].update(process_keywords=["one", "two"], window_keywords=["old window"],
                        window_process_keyword="ok", wait_mode="window_title", wait_process_name="old")
    calendar.write_text(json.dumps(doc), encoding="utf8")
    boot()
    def monitor():
        view = call("snapshot")["Snapshot"]
        return next(t for t in view["Tasks"] if t["Id"] == task)
    original = monitor()
    assert original["LegacyOk"] and original["LegacyProcesses"] == 2 and original["LegacyWindows"] == 1
    view = call("snapshot")["Snapshot"]
    queue, = call("preflight", Target=slot, Revision=view["Revision"], Scope=view["TodayKey"],
                  Version=view["Profile"]["Version"])["Checks"]
    assert "旧版目标监控" in queue["Problem"], queue
    local_edit("wait-mode", Target=task, Name="direct_process", Enabled=True, error="rejected")
    for mode, value, consent in [("window_title", "", True), ("direct_process", None, False),
                                 ("fire_and_continue", None, True), ("process_name", "../HostWorker.exe", True)]:
        local_edit("replace-monitor", Target=task, Name=mode, Executable=value, Enabled=consent, error="rejected")
    assert monitor() == original
    change = uuid.uuid4().hex
    local_edit("replace-monitor", Target=task, Name="window_title", Executable="new", Enabled=True, op=change)
    saved = monitor()
    assert saved["MonitorKeyword"] == "new" and not (saved["LegacyOk"] or saved["LegacyWindows"] or saved["LegacyProcesses"])
    local_edit("replace-monitor", Target=task, Name="direct_process", Enabled=True, error="rejected")
    local_edit("undo", Target=change)
    close()
    boot()
    restored = monitor()
    assert restored["LegacyOk"] and restored["LegacyWindows"] == 1 and restored["LegacyProcesses"] == 2
    raw = next(t for t in json.loads(calendar.read_text(encoding="utf-8-sig"))["Library"] if t["Id"] == task)["Task"]
    assert raw["process_keywords"] == ["one", "two"] and raw["window_keywords"] == ["old window"]
    local_edit("replace-monitor-keep", Target=task, Name="direct_process", Enabled=True, error="rejected")
    close()
    doc = json.loads(calendar.read_text(encoding="utf-8-sig"))
    next(t for t in doc["Library"] if t["Id"] == task)["Task"]["close_game_on_script_exit"] = True
    calendar.write_text(json.dumps(doc), encoding="utf8")
    boot()
    local_edit("replace-monitor", Target=task, Name="direct_process", Enabled=True, error="rejected")
    local_edit("replace-monitor-keep", Target=task, Name="window_title", Executable="new", Enabled=True, error="rejected")
    assert monitor()["CloseGameOnScriptExit"] and monitor()["LegacyOk"]
    local_edit("replace-monitor-keep", Target=task, Name="direct_process", Enabled=True)
    assert monitor()["WaitMode"] == "direct_process" and not monitor()["CloseGameOnScriptExit"]
    print("PASS legacy monitor preflight, explicit conversion, rejection, undo and restart", flush=True)


def legacy_cleanup_checks(task, slot):
    close()
    calendar = root / "daily_orchestration.v2.json"
    doc = json.loads(calendar.read_text(encoding="utf-8-sig"))
    item = next(t for t in doc["Library"] if t["Id"] == task)
    item["Task"].update(enable_watchdog=True, close_game_on_script_exit=True, preview_stall_enabled=True,
                        preview_stall_force_stop=True, preview_stall_seconds=120)
    calendar.write_text(json.dumps(doc), encoding="utf8")
    boot()
    def check(expected, blocked):
        view = call("snapshot")["Snapshot"]
        assert next(t for t in view["Tasks"] if t["Id"] == task)["CloseGameOnScriptExit"] is expected
        queue, = call("preflight", Target=slot, Revision=view["Revision"], Scope=view["TodayKey"],
                      Version=view["Profile"]["Version"])["Checks"]
        assert ("保留游戏" in queue["Problem"] if blocked else not queue["Problem"]), queue
    def check_watchdog():
        view = call("snapshot")["Snapshot"]
        row = next(t for t in view["Tasks"] if t["Id"] == task)
        assert row["LegacyWatchdog"] and row["PictureForceStop"] and row["CloseGameOnScriptExit"]
        queue, = call("preflight", Target=slot, Revision=view["Revision"], Scope=view["TodayKey"],
                      Version=view["Profile"]["Version"])["Checks"]
        assert "旧版看门狗" in queue["Problem"], queue
    check_watchdog()
    local_edit("remove-watchdog", Target=task, Enabled=False, error="rejected")
    change = uuid.uuid4().hex
    local_edit("remove-watchdog", Target=task, Enabled=False, Name="confirm-remove", op=change)
    check(True, True)
    local_edit("undo", Target=change)
    close()
    boot()
    check_watchdog()
    local_edit("remove-watchdog", Target=task, Enabled=False, Name="confirm-remove")
    local_edit("remove-watchdog", Target=task, Enabled=False, Name="confirm-remove", error="rejected")
    print("PASS legacy watchdog confirmation, duplicate rejection, undo and restart", flush=True)
    check(True, True)
    local_edit("wait-keep-game", Target=task, Name="direct_process", error="rejected")
    local_edit("wait-mode", Target=task, Name="fire_and_continue", Enabled=True)
    check(True, False)
    change = uuid.uuid4().hex
    local_edit("wait-keep-game", Target=task, Name="direct_process", Enabled=True, op=change)
    check(False, False)
    local_edit("undo", Target=change)
    check(True, False)
    local_edit("wait-mode", Target=task, Name="direct_process", Enabled=True)
    check(True, True)
    local_edit("wait-keep-game", Target=task, Name="direct_process", Enabled=True)
    check(False, False)
    def saved_picture():
        return next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == task)
    assert saved_picture()["PictureForceStop"] and saved_picture()["PictureSeconds"] == 120
    local_edit("task-stall", Target=task, Enabled=True, Name="confirm-task-stall", Seconds=120,
               Channel="missing", Instance=str(uuid.uuid4()), Binding=str(uuid.uuid4()), error="rejected")
    local_edit("task-picture", Target=task, Enabled=False, error="rejected")
    change = uuid.uuid4().hex
    local_edit("task-picture", Target=task, Enabled=True, Name="replace-force-stop", Seconds=60, op=change)
    assert not saved_picture()["PictureForceStop"] and saved_picture()["PictureSeconds"] == 60
    local_edit("undo", Target=change)
    assert saved_picture()["PictureForceStop"] and saved_picture()["PictureSeconds"] == 120
    local_edit("task-picture", Target=task, Enabled=False, Name="replace-force-stop")
    assert not saved_picture()["PictureEnabled"] and not saved_picture()["PictureForceStop"]
    print("PASS imported force-stop preserved until explicit replacement, undo restores threshold", flush=True)
    assert not count()
    print("PASS dormant cleanup preserved, explicit conversion and undo, no game process touched", flush=True)


def undo_head_check():
    path = root / "calendar-undo.json"
    original = path.read_bytes()
    stat = path.stat()
    current = call("snapshot")["Snapshot"]["LastEdit"]
    assert current and current == json.loads(original)["Steps"][-1]["Operation"]
    replacement = str(uuid.uuid4())
    changed = original.replace(current.encode(), replacement.encode())
    assert len(changed) == len(original) and changed != original
    try:
        path.write_bytes(changed)
        os.utime(path, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        assert call("snapshot")["Snapshot"]["LastEdit"] == replacement
        stale = json.loads(changed)
        stale["Revision"] -= 1
        path.write_bytes(json.dumps(stale).encode())
        assert call("snapshot")["Snapshot"]["LastEdit"] is None
        path.unlink()
        assert call("snapshot")["Snapshot"]["LastEdit"] is None
    finally:
        path.write_bytes(original)
    assert call("snapshot")["Snapshot"]["LastEdit"] == current
    print("PASS undo head reloads equal length and timestamp replacement, stale revision, missing and restored stack", flush=True)


def concurrent_control_checks():
    from concurrent.futures import ThreadPoolExecutor
    import threading
    initial = call("snapshot")["Snapshot"]
    epoch = initial["Position"]["Epoch"]
    settings = initial["Settings"]
    barrier = threading.Barrier(5, timeout=20)
    def read_many(index):
        with subprocess.Popen([str(client), workspace, "view-requests", epoch], stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, encoding="utf8") as viewer:
            watchdog = threading.Timer(120, viewer.kill)
            watchdog.start()
            try:
                revision = settings["Revision"]
                samples = []
                for i in range(1020):
                    if i == 20:
                        barrier.wait()
                    start = time.perf_counter_ns()
                    viewer.stdin.write('{"Method":"snapshot"}\n')
                    viewer.stdin.flush()
                    line = viewer.stdout.readline()
                    elapsed = time.perf_counter_ns() - start
                    reply = json.loads(line)
                    assert not reply["Error"] and reply["Position"]["Epoch"] == epoch
                    current = reply["Snapshot"]["Settings"]
                    assert current["Revision"] >= revision
                    revision = current["Revision"]
                    delta = revision - settings["Revision"]
                    assert current["Notifications"] == (settings["Notifications"] ^ bool(delta % 2))
                    if i >= 20:
                        samples.append(elapsed)
                viewer.stdin.close()
                assert viewer.wait(10) == 0
                return dict(client=index, changes=delta, samples_ns=samples)
            finally:
                watchdog.cancel()
                if viewer.poll() is None:
                    viewer.kill()
    with ThreadPoolExecutor(max_workers=4) as pool:
        reads = [pool.submit(read_many, i) for i in range(4)]
        barrier.wait()
        for i in range(8):
            write("settings", settings["Revision"] + i, Enabled=settings["Notifications"] ^ (i % 2 == 0))
        results = [future.result() for future in reads]
    after = call("snapshot")["Snapshot"]
    assert after["Position"]["Epoch"] == epoch and after["Settings"]["Revision"] == settings["Revision"] + 8
    assert after["Settings"]["Notifications"] == settings["Notifications"]
    timings = sorted(t for r in results for t in r["samples_ns"])
    (build / "concurrent-control.json").write_text(json.dumps(dict(epoch=epoch, host=process.pid, clients=results)))
    print("PASS concurrent snapshots", len(timings), "settings writes 8 p50_ms", timings[1999] / 1e6, "p95_ms", timings[3799] / 1e6,
          "max_ms", timings[-1] / 1e6, flush=True)


def owned_cleanup_check():
    import ctypes
    from ctypes import wintypes
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.restype = wintypes.HANDLE
    api.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    api.CloseHandle.argtypes = (wintypes.HANDLE,)
    def exited(pid):
        handle = api.OpenProcess(0x100000, False, pid)
        if not handle:
            assert ctypes.get_last_error() == 87
            return True
        try:
            return api.WaitForSingleObject(handle, 0) == 0
        finally:
            api.CloseHandle(handle)
    launcher, game = "CleanupLauncher.exe", "CleanupGame.exe"
    for name in (launcher, game):
        shutil.copyfile(scripts / "HostWorker.exe", scripts / name)
    (scripts / "cleanup.fixture").touch()
    boot(programs=CLEANUP)
    task = local_edit("save-task", Name="job fixture", Executable=launcher)["ObjectId"]
    slot = local_edit("save-slot", Name=task)["ObjectId"]
    grant = dict(Target=task, Name="confirm-owned-game", Enabled=True, Executable=game, Channel="")
    for bad in (dict(Enabled=False), dict(Executable=launcher), dict(Channel="test"), dict(Executable="../bad.exe")):
        local_edit("task-game", **dict(grant, **bad), error="rejected")
    local_edit("task-game", **grant)
    with subprocess.Popen([str(scripts / game)], cwd=scripts) as other:
        try:
            until(lambda: (scripts / f"ready-{other.pid}").exists(), bool)
            # A short-lived job helper can disappear during the post-termination scan.
            for _ in range(6):
                run = local_edit("start", Target=slot)["Run"]
                result = until(lambda: call("operation", Operation=run["Operation"])["Run"], lambda r: r["State"] != "running")
                assert result["State"] == "completed", result
                pid = int((scripts / "cleanup-child.pid").read_text())
                assert pid != other.pid and exited(pid) and not (scripts / f"natural-{pid}").exists()
                assert other.poll() is None
        finally:
            (scripts / "cleanup-finish.flag").touch()
            other.wait(10)
    assert other.returncode == 0 and (scripts / f"natural-{other.pid}").exists()
    close()
    boot(programs=CLEANUP)
    def blocked():
        view = call("snapshot")["Snapshot"]
        row, = call("preflight", Target=slot, Revision=view["Revision"], Scope=view["TodayKey"], Version=view["Profile"]["Version"])["Checks"]
        assert "退出清理" in row["Problem"], row
    blocked()
    local_edit("task-game", **grant)
    change = uuid.uuid4().hex
    local_edit("timeout", Target=task, Seconds=60, op=change)
    blocked()
    local_edit("undo", Target=change)
    blocked()
    close()
    print("PASS job cleanup owned child only, same image outside job survives, restart and edit revoke", flush=True)


def locked_terminal_check():
    # Windows open without delete sharing prevents atomic replacement of only this journal.
    boot()
    task = local_edit("save-task", Name="journal fixture", Executable="HostWorker.exe")["ObjectId"]
    slot = local_edit("save-slot", Name=task)["ObjectId"]
    profile = call("snapshot")["Snapshot"]["Profile"]
    local_edit("profile", Target="auto-exit", Version=profile["Version"], Enabled=True)
    finish.touch()
    first = local_edit("start", Target=slot)["Run"]
    pending = until(lambda: call("snapshot")["Snapshot"], lambda v: v["AutoExitBatch"] == first["Batch"])
    prior, op = count(), uuid.uuid4().hex
    journal = root / "operations" / (op + ".json")
    # An existing directory prevents publication without changing ACLs or filling a disk.
    journal.mkdir()
    try:
        fault = write("start", pending["Revision"], Target=slot, op=op, error="storage")["Error"]
        assert fault["Stage"] == "journal" and not list(journal.parent.glob(journal.name + ".*.tmp"))
        assert call("snapshot")["Snapshot"]["AutoExitBatch"] == first["Batch"]
        call("operation", Operation=op, error="unknown")
        assert count() == prior
    finally:
        journal.rmdir()
    call("cancel-auto-exit", Target=first["Batch"], epoch=pending["Position"]["Epoch"])
    local_edit("profile", Target="auto-exit", Version=pending["Profile"]["Version"], Enabled=False)
    revision = call("snapshot")["Snapshot"]["Revision"]
    print("PASS failed admission journal preserves auto-exit, no launch or temporary file", flush=True)
    finish.unlink(missing_ok=True)
    try:
        run = write("start", revision, Target=slot, op=op)["Run"]
        until(count, lambda n: n == prior + 1)
        with journal.open("rb") as held:
            original = held.read()
            assert json.loads(original)["State"] == "running"
            finish.touch()
            until(lambda: call("snapshot")["Snapshot"]["Unresolved"], lambda v: v and uuid.UUID(v).hex == op, 20)
            assert journal.read_bytes() == original and not list(journal.parent.glob(journal.name + ".*.tmp"))
    finally:
        finish.touch()
    for restart in (False, True):
        if restart:
            close()
            boot(programs=())
        result = write("start", revision, Target=slot, op=op, error="uncertain")["Run"]
        assert result["Batch"] == run["Batch"] and result["State"] == "uncertain" and result["Finished"] is None
        assert all(c["State"] == "uncertain" for c in result["Channels"])
        local_edit("start", Target=slot, error="busy")
        assert count() == prior + 1 and not any(n["Batch"] == run["Batch"] for n in call("notices")["Notices"])
    close()
    print("PASS locked terminal journal, original retained, no duplicate launch or completion after restart", flush=True)


def archive_checks(task, slot):
    before = call("snapshot")["Snapshot"]
    op = uuid.uuid4().hex
    local_edit("archive-task", Target=task, Enabled=True, op=op)
    write("archive-task", before["Revision"], Target=task, Enabled=True, op=op)
    archived = call("snapshot")["Snapshot"]
    assert not archived["Tasks"] and archived["Archived"] == [dict(Id=task, Name="replay fixture")]
    assert archived["Today"][0]["Queues"][0]["Tasks"] == [task]
    blocked = local_edit("start", Target=slot, error="rejected")
    check = call("preflight", Target=slot, Revision=archived["Revision"], Version=archived["Profile"]["Version"],
                 Scope=archived["TodayKey"], error="stale")
    assert "均已归档" in blocked["Error"]["Message"] == check["Error"]["Message"]
    local_edit("archive-task", Target=task, Enabled=True, error="rejected")
    write("archive-task", before["Revision"], Target=task, Enabled=False, error="revision")
    local_edit("undo", Target=op)
    restored = call("snapshot")["Snapshot"]
    assert restored["Tasks"][0]["Id"] == task and not restored["Archived"]
    second = local_edit("save-task", Name="second", Executable="HostWorker.exe")["ObjectId"]
    local_edit("append-entry", Target=slot, Name=second)
    for state, steps in [(True, 1), (False, 2)]:
        local_edit("archive-task", Target=second, Enabled=state)
        view = call("snapshot")["Snapshot"]
        check, = call("preflight", Target=slot, Revision=view["Revision"], Version=view["Profile"]["Version"],
                      Scope=view["TodayKey"])["Checks"]
        assert not check["Problem"] and check["Steps"] == steps, check
    assert not count()
    print("PASS archive, duplicate, stale, undo, preserved references and mixed queue restoration", flush=True)


def disconnect_during_dispatch(remote, reader, send):
    import threading
    # Close an actual subscriber before ACK, then a second one at terminal delivery.
    for phase in ("dispatch", "terminal"):
        with subprocess.Popen([str(client), workspace, "watch"], stdout=subprocess.PIPE, encoding="utf8") as observer:
            watchdog = threading.Timer(20, observer.kill)
            watchdog.start()
            try:
                view = json.loads(observer.stdout.readline())
                assert view["Active"] is None
                op = uuid.uuid4().hex
                run = write("start", view["Revision"], Target=remote, op=op)["Run"]
                packet = json.loads(reader.readline())
                ident = run["CommandId"]
                assert packet["type"] == "command" and packet["id"] == ident
                if phase == "dispatch":
                    observer.kill()
                    observer.wait(5)
                send("ack", ident, ok=True)
                if phase == "terminal":
                    active = json.loads(observer.stdout.readline())["Active"]
                    assert active["CommandId"] == ident
                send("status", ident, agentUser="fixture", machine=socket.gethostname(), phase="done", terminalOutcome="completed")
                if phase == "terminal":
                    observer.kill()
                    observer.wait(5)
            finally:
                watchdog.cancel()
                if observer.poll() is None:
                    observer.kill()
        result = until(lambda: call("operation", Operation=op)["Run"], lambda r: r["State"] != "running")
        assert result["State"] == "completed" and result["CommandId"] == ident, result
        assert write("start", view["Revision"], Target=remote, op=op)["Run"] == result
        history = [r for r in call("history")["History"] if r["Batch"] == run["Batch"]]
        assert len(history) == 1 and history[0]["CommandId"] == ident
        print("PASS observer exit at", phase, "single terminal record after retry", flush=True)


def provision_local_peer():
    # Synthetic peer only. No elevation or session operations, never execute received frames.
    import base64
    key = os.urandom(32)
    # RdpConfig normalizes ports outside 23200..23999. Leave 23200 for its default listener.
    import random
    with socket.socket() as reserve:
        for port in random.sample(range(23201, 24000), 32):
            try:
                reserve.bind(("127.0.0.1", port))
                break
            except OSError:
                continue
        else:
            raise RuntimeError("No free workspace fixture port")
    (root / "agent.key").write_text(base64.b64encode(key).decode("ascii"))
    (root / "agent-target.json").write_text(json.dumps(dict(Channel="test", Account="fixture", Session=42, Port=port)))
    manifest = root / "config.json"
    local_config = json.loads(manifest.read_text(encoding="utf-8-sig"))
    local_config.setdefault("rdp", {})["channels"] = [dict(id="test", enabled=True, host="127.0.0.1", user="fixture",
        name="synthetic", desktop_width=1280, desktop_height=720, agent_port=port)]
    manifest.write_text(json.dumps(local_config))
    return port, key


def local_dispatch_checks(task):
    import base64
    import hmac
    port, key = provision_local_peer()
    encode = lambda data: base64.b64encode(data).decode("ascii")
    shutil.copyfile(scripts / "HostWorker.exe", scripts / "WireGame.exe")
    command.extend(["--allow-agent", "--allow-agent-replay"])
    boot(False, programs=WORKER + ("WireGame.exe",))
    remote = local_edit("save-slot", Name=task, Channel="test")["ObjectId"]
    local_edit("wait-mode", Target=task, Name="process_name", Executable="HostWorker.exe", Enabled=True)
    prior = count()
    for cycle, version in enumerate(("3.2.32", "3.2.33", "3.2.35", "3.2.35", "3.2.35", "3.2.34", "3.2.35", "3.2.36", "3.2.36", "3.2.36")):
        with socket.create_connection(("127.0.0.1", port), 10) as peer, peer.makefile("rb") as reader:
            def send(kind, ident="", **data):
                peer.sendall((json.dumps(dict(type=kind, id=ident, **data)) + "\n").encode())
            nonce = os.urandom(32)
            challenge = json.loads(reader.readline())
            mac = hmac.digest(key, base64.b64decode(challenge["nonce"]) + nonce, "sha256")
            send("auth", mac=encode(mac), agentNonce=encode(nonce))
            send("hello", impl="rust", agentVersion=version, user="fixture", sessionId=42, integrity="high",
                 pid=os.getpid(), conditionalQueueTerminal=True, workspaceCleanupV1=cycle in (6, 8, 9), **({} if cycle == 4 else dict(workspaceReplayV1=True)))
            assert json.loads(reader.readline())["type"] == "hello_ok"
            until(lambda: call("snapshot")["Snapshot"]["AgentOnline"], bool)
            if cycle == 1:
                for seconds in (59, 3601):
                    local_edit("task-picture", Target=task, Enabled=True, Seconds=seconds, error="rejected")
                change = uuid.uuid4().hex
                local_edit("task-picture", Target=task, Enabled=True, Seconds=90, op=change)
                saved = call("snapshot")["Snapshot"]
                row = next(t for t in saved["Tasks"] if t["Id"] == task)
                assert row["PictureEnabled"] and not row["PictureForceStop"] and row["PictureSeconds"] == 90
                check, = call("preflight", Target=remote, Revision=saved["Revision"], Scope=saved["TodayKey"],
                              Version=saved["Profile"]["Version"])["Checks"]
                assert "后台画面静止提醒" in check["Problem"]
                local_edit("start", Target=remote, error="rejected")
                local_edit("undo", Target=change)
                assert not next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == task)["PictureEnabled"]
                print("PASS task picture bounds, snapshot, missing observer rejection and undo", flush=True)
                disconnect_during_dispatch(remote, reader, send)
            if cycle == 2:
                local_edit("wait-mode", Target=task, Name="direct_process", Enabled=True)
                local_edit("save-replay", Target=task, Name="review", Executable="plan.json", Seconds=1, Enabled=True, Destination=2)
                view = call("snapshot")["Snapshot"]
                assert view["Profile"]["Policy"]["AgentReplay"] and not view["Profile"]["Policy"]["Replay"]
                child, = next(item for item in view["Tasks"] if item["Id"] == task)["Children"]
                select = dict(Channel="test", Target=task, Revision=view["Revision"], Child=child["Id"])
                call("preview-replay", **dict(select, Channel=""), error="denied")
                local_edit("start", Target=remote, error="rejected")
                with subprocess.Popen([str(client), workspace, "replay-requests"], stdin=subprocess.PIPE,
                                      stdout=subprocess.PIPE, encoding="utf8") as approver:
                    def confirm(method, **fields):
                        approver.stdin.write(json.dumps(dict(Method=method, **select, **fields)) + "\n")
                        approver.stdin.flush()
                        reply = json.loads(approver.stdout.readline())
                        assert reply["Error"] is None, reply["Error"]
                        return reply["Arguments"]
                    offer = confirm("preview-replay")
                    assert "fixture" in offer["Text"] and not offer["Approved"]
                    assert confirm("grant-replay", Enabled=True, Instance=offer["Confirmation"])["Approved"]
                    approver.stdin.close()
                    approver.wait(10)
                plan = scripts / "plan.json"
                content = plan.read_bytes()
                plan.write_bytes(content + b" ")
                local_edit("start", Target=remote, error="rejected")
                plan.write_bytes(content)
            if cycle >= 6:
                if cycle == 6:
                    cleanup_task = local_edit("save-task", Name="channel-owned", Executable="HostWorker.exe")["ObjectId"]
                    cleanup_slot = local_edit("save-slot", Name=cleanup_task, Channel="test")["ObjectId"]
                view = call("snapshot")["Snapshot"]
                agent, = view["Agents"]
                params = dict(Target=cleanup_task, Channel="test", Name="confirm-owned-game", Enabled=True,
                              Executable="WireGame.exe", Version=view["Profile"]["Version"])
                generation = agent["CleanupGeneration"]
                local_edit("task-game", **params, CleanupGeneration="stale", error="rejected")
                if cycle in (6, 7):
                    assert generation is None
                    local_edit("task-game", **params, error="rejected")
                else:
                    assert generation and "fixture" in agent["CleanupTarget"]
                    if cycle == 9:
                        assert generation != approved_generation
                        local_edit("start", Target=cleanup_slot, error="rejected")
                        local_edit("task-game", **params, CleanupGeneration=approved_generation, error="rejected")
                    local_edit("task-game", **dict(params, Version="stale"), CleanupGeneration=generation, error="rejected")
                    local_edit("task-game", **params, CleanupGeneration=generation)
                    approved_generation = generation
                    saved = call("snapshot")["Snapshot"]
                    local_edit("task-game", **params, CleanupGeneration=generation)
                    assert call("snapshot")["Snapshot"]["Revision"] == saved["Revision"]
                    run = local_edit("start", Target=cleanup_slot)["Run"]
                    packet = json.loads(reader.readline())
                    assert packet["type"] == "command" and packet["id"] == run["CommandId"]
                    step, = packet["tasks"]
                    assert Path(step["workspace_cleanup_path"]) == scripts / "WireGame.exe"
                    assert not step["close_game_on_script_exit"] and not step.get("game_process")
                    send("ack", packet["id"], ok=False)
                    terminal = until(lambda: call("operation", Operation=run["Operation"])["Run"], lambda r: r["State"] != "running")
                    assert terminal["State"] == "failed" and count() == prior
                    print("PASS channel cleanup explicit generation, no broad flags, revoke on reconnect", flush=True)
            elif cycle in (4, 5):
                refusal = call("preview-replay", **select, error="invalid")
                assert "工作区代理" in refusal["Error"]["Message"]
                local_edit("start", Target=remote, error="rejected")
                print("PASS rejected missing workspace replay capability or old agent before dispatch", flush=True)
            elif cycle == 3:
                assert not call("preview-replay", **select)["Arguments"]["Approved"]
                local_edit("start", Target=remote, error="rejected")
                print("PASS channel replay approval bound to target, profile contents and agent generation", flush=True)
            elif version == "3.2.32":
                local_edit("start", Target=remote, error="rejected")
            else:
                run = local_edit("start", Target=remote)["Run"]
                packet = json.loads(reader.readline())
                assert packet["type"] == "command" and packet["id"] == run["CommandId"]
                step, = packet["tasks"]
                if cycle == 2:
                    sub, = step["subtasks"]
                    assert sub["kind"] == "gui_click" and sub["locator"] == "uia" and Path(sub["profile_path"]) == plan
                    assert sub["workspace_replay_digest"][:12] in offer["Text"]
                else:
                    assert step["wait_mode"] == "process_name" and not step.get("wait_process_name")
                    assert Path(step["workspace_monitor_path"]) == scripts / "HostWorker.exe"
                send("ack", packet["id"], ok=False)
                terminal = until(lambda: call("operation", Operation=run["Operation"])["Run"], lambda r: r["State"] != "running")
                assert terminal["State"] == "failed" and count() == prior
        until(lambda: call("snapshot")["Snapshot"]["AgentOnline"], lambda online: not online)
    close()
    print("PASS Host rejected older peer, exact workspace image, negative ACK without local launch", flush=True)


def isolated_soak(seconds):
    # No agent, desktop login, input, executable dispatch or external access.
    boot(False)
    snap = call("snapshot")["Snapshot"]
    write("complete-wizard", snap["Revision"], Name="manual", Enabled=True, Version=snap["Profile"]["Version"])
    close()
    path = root / "config.json"
    config = json.loads(path.read_text(encoding="utf-8-sig"))
    config.setdefault("rdp", {})["channels"] = [dict(id="test", enabled=True, host="127.0.0.1", user="fixture",
        name="soak", desktop_width=1280, desktop_height=720, agent_port=23201)]
    path.write_text(json.dumps(config), encoding="utf-8")
    command.append("--allow-graphics")
    boot(False)
    # Unconnected graphics workers intentionally expire after 60 seconds. Each cycle
    # gets a fresh worker. Only the host, its start time and the pipe epoch must persist.
    def surfaces():
        return call("snapshot")["Snapshot"]["Surfaces"]
    started = epoch = host_start = None
    for cycle in range(-5, 51):
        if cycle > 0:
            due = started + seconds * cycle / 50
            while time.perf_counter() < due:
                if process.poll() is not None:
                    raise RuntimeError("soak host stopped")
                time.sleep(min(10, max(0, due - time.perf_counter())))
        snap = call("snapshot")["Snapshot"]
        assert not snap["Active"] and not snap["Surfaces"] and not snap["Profile"]["Policy"]["Viewers"]
        instance = uuid.uuid4()
        write("surface-prepare", snap["Revision"], op=instance.hex, Name="mstscax_capture", Channel="test",
              Version=snap["Profile"]["Version"], Enabled=True)
        view, = until(surfaces, lambda rows: rows and rows[0]["State"] == "ready", 18)
        target = dict(Instance=str(instance), Channel="test")
        leases = [dict(target, Lease=str(uuid.uuid4())) for _ in range(1 + cycle % 2)]
        messages = [dict(lease, Method="surface-mount", Name="observer" if index else None)
                    for index, lease in enumerate(leases)]
        messages.append(dict(Method="snapshot"))
        messages.extend(dict(lease, Method="surface-unmount") for lease in leases)
        messages.append(dict(Method="snapshot"))
        before = time.perf_counter_ns()
        result = subprocess.run([str(client), workspace, "view-requests"], timeout=20, check=True,
            input="".join(json.dumps(m) + "\n" for m in messages), encoding="utf8", stdout=subprocess.PIPE)
        elapsed = time.perf_counter_ns() - before
        replies = [json.loads(line) for line in result.stdout.splitlines()]
        epoch = epoch or replies[0]["Position"]["Epoch"]
        assert len(replies) == len(messages) and all(not r["Error"] and r["Position"]["Epoch"] == epoch for r in replies)
        for snap, expected in zip((r["Snapshot"] for r in replies if r.get("Snapshot")), (len(leases), 0), strict=True):
            surface, = snap["Surfaces"]
            policy = snap["Profile"]["Policy"]
            assert policy["HostPid"] == process.pid and policy["Viewers"] == surface["Viewers"] == expected
            assert surface["State"] == "ready" and surface["Pid"] == view["Pid"] and not snap["Active"]
        call("surface-close", **target, Enabled=True)
        until(surfaces, lambda rows: not rows)
        if cycle < 0:
            continue
        code = (f"if (Get-Process -Id {view['Pid']} -ErrorAction SilentlyContinue) {{throw 'orphan'}}; "
                f"Get-Process -Id {process.pid} -ErrorAction Stop | "
                "Select-Object Id,HandleCount,PrivateMemorySize64,WorkingSet64,"
                "@{Name='Threads';Expression={$_.Threads.Count}},@{Name='Start';Expression={$_.StartTime.ToFileTimeUtc()}} | "
                "ConvertTo-Json -Compress")
        row = json.loads(subprocess.check_output(["pwsh", "-NoProfile", "-NonInteractive", "-Command", code], timeout=20))
        host_start = host_start or row["Start"]
        assert row["Start"] == host_start and row["Id"] == process.pid and min(row["Threads"], row["HandleCount"]) > 0
        started = started or time.perf_counter()
        print("SOAK_SAMPLE", json.dumps(dict(cycle=cycle, elapsed=time.perf_counter()-started, client_ns=elapsed,
              host=row, retired=view["Pid"], viewers=len(leases), epoch=epoch)), flush=True)
    assert time.perf_counter() - started >= seconds
    assert not starts.exists()
    close()
    print("PASS isolated reopen duration_seconds", seconds, flush=True)


def live_admission_checks(review):
    # A pending reader or an arbitrary review ID confers neither a viewer lease nor input approval.
    import hashlib

    def workspace_files():
        lock = root / ".host.lock"  # The running host holds this empty file with FileShare.None.
        assert lock.stat().st_size == 0
        return {p.relative_to(root): hashlib.sha256(p.read_bytes()).digest()
                for p in root.rglob("*") if p != lock and p.is_file()}

    before = call("snapshot")["Snapshot"]
    assert not before["Surfaces"] and before["Active"] is None
    files = workspace_files()
    version = before["Profile"]["Version"]
    viewer = dict(Version=version, Channel="test", Instance=str(uuid.uuid4()), Lease=str(uuid.uuid4()),
                  Binding=str(uuid.uuid4()), ViewerWindow=1)
    marker = "fixture-" + uuid.uuid4().hex

    def reject(method, error="denied", **fields):
        reply = call(method, error=error, redact=True, **fields)
        assert reply.get("ObjectId") is None and reply.get("LivePipe") is None, method
        if method == "control.live":
            # A well-formed but unapproved batch gets an explicit no-delivery receipt.
            assert reply["Error"] is None and reply["LiveResult"] == dict(
                OperationId=str(uuid.UUID(fields["Operation"])), Delivery="rejected", Released=True,
                Evidence=False, Completed=0, ReleaseTicks=0, FrameTicks=0, ReasonCode="rejected")
        else:
            assert not reply["Error"]["MayHaveApplied"] and reply.get("LiveResult") is None, method
        body = json.dumps(reply)
        assert marker not in body and "LiveControl" not in body, method
        if "LiveControl" in fields:
            assert str(fields["LiveControl"]["Sequence"]) not in body, method
        if "Operation" in fields:
            op = fields["Operation"]
            call("operation", Operation=op, error="unknown", redact=True)
            assert not (root / "operations" / (op + ".json")).exists(), method

    current = dict(Revision=before["Revision"], Version=version)
    reject("mirror-credential-prompt", **current)
    reject("mirror-credential", **current, Instance=str(uuid.uuid4()), Enabled=True, MirrorCredential=marker)
    edit = dict(Revision=before["Revision"], Name="isolated edit", Executable="HostWorker.exe")
    reject("save-task", **edit, Operation=uuid.uuid4().hex, MirrorCredential=marker)

    reject("sky-live-prepare", **viewer, Enabled=True)
    for relative, confirmation in ((False, "confirm-live-absolute"), (True, "confirm-live-relative")):
        reject("sky-live-open", **viewer, Enabled=True, Target=review, Name=confirmation)
        action = dict(type="move_relative", dx=1, dy=0) if relative else dict(type="move", x=1, y=1)
        batch = dict(Commands=json.dumps([action]), Width=1280, Height=720, Relative=relative,
                     Sequence=time.perf_counter_ns() // 100, CapturedAtMs=time.time_ns() // 1_000_000)
        reject("control.live", error=None, **viewer, Target=review, Operation=uuid.uuid4().hex, LiveControl=batch)
        reject("save-task", error="invalid", **edit, Operation=uuid.uuid4().hex, LiveControl=batch)

    after = call("snapshot", redact=True)["Snapshot"]
    assert all(after[k] == before[k] for k in ("Revision", "Tasks", "Surfaces", "Active", "Profile"))
    assert workspace_files() == files, "denied commands changed the isolated workspace"
    print("PASS live and mirror requests denied without approval, operation records or workspace writes", flush=True)


def isolated_catalog():
    boot(False)
    initial = call("snapshot")["Snapshot"]
    write("complete-wizard", initial["Revision"], Name="manual", Enabled=True, Version=initial["Profile"]["Version"])
    local_edit("automatic", Enabled=False)
    close()
    provision_local_peer()
    command.extend(["--allow-agent", "--allow-graphics"])
    config = root / "config.json"
    settings = json.loads(config.read_text(encoding="utf-8-sig"))
    settings.pop("skydive", None)
    settings["skydrive"] = dict(enabled=False, control_enabled=True, external_enabled=True, voice_enabled=True, future=42)
    config.write_text(json.dumps(settings))

    def sky_edit(key, **args):
        data = call("snapshot")["Snapshot"]
        write("profile", data["Revision"], Version=data["Profile"]["Version"], Target="sky-" + key, **args)
        return call("snapshot")["Snapshot"]["Profile"]["Sky"]
    header = {"X-Yomori-Skydive-Client": uuid.uuid4().hex}

    def check_tools(expected, **headers):
        items = rpc("tools/list", **headers)["result"]["tools"]
        assert sorted(t["name"] for t in items) == sorted("yomori_" + name for name in expected)
        assert all(t["inputSchema"]["additionalProperties"] is False for t in items)
        if "skydive" in expected:
            tool, = (t for t in items if t["name"] == "yomori_skydive")
            check_sky_schema(tool, "connect" in expected, "input" in expected)

    def connect(**args):
        result = rpc("tools/call", dict(name="yomori_connect", arguments=args), **header)["result"]
        assert not result["isError"], result
        return json.loads(result["content"][0]["text"])

    common = {"status", "tasks", "config", "scripts"}
    read = common | {"window", "frames", "screenshot", "skydive"}
    for mode, allow_input in (("read", False), ("write", False), ("write", True)):
        if allow_input:
            command.append("--allow-input")
        boot(False, mcp=mode)
        if mode == "read":
            import hashlib
            check_tools(common, **header)
            sky_edit("external", Enabled=True, error="rejected")
            state = sky_edit("enabled", Enabled=True)
            assert state["Enabled"] and not any(state[k] for k in ("Control", "External", "Voice"))
            sky_edit("control", Enabled=True)
            sky_edit("external", Enabled=True)
            sky_edit("voice", Enabled=True)
            for unexpected in ("sd-:low", "sd-fast:extra", "sd-test:low:high", "sd-test/:low", "x:high"):
                sky_edit("engine", Name=unexpected, error="rejected")
            state = sky_edit("engine", Name="sd-fast:high")
            assert (state["Model"], state["Effort"]) == ("sd-fast", "high")
            device = "fixture-microphone-" + "a" * 260
            state = sky_edit("device", Name=device)
            assert state["DeviceHash"] == hashlib.sha256(device.encode()).hexdigest().upper()
            assert device not in json.dumps(call("snapshot"))
            sky_edit("device", Name="bad\ninput", error="rejected")
            saved = json.loads(config.read_text(encoding="utf-8-sig"))
            assert saved["skydive"]["reasoning_effort"] == "high" and saved["skydive"]["realtime_model"] == "sd-fast"
            assert "skydrive" not in saved and saved["skydive"]["future"] == 42 and saved["skydive"]["microphone_id"] == device
            assert sky_edit("device", Name="")["DeviceHash"] == ""
            assert not sky_edit("voice", Enabled=False)["Voice"]
            print("PASS workspace sky preferences, legacy fields, device hash and explicit grants", flush=True)
        check_tools(common | ({"stop"} if mode == "write" else set()))
        visible = read | ({"stop", "connect"} if mode == "write" else set())
        check_tools(visible | ({"input"} if allow_input else set()), **header)
        fake = uuid.uuid4().hex
        for fields in [dict(action="start", scope="window", strategy="auto", channel="test", target=fake,
                            text="fixture", request=uuid.uuid4().hex),
                       dict(action="instruct", operation=fake, request=uuid.uuid4().hex, text="fixture"),
                       dict(action="progress", operation=fake)]:
            denied = rpc("tools/call", dict(name="yomori_skydive", arguments=fields), **header)
            assert denied["result"]["isError"] and "fixture" not in str(denied)
        call("sky-live-instruction", Target=fake, ViewerWindow=1, Name="preview", error="denied")
        print("PASS delegated operation needs an offered window, live viewer and matching ticket", flush=True)
        def video(who=header, **args):
            return rpc("tools/call", dict(name="yomori_frames", arguments=args), **who)

        def frame_result(**args):
            result = video(**args)["result"]
            assert not result["isError"], result
            return json.loads(result["content"][0]["text"])

        subscribe = dict(action="pipe_open", request=uuid.uuid4().hex, client_pid=os.getpid())
        if mode == "read":
            # Change only the stopped catalog fixture. Control is not the paired settings UI.
            for enabled in (None, False, True):
                close()
                fixture = json.loads(config.read_text(encoding="utf-8-sig"))
                if enabled is None:
                    fixture.pop("mcp_window_video_enabled", None)
                    fixture.pop("mcp_window_video_fps", None)
                else:
                    fixture.update(mcp_window_video_enabled=enabled, mcp_window_video_fps=17)
                config.write_text(json.dumps(fixture), encoding="utf-8")
                boot(False, mcp=mode)
                snapshot = call("snapshot")["Snapshot"]
                profile = snapshot["Profile"]
                assert profile["Sky"]["External"] and profile["Preferences"]["WindowVideo"] is bool(enabled)
                assert profile["Preferences"]["WindowVideoFps"] == (30 if enabled is None else 17)
                if not enabled:
                    write("profile", snapshot["Revision"], Version=profile["Version"],
                          Target="mcp_window_video_enabled", Enabled=True, error="denied")
                    assert video(**subscribe)["result"]["isError"]
                    preview = frame_result(action="open", request=uuid.uuid4().hex)
                    assert preview["phase"] == "pending_local_preview" and preview["scope"] == "foreground_frames"
                    assert frame_result(action="close", review=preview["review"])["phase"] == "cancelled"
                    assert not call("snapshot")["Snapshot"]["Surfaces"]
            print("PASS missing and disabled window-video preference deny even authenticated requests", flush=True)
        for invalid in (dict(client_pid=True), dict(client_pid=0), dict(client_pid=-1), dict(client_pid="1"),
                        dict(window={}), dict(scope="foreground_preview"), dict(for_input=True), dict(request="0" * 32)):
            assert video(**dict(subscribe, **invalid))["error"]["code"] == -32602
        assert video(**dict(subscribe, client_pid=2147483647))["result"]["isError"]
        pending = frame_result(**subscribe)
        assert set(pending) == {"phase", "stream", "expires_in_ms"} and pending["phase"] == "pending_local_preview"
        stream = pending["stream"]
        if allow_input:
            live_admission_checks(stream)
        # A viewer cannot exchange MCP review codes for a local live session or use a missing surface.
        for method in ("sky-live-prepare", "sky-live-open"):
            call(method, Enabled=True, Target=stream, Name="confirm-live-video", ViewerWindow=1, error="denied")
        call("sky-review", Enabled=True, Target=stream, Name="confirm-live-video", error="denied")
        assert frame_result(**subscribe)["stream"] == stream
        assert video(**dict(subscribe, client_pid=process.pid))["result"]["isError"]
        assert video(action="open", request=subscribe["request"])["result"]["isError"]
        assert video(action="progress", review=stream)["result"]["isError"]
        assert video(action="acquire", review=stream, step=uuid.uuid4().hex)["result"]["isError"]
        stranger = {"X-Yomori-Skydive-Client": uuid.uuid4().hex}
        for action in ("pipe_status", "pipe_close"):
            assert video(stranger, action=action, stream=stream)["result"]["isError"]
        status = frame_result(action="pipe_status", stream=stream)
        assert set(status) == set(pending) and status["phase"] == pending["phase"] and status["stream"] == stream
        closed = frame_result(action="pipe_close", stream=stream)
        assert closed == dict(phase="cancelled", stream=stream, closed=True)
        assert frame_result(**subscribe) == frame_result(action="pipe_close", stream=stream) == closed
        assert video(action="open", request=subscribe["request"])["result"]["isError"]
        assert not call("snapshot")["Snapshot"]["Surfaces"]
        print("PASS video reader identity, isolated preview, no pipe secret before review, idempotent close", flush=True)
        live = frame_result(**dict(subscribe, request=uuid.uuid4().hex))["stream"]
        state = sky_edit("control", Enabled=False)
        assert not state["External"]
        check_tools(common | ({"stop"} if mode == "write" else set()), **header)
        assert not sky_edit("control", Enabled=True)["External"]
        sky_edit("external", Enabled=True)
        assert frame_result(action="pipe_status", stream=live) == dict(phase="revoked", stream=live, closed=True)
        print("PASS live sky preference revokes pending reader across re-enable", flush=True)
        if allow_input:
            def pointer(**args):
                return rpc("tools/call", dict(name="yomori_input", arguments=args), **header)

            point = dict(action="start", request=uuid.uuid4().hex, width=1920, height=1080, x=960, y=540)
            for invalid in (dict(width=3840, x=0), dict(width=8193), dict(x=-1), dict(y=1080), dict(key="up")):
                assert pointer(**dict(point, **invalid))["error"]["code"] == -32602
            pending = json.loads(pointer(**point)["result"]["content"][0]["text"])
            assert pending["scope"] == "foreground_click" and pending["phase"] == "pending_local_preview"
            assert pointer(action="execute", review=pending["review"])["result"]["isError"]
            cancelled = pointer(action="stop", review=pending["review"])["result"]
            assert json.loads(cancelled["content"][0]["text"])["phase"] == "cancelled"
            drag = dict(point, gesture="drag", request=uuid.uuid4().hex, end_x=800, end_y=600)
            for invalid in (dict(end_x=1920), dict(end_y=-1), dict(end_x=960, end_y=540), dict(gesture="move"), dict(ms=100)):
                assert pointer(**dict(drag, **invalid))["error"]["code"] == -32602
            for args in [drag, *(dict(point, gesture=g, request=uuid.uuid4().hex) for g in
                                 ("move", "right_click", "middle_click", "scroll_up", "scroll_down")),
                         dict(action="start", key="enter", request=uuid.uuid4().hex)]:
                offer = json.loads(pointer(**args)["result"]["content"][0]["text"])
                assert offer["phase"] == "pending_local_preview"
                changed = dict(args, end_x=801) if args == drag else dict(point, request=args["request"])
                assert pointer(**changed)["result"]["isError"]
                assert pointer(action="execute", review=offer["review"])["result"]["isError"]
                assert not pointer(action="stop", review=offer["review"])["result"]["isError"]
            listing = rpc("tools/list", **header)["result"]["tools"]
            tool, = (item for item in listing if item["name"] == "yomori_input")
            allowed = tool["inputSchema"]["properties"]["key"]["enum"]
            assert len(allowed) == len(set(allowed))
            for invalid in ("shift+insert", "shift+delete", "ctrl+shift+delete", "alt+tab", "ctrl+v", "win+r", "ctrl+alt+left", "ctrl+ctrl+a", "shift+ctrl+a", "ctrl++a"):
                assert invalid not in allowed
                assert pointer(action="start", key=invalid, request=uuid.uuid4().hex)["error"]["code"] == -32602
            for chord in ("ctrl+a", "ctrl+shift+left", "alt+right", "shift+tab"):
                assert chord in allowed
                request = dict(action="start", key=chord, request=uuid.uuid4().hex)
                held = json.loads(pointer(**request)["result"]["content"][0]["text"])
                assert held["phase"] == "pending_local_preview"
                assert pointer(**dict(request, key="ctrl+z"))["result"]["isError"]
                assert pointer(action="execute", review=held["review"])["result"]["isError"]
                assert not pointer(action="stop", review=held["review"])["result"]["isError"]
                assert json.loads(pointer(**request)["result"]["content"][0]["text"])["phase"] == "cancelled"
            print("PASS chord list, no modifier substitution, unapproved execution or cancelled replay", flush=True)
            print("PASS immutable gestures, drag endpoint and single keys require separate review", flush=True)
            print("PASS 1080p click admission, unrepresentable 4K edge and no unapproved execution", flush=True)
            snap = call("snapshot")["Snapshot"]
            invite = dict(action="request", request=uuid.uuid4().hex, channel="test", mode="mstscax_capture", disconnect=False)
            entry = connect(**invite)
            assert entry["phase"] == "pending_local_confirmation" and 59000 <= entry["expires_in_ms"] <= 60000
            assert not call("snapshot")["Snapshot"]["Surfaces"]
            time.sleep(entry["expires_in_ms"] / 1000 + 0.25)
            expired = connect(action="status", review=entry["review"])
            assert expired["phase"] == "expired" and connect(**invite) == expired
            other = connect(**dict(invite, request=uuid.uuid4().hex))
            assert other["review"] != entry["review"]
            assert connect(action="cancel", review=entry["review"]) == expired
            assert connect(action="status", review=other["review"])["phase"] == "pending_local_confirmation"
            assert call("revoke-mcp", epoch=snap["Position"]["Epoch"], Target="write", Enabled=False)["ObjectId"] == "read"
            check_tools(read, **header)
            call("surface-invite", Revision=snap["Revision"], Channel="test", Name="mstscax_capture",
                 Version=snap["Profile"]["Version"], Instance=str(uuid.uuid4()), error="unavailable")
        assert not call("snapshot")["Snapshot"]["Surfaces"]
        close()
    print("PASS six tool lists, invitation expiry, stale cancel isolation and live revocation without connection")


try:
    if catalog:
        isolated_catalog()
        raise SystemExit(0)
    if soak:
        isolated_soak(1 if soak_mode == "smoke" else 28800)
        raise SystemExit(0)
    if local_replay:
        boot()
        initial = call("snapshot")["Snapshot"]
        write("complete-wizard", initial["Revision"], Name="manual", Enabled=True, Version=initial["Profile"]["Version"])
        local_edit("automatic", Enabled=False)
        task = local_edit("save-task", Name="replay fixture", Executable="HostWorker.exe")["ObjectId"]
        slot = local_edit("save-slot", Name=task)["ObjectId"]
        initial = call("snapshot")["Snapshot"]
        rev = initial["Revision"]
        fields = dict(Target=slot, Channel="", Scope="daily", Name="manual", Enabled=True,
                      Executable="HostWorker.exe", Version=initial["Profile"]["Version"])
        for invalid in [dict(Target="missing"), dict(Channel="missing"), dict(Channel=None), dict(Scope=None),
                        dict(Enabled=False), dict(Name=" "), dict(Executable="../HostWorker.exe")]:
            write("create-entry", rev, **dict(fields, **invalid), error="rejected")
        write("create-entry", rev, **dict(fields, Version="old"), error="revision")
        before = call("snapshot")["Snapshot"]
        assert all(before[k] == initial[k] for k in ("Tasks", "Today", "Revision"))
        op = uuid.uuid4().hex
        added = write("create-entry", rev, op=op, **fields)["ObjectId"]
        write("create-entry", rev, **fields, error="revision")
        close()
        boot()
        assert write("create-entry", rev, op=op, **fields)["ObjectId"] == added
        saved = call("snapshot")["Snapshot"]
        assert saved["Revision"] == rev + 1 and len(saved["Tasks"]) == len(initial["Tasks"]) + 1
        assert saved["Today"][0]["Queues"][0]["Tasks"] == [task, added]
        move = dict(Target=slot, Scope="daily", Channel="", FromChannel="", Index=1, Name=added,
                    Destination=0, Version=saved["Profile"]["Version"])
        local_edit("move-entry", **dict(move, Version="stale"), error="revision")
        local_edit("move-entry", **dict(move, Index=0), error="rejected")
        local_edit("move-entry", **dict(move, Destination=2), error="rejected")
        moved = uuid.uuid4().hex
        write("move-entry", saved["Revision"], op=moved, **move)
        assert call("snapshot")["Snapshot"]["Today"][0]["Queues"][0]["Tasks"] == [added, task]
        local_edit("undo", Target=moved)
        assert call("snapshot")["Snapshot"]["Today"] == saved["Today"]
        local_edit("undo", Target=op)
        restored = call("snapshot")["Snapshot"]
        assert restored["Today"] == initial["Today"] and restored["Tasks"] == initial["Tasks"]
        print("PASS manual entry atomic creation, invalid drafts, stale targets, restart replay and undo", flush=True)
        archive_checks(task, slot)
        legacy_monitor_checks(task, slot)
        legacy_cleanup_checks(task, slot)
        undo_head_check()
        concurrent_control_checks()
        close()
        replay_checks(task, slot, scripts / "ui-lifecycle.flag")
        close()
        # Complete the write-enabled fixture before local_dispatch_checks enables agent replay.
        boot(mcp="write")
        finish.unlink(missing_ok=True)
        stop_task = local_edit("save-task", Name="scoped stop", Executable="HostWorker.exe")["ObjectId"]
        stop_slot = local_edit("save-slot", Name=stop_task)["ObjectId"]
        prior = count()
        batch = local_edit("start", Target=stop_slot)["Run"]["Batch"]
        until(count, lambda n: n == prior + 1)
        request = dict(stop_queue=True, batch_id=batch)
        for invalid in ({}, request, dict(request, channel="", all_channels=True), dict(request, all_channels=False)):
            assert rpc("tools/call", dict(name="yomori_stop", arguments=invalid))["error"]["code"] == -32602
        assert invoke("yomori_stop", True, **request, channel="foreign")["error"] == "stale"
        assert invoke("yomori_stop", True, stop_queue=True, batch_id=uuid.uuid4().hex, all_channels=True)["error"] == "stale"
        assert call("snapshot")["Snapshot"]["Active"]["Batch"] == batch
        assert invoke("yomori_stop", **request, channel="") == dict(batch_id=batch, stop_requested=True)
        until(lambda: call("history")["History"][0], lambda r: r["Batch"] == batch and r["State"] == "stopped")
        close()
        print("PASS scoped MCP stop, caller-bound cancellation, no implicit broad stop and exact batch terminal", flush=True)
        local_dispatch_checks(task)
        sky_checks(root)
        owned_cleanup_check()
        locked_terminal_check()
        raise SystemExit(0)
    assert subprocess.run(command + ["--allow-input"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-shots"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-replay"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-agent-replay"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-agent", "--allow-agent-replay", "--allow-mcp-write"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-local", "--allow-replay", "--allow-mcp-write"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-agent-repair"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-auto-connect"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-auto-connect", "--allow-agent"], timeout=12).returncode == 2
    assert subprocess.run(command + ["--allow-mcp-write"], timeout=12).returncode == 5
    boot(False, "read")
    call("sky-inspect", Channel="test", Instance=str(uuid.uuid4()), Binding=str(uuid.uuid4()), Enabled=True, error="denied")
    rpc("ping", Authorization="Bearer missing", status=401)
    rpc("ping", Origin="https://example.invalid", status=403)
    rpc("ping", path="/mcp/?token=wrong", status=403)
    assert rpc("initialize", dict(protocolVersion="2025-03-26"))["result"]["protocolVersion"] == "2025-03-26"
    tools = {t["name"]: t for t in rpc("tools/list")["result"]["tools"]}
    assert set(tools) == {"yomori_status", "yomori_tasks", "yomori_scripts", "yomori_config"}
    assert tools["yomori_tasks"]["inputSchema"]["properties"]["action"]["enum"] == ["list", "preview"]
    assert rpc("tools/call", dict(name="yomori_tasks", arguments=dict(action="stop", all_channels=True,
               batch_id=uuid.uuid4().hex)))["error"]["code"] == -32602
    assert rpc("tools/call", dict(name="shutdown"))["error"]["code"] == -32602
    assert invoke("yomori_scripts", action="catalog", limit=1)["next_cursor"] == "1"
    initial = call("snapshot")["Snapshot"]
    epoch = initial["Position"]["Epoch"]
    policy = initial["Profile"]["Policy"]
    assert policy["HostPid"] == process.pid and policy["WizardPending"] and policy["Mcp"] == "read"
    assert policy["Startup"] == "off" and not policy["UploadActive"] and policy["UploadChoice"] is not True
    assert not initial["AllowInput"]
    live_admission_checks(uuid.uuid4().hex)
    fake_gesture = dict(Window=0, Issued=0, Kind="left", X=.5, Y=.5)
    call("manual-input", Operation=uuid.uuid4().hex, Gesture=fake_gesture, Enabled=True, error="denied")
    call("settings", Operation=uuid.uuid4().hex, Gesture=fake_gesture, Enabled=True, error="invalid")
    assert initial["Revision"] == 0 and initial["Active"] is None
    # Inspect only this test's live host after its first client request. The package scan
    # alone cannot detect an accidentally loaded framework from the shared runtime.
    probe = ("$ErrorActionPreference='Stop'; $hostProcess=Get-Process -Id " + str(process.pid) +
             "; if ($hostProcess.ProcessName -ne 'Yomori.Host') {throw 'host identity'}; "
             "$windows=@(Get-Process -Id $hostProcess.Id | Where-Object { $_.MainWindowHandle -ne 0 }); "
             "[pscustomobject]@{Windows=$windows.Count;Modules=@($hostProcess.Modules | "
             "ForEach-Object { $_.ModuleName.ToLowerInvariant() })} | ConvertTo-Json -Compress")
    observed = json.loads(subprocess.check_output(['pwsh', '-NoProfile', '-NonInteractive', '-Command', probe],
                                                  encoding='utf8', timeout=25))
    loaded = set(observed['Modules'])
    assert 'yomori.host.exe' in loaded and 'coreclr.dll' in loaded and observed['Windows'] == 0
    assert not loaded.intersection({'yomori.dll', 'yomori.app.dll', 'microsoft.ui.xaml.dll',
                                    'microsoft.winui.dll', 'microsoft.windowsappruntime.dll'})
    print('PASS live headless host PID', process.pid, 'modules', len(loaded), 'no frontend or main window', flush=True)
    # An exact copy with the wrong image path cannot borrow the real client's privilege.
    alternate = package / "foreign"
    shutil.copytree(client.parent, alternate)
    try:
        assert subprocess.run([str(alternate / client.name), workspace, "snapshot"], timeout=15).returncode == 5
    finally:
        shutil.rmtree(alternate)
    assert call("snapshot")["Snapshot"] == initial
    assert subprocess.run(command, timeout=10).returncode == 4
    check_session_exclusion(initial)
    call("not-a-method", error="unsupported")
    assert initial["Desktop"] is None
    write("open-desktop", Enabled=True, error="denied")
    call("changes", After={"Epoch": str(uuid.uuid4()), "Sequence": 0}, error="resync")
    write("start", Target="none", error="denied")
    write("save-task", Name="outside", Executable="../HostWorker.exe", error="rejected")
    assert "HostWorker.exe" in call("scripts")["Scripts"]
    create = uuid.uuid4().hex
    task = write("save-task", op=create, Name="后台测试", Executable="HostWorker.exe")["ObjectId"]
    assert task == write("save-task", op=create, Name="后台测试", Executable="HostWorker.exe")["ObjectId"]
    write("save-task", op=create, Name="conflict", Executable="HostWorker.exe", error="conflict")
    write("save-task", Target=task, Name="stale", error="revision")
    write("save-task", 1, Target=task, Name="重连测试")
    slot = write("save-slot", 2, Name=task)["ObjectId"]
    assert call("snapshot")["Snapshot"]["Tasks"][0]["Name"] == "重连测试"
    assert len(call("changes", After=initial["Position"])["Changes"]) == 3
    call("limit-mcp", Seconds=0, error="invalid")
    call("limit-mcp", Seconds=86401, error="invalid")
    assert call("limit-mcp", Seconds=60)["ObjectId"] == "read"
    call("limit-mcp", Seconds=120, error="stale")
    assert call("snapshot")["Snapshot"]["Profile"]["Policy"]["McpUntil"]
    expiry_cursor = call("limit-mcp", Seconds=2)["Position"]
    # McpMode can report off before Tick publishes the expiry. Wait for both
    # before comparing the complete cursor across the competing startup.
    until(lambda: call("changes", After=expiry_cursor)["Changes"],
          lambda events: any(event["Kind"] == "mcp-expired" for event in events))
    until(lambda: call("snapshot")["Snapshot"]["Profile"]["Policy"], lambda p: p["Mcp"] == "off" and not p.get("McpUntil"))
    call("limit-mcp", Seconds=60, error="invalid")
    print("PASS MCP expiry, shorter limit only, same host remains responsive", flush=True)
    write("settings", Enabled=False)
    write("settings", 1, Enabled=True)
    print("PASS handshake, exclusive owner, local authorization, revisions, settings and V2 edits", flush=True)
    # Separate install paths have separate pipe names but must share one workspace writer.
    # Windows TEMP can use an 8.3 user alias. Launch both images by their full
    # resolved paths, as for the first package. Keep the peer image check strict.
    with tempfile.TemporaryDirectory(prefix="Yomori second install ", dir=package.parent) as directory:
        second_root = Path(directory).resolve(strict=True)
        for component in ("server", "client"):
            shutil.copytree(package / component, second_root / component)
        second_command = [str(second_root / "server" / server.name), "--workspace", workspace]
        first_command, first_client = command, client
        original = call("snapshot")["Snapshot"]
        assert subprocess.run(second_command, timeout=15).returncode == 4
        after_conflict = call("snapshot")["Snapshot"]
        assert after_conflict == original, [k for k in original if original[k] != after_conflict.get(k)]
        close()
        try:
            command, client = second_command, second_root / "client" / first_client.name
            boot(False)
            reopened = call("snapshot")["Snapshot"]
            second_epoch = reopened["Position"]["Epoch"]
            assert second_epoch != epoch and reopened["Profile"]["Policy"]["HostPid"] == process.pid
            assert reopened["Revision"] == original["Revision"] and reopened["Tasks"] == original["Tasks"]
            assert subprocess.run(first_command, timeout=15).returncode == 4
            call("save-task", Operation=uuid.uuid4().hex, Target=task, Name="stale install", Revision=3,
                 epoch=epoch, error="resync")
            assert write("save-task", op=create, Name="后台测试", Executable="HostWorker.exe")["ObjectId"] == task
            assert call("snapshot")["Snapshot"] == reopened and not starts.exists()
            close()
        finally:
            command, client = first_command, first_client
            if process.poll() is None:
                process.kill()
                process.wait(10)
    boot(programs=())
    call("snapshot", epoch=second_epoch, error="resync")
    call("snapshot", epoch=epoch, error="resync")
    restored = call("snapshot")["Snapshot"]
    assert restored["Revision"] == original["Revision"] and restored["Tasks"] == original["Tasks"]
    print("PASS cross-install writer exclusion, cold takeover, stale write rejection and original operation replay", flush=True)
    marker = root / "init-wizard.json"
    assert not marker.exists()
    write("start", 3, Target=slot, error="setup-required")
    write("automatic", 3, Enabled=True, error="setup-required")
    version = call("snapshot")["Snapshot"]["Profile"]["Version"]
    write("complete-wizard", 3, Version="stale", Enabled=True, Name="manual", error="revision")
    write("complete-wizard", 3, Version=version, Enabled=False, Name="manual", error="rejected")
    write("complete-wizard", 3, Version=version, Enabled=True, Name="invalid", error="rejected")
    assert not marker.exists() and not call("history")["History"]
    wizard_rev, wizard_id, wizard_args = finish_wizard()
    completed_marker = marker.read_bytes()
    # Calendar confirmation and --allow-local confer no program approval on a standalone Control.
    unapproved = call("snapshot")["Snapshot"]
    assert unapproved["CanRunLocal"] and not unapproved["Profile"]["Policy"]["WizardPending"]
    call("settings-credential-prompt", epoch=unapproved["Position"]["Epoch"], Revision=unapproved["Revision"],
         Version=unapproved["Profile"]["Version"], Target="programs", Enabled=True, error="denied", redact=True)
    denied, = call("preflight", Revision=unapproved["Revision"], Version=unapproved["Profile"]["Version"],
                   Target=slot, Scope=unapproved["TodayKey"])["Checks"]
    assert denied["Steps"] == 0 and "授权" in denied["Problem"] and "自动计划暂停" in unapproved["Warning"]
    write("start", unapproved["Revision"], Target=slot, error="rejected")
    assert not call("history")["History"] and count() == 0
    print("PASS standalone Control cannot approve programs, local scope alone cannot launch", flush=True)
    close()
    boot()
    assert not call("snapshot")["Snapshot"]["Profile"]["Policy"]["WizardPending"]
    write("complete-wizard", wizard_rev, op=wizard_id, **wizard_args)
    write("complete-wizard", wizard_rev, **wizard_args, error="rejected")
    assert marker.read_bytes() == completed_marker
    print("PASS setup gates, explicit completion, privacy, restart and read-only replay", flush=True)
    # Remote task notices alone must leave local task notices off.
    set_task_notifications(local=False, remote=True)
    try:
        (scripts / "HostWorker.exe").rename(scripts / "replaced.exe")
    except PermissionError:
        pass
    else:
        raise AssertionError("authorized program was replaceable")
    call("changes", After={"Epoch": call("snapshot")["Position"]["Epoch"], "Sequence": 999}, error="resync")
    op = uuid.uuid4().hex
    pre = call("snapshot")["Snapshot"]
    inspection = dict(Revision=pre["Revision"], Version=pre["Profile"]["Version"], Target=slot, Scope=pre["TodayKey"])
    call("preflight", **dict(inspection, Revision=-1), error="stale")
    call("preflight", **dict(inspection, Version="stale"), error="invalid")
    checks = call("preflight", **inspection)["Checks"]
    assert len(checks) == 1 and checks[0]["Channel"] == "" and checks[0]["Steps"] > 0 and checks[0]["Problem"] is None
    assert not call("history")["History"] and count() == 0 and call("snapshot")["Snapshot"]["Revision"] == pre["Revision"]
    running = write("start", 3, op=op, Target=slot)["Run"]
    call("preflight", **inspection, error="busy")
    until(count, lambda n: n == 1)
    # Only the live projection advertises the local worker's pause window.
    lane, = running["Channels"]
    assert lane["Channel"] == "" and lane["State"] == "running" and lane["Finished"] is None
    assert lane["CanPause"] is False and lane["CanResume"] is False
    assert call("snapshot")["Snapshot"]["Active"] == dict(running, Channels=[dict(lane, CanPause=True)])
    assert write("start", 3, op=op, Target=slot)["Run"] == running
    call("prepare-shutdown", error="busy")
    call("stop", Target="old", error="stale")
    finish.touch()
    done = until(lambda: call("operation", Operation=op)["Run"], lambda r: r["State"] == "completed")
    assert done["Batch"] == running["Batch"] and done["ExitCode"] == 0 and count() == 1
    notices = call("notices")["Notices"]
    assert len(notices) == 1 and notices[0]["Batch"] == done["Batch"] and notices[0]["Title"] == "批次已完成"
    assert call("activity", Target=notices[0]["Batch"])["Run"]["State"] == "completed"
    write("read-notice", Target=notices[0]["Id"])
    close()
    # The prior launch consumed its approval. A new host with the same flag must still refuse.
    boot(programs=())
    restarted = call("snapshot")["Snapshot"]
    assert restarted["Profile"]["TaskNotices"] and not restarted["Profile"]["Preferences"]["NotifyLocalTaskDone"]
    after_restart, = call("preflight", Revision=restarted["Revision"], Version=restarted["Profile"]["Version"],
                          Target=slot, Scope=restarted["TodayKey"])["Checks"]
    assert after_restart["Steps"] == 0 and "授权" in after_restart["Problem"] and count() == 1
    set_task_notifications(local=False, remote=False)
    close()
    print("PASS selected worker pinned for one launch, no approval inherited, local task notifications off", flush=True)
    boot(mcp="write")
    assert call("snapshot")["Snapshot"]["Unread"] == 0
    assert write("start", 3, op=op, Target=slot)["Run"] == done and count() == 1
    finish.unlink()
    inputs = dict(day=datetime.now().date().isoformat(), rule="date", channel_id="", slot_id=slot)
    preview = invoke("yomori_tasks", action="preview", **inputs)
    assert preview["revision"] == 3 and preview["resolved_rule"] == "daily"
    assert preview["queues"]["items"][0]["finish"] == "keep"
    stats_request = dict(view="stats", batch_id=done["Batch"], channel="", limit=1)
    stats_page = invoke("yomori_status", **stats_request)["stats"]
    row, = stats_page["items"]
    assert set(row) == {"channel_id", "index", "state", "duration_ms", "exit_code"} and row["state"] == "completed"
    assert row["duration_ms"] >= 0 and row["exit_code"] == 0 and stats_page["next_cursor"] is None
    assert not invoke("yomori_status", cursor="1", **stats_request)["stats"]["items"]
    assert invoke("yomori_status", fail=True, **dict(stats_request, channel="foreign"))["error"] == "unknown"
    assert rpc("tools/call", dict(name="yomori_status", arguments=dict(view="stats")))["error"]["code"] == -32602
    assert preview["queues"]["items"][0]["steps"][0]["task_id"] == task
    verify = dict(inputs, action="preflight", expected_revision=3, expected_profile=preview["profile_version"])
    assert invoke("yomori_tasks", **verify)["items"] == [dict(channel_id="", steps=1, ready=True, wait_for_agent_seconds=0)]
    assert invoke("yomori_tasks", fail=True, **dict(verify, expected_revision=2))["error"] == "stale"
    assert count() == 1
    inputs.update(action="start", request_id=uuid.uuid4().hex, expected_revision=3)
    assert rpc("tools/call", dict(name="yomori_tasks", arguments=inputs))["error"]["code"] == -32602
    inputs["expected_profile"] = preview["profile_version"]
    assert inputs["expected_profile"] == call("snapshot")["Snapshot"]["Profile"]["Version"]
    stale = dict(inputs, expected_profile="0" * 64)
    for action in ("start", "enable", "disable"):
        assert invoke("yomori_tasks", fail=True, **dict(stale, action=action))["error"] == "revision"
    assert not (root / "operations" / (inputs["request_id"] + ".json")).exists() and count() == 1
    print("PASS MCP stale profile blocked before start and queue writes", flush=True)
    assert invoke("yomori_tasks", fail=True, **dict(inputs, expected_revision=2))["error"] == "revision"
    assert rpc("tools/call", dict(name="yomori_tasks", arguments=dict(inputs, all_channels=True)))["error"]["code"] == -32602
    second = invoke("yomori_tasks", **inputs)["run"]
    assert invoke("yomori_tasks", **inputs)["run"] == second
    assert invoke("yomori_status", batch_id=second["batch_id"])["runs"]["items"] == [second]
    assert call("snapshot")["Snapshot"]["Active"]["Batch"] == second["batch_id"]
    until(count, lambda n: n == 2)
    call("stop", Target=running["Batch"], error="stale")
    assert invoke("yomori_tasks", fail=True, action="stop", batch_id=second["batch_id"], channel_id="foreign")["error"] == "stale"
    with held_mcp_reads(3):
        assert invoke("yomori_tasks", action="stop", batch_id=second["batch_id"], channel_id="")["stop_requested"]
    print("PASS MCP loopback, scoped permissions, preview, duplicate start, shared history and exact stop", flush=True)
    until(lambda: call("history")["History"][0], lambda r: r["State"] == "stopped")
    print("PASS real process, disconnect, persisted deduplication, history, notices and batch-scoped stop", flush=True)
    # Begin a write while authorized. Complete its body only after the trusted client downgraded MCP.
    state = call("snapshot")["Snapshot"]
    mode_epoch = state["Position"]["Epoch"]
    assert state["Profile"]["Policy"]["Mcp"] == "write"
    call("revoke-mcp", epoch=str(uuid.uuid4()), Target="all", Enabled=False, error="resync")
    call("revoke-mcp", Target="write", Enabled=True, error="invalid")
    assert call("snapshot")["Snapshot"]["Profile"]["Policy"]["Mcp"] == "write"
    delayed = http.client.HTTPConnection("127.0.0.1", mcp_port, timeout=10)
    late_id = uuid.uuid4().hex
    mutation = dict(inputs, action="disable", request_id=late_id, rule="daily")
    payload = json.dumps(dict(jsonrpc="2.0", id=21, method="tools/call",
                              params=dict(name="yomori_tasks", arguments=mutation))).encode()
    try:
        delayed.putrequest("POST", "/mcp/")
        delayed.putheader("Content-Type", "application/json")
        delayed.putheader("Authorization", "Bearer " + mcp_token)
        delayed.putheader("Content-Length", str(len(payload)))
        delayed.endheaders(payload[:-1])
        assert call("revoke-mcp", epoch=mode_epoch, Target="write", Enabled=False)["ObjectId"] == "read"
        delayed.send(payload[-1:])
        denied = json.loads(delayed.getresponse().read())
        assert denied["error"]["code"] == -32602 and not (root / "operations" / (late_id + ".json")).exists()
    finally:
        delayed.close()
    assert call("snapshot")["Snapshot"]["Revision"] == state["Revision"]
    tools = {t["name"]: t for t in rpc("tools/list")["result"]["tools"]}
    assert tools["yomori_tasks"]["inputSchema"]["properties"]["action"]["enum"] == ["list", "preview"]
    assert "expected_profile" not in tools["yomori_tasks"]["inputSchema"]["properties"]
    assert invoke("yomori_status", **stats_request)["stats"] == stats_page
    print("PASS redacted MCP task timings after restart and write permission downgrade", flush=True)
    assert not invoke("yomori_tasks", action="preview", day=inputs["day"], rule="date", slot_id=slot).get("profile_version")
    assert invoke("yomori_status", batch_id=second["batch_id"])["runs"]["items"][0]["state"] == "stopped"
    assert call("revoke-mcp", epoch=mode_epoch, Target="all", Enabled=False)["ObjectId"] == "off"
    assert call("revoke-mcp", epoch=mode_epoch, Target="write", Enabled=False)["ObjectId"] == "off"
    # HTTP.sys can still serve a different registered prefix on that port. Never send the old token here.
    probe = http.client.HTTPConnection("127.0.0.1", mcp_port, timeout=4)
    try:
        probe.request("POST", "/mcp/", "{}", {"Content-Type": "application/json"})
        assert probe.getresponse().status in (400, 404, 503)
    except (ConnectionRefusedError, ConnectionResetError, http.client.RemoteDisconnected):
        pass
    finally:
        probe.close()
    assert call("snapshot")["Snapshot"]["Profile"]["Policy"]["Mcp"] == "off"
    print("PASS live MCP downgrade during pending request, read-only access, listener closed, original host retained", flush=True)
    finish.touch()
    doc = unattended_rules(task)
    ledger = root / "operations" / (op + ".json")
    pending = json.loads(ledger.read_text())
    pending["State"] = "running"
    ledger.write_text(json.dumps(pending))
    boot(programs=())
    unresolved = call("operation", Operation=op, error="uncertain")["Run"]
    diagnostic = call("diagnostics")["Operations"][0]
    assert diagnostic["State"] == "uncertain" and uuid.UUID(diagnostic["Id"]).hex == op
    assert diagnostic["Batch"] == running["Batch"] and "HostWorker" not in str(diagnostic)
    assert unresolved["State"] == "uncertain" and unresolved["ExitCode"] is None
    assert call("history")["History"][-1] == unresolved
    assert uuid.UUID(call("snapshot")["Snapshot"]["Unresolved"]).hex == op
    write("start", 5, Target=slot, error="busy")
    call("acknowledge-interruption", Operation=op, Target="other", Enabled=True, error="invalid")
    call("acknowledge-interruption", Operation=op, Target=running["Batch"], error="invalid")
    stamp_file = root / "logs" / (running["Batch"] + ".steps.processes.json")
    original_stamps = stamp_file.read_bytes()
    original_stamp, = json.loads(original_stamps)
    assert original_stamp["Batch"] == running["Batch"] and original_stamp["Pid"] > 0
    stamp_file.write_text("[")
    call("acknowledge-interruption", Operation=op, Target=running["Batch"], Enabled=True, error="busy")
    stamp_file.write_text(json.dumps([dict(original_stamp, Batch=uuid.uuid4().hex)]))
    call("acknowledge-interruption", Operation=op, Target=running["Batch"], Enabled=True, error="busy")
    stamp_file.write_text(json.dumps([dict(original_stamp, Pid=process.pid, StartedUtc=1)]))
    assert call("operation", Operation=op, error="uncertain")["Error"]["Stage"] == "recovery"
    assert process.poll() is None and count() == 3
    stamp_file.write_bytes(original_stamps)
    print("PASS malformed and wrong batch evidence blocked, reused PID ignored", flush=True)
    for _ in range(2):
        assert call("acknowledge-interruption", Operation=op, Target=running["Batch"], Enabled=True)["Run"]["State"] == "acknowledged"
    close()
    boot(programs=())
    assert call("snapshot")["Snapshot"]["Maintenance"]
    write("start", 5, Target=slot, error="busy")
    call("resume")
    write("start", 3, op=op, Target=slot, error="interrupted")
    assert count() == 3
    close()
    print("PASS unresolved journal blocks relaunch and manual recovery", flush=True)
    target_file = root / "desktop-target.json"
    target = dict(Host="127.0.0.1", Port=3389, User="desktop-fixture", Width=1280, Height=720)
    target_file.write_text(json.dumps(target))
    command.append("--allow-desktop")
    boot(False)
    original = call("snapshot")["Snapshot"]
    assert original["Desktop"]["Host"] == "127.0.0.2" and original["Desktop"]["Pid"] is None
    write("open-desktop", 5, Enabled=False, error="denied")
    call("desktop-prompt", Revision=4, error="stale")
    desktop_prompt = call("desktop-prompt", Revision=5)
    ticket = desktop_prompt["ObjectId"]
    call("prepare-shutdown", epoch=desktop_prompt["Position"]["Epoch"], error="busy")
    # Each Control invocation has its own authenticated PID. Change the target as an
    # independent guard against actually opening mstsc even if peer checks regress.
    target_file.write_text(json.dumps(dict(target, Port=3390)))
    write("open-desktop", 5, Enabled=True, error="stale")
    write("open-desktop", 5, op=ticket, Enabled=True, error="stale")
    assert not (root / "operations" / (ticket + ".json")).exists()
    call("desktop-prompt", Revision=5, error="stale")
    target_file.write_text("{}")
    call("desktop-prompt", Revision=5, error="stale")
    assert not list(root.glob("*.rdp"))
    print("PASS mstsc opt-in, loopback normalization and target change before launch", flush=True)
    write("undo", 5, Target="old", error="rejected")
    write("undo", 5, Target=uuid.UUID(original["LastEdit"]).hex)
    updated = call("snapshot")["Snapshot"]
    assert len(updated["Today"]) == 1 and updated["Automatic"] and len(call("history")["History"]) == 3
    write("delete-task", 6, Target=task, error="rejected")
    write("delete-slot", 6, Target=slot)
    write("delete-task", 7, Target=task)
    assert not call("snapshot")["Snapshot"]["Tasks"]
    close(prompt_epoch=desktop_prompt["Position"]["Epoch"])
    calendar = "daily_orchestration.v2.json"
    assert len(json.loads((root / calendar).read_text(encoding="utf-8-sig"))["Runs"]) == 3
    # A real parent, two small child executables, a disabled entry and a timed wait.
    for program in ("FirstStep", "SecondStep"):
        shutil.copyfile(scripts / "HostWorker.exe", scripts / (program + ".exe"))
    finish.unlink()
    command = [str(server), "--workspace", workspace]
    boot(programs=STEPS)

    def children():
        return call("snapshot")["Snapshot"]["Tasks"][0]["Children"]

    local_edit("automatic", Enabled=False)
    parent = local_edit("save-task", Name="parent", Executable="HostWorker.exe")["ObjectId"]
    log_key = "测试 日志/fixture.log"
    test_log = scripts / log_key
    test_log.parent.mkdir()
    test_log.write_text("before-start\n", encoding="utf8")
    alias = scripts / "alias.log"
    alias.hardlink_to(test_log)
    for bad in ("../fixture.log", "测试 日志/../测试 日志/fixture.log", str(test_log), "alias.log", log_key):
        local_edit("task-log", Target=parent, Name=bad, Enabled=True, error="rejected")
    alias.unlink()
    for bad in ("测试 日志/../测试 日志/fixture.log", str(test_log), "测试 日志//fixture.log"):
        local_edit("task-log", Target=parent, Name=bad, Enabled=True, error="rejected")
    log_options = dict(Encoding="gbk", View="raw", Keywords="日志,日志", FollowTail=False)
    local_edit("task-log", Target=parent, Name=log_key, Enabled=True, LogOptions=dict(log_options, Encoding="unknown"), error="rejected")
    log_op = uuid.uuid4().hex
    local_edit("task-log", Target=parent, Name=log_key, Enabled=True, LogOptions=log_options, op=log_op)
    assert call("snapshot")["Snapshot"]["Tasks"][0]["LogOptions"] == dict(log_options, Keywords="日志")
    local_edit("undo", Target=log_op)
    assert call("snapshot")["Snapshot"]["Tasks"][0]["Log"] is None
    local_edit("task-log", Target=parent, Name=log_key, Enabled=True,
               LogOptions=dict(Encoding="gbk", View="panel", Keywords="", FollowTail=True))
    assert call("snapshot")["Snapshot"]["Tasks"][0]["Log"] == log_key
    local_edit("timeout", Target=parent, Seconds=59, error="rejected")
    local_edit("timeout", Target=parent, Seconds=60)
    assert call("snapshot")["Snapshot"]["Tasks"][0]["TimeoutMinutes"] == 1
    for program in ("FirstStep", "SecondStep"):
        local_edit("save-child", Target=parent, Name=program, Executable=program + ".exe", Seconds=1)
    first, last = children()
    local_edit("move-child", Target=parent, Child=last["Id"], Destination=0)
    deleted = uuid.uuid4().hex
    local_edit("delete-child", Target=parent, Child=last["Id"], op=deleted)
    assert children() == [first]
    local_edit("undo", Target=deleted)
    assert children() == [last, first]
    clone_op = uuid.uuid4().hex
    clone_revision = call("snapshot")["Snapshot"]["Revision"]
    clone = local_edit("copy-task", Target=parent, op=clone_op)["ObjectId"]
    assert clone != parent and write("copy-task", clone_revision, op=clone_op, Target=parent)["ObjectId"] == clone
    copied = next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == clone)
    assert [c["Name"] for c in copied["Children"]] == [last["Name"], first["Name"]]
    assert {c["Id"] for c in copied["Children"]}.isdisjoint({last["Id"], first["Id"]})
    local_edit("undo", Target=clone_op)
    assert children() == [last, first] and all(t["Id"] != clone for t in call("snapshot")["Snapshot"]["Tasks"])
    queue = local_edit("save-slot", Name=parent)["ObjectId"]
    local_edit("append-wait", Target=queue, Seconds=3601, error="rejected")
    local_edit("append-wait", Target=queue, Seconds=1, Destination=0)
    local_edit("append-wait", Target=queue, Seconds=120, Destination=1)
    local_edit("toggle-entry", Target=queue, Name="", FromChannel="", Index=1, Enabled=False)
    def local_queue():
        slots = call("calendar-rule", Scope="daily")["Calendar"]["Slots"]
        return next(s for s in slots if s["Id"] == queue)["Queues"][0]
    local_edit("append-wait", Target=queue, Seconds=5, Enabled=True, Destination=2, error="rejected")
    local_edit("edit-wait", Target=queue, Name="", FromChannel="", Index=0, Seconds=60, Enabled=True)
    assert local_queue()["BeforeConnect"] == [True, False, False]
    previous_count = count()
    waiting = local_edit("start", Target=queue)["ObjectId"]
    until(lambda: call("activity", Target=waiting)["Activity"], lambda rows: rows and rows[0]["State"] == "started")
    call("stop", Target=waiting, Channel="")
    until(lambda: call("history")["History"][0], lambda r: r["State"] == "stopped")
    assert count() == previous_count and call("activity", Target=waiting)["Activity"][0]["State"] == "stopped"
    local_edit("edit-wait", Target=queue, Name="", FromChannel="", Index=0, Seconds=1)
    saved = local_queue()
    assert saved["BeforeConnect"] == [True, False, False]
    wait_edit = uuid.uuid4().hex
    local_edit("edit-wait", Target=queue, Name=parent, FromChannel="", Index=2, Seconds=10, error="rejected")
    local_edit("edit-wait", Target=queue, Name="", FromChannel="", Index=1, Seconds=0, error="rejected")
    local_edit("edit-wait", Target=queue, Name="", FromChannel="", Index=1, Seconds=3600, op=wait_edit)
    assert local_queue() == dict(saved, Waits=[1, 3600, 0])
    local_edit("undo", Target=wait_edit)
    assert local_queue() == saved
    print("PASS task copy with distinct child IDs, replay, disabled wait edit and undo", flush=True)
    profile = call("snapshot")["Snapshot"]["Profile"]
    assert not profile["TaskNotices"]
    profile = set_task_notifications(local=True, remote=False)
    assert not profile["ChannelNotices"]
    local_edit("profile", Version=profile["Version"], Target="channel-notices", Enabled=True)
    notices_before = len(call("notices")["Notices"])
    batch = local_edit("start", Target=queue)["ObjectId"]
    def activity():
        return call("activity", Target=batch)["Activity"]
    rows = until(activity, lambda rows: sum(bool(r["Child"]) and r["State"] == "completed" for r in rows) == 2, 20)
    assert (scripts / "children.txt").read_text().splitlines() == ["SecondStep", "FirstStep"]
    assert count() == 4 and rows[-2]["Index"] == 1 and rows[-2]["DurationMs"] >= 900
    assert rows[-2]["Name"] == "连接前等待 1 秒" and rows[-3]["Index"] == 2
    with test_log.open("a", encoding="gbk") as stream:
        stream.write("工作区正在执行测试步骤 12345\n")
    def panel():
        return call("script-lines", Target=batch)["Lines"]
    projected_lines = until(panel, lambda output: any("测试步骤 12345" in line["Text"] for line in output))
    reading = dict(Target=batch, Lease=str(uuid.uuid4()))
    call("findings", Target=batch, error="invalid")
    call("findings", error="busy", **reading)
    assert all("before-start" not in row["Text"] and row["Task"] == "parent" for row in projected_lines)
    finish.touch()
    until(lambda: call("history")["History"][0], lambda r: r["State"] == "completed")
    inbox = call("notices")["Notices"]
    assert len(inbox) == notices_before + 3
    assert [n["Title"] for n in inbox[:3]] == ["批次已完成", "通道已完成", "任务已完成"]
    assert all(n["Batch"] == batch for n in inbox[:3]) and "parent" in inbox[2]["Message"]
    totals = call("totals")["Totals"][0]
    assert totals["Completed"] >= 2 and totals["Stopped"] == 2 and totals["DurationMs"] >= 1800, totals
    trace = activity()
    stats = call("stats-page", Target=batch)["Activity"]
    assert len(stats) == 1 and stats[0]["Name"] == "parent" and stats[0]["Child"] is None
    assert stats[0]["DurationMs"] > 0 and stats[0]["State"] == "completed"
    call("stats-page", Target=uuid.uuid4().hex, error="unknown")
    close()
    boot(False)
    assert call("stats-page", Target=batch)["Activity"] == stats
    assert activity() == trace and call("totals")["Totals"][0] == totals
    restored_profile = call("snapshot")["Snapshot"]["Profile"]
    assert call("notices")["Notices"] == inbox and restored_profile["Preferences"]["NotifyLocalTaskDone"]
    assert not restored_profile["TaskNotices"]
    assert sum("12345" in row["Text"] for row in panel()) == 1
    assert list((root / "logs").rglob("*.rawlog"))
    assert call("findings", **reading)["Findings"]["Phase"] == "rules"
    call("release-findings", **reading)
    call("findings", Lease=str(uuid.uuid4()), Target=uuid.uuid4().hex, error="unknown")
    assert call("notices")["Notices"] == inbox and call("totals")["Totals"][0] == totals
    close()
    # Synthetic display archive only. Do not use raw journals as inference input.
    history_path = root / "logs" / (batch + ".panel.json")
    saved_history = history_path.read_bytes()
    history_path.write_text(json.dumps([dict(Channel="", Task="parent", Text=str(i), Kind="TaskFail" if i % 2 else "Warn", Time="")
                                        for i in range(54)]))
    boot(False)
    first_page = call("findings", **reading)
    assert first_page["More"] and len(first_page["Findings"]["Rows"]) == 50
    assert [r["Text"] for r in call("findings", Offset=50, **reading)["Findings"]["Rows"]] == ["3", "2", "1", "0"]
    assert not (root / "logs" / (batch + ".findings.json")).exists()
    close()
    history_path.write_bytes(saved_history)
    boot(False)
    print("PASS projected panel, baseline filtering, raw archive, independent history paging and restart", flush=True)
    close()
    print("PASS timed wait, disabled step, child identity/order/undo, per-channel notification, activity and totals after restart", flush=True)
    # Local-only catalog discovery. Use the already built inert PE as an entry fixture.
    import hashlib
    folder = scripts / "packages" / hashlib.sha256(json.dumps("bgi").encode()).hexdigest().upper()
    folder.mkdir(parents=True)
    shutil.copyfile(scripts / "HostWorker.exe", folder / "BetterGI.exe")
    boot(False)
    catalog = call("catalog", Name="BetterGI")["Catalog"]
    assert any(p["Id"] == "bgi" and "BetterGI.exe" in p["Entries"] for p in catalog)
    assert not call("catalog", Name="no-such-project-391652")["Catalog"]
    current = call("snapshot")["Snapshot"]
    version = current["Profile"]["Version"]
    assert not current["Profile"]["ScriptMirror"] and current["Profile"]["UpdateChannel"] == "stable"
    local_edit("package-check", Version=version, Target="bgi", Enabled=False, error="denied")
    local_edit("package-install", Version=version, Target="bgi", Enabled=True, Instance=str(uuid.uuid4()), error="rejected")
    local_edit("update-download", Version=version, Enabled=True, Instance=str(uuid.uuid4()), error="rejected")
    local_edit("update-download", Version=version, Enabled=False, Instance=str(uuid.uuid4()), error="denied")
    assert not (root / "updates").exists()
    lookup = uuid.uuid4().hex
    local_edit("package-inspect", op=lookup, Version=version, Target="bgi", Enabled=True)
    def inspected():
        return call("operation", Operation=lookup)["Package"]
    item = until(inspected, lambda p: p["Phase"] != "checking")
    assert item["Phase"] == "installed-check" and len(item["Programs"]) == 1, item
    assert item["Programs"][0] in call("scripts")["Scripts"]
    # Wait for the job to be journaled before issuing another edit.
    until(lambda: call("changes", After=current["Position"])["Changes"], lambda items: sum(e["Kind"] == "package" for e in items) >= 2)
    local_edit("profile", Version=version, Target="update-channel", Name="beta")
    assert call("snapshot")["Snapshot"]["Profile"]["UpdateChannel"] == "beta"
    close()
    boot(False)
    assert inspected() == item
    close()
    # Simulate interruption on both sides of the atomic installer rename. Never launch the PE.
    updates = root / "updates"
    updates.mkdir()
    recovered_downloads = {}
    image = (scripts / "HostWorker.exe").read_bytes()
    for number, case in enumerate(("published", "pending", "partial", "mismatch", "preview", "malformed"), 1):
        ident, preview_id = uuid.uuid4(), uuid.uuid4()
        version_name = f"1.2.{number}"
        target = updates / f"Yomori-{version_name}-setup.exe"
        target.write_bytes(image)
        intent = dict(Method="update-download", Operation=str(ident), Instance=str(preview_id), Enabled=True)
        entry = dict(Intent=intent, State="pending" if case == "pending" else "transferring")
        (root / "operations" / (ident.hex + ".json")).write_text(json.dumps(entry))
        stamp = dict(Operation=str(ident), Preview=str(preview_id), Version=version_name,
                     Length=len(image), Digest=hashlib.sha256(image).hexdigest().upper())
        if case == "mismatch":
            stamp["Digest"] = "0" * 64
        if case == "partial":
            (updates / (ident.hex + ".download")).write_bytes(image[:128])
        if case == "preview":
            stamp["Preview"] = str(uuid.uuid4())
        (updates / (ident.hex + ".receipt")).write_text("{" if case == "malformed" else json.dumps(stamp))
        recovered_downloads[ident.hex] = "downloaded" if case in ("published", "pending") else "cancelled"
    initial_count = count()
    for _ in range(2):
        boot(False)
        for ident, phase in recovered_downloads.items():
            assert call("operation", Operation=ident)["Package"]["Phase"] == phase
        assert not call("snapshot")["Snapshot"]["Maintenance"] and count() == initial_count
        close()
    assert not list(updates.glob("*.receipt")) and len(list(updates.glob("*.exe"))) == 6
    print("PASS interrupted download journal, digest, preview binding, staged file, two restarts", flush=True)
    print("PASS local catalog, managed program discovery, stale confirmation, update channel and restart", flush=True)
    boot(programs=STEPS)
    argument_task = local_edit("save-task", Name="arguments", Executable="HostWorker.exe")["ObjectId"]
    argument_slot = local_edit("save-slot", Name=argument_task)["ObjectId"]
    local_edit("save-child", Target=argument_task, Name="helper", Executable="FirstStep.exe", Seconds=0)
    def argument_state():
        state = call("snapshot")["Snapshot"]
        row = next(t for t in state["Tasks"] if t["Id"] == argument_task)
        return state["Revision"], row["Children"][0]["Id"]
    arg_child = argument_state()[1]
    arg_text = '--workspace-fixture "two words"'
    arg_files = [scripts / ("arguments-" + name + ".txt") for name in ("HostWorker", "FirstStep")]
    local_edit("arguments", Target=argument_task, Name='"other.exe" --test', error="rejected")
    local_edit("arguments", Target=argument_task, Name='--invalid "', error="rejected")
    for child_id in [None, arg_child]:
        edit_key = uuid.uuid4().hex
        local_edit("arguments", op=edit_key, Target=argument_task, Child=child_id, Name=arg_text)
        assert "workspace-fixture" not in (root / "operations" / (edit_key + ".json")).read_text()
    def grant(child_id, allow=True):
        fields = dict(Target=argument_task, Child=child_id, Channel="", Revision=argument_state()[0])
        value = call("read-arguments", **fields)["Arguments"]
        assert value["Text"] == arg_text and value["Approved"] != allow
        call("grant-arguments", **fields, Name="other", Executable=value["Program"], Enabled=allow, error="invalid")
        assert call("grant-arguments", **fields, Name=arg_text, Executable=value["Program"], Enabled=allow)["Arguments"]["Approved"] == allow
    grant(None)
    local_edit("start", Target=argument_slot, error="rejected")
    grant(arg_child)
    grant(None, False)
    local_edit("start", Target=argument_slot, error="rejected")
    assert not any(path.exists() for path in arg_files)
    grant(None)
    # A path change must not transfer an existing argument grant to a different file.
    path_op = uuid.uuid4().hex
    paths = dict(Target=argument_task, Channel="", Version=call("snapshot")["Snapshot"]["Profile"]["Version"])
    local_edit("task-paths", **paths, Executable="../SecondStep.exe", Enabled=True, error="rejected")
    local_edit("task-paths", **paths, Executable="SecondStep.exe", Name=log_key, Enabled=True, op=path_op)
    assert call("read-task-paths", **paths, Revision=argument_state()[0])["Paths"] == dict(Program="SecondStep.exe", Log=log_key, Changed=False)
    bound = call("read-arguments", Target=argument_task, Channel="", Revision=argument_state()[0])["Arguments"]
    assert bound["Program"] == "SecondStep.exe" and not bound["Approved"]
    local_edit("start", Target=argument_slot, error="rejected")
    local_edit("undo", Target=path_op)
    assert call("read-task-paths", **paths, Revision=argument_state()[0])["Paths"]["Program"] is None
    grant(None)
    grant(arg_child)
    run = local_edit("start", Target=argument_slot)["Run"]
    result = until(lambda: call("operation", Operation=run["Operation"])["Run"], lambda r: r["State"] == "completed")
    assert all(path.read_text().splitlines() == ["ok"] for path in arg_files)
    close()
    boot(programs=STEPS)
    local_edit("start", Target=argument_slot, error="rejected")
    assert all(path.read_text().splitlines() == ["ok"] for path in arg_files)
    close()
    print("PASS paired program and channel argument grants, quoting, redacted journal, child and restart", flush=True)
    # The marked worker stays alive longer than the real one-minute timeout.
    boot(programs=WORKER + ("FirstStep.exe",))
    timed_task = local_edit("save-task", Name="timeout fixture", Executable="HostWorker.exe")["ObjectId"]
    local_edit("timeout", Target=timed_task, Seconds=60, Name="invalid", error="rejected")
    local_edit("timeout", Target=timed_task, Seconds=60, Name="kill_and_continue")
    def policy_of():
        return next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == timed_task)["TimeoutAction"]
    for policy in ("skip_and_continue", "stop_all"):
        change = uuid.uuid4().hex
        local_edit("timeout", Target=timed_task, Seconds=60, Name=policy, op=change)
        assert policy_of() == policy
        local_edit("undo", Target=change)
        assert policy_of() == "kill_and_continue"
    next_task = local_edit("save-task", Name="after timeout", Executable="FirstStep.exe")["ObjectId"]
    timeout_slot = local_edit("save-slot", Name=timed_task)["ObjectId"]
    local_edit("append-entry", Target=timeout_slot, Name=next_task)
    finish.unlink(missing_ok=True)
    marker = scripts / "ui-lifecycle.flag"
    marker.touch()
    try:
        timed_run = local_edit("start", Target=timeout_slot)["Run"]
        timed_result = until(lambda: call("operation", Operation=timed_run["Operation"])["Run"],
                             lambda r: r["State"] != "running", 90)
        assert timed_result["State"] == "timeout", timed_result
        events = call("activity", Target=timed_run["Batch"])["Activity"]
        assert [(r["Index"], r["State"]) for r in reversed(events)] == [
            (1, "started"), (1, "timeout"), (2, "started"), (2, "completed")], events
        assert events[2]["DurationMs"] >= 59000
    finally:
        finish.touch()
        marker.unlink(missing_ok=True)
    close()
    print("PASS real timeout cleanup and continuation, timeout policy undo", flush=True)
    replay_checks(timed_task, timeout_slot, marker)
    watch = dict(Target=timed_task, Name="process_name", Executable="HostWorker.exe")
    local_edit("wait-mode", **watch, error="rejected")
    local_edit("wait-mode", **dict(watch, Executable="../HostWorker.exe"), Enabled=True, error="rejected")
    local_edit("wait-mode", **dict(watch, Target=parent), Enabled=True, error="rejected")
    watch_op = uuid.uuid4().hex
    local_edit("wait-mode", **watch, Enabled=True, op=watch_op)
    close()
    boot(programs=WORKER + ("FirstStep.exe",))
    watched = next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == timed_task)
    assert watched["WaitMode"] == "process_name" and watched["MonitorProgram"] == "HostWorker.exe"
    previous_count = count()
    finish.unlink(missing_ok=True)
    try:
        monitoring = local_edit("start", Target=timeout_slot)["Run"]
        until(count, lambda n: n == previous_count + 1)
        time.sleep(1)
        finish.touch()
        terminal = until(lambda: call("operation", Operation=monitoring["Operation"])["Run"],
                         lambda r: r["State"] != "running", 40)
        assert terminal["State"] == "completed" and count() == previous_count + 1, terminal
        stats = call("stats-page", Target=monitoring["Batch"])["Activity"]
        assert len(stats) == 2 and stats[0]["DurationMs"] >= 15000 and stats[1]["Index"] == 2, stats
        local_edit("undo", Target=watch_op)
        print("PASS approved process monitor restart, 15 second absence, continuation and undo", flush=True)
    finally:
        finish.touch()
    mismatch = uuid.uuid4().hex
    local_edit("wait-mode", Target=timed_task, Name="cmdline_keyword", Executable="absent-keyword-0431", Enabled=True, op=mismatch)
    prior_count = count()
    local_edit("start", Target=timeout_slot, error="rejected")
    assert count() == prior_count
    local_edit("undo", Target=mismatch)
    for mode, keyword in [("cmdline_keyword", "hostworker.EXE"), ("window_title", "窗口 sample")]:
        local_edit("wait-mode", Target=timed_task, Name=mode, Executable=" ", Enabled=True, error="rejected")
        local_edit("wait-mode", Target=parent, Name=mode, Executable=keyword, Enabled=True, error="rejected")
        monitor_op = uuid.uuid4().hex
        local_edit("wait-mode", Target=timed_task, Name=mode, Executable=keyword, Enabled=True, op=monitor_op)
        watched = next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == timed_task)
        assert watched["WaitMode"] == mode and watched["MonitorKeyword"] == keyword
        caption = scripts / "caption.flag"
        if mode == "window_title":
            caption.touch()
        previous_count = count()
        finish.unlink(missing_ok=True)
        try:
            run = local_edit("start", Target=timeout_slot)["Run"]
            until(count, lambda n: n == previous_count + 1)
            time.sleep(2)
            finish.touch()
            terminal = until(lambda: call("operation", Operation=run["Operation"])["Run"], lambda r: r["State"] != "running", 40)
            assert terminal["State"] == "completed" and count() == previous_count + 1, terminal
            stats = call("stats-page", Target=run["Batch"])["Activity"]
            assert stats[0]["DurationMs"] >= 15000 and len(stats) == 2, stats
            local_edit("undo", Target=monitor_op)
            print("PASS launcher monitor, 15 second absence and undo", mode, flush=True)
        finally:
            finish.touch()
            caption.unlink(missing_ok=True)
    local_edit("wait-mode", Target=parent, Name="fire_and_continue", Enabled=True, error="rejected")
    local_edit("wait-mode", Target=timed_task, Name="fire_and_continue", error="rejected")
    detach_op = uuid.uuid4().hex
    local_edit("wait-mode", Target=timed_task, Name="fire_and_continue", Enabled=True, op=detach_op)
    local_edit("save-child", Target=timed_task, Name="blocked", Executable="FirstStep.exe", Seconds=0, error="rejected")
    finish.unlink()
    baseline_starts = count()
    try:
        detached = local_edit("start", Target=timeout_slot)["Run"]
        terminal = until(lambda: call("operation", Operation=detached["Operation"])["Run"], lambda r: r["State"] != "running")
        assert terminal["State"] == "completed" and count() == baseline_starts + 1
        events = call("activity", Target=detached["Batch"])["Activity"]
        assert events[2]["State"] == "launched" and events[2]["ExitCode"] is None and events[0]["Index"] == 2
        assert any("未等待退出" in n["Title"] for n in call("notices")["Notices"] if n["Batch"] == detached["Batch"])
        local_edit("undo", Target=detach_op)
        assert next(t for t in call("snapshot")["Snapshot"]["Tasks"] if t["Id"] == timed_task)["WaitMode"] == "direct_process"
    finally:
        finish.touch()
    close()
    print("PASS launch-only confirmation, next step, separate notice, child rejection and undo", flush=True)
    # Real migration and cross-file recovery in a fresh disposable workspace.
    import hashlib
    workspace = uuid.uuid4().hex
    legacy = base / workspace
    assert not legacy.exists()
    legacy.mkdir()
    command = [str(server), "--workspace", workspace]
    try:
        cfg = legacy / "config.json"
        cfg.write_bytes(b'{invalid')
        assert subprocess.run(command, timeout=12).returncode == 5 and cfg.read_bytes() == b'{invalid'
        prior = dict(theme="light", telemetry_upload_enabled=True, local_execution_enabled=True, auto_start_tasks=True,
                     tasks=[dict(daily_plan_id="one", task_kind="script", name="One", order=1)],
                     other_pref={"v": 7}, rdp=dict(notify_on_channel_done=False, channels=[
                         dict(id="archived", name="legacy", host="127.0.0.2", user="fixture", agent_port=23354,
                              enabled=True, credential_saved=True)]))
        original_bytes = json.dumps(prior).encode()
        cfg.write_bytes(original_bytes)
        old_day = (datetime.now() - timedelta(days=1)).date().isoformat()
        v1 = legacy / "daily_orchestration.json"
        v1.write_text(json.dumps(dict(SchemaVersion=1, Runs={old_day: dict(Token="historic-token", BatchId="historic-batch")})))
        boot(False)
        upgraded = call("snapshot")["Snapshot"]
        profile = upgraded["Profile"]
        assert profile["Policy"]["UploadChoice"] and not profile["Policy"]["UploadActive"]
        assert profile["Policy"]["WizardPending"] and profile["Policy"]["Mcp"] == "off"
        assert profile["Migrated"] and profile["Theme"] == "light" and profile["Channels"][0]["Credential"] == "missing", profile
        assert upgraded["Active"] is None and not upgraded["Automatic"] and len(upgraded["Tasks"]) == 1
        assert "tasks" not in json.loads(cfg.read_text())
        backup = next((legacy / "backups" / "calendar-import").glob("*/config.v1.json"))
        assert backup.read_bytes() == original_bytes
        projected = legacy / calendar
        migrated_doc = json.loads(projected.read_text(encoding="utf-8-sig"))
        assert any(r["Day"] == old_day and r["SlotId"] == "*" for r in migrated_doc["Runs"])
        rev = upgraded["Revision"]
        write("profile", rev, Target="theme", Name="dark", Version=profile["Version"])
        write("profile", rev, Target="local", Enabled=False, Version=profile["Version"], error="revision")
        updated = call("snapshot")["Snapshot"]["Profile"]
        assert updated["Theme"] == "dark" and updated["Local"]
        write("profile", rev, Target="local", Enabled=False, Version=updated["Version"])
        def policy_edit(target, enabled, **fields):
            current = call("snapshot")["Snapshot"]["Profile"]
            return write("profile", rev, Target=target, Enabled=enabled, Version=current["Version"], **fields)
        # Keep the full original channel and unrelated configuration, including unknown fields.
        original_config = json.loads(cfg.read_text())
        frozen = call("snapshot")["Snapshot"]["Profile"]["Version"]
        configured = dict(Channel="archived", Target="1440x900", Name="测试通道", Version=frozen)
        write("configure-channel", rev, **dict(configured, Target="9999x900"), error="rejected")
        write("configure-channel", rev, **dict(configured, Channel="absent"), error="rejected")
        assert json.loads(cfg.read_text()) == original_config
        configure_op = uuid.uuid4().hex
        write("configure-channel", rev, **configured, op=configure_op)
        write("configure-channel", rev, **configured, op=configure_op)
        write("configure-channel", rev, **configured, error="revision")
        original_config["rdp"]["channels"][0].update(name="测试通道", desktop_width=1440, desktop_height=900)
        assert json.loads(cfg.read_text()) == original_config
        for toggle in (False, True):
            current_profile = call("snapshot")["Snapshot"]["Profile"]
            item = current_profile["Channels"][0]
            assert (item["Name"], item["Width"], item["Height"]) == ("测试通道", 1440, 900)
            write("configure-channel", rev, Channel="archived", Enabled=toggle, Version=current_profile["Version"])
            assert call("snapshot")["Snapshot"]["Profile"]["Channels"][0]["Enabled"] == toggle
        print("PASS channel name, resolution, version conflicts, enable switch and unrelated fields", flush=True)
        # The settings categories share a configuration revision, except for batch notices.
        before = call("snapshot")["Snapshot"]
        policy_edit("script-mirror", True)
        mirror = call("snapshot")["Snapshot"]
        assert mirror["Profile"]["ScriptMirror"] and mirror["Settings"] == before["Settings"]
        assert mirror["Profile"]["UpdateChannel"] == before["Profile"]["UpdateChannel"]
        policy_edit("script-mirror", False)
        policy_edit("history-model", True, error="rejected")
        after = call("snapshot")["Snapshot"]
        assert not after["Profile"]["ScriptMirror"] and not after["Profile"]["AnalyzeHistory"]
        assert after["Profile"]["Theme"] == "dark" and not after["Profile"]["Local"]
        policy_edit("revoke-upload", True, error="rejected")
        assert json.loads(cfg.read_text())["telemetry_upload_enabled"]
        policy_edit("revoke-upload", False)
        assert json.loads(cfg.read_text())["telemetry_upload_enabled"] is False
        # Disposable Actions runner only. Never overwrite an existing startup value.
        import winreg
        run_key = r"Software\Microsoft\Windows\CurrentVersion\Run"
        value_name = "Yomori.Workspace." + workspace
        with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, run_key, 0, winreg.KEY_READ | winreg.KEY_SET_VALUE) as key:
            assert call("snapshot")["Snapshot"]["Profile"]["Policy"]["Startup"] == "off"
            try:
                winreg.SetValueEx(key, value_name, 0, winreg.REG_SZ, "fixture-other")
                policy_edit("startup", True, Name="off", error="rejected")
                assert winreg.QueryValueEx(key, value_name)[0] == "fixture-other"
                winreg.DeleteValue(key, value_name)
                policy_edit("startup", True, Name="off")
                assert winreg.QueryValueEx(key, value_name)[0].lower() == f'"{server}" --workspace {workspace} --tray'.lower()
                policy_edit("startup", False, Name="on")
                assert call("snapshot")["Snapshot"]["Profile"]["Policy"]["Startup"] == "off"
            finally:
                try:
                    winreg.DeleteValue(key, value_name)
                except FileNotFoundError:
                    pass
        finish_wizard()
        print("PASS local diagnostics, privacy revocation, conflicting and minimal sign-in commands", flush=True)
        assert json.loads(cfg.read_text())["other_pref"] == {"v": 7}
        close()
        # Add a reference and confirm a removal against the actual persisted revision.
        migrated_doc["Daily"].append(dict(Id="old-slot", Queues=[dict(ChannelId="archived", Entries=[dict(TaskId=upgraded["Tasks"][0]["Id"])])]))
        projected.write_text(json.dumps(migrated_doc))
        boot(False)
        assert not call("snapshot")["Snapshot"]["Profile"]["Local"]
        write("surface-prepare", rev, Name="mstscax", Channel="archived", Enabled=True, error="denied")
        close()
        command.extend(["--allow-graphics", "--allow-input"])
        original_channels = cfg.read_bytes()
        for lock in ("input_locked", "all_input_locked", "alias"):
            locked_config = json.loads(original_channels)
            records = locked_config["rdp"]["channels"]
            if lock == "alias":
                records.append(dict(id="alternate", name="alias", host="127.0.0.2", user=".\\FIXTURE",
                                    agent_port=23355, enabled=False, all_input_locked=True))
            else:
                records[0][lock] = True
            cfg.write_text(json.dumps(locked_config), encoding="utf8")
            boot(False)
            locked_profile = call("snapshot")["Snapshot"]["Profile"]
            assert locked_profile["Channels"][0]["InputLocked"], lock
            write("surface-prepare", rev, Name="mstscax", Channel="archived", Version=locked_profile["Version"],
                  Enabled=True, error="rejected")
            assert not call("snapshot")["Snapshot"]["Surfaces"]
            close()
        cfg.write_bytes(original_channels)
        print("PASS saved input locks and same-account alias block native window before creation", flush=True)
        boot(False)
        version = call("snapshot")["Snapshot"]["Profile"]["Version"]
        def surfaces():
            return call("snapshot")["Snapshot"]["Surfaces"]
        write("surface-prepare", rev, Name="direct_gpu", Channel="archived", Version=version, Enabled=True, error="rejected")
        assert not surfaces()
        for mode in ("mstscax", "mstscax_capture", "embedded"):
            instance = uuid.uuid4()
            params = dict(Name=mode, Channel="archived", Version=version, Enabled=True)
            assert write("surface-prepare", rev, op=instance.hex, **params)["ObjectId"] == instance.hex
            view = until(surfaces, lambda values: values and values[0]["State"] == "ready", 18)[0]
            assert view["Pid"] != process.pid and view["Capture"] is None and not view["LoggedIn"]
            write("configure-channel", rev, Channel="archived", Version=version, Enabled=False, error="busy")
            assert write("surface-prepare", rev, op=instance.hex, **params)["ObjectId"] == instance.hex
            write("surface-prepare", rev, **params, error="rejected")
            write("surface-connect", rev, **dict(params, Enabled=False), Instance=str(instance), error="denied")
            write("surface-connect", rev, **params, Instance=str(uuid.uuid4()), error="stale")
            call("surface-prompt", Revision=rev, **dict(params, Version="old"), Instance=str(instance), error="stale")
            if mode == "embedded":
                surface_prompt = call("surface-prompt", Revision=rev, **params, Instance=str(instance))
                token = surface_prompt["ObjectId"]
                call("prepare-shutdown", epoch=surface_prompt["Position"]["Epoch"], error="busy")
                # Never send a real connect to this fixture, even on a regression.
                write("surface-connect", rev, op=token, **params, Instance=str(uuid.uuid4()), error="stale")
                assert not (legacy / "operations" / (token + ".json")).exists()
                assert surfaces()[0]["State"] == "ready"
                print("PASS graphics confirmation cannot move to another process or instance", flush=True)
            lease = dict(Channel="archived", Instance=str(instance), Lease=str(uuid.uuid4()))
            call("surface-mount", **lease, Adapter=12, Binding=str(uuid.uuid4()), error="stale")
            assert call("surface-mount", **lease)["Surface"]["Mounted"]
            assert call("snapshot")["Snapshot"]["AllowInput"]
            rejected_input = uuid.uuid4().hex
            call("manual-input", **lease, Operation=rejected_input, Gesture=fake_gesture, Enabled=True, error="denied")
            call("manual-input", **lease, Operation=rejected_input, Gesture=dict(fake_gesture, Kind="claim"), Enabled=True, error="denied")
            call("manual-input", **lease, Operation=rejected_input, Gesture=dict(fake_gesture, Kind="relative", X=1, Y=-1),
                 Index=1, Enabled=True, Target=uuid.uuid4().hex, error="denied")
            call("release-manual", **lease, Target=uuid.uuid4().hex)
            assert not (legacy / "operations" / (rejected_input + ".json")).exists()
            call("surface-mount", **dict(lease, Lease=str(uuid.uuid4())), error="stale")
            # A new CLI process cannot renew, unmount or replace its predecessor's lease.
            call("surface-renew", **lease, error="stale")
            call("surface-unmount", **lease, error="stale")
            renewed = until(surfaces, lambda values: values and not values[0]["Mounted"], 12)[0]
            assert renewed["Pid"] == view["Pid"] and renewed["State"] == "ready"
            if mode in ("mstscax_capture", "embedded"):
                owner, observer, replacement = [dict(lease, Lease=str(uuid.uuid4())) for _ in range(3)]
                requests = [dict(observer, Method="surface-mount", Name="observer"),
                            dict(owner, Method="surface-mount"), dict(Method="snapshot"),
                            dict(replacement, Method="surface-mount", Name="observer"),
                            dict(owner, Method="surface-unmount"), dict(observer, Method="surface-renew"),
                            dict(replacement, Method="surface-mount"), dict(owner, Method="surface-unmount"),
                            dict(observer, Method="surface-unmount"), dict(replacement, Method="surface-renew"),
                            dict(replacement, Method="surface-unmount")]
                responses = subprocess.run([str(client), workspace, "view-requests"],
                    input="".join(json.dumps(r) + "\n" for r in requests), encoding="utf8", check=True,
                    stdout=subprocess.PIPE, timeout=20)
                replies = [json.loads(line) for line in responses.stdout.splitlines()]
                assert len(replies) == len(requests) and replies[2]["Snapshot"]["Profile"]["Policy"]["Viewers"] == 2
                for idx in (3, 7):
                    assert replies[idx]["Error"]["Code"] == "stale"
                for idx, count in ((0, 1), (1, 2), (4, 1), (5, 1), (6, 2), (8, 1), (9, 1), (10, 0)):
                    projected_view = replies[idx]["Surface"]
                    assert projected_view["Pid"] == view["Pid"] and projected_view["Viewers"] == count
                    assert projected_view["Mounted"] == (count > 0)
                print("PASS dual view", mode, "one worker, either window can leave first, stale detach rejected", flush=True)
                if mode == "mstscax_capture":
                    sample_control_latency(view, dict(lease, Lease=str(uuid.uuid4())))
                    sample_reopen(view, lease)
            else:
                call("surface-mount", **lease, Name="observer", error="stale")
            call("surface-mount", **dict(lease, Lease=str(uuid.uuid4())))
            call("surface-close", Channel="archived", Instance=str(instance), Enabled=True)
            until(surfaces, lambda values: not values)
            call("surface-mount", **lease, error="stale")
            print(f"PASS {mode} worker PID={view['Pid']} lifecycle, viewer expiry, stale identity, no login or capture", flush=True)
        removal = call("preview-removal", Channel="archived")["Removal"]
        assert removal["References"] >= 1 and "" in removal["Targets"]
        write("remove-channel", rev, Version=removal["Version"], Channel="archived", Target="", Enabled=False, error="rejected")
        write("remove-channel", rev, Version=removal["Version"], Channel="archived", Target="", Enabled=True)
        changed = call("snapshot")["Snapshot"]
        assert not changed["Profile"]["Channels"] and changed["Revision"] == rev + 1
        assert next(s for s in changed["Today"] if s["Id"] == "old-slot")["Channels"] == [""]
        close(prompt_epoch=surface_prompt["Position"]["Epoch"])
        # Recreate a power loss after publishing config but before publishing the calendar.
        folder = next((legacy / "backups" / "channel-removal").glob("*/config.after.json")).parent
        def digest_of(file):
            return hashlib.sha256((folder / file).read_bytes()).hexdigest().upper()
        pointer = dict(Folder=folder.name, ConfigBefore=digest_of("config.v1.json"), ConfigAfter=digest_of("config.after.json"),
                       CalendarBefore=digest_of(calendar), CalendarAfter=digest_of("calendar.after.json"))
        marker = folder.parent / "pending.json"
        marker.write_text(json.dumps(pointer))
        projected.write_bytes((folder / calendar).read_bytes())
        after = cfg.read_bytes()
        cfg.write_bytes(after + b' ')
        assert subprocess.run(command, timeout=12).returncode == 5 and marker.exists() and cfg.read_bytes() == after + b' '
        cfg.write_bytes(after)
        boot(False)
        assert not marker.exists() and projected.read_bytes() == (folder / "calendar.after.json").read_bytes()
        assert call("snapshot")["Snapshot"]["Revision"] == rev + 1
        close()
        print("PASS profile, credential status, old queues, V1 historical claim, backup, conflict and two-file recovery", flush=True)
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(10)
        if legacy.resolve() == base.resolve() / workspace and legacy.parent == base:
            shutil.rmtree(legacy)
        workspace = root.name
    workspace = uuid.uuid4().hex
    imported = base / workspace
    assert not imported.exists()
    command = [str(server), "--workspace", workspace]
    try:
        shutil.copytree(worker, imported / "scripts")
        source = imported / "import.v2.json"
        source.write_text(json.dumps(doc))
        boot(False)
        call("preview-import", error="invalid-import")
        data = doc["Library"][0]["Task"]
        key = next(k for k, v in data.items() if isinstance(v, str) and v.endswith("HostWorker.exe"))
        data[key] = "HostWorker.exe"
        source.write_text(json.dumps(doc))
        preview = call("preview-import")["Preview"]
        assert preview["Tasks"] == 1 and preview["Slots"] == 2
        source.write_text(json.dumps(doc) + " ")
        write("import-calendar", Target=preview["Digest"], error="rejected")
        digest = call("preview-import")["Preview"]["Digest"]
        write("import-calendar", Target=digest)
        write("import-calendar", 1, Target=digest, error="rejected")
        restored = call("snapshot")["Snapshot"]
        assert not restored["Automatic"] and len(restored["Today"]) == 2 and restored["Tasks"][0]["Id"] == task
        assert json.loads((imported / calendar).read_text(encoding="utf-8-sig"))["Runs"] == []
        for n in range(21):
            write("save-task", n + 1, Target=task, Name=f"edit-{n}")
        close()
        boot(False)
        for n in range(20):
            latest = call("snapshot")["Snapshot"]["LastEdit"]
            write("undo", 22 + n, Target=uuid.UUID(latest).hex)
        edited = call("snapshot")["Snapshot"]
        assert edited["LastEdit"] is None and edited["Tasks"][0]["Name"] == "edit-0"
        finish_wizard()
        close()
        print("PASS V2 preview, stale import, undo limit, restart, deletion and preserved claims", flush=True)
        # Exercise the production agent server on loopback. The peer only inspects frames, never runs commands.
        import base64
        import hashlib
        import hmac
        import socket
        with socket.socket() as reserve:
            reserve.bind(("127.0.0.1", 0))
            port = reserve.getsockname()[1]
        key_bytes = os.urandom(32)
        to64 = lambda b: base64.b64encode(b).decode("ascii")
        (imported / "agent.key").write_text(to64(key_bytes))
        (imported / "agent-target.json").write_text(json.dumps(dict(Channel="test", Account="fixture", Session=42, Port=port)))
        command.extend(["--allow-agent", "--allow-shots", "--allow-session-finish"])
        (imported / "scripts" / "fixture.flag").touch()
        boot(mcp="write")

        def snap():
            return call("snapshot")["Snapshot"]

        def edit(method, **fields):
            return write(method, snap()["Revision"], **fields)

        def rule(scope):
            return call("calendar-rule", Scope=scope)["Calendar"]

        # This imported workspace has its own notification settings. Test batch-only
        # delivery here, independent of the default for a stopped local task.
        profile = set_task_notifications(local=False, remote=False)
        assert not profile["ChannelNotices"] and snap()["Settings"]["Notifications"]
        day = snap()["TodayKey"]
        week = f"week-{datetime.fromisoformat(day).weekday()}"
        assert not rule(day)["Defined"] and not rule(week)["Defined"]
        call("calendar-rule", Scope="2025-02-29", error="invalid")
        edit("rest-day", Scope=day, error="rejected")
        edit("rest-day", Scope="daily", Enabled=True, error="rejected")
        weekly = edit("save-slot", Name=task, Scope=week, Time="10:00")["ObjectId"]
        assert snap()["TodayScope"] == week and [s["Id"] for s in snap()["Today"]] == [weekly]
        edit("save-slot", Name=task, Scope=week, Time="10:00", error="rejected")
        edit("rest-day", Scope=day, Enabled=True)
        assert rule(day)["Defined"] and not snap()["Today"] and snap()["TodayScope"] == day
        write("reset-rule", edited["Revision"], Scope=day, error="revision")
        custom = edit("save-slot", Name=task, Scope=day)["ObjectId"]
        assert [s["Id"] for s in snap()["Today"]] == [custom]
        edit("reset-rule", Scope=day)
        assert not rule(day)["Defined"] and snap()["Today"][0]["Id"] == weekly
        edit("reset-rule", Scope=week)
        assert len(snap()["Today"]) == 2
        alt = edit("save-task", Name="alternate", Executable="HostWorker.exe")["ObjectId"]
        mixed = edit("save-slot", Name=task)["ObjectId"]
        edit("append-entry", Target=mixed, Name=alt)
        edit("append-entry", Target=mixed, Name=task, Channel="test")

        def queues():
            return next(s for s in rule("daily")["Slots"] if s["Id"] == mixed)["Queues"]

        original = queues()
        assert [q["Tasks"] for q in original] == [[task, alt], [task]]
        basis = snap()
        assert basis["TodayScope"] == "daily"
        guarded = dict(ExpectedDay=day, Version=basis["Profile"]["Version"], Scope="daily", Target=mixed,
                       FromChannel="", Index=1, Name=alt, Channel="test", Destination=0)
        for change in (dict(ExpectedDay="2001-01-01"), dict(Version="stale"), dict(Scope=week)):
            edit("move-entry", **(guarded | change), error="revision")
        assert snap()["Revision"] == basis["Revision"] and queues() == original
        moved = uuid.uuid4().hex
        edit("move-entry", op=moved, **guarded)
        write("move-entry", basis["Revision"], **guarded, error="revision")
        assert [q["Tasks"] for q in queues()] == [[task], [alt, task]]
        edit("undo", Target=moved)
        assert queues() == original
        print("PASS today edit guards, cross-channel move, stale revision and undo", flush=True)
        prior_slots = rule("daily")["Slots"]
        taken = next(s["Time"] for s in prior_slots if s["Time"])
        changed = "19:00" if taken != "19:00" else "19:01"
        edit("retime-slot", Target=mixed, Enabled=True, Time=taken, error="rejected")
        edit("retime-slot", Target=mixed, Time=changed, error="rejected")
        edit("retime-slot", Target=mixed, Time="25:42", Enabled=True, error="rejected")
        edit("move-slot", Target=mixed, Destination=len(prior_slots), error="rejected")
        retime, order = uuid.uuid4().hex, uuid.uuid4().hex
        edit("retime-slot", Target=mixed, Time=changed, Enabled=True, op=retime)
        edit("move-slot", Target=mixed, Destination=0, op=order)
        front = rule("daily")["Slots"][0]
        assert front["Time"] == changed and front["Id"] == mixed and front["Queues"] == original
        edit("undo", Target=order)
        edit("undo", Target=retime)
        assert rule("daily")["Slots"] == prior_slots
        print("PASS retime and move a multi-channel slot, reject conflicts and undo both edits", flush=True)
        edit("copy-slot", Target=mixed, Scope="daily", Name=day, error="rejected")
        edit("copy-slot", Target=mixed, Scope="daily", Name="daily", Time=taken, Enabled=True, error="rejected")
        assert not rule(day)["Defined"]
        duplicate_op = uuid.uuid4().hex
        duplicate = edit("copy-slot", Target=mixed, Scope="daily", Name=day, Enabled=True, op=duplicate_op)["ObjectId"]
        assert duplicate != mixed and snap()["Today"] == [dict(next(s for s in prior_slots if s["Id"] == mixed), Id=duplicate)]
        order_copy = uuid.uuid4().hex
        edit("toggle-queue", Target=duplicate, Scope=day, Channel="test", Enabled=False, op=order_copy)
        assert not snap()["Today"][0]["Queues"][1]["Enabled"] and queues() == original
        edit("undo", Target=order_copy)
        edit("undo", Target=duplicate_op)
        assert not rule(day)["Defined"] and rule("daily")["Slots"] == prior_slots
        print("PASS copy multi-channel slot into date override, independent queues and undo to inheritance", flush=True)
        edit("move-entry", Target=mixed, FromChannel="", Index=0, Name=alt, Channel="test", error="rejected")
        move = uuid.uuid4().hex
        edit("move-entry", op=move, Target=mixed, FromChannel="", Index=1, Name=alt, Channel="test", Destination=0)
        assert [q["Tasks"] for q in queues()] == [[task], [alt, task]]
        edit("undo", Target=move)
        assert queues() == original
        edit("remove-entry", Target=mixed, Name=alt, FromChannel="", Index=1)
        edit("toggle-queue", Target=mixed, Channel="test", Enabled=False)
        assert not queues()[1]["Enabled"]
        edit("toggle-queue", Target=mixed, Channel="test", Enabled=True)
        current = snap()
        inspection = dict(Revision=current["Revision"], Version=current["Profile"]["Version"], Target=mixed, Scope=day)
        original_bytes = (imported / calendar).read_bytes()
        checks = call("preflight", **inspection)["Checks"]
        assert [(q["Channel"], bool(q["Problem"])) for q in checks] == [("", False), ("test", True)]
        assert call("preflight", **inspection, Channel="")["Checks"] == checks[:1]
        assert (imported / calendar).read_bytes() == original_bytes
        print("PASS read-only preflight separates offline agent from local queue without claiming", flush=True)
        edit("start", Target=mixed, error="rejected")
        assert not (imported / "scripts" / "starts.txt").exists()
        print("PASS weekly and date overrides, rest, inheritance, conflicts, ordered cross-channel undo and offline preflight", flush=True)
        (imported / "scripts" / "remote.log").write_text("", encoding="utf8")
        edit("task-log", Target=task, Name="remote.log", Enabled=True,
             LogOptions=dict(Encoding="utf8", View="panel", Keywords="67890", FollowTail=True))
        edit("timeout", Target=task, Seconds=0, Name="stop_all")
        edit("append-wait", Target=mixed, Channel="test", Seconds=1, Destination=0, Enabled=True)
        task_name = next(row["Name"] for row in snap()["Tasks"] if row["Id"] == task)
        remote = edit("save-slot", Name=task, Channel="test")["ObjectId"]
        revision = call("snapshot")["Snapshot"]["Revision"]
        write("start", revision, Target=remote, error="rejected")
        assert not json.loads((imported / calendar).read_text(encoding="utf-8-sig"))["Runs"]
        with socket.create_connection(("127.0.0.1", port), 5) as peer, peer.makefile("rb") as reader:
            def send(kind, ident="", **data):
                peer.sendall((json.dumps(dict(type=kind, id=ident, **data)) + "\n").encode())

            def status(ident, phase, outcome=""):
                send("status", ident, agentUser="fixture", machine=os.environ["COMPUTERNAME"], phase=phase, terminalOutcome=outcome)

            challenge = json.loads(reader.readline())
            nonce = os.urandom(32)
            mac = hmac.new(key_bytes, base64.b64decode(challenge["nonce"]) + nonce, hashlib.sha256).digest()
            send("auth", mac=to64(mac), agentNonce=to64(nonce))
            send("hello", impl="rust", agentVersion="3.2.29", user="fixture", sessionId=42, integrity="high",
                 pid=os.getpid(), conditionalQueueTerminal=True)
            assert json.loads(reader.readline())["type"] == "hello_ok"
            # A fresh Rust agent does not send a synthetic idle frame.
            until(lambda: call("snapshot")["Snapshot"]["AgentOnline"], bool)
            assert snap()["Agents"][0]["Readiness"] == "ready"
            probe = dict(Channel="test", Version=snap()["Profile"]["Version"], Enabled=True)
            call("inspect-agent", **dict(probe, Version="stale"), error="stale")
            call("inspect-agent", **dict(probe, Enabled=False), error="denied")
            probe_result = call("inspect-agent", **probe)["Inspection"]
            assert not probe_result.get("Confirmation") and not probe_result.get("RepairTarget")
            call("repair-agent", Operation=uuid.uuid4().hex, Instance=str(uuid.uuid4()), Revision=revision, **probe, error="denied")
            assert probe_result["Channel"] == "test" and probe_result["Readiness"] == "ready"
            assert probe_result["Logon"] and probe_result["Payload"] and snap()["Revision"] == revision
            assert not (imported / "scripts" / "starts.txt").exists()
            # This loopback advertises 3.2.29. Do not let it interpret a scoped
            # keyword as an ordinary wait or a session-wide cleanup candidate.
            old_monitor = uuid.uuid4().hex
            edit("wait-mode", Target=task, Name="window_title", Executable="Workspace", Enabled=True, op=old_monitor)
            edit("start", Target=remote, error="rejected")
            assert not json.loads((imported / calendar).read_text(encoding="utf-8-sig"))["Runs"]
            edit("undo", Target=old_monitor)
            revision = snap()["Revision"]
            target_manifest = imported / "agent-target.json"
            with target_manifest.open("rb") as source:
                assert json.load(source)["Session"] == 42
            try:
                with target_manifest.open("r+b"):
                    raise AssertionError("active target not pinned")
            except PermissionError:
                pass
            alternate = imported / "agent-targets.json"
            alternate.write_text("[]")
            assert snap()["Agents"][0]["Readiness"] == "manifest"
            write("start", revision, Target=remote, error="rejected")
            alternate.unlink()
            assert snap()["Agents"][0]["Readiness"] == "ready"
            print("PASS pinned listener target and second manifest blocks admission", flush=True)
            # The local worker holds until stopped. The remote peer remains in flight.
            mixed_op = uuid.uuid4().hex
            before_dispatch = time.monotonic()
            parallel = write("start", revision, Target=mixed, op=mixed_op)["Run"]
            packet = json.loads(reader.readline())
            assert time.monotonic() - before_dispatch >= 0.9 and len(packet["tasks"]) == 1
            assert packet["tasks"][0]["timeout_action"] == "stop_all"
            assert packet["tasks"][0]["external_log_encoding"] == "utf8"
            assert packet["tasks"][0]["external_log_keywords"] == ["67890"]
            local, remote_channel = parallel["Channels"]
            assert local["Channel"] == "" and remote_channel["Channel"] == "test"
            assert local["Claim"] != remote_channel["Claim"] and remote_channel["CommandId"] == packet["id"]
            send("ack", packet["id"], ok=True)
            # Synthetic 1x1 PNG. The real-agent exercise below starts with screenshots disabled.
            pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
            assert packet["enableTimeoutScreenshot"] and not packet.get("enableLogErrorScreenshot")
            photo = dict(taskName=task_name, stage="before_kill", width=1, height=1, mime="image/png", data=pixel)
            send("shot", "other", **photo)
            for change in (dict(stage="log_error"), dict(taskName="other"), dict(data="invalid"), dict(width=2), dict(stage="../outside")):
                send("shot", packet["id"], **(photo | change))
            send("shot", packet["id"], **photo)
            send("shot", packet["id"], **photo)
            call("shots", Target=parallel["Batch"], error="busy")
            send("log", "other", seq=100, taskName=task_name, message="wrong-batch")
            for message in ("正在处理代理日志 67890", "duplicate-frame"):
                send("log", packet["id"], seq=1, taskName=task_name, message=message)
            def remote_lines():
                return call("script-lines", Target=parallel["Batch"])["Lines"]
            projected_lines = until(remote_lines, lambda output: any("67890" in line["Text"] for line in output))
            assert all(row["Channel"] == "test" and row["Text"] not in ("duplicate-frame", "wrong-batch") for row in projected_lines)
            receipt = imported / "scripts" / "starts.txt"
            until(receipt.exists, bool)
            assert write("start", revision, Target=mixed, op=mixed_op)["Run"] == parallel
            call("stop", Target=parallel["Batch"], Channel="missing", error="stale")
            assert not call("notices")["Notices"]
            call("stop", Target=parallel["Batch"], Channel="")
            partial = until(lambda: snap()["Active"], lambda r: r["Channels"][0]["State"] == "stopped")
            assert partial["State"] == "running" and partial["Channels"][1]["State"] == "running"
            call("stop", Target=parallel["Batch"], Channel="", error="stale")
            assert not call("notices")["Notices"]
            status(packet["id"], "done", "completed")
            final = until(lambda: call("history")["History"][0], lambda r: r["State"] == "stopped")
            assert [c["State"] for c in final["Channels"]] == ["stopped", "completed"]
            notice, = call("notices")["Notices"]
            assert notice["Batch"] == parallel["Batch"] and notice["Title"] == "批次已停止"
            assert len(receipt.read_text().splitlines()) == 1
            shots = call("shots", Target=parallel["Batch"])["Shots"]
            assert shots == [dict(Channel="test", Stage="before_kill", Size=len(base64.b64decode(pixel)))], shots
            part = dict(Target=parallel["Batch"], Channel="test", Name="before_kill")
            assert call("shot-part", **part)["ImageChunk"] == pixel
            call("shot-part", **dict(part, Name="../outside"), error="invalid")
            call("shot-part", **dict(part, Channel=""), error="invalid")
            call("shot-part", **part, Offset=999999, error="stale")
            assert len(list((imported / "screenshots").iterdir())) == 1 and pixel not in json.dumps(snap())
            print("PASS scoped synthetic screenshot, invalid ownership, stage, dimensions and offset rejected", flush=True)
            receipt.unlink()
            runs = json.loads((imported / calendar).read_text(encoding="utf-8-sig"))["Runs"]
            assert len(runs) == 2 and all(r["BatchId"] == parallel["Batch"] and r["Status"] == "dispatched" for r in runs)
            print("PASS two claims, local stop while remote pending, one final, one notice", flush=True)
            selected = dict(Target=mixed, Scope=snap()["TodayKey"], Channel="test", Version=snap()["Profile"]["Version"])
            write("start", revision, **dict(selected, Version="old"), error="revision")
            write("start", revision, **dict(selected, Scope="2000-01-01"), error="rejected")
            finish_args = dict(Channel="test", Target=remote, Version=snap()["Profile"]["Version"],
                               FinishGeneration=snap()["Agents"][0]["FinishGeneration"], Enabled=True)
            assert finish_args["FinishGeneration"] and "fixture" in snap()["Agents"][0]["FinishTarget"]
            for bad in (dict(Enabled=False), dict(FinishGeneration="stale"), dict(Channel="")):
                edit("queue-finish", **dict(finish_args, **bad), Name="logoff", error="rejected")
            for action in ("disconnect", "logoff"):
                change = uuid.uuid4().hex
                edit("queue-finish", **finish_args, Name=action, op=change)
                assert next(s for s in rule("daily")["Slots"] if s["Id"] == remote)["Queues"][0]["Finish"] == action
                for selection in (dict(channel_id="test"), dict(all_channels=True)):
                    denied = uuid.uuid4().hex
                    rejected = invoke("yomori_tasks", fail=True, action="start", rule="daily", day=snap()["TodayKey"],
                                      slot_id=remote, request_id=denied, expected_revision=snap()["Revision"],
                                      expected_profile=finish_args["Version"], **selection)
                    assert rejected["error"] == "session-finish-denied" and not (imported / "operations" / (denied + ".json")).exists()
                test_run = edit("start", Target=remote)["Run"]
                test_packet = json.loads(reader.readline())
                assert test_packet["id"] == test_run["CommandId"] and len(test_packet["tasks"]) == 2
                assert test_packet["tasks"][-1]["post_task_action"] == action
                send("ack", test_packet["id"], ok=True)
                status(test_packet["id"], "done", "completed")
                until(snap, lambda s: s["Active"] is None)
                edit("undo", Target=change)
            revision = snap()["Revision"]
            print("PASS simulated agent finish registration only, stale and unconfirmed actions blocked", flush=True)
            previous = packet["id"]
            for outcome in ("failed", "completed", "stopped", "uncertain"):
                op = uuid.uuid4().hex
                criteria = selected if outcome == "completed" else dict(Target=remote)
                remote_run = write("start", revision, **criteria, op=op)["Run"]
                packet = json.loads(reader.readline())
                ident = remote_run["CommandId"]
                assert packet["type"] == "command" and packet["id"] == ident and len(packet["tasks"]) == 1
                assert remote_run["Channel"] == "test" and remote_run["Generation"]
                if outcome == "uncertain":
                    peer.shutdown(socket.SHUT_RDWR)
                elif outcome == "failed":
                    send("ack", ident, ok=False)
                    send("ack", previous, ok=True)
                    status(previous, "done", "completed")
                else:
                    send("ack", ident, ok=True)
                    send("ack", previous, ok=False)
                    status("other", "done", "completed")
                    assert write("start", revision, **criteria, op=op)["Run"] == remote_run
                    if outcome == "stopped":
                        stop_args = dict(Target=remote_run["Batch"], Channel="test", Name=ident, Enabled=True)
                        call("stop-script", **dict(stop_args, Name="stale"), error="stale")
                        call("stop-script", **dict(stop_args, Channel=""), error="stale")
                        call("stop-script", **dict(stop_args, Enabled=False), error="stale")
                        call("stop-script", **stop_args)
                        script_frame = json.loads(reader.readline())
                        assert script_frame["id"] == ident and script_frame["type"] == "stop"
                        assert script_frame["stopScriptOnly"] and not script_frame["emergency"]
                        call("stop-script", **stop_args)
                        assert snap()["Active"]["Batch"] == remote_run["Batch"]
                        with held_mcp_reads(4):
                            call("stop", Target=remote_run["Batch"])
                            stop = json.loads(reader.readline())
                        # The agent has not reported a terminal yet. A second caller may request
                        # stop again, but escalation must not send a second emergency frame.
                        assert invoke("yomori_tasks", action="stop", batch_id=remote_run["Batch"], channel_id="test")["stop_requested"]
                        call("stop-script", **stop_args, error="stale")
                        assert snap()["Active"]["Batch"] == remote_run["Batch"]
                        print("PASS pipe emergency with four held HTTP reads, MCP replay and downgrade refused", flush=True)
                        assert stop["type"] == "stop" and stop["id"] == ident and stop["emergency"] and not stop.get("stopScriptOnly")
                        print("PASS targeted script-only stop, replay, explicit escalation and terminal wait", flush=True)
                        status(ident, "stopped", "cancelled")
                    else:
                        status(ident, "done", "completed")
                    status(previous, "error", "failed")
                until(lambda: call("history")["History"][0], lambda r: r["Batch"] == remote_run["Batch"] and r["State"] == outcome)
                assert sum(row["Batch"] == remote_run["Batch"] for row in call("history")["History"]) == 1
                previous = ident
                if outcome == "failed":
                    print("PASS rejected command survives stale ACK and terminal, one history row", flush=True)
                if outcome == "completed":
                    assert [c["Channel"] for c in remote_run["Channels"]] == ["test"] and not receipt.exists()
                    print("PASS daily channel-only dispatch, stale date and profile rejected, no local start", flush=True)
            write("start", revision, Target=remote, error="busy")
        interrupted = call("history")["History"][0]
        call("acknowledge-interruption", Operation=op, Target=interrupted["Batch"], Enabled=True)
        call("resume")
        close()
        print("PASS agent loopback: offline before claim, ACK, stale terminal, conditional stop, lost connection", flush=True)

        ledger = imported / "operations" / (mixed_op + ".json")
        interrupted = json.loads(ledger.read_text())
        interrupted.update(State="running", Run=partial)
        ledger.write_text(json.dumps(interrupted))
        boot(False)
        restored = call("operation", Operation=mixed_op, error="uncertain")["Run"]
        assert [c["State"] for c in restored["Channels"]] == ["stopped", "uncertain"]
        call("acknowledge-interruption", Operation=mixed_op, Target=parallel["Batch"], Enabled=True)
        call("resume")
        close()
        target_path = imported / "agent-target.json"
        command.remove("--allow-shots")
        command.remove("--allow-session-finish")
        target = json.loads(target_path.read_text())
        target_path.unlink()
        targets = imported / "agent-targets.json"
        (imported / "agent-test.key").write_text(to64(key_bytes))
        (imported / "agent-other.key").write_text(to64(os.urandom(32)))
        with socket.socket() as reserve:
            reserve.bind(("127.0.0.1", 0))
            other = dict(target, Channel="other", Port=reserve.getsockname()[1], Session=43)
        for duplicate in (dict(other, Session=42), dict(other, Port=port), dict(other, Channel="TEST")):
            targets.write_text(json.dumps([target, duplicate]))
            assert subprocess.run(command, timeout=12).returncode == 5
        targets.write_text(json.dumps([target, other]))
        sky_checks(imported)
        boot(False)
        assert [a["Channel"] for a in snap()["Agents"]] == ["test", "other"]
        target_path.write_text(json.dumps(target))
        assert [a["Readiness"] for a in snap()["Agents"]] == ["manifest", "manifest"]
        target_path.unlink()
        call("shots", Target=parallel["Batch"], error="denied")
        close()
        targets.unlink()
        prefix = "0123456789abcdef"
        for suffix in ("-1", "-2"):
            (imported / ("agent-" + prefix + suffix + ".key")).write_text(to64(os.urandom(32)))
        targets.write_text(json.dumps([dict(target, Channel=prefix + "-1"), dict(other, Channel=prefix + "-2", Account=target["Account"])]))
        boot(False)
        probe = dict(Channel=prefix + "-1", Enabled=True, Version=snap()["Profile"]["Version"])
        assert "同名登录任务" in call("inspect-agent", **probe)["Inspection"]["Logon"]
        close()
        targets.write_text(json.dumps([dict(target, Channel=prefix + "-1")]))
        boot(False)
        assert "同名登录任务" not in call("inspect-agent", **probe)["Inspection"]["Logon"]
        close()
        targets.unlink()
        print("PASS partial restart, duplicate target rejection and multiple listeners", flush=True)

        # The actual Rust binary and its unmodified Windows session and integrity checks run
        # on the disposable runner. Only the child's ProgramData points at the temporary copy.
        import ctypes
        import re
        session = ctypes.c_ulong()
        assert ctypes.windll.kernel32.ProcessIdToSessionId(os.getpid(), ctypes.byref(session))
        assert session.value > 0 and "YOMORI_AGENT_INTEGRITY" not in os.environ
        username = os.environ["USERNAME"]
        slug = re.sub(r"[^a-z0-9_-]+", "_", username.lower()).strip("_")[:32].strip("_")
        private_data = imported / "agent-data"
        key_dir = private_data / "Yomori" / "rdp" / slug
        key_dir.mkdir(parents=True)
        key_bytes = os.urandom(32)
        for directory in [key_dir, imported]:
            (directory / "agent.key").write_text(to64(key_bytes))
        with socket.socket() as reserve:
            reserve.bind(("127.0.0.1", 0))
            port = reserve.getsockname()[1]
        (imported / "agent-target.json").write_text(json.dumps(dict(Channel="test", Account=username, Session=session.value, Port=port, WaitForAgentSeconds=45)))
        sandbox = imported / "scripts"
        (sandbox / "fixture.flag").touch()
        boot(False, programs=WORKER)
        receipt = sandbox / "starts.txt"
        offline = snap()
        pending_checks = call("preflight", Revision=revision, Target=remote, Channel="test",
                              Version=offline["Profile"]["Version"], Scope=offline["TodayKey"])["Checks"]
        assert len(pending_checks) == 1 and pending_checks[0]["AgentWaitSeconds"] == 45 and not receipt.exists()
        cancelled = write("start", revision, Target=remote)["Run"]
        assert cancelled["Generation"] is None and cancelled["CommandId"] and not receipt.exists()
        call("stop", Target=cancelled["Batch"], Channel="test")
        until(lambda: call("history")["History"][0], lambda r: r["State"] == "stopped")
        op = uuid.uuid4().hex
        started = write("start", revision, Target=remote, op=op)["Run"]
        assert not receipt.exists() and started["Generation"] is None and started["CommandId"] != cancelled["CommandId"]
        assert write("start", revision, Target=remote, op=op)["Run"] == started
        child_env = {k: v for k, v in os.environ.items() if k.upper() != "PROGRAMDATA"}
        child_env["ProgramData"] = str(private_data)
        agent = subprocess.Popen([agent_program, "--agent", f"--connect:127.0.0.1:{port}"], cwd=imported, env=child_env)
        try:
            until(lambda: call("snapshot")["Snapshot"]["AgentOnline"], bool, 30)
            bound = until(lambda: call("operation", Operation=op)["Run"], lambda r: r["Generation"], 20)
            assert bound["Generation"] == bound["Channels"][0]["Generation"]
            assert all(bound[k] == started[k] for k in ("Batch", "Claim", "CommandId"))
            print("PASS cancel before agent, delayed Rust admission with unchanged claim and command", flush=True)
            until(lambda: call("history")["History"][0], lambda r: receipt.exists() or r["State"] != "running", 25)
            assert receipt.exists(), call("history")["History"][0]
            assert write("start", revision, Target=remote, op=op)["Run"]["Batch"] == started["Batch"]
            # runner.rs treats a direct process exiting within LAUNCH_CONFIRM_SECONDS
            # (2 s) as a failed launch even on exit code zero. Keep this worker alive
            # through that interval with no control client connected.
            time.sleep(3)
            assert call("snapshot")["Snapshot"]["Active"]["CommandId"] == started["CommandId"]
            (sandbox / "finish.flag").touch()
            final = until(lambda: call("history")["History"][0], lambda r: r["State"] != "running", 35)
            assert final["State"] == "completed" and final["CommandId"] == started["CommandId"], final
            assert len(receipt.read_text().splitlines()) == 1 and agent.poll() is None
            print(f"PASS Rust agent PID={agent.pid} session={session.value} worker={receipt.read_text().strip()} starts=1 results=1", flush=True)
            (sandbox / "finish.flag").unlink()
            separate = write("start", revision, Target=remote)["Run"]
            until(lambda: len(receipt.read_text().splitlines()), lambda n: n == 2, 25)
            time.sleep(3)
            request = dict(Target=separate["Batch"], Channel="test", Name=separate["CommandId"], Enabled=True)
            call("stop-script", **request)
            terminal = until(lambda: call("history")["History"][0], lambda r: r["State"] != "running", 35)
            assert terminal["State"] == "stopped" and terminal["CommandId"] == separate["CommandId"], terminal
            assert len(receipt.read_text().splitlines()) == 2 and agent.poll() is None
            call("stop-script", **request, error="stale")
            print("PASS Rust agent script-only stop and stale replay after settlement", flush=True)
            caption = sandbox / "caption.flag"
            for mode, keyword, expected in [("process_name", "HostWorker.exe", "completed"),
                                             ("cmdline_keyword", "hostworker.EXE", "completed"),
                                             ("window_title", "窗口 sample", "completed"),
                                             ("window_title", "missing-caption-84", "failed")]:
                change = uuid.uuid4().hex
                edit("wait-mode", Target=task, Name=mode, Executable=keyword, Enabled=True, op=change)
                if mode == "window_title":
                    caption.touch()
                prior = len(receipt.read_text().splitlines())
                watched = edit("start", Target=remote)["Run"]
                until(lambda: len(receipt.read_text().splitlines()), lambda n: n == prior + 1, 25)
                time.sleep(4)
                ended = time.monotonic()
                (sandbox / "finish.flag").touch()
                result = until(lambda: call("history")["History"][0],
                               lambda row: row["Batch"] == watched["Batch"] and row["State"] != "running", 40)
                assert result["State"] == expected, result
                if expected == "completed":
                    assert time.monotonic() - ended >= 14, "agent did not confirm continuous absence"
                assert len(receipt.read_text().splitlines()) == prior + 1 and agent.poll() is None
                (sandbox / "finish.flag").unlink()
                caption.unlink(missing_ok=True)
                edit("undo", Target=change)
                print("PASS Rust scoped monitor", mode, expected, flush=True)
            revision = snap()["Revision"]
        finally:
            (sandbox / "finish.flag").touch()
            if agent.poll() is None:
                agent.terminate()
            agent.wait(10)
        until(lambda: snap()["AgentOnline"], lambda online: not online, 20)
        isolated = imported / "isolated-agent"
        isolated.mkdir()
        standalone = shutil.copy2(agent_program, isolated)
        args = [standalone, "--agent", "--workspace-agent"]
        local = [*args, f"--connect:127.0.0.1:{port}"]
        assert subprocess.run(local, cwd=isolated, env=child_env, timeout=10).returncode == 3
        (isolated / "agent.key").write_text(to64(key_bytes))
        (key_dir / "agent.key").write_text(to64(os.urandom(32)))
        for endpoint in ["127.0.0.1:80", f"192.0.2.1:{port}"]:
            assert subprocess.run([*args, "--connect:" + endpoint], cwd=isolated, env=child_env, timeout=10).returncode == 2
        agent = subprocess.Popen(local, cwd=isolated, env=child_env)
        try:
            until(lambda: snap()["AgentOnline"], bool, 30)
            assert len(receipt.read_text().splitlines()) == 6
            print("PASS isolated workspace key, no product fallback, loopback only", flush=True)
            # Only the isolated fixture agent is interrupted. Use the worker receipt to prove
            # delivery, then reconnect a fresh agent without acknowledging the old command.
            (sandbox / "finish.flag").unlink()
            lost_op = uuid.uuid4().hex
            dispatched = write("start", revision, Target=remote, op=lost_op)["Run"]
            until(lambda: len(receipt.read_text().splitlines()), lambda n: n == 7, 25)
            old_worker = int(receipt.read_text().splitlines()[-1])
            agent.kill()
            agent.wait(10)
            lost = until(lambda: call("history")["History"][0],
                         lambda row: row["Batch"] == dispatched["Batch"] and row["State"] == "uncertain", 25)
            assert lost["CommandId"] == dispatched["CommandId"] and lost["Generation"]
            assert lost["Channels"][0]["State"] == "uncertain" and lost["Channels"][0]["Reason"]
            until(lambda: snap()["AgentOnline"], lambda online: not online, 20)
            (sandbox / "finish.flag").touch()
            def worker_gone():
                return subprocess.run(["pwsh", "-NoProfile", "-Command",
                    f"if (Get-Process -Id {old_worker} -ErrorAction SilentlyContinue) {{exit 1}};exit 0"], timeout=10).returncode == 0
            until(worker_gone, bool, 15)
            agent = subprocess.Popen(local, cwd=isolated, env=child_env)
            until(lambda: snap()["AgentOnline"], bool, 30)
            write("start", revision, Target=remote, error="busy")
            original = call("operation", Operation=lost_op, error="uncertain")["Run"]
            assert original["CommandId"] == lost["CommandId"] and original["Generation"] == lost["Generation"]
            assert len(receipt.read_text().splitlines()) == 7
            assert sum(row["Batch"] == lost["Batch"] for row in call("history")["History"]) == 1
            print("PASS Rust agent loss after confirmed launch, fresh agent cannot settle or replay original command", flush=True)
        finally:
            (sandbox / "finish.flag").touch()
            if agent.poll() is None:
                agent.terminate()
            agent.wait(10)
        close()
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(10)
        if imported.resolve() == base.resolve() / workspace and imported.parent == base:
            shutil.rmtree(imported)
        workspace = root.name
    workspace = uuid.uuid4().hex
    exiting = base / workspace
    exit_scripts = exiting / "scripts"
    shutil.copytree(worker, exit_scripts)
    try:
        (exit_scripts / "fixture.flag").touch()
        command = [str(server), "--workspace", workspace]
        boot()
        finish_wizard()
        profile = snap()["Profile"]
        assert not profile["AutoExit"] and snap()["AutoExitBatch"] is None
        edit("profile", Target="auto-exit", Version=profile["Version"], Enabled=True)
        exit_task = edit("save-task", Name="正常完成后退出", Executable="HostWorker.exe")["ObjectId"]
        exit_slot = edit("save-slot", Name=exit_task)["ObjectId"]
        stopped = edit("start", Target=exit_slot)["Run"]
        until(lambda: (exit_scripts / "starts.txt").exists(), bool)
        call("stop", Target=stopped["Batch"])
        idle = until(snap, lambda v: not v["Active"])
        assert idle["Latest"]["State"] == "stopped" and idle["AutoExitBatch"] is None
        (exit_scripts / "finish.flag").touch()
        first = edit("start", Target=exit_slot)["Run"]
        pending = until(snap, lambda v: v["AutoExitBatch"] == first["Batch"])
        call("cancel-auto-exit", Target=stopped["Batch"], error="stale")
        call("cancel-auto-exit", Target=first["Batch"], epoch=str(uuid.uuid4()), error="resync")
        call("cancel-auto-exit", Target=first["Batch"], epoch=pending["Position"]["Epoch"])
        time.sleep(6)
        assert snap()["AutoExitBatch"] is None and process.poll() is None
        last = edit("start", Target=exit_slot)["Run"]
        until(snap, lambda v: v["AutoExitBatch"] == last["Batch"])
        assert process.wait(18) == 0
        boot()
        recovered = snap()
        assert recovered["Profile"]["AutoExit"] and recovered["AutoExitBatch"] is None
        assert recovered["Latest"]["Batch"] == last["Batch"] and recovered["Latest"]["State"] == "completed"
        assert len((exit_scripts / "starts.txt").read_text().splitlines()) == len(call("history")["History"]) == 3
        print("PASS auto-exit: stop, stale batch and epoch, cancel, clean exit, restart without replay", flush=True)
        # A real crash with the harmless worker still alive. The new host must keep
        # watching the same identity without a client sending operation requests.
        (exit_scripts / "finish.flag").unlink()
        interrupted = edit("start", Target=exit_slot)["Run"]
        observation = exiting / "logs" / (interrupted["Batch"] + ".steps.processes.json")
        until(lambda: observation.exists() and len((exit_scripts / "starts.txt").read_text().splitlines()) == 4, bool)
        saved = observation.read_bytes()
        stamp, = json.loads(saved)
        process.kill()
        process.wait(10)
        # Place a non-process intent before the interrupted run. No operation lookup
        # should be necessary to retain the worker identity behind this entry.
        earlier = uuid.UUID(int=1)
        journal = exiting / "operations"
        saved_edit = next(row for row in (json.loads(f.read_bytes()) for f in journal.glob("*.json"))
                          if row["Intent"]["Method"] == "save-task")
        saved_edit["Intent"]["Operation"] = str(earlier)
        saved_edit["State"] = "pending"
        (journal / (earlier.hex + ".json")).write_text(json.dumps(saved_edit), encoding="utf-8")
        boot(programs=())
        blocked = snap()
        assert uuid.UUID(blocked["Unresolved"]) == earlier
        cursor = dict(Epoch=blocked["Position"]["Epoch"], Sequence=0)
        until(lambda: call("changes", After=cursor)["Changes"],
              lambda rows: any(row["Kind"] == "process-observation" and
                               row["Id"] == uuid.UUID(interrupted["Operation"]).hex for row in rows))
        observation.write_text(json.dumps([dict(stamp, StartedUtc=1)]))
        call("acknowledge-interruption", Operation=earlier.hex, Enabled=True)
        watching = until(snap, lambda v: str(stamp["Pid"]) in (v["Warning"] or ""))
        print("PASS live worker retained behind an earlier pending edit", flush=True)
        assert watching["Active"] is None and watching["Latest"]["State"] == "uncertain"
        proof = dict(Operation=interrupted["Operation"], Target=interrupted["Batch"], Enabled=True)
        try:
            observation.write_text(json.dumps([dict(stamp, StartedUtc=1)]))
            call("acknowledge-interruption", **proof, error="busy")
            edit("start", Target=exit_slot, error="busy")
        finally:
            observation.write_bytes(saved)
            (exit_scripts / "finish.flag").touch()
        observed = until(snap, lambda v: "未再观察到原进程" in (v["Warning"] or ""))
        assert observed["Unresolved"] == interrupted["Operation"] and observed["AutoExitBatch"] is None
        assert any(c["Kind"] == "process-observation" for c in call("changes", After=watching["Position"])["Changes"])
        assert len((exit_scripts / "starts.txt").read_text().splitlines()) == len(call("history")["History"]) == 4
        call("acknowledge-interruption", **proof)
        assert snap()["Maintenance"] and snap()["Latest"]["State"] == "acknowledged"
        close()
        print("PASS live worker after host crash, changed evidence held, exit observed without replay or settlement", flush=True)
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(10)
        if exiting.resolve() == base.resolve() / workspace and exiting.parent == base:
            shutil.rmtree(exiting)
        workspace = root.name
    workspace = uuid.uuid4().hex
    target_data = base / workspace
    assert not target_data.exists()
    shutil.copytree(worker, target_data / "scripts")
    try:
        command = [str(server), "--workspace", workspace]
        boot(False)
        finish_wizard()
        offline_task = edit("save-task", Name="离线编排", Executable="HostWorker.exe")["ObjectId"]
        original = snap()
        cfg = target_data / "config.json"
        initial_config = cfg.read_bytes()
        create_args = dict(Name="测试通道", Enabled=True, Version=original["Profile"]["Version"],
                           Endpoint=dict(Host="localhost", Account="fixture-alpha"))
        edit("channel-target", **dict(create_args, Enabled=False), error="denied")
        for host in ("127.0.0.2:65536", "rdp://other", "pc:0", "bad host"):
            edit("channel-target", **dict(create_args, Endpoint=dict(Host=host, Account="fixture-alpha")), error="rejected")
        assert cfg.read_bytes() == initial_config
        op = uuid.uuid4().hex
        created = edit("channel-target", op=op, **create_args)["ObjectId"]
        assert created and edit("channel-target", op=op, **create_args)["ObjectId"] == created
        assert "fixture-alpha" not in (target_data / "operations" / (op + ".json")).read_text()
        edit("channel-target", op=op, **dict(create_args, Endpoint=dict(Host="localhost", Account="other")), error="conflict")
        edit("channel-target", **create_args, error="revision")
        first_profile = snap()["Profile"]
        one, = first_profile["Channels"]
        assert one["Id"] == created and one["Host"] == "127.0.0.2" and not one["Enabled"]
        assert 23200 <= one["AgentPort"] <= 23999 and one["Account"] == "fixture-alpha"
        edit("channel-target", **dict(create_args, Version=first_profile["Version"]), error="rejected")
        second_args = dict(create_args, Version=first_profile["Version"], Endpoint=dict(Host="localhost", Account="fixture-beta"))
        second_id = edit("channel-target", **second_args)["ObjectId"]
        one_again, two = snap()["Profile"]["Channels"]
        assert one == one_again and second_id == two["Id"] and two["AgentPort"] != one["AgentPort"]
        def toggle_created(enabled):
            edit("configure-channel", Channel=created, Version=snap()["Profile"]["Version"], Enabled=enabled)
        toggle_created(True)
        change = dict(create_args, Channel=created, Endpoint=dict(Host="example.invalid:3390", Account="fixture-new"))
        edit("channel-target", **dict(change, Version=snap()["Profile"]["Version"]), error="rejected")
        toggle_created(False)
        edit("channel-target", **dict(change, Version=snap()["Profile"]["Version"]))
        close()
        boot(False)
        assert edit("channel-target", op=op, **create_args)["ObjectId"] == created
        latest = snap()
        changed, other = latest["Profile"]["Channels"]
        assert changed == dict(one, Host="example.invalid:3390", Account="fixture-new") and other == two
        assert latest["Revision"] == original["Revision"] and not latest["Surfaces"] and not latest["Agents"]
        row = json.loads(cfg.read_bytes())["rdp"]["channels"][0]
        assert not row["credential_saved"] and "password" not in row
        offline_slot = edit("save-slot", Name=offline_task, Channel=created)["ObjectId"]
        assert snap()["Today"][0]["Queues"][0]["Channel"] == created
        edit("start", Target=offline_slot, error="denied")
        assert not call("history")["History"] and not (target_data / "scripts/starts.txt").exists()
        for _ in range(2):
            edit("undo", Target=uuid.UUID(snap()["LastEdit"]).hex)
        assert not snap()["Tasks"] and not snap()["Today"]
        source = target_data / "import.v2.json"
        def write_import(channels):
            queues = [dict(ChannelId=c, Entries=[dict(TaskId=doc["Library"][0]["Id"])]) for c in channels]
            source.write_text(json.dumps(dict(doc, Week={}, Days={}, Daily=[dict(Id="multi", Queues=queues)])))
        write_import(["", "unconfigured"])
        call("preview-import", error="invalid-import")
        write_import([created, "", second_id])
        preview = call("preview-import")["Preview"]
        assert preview["Channels"] == [created, second_id] and preview["Version"] == latest["Profile"]["Version"]
        confirm = dict(Target=preview["Digest"], Enabled=True, Version=preview["Version"])
        edit("import-calendar", **dict(confirm, Enabled=False), error="rejected")
        edit("import-calendar", **dict(confirm, Version="stale"), error="rejected")
        copy_op = uuid.uuid4().hex
        edit("import-calendar", op=copy_op, **confirm)
        script_id = doc["Library"][0]["Id"]
        path_fields = dict(Target=script_id, Channel=created, Version=preview["Version"])
        edit("task-paths", **path_fields, Enabled=True, Executable="HostWorker.exe")
        assert not call("read-task-paths", **path_fields, Revision=snap()["Revision"])["Paths"]["Changed"]
        assert call("read-task-paths", **dict(path_fields, Channel=second_id), Revision=snap()["Revision"])["Paths"]["Program"] is None
        edit("undo", Target=uuid.UUID(snap()["LastEdit"]).hex)
        close()
        boot(False)
        imported_view = snap()
        assert not imported_view["Automatic"] and not call("history")["History"]
        assert [q["Channel"] for q in imported_view["Today"][0]["Queues"]] == [created, "", second_id]
        assert imported_view["Profile"]["Channels"] == latest["Profile"]["Channels"]
        edit("undo", Target=copy_op)
        assert not snap()["Tasks"] and not snap()["Today"] and not (target_data / "scripts/starts.txt").exists()
        print("PASS multi-channel V2 import, unknown target, confirmation, revision, restart and undo", flush=True)
        close()
        print("PASS disabled channel creation, stable agent ports, target replacement, conflicts and redacted replay", flush=True)
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(10)
        if target_data.resolve() == base.resolve() / workspace and target_data.parent == base and target_data.exists():
            shutil.rmtree(target_data)
        workspace = root.name
    workspace = uuid.uuid4().hex
    paged = base / workspace
    paged.mkdir()
    try:
        command = [str(server), "--workspace", workspace]
        many = dict(doc, CalendarMode=False, Runs=[], Week={}, Days={},
                    Library=[dict(doc["Library"][0], Id=f"task-{n}") for n in range(53)],
                    Daily=[dict(Id=f"slot-{n}", Queues=[dict(ChannelId="", Entries=[dict(TaskId=f"task-{n % 53}")])])
                           for n in range(103)])
        (paged / calendar).write_text(json.dumps(many), encoding="utf8")
        boot(False)
        page = call("snapshot")
        assert page["More"] and len(page["Snapshot"]["Tasks"]) == 50 and len(page["Snapshot"]["Today"]) == 50
        last = call("snapshot", Offset=100)
        assert not last["More"] and not last["Snapshot"]["Tasks"] and len(last["Snapshot"]["Today"]) == 3
        full = json.loads(subprocess.check_output([str(client), workspace, "calendar-snapshot"], timeout=20))
        assert [t["Id"] for t in full["Tasks"]] == [t["Id"] for t in many["Library"]]
        assert [s["Id"] for s in full["Today"]] == [s["Id"] for s in many["Daily"]]
        assert full["Revision"] == page["Snapshot"]["Revision"] and not call("history")["History"]
        print("PASS full calendar snapshot: 53 tasks, 103 slots, three ordered pages", flush=True)
        # Stop draining an actual client's stdout mid-snapshot. Its backpressure must not pin the host.
        from concurrent.futures import ThreadPoolExecutor
        watcher = subprocess.Popen([str(client), workspace, "watch"], stdout=subprocess.PIPE)
        with ThreadPoolExecutor(max_workers=1) as reads:
            try:
                first_byte = reads.submit(watcher.stdout.read, 1).result(timeout=15)
                assert first_byte == b"{" and watcher.poll() is None
                old_epoch = full["Position"]["Epoch"]
                settings = full["Settings"]
                write("settings", settings["Revision"], Enabled=not settings["Notifications"])
                assert call("snapshot")["Snapshot"]["Settings"]["Revision"] == settings["Revision"] + 1
                close()
                boot(False)
                fresh = call("snapshot")["Snapshot"]
                assert fresh["Position"]["Epoch"] != old_epoch and watcher.poll() is None
                original = json.loads(first_byte + reads.submit(watcher.stdout.readline).result(timeout=15))
                assert original["Position"]["Epoch"] == old_epoch and original["Settings"] == settings
                for _ in range(5):
                    resumed = json.loads(reads.submit(watcher.stdout.readline).result(timeout=15))
                    if resumed["Position"]["Epoch"] == fresh["Position"]["Epoch"]:
                        break
                assert resumed["Position"]["Epoch"] == fresh["Position"]["Epoch"]
                assert resumed["Settings"] == fresh["Settings"] and resumed["Tasks"] == full["Tasks"]
                assert resumed["Today"] == full["Today"] and not call("history")["History"]
                print("PASS slow watch across host restart, full replacement snapshot and no write replay", flush=True)
            finally:
                if watcher.poll() is None:
                    watcher.kill()
                watcher.wait(10)
                watcher.stdout.close()
        close()
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(10)
        if paged.resolve() == base.resolve() / workspace and paged.parent == base:
            shutil.rmtree(paged)
        workspace = root.name
finally:
    if process and process.poll() is None:
        process.kill()
        process.wait(10)
    if root.resolve() == base.resolve() / workspace and root.parent == base:
        shutil.rmtree(root)
    if local_replay:
        scratch.cleanup()
