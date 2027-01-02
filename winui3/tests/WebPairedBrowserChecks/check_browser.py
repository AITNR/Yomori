"""Use run.ps1 for a clean build. No network HTTP listener, desktop or real user profile."""

import base64
import hashlib
import json
import os
import subprocess
import sys
import time
import traceback
from collections import deque
from pathlib import Path
from threading import Timer
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
EVENTS = '/api/v1/events'
OBSERVE = '/api/v1/observation'
WITH_INPUT = sys.argv[2:] == ['--with-input']
FLAGS = ['--host-resolver-rules=MAP * ~NOTFOUND', '--no-proxy-server', '--disable-background-networking']


class Failure(Exception):
    pass


def check(ok, stage):
    if not ok:
        raise Failure(stage)


def encoded(data):
    return base64.b64encode(data).decode('ascii')


class Bridge:
    def __init__(self, folder):
        self.exe = folder / 'webbridge/Yomori.WebBridge.exe'
        self.site = folder / 'web/wwwroot'
        self.errors = []
        self.sockets = []
        self.assets = set()
        self.requests = []
        self.verified = False
        self.revoked = False

    def __enter__(self):
        query = ("Get-NetRoute -DestinationPrefix '0.0.0.0/0' | "
                 "Sort-Object -Property { $_.RouteMetric + $_.InterfaceMetric } | "
                 "Select-Object -First 1 -ExpandProperty InterfaceIndex")
        index = subprocess.run(['pwsh.exe', '-NoProfile', '-Command', query], check=True, capture_output=True,
                               timeout=20, creationflags=subprocess.CREATE_NO_WINDOW).stdout.strip()
        self.process = subprocess.Popen([self.exe, '--bridge'], cwd=self.exe.parent, stdin=subprocess.PIPE,
                                        env={**os.environ, 'YOMORI_PAIRED_INTERFACE': str(int(index))},
                                        stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW)
        self.timer = Timer(65, self.process.kill)
        self.timer.start()
        return self

    def __exit__(self, kind, *args):
        try:
            if kind is None:
                self.write('stop')
                check(self.process.wait(timeout=8) == 0, 'shutdown')
        finally:
            self.timer.cancel()
            try:
                self.process.stdin.close()
            except OSError:
                pass
            try:
                self.process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()
            self.process.stdout.close()

    def write(self, op, **args):
        self.process.stdin.write(json.dumps(dict(op=op, **args)).encode() + b'\n')
        self.process.stdin.flush()

    def call(self, op, **args):
        self.write(op, **args)
        reply = self.process.stdout.readline()
        check(reply, 'bridge ended at ' + op)
        return json.loads(reply)

    def forward(self, route):
        try:
            request = route.request
            path = urlsplit(request.url).path
            check(request.url == self.origin + path, 'unexpected HTTP origin or query')
            body = request.post_data_buffer
            reply = self.call('http', path=path, method=request.method, headers=request.all_headers(),
                              body=None if body is None else encoded(body))
            data = base64.b64decode(reply['body'])
            headers = reply['headers']
            denied = self.revoked and path in ('/api/v1/overview', '/api/v1/permissions') and reply['status'] == 401
            check((reply['status'] == 200 or denied) and headers.get('cache-control') == 'no-store',
                  'HTTP response ' + str(reply['status']))
            if path.startswith('/assets/'):
                check(data == (self.site / path[1:]).read_bytes(), 'asset differs from production build')
                self.assets.add(Path(path).suffix)
            elif path == '/':
                check("default-src 'none'" in headers['content-security-policy'], 'missing CSP')
            elif path == '/api/v1/overview' and not denied:
                snapshot = json.loads(data)
                channels = snapshot['channels']
                expected = {'observation': {'enabled': True}}
                if WITH_INPUT:
                    expected['input'] = {'enabled': True}
                check(len(channels) == 1 and channels[0]['id'] == 'sample' and
                      channels[0]['capabilities'] == snapshot['capabilities'] == expected,
                      'unexpected channel or capability')
            self.requests.append(path)
            route.fulfill(status=reply['status'], headers=headers, body=data)
        except Exception as error:
            self.errors.append(str(error) if isinstance(error, Failure) else type(error).__name__)
            route.abort('blockedbyclient')

    def subscribe(self, socket):
        fifo = deque()
        socket.on_message(lambda message: fifo.append(message))
        self.sockets.append((socket, fifo))

    def open(self, page, path, index):
        wait(page, lambda: len(self.sockets) > index, 'WSS creation')
        check(len(self.sockets) == index + 1, 'unexpected subscription')
        socket, fifo = self.sockets[index]
        check(socket.url == self.origin.replace('https://', 'wss://') + path, 'WSS origin')
        cookies = page.context.cookies(self.origin)
        check(len(cookies) == 1 and cookies[0]['httpOnly'] and cookies[0]['secure'] and
              cookies[0]['sameSite'] == 'Strict' and cookies[0]['expires'] > time.time(), 'session cookie')
        cookie = cookies[0]['name'] + '=' + cookies[0]['value']
        self.call('open', path=path, origin=page.evaluate('location.origin'), url=socket.url, cookie=cookie)
        return socket, fifo

    def send(self, message):
        check(isinstance(message, str), 'binary signaling')
        self.call('send', path=OBSERVE, data=encoded(message.encode()))

    def poll(self, path, socket, closing=False):
        reply = self.call('poll', path=path)
        if not reply:
            return None
        if 'close' in reply:
            expected = (1008, 'closed') if path == OBSERVE else (1000, 'closing')
            check(closing and (reply['close'], reply['reason']) == expected, 'unexpected WSS close')
            socket.close(code=reply['close'], reason=reply['reason'])
            return 'closed'
        check(not closing or path == EVENTS, 'message after denial or revocation')
        raw = base64.b64decode(reply['data']).decode()
        socket.send(raw)
        msg = json.loads(raw)
        if path == OBSERVE and msg == {'type': 'verify'}:
            self.verified = True
        return None if closing else msg


def wait(page, predicate, stage, timeout=4):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        result = predicate()
        if result:
            return result
        page.wait_for_timeout(12)
    raise Failure(stage)


def request(page, bridge, index):
    page.get_by_test_id('observe-open').click()
    socket, fifo = bridge.open(page, OBSERVE, index)
    wait(page, lambda: fifo, 'observation request')
    raw = fifo.popleft()
    check(json.loads(raw) == {'type': 'request', 'channelId': 'sample'}, 'request shape')
    page.locator('video').evaluate((HERE / 'observe.js').read_text(encoding='utf-8'))
    check(page.evaluate('sampleVideo().cleared'), 'video before approval')
    bridge.send(raw)
    return socket, fifo


def receipt(bridge, raw, matched):
    msg = json.loads(raw)
    check(msg['type'] == 'frame' and set(msg) == {'type', 'rtpTimestamp'}, 'unexpected WSS message')
    stamp = msg['rtpTimestamp']
    check(type(stamp) is int and 0 <= stamp <= 0xffffffff and stamp not in matched, 'RTP receipt')
    bridge.send(raw)
    matched[stamp] = bridge.call('receipt', stamp=stamp)
    return stamp


def hold_input(page, bridge, socket, fifo, matched, report):
    # All writes are original messages from the same production socket, in FIFO order.
    # Never manufacture a frame, retry a receipt or submit an input from this relay.
    def receive(kind):
        msg = wait(page, lambda: bridge.poll(OBSERVE, socket), 'await ' + kind, 2)
        check(msg['type'] == kind, 'unexpected reply awaiting ' + kind)
        return msg

    def forward(kind):
        while True:
            wait(page, lambda: fifo, 'missing ' + kind, 2)
            raw = fifo.popleft()
            msg = json.loads(raw)
            if msg['type'] == 'frame':
                receipt(bridge, raw, matched)
                continue
            check(msg['type'] == kind, 'unexpected write awaiting ' + kind)
            stamp = msg['rtpTimestamp']
            check(stamp == next(reversed(matched)) and matched[stamp]['accepted'], 'unacknowledged ' + kind)
            bridge.send(raw)
            return msg

    def next_frame():
        wait(page, lambda: fifo, 'missing new frame', 2)
        stamp = receipt(bridge, fifo.popleft(), matched)
        check(matched[stamp]['accepted'], 'new frame not acknowledged by Lan')
        return stamp

    video = page.locator('video')
    page.get_by_label('拖动').check()
    video.scroll_into_view_if_needed()
    bounds = video.bounding_box()
    x, y = bounds['x'] + bounds['width'] / 2, bounds['y'] + bounds['height'] / 2
    page.mouse.move(x, y)
    next_frame()
    button = page.get_by_test_id('input-request')
    check(button.is_enabled(), 'missing W5 request capability')
    button.evaluate('button => button.click()')
    request = forward('inputRequest')
    check((request['mode'], request['key'], request['shift']) == ('left', 0, False), 'wrong W5 intent')
    check('等待主控电脑确认' in page.locator('.controls [role=status]').inner_text(), 'missing pending state')
    video.evaluate("""(el, [x,y]) => {
        window.oldVideo = el
        window.oldPress = new PointerEvent('pointerdown', { isPrimary: true, pointerId: 17,
            button: 0, buttons: 1, clientX: x, clientY: y })
        el.dispatchEvent(oldPress)
    }""", [x, y])
    report.update(bridge.call('inputApprove', stamp=request['rtpTimestamp']))
    operation = receive('inputApproved')['operation']
    check(not video.evaluate('el => el.matches(".interactive")'), 'armed without a new frame')
    # Wait for a presentation that was also captured after the actual desktop decision.
    next_frame()
    next_frame()
    check(video.evaluate('el => el.matches(".interactive")'), 'new frame did not arm the approved input')
    page.evaluate('oldVideo.dispatchEvent(oldPress)')
    report.update(bridge.call('inputArmed', operation=operation))
    page.mouse.down()
    action = forward('inputAction')
    check((action['operation'], action['sequence'], action['action']) == (operation, 1, 'begin') and
          action['rtpTimestamp'] != request['rtpTimestamp'] and
          abs(action['x'] - .5) < .00001 and abs(action['y'] - .5) < .00001, 'gesture identity or center')
    check(receive('inputResult') == {'type': 'inputResult', 'operation': operation, 'sequence': 1, 'ok': True},
          'missing correlated action receipt')
    report.update(bridge.call('inputHeld', stamp=action['rtpTimestamp'], operation=operation),
                  actionReceipt=True, oldGestureIgnored=True)
    check(report['requestSequence'] == matched[request['rtpTimestamp']]['sequence'] and
          report['actionSequence'] == matched[action['rtpTimestamp']]['sequence'], 'W5 frame binding')


def play(page, bridge, socket, fifo, report):
    bridge.call('approve')
    offer = wait(page, lambda: bridge.poll(OBSERVE, socket), 'Pion offer', 8)
    check(offer['type'] == 'offer' and offer['peerAddress'] == urlsplit(bridge.origin).hostname, 'offer peer')
    wait(page, lambda: fifo, 'masked answer', 8)
    raw = fifo.popleft()
    answer = json.loads(raw)
    check(answer['type'] == 'answer' and 'a=candidate:' not in answer['answerSdp'].lower()
          and '.local' not in answer['answerSdp'].lower(), 'not default masked answer')
    bridge.send(raw)
    check(wait(page, lambda: bridge.poll(OBSERVE, socket), 'verify', 8) == {'type': 'verify'}, 'missing verify')
    wait(page, lambda: fifo, 'confirmed port')
    raw = fifo.popleft()
    confirm = json.loads(raw)
    check(confirm['type'] == 'confirm' and 0 < confirm['port'] < 65536 and page.evaluate('sampleVideo().cleared'),
          'confirmation or early frames')
    bridge.send(raw)
    check(wait(page, lambda: bridge.poll(OBSERVE, socket), 'ready') == {'type': 'ready'}, 'missing ready')
    matched, heartbeat, answered = {}, False, False
    start = time.monotonic()
    while time.monotonic() - start < 12:
        page.wait_for_timeout(12)
        if bridge.poll(EVENTS, bridge.sockets[0][0]):
            check(not bridge.sockets[0][1], 'unexpected workspace write')
        while fifo:
            raw = fifo.popleft()
            msg = json.loads(raw)
            if msg == {'type': 'heartbeat'}:
                heartbeat = True
                bridge.send(raw)
            else:
                receipt(bridge, raw, matched)
        response = bridge.poll(OBSERVE, socket)
        if response:
            check(heartbeat and response == {'type': 'heartbeat'}, 'unexpected response')
            answered = True
        if answered and len(matched) >= 6:
            break
    if WITH_INPUT:
        check(answered and len(matched) >= 6, 'insufficient W4 stream before W5')
        hold_input(page, bridge, socket, fifo, matched, report)
    state = page.evaluate('sampleVideo()')
    check(answered and len(matched) >= 6 and state['live'], 'insufficient receipts or heartbeat')
    samples = {}
    for frame in state['frames']:
        check((frame['width'], frame['height']) == (1280, 720), 'wrong frame size')
        if frame['stamp'] in matched:
            rgb = [frame[k] for k in ('r', 'g', 'b')]
            sample = matched[frame['stamp']]
            check(max(rgb) < 40 if sample['black'] else min(rgb) > 170, 'pixel differs from sent source frame')
            samples[frame['stamp']] = 'black' if sample['black'] else 'bright'
            if WITH_INPUT:
                for phase in ('request', 'action'):
                    if sample['sequence'] == report[phase + 'Sequence']:
                        report[phase + 'PixelRgb'] = rgb
    check(samples.keys() == matched.keys(), 'missing independent pixel sample for receipt')
    check(len(set(samples.values())) == 2, 'missing black or bright pixels on acknowledged frames')
    return {'presented': len(state['frames']), 'colors': sorted(set(samples.values())), 'receipts': len(matched),
            'pixelMatches': len(samples), 'heartbeat': answered}


def exercise(browser, bridge, report):
    context = browser.new_context(service_workers='block', permissions=[])
    context.route('**/*', bridge.forward)
    context.route_web_socket('**/*', bridge.subscribe)
    page = context.new_page()
    page.set_default_timeout(7000)
    page.on('pageerror', lambda _: bridge.errors.append('page error'))
    page.goto(bridge.origin + '/')
    page.locator('#device-name').fill('Paired browser')
    page.locator('#pair-code').fill(bridge.call('issue')['code'])
    page.get_by_test_id('pair-form').get_by_role('button').click()
    confirmation = page.get_by_test_id('confirmation').inner_text()
    check(len(confirmation) == 4 and not bridge.sockets and page.locator('video').count() == 0, 'pending grant')
    bridge.call('pair', confirmation=confirmation)
    page.get_by_test_id('overview').wait_for()
    events, readonly = bridge.open(page, EVENTS, 0)
    initial = wait(page, lambda: bridge.poll(EVENTS, events), 'initial snapshot')
    check(initial['kind'] == 'snapshot' and not readonly and bridge.assets == {'.css', '.js'} and
          '/api/v1/overview' in bridge.requests, 'Vue workspace')
    page.locator('.channel-card').click()
    denied, queue = request(page, bridge, 1)
    bridge.call('deny')
    wait(page, lambda: bridge.poll(OBSERVE, denied, closing=True), 'denial close')
    page.get_by_test_id('observation-fallback').wait_for()
    check(not queue and page.evaluate('sampleVideo().cleared && !sampleVideo().frames.length'), 'denied player')
    report.update(paired=True, deniedWithoutMedia=True)
    socket, fifo = request(page, bridge, 2)
    report.update(play(page, bridge, socket, fifo, report), maskedVerifyConfirm=True)
    result = bridge.call('revoke')
    report.update(result)
    bridge.revoked = True
    check(result['matched'] == report['receipts'] and result['sent'] >= result['matched'], 'Bridge counters')
    wait(page, lambda: bridge.poll(OBSERVE, socket, closing=True), 'observation revocation')
    page.wait_for_function('sampleVideo().cleared', timeout=2000)
    wait(page, lambda: bridge.poll(EVENTS, events, closing=True), 'workspace revocation')
    page.get_by_test_id('pair-form').wait_for()
    if WITH_INPUT:
        page.mouse.up()
        page.evaluate('oldVideo.dispatchEvent(oldPress)')
    page.wait_for_timeout(450 if WITH_INPUT else 350)
    if WITH_INPUT:
        check(all(json.loads(raw)['type'] in ('frame', 'heartbeat', 'inputStop', 'stop') for raw in fifo),
              'late browser input or replay')
        report.update(bridge.call('inputQuiet'), releasedOnRevocation=True)
    check(page.evaluate('sampleVideo().cleared') and not page.locator('video').count() and
          not bridge.errors and not readonly and len(bridge.sockets) == 3, 'residual media or reconnect')
    report.update(result, revoked=True, cleared=True)
    check(result['acknowledged'] >= 6, 'insufficient Lan frame acknowledgments')
    context.close()


def main():
    archive = Path(sys.argv[1]).resolve(strict=True)
    folder = archive / 'bin/WebPairedBrowserChecks/release/paired'
    bridge = Bridge(folder)
    report = {'result': 'FAIL', 'withInput': WITH_INPUT}
    try:
        with sync_playwright() as pw, bridge:
            startup = json.loads(bridge.process.stdout.readline())
            bridge.origin = startup.pop('origin')
            report.update(startup)
            browser = pw.chromium.launch(channel='chromium', headless=True, args=FLAGS)
            try:
                report.update(chromium=browser.version, workerSha256=hashlib.sha256(
                    (bridge.exe.parent / 'Yomori.WebMedia.Pion.exe').read_bytes()).hexdigest())
                exercise(browser, bridge, report)
            finally:
                browser.close()
        report['result'] = 'PASS'
    except Exception as error:
        # Never write a traceback, Playwright call log, addresses, SDP, credentials or WSS payloads.
        report['error'] = str(error) if isinstance(error, Failure) else type(error).__name__
        report['lines'] = [f.lineno for f in traceback.extract_tb(error.__traceback__) if f.filename == __file__]
        report['relayErrors'] = bridge.errors
    report['testServerVerify'] = bridge.verified
    print(json.dumps(report))
    (archive / ('result-' + str(time.time_ns()) + '.json')).write_text(json.dumps(report, indent=2), encoding='utf-8')
    return int(report['result'] != 'PASS')


if __name__ == '__main__':
    sys.exit(main())
