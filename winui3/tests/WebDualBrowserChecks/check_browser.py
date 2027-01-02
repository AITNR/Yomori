"""Two foreground Chromium contexts, one production Vue bundle and one in-memory Web process."""

import base64
import json
import math
import sys
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_remote_web_integration as single
from check_remote_web_integration import API, check, check_denied, check_storage, diagnostic, pair


SAMPLES = 20
FIRST_DAY = "2027-01-01"
NEXT_DAY = "2027-01-02"


class Device(single.Relay):
    """Reuse the single-browser HTTP/CSP, static asset and cookie checks, but share one child process."""

    def __init__(self, server, browser, side, peer):
        super().__init__()
        self.server, self.side, self.peer = server, side, peer
        self.snapshot = None
        context = browser.new_context(locale="zh-CN", offline=True, service_workers="block")
        context.route("**/*", self.forward)
        context.route_web_socket("**/*", self.subscribe)
        self.page = context.new_page()
        self.page.on("pageerror", lambda _: self.errors.append("uncaught page error"))
        self.page.set_default_timeout(6000)
        self.page.goto(self.origin + "/")
        expect(self.page.get_by_test_id("pair-form")).to_be_visible()
        check(not context.cookies(self.origin), "new context already had a session")
        # Capture the actual event title mutation, independently of Python's order
        # of waiting for the two pages. All three clocks use this machine's UTC.
        self.page.evaluate("""([peer, firstDay, nextDay]) => {
            window.probe = { seen: {}, leaked: false, hidden: document.hidden, crossed: false, regressed: false }
            document.addEventListener('visibilitychange', () => { if (document.hidden) probe.hidden = true })
            new MutationObserver(() => {
                if (document.body.textContent.includes(peer)) probe.leaked = true
                // A later good push must not hide a transient rollback. Event timestamps
                // can legitimately refer to yesterday, so inspect the Host headings only.
                const date = document.querySelector('[data-testid=overview] .hero-card .eyebrow, [data-testid=today] .eyebrow')
                if (date?.textContent.includes(nextDay)) probe.crossed = true
                const schedule = document.querySelector('[data-testid=today] .schedule-card')
                if (probe.crossed && (date?.textContent.includes(firstDay) || schedule?.textContent.includes('morning') ||
                    schedule?.textContent.includes('09:00')))
                    probe.regressed = true
                const title = document.querySelector('[data-testid=overview] .event-title strong')
                if (title && !document.hidden && title.getClientRects().length)
                    probe.seen[title.textContent] ??= Date.now()
            }).observe(document.body, {subtree: true, childList: true, characterData: true})
        }""", [self.peer, FIRST_DAY, NEXT_DAY])

    def call(self, op, **values):
        reply = self.server.call(op, side=self.side, **values)
        if op == "http" and values["target"].startswith(API):
            body = base64.b64decode(reply["body"])
            if body:
                check(self.peer not in json.dumps(json.loads(body)), "other channel in HTTP response")
        return reply

    def verify(self):
        check(not self.errors, "unexpected relay or browser error")
        check(self.page.evaluate("!probe.leaked && !probe.hidden && !document.hidden"),
              "other channel in DOM or page left foreground")
        check(self.page.evaluate("!probe.regressed"), "retired Host date or schedule reappeared")

    def approve(self):
        pair(self.page, self)
        check_denied(self.page)
        pending = self.cookie()
        expires = self.call("approve")["expires"]
        expect(self.page.get_by_test_id("overview")).to_be_visible(timeout=9000)
        approved = self.cookie()
        check(approved["value"] == pending["value"] and int(approved["expires"]) == expires, "incorrect approval")
        self.connect(42, FIRST_DAY)
        self.visible(42)

    def connect(self, sequence, day):
        for _ in range(150):
            if self.socket or self.errors:
                break
            self.page.wait_for_timeout(20)
        check(self.socket and not self.errors, "missing subscription")
        cookie = self.cookie()
        reply = self.call("connect", url=self.socket.url, origin=self.page.evaluate("location.origin"),
                          cookie=cookie["name"] + "=" + cookie["value"])
        self.push(sequence, day, reply=reply)

    def push(self, sequence, day, *, reply=None, resync=False):
        message = reply or self.call("receive")
        check("frame" in message, "unexpected close")
        text = base64.b64decode(message["frame"]).decode()
        frame = json.loads(text)
        data = frame["data"]
        check(frame["kind"] == "snapshot" and frame.get("resync", False) is resync and
              data["position"]["sequence"] == sequence, "incorrect snapshot sequence or resync")
        slot, time = ("morning", "09:00") if day == FIRST_DAY else ("evening", "18:30")
        task = f"{self.side}-task-{slot}"
        check(data["todayKey"] == day and
              data["tasks"] == [{"id": task, "name": f"{self.side}-plan-{slot}", "enabled": True}] and
              data["today"] == [{"id": slot, "time": time, "tasks": [task], "channels": [self.side],
                                 "queues": [{"channel": self.side, "tasks": [task]}]}],
              "wrong Host day, slot or authorized task queue")
        check(self.peer not in json.dumps(frame) and [c["id"] for c in data["channels"]] == [self.side] and
              data["channels"][0]["name"] == f"{self.side}-view-{sequence}" and
              [c["channel"] for c in data["latest"]["channels"]] == [self.side] and
              data["latest"]["state"] == "unknown", "incorrect channel scope in snapshot")
        if reply:
            check(data == self.overview, "initial WSS and HTTP snapshots differ")
            if self.snapshot:
                check(data == self.snapshot, "revalidated snapshot differs from resync frame")
        if self.snapshot:
            check(data["position"]["epoch"] == self.snapshot["position"]["epoch"], "unexpected Host epoch change")
        self.snapshot = data
        socket = self.socket
        if resync:
            self.socket = None  # Vue must recheck status, reload the overview and subscribe again.
        socket.send(text)
        return text

    def visible(self, sequence):
        event = f"{self.side}-live-{sequence}"
        self.page.wait_for_function("""([event, label]) => {
            const view = document.querySelector('[data-testid=overview]')
            return probe.seen[event] && view?.querySelectorAll('.channel-card').length === 1 &&
                view.querySelector('.channel-card').textContent.includes(label) &&
                view.querySelector('.event-title strong')?.textContent === event
        }""", arg=[event, f"{self.side}-view-{sequence}"])
        heading = self.page.get_by_test_id("overview").locator(".hero-card .eyebrow")
        expect(heading).to_be_visible()
        expect(heading).to_have_text(f"主机日期 {self.snapshot['todayKey']} · {self.authority}")
        self.verify()
        return self.page.evaluate("event => probe.seen[event]", event)

    def today(self):
        view = self.page.get_by_test_id("today")
        slot = self.snapshot["today"][0]
        expect(view.locator(".eyebrow")).to_be_visible()
        expect(view.locator(".eyebrow")).to_have_text("主机日期 · " + self.snapshot["todayKey"])
        card = view.locator(".schedule-card")
        expect(card).to_have_count(1)
        expect(card.locator("header small")).to_have_text(slot["id"])
        expect(card.locator(".schedule-time")).to_have_text(slot["time"])
        expect(card.locator("details")).to_have_count(1)
        expect(card.locator("summary span")).to_have_text(self.snapshot["channels"][0]["name"])
        expect(card.locator("ol li")).to_be_visible()
        expect(card.locator("ol li")).to_have_text(["1. " + self.snapshot["tasks"][0]["name"]])
        if self.snapshot["todayKey"] == NEXT_DAY:
            check(self.page.evaluate("probe.crossed"), "missing Host date transition in DOM")
        self.verify()

    def pages(self, last):
        page = self.page
        test = page.get_by_test_id
        page.get_by_role("button", name="今日安排", exact=True).click()
        self.today()
        page.get_by_role("button", name="运行记录", exact=True).click()
        expect(page.locator("#run-batch option")).to_have_count(25)
        test("more-runs").click()
        expect(page.locator("#run-batch option")).to_have_count(26)
        batch = f"{self.side}-batch-{last}"
        page.locator("#run-batch").select_option(batch)
        expect(test("runs")).to_contain_text(batch + "-event-0")
        test("more-events").click()
        expect(test("runs")).to_contain_text(batch + "-event-50")
        expect(test("runs").locator(".event-row")).to_have_count(51)
        for path in ("runs", f"runs/{batch}/events"):
            check(("GET", API + path + "?offset=50", 200) in self.requests, "missing second raw page")
        page.get_by_role("button", name="总览", exact=True).click()
        self.visible(42)

    def revoke(self):
        before = len(self.requests)
        result = self.call("revoke")
        check(result.get("close") == 1000, "missing normal close on revocation")
        self.socket.close(code=result["close"], reason=result["reason"])
        expect(self.page.get_by_test_id("pair-form")).to_be_visible()
        check(("GET", API + "status", 200) in self.requests[before:] and not self.page.locator(".workspace").count()
              and self.side not in self.page.locator("body").text_content(), "no recheck or private data remains")
        check_denied(self.page)
        check_storage(self.page)
        self.verify()


def foreground(server, devices):
    server.stage = "foreground event to DOM"
    samples = {d.side: [] for d in devices}
    for _ in range(SAMPLES):
        event = devices[0].call("advance")
        for device in devices:
            device.push(event["sequence"], FIRST_DAY)
        for device in devices:
            elapsed = device.visible(event["sequence"]) - event["at"]
            check(elapsed >= 0, "inconsistent UTC clocks")
            samples[device.side].append(elapsed)
    for device in devices:
        values = samples[device.side]
        p95 = sorted(values)[math.ceil(0.95 * len(values)) - 1]
        print(f"{device.side} foreground event-to-DOM n={len(values)} p95={p95}ms samples_ms={values}")
        check(p95 <= 3000, "foreground P95 above 3 seconds")
        check(device.requests.count(("GET", API + "overview", 200)) == 1, "unexpected foreground reload")
    return event["sequence"]


def scenario(server, browser, devices):
    server.stage = "isolated pairing and grants"
    slow = Device(server, browser, "iris", "pine")
    devices.append(slow)
    slow.approve()
    fast = Device(server, browser, "pine", "iris")
    devices.append(fast)
    fast.approve()
    check(slow.cookie()["value"] != fast.cookie()["value"], "shared cookie between contexts")
    server.stage = "projected queues, runs and events"
    slow.pages(50)
    fast.pages(51)
    initial = foreground(server, devices)

    server.stage = "Host rollover while slow send is blocked"
    slow.call("arm")
    current = fast.call("advance")["sequence"]
    slow.call("blocked")
    old_fast = fast.push(current, FIRST_DAY)
    fast.visible(current)
    fast.page.get_by_role("button", name="今日安排", exact=True).click()
    fast.today()
    current = fast.call("rollover")["sequence"]
    fast.push(current, NEXT_DAY)
    fast.today()  # already open across midnight, no navigation or reload
    fast.page.get_by_role("button", name="总览", exact=True).click()
    fast.visible(current)
    current = fast.call("advance")["sequence"]
    fast.push(current, NEXT_DAY)
    fast.visible(current)
    slow.visible(initial)
    slow.call("release")
    server.stage = "coalesced rollover and resubscription"
    old_slow = slow.push(initial + 1, FIRST_DAY)  # in flight
    before = len(slow.requests)
    slow.push(initial + 3, NEXT_DAY, resync=True)  # the pending middle snapshot must have been dropped
    slow.connect(current, NEXT_DAY)
    slow.visible(current)
    for path in ("status", "overview"):
        check(("GET", API + path, 200) in slow.requests[before:], "missing slow-side revalidation")
    print(f"PASS slow send {initial + 1} -> {current} with resync, peer updated three times")

    server.stage = "retired pre-midnight frames on both live subscriptions"
    for device, stale in ((slow, old_slow), (fast, old_fast)):
        device.page.get_by_role("button", name="今日安排", exact=True).click()
        device.today()
        device.socket.send(stale)  # replay this device's own real, same-epoch snapshot
        device.verify()
        device.today()
    # A newer frame on the same socket is an ordering barrier for the replay.
    current = fast.call("advance")["sequence"]
    for device in devices:
        device.push(current, NEXT_DAY)
        device.today()
        device.page.get_by_role("button", name="总览", exact=True).click()
        device.visible(current)
        check(device.requests.count(("GET", API + "overview", 200)) == (2 if device is slow else 1),
              "unexpected overview reload after rollover")
    print(f"PASS Host {FIRST_DAY} -> {NEXT_DAY}, isolated schedules, both stale frames ignored through {current}")

    server.stage = "one-sided revocation, other device stays live"
    unchanged = fast.cookie()["value"]
    slow.revoke()
    current = fast.call("advance")["sequence"]
    fast.push(current, NEXT_DAY)
    fast.visible(current)
    check(fast.cookie()["value"] == unchanged and fast.requests.count(("GET", API + "overview", 200)) == 1,
          "peer had to sign in or reload")
    expect(slow.page.get_by_test_id("pair-form")).to_be_visible()
    slow.verify()
    fast.revoke()
    print("PASS isolated projections, pagination, cleared revoked device and continued peer push")


def main():
    single.DLL = Path(sys.argv[1]).resolve()
    server = single.Relay()
    devices = []
    try:
        with sync_playwright() as pw:
            browser = pw.chromium.launch(headless=True, args=single.BROWSER_ARGS)
            try:
                with server:
                    scenario(server, browser, devices)
            finally:
                browser.close()
        return 0
    except Exception as error:
        # Never echo cookies, pairing values, page contents or browser traces.
        print("FAIL", server.stage, diagnostic(error), *(item for d in devices for item in d.errors))
        return 1


if __name__ == "__main__":
    sys.exit(main())
