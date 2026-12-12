#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""P0 黄金样本自测（Python 标准库，独立于 C# / Rust 实现）。

验证内容：
  1. auth-vectors.json 的 key 与 mac 用独立 HMAC 实现重算，逐字节一致；
  2. 所有 .ndjson 是合法 UTF-8、每行一条完整 JSON、单行长度合规；
  3. 信封键名为 camelCase，command.tasks[] 内层键名为 snake_case；
  4. status 的 phase 取值属于约定集合，events 不超过 500 条；
  5. shot 的 base64 可解回 PNG，尺寸字段与 IHDR 一致。

用法：
  python tools/agent-fixtures/verify_fixtures.py [样本目录]
"""

import base64
import hashlib
import hmac
import json
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_DIR = ROOT / "tests" / "fixtures" / "agent"

ALLOWED_TYPES = {
    "challenge", "auth", "hello", "hello_ok", "hello_reject",
    "command", "ack", "status", "log", "stop", "stats", "shot", "capture_log_error",
    "ping", "pong", "bye",
}
ALLOWED_PHASES = {"idle", "running", "done", "stopped", "error"}
MAX_LINE = 1024 * 1024
MAX_SHOT_LINE = 12 * 1024 * 1024

failures = []


def check(cond, msg):
    if not cond:
        failures.append(msg)


def is_camel(name):
    return bool(name) and "_" not in name and name[0].islower()


def is_snake(name):
    return bool(name) and name == name.lower() and not name.startswith("_")


def verify_auth(fixtures):
    path = fixtures / "auth-vectors.json"
    check(path.exists(), "缺少 auth-vectors.json")
    if not path.exists():
        return

    doc = json.loads(path.read_text(encoding="utf-8"))
    key = hmac.new(
        doc["password"].encode("utf-8"),
        doc["salt"].encode("utf-8"),
        hashlib.sha256,
    ).digest()
    nonce = base64.b64decode(doc["nonce"])
    agent_nonce = base64.b64decode(doc["agentNonce"])
    mac = hmac.new(key, nonce + agent_nonce, hashlib.sha256).digest()

    check(base64.b64decode(doc["key"]) == key, "auth-vectors.key 与独立实现不一致")
    check(base64.b64decode(doc["mac"]) == mac, "auth-vectors.mac 与独立实现不一致")
    check(len(nonce) == 32, "nonce 必须是 32 字节")
    check(len(agent_nonce) == 16, "agentNonce 必须是 16 字节")
    print("  auth-vectors: key / mac 与独立实现一致")


def verify_ndjson(fixtures):
    files = sorted(fixtures.glob("*.ndjson"))
    check(len(files) > 0, "没有找到任何 .ndjson 样本")

    for path in files:
        raw = path.read_bytes()
        text = raw.decode("utf-8")
        check(text.endswith("\n"), f"{path.name}: 文件必须以换行结束")
        lines = [line for line in text.split("\n") if line]

        for idx, line in enumerate(lines, 1):
            limit = MAX_SHOT_LINE if '"type":"shot"' in line else MAX_LINE
            check(len(line.encode("utf-8")) <= limit, f"{path.name}:{idx}: 超过单行上限 {limit}")
            try:
                msg = json.loads(line)
            except json.JSONDecodeError as exc:
                failures.append(f"{path.name}:{idx}: JSON 非法 ({exc})")
                continue

            check(isinstance(msg.get("type"), str), f"{path.name}:{idx}: 缺 type")
            check(msg.get("type") in ALLOWED_TYPES, f"{path.name}:{idx}: 未知 type={msg.get('type')}")

            for name in msg:
                check(is_camel(name), f"{path.name}:{idx}: 信封键名不是 camelCase: {name}")

            if msg.get("type") == "command":
                tasks = msg.get("tasks", [])
                for task in tasks:
                    for name in task:
                        check(is_snake(name), f"{path.name}:{idx}: tasks 键名不是 snake_case: {name}")

            if msg.get("type") == "status":
                check(msg.get("phase") in ALLOWED_PHASES, f"{path.name}:{idx}: phase 非法")
                check(len(msg.get("events", [])) <= 500, f"{path.name}:{idx}: events 超过 500")

            if "enableModelLogErrorScreenshot" in msg:
                check(msg.get("type") == "command" and msg["enableModelLogErrorScreenshot"] is True
                      and not msg.get("enableLogErrorScreenshot", False),
                      f"{path.name}:{idx}: 模型报错截图指令应关闭原始报错截图")

            if "captureTail" in msg:
                token = msg["captureTail"]
                check(msg.get("type") == "log" and type(token) is int and 0 < token < 2**64,
                      f"{path.name}:{idx}: captureTail 非法")

            if "rawCaptureId" in msg:
                parts = str(msg["rawCaptureId"]).split("_")
                check(msg.get("type") == "log" and "captureTail" not in msg and len(parts) == 2
                      and parts[0].isdigit() and bool(parts[1])
                      and all(ch in "0123456789abcdef" for ch in parts[1]),
                      f"{path.name}:{idx}: rawCaptureId 非法")

            if msg.get("type") == "capture_log_error":
                token = msg.get("tailToken")
                capture_id = msg.get("captureId", "")
                check(type(token) is int and 0 < token < 2**64, f"{path.name}:{idx}: tailToken 非法")
                check(len(capture_id) == 12 and all(ch in "0123456789abcdefABCDEF" for ch in capture_id),
                      f"{path.name}:{idx}: captureId 非法")

            if msg.get("type") == "shot":
                data = base64.b64decode(msg["data"])
                check(data[:8] == b"\x89PNG\r\n\x1a\n", f"{path.name}:{idx}: data 不是 PNG")
                if len(data) >= 24:
                    width, height = struct.unpack(">II", data[16:24])
                    check(width == msg["width"], f"{path.name}:{idx}: width 与 IHDR 不一致")
                    check(height == msg["height"], f"{path.name}:{idx}: height 与 IHDR 不一致")

        print(f"  {path.name}: {len(lines)} 行，键名与边界检查通过")


def main():
    fixtures = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else DEFAULT_DIR
    print(f"样本目录：{fixtures}")
    verify_auth(fixtures)
    verify_ndjson(fixtures)

    if failures:
        print("\n失败项：")
        for item in failures:
            print(f"  - {item}")
        return 1

    print("\n全部通过。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
