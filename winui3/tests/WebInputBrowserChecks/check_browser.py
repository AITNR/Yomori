"""Child of the test Web image. All browser traffic stays inside the fixture."""

import json
import sys
import time
import traceback
from collections import deque
from pathlib import Path

from playwright.sync_api import sync_playwright


KEEP_FRESH_BASE = 0x40000000


class Failure(Exception):
    pass


def require(ok, what):
    if not ok:
        raise Failure(what)


def report(message):
    with Path(scenario + '.log').open('a', encoding='utf-8') as log:
        print(message, file=log)


def rpc(op, **fields):
    print(json.dumps(dict(op=op, **fields)), flush=True)
    return json.loads(sys.stdin.readline())


def message_type(body):
    # Never put untrusted WSS text or identifiers in the log.
    kind = body.get('type') if isinstance(body, dict) else None
    return kind if kind in ('request', 'answer', 'frame', 'heartbeat', 'inputRequest',
                            'inputAction', 'inputStop', 'stop') else 'unknown'


class Browser:
    def __init__(self, page):
        self.page = page
        self.messages = deque()
        self.socket = None
        self.errors = []
        self.frames = self.published = self.presentations = self.heartbeats = 0
        self.last_callback = self.ready_at = None
        self.request = page.get_by_test_id('input-request')
        self.stop = page.get_by_test_id('input-stop')
        self.video = page.locator('video')
        self.status = page.locator('.controls [role=status]')
        page.set_default_timeout(2500)
        page.on('pageerror', lambda error: self.errors.append(type(error).__name__))

    def wait(self, predicate, what, timeout=3):
        until = time.monotonic() + timeout
        while time.monotonic() < until:
            require(not self.errors, 'browser error')
            if value := predicate():
                return value
            self.page.wait_for_timeout(5)
        raise Failure(what)

    def next_write(self):
        # The streaming receiver can send a heartbeat between any two gestures.
        # Round-trip its original text through TestServer before the next write.
        while self.messages:
            raw = self.messages[0]
            require(isinstance(raw, str), 'binary WSS message')
            body = json.loads(raw)
            kind = message_type(body)
            require(kind != 'unknown', 'unknown browser message')
            stamp = body.get('rtpTimestamp')
            if kind == 'frame' and isinstance(stamp, int) and stamp >= KEEP_FRESH_BASE:
                self.messages.popleft()  # Local keepalive frame, never sent to the server.
                continue
            if kind != 'heartbeat':
                return body
            require(self.ready_at is not None and body == {'type': 'heartbeat'}, 'invalid browser heartbeat')
            self.messages.popleft()
            rpc('send', raw=raw)
            self.receive('heartbeat')
            self.heartbeats += 1
            report(f'PASS heartbeat round trip, ready +{(time.monotonic() - self.ready_at) * 1000:.0f} ms')

    def keep_frames(self, enabled):
        # Real streaming keeps fresh frames arriving while the desktop decides.
        self.page.evaluate('enabled => window.keepFresh(enabled)', enabled)

    def quiet(self):
        # Flush the Playwright route before checking for unwanted controller writes.
        self.page.evaluate('() => new Promise(resolve => setTimeout(resolve, 0))')
        body = self.next_write()
        require(body is None, 'unexpected browser ' + message_type(body) + ' while quiet')
        require(not self.errors, 'browser error')

    def forward(self, kind):
        body = self.wait(self.next_write, 'missing browser ' + kind)
        require(body['type'] == kind, 'unexpected ' + message_type(body) + ' before ' + kind)
        raw = self.messages.popleft()
        rpc('send', raw=raw)  # No reconstruction or normalization of browser JSON.
        if kind == 'stop':
            self.ready_at = None
        return body

    def receive(self, kind):
        raw = rpc('receive')['raw']
        body = json.loads(raw)
        require(body['type'] == kind, 'expected server ' + kind)
        if kind == 'heartbeat':
            require(body == {'type': 'heartbeat'}, 'invalid server heartbeat')
        elif kind == 'ready':
            self.ready_at = time.monotonic()
        elif kind == 'inputApproved':
            self.approval_sent = self.page.evaluate('performance.now()')
        self.socket.send(raw)
        return body

    def connect(self):
        config = rpc('init')
        origin = config['origin']
        assets = {
            '/': ('text/html', '<!doctype html><meta charset="utf-8"><style>body{margin:0;width:960px}</style>'
                  '<link rel="stylesheet" href="/app.css"><div id="app"></div><script src="/app.js"></script>'),
            '/app.js': ('application/javascript', Path('app.js').read_bytes()),
            '/app.css': ('text/css', Path('app.css').read_bytes()),
        }

        def serve(route):
            url = route.request.url
            if url.startswith(origin) and url[len(origin):] in assets and route.request.method == 'GET':
                mime, data = assets[url[len(origin):]]
                return route.fulfill(status=200, content_type=mime, body=data)
            self.errors.append('external request')
            route.abort()

        def subscribe(socket):
            if self.socket is not None:
                self.errors.append('second socket')
                return socket.close()
            self.socket = socket
            socket.on_message(lambda message: self.messages.append(message))

        self.page.context.route('**/*', serve)
        self.page.context.route_web_socket('**/*', subscribe)
        self.page.add_init_script(script='window.fixture = ' + json.dumps(config))
        self.page.goto(origin + '/')
        self.wait(lambda: self.socket, 'socket creation')
        rpc('open', url=self.socket.url, origin=self.page.evaluate('location.origin'))
        require(self.forward('request')['channelId'] == config['channel'], 'selected channel')
        rpc('observe')
        self.receive('offer')
        self.forward('answer')
        self.receive('ready')
        self.wait(lambda: self.video.evaluate('el => !el.hidden && !!el.srcObject'), 'video ready')
        self.present(None)
        require(not self.request.is_enabled(), 'presentation without RTP armed input')
        self.quiet()
        report('PASS Vue receiver, W4 approval, presentation without RTP cannot arm input')

    def present(self, stamp, rapid=False):
        width, height, count, now, presented = self.page.evaluate('args => window.present(...args)', [stamp, rapid])
        require((width, height) == (960, 640) and count > self.presentations, 'new video presentation')
        self.presentations = count
        gap = now - self.last_callback if self.last_callback is not None else 0
        self.last_callback = now
        return gap, presented

    def frame(self, *, rapid=False, after_approval=False):
        stamp = rpc('frame')['stamp']
        require(stamp == (self.published - 1) % (2**32), 'unsigned sender timestamp')
        self.published += 1
        gap, presented = self.present(stamp, rapid)
        if after_approval:
            report(f'Approval send to presentation {presented - self.approval_sent:.2f} ms, callback gap {gap:.2f} ms')
        if rapid and gap < 50:
            self.quiet()
            report(f'PASS throttled presentation, callback gap {gap:.2f} ms, no receipt')
            return True
        require(gap >= 50, f'early fixture presentation, callback gap {gap:.2f} ms')
        receipt = self.forward('frame')
        require(receipt['rtpTimestamp'] == stamp, 'unsigned frame receipt')
        self.frames += 1
        self.stamp = stamp

    def check_timing(self):
        # Idle long enough for a real heartbeat to precede the next receipt.
        before = self.heartbeats
        self.wait(lambda: self.messages, 'missing streaming heartbeat', timeout=6)
        self.frame()
        require(self.heartbeats == before + 1, 'heartbeat before frame')
        # Even a rapid submission can take >=50 ms on a busy renderer. Every
        # such presentation still owes a receipt. Require a real sub-50 ms pair.
        require(any(self.frame(rapid=True) for _ in range(3)), 'no rapid presentation')
        self.request_input(expire=True)

    def request_input(self, deny=False, expire=False):
        self.frame()
        require(self.request.is_enabled(), 'frame did not arm request')
        self.request.evaluate('el => el.click()')
        body = self.forward('inputRequest')
        require((body['rtpTimestamp'], body['mode'], body['key'], body['shift']) ==
                (self.stamp, 'left', 0, False), 'request intent or frame')
        self.keep_frames(True)
        require('等待主控电脑确认' in self.status.inner_text(), 'pending UI')
        self.video.evaluate('''el => {
          window.oldPress = new PointerEvent('pointerdown', {isPrimary:true, button:0, buttons:1,
            pointerId:17, clientX:480, clientY:320})
          el.dispatchEvent(window.oldPress)
        }''')
        self.quiet()
        if deny:
            rpc('deny')
            self.receive('inputDenied')
            self.keep_frames(False)
            self.stopped(True)
            require('未批准' in self.status.inner_text(), 'denial lost')
            rpc('idle')
            report('PASS pending gesture ignored, LAN denial, no delivery')
            return
        rpc('approve')
        self.keep_frames(False)
        self.operation = self.receive('inputApproved')['operation']
        self.wait(lambda: '等待新画面' in self.status.inner_text(), 'approval requires new frame')
        self.video.evaluate('el => el.dispatchEvent(new PointerEvent("pointerdown", window.oldPress))')
        self.quiet()
        rpc('approved')
        if expire:
            # Withhold the next frame past the real 350 ms freshness deadline.
            self.page.wait_for_timeout(410)
            require(self.next_write() == {'type': 'inputStop'}, 'missing stop on frame expiry')
            self.forward('inputStop')
            self.stopped(True)
            self.frame(after_approval=True)
            self.video.evaluate('el => el.dispatchEvent(new PointerEvent("pointerdown", window.oldPress))')
            self.quiet()
            rpc('idle')
            report('PASS expired approval stopped before late frame, no delivery')
            return
        self.frame(after_approval=True)
        self.wait(lambda: self.video.evaluate('el => el.matches(".interactive")'), 'new frame after approval')
        self.video.evaluate('el => el.dispatchEvent(window.oldPress)')
        self.quiet()
        rpc('approved')  # No deferred or pre-approval pointer event reached the recorder.

    def action(self, kind, sequence, position):
        sent = self.forward('inputAction')
        require((sent['operation'], sent['sequence'], sent['rtpTimestamp'], sent['action'], sent['x'], sent['y']) ==
                (self.operation, sequence, self.stamp, kind, position, position), 'action correlation ' + kind)
        result = self.receive('inputResult')
        require(result['operation'] == self.operation and result['sequence'] == sequence and result['ok'] is True,
                'receipt correlation ' + kind)

    def stopped(self, released):
        require(self.receive('inputStopped')['released'] is released, 'release receipt')
        if released:
            self.wait(lambda: self.request.count() == 1 and not self.request.is_enabled(), 'idle awaits next frame')
        else:
            self.wait(lambda: self.page.get_by_role('alert').count() == 1, 'freeze alert')
            require('已冻结输入' in self.page.get_by_role('alert').inner_text(), 'freeze message')

    def run(self):
        self.connect()
        # page.mouse dispatches only to this isolated headless Chromium viewport.
        mouse = self.page.mouse
        if scenario == 'clean':
            self.request_input(deny=True)
            self.request_input()
            mouse.click(480, 320)
            self.action('tap', 1, .5)
            self.stopped(True)
            rpc('click')
            report('PASS RTP wrap, post-approval frame and new tap, one down/up at client center')

        self.page.get_by_label('拖动').evaluate('el => el.click()')
        if scenario == 'clean':
            self.request_input()
            mouse.move(480, 320)
            mouse.down()
            self.action('begin', 1, .5)
            self.frame()
            mouse.move(720, 480)
            self.action('update', 2, .75)
            self.frame()
            mouse.up()
            self.action('end', 3, .75)
            self.stopped(True)
            rpc('drag')
            report('PASS drag begin/update/end sequences 1/2/3, correlated replies and physical points')
            self.check_timing()

        self.request_input()
        mouse.move(480, 320)
        mouse.down()
        self.action('begin', 1, .5)
        rpc('hold')
        self.quiet()
        self.stop.evaluate('el => el.click()')
        self.forward('inputStop')
        self.stopped(scenario == 'clean')
        mouse.up()
        if scenario == 'unknown':
            rpc('frozen')
            self.frame()
            self.video.evaluate('el => el.dispatchEvent(new PointerEvent("pointerdown", window.oldPress))')
            require(self.page.evaluate('window.frozen') == 1 and self.page.locator('.controls').count() == 0,
                    'fresh frame restored frozen input')
        else:
            self.frame()
            require(self.request.is_enabled() and self.page.evaluate('window.frozen') == 0, 'clean stop did not recover')
        self.quiet()
        self.page.get_by_role('button', name='停止查看').evaluate('el => el.click()')
        self.forward('stop')
        require(rpc('receive').get('closed'), 'missing WSS close')
        self.quiet()
        rpc('done')
        report(f'PASS explicit stop, {scenario} release, one up, no retry, {self.frames} RTP receipts')


if __name__ == '__main__':
    scenario = sys.argv[1]
    require(scenario in ('clean', 'unknown'), 'scenario')
    try:
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(headless=True, args=[
                '--host-resolver-rules=MAP * ~NOTFOUND', '--disable-background-networking', '--no-proxy-server'])
            try:
                context = browser.new_context(service_workers='block', viewport={'width': 1100, 'height': 1000})
                Browser(context.new_page()).run()
            finally:
                browser.close()
    except Exception as error:
        # Error messages from Playwright can contain wire data. Only log assertion
        # labels under our control and our own source line numbers.
        label = str(error) if isinstance(error, Failure) else type(error).__name__
        lines = [str(f.lineno) for f in traceback.extract_tb(error.__traceback__) if f.filename == __file__]
        report('FAIL ' + label + ' lines ' + ','.join(lines))
        sys.exit(1)
