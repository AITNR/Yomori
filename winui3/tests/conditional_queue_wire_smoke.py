"""Run the compiled Rust process on ephemeral loopback with a new synthetic identity.

Only fixed wait tasks. Never uses production keys, accounts, ports, game scripts or input.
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
import socket
import subprocess
import tempfile
import threading
import time
from pathlib import Path


def run(exe):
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
        server.bind(("127.0.0.1", 0))
        server.listen(1)
        server.settimeout(8)
        port = server.getsockname()[1]
        with subprocess.Popen([str(exe), "--agent", f"--connect:127.0.0.1:{port}"],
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
                with conn:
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

                    def terminal(id_, outcome, phase):
                        frame = until(lambda m: m["type"] == "status" and m["id"] == id_
                                      and m["phase"] in ("done", "error", "stopped"))
                        assert frame["terminalOutcome"] == outcome and frame["phase"] == phase
                        assert any(e["Kind"] == "finished" for e in frame["events"])
                        evidence["cases"].append({"case": outcome, "phase": phase, "finished_on_same_frame": True})

                    command("0f0000000001", 8)
                    assert ack("0f0000000001") is True
                    command("0f0000000002", 1)
                    assert ack("0f0000000002") is False
                    send(type="stop", id="0f0000000001", emergency=False)
                    terminal("0f0000000001", "cancelled", "stopped")
                    time.sleep(.3)
                    command("0f0000000003", 1)
                    assert ack("0f0000000003") is True
                    terminal("0f0000000003", "completed", "done")
                    assert not any(m["type"] == "status" and m["id"] == "0f0000000002" for m in history)
                    evidence["cases"].append({"case": "busy_rejection", "ack": False, "runner_frames": 0})
                    time.sleep(.3)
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
                        threading.Thread(target=reader, args=(conn, received), daemon=True).start()
                        hello = handshake()
                        assert not hello.get("activeCommandId")
                        assert (hello["lastCommandId"], hello["lastPhase"]) == ("0f0000000004", "stopped")
                        evidence["cases"].append({"case": "active_reconnect_stop", "active_id_matched": True,
                                                  "historic_id_distinct": True, "agent_stopped": True,
                                                  "controller_receipt_verified": False})
            finally:
                if proc.poll() is None:
                    proc.terminate()
    return evidence


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("agent", type=Path)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    result = run(args.agent.resolve(strict=True))
    with args.evidence.open("x", encoding="utf8") as f:
        json.dump(result, f, ensure_ascii=False, indent=2)
        f.write("\n")


if __name__ == "__main__":
    main()
