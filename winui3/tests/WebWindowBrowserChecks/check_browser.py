"""One Windows host only. See README.md. Never print SDP, addresses or Chromium diagnostics."""
import argparse
import hashlib
import importlib.util
import json
import math
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SPEC = importlib.util.spec_from_file_location('fixture', ROOT / 'web/remote-client/src/observation/check_browser.py')
w4 = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(w4)
check = w4.check
WARMUP = 8


def now():
    # Windows CPython 3.13 and .NET Stopwatch both use the machine QPC.
    return time.perf_counter_ns() / 1e6


def align(page):
    samples = []
    for _ in range(12):
        start = now()
        js = page.evaluate('performance.now()')
        end = now()
        samples.append(((end - start) / 2, (start + end) / 2 - js))
    half, offset = min(samples)
    check(half < 5, 'clock synchronization too slow')
    return offset, half


def percentiles(values):
    return {str(p): round(sorted(values)[math.ceil(p * len(values) / 100) - 1], 2) for p in (50, 95)}


def verify(sent, shown, feedback, stats, offset, start, opened):
    wire = {s['stamp']: s for s in sent}
    check(len(wire) == len(sent), 'duplicate RTP timestamp')
    check(len(feedback) == len(set(feedback)) and len(feedback) >= 12, 'missing or duplicate Vue feedback')
    stamps = [row['stamp'] for row in shown]
    check(set(feedback) <= set(stamps) <= wire.keys(), 'unmatched feedback, video callback or wire timestamp')
    check(len(stamps) == len(set(stamps)), 'duplicate presentation')
    check(feedback == [stamp for stamp in stamps if stamp in set(feedback)], 'out-of-order Vue feedback')
    colors = [3, 1, 2, 4]  # Yellow, red, lime, blue, as drawn by HarmlessCaptureWindow.
    last = 0
    for row in shown:
        source = wire[row['stamp']]
        idx, pattern = source['index'], source['capturedPattern']
        check(idx > last and (row['width'], row['height']) == (1280, 720), 'order or resolution changed')
        check(row['pattern'] == pattern % 16 and row['colors'] == [colors[pattern % 4], colors[(pattern + 1) % 4]],
              f'pixel mismatch at source {idx}, expected {pattern % 16}, got {row["pattern"]} and {row["colors"]}')
        row['index'] = idx
        first_pattern = source['pattern'] - len(source['draws']) + 1
        row['drawToCallbackMs'] = row['seen'] + offset - source['draws'][pattern - first_pattern]
        row['captureToCallbackMs'] = row['seen'] + offset - source['capture']
        check(row['seen'] + offset >= source['encoded'], 'invalid clock mapping')
        last = idx
    stall = sent[0]['stall']
    stalled = sent[stall - 1]
    recovered = sent[stall:]
    check(len(recovered) == 4 and all(r['stamp'] in stamps and r['stamp'] in feedback for r in sent[stall - 1:]),
          'stall/recovery pixels or Vue feedback missing')
    check(stats['localUdp'] and stats['framesDecoded'] >= len(shown) and stats['bytesReceived'] > 0,
          'inbound RTP, DTLS or local pair')
    measured = [row for row in shown if WARMUP < row['index'] < stall]
    check(len(measured) >= 30 and len({row['pattern'] for row in measured}) == 16, 'insufficient sequence coverage')
    duration = (measured[-1]['seen'] - measured[0]['seen']) / 1000
    elapsed = (shown[-1]['seen'] + offset - sent[0]['sent']) / 1000
    return {
        'firstFromMountMs': round(shown[0]['seen'] + offset - start, 2),
        'firstFromOpenMs': round(shown[0]['seen'] + offset - opened, 2),
        'drawToCallbackMs': percentiles([r['drawToCallbackMs'] for r in measured]),
        'captureToCallbackMs': percentiles([r['captureToCallbackMs'] for r in measured]),
        'encoderCallMs': percentiles([r['encodeMs'] for r in sent[WARMUP:stall - 1]]),
        'pacingWaitMs': 80, 'steadyCallbacks': len(measured),
        'effectiveFps': round((len(measured) - 1) / duration, 2),
        'warmupSent': WARMUP, 'sent': len(sent), 'presented': len(shown), 'feedback': len(feedback),
        'notPresented': len(sent) - len(shown), 'steadyNotPresented': stall - 1 - WARMUP - len(measured),
        'stall': {'latestDraw': stalled['pattern'], 'actualPattern': stalled['capturedPattern'],
                  'ageAtSendMs': round(stalled['sent'] - stalled['capture'], 2),
                  'latest': stalled['capturedPattern'] == stalled['pattern'],
                  'nextPatterns': [r['capturedPattern'] for r in recovered],
                  'noReplay': all(r['pattern'] == r['capturedPattern'] for r in recovered)},
        'inboundRtpPayloadKbps': round(stats['bytesReceived'] * 8 / elapsed / 1000, 2),
        'inbound': stats,
    }


def run(chromium, exe, digest, folder, explicit):
    allowed = w4.private_interfaces()
    flags = w4.NETWORK_FLAGS + (w4.EXPLICIT if explicit else [])
    browser = chromium.launch(channel='chromium', headless=True, args=flags)
    report = {'mode': 'explicit-ipv4' if explicit else 'default', 'chromium': browser.version, 'result': 'FAIL'}
    sent, shown, feedback, errors, sockets = [], [], [], [], []
    child = gpu = None
    resources = []
    replies = queue.Queue()

    def read_worker():
        for line in child.stdout:
            replies.put(line)
        replies.put(None)

    def read_gpu():
        for line in gpu.stdout:
            resources.append(json.loads(line))

    def send(command):
        child.stdin.write(command + '\n')
        child.stdin.flush()

    def receive():
        line = replies.get(timeout=12)
        if line is None:
            raise w4.Failure('worker: ' + child.stderr.read(120).strip())
        return json.loads(line)

    def drain():
        while pending:
            msg = json.loads(pending.popleft())
            if msg == {'type': 'heartbeat'}:
                ws.send('{"type":"heartbeat"}')
            else:
                check(set(msg) == {'type', 'rtpTimestamp'} and msg['type'] == 'frame'
                      and type(msg['rtpTimestamp']) is int and 0 <= msg['rtpTimestamp'] <= 0xffffffff,
                      'unexpected message during playback')
                feedback.append(msg['rtpTimestamp'])

    try:
        child = subprocess.Popen([exe, '--window-browser', digest], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                 stderr=subprocess.PIPE, text=True, encoding='utf-8')
        threading.Thread(target=read_worker, daemon=True).start()
        offer = receive()
        check(offer['peerAddress'] in allowed, 'sender is not on this host')
        gpu = subprocess.Popen(['pwsh.exe', '-NoProfile', '-File', HERE / 'sample_gpu.ps1', str(child.pid)],
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        sampler = threading.Thread(target=read_gpu, daemon=True)
        sampler.start()
        deadline = now() + 4500
        while not resources and gpu.poll() is None and now() < deadline:
            time.sleep(0.05)
        page = w4.fixture(browser, offer['peerAddress'], sockets, errors)
        offset, uncertainty = align(page)
        start = now()
        page.evaluate((HERE / 'observe.js').read_text(encoding='utf-8'))
        requested = answered = verifying = ready = False
        while not ready:
            page.wait_for_timeout(15)
            check(now() - start < 15000 and not errors, 'negotiation timeout or unexpected traffic')
            if not sockets:
                continue
            ws, pending = sockets[0]
            state = page.evaluate('w4.sample()')
            check(not state['violations'], 'CSP violation')
            if state['fallback']:
                check(not explicit and requested and not answered and state['fallback'] == 'address'
                      and state['cleared'] and not page.evaluate('probe.rows.length'), 'receiver refused')
                send('stop')
                check(child.wait(timeout=4) == 0, 'refusal cleanup')
                report.update(result='REFUSED_BEFORE_CAPTURE', mdns=state['mdns'])
                return report
            if not pending:
                continue
            msg = json.loads(pending.popleft())
            if msg == {'type': 'request', 'channelId': 'sample'} and not requested:
                ws.send(json.dumps(offer))
                requested = True
                continue
            if requested and not answered and msg.get('type') == 'answer' and set(msg) == {'type', 'answerSdp'}:
                answered = True
                masked = 'a=candidate:' not in msg['answerSdp']
                check(not explicit or not masked, 'explicit case did not negotiate IPv4')
                send(json.dumps(msg['answerSdp']))
                response = receive()
                if masked:
                    check(response == {'type': 'verify'}, 'missing masked transport verification')
                    ws.send(json.dumps(response))
                    verifying = True
                    continue
            elif verifying and msg.get('type') == 'confirm' and set(msg) == {'type', 'port'}:
                check(type(msg['port']) is int and 0 < msg['port'] <= 65535, 'invalid port confirmation')
                send(str(msg['port']))
                response = receive()
            else:
                raise w4.Failure('unexpected handshake signal')
            check(response == {'type': 'ready'}, 'worker not ready')
            report.update(handshake='masked-confirmed' if verifying else 'explicit', mdns=state['mdns'])
            ws.send(json.dumps(response))
            ready = True

        opened = now()
        send('open')
        while True:
            row = receive()
            sent.append(row)
            check(row['index'] == len(sent) and row['pattern'] == len(sent) + (4 if len(sent) >= row['stall'] else 0),
                  'source sequence gap')
            page.wait_for_timeout(15)
            drain()
            check(not errors, 'unexpected page traffic')
            if len(sent) == row['total']:
                break
            send('stall' if len(sent) + 1 == row['stall'] else 'next')
        page.wait_for_function('stamp => probe.rows.at(-1)?.stamp === stamp', arg=sent[-1]['stamp'], timeout=2500)
        page.wait_for_timeout(100)
        drain()
        state = page.evaluate('w4.sample()')
        check(state['live'] and not state['fallback'] and not state['violations'], 'receiver did not stay live')
        shown = page.evaluate('probe.rows')
        decoded = page.evaluate('w4.received()')
        stats = page.evaluate('probe.stats()')
        check(decoded['h264'] and decoded['silent'] and stats, 'H264, video-only or inbound statistics')
        end_offset, end_error = align(page)
        check(abs(end_offset - offset) <= uncertainty + end_error + 1, 'browser clock drift')
        report['clockHalfRttMs'] = round(uncertainty, 3)
        report['clockDriftMs'] = round(end_offset - offset, 3)
        drain()
        send('stop')
        released = receive()
        check(released['type'] == 'released', 'worker release')
        report.update(openedAt=opened, releasedAt=released['releasedAt'])
        page.wait_for_timeout(500)
        check(len(shown) == page.evaluate('probe.rows.length') and not any(
            json.loads(m)['type'] == 'frame' for m in pending), 'late frame or feedback after sender stopped')
        ws.close(code=1000, reason='stop')
        page.wait_for_function('w4.sample().cleared && !!w4.sample().fallback && probe.closed()', timeout=2500)
        page.wait_for_timeout(3000)
        # A counter provider can be slower than the video teardown. Wait for a sample
        # taken at least two seconds after release, bounded below the worker deadline.
        while gpu.poll() is None and now() - released['releasedAt'] < 7000 and not any(
                r.get('ms', 0) >= released['releasedAt'] + 2000 for r in resources):
            page.wait_for_timeout(100)
        send('exit')
        check(child.wait(timeout=5) == 0, 'worker exit')
        state = page.evaluate('w4.sample()')
        check(not errors and len(sockets) == 1 and state['cleared'] and not state['violations'] and
              len(shown) == page.evaluate('probe.rows.length') and not any(json.loads(m)['type'] == 'frame' for m in pending),
              'late frame, reconnect, residual video or CSP violation')
        report.update(released=True, noLateFrames=True, cleared=True)
        report.update(verify(sent, shown, feedback, stats, offset, start, opened))
        check(report['stall']['noReplay'], 'replayed backlog after stall')
        check(report['stall']['latest'], 'STALE_AFTER_STALL')
        report['result'] = 'PASS'
        return report
    except Exception as exc:
        report['failure'] = str(exc) if isinstance(exc, w4.Failure) else type(exc).__name__
        raise
    finally:
        if child and child.poll() is None:
            child.stdin.close()
            try:
                child.wait(timeout=5)
            except subprocess.TimeoutExpired:
                subprocess.run(['taskkill.exe', '/PID', str(child.pid), '/T', '/F'], capture_output=True)
                child.wait(timeout=5)
        browser.close()
        if gpu:
            try:
                gpu.wait(timeout=8)
            except subprocess.TimeoutExpired:
                gpu.kill()
                gpu.wait()
            sampler.join(timeout=2)
            report['resourceSamples'] = resources
            if 'releasedAt' in report:
                report['beforeCapture'] = next((r for r in resources if r.get('ms', math.inf) < opened), None)
                report['afterRelease'] = next((r for r in reversed(resources) if r.get('ms', 0) > released['releasedAt']), None)
                report['afterExit'] = next((r for r in resources if 'exitGpuInstances' in r), None)
                active = [r for r in resources if opened < r.get('ms', 0) < released['releasedAt']]
                report['peakBytes'] = {k: max((r[k] for r in active if r.get(k) is not None), default=None)
                                       for k in ('dedicatedBytes', 'sharedBytes', 'privateBytes', 'workingSetBytes')}
                engines = [r for r in active if r['encodeEngines'] == 1 and r['engineClock100ns']]
                if len(engines) > 1:
                    elapsed = engines[-1]['engineClock100ns'] - engines[0]['engineClock100ns']
                    busy = engines[-1]['videoEncodeRunning100ns'] - engines[0]['videoEncodeRunning100ns']
                    if elapsed > 0 and 0 <= busy <= elapsed:
                        report['videoEncodePercent'] = round(100 * busy / elapsed, 3)
                if report['afterExit'] and report['afterExit']['exitGpuInstances']:
                    report.update(result='FAIL', resourceFailure='capture PID retained GPU resources after exit')
        evidence = dict(report, source=sent, video=shown, acknowledgements=feedback)
        (folder / (report['mode'] + '.json')).write_text(json.dumps(evidence, indent=2), encoding='utf-8')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('exe', type=Path)
    parser.add_argument('native_sha256')
    parser.add_argument('--client', type=Path, default=w4.CLIENT, help='Already installed Vite/Vue toolchain')
    args = parser.parse_args()
    exe = args.exe.resolve(strict=True)
    check(exe.name == 'WebWindowBrowserChecks.exe', 'unexpected test executable')
    digest = args.native_sha256.upper()
    check(hashlib.sha256((exe.parent / 'YomoriSkydive.dll').read_bytes()).hexdigest().upper() == digest, 'native hash')
    folder = (ROOT.parent if ROOT.name == 'snapshot' else ROOT / 'winui3/tests/build') / ('window-browser-run-' + str(time.time_ns()))
    folder.mkdir(parents=True)
    print(folder, flush=True)
    w4.ARCHIVE = folder / 'fixture'
    check('configFile: false' in w4.BUILD and "entry: 'src/observation/browser.ts'" in w4.BUILD,
          'review fixture build before using the snapshot')
    build = w4.BUILD.replace('configFile: false', '''configFile: false,
      root: process.argv[2], resolve: { alias: { vue: process.argv[3] } }''')
    build = build.replace("entry: 'src/observation/browser.ts'", "entry: process.argv[2] + '/src/observation/browser.ts'")
    vue = args.client / 'node_modules/vue/dist/vue.runtime.esm-bundler.js'
    subprocess.run(['node', '--input-type=module', '-e', build, str(w4.ARCHIVE), str(w4.CLIENT), vue.as_posix()],
                   cwd=args.client, check=True)
    failed = False
    with w4.sync_playwright() as playwright:
        for explicit in (False, True):
            try:
                report = run(playwright.chromium, exe, digest, folder, explicit)
                failed |= report['result'] != 'PASS'
                print(json.dumps({k: v for k, v in report.items() if k != 'resourceSamples'}), flush=True)
            except Exception as exc:
                failed = True
                print('explicit' if explicit else 'default', 'FAIL', str(exc) if isinstance(exc, w4.Failure)
                      else type(exc).__name__, flush=True)
    return int(failed)


if __name__ == '__main__':
    sys.exit(main())
