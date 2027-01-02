"""Real Control observers with a loopback test peer. Never execute a received command."""
import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hmac
import json
import os
import random
import select
import socket
import subprocess
import threading
import uuid

from .evidence import require


@contextmanager
def viewer(control, mode):
    args = [str(control.client), control.root.name, mode]
    if mode == 'view-requests':
        args.append(control.epoch)
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                          encoding='utf-8', cwd=control.client.parent) as child:
        watchdog = threading.Timer(120 if mode == 'view-requests' else 25, child.kill)
        watchdog.start()
        try:
            yield child
        finally:
            watchdog.cancel()
            if child.poll() is None:
                child.kill()
            child.wait(timeout=10)


def sample(reply, epoch, initial, previous):
    snap = reply['Snapshot']
    require(reply['Error'] is None and reply['Position'] == snap['Position'] and
            snap['Position']['Epoch'] == epoch, 'snapshot-epoch')
    settings = snap['Settings']
    version = settings['Revision']
    delta = version - initial['Revision']
    require(type(version) is int and version >= previous and 0 <= delta <= 8 and
            settings['Notifications'] is (initial['Notifications'] ^ bool(delta % 2)), 'snapshot-order')
    return version


def concurrent_control_checks(control, initial):
    settings = initial['Settings']
    barrier = threading.Barrier(5, timeout=30)

    def read_many():
        revision = settings['Revision']
        try:
            with viewer(control, 'view-requests') as child:
                for i in range(1020):
                    if i in (20, 520):
                        barrier.wait()
                    child.stdin.write('{"Method":"snapshot"}' + chr(10))
                    child.stdin.flush()
                    revision = sample(json.loads(child.stdout.readline()), control.epoch, settings, revision)
                child.stdin.close()
                require(child.wait(timeout=10) == 0, 'reader-exit')
                return i + 1 - 20, revision
        except BaseException:
            barrier.abort()
            raise

    with ThreadPoolExecutor(max_workers=4) as pool:
        readers = [pool.submit(read_many) for _ in range(4)]
        try:
            barrier.wait()
            for i in range(8):
                control.call('settings', Revision=settings['Revision'] + i, Operation=str(uuid.uuid4()),
                             Enabled=settings['Notifications'] ^ (i % 2 == 0))
            # Even a fast reader must take the second half after the final write.
            barrier.wait()
            results = [reader.result() for reader in readers]
        except BaseException:
            barrier.abort()
            raise
    final = control.snapshot()
    require(final['Position']['Epoch'] == control.epoch and final['Settings'] ==
            dict(settings, Revision=settings['Revision'] + 8), 'settings-final')
    require(all(count == 1000 and version == settings['Revision'] + 8 for count, version in results), 'reader-gap')
    return dict(clients=len(results), samplesPerClient=results[0][0], snapshots=sum(n for n, _ in results),
                writes=final['Settings']['Revision'] - settings['Revision'], readersSawChange=len(results),
                finalStateRestored=True)


def provision(root):
    key = os.urandom(32)
    with socket.socket() as probe:
        for port in random.sample(range(23201, 24000), 32):
            try:
                probe.bind(('127.0.0.1', port))
                break
            except OSError:
                continue
        else:
            raise RuntimeError('loopback-busy')
    for name, value in [('agent.key', base64.b64encode(key).decode('ascii')),
                        ('agent-target.json', json.dumps(dict(Channel='test', Account='fixture', Session=42, Port=port)))]:
        with (root / name).open('x', encoding='ascii') as stream:
            stream.write(value)
    manifest = root / 'config.json'
    config = json.loads(manifest.read_text(encoding='utf-8-sig'))
    config.setdefault('rdp', {})['channels'] = [dict(id='test', enabled=True, host='127.0.0.1', user='fixture',
        name='isolated', desktop_width=1280, desktop_height=720, agent_port=port)]
    manifest.write_text(json.dumps(config), encoding='utf-8')
    return port, key


@contextmanager
def loopback_peer(port, key):
    with socket.create_connection(('127.0.0.1', port), timeout=12) as peer, peer.makefile('rb', buffering=0) as reader:
        def send(kind, ident='', **data):
            peer.sendall(json.dumps(dict(type=kind, id=ident, **data)).encode() + bytes([10]))

        challenge = json.loads(reader.readline())
        nonce = os.urandom(32)
        mac = hmac.digest(key, base64.b64decode(challenge['nonce'], validate=True) + nonce, 'sha256')
        send('auth', mac=base64.b64encode(mac).decode('ascii'), agentNonce=base64.b64encode(nonce).decode('ascii'))
        send('hello', impl='rust', agentVersion='3.2.36', user='fixture', sessionId=42, integrity='high',
             pid=os.getpid(), conditionalQueueTerminal=True)
        require(json.loads(reader.readline())['type'] == 'hello_ok', 'peer-handshake')
        yield reader, send
        # The second retry must not have queued another command. No buffered reads hide trailing data.
        require(not select.select([peer], [], [], .25)[0], 'unexpected-peer-data')


def disconnect(control, slot, reader, send):
    commands, batches = set(), set()
    for phase in ('dispatch', 'terminal'):
        with viewer(control, 'watch') as observer:
            view = json.loads(observer.stdout.readline())
            require(view['Active'] is None and view['Position']['Epoch'] == control.epoch, 'observer-start')
            intent = dict(Operation=str(uuid.uuid4()), Target=slot, Revision=view['Revision'])
            run = control.call('start', **intent)['Run']
            packet = json.loads(reader.readline())
            ident = run['CommandId']
            require(packet['type'] == 'command' and packet['id'] == ident and ident and len(packet['tasks']) == 1 and
                    run['Operation'] == intent['Operation'] and run['State'] == 'running' and run['Channel'] == 'test' and
                    run['Claim'] and run['Generation'] and ident not in commands and run['Batch'] not in batches,
                    'unexpected-command')
            commands.add(ident)
            batches.add(run['Batch'])
            if phase == 'dispatch':
                require(observer.poll() is None, 'observer-exited')
                observer.kill()
                observer.wait(timeout=5)
            send('ack', ident, ok=True)
            if phase == 'terminal':
                active = control.wait(lambda: json.loads(observer.stdout.readline())['Active'], bool, 10)
                require(active['CommandId'] == ident and observer.poll() is None, 'wrong-observation')
            send('status', ident, agentUser='fixture', machine=socket.gethostname(), phase='done', terminalOutcome='completed')
            if phase == 'terminal':
                observer.kill()
                observer.wait(timeout=5)
        result = control.wait(lambda: control.call('operation', Operation=intent['Operation'])['Run'],
                              lambda row: row['State'] != 'running')
        require(result['State'] == 'completed' and all(result[k] == run[k] for k in
                ('Operation', 'Batch', 'Claim', 'CommandId', 'Generation')) and
                control.call('start', **intent)['Run'] == result, 'retry-changed-run')
        history = control.call('history')['History']
        require(len(history) == len(batches) and {r['Batch'] for r in history} == batches and
                [r for r in history if r['CommandId'] == ident] == [result], 'duplicate-history')
    require(not control.launches() and control.snapshot()['Active'] is None, 'unexpected-launch')
    return dict(beforeAck=1, atTerminal=1, commands=len(commands), historyRows=len(history),
                duplicateStarts=0, localLaunches=0)


def disconnect_during_dispatch(boot, root, setup):
    epochs = set()
    with boot(epochs) as (_, control, view):
        task = setup(control, view)
    port, key = provision(root)
    with boot(epochs, 'agent') as (_, control, _):
        slot = control.edit('save-slot', Name=task, Channel='test')['ObjectId']
        with loopback_peer(port, key) as (reader, send):
            control.wait(control.snapshot, lambda v: v['AgentOnline'])
            return disconnect(control, slot, reader, send)
