"""Run py -3.13 -B web/remote-client/src/observation/check_browser.py on Windows.

Build the isolated test in a fresh ignored archive. All HTTPS and WSS
traffic is intercepted. Only a verified same-machine IPv4 UDP pair may negotiate.
No camera, desktop capture, server, credentials, browser profile or production dist.
Use --probe-prflx for the separate handshake-only experiment. It never sends video,
never enables a production path, and prints only address classifications.
"""

import ipaddress
import json
import re
import subprocess
import sys
import time
import traceback
from collections import deque
from pathlib import Path

from playwright.sync_api import sync_playwright

CLIENT = Path(__file__).resolve().parents[2]
ROOT = CLIENT.parents[1]
ARCHIVE = ROOT / 'winui3/tests/build' / ('remote-web-w4-browser-' + str(time.time_ns()))
BUILD = """
import { build } from 'vite'
import vue from '@vitejs/plugin-vue'
await build({ plugins: [vue()], configFile: false, publicDir: false, logLevel: 'error',
  define: { 'process.env.NODE_ENV': JSON.stringify('production') },
  build: { outDir: process.argv[1], emptyOutDir: false,
    lib: { entry: 'src/observation/browser.ts', formats: ['es'], fileName: 'fixture', cssFileName: 'fixture' } } })
"""
NETWORK_FLAGS = ['--host-resolver-rules=MAP * ~NOTFOUND', '--no-proxy-server', '--disable-background-networking']
EXPLICIT = ['--disable-features=WebRtcHideLocalIpsWithMdns']


class Failure(Exception):
    pass


def check(ok, message):
    if not ok:
        raise Failure(message)


def private_interfaces():
    result = subprocess.run(['pwsh.exe', '-NoProfile', '-Command',
                             'Get-NetIPAddress -AddressFamily IPv4 -AddressState Preferred | Select-Object -ExpandProperty IPAddress'],
                            capture_output=True, text=True, check=True, timeout=20)
    ranges = [ipaddress.ip_network(net) for net in ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16')]
    return [addr for addr in result.stdout.splitlines() if any(ipaddress.ip_address(addr) in net for net in ranges)]


def static_policy(authority):
    source = (ROOT / 'winui3/src/Yomori.Web/StaticSite.cs').read_text(encoding='utf-8')
    parts = source.split('var policy = ', 1)[1].split('";', 1)[0] + '"'
    policy = ''.join(re.findall(r'"([^"]*)"', parts)).replace('{origin.Authority}', authority)
    check("default-src 'none'" in policy and 'media-src' not in policy and 'wss://' + authority in policy,
          'Review the current production CSP before testing')
    return policy


def fixture(browser, address, sockets, errors):
    context = browser.new_context(service_workers='block', permissions=[])
    authority = address + ':14433'
    origin = 'https://' + authority
    policy = static_policy(authority)
    files = {'/': ('text/html', b'<!doctype html><meta charset="UTF-8"><link rel="stylesheet" href="/fixture.css">'
                               b'<div id="app"></div><script type="module" src="/fixture.js"></script>'),
             '/fixture.js': ('text/javascript', (ARCHIVE / 'fixture.js').read_bytes()),
             '/fixture.css': ('text/css', (ARCHIVE / 'fixture.css').read_bytes())}

    def handle(route):
        path = route.request.url.removeprefix(origin)
        if route.request.method != 'GET' or path not in files:
            errors.append('unexpected HTTP request')
            return route.abort('blockedbyclient')
        mime, body = files[path]
        route.fulfill(content_type=mime + '; charset=utf-8', body=body,
                      headers={'Content-Security-Policy': policy, 'Cache-Control': 'no-store'})

    def subscribe(ws):
        if sockets is None or sockets or ws.url != 'wss://' + authority + '/api/v1/observation':
            errors.append('unexpected WSS connection')
            return ws.close()
        queue = deque()
        sockets.append((ws, queue))
        ws.on_message(lambda message: queue.append(message))

    context.route('**/*', handle)
    context.route_web_socket('**/*', subscribe)
    page = context.new_page()
    page.on('pageerror', lambda _: errors.append('page error'))
    page.goto(origin + '/', timeout=8000)
    check(page.evaluate('Boolean(window.w4)'), 'isolated fixture failed to load')
    return page


def run(chromium, interfaces, explicit):
    errors, sockets = [], []
    mode = 'explicit IPv4' if explicit else 'default WebRTC'
    # Playwright Chromium on Windows exposes H.264 decode only. Use an isolated Chromium-based
    # Edge context for encoding and leave the receiver's codec settings untouched.
    sender = chromium.launch(channel='msedge', headless=True, args=NETWORK_FLAGS + EXPLICIT)
    receiver = src = dst = None
    try:
        src = fixture(sender, '127.0.0.1', None, errors)
        offer = src.evaluate('ips => w4.createOffer(ips)', interfaces)
        check(offer['peerAddress'] in interfaces, 'unverified host address')
        receiver = chromium.launch(channel='chromium', headless=True, args=NETWORK_FLAGS + (EXPLICIT if explicit else []))
        dst = fixture(receiver, offer['peerAddress'], sockets, errors)
        dst.evaluate('enabled => w4.mount(enabled)', explicit)
        started = time.monotonic()
        requested = accepted = legacy_ready = False
        stamps, colors = set(), set()
        last_frame = None
        while time.monotonic() - started < 13:
            dst.wait_for_timeout(30)
            check(not errors, 'fixture traffic or script violation')
            if not sockets:
                continue
            ws, queue = sockets[0]
            while queue:
                raw = queue.popleft()
                check(isinstance(raw, str) and len(raw.encode()) <= 65536, 'unexpected control frame')
                msg = json.loads(raw)
                if msg == {'type': 'request', 'channelId': 'sample'} and not requested:
                    requested = True
                    ws.send(json.dumps(offer))
                elif msg.get('type') == 'answer' and requested and not accepted and not legacy_ready:
                    check(set(msg) == {'type', 'answerSdp'}, 'unexpected answer fields')
                    if not explicit and 'candidate:' not in msg['answerSdp'].lower():
                        # This Edge fixture has no authenticated peer-reflexive receiver.
                        # An old server's ready must never bypass verify and confirm.
                        check('.local' not in msg['answerSdp'].lower(), 'disclosed masked name')
                        legacy_ready = True
                        ws.send('{"type":"ready"}')
                        continue
                    src.evaluate('sdp => w4.accept(sdp)', msg['answerSdp'])
                    accepted = True
                    ws.send('{"type":"ready"}')
                elif msg.get('type') == 'frame' and accepted:
                    check(set(msg) == {'type', 'rtpTimestamp'} and 0 <= msg['rtpTimestamp'] <= 0xffffffff, 'bad feedback')
                    stamps.add(msg['rtpTimestamp'])
                    last_frame = msg['rtpTimestamp']
                elif msg == {'type': 'heartbeat'} and accepted:
                    ws.send('{"type":"heartbeat"}')
                else:
                    check(msg == {'type': 'stop'}, 'unexpected signal')
            state = dst.evaluate('w4.sample()')
            check(not state['violations'], 'production CSP blocked media or fixture')
            if state['fallback']:
                if legacy_ready and state['fallback'] == 'invalid' and state['cleared'] and not stamps:
                    return mode + ' PASS: unsupported handshake stopped before playback, zero receipts, cleared'
                if not explicit and state['fallback'] == 'address' and not accepted and requested and state['cleared']:
                    return (mode + ' PASS: mDNS=' + str(state['mdns'])
                            + ', no bound candidate, stopped before answer and cleared')
                raise Failure(mode + ' stopped: ' + state['fallback'])
            if state['color'] and state['live']:
                colors.add(state['color'])
            if len(stamps) >= 6 and len(colors) == 2:
                stats = src.evaluate('w4.sent()')
                decoded = dst.evaluate('w4.received()')
                check(decoded['frames'] >= 6 and decoded['h264'] and decoded['silent'], 'decoder or track mismatch')
                check(stats['h264'] and stats['frames'] >= 6 and stats['pair'] and stats['connected']
                      and not stats['failures'] and not stats['violations'], 'sender codec or selected pair mismatch')
                if explicit:
                    check_input(dst, ws, queue, last_frame)
                ws.close(code=1000, reason='stop')
                dst.wait_for_function('w4.sample().cleared && !!w4.sample().fallback', timeout=2500)
                dst.wait_for_timeout(250)
                check(not errors and not queue and len(sockets) == 1 and dst.evaluate('w4.sample().cleared'),
                      'late frames, restart or residual pixels')
                return (mode + ' PASS: same-host UDP pair, ' + str(decoded['frames']) + ' H264 frames decoded, red/blue pixels, '
                        + str(len(stamps)) + ' presented RTP timestamps, CSP, revoke and clear'
                        + (', W5 simulated approval, single gesture, stop and freeze' if explicit else ''))
        raise Failure(mode + ' timed out: requested=' + str(requested) + ', answer=' + str(accepted)
                      + ', colors=' + str(len(colors)) + ', feedback=' + str(len(stamps)))
    finally:
        for page in (dst, src):
            if page and not page.is_closed():
                try:
                    page.evaluate('w4.close()')
                except Exception:
                    pass
        if receiver:
            receiver.close()
        sender.close()


def check_input(page, ws, queue, last_frame):
    # Only DOM events in this isolated page. All WSS messages terminate here, with no input backend.
    operation = '69205d17-cd10-4f0e-95ed-784f4686d81e'
    gesture = """() => {
      const video = document.querySelector('video'), rect = video.getBoundingClientRect()
      video.dispatchEvent(new PointerEvent('pointerdown', { isPrimary: true, pointerId: 1, button: 0, buttons: 1,
        clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2 }))
    }"""

    def expect(kind):
        nonlocal last_frame
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            if not queue:
                page.wait_for_timeout(15)
                continue
            msg = json.loads(queue.popleft())
            if msg.get('type') == 'frame':
                check(set(msg) == {'type', 'rtpTimestamp'} and 0 <= msg['rtpTimestamp'] <= 0xffffffff, 'bad W5 feedback')
                last_frame = msg['rtpTimestamp']
            elif msg == {'type': 'heartbeat'}:
                ws.send('{"type":"heartbeat"}')
            else:
                check(msg.get('type') == kind, 'unexpected W5 message awaiting ' + kind)
                return msg
        raise Failure('no ' + kind + ' in isolated W5 test')

    request = page.locator('[data-testid="input-request"]:enabled')
    request.evaluate('(el) => el.click()', timeout=2000)
    msg = expect('inputRequest')
    check(msg == {'type': 'inputRequest', 'mode': 'left', 'key': 0, 'shift': False,
                  'rtpTimestamp': last_frame}, 'unexpected input request fields')
    first = last_frame
    page.evaluate(gesture)
    page.wait_for_timeout(120)
    ws.send(json.dumps({'type': 'inputApproved', 'operation': operation}))
    page.wait_for_selector('video.interactive', timeout=2000)
    check(not any(json.loads(m)['type'] == 'inputAction' for m in queue), 'pre-approval gesture replayed')
    page.evaluate(gesture)
    page.evaluate(gesture)
    msg = expect('inputAction')
    check(first != last_frame and msg == {'type': 'inputAction', 'operation': operation, 'sequence': 1,
          'action': 'tap', 'x': 0.5, 'y': 0.5, 'rtpTimestamp': last_frame}, 'wrong W5 frame, coordinates or action')
    ws.send(json.dumps({'type': 'inputResult', 'operation': operation, 'sequence': 1, 'ok': True}))
    page.wait_for_selector('[data-testid="input-stop"]:disabled', timeout=2000)
    check(not request.count(), 're-armed before release')
    ws.send('{"type":"inputStopped","released":true}')
    request.evaluate('(el) => el.click()', timeout=2000)
    check(expect('inputRequest')['rtpTimestamp'] == last_frame, 'next request used stale feedback')
    page.evaluate("window.dispatchEvent(new Event('blur'))")
    check(expect('inputStop') == {'type': 'inputStop'}, 'unexpected stop payload')
    ws.send('{"type":"inputStopped","released":false}')
    page.wait_for_selector('[role="alert"]', timeout=2000)
    page.evaluate(gesture)
    check(not request.count() and not page.locator('video.interactive').count(), 'release unknown re-armed input')
    check(all(json.loads(m)['type'] in ('frame', 'heartbeat') for m in queue), 'duplicate W5 action')
    queue.clear()


def probe_reflexive(chromium, interfaces):
    # No audio or video source, no WSS or API, only a candidate-free SDP exchange in memory.
    # A browser peer cannot enforce the server's pre-ICE socket restrictions.
    sender = chromium.launch(channel='msedge', headless=True, args=NETWORK_FLAGS + EXPLICIT)
    receiver = src = dst = None
    errors = []
    try:
        src = fixture(sender, '127.0.0.1', None, errors)
        offer = src.evaluate('ips => w4.createOffer(ips, true)', interfaces)
        check(offer['peerAddress'] in interfaces, 'unverified probe address')
        receiver = chromium.launch(channel='chromium', headless=True, args=NETWORK_FLAGS)
        dst = fixture(receiver, offer['peerAddress'], None, errors)
        answer = dst.evaluate('sdp => w4.probeAnswer(sdp)', offer['offerSdp'])
        check('candidate:' not in answer and '.local' not in answer, 'probe disclosed a candidate')
        src.evaluate('sdp => w4.probeAccept(sdp)', answer)
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            dst.wait_for_timeout(80)
            a, b = (page.evaluate('w4.probeStatus()') for page in (src, dst))
            check(not errors and all(not (p['violations'] or p['frames'] or p['attached']) for p in (a, b)),
                  'unexpected media or traffic during handshake')
            if a['failures'] or b['failures']:
                return ('Probe BLOCKED: ' + a['rejectedPair'] + ', receiver mDNS=' + str(b['mdns'])
                        + ', answer contains zero candidates, no media')
            if all(p['connected'] and p['dtls'] == 'connected' and p['ice'] in ('connected', 'completed') for p in (a, b)):
                check(a['local']['type'] == b['remote']['type'] == 'host' and a['remote']['type'] == 'prflx'
                      and b['local']['type'] == 'host' and a['remote']['port'] == b['local']['port']
                      and a['local']['port'] == b['remote']['port'] and all(c['udp'] for c in
                      (a['local'], a['remote'], b['local'], b['remote'])) and a['local']['bound']
                      and a['remote']['bound'] and b['remote']['bound'], 'probe pair mismatch')
                return ('Probe: no candidates in answer, ICE/DTLS connected, sender host/prflx UDP verified, '
                        + 'receiver mDNS=' + str(b['mdns']) + ', local address visible=' + str(b['local']['bound'])
                        + ', no media; server receive filter untested')
        return 'Probe BLOCKED: default receiver ICE/DTLS timed out, no media'
    finally:
        if receiver:
            receiver.close()
        sender.close()


def main():
    ARCHIVE.mkdir(parents=True)
    print('Archive:', ARCHIVE.relative_to(ROOT), flush=True)
    results = []
    try:
        subprocess.run(['node', '--input-type=module', '-e', BUILD, str(ARCHIVE)], cwd=CLIENT, check=True)
        interfaces = private_interfaces()
        check(interfaces, 'no usable private interface')
        with sync_playwright() as playwright:
            if '--probe-prflx' in sys.argv:
                results.append(probe_reflexive(playwright.chromium, interfaces))
            else:
                for explicit in (False, True):
                    results.append(run(playwright.chromium, interfaces, explicit))
        return 0
    except Exception as exc:
        # Playwright exceptions may contain URLs, candidates or session descriptions.
        line = next((frame.lineno for frame in reversed(traceback.extract_tb(exc.__traceback__))
                     if frame.filename == __file__), 0)
        known = next((message for message in ('H.264 encoder unavailable', 'ICE gathering timed out',
                      'No verified local candidate', 'Invalid observation SDP', 'TypeError', 'ReferenceError',
                      'InvalidStateError', 'NotSupportedError', 'SyntaxError', 'TimeoutError') if message in str(exc)), '')
        results.append('FAIL at line ' + str(line) + ': ' + (str(exc) if isinstance(exc, Failure)
                       else type(exc).__name__ + ' ' + known))
        return 1
    finally:
        print(*results, sep='\n')
        (ARCHIVE / 'result.log').write_text('\n'.join(results) + '\n', encoding='utf-8')


if __name__ == '__main__':
    sys.exit(main())
