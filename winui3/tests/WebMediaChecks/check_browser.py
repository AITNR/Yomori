"""Run after building WebMediaChecks in Release. Pass its EXE as the first argument.

This check replays generated solid colors on one host using the W4 receiver,
production CSP and intercepted HTTP/WSS fixture, with no web listener or camera.
The default run requires masked local hosts and an actual Pion handshake. Use
--explicit-ipv4 only for the separate legacy browser configuration.
"""
import importlib.util
import json
import subprocess
import sys
import time
import traceback
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SOURCE = ROOT / 'web/remote-client/src/observation/check_browser.py'
SPEC = importlib.util.spec_from_file_location('w4_fixture', SOURCE)
w4 = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(w4)
w4.ARCHIVE = HERE / 'obj' / ('browser-' + str(time.time_ns()))
PIXEL = """() => {
  const video = document.querySelector('video')
  if (video.readyState < 2 || video.videoWidth !== 1280 || video.videoHeight !== 720) return null
  const ctx = document.createElement('canvas').getContext('2d')
  ctx.drawImage(video, 640, 360, 1, 1, 0, 0, 1, 1)
  return ctx.getImageData(0, 0, 1, 1).data[0]
}"""

# Only fixed labels are safe to keep in the report. Failure messages assembled
# from browser, SDP or process state can contain addresses, credentials or other
# diagnostic data.
SAFE_FAILURE_MESSAGES = frozenset({
    'invalid port hint or leaked candidate',
    'pinned socket or DTLS failed',
    'unexpected peer change',
    'lost selected pair',
    'unmatched RTP timestamp',
    'pair, DTLS or decode timeout',
    'need exactly one preferred physical private IPv4',
    'media worker release',
    'residual media or reconnect',
    'late activity after stop',
    'message after server withdrawal',
    'missing withdrawal',
    'premature presentation or decode',
    'non-local endpoint',
    'test worker release',
    'unexpected page traffic',
    'CSP violation',
    'explicit handshake',
    'candidate disclosed or masking absent',
    'unexpected media admission',
    'Pion refused before confirmation',
    'invalid confirmation',
    'wrong port admitted',
    'port conflict',
    'timestamp absent from wire receipts',
    'codec/track',
    'incompatible options',
})


def safe_failure_message(exc):
    if not isinstance(exc, w4.Failure):
        return type(exc).__name__
    try:
        message = str(exc)
    except Exception:
        return type(exc).__name__
    return message if message in SAFE_FAILURE_MESSAGES else type(exc).__name__


def probe_bound_host(page, address, offer, command):
    # The same-machine fixture injects the authenticated address normally supplied
    # by HTTPS. It does not exercise actual HTTPS authentication or production WSS.
    response = page.evaluate((HERE / 'probe_bound_host.js').read_text(encoding='utf-8'), offer)
    w4.check(not response.get('blocked'), 'refused, UDP hosts ' + str(response.get('count')) +
             ', unique ports ' + str(response.get('ports')) + ', masked ' + str(response.get('mdns')))
    port, description = response['port'], response['description']
    w4.check(type(port) is int and 0 < port < 65536 and '.local' not in description and
             'candidate:' not in description, 'invalid port hint or leaked candidate')
    candidate = f'a=candidate:1 1 udp 2130706431 {address} {port} typ host\r\n'
    answer = description.replace('a=end-of-candidates\r\n', '') + candidate + 'a=end-of-candidates\r\n'
    w4.check(command(json.dumps(answer)) == 'ready', 'pinned socket or DTLS failed')
    sent, colors = set(), set()
    for _ in range(60):
        page.wait_for_timeout(125)
        state = page.evaluate('boundStatus()')
        w4.check(not state['changed'], 'unexpected peer change')
        if not state['verified']:
            w4.check(not sent, 'lost selected pair')
            continue
        shown = set(state['stamps'])
        w4.check(shown.issubset(sent), 'unmatched RTP timestamp')
        pixel = page.evaluate(PIXEL)
        if pixel is not None and (pixel < 40 or pixel > 170):
            colors.add(pixel > 170)
        if len(shown) >= 6 and len(colors) == 2 and state['h264'] and state['frames'] >= 6:
            command('stop')
            page.evaluate('boundClose()')
            page.wait_for_function('document.querySelector("video").srcObject === null')
            print('Single browser candidate',
                  'default mDNS, single host/host UDP pair, bound port, DTLS', state['dtls'],
                  'H264 frames', state['frames'], 'matched RTP timestamps', len(shown), 'black/bright 720p')
            return
        sent.add(int(command('send')))
    raise w4.Failure('pair, DTLS or decode timeout')


def physical_private_interface():
    # One approved local target, never try other addresses on handshake failure.
    local = subprocess.run(['pwsh.exe', '-NoProfile', '-Command',
                            'Get-NetAdapter -Physical | Where-Object Status -eq Up | '
                            'ForEach-Object { Get-NetIPAddress -InterfaceIndex $_.InterfaceIndex '
                            '-AddressFamily IPv4 -AddressState Preferred } | Where-Object SkipAsSource -eq $false | '
                            'Select-Object -ExpandProperty IPAddress'],
                           check=True, capture_output=True, text=True, timeout=20)
    private = [ip for ip in w4.private_interfaces() if ip in local.stdout.splitlines()]
    w4.check(len(private) == 1, 'need exactly one preferred physical private IPv4')
    return private[0]


def changed_field(sdp, name):
    head, rest = sdp.split(name)
    return head + name + ('1' if rest[0] != '1' else '0') + rest[1:]


def run(browser, exe, address, scenario):
    explicit = scenario == 'explicit IPv4'
    errors, sockets = [], []
    page = w4.fixture(browser, address, sockets, errors)
    sender = subprocess.Popen([exe, '--browser'], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL, text=True, encoding='utf-8')

    def command(value):
        sender.stdin.write(value + '\n')
        sender.stdin.flush()
        return sender.stdout.readline().strip()

    def finish(ws, queue, withdrawn=False):
        w4.check(sender.wait(timeout=3) == 0, 'media worker release')
        if not withdrawn:
            ws.close(code=1000, reason='stop')
        page.wait_for_function('w4.sample().cleared && !!w4.sample().fallback', timeout=2500)
        page.wait_for_timeout(300)
        state = page.evaluate('w4.sample()')
        w4.check(not errors and len(sockets) == 1 and state['cleared'] and not state['violations'], 'residual media or reconnect')
        late = [json.loads(m) for m in queue]
        w4.check(late == [] or late == [{'type': 'stop'}], 'late activity after stop')
        if scenario in ('default Chromium', 'explicit IPv4'):
            w4.check(not late, 'message after server withdrawal')
        if withdrawn:
            w4.check(late == [{'type': 'stop'}], 'missing withdrawal')
        return f'PASS {scenario}, worker stopped and page cleared'

    def before_ready():
        state = page.evaluate('w4.sample()')
        w4.check(state['cleared'] and not state['live'] and not state['violations'] and not state['fallback']
                 and page.evaluate('w4.received()')['frames'] == 0, 'premature presentation or decode')

    try:
        offer = json.loads(command(address))
        w4.check(offer['type'] == 'offer' and offer['peerAddress'] == address, 'non-local endpoint')
        if scenario == 'probe':
            probe_bound_host(page, address, offer['offerSdp'], command)
            w4.check(sender.wait(timeout=3) == 0 and not errors, 'test worker release')
            return 'PASS separate bound-host probe'
        page.evaluate('w4.mount(false)')
        sent, shown, colors = set(), set(), set()
        stage = 'request'
        heartbeats = 0
        drain_since = None
        start = next_frame = time.monotonic()
        while time.monotonic() - start < 15:
            page.wait_for_timeout(25)
            w4.check(not errors, 'unexpected page traffic')
            state = page.evaluate('w4.sample()')
            w4.check(not state['violations'], 'CSP violation')
            w4.check(not state['fallback'], 'stopped during ' + stage + ' / ' + state['fallback'])
            if not sockets:
                continue
            socket, pending = sockets[0]
            while pending:
                raw = pending.popleft()
                w4.check(isinstance(raw, str) and len(raw.encode()) <= 65536, 'bad control frame')
                message = json.loads(raw)
                kind = message['type']
                if message == {'type': 'request', 'channelId': 'sample'} and stage == 'request':
                    socket.send(json.dumps(offer))
                    stage = 'answer'
                elif kind == 'answer' and stage == 'answer':
                    w4.check(set(message) == {'type', 'answerSdp'}, 'unexpected answer fields')
                    answer = message['answerSdp']
                    before_ready()
                    if explicit:
                        w4.check('a=candidate:' in answer and command(json.dumps(answer)) == 'ready', 'explicit handshake')
                        socket.send('{"type":"ready"}')
                        stage = 'live'
                        continue
                    w4.check('candidate' not in answer.lower() and '.local' not in answer.lower()
                             and page.evaluate('w4.sample().mdns'), 'candidate disclosed or masking absent')
                    if scenario == 'old server':
                        socket.send('{"type":"ready"}')
                        page.wait_for_function('w4.sample().fallback === "invalid"', timeout=1500)
                        sender.stdin.close()
                        return finish(socket, pending, withdrawn=True)
                    if scenario == 'wrong fingerprint':
                        answer = changed_field(answer, 'a=fingerprint:sha-256 ')
                    if scenario == 'wrong ICE generation':
                        answer = changed_field(answer, 'a=ice-ufrag:')
                    reply = command(json.dumps(answer))
                    if scenario in ('wrong fingerprint', 'wrong ICE generation'):
                        w4.check(reply == 'denied', 'unexpected media admission')
                        return finish(socket, pending)
                    w4.check(reply == 'verify', 'Pion refused before confirmation')
                    before_ready()
                    socket.send('{"type":"verify"}')
                    stage = 'confirm'
                elif kind == 'confirm' and stage == 'confirm':
                    port = message['port']
                    w4.check(set(message) == {'type', 'port'} and type(port) is int and 0 < port < 65536,
                             'invalid confirmation')
                    before_ready()
                    if scenario == 'revoke before confirm':
                        page.evaluate('w4.close()')
                        page.wait_for_function('w4.sample().fallback === "revoked"', timeout=1500)
                        sender.stdin.close()
                        return finish(socket, pending, withdrawn=True)
                    if scenario == 'wrong port':
                        w4.check(command('confirm ' + str(port % 65535 + 1)) == 'denied', 'wrong port admitted')
                        return finish(socket, pending)
                    w4.check(command('confirm ' + str(port)) == 'ready', 'port conflict')
                    before_ready()
                    socket.send('{"type":"ready"}')
                    stage = 'live'
                elif kind == 'frame' and stage == 'live':
                    w4.check(set(message) == {'type', 'rtpTimestamp'} and message['rtpTimestamp'] in sent,
                             'timestamp absent from wire receipts')
                    shown.add(message['rtpTimestamp'])
                    if drain_since is not None:
                        drain_since = time.monotonic()
                elif message == {'type': 'heartbeat'} and stage == 'live':
                    heartbeats += 1
                    socket.send('{"type":"heartbeat"}')
                else:
                    raise w4.Failure('unexpected signal during ' + stage)
            if stage != 'live':
                continue
            if state['live']:
                pixel = page.evaluate(PIXEL)
                if pixel is not None and (pixel < 40 or pixel > 170):
                    colors.add(pixel > 170)
            if heartbeats and len(shown) >= 6 and len(colors) == 2:
                # Drain and validate in-flight presentations before testing late feedback.
                if drain_since is None:
                    drain_since = time.monotonic()
                if time.monotonic() - drain_since < .4:
                    continue
                stats = page.evaluate('w4.received()')
                if pending:
                    continue
                w4.check(stats['h264'] and stats['silent'] and stats['frames'] >= 6, 'codec/track')
                command('stop')
                return (finish(socket, pending) + f", H264 decoded {stats['frames']}, confirmed RTP timestamps {len(shown)}, "
                        '720p black/bright, silent, heartbeat')
            if time.monotonic() >= next_frame:
                sent.add(int(command('send')))
                next_frame = time.monotonic() + .125
        raise w4.Failure(f'timeout during {stage}, sent {len(sent)}, shown {len(shown)}, colors {len(colors)}')
    finally:
        if sender.poll() is None:
            sender.stdin.close()
            try:
                sender.wait(timeout=3)
            except subprocess.TimeoutExpired:
                sender.kill()
                sender.wait()
        page.context.close()


def main():
    args = [a for a in sys.argv[1:] if a not in ('--probe-bound-host', '--explicit-ipv4')]
    exe = Path(args[0]).resolve() if args else HERE / 'bin/Release/net8.0-windows/WebMediaChecks.exe'
    w4.ARCHIVE.mkdir(parents=True)
    print('Archive', w4.ARCHIVE.relative_to(ROOT), flush=True)
    results = []
    try:
        subprocess.run(['node', '--input-type=module', '-e', w4.BUILD, str(w4.ARCHIVE)], cwd=w4.CLIENT, check=True, timeout=60)
        address = physical_private_interface()
        explicit = '--explicit-ipv4' in sys.argv
        scenarios = ('explicit IPv4',) if explicit else ('default Chromium', 'old server', 'wrong port',
                                                         'revoke before confirm', 'wrong fingerprint', 'wrong ICE generation')
        if '--probe-bound-host' in sys.argv:
            w4.check(not explicit, 'incompatible options')
            scenarios = ('probe',)
        with w4.sync_playwright() as playwright:
            browser = playwright.chromium.launch(channel='chromium', headless=True,
                                                 args=w4.NETWORK_FLAGS + (w4.EXPLICIT if explicit else []))
            try:
                results.append('Chromium ' + browser.version + (', explicit IPv4' if explicit else ', default WebRTC privacy'))
                for scenario in scenarios:
                    results.append(run(browser, exe, address, scenario))
            finally:
                browser.close()
        return 0
    except Exception as exc:
        # Never emit ICE credentials, SDP, host addresses or browser diagnostics.
        line = next((f.lineno for f in reversed(traceback.extract_tb(exc.__traceback__)) if f.filename == __file__), 0)
        results.append(f'FAIL line {line} ' + safe_failure_message(exc))
        return 1
    finally:
        print(*results, sep='\n')
        (w4.ARCHIVE / 'result.log').write_text('\n'.join(results) + '\n', encoding='utf-8')


if __name__ == '__main__':
    sys.exit(main())
