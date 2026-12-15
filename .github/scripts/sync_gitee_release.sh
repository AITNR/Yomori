#!/usr/bin/env bash
# 把一份 GitHub Release（标题、说明、附件）同步到 Gitee。
#
# 由 .github/workflows/release.yml 与 ci.yml 调用，凭据只从 GITEE_TOKEN 读取。
# 任何 Gitee 侧失败都只记录 warning，不改变 GitHub 发布的结果。
set -uo pipefail

API="${GITEE_API:-https://gitee.com/api/v5}"
REPO="${GITEE_REPO:-AITNR/Yomori}"
TOKEN="${GITEE_TOKEN:-}"
TAG="${TAG:?TAG 不能为空}"
TITLE="${TITLE:?TITLE 不能为空}"
BODY_FILE="${BODY_FILE:-}"
PRERELEASE="${PRERELEASE:-false}"
RECREATE="${RECREATE:-false}"
TARGET_COMMITISH="${TARGET_COMMITISH:-}"

warn() {
  echo "::warning::$*"
  echo "> ⚠️ $*" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
}

if [ -z "$TOKEN" ]; then
  warn "未配置 GITEE_TOKEN，跳过 Gitee 同步"
  exit 0
fi

if ! command -v curl >/dev/null 2>&1 || ! command -v python3 >/dev/null 2>&1; then
  warn "缺少 curl 或 python3，跳过 Gitee 同步"
  exit 0
fi

BODY=""
if [ -n "$BODY_FILE" ] && [ -f "$BODY_FILE" ]; then
  BODY="$(cat "$BODY_FILE")"
fi

# 统一用 python3 处理 JSON 与表单，避免 jq / 引号转义问题。
if ! API_URL="$API" REPO="$REPO" TOKEN="$TOKEN" TAG="$TAG" TITLE="$TITLE" \
  BODY="$BODY" PRERELEASE="$PRERELEASE" RECREATE="$RECREATE" \
  TARGET_COMMITISH="$TARGET_COMMITISH" \
  ASSETS="${ASSETS:-}" python3 <<'PY'
import json
import os
import subprocess
import sys
import time
import urllib.parse

api = os.environ["API_URL"].rstrip("/")
repo = os.environ["REPO"]
token = os.environ["TOKEN"]
tag = os.environ["TAG"]
title = os.environ["TITLE"]
body = os.environ["BODY"]
prerelease = os.environ["PRERELEASE"].lower() == "true"
recreate = os.environ["RECREATE"].lower() == "true"
target_commitish = os.environ.get("TARGET_COMMITISH", "")
assets = [p for p in os.environ.get("ASSETS", "").split() if p]

warnings = []


def warn(msg):
    print(f"::warning::{msg}", flush=True)
    warnings.append(msg)


def curl(*args, timeout=120):
    return subprocess.run(
        ["curl", "-sS", "--connect-timeout", "30", "--max-time", str(timeout),
         "-w", "\n%{http_code}", *args],
        capture_output=True,
        text=True,
    )


def api_call(method, path, form=None, retries=2):
    url = f"{api}/repos/{repo}{path}"
    for attempt in range(retries + 1):
        args = ["-X", method, "-H", f"Authorization: token {token}"]
        if form:
            for key, value in form.items():
                args += ["--data-urlencode", f"{key}={value}"]
        proc = curl(*args, url, timeout=300)
        if proc.returncode != 0:
            if attempt < retries:
                time.sleep(5)
                continue
            return None, f"curl 失败：{proc.stderr.strip()}"
        raw = proc.stdout
        idx = raw.rfind("\n")
        code = raw[idx + 1 :].strip() if idx >= 0 else ""
        payload = raw[:idx] if idx >= 0 else raw
        if code.startswith("2"):
            try:
                return json.loads(payload), None
            except json.JSONDecodeError:
                return {}, None
        if code in ("429", "500", "502", "503", "504") and attempt < retries:
            time.sleep(5)
            continue
        return None, f"{method} {path} -> HTTP {code}: {payload[:500]}"
    return None, f"{method} {path} 重试耗尽"


def find_release():
    data, err = api_call("GET", f"/releases/tags/{urllib.parse.quote(tag, safe='')}")
    if err is None and isinstance(data, dict) and data.get("id"):
        return data
    return None


existing = find_release()
if existing and recreate:
    deleted, err = api_call("DELETE", f"/releases/{existing['id']}")
    if err:
        warn(f"删除旧 Gitee Release（{tag}）失败：{err}")
    else:
        existing = None

if existing:
    release = existing
    print(f"Gitee Release 已存在（{tag}），复用 id={release['id']}", flush=True)
else:
    form = {
        "access_token": token,
        "tag_name": tag,
        "name": title,
        "body": body,
        "prerelease": "true" if prerelease else "false",
    }
    if target_commitish:
        form["target_commitish"] = target_commitish
    release, err = api_call("POST", "/releases", form)
    if err:
        warn(f"创建 Gitee Release（{tag}）失败：{err}")
        sys.exit(0)
    print(f"已创建 Gitee Release（{tag}）id={release.get('id')}", flush=True)

release_id = release.get("id")
attached = {a.get("name") for a in (release.get("assets") or [])}
if not release_id:
    warn(f"Gitee Release（{tag}）没有返回 id，跳过附件上传")
    sys.exit(0)

for asset in assets:
    name = os.path.basename(asset)
    if name in attached:
        print(f"附件已存在，跳过：{name}", flush=True)
        continue
    url = f"{api}/repos/{repo}/releases/{release_id}/attach_files"
    args = [
        "-X", "POST",
        "-H", f"Authorization: token {token}",
        "-F", f"file=@{asset}",
    ]
    proc = curl(*args, url, timeout=900)
    raw = proc.stdout
    idx = raw.rfind("\n")
    code = raw[idx + 1 :].strip() if idx >= 0 else ""
    if proc.returncode != 0 or not code.startswith("2"):
        warn(f"上传附件 {name} 到 Gitee 失败（HTTP {code}）：{raw[:300]}")
    else:
        print(f"已上传附件：{name}", flush=True)

summary = os.environ.get("GITHUB_STEP_SUMMARY")
if summary:
    with open(summary, "a", encoding="utf-8") as fh:
        fh.write(f"\n### Gitee 同步：{tag}\n\n")
        if warnings:
            for item in warnings:
                fh.write(f"- ⚠️ {item}\n")
        else:
            fh.write("- 已创建/更新 Release 并上传附件\n")
PY
then
  echo "::warning::Gitee 同步脚本执行失败，详见上方日志"
fi

exit 0
