"""Exercise authorized task controls through the production Chromium page.

This is deliberately separate from the read-only and installability checks.
It launches the same WebApiChecks TestServer relay, loads the selected
production dist in Chromium, completes real cookie-backed pairing and drives
all task controls in the original page. Separate same-origin HTTP probes then
check duplicate and stale submissions against the same routes. Pairing grants
are issued through PairingSessionStore.GrantTasks. The Host remains the
counting TaskHostFixture and no device, listener or real task is touched.

Examples from the repository root:
    py -3.13 -B winui3/tests/check_remote_web_tasks_integration.py --dist web/remote-client/dist

The default dist is web/remote-client/dist. A build archive can be selected
without modifying that checkout.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import traceback
from pathlib import Path
from uuid import uuid4


def arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--dist",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "web/remote-client/dist",
        help="production Vite dist or an isolated build archive",
    )
    return parser.parse_args()


ARGS = arguments()
os.environ["YOMORI_WEB_DIST"] = str(ARGS.dist.resolve())
os.environ["YOMORI_BROWSER_TASK_RELAY"] = "1"

# Keep the HTTP relay, CSP/static checks, Chromium arguments and diagnostics
# identical to the established integration test. Only the browser scenario and
# the relay command vocabulary are task-specific here.
from check_remote_web_integration import (  # noqa: E402
    API,
    BROWSER_ARGS,
    Relay,
    check,
    check_denied,
    check_shell,
    check_storage,
    diagnostic,
    expect,
    sync_playwright,
)


EPOCH = "ad120001-0000-4000-8000-000000000001"
SLOT = "slot-a"
CHANNEL = "channel-a"
DAY = "2027-01-02"
PROFILE = "profile-1"


def pair_task(page, relay: Relay) -> None:
    page.locator("#device-name").fill("Browser task check")
    page.locator("#pair-code").fill(relay.call("issue")["code"])
    page.get_by_test_id("pair-form").locator('button[type="submit"]').click()
    expect(page.get_by_test_id("pending")).to_be_visible()
    check(
        page.get_by_test_id("confirmation").inner_text().strip()
        == relay.call("pending")["confirmation"],
        "task pairing confirmation mismatch",
    )


def browser_request(page, path: str, body: dict | None = None) -> tuple[int, object | None]:
    result = page.evaluate(
        """async ({ path, body }) => {
            const response = await fetch('/api/v1/' + path, {
                credentials: 'include',
                cache: 'no-store',
                method: body === null ? 'GET' : 'POST',
                headers: body === null ? { Accept: 'application/json' } : {
                    Accept: 'application/json',
                    'Content-Type': 'application/json',
                    'X-Yomori-CSRF': '1'
                },
                body: body === null ? undefined : JSON.stringify(body)
            });
            const text = await response.text();
            let parsed = null;
            try { parsed = text ? JSON.parse(text) : null; } catch { parsed = null; }
            return { status: response.status, body: parsed };
        }""",
        {"path": path, "body": body},
    )
    return result["status"], result["body"]


def get_json(page, path: str, status: int = 200) -> dict:
    actual, body = browser_request(page, path)
    check(actual == status and isinstance(body, dict), f"GET {path.split('/')[0]} returned {actual}")
    return body


def post_json(page, path: str, body: dict, status: int = 200) -> dict:
    actual, result = browser_request(page, path, body)
    check(actual == status and isinstance(result, dict), f"POST {path.split('/')[0]} returned {actual}")
    return result


def versioned_permissions(page: object) -> dict:
    permissions = get_json(page, "permissions")
    check(
        isinstance(permissions.get("generation"), str)
        and permissions.get("epoch") == EPOCH
        and permissions.get("todayKey") == DAY
        and permissions.get("profileVersion") == PROFILE
        and isinstance(permissions.get("revision"), int),
        "task permissions did not bind the live epoch, day or profile",
    )
    return permissions


def start_input(permissions: dict, intent: str) -> dict:
    return {
        "generation": permissions["generation"],
        "intent": intent,
        "epoch": EPOCH,
        "todayKey": DAY,
        "revision": permissions["revision"],
        "profileVersion": PROFILE,
        "slot": SLOT,
        "channel": CHANNEL,
    }


def confirm_input(ticket: dict) -> dict:
    return {
        "generation": ticket["generation"],
        "intent": ticket["intent"],
        "epoch": EPOCH,
        "confirmation": ticket["confirmation"],
    }


def exercise_controls(page, relay: Relay) -> tuple[dict, list[dict]]:
    """Only operate the open production page. Capture HTTP replies, never supply them."""
    begin = len(relay.requests)
    check(not any(method == "POST" and path != API + "pairing/exchange" for method, path, _ in relay.requests),
          "unexpected write before initial read-only state")
    expected = []
    stale = []
    today = page.get_by_test_id("today")
    rights = page.get_by_label("连接状态与设备权限")
    status = page.get_by_role("status")
    dialog = page.get_by_role("dialog")

    def button(name, root=page):
        return root.get_by_role("button", name=name, exact=True)

    def row(index, name):
        return today.get_by_role("group", name=f"第 {index} 项 {name}", exact=True)

    start = button("预检启动本队列")
    query = button("回查原操作")
    undo = button("撤销上一步编排")

    def click(control, path, fields=None):
        method = "GET" if fields is None else "POST"
        with page.expect_response(relay.origin + API + path) as event:
            control.click()
        response = event.value
        check(response.status == 200 and response.request.method == method, "unexpected task HTTP result")
        if fields is not None:
            sent = response.request.post_data_json
            check(all(sent.get(k) == v for k, v in fields.items()), "page changed the task target or intent")
        expected.append((method, API + path, 200))
        return response.json()

    def grant(scope):
        # Observe the open page's own poll. Receiving the grant must not require a reload.
        with page.expect_response(relay.origin + API + "permissions", timeout=12000) as event:
            check(relay.call("grant-tasks", scope=scope)["granted"], "task grant failed")
        permissions = event.value.json()
        controls = permissions["control"]
        check(event.value.status == 200 and permissions.get("generation")
              and len(permissions["arrangement"]) == int(scope in ("all", "edit"))
              and len(controls) == int(scope != "edit") and all(
                  item["channel"] == CHANNEL and item["slot"] == SLOT
                  and item["start"] == item["preflight"] == (scope in ("all", "start", "expiring"))
                  and item["stop"] == (scope in ("all", "stop")) for item in controls),
              "page did not receive the independent grant")

    def readonly():
        expect(rights).to_contain_text("已连接 · 仅查看", timeout=12000)
        expect(today).to_contain_text("浏览器任务")
        expect(today.get_by_role("button")).to_have_count(0)
        expect(today.locator('[role="group"]')).to_have_count(0)
        expect(dialog).to_have_count(0)

    relay.stage = "default read-only page"
    button("今日安排").click()
    readonly()
    initial = relay.call("state")
    check(not any(initial[key] for key in ("Starts", "Stops", "Edits", "Probes")), "read-only page touched task Host")
    check(relay.call("enable-host")["enabled"], "Host opt-in failed")
    print("PASS read-only | Host probes=0 writes=0")

    relay.stage = "edit-only grant, move, toggle and two undos"
    grant("edit")
    expect(rights).to_contain_text("已连接 · 已授权", timeout=12000)
    expect(start).to_have_count(0)
    first = row(1, "浏览器任务")
    moved = row(2, "浏览器任务")
    expect(button("下移", row(2, "相邻任务"))).to_have_count(0)
    expect(button("上移", row(5, "第二任务"))).to_have_count(0)
    expect(button("启用", row(5, "第二任务"))).to_be_enabled()

    def edit(control, action, *, lost=False, **fields):
        before = relay.call("state")
        reply = click(control, "arrangement", dict(action=action, channel=CHANNEL, slot=SLOT,
                                                 revision=before["Revision"], scope="daily", **fields))
        check(reply["state"] == ("unknown" if lost else "applied"), "wrong arrangement receipt")
        message = "已撤销上一步编排。" if action == "undo" else "已更新今日安排。"
        expect(status).to_contain_text("编排结果待核实" if lost else message)
        after = relay.call("state")
        check(after["Edits"] == before["Edits"] + 1 and after["Revision"] == before["Revision"] + 1,
              "edit did not apply exactly once")
        return reply["operation"]

    move = edit(button("下移", first), "move", index=0, destination=1, taskId="t1")
    expect(button("启用", row(1, "相邻任务"))).to_be_enabled()
    toggle = edit(button("停用", moved), "toggle", index=1, taskId="t1", enabled=False)
    expect(button("启用", moved)).to_be_enabled()
    edit(undo, "undo", original=toggle)
    expect(button("停用", moved)).to_be_enabled()
    edit(undo, "undo", original=move)
    expect(button("停用", first)).to_be_enabled()
    expect(button("启用", row(2, "相邻任务"))).to_be_enabled()
    expect(undo).to_have_count(0)

    relay.stage = "lost edit reply, refresh without replay"
    relay.call("lose-edit-reply")
    edit(button("停用", first), "toggle", lost=True, index=0, taskId="t1", enabled=False)
    expect(button("启用", first)).to_be_enabled()
    expect(undo).to_have_count(0)
    edit(button("启用", first), "toggle", index=0, taskId="t1", enabled=True)
    expect(button("停用", first)).to_be_enabled()
    print("PASS edit-only | move toggle undo undo lost-toggle restore | Host edits=", relay.call("state")["Edits"])

    def prepare_start():
        expect(start).to_be_enabled(timeout=12000)
        before = relay.call("state")
        ticket = click(start, "preflight", dict(slot=SLOT, channel=CHANNEL, revision=before["Revision"],
                                                 todayKey=DAY, profileVersion=PROFILE, epoch=EPOCH))
        expect(dialog).to_contain_text("核对本次启动队列")
        expect(dialog).to_contain_text(CHANNEL)
        expect(dialog.get_by_role("listitem")).to_have_text(["浏览器任务", "等待 10 秒"])
        checked = relay.call("state")
        check(checked["Starts"] == before["Starts"] and checked["StartChecks"] == before["StartChecks"] + 1,
              "preflight dispatched or skipped the Host check")
        return ticket

    def reconcile(ticket, outcome):
        reply = click(query, "operations/" + ticket["operation"])
        check(reply["operation"] == ticket["operation"] and reply["state"] == outcome,
              "query did not reconcile the original operation")
        expect(query).to_have_count(0)
        return reply

    def run_once(lost):
        relay.stage = "lost start reply and original operation query" if lost else "start-only preflight and confirm"
        before = relay.call("state")
        ticket = prepare_start()
        if lost:
            relay.call("lose-start-reply")
        receipt = click(button("确认启动", dialog), "starts", confirm_input(ticket))
        check(receipt["operation"] == ticket["operation"], "start changed operation")
        if lost:
            check(receipt["state"] == "unknown", "lost start treated as success")
            expect(status).to_contain_text("结果待核实，请查询原操作。不会自动重发。")
            receipt = reconcile(ticket, "running")
        expect(status).to_contain_text("批次已启动。")
        running = relay.call("state")
        batch = running["batch"]
        check(batch != before["batch"] and receipt["batch"] == batch and running["Starts"] == before["Starts"] + 1
              and running["StartChecks"] == before["StartChecks"] + 2
              and running["OperationReads"] == before["OperationReads"] + int(lost),
              "start recheck, dispatch or lookup count mismatch")
        button("总览").click()
        expect(page.locator("button.channel-running")).to_have_count(1)
        page.locator("button.channel-running").click()
        drawer = page.get_by_role("dialog", name="通道详情")
        expect(drawer).to_be_visible()
        stop = button("预检停止本通道", drawer)
        if not lost:
            expect(stop).to_have_count(0)
            grant("stop")
        relay.stage = "lost stop reply and original channel query" if lost else "stop-only original channel"
        path = f"runs/{batch}/channels/id-{CHANNEL}/stop"
        halt = click(stop, path + "/preflight", dict(epoch=EPOCH))
        expect(dialog).to_contain_text(batch)
        expect(dialog).to_contain_text(CHANNEL)
        checked = relay.call("state")
        check(halt["batch"] == batch and halt["channel"] == CHANNEL and checked["Stops"] == before["Stops"]
              and checked["StopChecks"] == before["StopChecks"] + 1, "stop preflight changed target or dispatched")
        if lost:
            relay.call("lose-stop-reply")
        result = click(button("确认停止本通道", dialog), path, confirm_input(halt))
        check(result["operation"] == halt["operation"] and result["state"] == ("unknown" if lost else "stopRequested"),
              "wrong stop receipt")
        expect(status).to_contain_text("结果待核实" if lost else "已请求停止，等待该通道结束。")
        check(reconcile(halt, "stopped")["batch"] == batch, "stop query switched batch")
        expect(status).to_contain_text("任务已停止。")
        stopped = relay.call("state")
        check(stopped["Stops"] == before["Stops"] + 1 and stopped["StopChecks"] == before["StopChecks"] + 2
              and stopped["ChannelReads"] == before["ChannelReads"] + 1 and stopped["stoppedBatch"] == batch
              and stopped["stoppedChannel"] == CHANNEL, "stop recheck, dispatch, target or lookup mismatch")
        button("今日安排").click()
        expect(today).to_be_visible()
        print("PASS", "lost replies" if lost else "start-only then stop-only", "| Host starts=", stopped["Starts"],
              "stops=", stopped["Stops"], "operation reads=", stopped["OperationReads"], "channel reads=", stopped["ChannelReads"])

    grant("start")
    expect(start).to_be_enabled(timeout=12000)
    expect(today.locator('[role="group"]')).to_have_count(0)
    expect(undo).to_have_count(0)
    run_once(False)
    expect(start).to_have_count(0)
    expect(today.locator('[role="group"]')).to_have_count(0)

    # Short real grants bound both the production ticket and the page's timer.
    for scope in ("expiring", "start"):
        relay.stage = "pending confirmation " + ("expiry" if scope == "expiring" else "revocation")
        grant(scope)
        stale.append(prepare_start())
        if scope == "start":
            check(relay.call("revoke-tasks")["revoked"], "pending grant revocation failed")
        readonly()
        check(relay.call("state")["Starts"] == 1, "stale confirmation reached the Host")
        print("PASS", relay.stage, "| dialog closed, read access retained")

    grant("all")
    run_once(True)
    actual = [(method, path, code) for method, path, code in relay.requests[begin:]
              if method == "POST" or path.startswith(API + "operations/")]
    check(actual == expected, "unexpected task request, replay or missing lookup")
    check(all(code == 200 for method, path, code in relay.requests[begin:] if path in (API + "permissions", API + "overview")),
          "page lost authorized reads during the task flow")
    check(sum(path == "/" for _, path, _ in relay.requests) == 1, "production page was reloaded")
    state = relay.call("state")
    # Only fixed route labels and counts leave the test. Paths contain operation and batch identifiers.
    requests = relay.requests[begin:]
    print("PASS same-page HTTP | POST=", sum(method == "POST" for method, _, _ in actual),
          "GET operations=", sum(method == "GET" for method, _, _ in actual),
          "permissions=", requests.count(("GET", API + "permissions", 200)),
          "overview=", requests.count(("GET", API + "overview", 200)), "Host edits=", state["Edits"],
          "start checks=", state["StartChecks"], "stop checks=", state["StopChecks"])
    return state, stale


def task_scenario(browser, relay: Relay) -> None:
    # The page requires navigator.onLine for writes. Route every request and
    # WebSocket to TestServer, with DNS and background networking still blocked.
    context = browser.new_context(locale="zh-CN", service_workers="block")
    context.route("**/*", relay.forward)
    context.route_web_socket("**/*", relay.subscribe)
    page = relay.page = context.new_page()
    page.on("pageerror", lambda _: relay.errors.append("uncaught page error"))
    page.set_default_timeout(9000)
    test_id = page.get_by_test_id
    try:
        relay.stage = "production page and pending task pairing"
        page.goto(relay.origin + "/")
        expect(test_id("pair-form")).to_be_visible()
        check_shell(page, relay)
        pair_task(page, relay)

        relay.stage = "approved read session and trusted Host opt-in"
        approved = relay.call("approve")
        expect(test_id("overview")).to_be_visible(timeout=12000)
        cookie = relay.cookie()
        check(int(cookie["expires"]) == approved["expires"], "task session cookie was not renewed")
        for _ in range(100):
            if relay.socket or relay.errors:
                break
            page.wait_for_timeout(20)
        check(relay.socket and not relay.errors, "task WebSocket upgrade failed")
        first = relay.call("connect", url=relay.socket.url, origin=page.evaluate("location.origin"),
                           cookie=cookie["name"] + "=" + cookie["value"])
        with page.expect_response(relay.origin + API + "permissions") as initial_rights:
            relay.deliver(first, 1)
        check(initial_rights.value.status == 200 and initial_rights.value.json().get("generation") is None,
              "approved session did not start read-only")
        expect(page.get_by_label("连接状态与设备权限")).to_contain_text("已连接 · 仅查看")
        ui, stale = exercise_controls(page, relay)
        second = page.get_by_role("group", name="第 5 项 第二任务", exact=True)

        # Separate contract probes are deliberately excluded from the UI request ledger.
        relay.stage = "expired and revoked UI confirmations after reapproval"
        for ticket in stale:
            actual, _ = browser_request(page, "starts", confirm_input(ticket))
            check(actual == 403, "old UI confirmation survived a new grant")
        current = relay.call("state")
        check(current["Starts"] == ui["Starts"] and current["StartChecks"] == ui["StartChecks"],
              "old confirmation reached the Host after reapproval")
        print("PASS expired and revoked UI tickets after reapproval | HTTP 403 x2, no preflight or start")

        relay.stage = "unknown start result and duplicate confirmation"
        permissions = versioned_permissions(page)
        relay.call("lose-start-reply")
        unknown_request = start_input(permissions, str(uuid4()))
        ticket = post_json(page, "preflight", unknown_request)
        first_unknown = post_json(page, "starts", confirm_input(ticket))
        duplicate_unknown = post_json(page, "starts", confirm_input(ticket))
        check(
            first_unknown == duplicate_unknown
            and first_unknown.get("state") == "unknown"
            and relay.call("state")["Starts"] == ui["Starts"] + 1,
            "unknown start result was replayed or changed by duplicate confirmation",
        )
        reconciled = get_json(page, "operations/" + ticket["operation"])
        check(reconciled.get("state") == "running" and relay.call("state")["Starts"] == ui["Starts"] + 1,
              "operation lookup did not reconcile the original start without a replay")

        relay.stage = "single-channel stop and duplicate stop confirmation"
        batch = relay.call("state")["batch"]
        stop_base = f"runs/{batch}/channels/id-{CHANNEL}/stop"
        stop_intent = {"generation": permissions["generation"], "intent": str(uuid4()), "epoch": EPOCH}
        stop_ticket = post_json(page, stop_base + "/preflight", stop_intent)
        stop_body = confirm_input(stop_ticket)
        stop_reply = post_json(page, stop_base, stop_body)
        stop_duplicate = post_json(page, stop_base, stop_body)
        check(
            stop_reply == stop_duplicate
            and stop_reply.get("state") == "stopRequested"
            and relay.call("state")["Stops"] == ui["Stops"] + 1,
            "single-channel stop was not idempotent",
        )
        stopped = get_json(page, "operations/" + stop_ticket["operation"])
        check(stopped.get("state") == "stopped", "single-channel stop operation did not settle")

        relay.stage = "arrangement apply, undo, conflict and unknown result"
        permissions = versioned_permissions(page)
        toggle = {
            "generation": permissions["generation"],
            "intent": str(uuid4()),
            "epoch": EPOCH,
            "todayKey": DAY,
            "revision": permissions["revision"],
            "profileVersion": PROFILE,
            "scope": "daily",
            "slot": SLOT,
            "channel": CHANNEL,
            "action": "toggle",
            "taskId": "t1",
            "index": 0,
            "enabled": False,
        }
        applied = post_json(page, "arrangement", toggle)
        check(applied.get("state") == "applied" and applied.get("revision") == permissions["revision"] + 1,
              "toggle was not applied")
        check(post_json(page, "arrangement", toggle) == applied, "duplicate arrangement was dispatched again")
        next_revision = applied["revision"]
        undo = {
            **{key: toggle[key] for key in ("generation", "epoch", "todayKey", "profileVersion", "scope", "slot", "channel")},
            "intent": str(uuid4()),
            "revision": next_revision,
            "action": "undo",
            "original": applied["operation"],
        }
        undone = post_json(page, "arrangement", undo)
        check(undone.get("state") == "applied" and undone.get("revision") == next_revision + 1,
              "arrangement undo was not applied")
        permissions = versioned_permissions(page)

        relay.call("conflict-edit")
        move = {
            **{key: toggle[key] for key in ("generation", "epoch", "todayKey", "profileVersion", "scope", "slot", "channel")},
            "intent": str(uuid4()),
            "revision": permissions["revision"],
            "action": "move",
            "taskId": "t1",
            "index": 0,
            "destination": 1,
        }
        post_json(page, "arrangement", move, 409)
        relay.call("clear-conflict")
        relay.call("lose-edit-reply")
        lost_edit = {**toggle, "intent": str(uuid4()), "revision": permissions["revision"],
                     "taskId": "t2", "index": 4, "enabled": True}
        unknown_edit = post_json(page, "arrangement", lost_edit)
        check(
            unknown_edit.get("state") == "unknown"
            and post_json(page, "arrangement", lost_edit) == unknown_edit
            and relay.call("state")["Edits"] == ui["Edits"] + 4,
            "unknown arrangement result was replayed",
        )
        refreshed = versioned_permissions(page)
        check(refreshed["revision"] == permissions["revision"] + 1 and refreshed["arrangement"][0]["entries"] == [
            {"taskId": "t1", "index": 0, "enabled": True}, {"taskId": "t3", "index": 1, "enabled": False},
            {"taskId": "t2", "index": 4, "enabled": True}],
            "lost arrangement reply did not preserve the single applied change")

        relay.stage = "task-only revoke preserves read-only access"
        page.get_by_role("button", name="今日安排", exact=True).click()
        expect(test_id("today")).to_be_visible()
        expect(page.get_by_role("button", name="预检启动本队列", exact=True)).to_be_visible()
        expect(second.get_by_role("button", name="停用", exact=True)).to_be_enabled(timeout=9000)
        before_revoke = relay.call("state")
        check(relay.call("revoke-tasks")["revoked"], "task-only revocation failed")
        read_only = get_json(page, "permissions")
        check(read_only.get("generation") is None and not read_only.get("control") and not read_only.get("arrangement"),
              "task revocation did not clear task permissions")
        get_json(page, "overview")
        after_revoke = relay.call("state")
        check(after_revoke == before_revoke, "read-only refresh reached the Host task writer")
        expect(page.get_by_label("连接状态与设备权限")).to_contain_text("已连接 · 仅查看", timeout=9000)
        check(page.get_by_role("button", name="预检启动本队列", exact=True).count() == 0,
              "the open page kept task controls after task-only revocation")
        expect(test_id("today")).to_contain_text("浏览器任务")
        expect(test_id("today").locator('[role="group"]')).to_have_count(0)
        expect(test_id("today").get_by_role("button")).to_have_count(0)

        relay.stage = "revocation between preflight and confirmation"
        check(relay.call("grant-tasks")["granted"], "task reapproval failed")
        permissions = versioned_permissions(page)
        revoked_ticket = post_json(page, "preflight", start_input(permissions, str(uuid4())))
        before_confirm_revoke = relay.call("state")
        check(relay.call("revoke-tasks")["revoked"], "revocation before confirmation failed")
        actual, _ = browser_request(page, "starts", confirm_input(revoked_ticket))
        check(actual == 403 and relay.call("state") == before_confirm_revoke,
              "revoked confirmation dispatched a task")

        relay.stage = "full device revocation and workspace removal"
        before_close = len(relay.requests)
        closed = relay.call("revoke-session")
        check(closed.get("close") == 1000, "missing device revocation close frame")
        relay.socket.close(code=closed["close"], reason=closed["reason"])
        expect(test_id("pair-form")).to_be_visible()
        expect(page.locator(".workspace")).to_have_count(0)
        check(("GET", API + "status", 200) in relay.requests[before_close:], "missing device authorization recheck")
        check_denied(page)
        check_storage(page)
        check(not relay.errors, "unexpected Browser relay error")
        check(sum(path == "/" for _, path, _ in relay.requests) == 1, "page reloaded during contract probes")
    finally:
        context.close()


def main() -> int:
    relay = Relay()
    try:
        with sync_playwright() as pw:
            browser = pw.chromium.launch(headless=True, args=BROWSER_ARGS)
            try:
                with relay:
                    task_scenario(browser, relay)
            finally:
                browser.close()
        print("PASS Chromium + TestServer authorized task routes")
        print("PASS HTTP duplicates, lost replies, conflict, task and device revocation")
        return 0
    except Exception as error:
        # Never print the exception, URLs, response bodies, cookies, pairing codes or tickets.
        lines = [frame.lineno for frame in traceback.extract_tb(error.__traceback__) if frame.filename == __file__]
        print("FAIL", relay.stage, diagnostic(error), "lines", lines, *sorted(set(relay.errors)), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
