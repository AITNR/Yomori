"""Same-host default Chromium only. All HTTPS/WSS requests end in Playwright."""
import importlib.util
import json
import shutil
import subprocess
import sys
import time
import traceback

from build import ARCHIVE, HERE, build_go, replace

spec = importlib.util.spec_from_file_location('media', HERE.parent / 'check_browser.py')
media = importlib.util.module_from_spec(spec)
spec.loader.exec_module(media)
w4 = media.w4
w4.ARCHIVE = ARCHIVE
check = w4.check


def build_vue():
    # Resolve only receiver.ts's masked transport import to the test wrapper.
    # The wrapper itself imports an unchanged copy of the production module.
    for dependency in ('receiver.ts', 'input.ts', 'sdp.ts', 'gesture.ts', 'masked.ts'):
        shutil.copyfile(w4.CLIENT / 'src/observation' / dependency, ARCHIVE / dependency)
    shutil.copyfile(HERE / 'proof.ts', ARCHIVE / 'proof.ts')
    subprocess.run(['node', str(w4.CLIENT / 'node_modules/typescript/bin/tsc'), '--strict', '--noEmit',
                    '--target', 'es2022', '--moduleResolution', 'bundler', '--module', 'esnext',
                    '--skipLibCheck', 'receiver.ts', 'proof.ts'], cwd=ARCHIVE, check=True, timeout=45)
    build = replace(w4.BUILD, 'plugins: [vue()]', '''plugins: [vue(), {
      name: 'isolated-proof', enforce: 'pre',
      resolveId(source, importer) {
        if (source === './masked' && importer?.replaceAll(String.fromCharCode(92), '/') === process.argv[2])
          return process.argv[3]
      }}]''')
    subprocess.run(['node', '--input-type=module', '-e', build, str(ARCHIVE),
                    (w4.CLIENT / 'src/observation/receiver.ts').as_posix(), (ARCHIVE / 'proof.ts').as_posix()],
                   cwd=w4.CLIENT, check=True, timeout=60)
    check('invalid proof' in (ARCHIVE / 'fixture.js').read_text(encoding='utf-8'), 'missing fixture adapter')


def run(browser, exe, ip, scenario):
    errors, sockets = [], []
    page = w4.fixture(browser, ip, sockets, errors)
    sender = subprocess.Popen([exe], cwd=ARCHIVE, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL, text=True, encoding='utf-8')

    def command(line):
        sender.stdin.write(line + '\n')
        sender.stdin.flush()
        return sender.stdout.readline().strip()

    try:
        offer = json.loads(command(ip))
        check(offer['peerAddress'] == ip and offer['type'] == 'offer', 'unexpected peer')
        page.evaluate('w4.mount(false)')
        sent, shown, colors = set(), set(), set()
        stage = 'request'
        heartbeats = 0
        drain_since = None
        deadline = time.monotonic() + 14
        next_frame = 0
        while time.monotonic() < deadline:
            page.wait_for_timeout(25)
            check(not errors, 'page or traffic error')
            state = page.evaluate('w4.sample()')
            check(not state['violations'], 'CSP violation')
            check(not state['fallback'], 'receiver stopped at ' + stage + ' / ' + state['fallback'])
            if not sockets:
                continue
            ws, queue = sockets[0]
            while queue:
                raw = queue.popleft()
                check(isinstance(raw, str) and len(raw.encode()) <= 65536, 'oversized message')
                msg = json.loads(raw)
                if msg == {'type': 'request', 'channelId': 'sample'} and stage == 'request':
                    ws.send(json.dumps(offer))
                    stage = 'answer'
                elif msg.get('type') == 'answer' and stage == 'answer':
                    answer = msg['answerSdp']
                    check(set(msg) == {'type', 'answerSdp'} and 'candidate:' not in answer.lower()
                          and '.local' not in answer.lower() and state['mdns'], 'answer disclosed candidate or mDNS absent')
                    if scenario == 'wrong fingerprint':
                        prefix, digest = answer.split('a=fingerprint:sha-256 ')
                        answer = prefix + 'a=fingerprint:sha-256 ' + ('0' if digest[0] != '0' else '1') + digest[1:]
                    if scenario == 'wrong ICE generation':
                        prefix, fragment = answer.split('a=ice-ufrag:')
                        answer = prefix + 'a=ice-ufrag:' + ('a' if fragment[0] != 'a' else 'b') + fragment[1:]
                    result = command(json.dumps(answer))
                    if scenario == 'wrong ICE generation':
                        denied = result.split()
                        check(len(denied) == 6 and denied[:4] == ['denied', '0', '0', 'false']
                              and denied[4] != 'connected' and denied[5] == 'false', 'unexpected ICE admission')
                        return denied_and_cleared(page, ws, sender, errors, scenario)
                    if scenario == 'wrong fingerprint':
                        denied = result.split()
                        check(len(denied) == 6 and denied[0] == 'denied' and int(denied[1]) > 0
                              and denied[2:4] == ['0', 'false'] and denied[4] in ('failed', 'closed')
                              and denied[5] == 'true', 'expected DTLS certificate mismatch')
                        return denied_and_cleared(page, ws, sender, errors, scenario)
                    check(result == 'verify', 'Pion rejected before port confirmation')
                    ws.send('{"type":"verify"}')
                    stage = 'confirm'
                elif msg.get('type') == 'confirm' and stage == 'confirm':
                    port = msg['port']
                    evidence = page.evaluate('window.evidence')
                    check(set(msg) == {'type', 'port'} and type(port) is int and 0 < port < 65536
                          and evidence['cert'] and evidence['paired'] and not evidence['changed'] and not sent,
                          'unverified port report')
                    check(page.evaluate('w4.received()')['frames'] == 0 and state['cleared'], 'premature decoder')
                    if scenario == 'revoke before confirm':
                        page.evaluate('w4.close()')
                        page.wait_for_function('w4.sample().cleared && w4.sample().fallback === "revoked"', timeout=1500)
                        page.wait_for_timeout(100)
                        check([json.loads(m) for m in queue] == [{'type': 'stop'}], 'missing page withdrawal')
                        sender.stdin.close()
                        stopped = sender.stdout.readline().split()
                        check(stopped[0] == 'stopped' and int(stopped[1]) > 0 and stopped[2:] == ['0', '0']
                              and sender.wait(timeout=3) == 0 and not errors,
                              'media before confirmation')
                        return 'PASS revoke before confirm, zero media, worker stopped, page cleared'
                    if scenario == 'wrong port':
                        denied = command('confirm ' + str(port % 65535 + 1)).split()
                        check(len(denied) == 3 and denied[0] == 'denied' and int(denied[1]) > 0 and denied[2] == '0',
                              'mismatched selected port did not close')
                        return denied_and_cleared(page, ws, sender, errors, scenario)
                    result = command('confirm ' + str(port))
                    check(result == 'ready', 'port conflict')
                    ws.send('{"type":"ready"}')
                    stage = 'live'
                elif msg.get('type') == 'frame' and stage == 'live':
                    check(set(msg) == {'type', 'rtpTimestamp'} and type(msg['rtpTimestamp']) is int
                          and msg['rtpTimestamp'] in sent, 'unmatched RTP timestamp')
                    shown.add(msg['rtpTimestamp'])
                    if drain_since is not None:
                        drain_since = time.monotonic()
                elif msg == {'type': 'heartbeat'} and stage == 'live':
                    heartbeats += 1
                    ws.send('{"type":"heartbeat"}')
                else:
                    raise w4.Failure('unexpected WSS message at ' + stage)
            if stage != 'live':
                continue
            if state['live']:
                pixel = page.evaluate(media.PIXEL)
                if pixel is not None and (pixel < 40 or pixel > 170):
                    colors.add(pixel > 170)
            if heartbeats and len(shown) >= 6 and len(colors) == 2:
                # Finish matching feedback from the last burst before withdrawing.
                # Do not discard queued messages or count an in-flight presentation
                # as a post-withdrawal callback. No new frame is sent in this phase.
                if drain_since is None:
                    drain_since = time.monotonic()
                if time.monotonic() - drain_since < 0.4:
                    continue
                stats = page.evaluate('w4.received()')
                evidence = page.evaluate('window.evidence')
                if queue:
                    continue
                check(stats['h264'] and stats['silent'] and stats['frames'] >= 6 and not evidence['changed']
                      and evidence['checks'] >= 6, 'codec/track/selection')
                reply = command('stop').split()
                check(sender.wait(timeout=3) == 0 and len(reply) == 4 and reply[0] == 'stopped'
                      and int(reply[1]) > 0 and int(reply[2]) >= len(sent) and int(reply[3]) == len(sent), 'release')
                ws.close(code=1000, reason='stop')
                page.wait_for_function('w4.sample().cleared && !!w4.sample().fallback', timeout=2500)
                page.wait_for_timeout(300)
                check(not errors and len(sockets) == 1, 'unexpected traffic or reconnect after withdrawal')
                check(not queue, 'late WSS message after withdrawal')
                check(page.evaluate('w4.sample().cleared'), 'residual pixels after withdrawal')
                return (f"PASS {scenario}, masked UDP hosts {evidence['masked']}, ports {evidence['ports']}, "
                        f"authenticated checks {reply[1]}, one host/prflx pair, DTLS both ways, SRTP packets {reply[2]}, "
                        f"H264 decoded {stats['frames']}, matching feedback {len(shown)}, 720p black/bright, "
                        f"pair rechecks {evidence['checks']}, heartbeat, revoked and cleared")
            if time.monotonic() >= next_frame:
                stamp = command('send')
                check(stamp.isascii() and stamp.isdecimal() and 0 <= int(stamp) <= 0xffffffff
                      and int(stamp) not in sent, 'invalid marker receipt')
                sent.add(int(stamp))
                next_frame = time.monotonic() + .125
        raise w4.Failure(f'timeout at {stage}, sent {len(sent)}, shown {len(shown)}')
    finally:
        if sender.poll() is None:
            sender.stdin.close()
            try:
                sender.wait(timeout=2)
            except subprocess.TimeoutExpired:
                sender.kill()
                sender.wait()
        page.context.close()


def denied_and_cleared(page, ws, sender, errors, scenario):
    check(sender.wait(timeout=3) == 0, 'failed worker release')
    ws.close(code=1000, reason='stop')
    page.wait_for_function('w4.sample().cleared && !!w4.sample().fallback', timeout=2500)
    page.wait_for_timeout(200)
    check(not errors and page.evaluate('w4.sample().cleared && !w4.sample().violations.length'), 'residual media')
    ice = 'no authenticated endpoint' if scenario == 'wrong ICE generation' else 'authenticated ICE'
    return f'PASS {scenario}, {ice}, zero media, worker stopped, page cleared'


def main():
    results = []
    try:
        exe = build_go()
        build_vue()
        private = media.physical_private_interface()
        with w4.sync_playwright() as playwright:
            browser = playwright.chromium.launch(channel='chromium', headless=True, args=w4.NETWORK_FLAGS)
            try:
                results.append('Chromium ' + browser.version + ', default WebRTC privacy, intercepted HTTPS/WSS')
                for scenario in ('default Chromium', 'wrong fingerprint', 'wrong port', 'revoke before confirm',
                                 'wrong ICE generation'):
                    results.append(run(browser, exe, private, scenario))
            finally:
                browser.close()
        return 0
    except Exception as exc:
        # Browser errors and pipe messages can contain SDP, addresses and keys.
        line = next((f.lineno for f in reversed(traceback.extract_tb(exc.__traceback__)) if f.filename == __file__), 0)
        results.append(f'FAIL line {line} ' + (str(exc) if isinstance(exc, w4.Failure) else type(exc).__name__))
        return 1
    finally:
        print(*results, sep='\n')
        (ARCHIVE / 'result.log').write_text('\n'.join(results) + '\n', encoding='utf-8')


if __name__ == '__main__':
    sys.exit(main())
