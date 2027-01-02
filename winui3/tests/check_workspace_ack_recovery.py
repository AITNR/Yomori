"""A10. Stop recovery after the maintenance hold but before journal replacement.

Arguments are two unpacked portable apps (previous, candidate) and a published HostWorker directory.
Only the packaged Host/Control pairs and the isolated fixture are started.
"""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid


@contextmanager
def backend(app, workspace, epochs):
    def call(method, error=None, **fields):
        result = subprocess.run([str(app / 'client/Yomori.Control.exe'), workspace, 'request'], timeout=12,
                                input=json.dumps(dict(Method=method, **fields)) + '\n',
                                encoding='utf-8', capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
        if result.returncode == 5:
            raise ConnectionError(method)
        assert result.returncode == (3 if error else 0), (method, result.returncode)
        reply = json.loads(result.stdout)
        assert (reply['Error'] or {}).get('Code') == error, method
        return reply

    host = subprocess.Popen([str(app / 'server/Yomori.Host.exe'), '--workspace', workspace, '--allow-local'],
                            cwd=app / 'server', stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        for attempt in range(4):
            try:
                view = call('snapshot')['Snapshot']
                break
            except ConnectionError:
                if attempt == 3 or host.poll() is not None:
                    raise
                time.sleep(.25)
        assert view['Profile']['Policy']['HostPid'] == host.pid and view['CanRunLocal'] and not view['Automatic']
        assert view['Position']['Epoch'] not in epochs and view['Active'] is None
        epochs.add(view['Position']['Epoch'])
        yield host, call, view
        if host.poll() is None:
            call('prepare-shutdown')
            call('shutdown')
            assert host.wait(timeout=12) == 0
    finally:
        if host.poll() is None:
            host.kill()
            host.wait(timeout=12)


def check(previous, candidate, worker):
    assert previous != candidate
    for app in previous, candidate:
        for name in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'):
            assert (app / name).is_file(), name
    _exercise(previous, candidate, worker, backend)


def _exercise(previous, candidate, worker, launch):
    """The hosted backend-only driver supplies a scoped launcher after verifying both builds."""
    import _winapi

    assert previous != candidate
    workspace = uuid.uuid4().hex
    parent = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces'
    for folder in (parent.parent, parent):
        folder.mkdir(exist_ok=True)
        assert not folder.is_symlink() and not folder.is_junction()
    root = parent / workspace
    scripts = root / 'scripts'
    finish, starts = scripts / 'finish.flag', scripts / 'starts.txt'
    hold = root / 'recovery-hold.json'
    epochs = set()
    child = None
    passed = False

    def still_blocked(call):
        view = call('snapshot')['Snapshot']
        assert view['Unresolved'] == operation and view['Revision'] == intent['Revision']
        run = call('start', error='uncertain', **intent)['Run']
        assert (run['Batch'], run['Claim']) == (running['Batch'], running['Claim'])
        assert run['State'] == 'uncertain' and run['Finished'] is None and run['ExitCode'] is None
        assert call('history')['History'] == [run] and not call('notices')['Notices']
        call('start', error='busy', **dict(intent, Operation=str(uuid.uuid4())))
        call('resume', error='busy')
        assert ledger.read_bytes() == original and starts.read_text().splitlines() == [pid]

    root.mkdir()
    try:
        scripts.mkdir()
        for suffix in ('.exe', '.dll', '.runtimeconfig.json', '.deps.json'):
            shutil.copyfile(worker / ('HostWorker' + suffix), scripts / ('HostWorker' + suffix))
        (scripts / 'fixture.flag').touch()
        with launch(candidate, workspace, epochs) as (host, call, state):
            assert not state['Unresolved'] and not state['Maintenance'] and not state['Tasks']
            call('complete-wizard', Revision=state['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
                 Name='manual', Version=state['Profile']['Version'])
            task = call('save-task', Revision=state['Revision'], Operation=str(uuid.uuid4()),
                        Name='核实写入中断', Executable='HostWorker.exe')
            slot = call('save-slot', Revision=task['Revision'], Operation=str(uuid.uuid4()), Name=task['ObjectId'])
            operation = str(uuid.uuid4())
            intent = dict(Revision=slot['Revision'], Operation=operation, Target=slot['ObjectId'])
            ledger = root / 'operations' / (uuid.UUID(operation).hex + '.json')
            running = call('start', **intent)['Run']
            proof = dict(Operation=operation, Target=running['Batch'], Enabled=True)
            stamp = root / 'logs' / (running['Batch'] + '.steps.processes.json')
            deadline = time.monotonic() + 12
            while not starts.exists() or not starts.stat().st_size or not stamp.exists():
                assert time.monotonic() < deadline, 'missing fixture start or process evidence'
                time.sleep(.05)
            pid, = starts.read_text().splitlines()
            record, = json.loads(stamp.read_bytes())
            assert record['Pid'] == int(pid) and record['Batch'] == running['Batch'] and record['StartedUtc'] > 0
            child = _winapi.OpenProcess(0x00101000, False, int(pid))  # query and synchronize only
            assert _winapi.WaitForSingleObject(child, 0) == 258
            host.kill()
            host.wait(timeout=12)
        finish.touch()
        assert _winapi.WaitForSingleObject(child, 12000) == 0 and _winapi.GetExitCodeProcess(child) == 0
        original = ledger.read_bytes()
        assert json.loads(original)['State'] == 'running' and not hold.exists()

        with launch(candidate, workspace, epochs) as (host, call, _):
            # Without delete sharing, only the second atomic replacement is refused.
            with ledger.open('rb'):
                error = call('acknowledge-interruption', error='storage', **proof)['Error']
                assert error['Stage'] == 'data' and uuid.UUID(json.loads(hold.read_bytes())) == uuid.UUID(operation)
                assert not list(ledger.parent.glob(ledger.name + '.*.tmp'))
                still_blocked(call)
                host.kill()
                host.wait(timeout=12)
        print('PASS hold persisted, journal replacement refused, operation still unresolved', flush=True)

        with launch(previous, workspace, epochs) as (_, call, state):
            assert state['Maintenance']
            still_blocked(call)
            ack = call('acknowledge-interruption', **proof)['Run']
            assert ack['State'] == 'acknowledged' and ack['Finished'] is None and ack['ExitCode'] is None
            assert (ack['Batch'], ack['Claim']) == (running['Batch'], running['Claim'])
        with launch(candidate, workspace, epochs) as (_, call, state):
            assert state['Maintenance'] and not state['Unresolved']
            assert call('acknowledge-interruption', **proof)['Run'] == ack
            assert call('history')['History'] == [ack] and not call('notices')['Notices']
            call('start', error='busy', **dict(intent, Operation=str(uuid.uuid4())))
            call('resume')
            call('start', error='interrupted', **intent)
        assert not hold.exists() and starts.read_text().splitlines() == [pid]
        assert len(epochs) == 4
        passed = True
        print('PASS rollback retry and candidate restart, four epochs, one launch, no synthetic result', flush=True)
        return dict(epochs=len(epochs), launches=len(starts.read_text().splitlines()), holdPersisted=True,
                    replacementRejected=True, ancestorAcknowledged=True, duplicateIdempotent=True, falseNotices=0)
    finally:
        # A timeout or a missing handle is not proof of exit. Leave the private
        # fixture intact on every failure, including a failure during cleanup.
        removed = False
        try:
            if scripts.is_dir():
                finish.touch(exist_ok=True)
            if passed:
                assert child is not None and _winapi.WaitForSingleObject(child, 0) == 0, 'Fixture exit not confirmed'
                assert root.resolve() == parent.resolve() / workspace, 'Fixture path changed'
                shutil.rmtree(root)
                removed = True
        finally:
            if child is not None:
                _winapi.CloseHandle(child)
            if not removed:
                print('Fixture retained at %LOCALAPPDATA%/Yomori/HostWorkspaces/' + workspace,
                      file=sys.stderr, flush=True)


if __name__ == '__main__':
    if sys.platform != 'win32' or sys.version_info < (3, 12) or not __debug__ or len(sys.argv) != 4:
        raise SystemExit('Use Windows Python 3.12+ without -O: previous-app candidate-app HostWorker-directory')
    check(*(Path(name).resolve(strict=True) for name in sys.argv[1:]))
