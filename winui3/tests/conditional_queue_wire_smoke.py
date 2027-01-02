"""Run the compiled Rust process on ephemeral loopback with a new synthetic identity.

Fixed waits by default. --stall uses only temporary self-authored scripts on a disposable Windows runner.
Never uses production keys, accounts, ports, game scripts or desktop input.
This is Rust wire evidence, not WinUI or three-component acceptance.
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import queue
import secrets
import shutil
import socket
import subprocess
import tempfile
import threading
import sys
import time
from contextlib import ExitStack
from pathlib import Path


def run(exe, stall=False, worker=None, replay=False):
    evidence = {"test_scope": "rust_binary_loopback_tcp_current_windows_session",
                "agent_sha256": hashlib.sha256(exe.read_bytes()).hexdigest(),
                "cases": []}
    with tempfile.TemporaryDirectory(prefix="yomori-r6-wire-") as scratch, socket.socket() as server:
        root = Path(scratch)
        key = secrets.token_bytes(32)
        identity = "isolated-queue-smoke"
        keyfile = root / "Yomori" / "rdp" / identity / "agent.key"
        keyfile.parent.mkdir(parents=True)
        keyfile.write_bytes(base64.b64encode(key))
        env = {**os.environ, "PROGRAMDATA": str(root), "USERNAME": identity}
        env.pop("YOMORI_AGENT_INTEGRITY", None)
        env["AUTO_DAILY_PYTHON"] = sys.executable
        server.bind(("127.0.0.1", 0))
        server.listen(1)
        server.settimeout(8)
        port = server.getsockname()[1]
        switches = []
        if replay:
            if not worker or stall:
                raise ValueError("Replay fixture requires --worker")
            exe = Path(shutil.copy2(exe, root / "Yomori.Agent.exe"))
            (root / "agent.key").write_bytes(keyfile.read_bytes())
            switches.append("--workspace-agent")
        with subprocess.Popen([str(exe), "--agent", *switches, f"--connect:127.0.0.1:{port}"],
                              cwd=root, env=env, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)) as proc:
            try:
                try:
                    conn, _ = server.accept()
                except TimeoutError:
                    text = "".join(p.read_text(encoding="utf-8", errors="replace")
                                   for p in (root / "Yomori" / "logs").glob("*.log"))
                    flags = [name for name, marker in (("startup", "代理启动"), ("key_missing", "agent.key 缺失"),
                             ("connection_failed", "连接失败"), ("instance_guard", "已有代理实例"))
                             if marker in text]
                    raise RuntimeError(f"isolated agent did not connect; exit={proc.poll()}; log_categories={flags}") from None
                with conn, ExitStack() as reconnects:
                    received = queue.Queue()

                    def reader(wire_conn, inbox):
                        try:
                            with wire_conn.makefile("rb") as wire:
                                for line in wire:
                                    inbox.put(json.loads(line))
                        except OSError:
                            pass

                    threading.Thread(target=reader, args=(conn, received), daemon=True).start()

                    def send(**msg):
                        conn.sendall(json.dumps(msg, separators=(",", ":")).encode() + b"\n")

                    history = []

                    def until(predicate, timeout=10):
                        deadline = time.monotonic() + timeout
                        while time.monotonic() < deadline:
                            item = received.get(timeout=max(0.01, deadline-time.monotonic()))
                            history.append(item)
                            if predicate(item):
                                return item
                        raise AssertionError("no matching wire state")

                    def handshake():
                        challenge = secrets.token_bytes(32)
                        send(type="challenge", id="", nonce=base64.b64encode(challenge).decode())
                        auth = until(lambda m: m["type"] == "auth")
                        expected = hmac.digest(key, challenge + base64.b64decode(auth["agentNonce"]), "sha256")
                        assert hmac.compare_digest(base64.b64decode(auth["mac"]), expected)
                        hello = until(lambda m: m["type"] == "hello")
                        assert hello.get("workspaceReplayV1", False) is replay
                        assert hello.get("workspaceCleanupV1", False) is replay
                        assert hello["impl"] == "rust" and hello["conditionalQueueTerminal"] is True
                        send(type="hello_ok", id="", serverVersion="isolated-wire-review", heartbeatSeconds=1)
                        return hello

                    hello = handshake()
                    assert not hello.get("activeCommandId")
                    evidence["agent_version"] = hello["agentVersion"]

                    def command(id_, seconds):
                        send(type="command", id=id_, tasks=[dict(enabled=True, name="isolated wait",
                             task_kind="wait", wait_timing="after_connect", wait_seconds=seconds)],
                             shutdownAfterDone=False, enableTimeoutScreenshot=False,
                             enableLogErrorScreenshot=False, notifyOnTaskDone=False, notifyOnAllDone=False)

                    def ack(id_):
                        return until(lambda m: m["type"] == "ack" and m["id"] == id_)["ok"]

                    def terminal(id_, outcome, phase, timeout=10):
                        frame = until(lambda m: m["type"] == "status" and m["id"] == id_
                                      and m["phase"] in ("done", "error", "stopped"), timeout)
                        assert frame["terminalOutcome"] == outcome and frame["phase"] == phase, (
                            id_, frame.get("terminalOutcome"), frame.get("phase"),
                            [(e.get("Kind"), e.get("Message"), e.get("IsAbnormal")) for e in frame.get("events", [])])
                        assert any(e["Kind"] == "finished" for e in frame["events"])
                        evidence["cases"].append({"case": outcome, "phase": phase, "finished_on_same_frame": True})

                    if stall:
                        # A script pins a byte-range lock until exit. The third checks that exact resource,
                        # not a name or PID. No process lookup, credential reuse, screenshots or user input.
                        stall_round(root, send, until, ack, evidence)
                        return evidence

                    def require_idle(previous, phase):
                        nonlocal conn, received
                        # Terminal delivery precedes runner cleanup. Confirm the released
                        # stop slot and history without resubmitting any command.
                        conn.shutdown(socket.SHUT_RDWR)
                        conn.close()
                        conn = reconnects.enter_context(server.accept()[0])
                        received = queue.Queue()
                        threading.Thread(target=reader, args=(conn, received), daemon=True).start()
                        state = handshake()
                        assert not state.get("activeCommandId"), "still active on reconnect"
                        assert (state["lastCommandId"], state["lastPhase"]) == (previous, phase)
                        evidence["cases"].append({"case": "idle_after_terminal", "phase": phase})

                    if worker is not None:
                        image = worker.resolve(strict=True)
                        if image.name != "HostWorker.exe" or stall:
                            raise ValueError("Expected the isolated HostWorker fixture")
                        work = root / "process fixture"
                        work.mkdir()
                        for suffix in (".exe", ".dll", ".deps.json", ".runtimeconfig.json"):
                            shutil.copyfile(image.with_suffix(suffix), work / ("HostWorker" + suffix))
                        (work / "fixture.flag").touch()
                        program = str(work / image.name)
                        receipt = work / "starts.txt"
                        if replay:
                            cleanup_fixture(work, program, send, ack, terminal, require_idle, evidence)
                            replay_fixture(root, work, program, receipt, send, ack, terminal, require_idle, evidence)
                            return evidence
                        def watch(ticket):
                            send(type="command", id=ticket, tasks=[dict(enabled=True, order=1, name="workspace image",
                                 task_kind="script", script_path=program, wait_mode="process_name",
                                 workspace_monitor_path=program, timeout_minutes=1, close_game_on_script_exit=False)],
                                 shutdownAfterDone=False, enableTimeoutScreenshot=False, enableLogErrorScreenshot=False,
                                 notifyOnTaskDone=False, notifyOnAllDone=False)
                            assert ack(ticket) is True
                        def wait_start():
                            deadline = time.monotonic() + 10
                            while not receipt.exists() or not receipt.read_text().strip():
                                if time.monotonic() > deadline:
                                    raise AssertionError("worker did not start")
                                time.sleep(.05)
                        with subprocess.Popen([program], cwd=work, creationflags=subprocess.CREATE_NO_WINDOW) as prior:
                            try:
                                wait_start()
                                watch("0f0000000011")
                                terminal("0f0000000011", "failed", "error")
                                assert prior.poll() is None and receipt.read_text().splitlines() == [str(prior.pid)]
                            finally:
                                (work / "finish.flag").touch()
                        (work / "finish.flag").unlink()
                        receipt.unlink()
                        require_idle("0f0000000011", "error")
                        watch("0f0000000012")
                        wait_start()
                        time.sleep(3)
                        start = time.monotonic()
                        (work / "finish.flag").touch()
                        terminal("0f0000000012", "completed", "done", timeout=35)
                        elapsed = time.monotonic() - start
                        assert elapsed >= 14 and len(receipt.read_text().splitlines()) == 1
                        evidence["cases"].append({"case": "workspace_image", "prior_preserved": True,
                                                  "absence_seconds": round(elapsed, 2)})
                        return evidence

                    command("0f0000000001", 8)
                    assert ack("0f0000000001") is True
                    command("0f0000000002", 1)
                    assert ack("0f0000000002") is False
                    send(type="stop", id="0f0000000001", emergency=False)
                    terminal("0f0000000001", "cancelled", "stopped")
                    require_idle("0f0000000001", "stopped")
                    command("0f0000000003", 1)
                    assert ack("0f0000000003") is True
                    terminal("0f0000000003", "completed", "done")
                    assert not any(m["type"] == "status" and m["id"] == "0f0000000002" for m in history)
                    evidence["cases"].append({"case": "busy_rejection", "ack": False, "runner_frames": 0})
                    require_idle("0f0000000003", "done")
                    command("0f0000000004", 30)
                    assert ack("0f0000000004") is True
                    until(lambda m: m["type"] == "status" and m["id"] == "0f0000000004")
                    conn.shutdown(socket.SHUT_RDWR)
                    conn.close()
                    conn, _ = server.accept()
                    with conn:
                        received = queue.Queue()
                        threading.Thread(target=reader, args=(conn, received), daemon=True).start()
                        hello = handshake()
                        assert hello["activeCommandId"] == "0f0000000004"
                        assert hello["lastCommandId"] == "0f0000000003"
                        send(type="stop", id=hello["activeCommandId"], emergency=True)
                        # The command's terminal frame belongs to the original socket.
                        # On a replacement socket the controller keeps receipt protection.
                        # This deliberate test disconnect verifies only the agent effect.
                        time.sleep(1)
                        conn.shutdown(socket.SHUT_RDWR)
                    conn, _ = server.accept()
                    with conn:
                        received = queue.Queue()
                        partial_reader = threading.Thread(target=reader, args=(conn, received), daemon=True)
                        partial_reader.start()
                        hello = handshake()
                        assert not hello.get("activeCommandId")
                        assert (hello["lastCommandId"], hello["lastPhase"]) == ("0f0000000004", "stopped")
                        evidence["cases"].append({"case": "active_reconnect_stop", "active_id_matched": True,
                                                  "historic_id_distinct": True, "agent_stopped": True,
                                                  "controller_receipt_verified": False})
                        # A complete JSON value without a terminator remains an incomplete frame.
                        partial_id = "0f0000000005"
                        partial = dict(type="command", id=partial_id, tasks=[dict(enabled=True, name="incomplete",
                                       task_kind="wait", wait_timing="after_connect", wait_seconds=30)])
                        conn.sendall(json.dumps(partial).encode("utf8"))
                        time.sleep(1.5)  # Cross the one-second socket read timeout.
                        conn.shutdown(socket.SHUT_WR)
                        last_inbox = received
                    server.settimeout(15)
                    conn, _ = server.accept()
                    with conn:
                        received = queue.Queue()
                        threading.Thread(target=reader, args=(conn, received), daemon=True).start()
                        resumed = handshake()
                        assert not resumed.get("activeCommandId") and resumed["lastCommandId"] == "0f0000000004"
                        partial_reader.join(timeout=5)
                        assert not partial_reader.is_alive()
                        while not last_inbox.empty():
                            assert last_inbox.get_nowait().get("id") != partial_id
                        command("0f0000000006", 1)
                        assert ack("0f0000000006") is True
                        terminal("0f0000000006", "completed", "done")
                        assert not any(m.get("id") == partial_id for m in history)
                        evidence["cases"].append({"case": "unterminated_command", "no_active_or_last_id": True})
            finally:
                if proc.poll() is None:
                    proc.terminate()
    return evidence


def cleanup_fixture(work, program, send, ack, terminal, require_idle, evidence):
    launcher, game = work / "CleanupLauncher.exe", work / "CleanupGame.exe"
    for image in (launcher, game):
        shutil.copyfile(program, image)
    marker = work / "cleanup.fixture"
    marker.touch()
    def submit(cmd, expected, **overrides):
        task = dict(enabled=True, task_kind="script", name="job launcher", script_path=str(launcher),
                    wait_mode="direct_process", workspace_cleanup_path=str(game), close_game_on_script_exit=False,
                    timeout_minutes=1)
        task.update(overrides)
        tasks = [task]
        if expected == "error":
            tasks.append(dict(task_kind="script", enabled=True, script_path=program, name="must not start", wait_mode="direct_process"))
        send(type="command", id=cmd, tasks=tasks, shutdownAfterDone=False, enableTimeoutScreenshot=False,
             enableLogErrorScreenshot=False, notifyOnTaskDone=False, notifyOnAllDone=False)
        assert ack(cmd) is True
        terminal(cmd, "failed" if expected == "error" else "completed", expected, timeout=18)
        require_idle(cmd, expected)
    with subprocess.Popen([str(game)], cwd=work) as other:
        try:
            deadline = time.monotonic() + 8
            while not (work / f"ready-{other.pid}").exists():
                assert time.monotonic() < deadline and other.poll() is None
                time.sleep(.05)
            for n, bad in enumerate([dict(workspace_cleanup_path="CleanupGame.exe"),
                                     dict(close_game_on_script_exit=True, game_process=game.name),
                                     dict(workspace_cleanup_path=str(launcher)), dict(wait_mode="fire_and_continue")]):
                submit(f"0c000000000{n}", "error", **bad)
                assert other.poll() is None and not (work / "cleanup-child.pid").exists() and not (work / "starts.txt").exists()
            submit("0c0000000005", "done")
            pid = int((work / "cleanup-child.pid").read_text())
            assert pid != other.pid and (work / f"ready-{pid}").exists() and not (work / f"natural-{pid}").exists()
            assert subprocess.run(["pwsh", "-NoProfile", "-Command",
                f"if (Get-Process -Id {pid} -ErrorAction SilentlyContinue) {{ exit 1 }}"], timeout=10).returncode == 0
            assert other.poll() is None
        finally:
            (work / "cleanup-finish.flag").touch()
            other.wait(10)
            if (work / "cleanup-child.pid").exists():
                child = int((work / "cleanup-child.pid").read_text())
                subprocess.run(["pwsh", "-NoProfile", "-Command",
                    f"Wait-Process -Id {child} -Timeout 5 -ErrorAction SilentlyContinue"], timeout=10)
            marker.unlink(missing_ok=True)
    assert other.returncode == 0 and (work / f"natural-{other.pid}").exists()
    evidence["cases"].append(dict(case="workspace_cleanup", rejected=4, owned_exited=True, outside_survived=True))


def replay_fixture(root, work, program, receipt, send, ack, terminal, require_idle, evidence):
    # Never load the production input scripts. Only compare process creation timestamps.
    gui = root / "gui"
    gui.mkdir()
    profile = work / "sample.json"
    profile.write_text(json.dumps(dict(version=2, window=dict(process="HostWorker"),
                                       steps=[dict(kind="annotated", xRel=0.5, yRel=0.5)])))
    files = [profile, gui / "GuiReplay.ps1", gui / "GuiLocatorMath.cs", gui / "GuiTemplateMatch.cs"]
    files[1].write_text("""param($Mode, $InputFile, $WorkspaceProcess, $WorkspaceStarted, $WorkspaceHost, $WorkspaceHostStarted)
$ErrorActionPreference = 'Stop'
$parent = Get-Process -Id $WorkspaceProcess
$agent = Get-Process -Id $WorkspaceHost
if ($parent.StartTime.ToUniversalTime().Ticks -ne [long]$WorkspaceStarted -or
    $agent.StartTime.ToUniversalTime().Ticks -ne [long]$WorkspaceHostStarted) { exit 8 }
# A process handle exists before the .NET fixture enters Main. Do not signal the
# intentional failure (which stops the parent) until that exact PID has logged.
$receipt = Join-Path (Split-Path $InputFile) 'starts.txt'
$timer = [Diagnostics.Stopwatch]::StartNew()
while ($true) {
    if ($parent.HasExited -or $timer.ElapsedMilliseconds -ge 8000) { exit 9 }
    try {
        if ([IO.File]::Exists($receipt) -and [IO.File]::ReadAllText($receipt).Trim() -ceq "$WorkspaceProcess") { break }
    } catch [IO.IOException] { }
    Start-Sleep -Milliseconds 50
}
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'checked.txt'), "$WorkspaceProcess $WorkspaceHost")
if ($Mode -eq 'template') {
    [IO.File]::WriteAllText((Join-Path (Split-Path $InputFile) 'finish.flag'), 'ok')
    exit 0
}
exit 7
""")
    for component in files[2:]:
        component.write_text("// fixture")
    digest = hashlib.sha256(b"".join(hashlib.sha256(path.read_bytes()).digest() for path in files)).hexdigest().upper()
    for number, fingerprint in enumerate(("0" * 64, digest)):
        cmd = f"0f000000002{number}"
        step = dict(id="fixture", kind="gui_click", name="inert", enabled=True, delay_seconds=1,
                    locator="annotated", profile_path=str(profile), workspace_replay_digest=fingerprint)
        task = dict(task_kind="script", enabled=True, script_path=program, name="fixture parent", wait_mode="direct_process",
                    timeout_minutes=1, close_game_on_script_exit=False, subtasks=[step])
        send(type="command", id=cmd, tasks=[task, dict(task, subtasks=[])], shutdownAfterDone=False,
             enableTimeoutScreenshot=False, enableLogErrorScreenshot=False, notifyOnTaskDone=False, notifyOnAllDone=False)
        assert ack(cmd) is True
        terminal(cmd, "failed", "error", timeout=25)
        if not number:
            assert not receipt.exists() and not (gui / "checked.txt").exists()
            require_idle(cmd, "error")
        else:
            pid, _ = (gui / "checked.txt").read_text().split()
            assert receipt.read_text().splitlines() == [pid]
            assert subprocess.run(["pwsh", "-NoProfile", "-Command",
                f"if (Get-Process -Id {int(pid)} -ErrorAction SilentlyContinue) {{exit 1}}"], timeout=10).returncode == 0
    require_idle(cmd, "error")
    receipt.unlink()
    (gui / "checked.txt").unlink()
    template = work / "sample.png"
    template.write_bytes(b"fixture template")
    profile.write_text(json.dumps(dict(version=2, window=dict(process="HostWorker"),
                                       steps=[dict(kind="template", imageFile=template.name)] * 2)))
    files.insert(1, template)
    # The success fixture exits its parent immediately, after the real two-second launch confirmation.
    step.update(locator="template", delay_seconds=4, workspace_replay_digest=hashlib.sha256(
        b"".join(hashlib.sha256(path.read_bytes()).digest() for path in files)).hexdigest().upper())
    for cmd, data in [("0f0000000022", b"changed template"), ("0f0000000023", b"fixture template")]:
        template.write_bytes(data)
        send(type="command", id=cmd, tasks=[task], shutdownAfterDone=False,
             enableTimeoutScreenshot=False, enableLogErrorScreenshot=False, notifyOnTaskDone=False, notifyOnAllDone=False)
        assert ack(cmd) is True
        if data.startswith(b"changed"):
            terminal(cmd, "failed", "error")
            assert not receipt.exists()
            require_idle(cmd, "error")
        else:
            terminal(cmd, "completed", "done", timeout=25)
            assert receipt.read_text().splitlines() == [(gui / "checked.txt").read_text().split()[0]]
    evidence["cases"].append({"case": "workspace_replay", "mismatch_blocked": True,
                              "template_replacement_blocked": True, "inert_script_completed": True,
                              "creation_times": True, "failure_stops_parent_and_queue": True})


def stall_round(root, send, until, ack, evidence):
    cmd = "0f0000000051"
    def mcp(op, key="", text=""):
        rid = secrets.token_hex(8)
        send(type="mcp_call", id=rid, op=op, key=key, text=text)
        return until(lambda f: f["type"]=="mcp_reply" and f.get("id")==rid)
    assert mcp("task_stall_capabilities")["data"] == "task_stall_v1"
    lock = root / "owned.lock"
    lock.write_bytes(b"x")
    def script(name, source, order):
        path = root / (name+".py")
        path.write_text(source,encoding="utf8")
        return dict(task_kind="script",enabled=True,order=order,name=name,
                    script_path=str(path),wait_mode="direct_process",timeout_minutes=3)
    lock_code = "import msvcrt,time,pathlib\nf=open("+repr(str(lock))+",'r+b')\nmsvcrt.locking(f.fileno(),msvcrt.LK_NBLCK,1)\n"
    def mark(name):
        return "pathlib.Path("+repr(str(root/name))+").write_text('ok')\n"
    child_lock = lock_code+mark("two.ready")+"time.sleep(125)"
    second_code = ("import subprocess,sys,time\nsubprocess.Popen([sys.executable,'-c',"
                   +repr(child_lock)+"])\ntime.sleep(125)")
    tasks=[script("first","import pathlib,time\n"+mark("one.ok")+"time.sleep(3)",1),
           script("second",second_code,2),
           script("third",lock_code+mark("three.verified")+"time.sleep(3)",3)]
    send(type="command",id=cmd,tasks=tasks,stallGuards=[dict(index=2,seconds=60)],
         includeStatsRuns=True,shutdownAfterDone=False,enableTimeoutScreenshot=False,
         enableLogErrorScreenshot=False,notifyOnTaskDone=False,notifyOnAllDone=False)
    assert ack(cmd)
    until(lambda f:f["type"]=="status" and f.get("id")==cmd and f.get("progress")==2
          and f.get("elapsedSeconds",0)>=61,timeout=93)
    assert (root/"one.ok").exists() and (root/"two.ready").exists() and not (root/"three.verified").exists()
    target=mcp("task_stall_target",cmd,"2")
    state=json.loads(target["data"]); assert state["state"]=="ready" and state["index"]==2
    attempt=state["attemptId"]
    reply=mcp("task_stall_confirm",cmd,json.dumps(dict(index=2,attemptId=attempt)))
    ticket=json.loads(reply["data"])["ticket"]
    rid=secrets.token_hex(16)
    send(type="task_stall_fail",id=cmd,index=2,attemptId=attempt,requestId=rid,ticket=ticket,
         observedMs=61000,stableTiles=13)
    receipt=until(lambda f:f["type"]=="task_stall_reply" and f["requestId"]==rid)
    assert receipt["result"]=="pending" and receipt["index"]==2
    final=until(lambda f:f["type"]=="status" and f.get("id")==cmd and f.get("phase") in ("done","error","stopped"),timeout=25)
    results=[e for e in final["events"] if e["Kind"]=="task_done"]
    assert final["phase"]=="error" and [(e["Index"],e["IsAbnormal"]) for e in results]==[(1,False),(2,True),(3,False)],results
    assert "任务失败：画面卡死，已停止当前脚本" in results[1]["Message"]
    assert (root/"three.verified").exists()
    stats=until(lambda f:f["type"]=="stats" and f.get("id")==cmd)
    failures=[r for r in stats["runs"] if r.get("TaskIndex")==2]
    assert len(failures)==1 and failures[0]["StallStableTiles"]==13 and failures[0]["StallThresholdSeconds"]==60
    evidence["cases"].append({"case":"isolated_three_script_stall","results":["success","stall_failure","success"],
                              "third_verified_second_child_released_lock":True,"synthetic_visual_evidence":True})
    print("PASS actual agent: three isolated scripts, one stall failure, next script verifies exclusive lock released")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("agent", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--stall",action="store_true")
    parser.add_argument("--worker", type=Path)
    parser.add_argument("--replay", action="store_true")
    args = parser.parse_args()
    result = run(args.agent.resolve(strict=True), args.stall, args.worker, args.replay)
    with args.evidence.open("x", encoding="utf8") as f:
        json.dump(result, f, ensure_ascii=False, indent=2)
        f.write("\n")


if __name__ == "__main__":
    main()
