"""Windows CI integration test of the shipped binaries in a disposable data root."""
from datetime import datetime, timedelta
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import time
import uuid

if os.getenv("GITHUB_ACTIONS") != "true" or sys.platform != "win32":
    raise SystemExit("This test is for Windows Actions only")

package, worker = map(lambda p: Path(p).resolve(), sys.argv[1:])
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


def boot(allow=True):
    global process
    process = subprocess.Popen(command + (["--allow-local"] if allow else []), stdout=subprocess.PIPE, encoding="utf-8")
    line = process.stdout.readline().strip()
    print(line, flush=True)
    assert line.startswith("ready pid="), (line, process.poll())


def call(method, error=None, epoch=None, **fields):
    if "Operation" in fields:
        fields["Operation"] = str(uuid.UUID(fields["Operation"]))
    payload = json.dumps(dict(Method=method, **fields)) + "\n"
    result = subprocess.run([str(client), workspace, "request"] + ([epoch] if epoch else []),
                            input=payload, encoding="utf-8", stdout=subprocess.PIPE, timeout=18)
    assert result.returncode == (3 if error else 0), (method, result.returncode, result.stdout[:700])
    reply = json.loads(result.stdout)
    assert (reply["Error"] or {}).get("Code") == error, (method, reply)
    return reply


def write(method, revision=0, op=None, **fields):
    return call(method, Operation=op or uuid.uuid4().hex, Revision=revision, **fields)


def until(read, ok, seconds=12):
    end = time.monotonic() + seconds
    while True:
        value = read()
        if ok(value):
            return value
        assert time.monotonic() < end, value
        time.sleep(.15)


def count():
    return len(starts.read_text().splitlines()) if starts.exists() else 0


def close():
    call("prepare-shutdown")
    call("shutdown")
    assert process.wait(10) == 0


try:
    boot(False)
    initial = call("snapshot")["Snapshot"]
    epoch = initial["Position"]["Epoch"]
    assert initial["Revision"] == 0 and initial["Active"] is None
    # An exact copy with the wrong image path cannot borrow the real client's privilege.
    alternate = package / "foreign"
    shutil.copytree(client.parent, alternate)
    try:
        assert subprocess.run([str(alternate / client.name), workspace, "snapshot"], timeout=15).returncode == 5
    finally:
        shutil.rmtree(alternate)
    assert call("snapshot")["Snapshot"] == initial
    assert subprocess.run(command, timeout=10).returncode == 4
    call("not-a-method", error="unsupported")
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
    write("settings", Enabled=False)
    write("settings", 1, Enabled=True)
    print("PASS handshake, exclusive owner, local authorization, revisions, settings and V2 edits", flush=True)
    close()
    boot()
    call("snapshot", epoch=epoch, error="resync")
    try:
        (scripts / "HostWorker.exe").rename(scripts / "replaced.exe")
    except PermissionError:
        pass
    else:
        raise AssertionError("authorized program was replaceable")
    call("changes", After={"Epoch": call("snapshot")["Position"]["Epoch"], "Sequence": 999}, error="resync")
    op = uuid.uuid4().hex
    running = write("start", 3, op=op, Target=slot)["Run"]
    until(count, lambda n: n == 1)
    assert call("snapshot")["Snapshot"]["Active"] == running
    assert write("start", 3, op=op, Target=slot)["Run"] == running
    call("prepare-shutdown", error="busy")
    call("stop", Target="old", error="stale")
    finish.touch()
    done = until(lambda: call("operation", Operation=op)["Run"], lambda r: r["State"] == "completed")
    assert done["Batch"] == running["Batch"] and done["ExitCode"] == 0 and count() == 1
    notices = call("notices")["Notices"]
    assert len(notices) == 1
    write("read-notice", Target=notices[0]["Id"])
    close()
    boot()
    assert call("snapshot")["Snapshot"]["Unread"] == 0
    assert write("start", 3, op=op, Target=slot)["Run"] == done and count() == 1
    finish.unlink()
    second = write("start", 3, Target=slot)["Run"]
    until(count, lambda n: n == 2)
    call("stop", Target=running["Batch"], error="stale")
    call("stop", Target=second["Batch"])
    until(lambda: call("history")["History"][0], lambda r: r["State"] == "stopped")
    print("PASS real process, disconnect, persisted deduplication, history, notices and batch-scoped stop", flush=True)
    finish.touch()
    now = datetime.now()
    due = now.replace(second=0, microsecond=0) + timedelta(minutes=1 if now.second < 55 else 2)
    timed = write("save-slot", 3, Name=task, Time=due.strftime("%H:%M"))["ObjectId"]
    write("automatic", 4, Enabled=True)
    until(count, lambda n: n == 3, 80)  # No client is connected while the timer fires.
    result = until(lambda: call("history")["History"][0], lambda r: r["State"] == "completed")
    assert result["Slot"] == timed and result["Claim"]
    close()
    doc = json.loads((root / "daily_orchestration.v2.json").read_text(encoding="utf-8-sig"))
    assert len(doc["Runs"]) == 3 and len({r["Token"] for r in doc["Runs"]}) == 3
    print("PASS headless real clock, starts=3 results=3 claims=3", flush=True)
    ledger = root / "operations" / (op + ".json")
    pending = json.loads(ledger.read_text())
    pending["State"] = "running"
    ledger.write_text(json.dumps(pending))
    boot()
    unresolved = call("operation", Operation=op, error="uncertain")["Run"]
    assert unresolved["State"] == "uncertain" and unresolved["ExitCode"] is None
    assert call("history")["History"][-1] == unresolved
    assert uuid.UUID(call("snapshot")["Snapshot"]["Unresolved"]).hex == op
    write("start", 5, Target=slot, error="busy")
    call("acknowledge-interruption", Operation=op, Target="other", Enabled=True, error="invalid")
    call("acknowledge-interruption", Operation=op, Target=running["Batch"], error="invalid")
    for _ in range(2):
        assert call("acknowledge-interruption", Operation=op, Target=running["Batch"], Enabled=True)["Run"]["State"] == "acknowledged"
    close()
    boot()
    assert call("snapshot")["Snapshot"]["Maintenance"]
    write("start", 5, Target=slot, error="busy")
    call("resume")
    write("start", 3, op=op, Target=slot, error="interrupted")
    assert count() == 3
    close()
    print("PASS unresolved journal blocks relaunch; backend integration complete", flush=True)
finally:
    if process and process.poll() is None:
        process.kill()
        process.wait(10)
    if root.resolve() == base.resolve() / workspace and root.parent == base:
        shutil.rmtree(root)
