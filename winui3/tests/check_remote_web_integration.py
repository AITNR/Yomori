"""Run Chromium against WebApiChecks' in-memory ASP.NET production routes.

From the repo root with a production dist and Playwright Chromium installed:
    $env:YOMORI_WEB_DIST = (Resolve-Path 'web/remote-client/dist').Path
    dotnet build winui3/tests/WebApiChecks -c Release
    py -3.13 -B winui3/tests/check_remote_web_integration.py
    py -3.13 -B winui3/tests/check_remote_web_integration.py --check-installability

No Kestrel listener, real browser profile, certificates, desktop or Host connection.
The optional installability check needs full Playwright Chromium, not just its shell.
The WebSocket upgrade uses TestServer's client and the isolated browser cookie.
Playwright delivers its text frames and close code to the page unchanged.
"""

import base64
import json
import os
import re
import shlex
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Timer
from urllib.parse import urlsplit

from playwright.sync_api import expect, sync_playwright


TESTS = Path(__file__).resolve().parent
PROJECT = TESTS / "WebApiChecks"
DLL = PROJECT / "bin/Release/net8.0-windows/WebApiChecks.dll"
DIST = Path(os.environ.get("YOMORI_WEB_DIST", TESTS.parents[1] / "web/remote-client/dist"))
API = "/api/v1/"
MANIFEST = "/manifest.webmanifest"
ICONS = {"/icon-192.png": TESTS.parent / "src/Yomori.Web/icon-192.png",
         "/icon-512.png": TESTS.parents[1] / "assets/logo.png"}
BROWSER_ARGS = ["--host-resolver-rules=MAP * ~NOTFOUND", "--no-proxy-server", "--disable-background-networking"]


class CheckFailure(AssertionError):
    """Only fixed messages from this test may be printed on failure."""


def check(condition, message):
    if not condition:
        raise CheckFailure(message)


def diagnostic(error):
    return str(error) if isinstance(error, CheckFailure) else type(error).__name__


class Relay:
    def __init__(self, loopback=False):
        profile = json.loads((PROJECT / "Properties/launchSettings.json").read_text(encoding="utf-8"))
        self.args = shlex.split(profile["profiles"]["WebApiChecks"]["commandLineArgs"])
        if loopback:
            # Intercepted requests have no TLS certificate. Chromium trusts loopback for this isolated check.
            self.args[self.args.index("--address") + 1] = "127.0.0.1"
        options = dict(zip(self.args[::2], self.args[1::2]))
        self.authority = options["--address"] + ":" + options["--port"]
        self.origin = "https://" + self.authority
        self.socket = None
        self.errors = []
        self.requests = []
        self.overview = None
        self.assets = set()
        self.stage = "start WebApiChecks"

    def __enter__(self):
        check(DLL.is_file() and (DIST / "index.html").is_file(), "build dist and Release WebApiChecks first")
        self.process = subprocess.Popen(
            ["dotnet", str(DLL), *self.args], cwd=PROJECT, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env={**os.environ, "YOMORI_BROWSER_RELAY": "1"})
        self.timer = Timer(65, self.process.kill)
        self.timer.start()
        return self

    def __exit__(self, kind, value, traceback):
        try:
            if kind is None:
                self.process.stdin.write(b'{"op":"stop"}\n')
                self.process.stdin.flush()
                check(self.process.wait(timeout=8) == 0, "WebApiChecks shutdown failed")
        finally:
            self.timer.cancel()
            if self.process.poll() is None:
                self.process.kill()
            self.process.wait()
            self.process.stdin.close()
            self.process.stdout.close()

    def call(self, op, **values):
        # This private pipe also carries temporary pairing data. Never print it.
        self.process.stdin.write(json.dumps(dict(op=op, **values)).encode() + b"\n")
        self.process.stdin.flush()
        result = self.process.stdout.readline()
        check(result, "relay stopped during " + op)
        return json.loads(result)

    def forward(self, route):
        try:
            request = route.request
            url = urlsplit(request.url)
            check(url.scheme == "https" and url.netloc == self.authority, "foreign origin")
            target = url.path + ("?" + url.query if url.query else "")
            data = request.post_data_buffer
            reply = self.call("http", method=request.method, target=target, headers=request.all_headers(),
                              body=base64.b64encode(data).decode() if data is not None else None)
            body = base64.b64decode(reply["body"])
            status, headers = reply["status"], reply["headers"]
            self.requests.append((request.method, target, status))
            check(headers.get("cache-control") == "no-store", "missing cache policy")
            if url.path.startswith(API):
                check("forbidden-" not in body.decode(), "hidden channel data in API response")
                if url.path == API + "overview" and status == 200:
                    self.overview = json.loads(body)
            else:
                check(status == 200 and request.method == "GET" and not url.query, "unexpected static request")
                self.check_static(url.path, headers, body)
                self.assets.add(url.path)
            route.fulfill(status=status, headers=headers, body=body)
        except Exception as error:
            self.errors.append(diagnostic(error) + " in HTTP relay")
            route.abort("blockedbyclient")

    def check_static(self, path, headers, body):
        csp = headers.get("content-security-policy", "").split("; ")
        check(csp == ["default-src 'none'", "base-uri 'none'", "frame-ancestors 'none'", "form-action 'self'",
                      "manifest-src 'self'", "img-src 'self'", "worker-src 'none'", "script-src 'self'",
                      "style-src 'self'", "connect-src 'self' wss://" + self.authority], "unexpected production CSP")
        check("set-cookie" not in headers, "static response sets a cookie")
        mime = headers.get("content-type", "").split(";")[0]
        if path == "/":
            index = (DIST / "index.html").read_bytes()
            link = b'<link rel="manifest" href="/manifest.webmanifest">'
            check(index.count(b"</head>") == 1 and link not in index and mime == "text/html" and
                  body == index.replace(b"</head>", link + b"</head>"), "unexpected entry page modification")
        elif path == MANIFEST:
            check(mime == "application/manifest+json" and json.loads(body) == {
                "id": "/", "start_url": "/", "scope": "/", "display": "standalone", "lang": "zh-CN",
                "name": "Yomori 远程工作区", "short_name": "Yomori", "theme_color": "#11182f",
                "background_color": "#11182f", "icons": [
                    {"src": f"/icon-{n}.png", "sizes": f"{n}x{n}", "type": "image/png"} for n in (192, 512)]},
                "unexpected installation manifest")
        elif path in ICONS:
            check(mime == "image/png" and body == ICONS[path].read_bytes(), "unexpected embedded icon")
        else:
            check(re.fullmatch(r"/assets/[a-zA-Z0-9_-]+\.(js|css)", path), "unexpected production asset")
            asset = (DIST / path[1:]).resolve()
            check(asset.is_relative_to(DIST.resolve()) and asset.read_bytes() == body,
                  "production static response differs from dist")

    def subscribe(self, socket):
        # Playwright's sync WebSocket callback cannot re-enter context.cookies().
        if socket.url != "wss://" + self.authority + API + "events" or self.socket is not None:
            self.errors.append("unexpected WebSocket subscription")
            return
        self.socket = socket
        socket.on_message(lambda _: self.errors.append("unexpected WebSocket write"))

    def deliver(self, result, sequence):
        text = base64.b64decode(result["frame"]).decode()
        frame = json.loads(text)
        check(frame["kind"] == "snapshot" and frame["data"]["position"]["sequence"] == sequence and
              "forbidden-" not in text, "unexpected WebSocket snapshot")
        if sequence == 42:
            check(frame["data"] == self.overview, "WebSocket and HTTP snapshots differ")
        self.socket.send(text)

    def cookie(self):
        cookies = self.page.context.cookies(self.origin)
        check(len(cookies) == 1, "missing session cookie")
        cookie = cookies[0]
        check(cookie["name"] == "yomori_lan_session" and cookie["secure"] and cookie["httpOnly"] and
              cookie["sameSite"] == "Strict" and cookie["path"] == "/" and not self.page.evaluate("document.cookie"),
              "unexpected session cookie attributes")
        return cookie


def check_denied(page):
    status = page.evaluate("async () => (await fetch('/api/v1/overview', {credentials:'include'})).status")
    check(status == 401, "unapproved overview was not rejected")


def pair(page, relay):
    page.locator("#device-name").fill("Browser check")
    page.locator("#pair-code").fill(relay.call("issue")["code"])
    page.get_by_test_id("pair-form").locator('button[type="submit"]').click()
    expect(page.get_by_test_id("pending")).to_be_visible()
    confirmation = page.get_by_test_id("confirmation").inner_text().strip()
    check(confirmation == relay.call("pending")["confirmation"], "confirmation mismatch")


def check_shell(page, relay, *, installability=False):
    relay.stage = "installation manifest and PNG decoding"
    expect(page.locator('head link[rel~="manifest"]')).to_have_count(1)
    cdp = page.context.new_cdp_session(page)
    result = cdp.send("Page.getAppManifest")
    manifest = result["manifest"]
    check(result["url"] == relay.origin + MANIFEST and not result["errors"] and
          manifest["name"] == "Yomori 远程工作区" and manifest["display"] == "kStandalone" and
          all(manifest[key] == relay.origin + "/" for key in ("scope", "startUrl", "id")),
          "browser rejected the standalone app manifest")
    urls = [item["url"] for item in manifest["icons"]]
    check(urls == [relay.origin + path for path in ICONS], "unexpected manifest icon origin")
    sizes = page.evaluate("""urls => Promise.all(urls.map(async url => {
        const icon = new Image(); icon.src = url; await icon.decode();
        return [icon.naturalWidth, icon.naturalHeight];
    }))""", urls)
    check(sizes == [[192, 192], [512, 512]] and {MANIFEST, *ICONS} <= relay.assets,
          "browser could not decode the production installation icons")
    if installability:
        relay.stage = "Chromium installability"
        # Headless shell returns an empty list even for pages without a manifest.
        check(not cdp.send("Page.getInstallabilityErrors")["installabilityErrors"], "Chromium rejected installation")
    cdp.detach()


def check_storage(page):
    check(page.evaluate("""async () => !localStorage.length && !sessionStorage.length &&
        !(await caches.keys()).length && !(await indexedDB.databases()).length &&
        !(await navigator.serviceWorker.getRegistrations()).length"""), "unexpected browser storage or service worker")


def check_installability(pw, relay):
    # Installability requires a non-incognito browser. Never install or use the user's profile.
    with TemporaryDirectory() as profile:
        context = pw.chromium.launch_persistent_context(profile, channel="chromium", headless=True,
                                                        offline=True, args=BROWSER_ARGS)
        try:
            context.route("**/*", relay.forward)
            page = context.new_page()
            relay.stage = "Chromium installability negative control"
            control = context.new_cdp_session(page)
            errors = control.send("Page.getInstallabilityErrors")["installabilityErrors"]
            control.detach()
            check(any("manifest" in item["errorId"] for item in errors), "browser accepted a blank page without a manifest")
            relay.stage = "production page on simulated loopback"
            page.goto(relay.origin + "/")
            expect(page.get_by_test_id("pair-form")).to_be_visible()
            check_shell(page, relay, installability=True)
            check_storage(page)
            check(not relay.errors, "unexpected browser or relay error")
        finally:
            context.close()


def scenario(browser, relay):
    context = browser.new_context(locale="zh-CN", offline=True, service_workers="block")
    context.route("**/*", relay.forward)
    context.route_web_socket("**/*", relay.subscribe)
    page = relay.page = context.new_page()
    page.on("pageerror", lambda _: relay.errors.append("uncaught page error"))
    page.set_default_timeout(7000)
    test_id = page.get_by_test_id
    relay.stage = "dist, production CSP and initial status"
    page.goto(relay.origin + "/")
    expect(test_id("pair-form")).to_be_visible()
    check(all(any(path.endswith(ext) for path in relay.assets) for ext in (".js", ".css")), "missing assets")
    check(("GET", API + "status", 200) in relay.requests, "no initial status request")
    check_shell(page, relay)

    relay.stage = "pairing and pending-session reload"
    pair(page, relay)
    pending = relay.cookie()
    check(pending["expires"] == -1, "pending cookie must be session-only")
    page.reload()
    expect(test_id("pending")).to_be_visible()
    check(relay.requests.count(("POST", API + "pairing/exchange", 200)) == 1 and
          all(path in (API + "status", API + "pairing/exchange") for _, path, _ in relay.requests if path.startswith(API))
          and not relay.socket, "unapproved access or repeated pairing")
    check_denied(page)

    relay.stage = "approval, renewed cookie and authorized snapshot"
    expires = relay.call("approve")["expires"]
    overview = test_id("overview")
    expect(overview).to_be_visible(timeout=9000)
    expect(overview.locator(".channel-card")).to_have_count(1)
    expect(overview).to_contain_text("初始通道")
    approved = relay.cookie()
    check(approved["value"] == pending["value"] and int(approved["expires"]) == expires, "cookie renewal mismatch")
    check(relay.overview["position"]["sequence"] == 42, "overview cursor mismatch")

    relay.stage = "real WebSocket subscription and refresh"
    # Playwright callbacks run while browser API calls are in progress.
    for _ in range(100):
        if relay.socket or relay.errors:
            break
        page.wait_for_timeout(20)
    check(relay.socket and not relay.errors, "WebSocket upgrade failed")
    # WebSocketRoute exposes the URL but no browser handshake headers.
    initial = relay.call("connect", url=relay.socket.url, origin=page.evaluate("location.origin"),
                         cookie=approved["name"] + "=" + approved["value"])
    relay.deliver(initial, 42)
    relay.deliver(relay.call("advance"), 43)
    expect(overview).to_contain_text("更新通道")
    check(relay.requests.count(("GET", API + "overview", 200)) == 1, "push must not be replaced by a GET")

    relay.stage = "authorized queue and real paginated history and events"
    page.get_by_role("button", name="今日安排", exact=True).click()
    queue = test_id("today").locator("details").filter(has_text="更新通道").first
    if not queue.evaluate("item => item.open"):
        queue.locator("summary").click()
    expect(queue).to_contain_text("浏览器任务")
    page.get_by_role("button", name="运行记录", exact=True).click()
    runs = test_id("runs")
    expect(runs).to_contain_text("batch-0-event-0")
    expect(page.locator("#run-batch option")).to_have_count(1)
    test_id("more-runs").click()
    expect(page.locator("#run-batch option")).to_have_count(2)
    expect(test_id("more-runs")).to_have_count(0)
    page.locator("#run-batch").select_option("batch-50")
    expect(runs).to_contain_text("batch-50-event-0")
    test_id("more-events").click()
    expect(runs).to_contain_text("batch-50-event-50")
    expect(runs.locator(".event-row")).to_have_count(2)
    expect(test_id("more-events")).to_have_count(0)
    check_storage(page)
    for path in ("runs", "runs/batch-50/events"):
        for offset in (0, 50):
            check(("GET", API + path + "?offset=" + str(offset), 200) in relay.requests, "missing page request")

    relay.stage = "desktop revocation, socket close, status recheck and cleared page"
    before = len(relay.requests)
    closed = relay.call("revoke")
    check(closed["close"] == 1000, "missing server close frame")
    relay.socket.close(code=closed["close"], reason=closed["reason"])
    expect(test_id("pair-form")).to_be_visible()
    check(("GET", API + "status", 200) in relay.requests[before:], "missing authorization recheck")
    check(not page.locator(".workspace").count() and "batch-50" not in page.locator("body").text_content(),
          "private data still visible")
    check_denied(page)
    relay.stage = "cancel new pending pairing and clear the browser cookie"
    pair(page, relay)
    test_id("revoke").click()
    expect(test_id("pair-form")).to_be_visible()
    check(("POST", API + "session/revoke", 204) in relay.requests and not context.cookies(relay.origin),
          "logout did not expire the browser cookie")
    check_storage(page)
    check(not relay.errors, "unexpected browser or relay error")
    context.close()


def main():
    if sys.argv[1:] not in ([], ["--check-installability"]):
        print("Usage: check_remote_web_integration.py [--check-installability]", file=sys.stderr)
        return 2
    installability = sys.argv[1:] == ["--check-installability"]
    relay = Relay(loopback=installability)
    try:
        with sync_playwright() as pw:
            if installability:
                with relay:
                    check_installability(pw, relay)
                print("PASS full Chromium installability on simulated loopback, no installation or persistent storage")
                return 0
            browser = pw.chromium.launch(headless=True, args=BROWSER_ARGS)
            try:
                with relay:
                    scenario(browser, relay)
            finally:
                browser.close()
        print("PASS Chromium + TestServer |", ", ".join(sorted(relay.assets - {"/"})))
        print("PASS pending/401, approved cookie, snapshot 42 -> 43 via WSS, runs/events 0 -> 50, revoke/401, cancel/204")
        return 0
    except Exception as error:
        # Do not echo Playwright diagnostics, request URLs, pairing values or page contents.
        print("FAIL", relay.stage, diagnostic(error), *sorted(set(relay.errors)), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
