"""Exercise a production web/remote-client/dist in isolated Chromium contexts.

Run from the repository root after the Vite production build:
    py -3.13 -B winui3/tests/check_remote_web_browser.py
Requires Python Playwright >= 1.48 and its Chromium browser, already installed.
No server, external requests, certificate installation or persistent profile.
"""

import json
import re
import secrets
import sys
from copy import deepcopy
from datetime import datetime, timedelta, timezone
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import Error, expect, sync_playwright


TESTS = Path(__file__).resolve().parent
DIST = TESTS.parents[1] / "web/remote-client/dist"
FIXTURE = TESTS / "fixtures/remote-web-overview.json"
ORIGIN = "https://yomori.invalid:14433"
SOCKET = "wss://yomori.invalid:14433"
API = "/api/v1/"
CSP = ("default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; "
       f"script-src 'self'; style-src 'self'; connect-src 'self' {SOCKET}")


class CheckFailure(AssertionError):
    """Only fixed, non-sensitive messages may be reported verbatim."""


def require(condition, message):
    if not condition:
        raise CheckFailure(message)


def production_site():
    # Match StaticSite.cs: only the entry page and its directly referenced JS/CSS.
    index = (DIST / "index.html").read_bytes()
    paths = re.findall(r'''\b(?:src|href)=["'](/assets/[a-zA-Z0-9_-]+\.(?:js|css))["']''', index.decode())
    site = {"/": ("text/html", index)}
    for path in paths:
        mime = "text/javascript" if path.endswith(".js") else "text/css"
        site[path] = (mime, (DIST / path[1:]).read_bytes())
    require({mime for mime, _ in site.values()} == {"text/html", "text/javascript", "text/css"},
            "dist/index.html must reference production JS and CSS")
    return site


class SyntheticHost:
    """The browser owns the cookie. Only the test can grant desktop approval."""

    def __init__(self, site):
        self.site = site
        self.snapshot = json.loads(FIXTURE.read_text(encoding="utf-8"))
        suffix = secrets.token_hex(4)
        self.channel = "通道-" + suffix
        self.task = "任务-" + suffix
        self.event = "事件-" + suffix
        self.live = "推送-" + suffix
        self.snapshot["channels"][0]["name"] = self.channel
        self.snapshot["tasks"][0]["name"] = self.task
        self.code = f"{secrets.randbelow(1_000_000):06}"
        self.confirmation = f"{secrets.randbelow(10_000):04}"
        self.cookie = "yomori_lan_session=" + secrets.token_hex(24)
        self.state = "new"
        self.offline = False
        self.socket = None
        self.errors = []
        self.reads = set()

    def reject(self, route, reason):
        self.errors.append(reason)
        route.abort("blockedbyclient")

    def handle(self, route):
        request = route.request
        url = urlsplit(request.url)
        if f"{url.scheme}://{url.netloc}" != ORIGIN:
            return self.reject(route, "unexpected origin")
        if url.path in self.site and request.method == "GET" and not url.query:
            mime, body = self.site[url.path]
            return route.fulfill(body=body, content_type=mime + "; charset=utf-8", headers={
                "Content-Security-Policy": CSP, "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff",
            })
        if not url.path.startswith(API):
            return self.reject(route, "unpublished asset or route")
        path = url.path[len(API):]
        if url.query and not (path.startswith("runs") and url.query == "offset=0"):
            return self.reject(route, "unexpected query parameters")
        if request.method == "POST" and request.header_value("origin") != ORIGIN:
            return self.reject(route, "missing same-origin POST")
        if request.method == "POST" and path == "pairing/exchange" and self.state == "new":
            if request.post_data_json != {"code": self.code, "deviceName": "Browser check"}:
                return self.reject(route, "unexpected pairing payload")
            self.state = "pending"
            expires = datetime.now(timezone.utc) + timedelta(minutes=2)
            return route.fulfill(json={"pending": True, "confirmation": self.confirmation,
                                       "expiresAt": expires.isoformat()}, headers={
                "Set-Cookie": self.cookie + "; Secure; HttpOnly; SameSite=Strict; Path=/",
            })
        if self.state in ("pending", "paired") and request.header_value("cookie") != self.cookie:
            return self.reject(route, "session cookie missing")
        if request.method == "POST" and path == "session/revoke" and self.state in ("pending", "paired"):
            self.state = "logged-out"
            return route.fulfill(status=204, headers={
                "Set-Cookie": "yomori_lan_session=; Max-Age=0; Secure; HttpOnly; SameSite=Strict; Path=/",
            })
        if request.method != "GET":
            return self.reject(route, "unexpected write")
        if self.offline:
            return route.abort("internetdisconnected")
        if path == "status":
            self.reads.add("status:" + self.state)
            return route.fulfill(json={"ready": True, "paired": self.state == "paired",
                                       "pending": self.state == "pending"})
        if self.state == "revoked":
            self.reads.add("401")
            return route.fulfill(status=401)
        if self.state != "paired":
            return self.reject(route, "protected data requested without approval")
        self.reads.add(path)
        if path == "overview":
            return route.fulfill(json=self.snapshot)
        if path == "permissions":
            return route.fulfill(json={"generation": None, "epoch": self.snapshot["position"]["epoch"],
                                       "expiresAt": None, "control": [], "arrangement": [], "revision": None,
                                       "todayKey": None, "profileVersion": None})
        run = self.snapshot["active"]
        if path == "runs":
            return route.fulfill(json={"runs": [run], "more": False})
        if path == f"runs/{run['batch']}/events":
            event = {"channel": run["channels"][0]["channel"], "index": 1, "name": self.event,
                     "state": "running", "at": run["started"], "durationMs": None, "exitCode": None}
            return route.fulfill(json={"events": [event], "more": False})
        return self.reject(route, "unexpected API route")

    def subscribe(self, socket):
        if socket.url != SOCKET + API + "events" or self.state != "paired":
            self.errors.append("unexpected WebSocket subscription")
            return socket.close()
        if self.offline:
            return socket.close()
        self.socket = socket
        socket.on_message(lambda _: self.errors.append("unexpected WebSocket write"))
        # Only a delivered socket frame can produce the live marker, never a second GET.
        pushed = deepcopy(self.snapshot)
        pushed["position"]["sequence"] += 1
        pushed["channels"][1]["name"] = self.live
        socket.send(json.dumps({"kind": "snapshot", "data": pushed}))


def check_page(page, host, width):
    require(not host.errors, ", ".join(host.errors))
    require(page.url == ORIGIN + "/", "unexpected navigation")
    require(page.evaluate("window.innerWidth") == width, "viewport changed")
    require(page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), "horizontal overflow")
    require(not page.evaluate("document.cookie"), "JavaScript-readable cookie")
    stored = page.evaluate("JSON.stringify([localStorage, sessionStorage])")
    private = (host.code, host.cookie.split("=")[1], host.channel, host.task, host.live, host.event)
    require(not any(item in stored for item in private), "private data in browser storage")
    body = page.locator("body").inner_text()
    require(not re.search("本地演示|模拟只读|模拟断线|模拟回执|重置演示|明日方舟|领取每日奖励|手动补领", body),
            "demo controls or sample data visible")
    require(not page.get_by_role("button", name=re.compile("启动|停止|上移|下移|^启用$|^停用$|撤销上一步编排|回查原操作|模拟|演示")).count(),
            "write or demo button visible")


def navigate(page, name):
    page.locator("button:visible, a:visible").filter(has_text=re.compile(rf"^\s*{name}\s*$")).first.click()


def check_cleared(page, host):
    content = page.locator("body").text_content()
    require(not any(item in content for item in (host.channel, host.task, host.live, host.event)),
            "private data remains in DOM")
    require(not page.locator('.channel-card, [data-testid="overview"], [data-testid="runs"], '
                             '[data-testid="today"], [data-testid="offline"]').count(), "stale workspace DOM")


def scenario(browser, site, width, height, mobile):
    host = SyntheticHost(site)
    context = browser.new_context(viewport={"width": width, "height": height}, is_mobile=mobile,
                                  has_touch=mobile, locale="zh-CN", service_workers="block")
    context.route("**/*", host.handle)
    context.route_web_socket("**/*", host.subscribe)
    page = context.new_page()
    page.set_default_timeout(6500)
    page.on("pageerror", lambda _: host.errors.append("uncaught browser exception"))
    test_id = page.get_by_test_id
    stage = "production entry and unpaired form"
    try:
        page.goto(ORIGIN + "/")
        check_page(page, host, width)
        expect(test_id("pair-form")).to_be_visible()
        require("status:new" in host.reads, "missing initial status check")
        check_cleared(page, host)
        stage = "exchange and pending approval"
        page.locator("#device-name").fill("Browser check")
        page.locator("#pair-code").fill(host.code)
        test_id("pair-form").locator('button[type="submit"]').click()
        expect(test_id("pending")).to_be_visible()
        expect(test_id("confirmation")).to_contain_text(host.confirmation)
        if not mobile:
            # Browser reload must rediscover the pending device from its cookie, without replaying the code.
            page.reload()
            expect(test_id("pending")).to_be_visible()
            require("status:pending" in host.reads, "pending session not restored")
        require(host.state == "pending", "approval gate missing")
        check_cleared(page, host)
        check_page(page, host, width)

        stage = "approved overview and pushed channel"
        host.state = "paired"
        expect(test_id("overview")).to_be_visible(timeout=9000)
        expect(test_id("overview").get_by_text(host.channel, exact=True).first).to_be_visible()
        expect(test_id("overview").get_by_text(host.live, exact=True).first).to_be_visible()
        expect(test_id("overview").locator(".channel-card")).to_have_count(len(host.snapshot["channels"]))
        require({"status:paired", "overview"} <= host.reads and host.socket, "missing status, overview or WSS")
        check_page(page, host, width)

        stage = "today's task"
        navigate(page, "今日安排")
        queue = test_id("today").locator("details").filter(has_text=host.channel).first
        if not queue.evaluate("item => item.open"):
            queue.locator("summary").click()
        expect(queue.get_by_text(host.task, exact=False)).to_be_visible()
        check_page(page, host, width)
        stage = "run history and structured event"
        navigate(page, "运行记录")
        expect(test_id("runs").get_by_text(host.event, exact=False).first).to_be_visible()
        require("runs" in host.reads, "missing run history")
        check_page(page, host, width)

        stage = "device and read-only permissions"
        navigate(page, "设备与权限")
        expect(test_id("revoke")).to_be_visible()
        expect(page.locator("body")).to_contain_text(re.compile("只读|仅查看|仅可查看"))
        require("permissions" in host.reads, "missing task permission check after approval")
        check_page(page, host, width)
        if mobile:
            stage = "disconnected, timestamped last snapshot"
            navigate(page, "总览")
            expect(test_id("overview")).to_be_visible()
            host.offline = True
            with page.expect_event("requestfailed", predicate=lambda request: request.url == ORIGIN + API + "status"):
                host.socket.close(code=1000, reason="closing")
            expect(test_id("offline")).to_be_visible()
            expect(test_id("offline")).to_contain_text(re.compile(r"\d{1,2}:\d{2}"))
            expect(test_id("overview")).to_contain_text(host.live)
            check_page(page, host, width)
            stage = "remote revocation during reconnect"
            host.state = "revoked"
            host.offline = False
        else:
            stage = "local device logout"
            test_id("revoke").click()

        expect(test_id("pair-form")).to_be_visible(timeout=12000)
        if mobile:
            require(host.reads & {"status:revoked", "401"}, "revocation never rechecked")
        else:
            require(host.state == "logged-out", "server logout missing")
        stage = "cleared private data"
        check_cleared(page, host)
        check_page(page, host, width)
        print(f"PASS {width}x{height} pairing, approval, read-only data, WSS, "
              + ("offline snapshot and remote revoke" if mobile else "device logout"))
        return True
    except (AssertionError, Error) as error:
        # Do not dump Playwright's page contents, form input, cookies or URLs on failure.
        detail = str(error) if isinstance(error, CheckFailure) else type(error).__name__
        if host.errors:
            detail = ", ".join(sorted(set(host.errors)))
        print(f"FAIL {width}x{height} {stage} ({detail})", file=sys.stderr)
        return False
    finally:
        context.close()


def main():
    try:
        site = production_site()
    except (OSError, AssertionError) as error:
        print(f"FAIL invalid web/remote-client/dist ({type(error).__name__}). Build production assets first.",
              file=sys.stderr)
        return 1
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True, args=[
            "--host-resolver-rules=MAP * ~NOTFOUND", "--no-proxy-server", "--disable-background-networking",
        ])
        try:
            print(f"Chromium {browser.version} | " + ", ".join(sorted(set(site) - {"/"})), flush=True)
            results = [scenario(browser, site, *viewport) for viewport in [(390, 844, True), (1440, 900, False)]]
            return 0 if all(results) else 1
        finally:
            browser.close()


if __name__ == "__main__":
    sys.exit(main())
