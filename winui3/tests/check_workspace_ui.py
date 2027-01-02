"""Exercise only the just-verified disposable candidate. No real credentials, tasks or input."""
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid


def hosted_scratch():
    # Also guard callers imported by the installed-package rollback test. Never
    # redirect LOCALAPPDATA: .NET resolves a Windows known folder independently.
    if (sys.platform != 'win32' or os.getenv('GITHUB_ACTIONS') != 'true' or os.getenv('RUNNER_ENVIRONMENT') != 'github-hosted'
            or not os.getenv('GITHUB_REF_NAME', '').startswith('codex/host-split-') or os.getenv('GH_TOKEN') or not __debug__):
        raise SystemExit('Requires a disposable hosted Windows runner')
    run, attempt = os.environ['GITHUB_RUN_ID'], os.environ['GITHUB_RUN_ATTEMPT']
    assert run.isdecimal() and attempt.isdecimal()
    scratch = Path(os.environ['RUNNER_TEMP']).resolve(strict=True) / f'rollback-{run}-{attempt}'
    assert scratch.resolve(strict=True) == scratch
    return scratch


PAGES = ('multiview', 'tasks', 'board', 'channels', 'stats', 'logs', 'settings', 'home')


def frame(pid, handle):
    # Capture just the owned HWND, never the desktop or an arbitrary foreground window.
    import ctypes as ct
    from ctypes import wintypes as wt
    import struct
    user, gdi = ct.windll.user32, ct.windll.gdi32
    user.GetDC.restype = gdi.CreateCompatibleDC.restype = gdi.CreateCompatibleBitmap.restype = gdi.SelectObject.restype = wt.HANDLE
    hwnd = wt.HWND(handle)
    owner, rect = wt.DWORD(), wt.RECT()
    assert user.GetWindowThreadProcessId(hwnd, ct.byref(owner)) and owner.value == pid
    assert user.IsWindowVisible(hwnd) and user.GetWindowRect(hwnd, ct.byref(rect))
    w, h = rect.right - rect.left, rect.bottom - rect.top
    assert 320 <= w <= 8192 and 240 <= h <= 8192
    with ExitStack() as cleanup:
        src = wt.HDC(user.GetDC(hwnd))
        assert src
        cleanup.callback(user.ReleaseDC, hwnd, src)
        dc = wt.HDC(gdi.CreateCompatibleDC(src))
        assert dc
        cleanup.callback(gdi.DeleteDC, dc)
        bitmap = wt.HANDLE(gdi.CreateCompatibleBitmap(src, w, h))
        assert bitmap
        cleanup.callback(gdi.DeleteObject, bitmap)
        old = wt.HANDLE(gdi.SelectObject(dc, bitmap))
        assert old
        try:
            assert user.PrintWindow(hwnd, dc, 2), 'Owned window capture failed'
        finally:
            gdi.SelectObject(dc, old)
        assert user.GetWindowThreadProcessId(hwnd, ct.byref(owner)) and owner.value == pid
        header = ct.create_string_buffer(struct.pack('<IiiHH', 40, w, -h, 1, 32), 40)
        pixels = ct.create_string_buffer(4 * w * h)
        assert gdi.GetDIBits(dc, bitmap, 0, h, pixels, header, 0) == h
        return w, h, pixels.raw


def encode_page(w, h, bgra):
    import struct
    import zlib
    def chunk(tag, payload):
        return struct.pack('>I', len(payload)) + tag + payload + struct.pack('>I', zlib.crc32(tag + payload))
    assert len(bgra) == 4 * w * h
    rgb = bytearray(3 * w * h)
    for i in range(3):
        rgb[i::3] = bgra[2-i::4]
    assert len(set(rgb[::37])) >= 16, 'Blank or flat page capture'
    rows = b''.join(b'\0' + rgb[i:i + w * 3] for i in range(0, len(rgb), w * 3))
    return (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0)) +
            chunk(b'IDAT', zlib.compress(rows, 3)) + chunk(b'IEND', b''))


def capture_pages(driver, pid, directory):
    def send(message):
        driver.stdin.write(message + '\n')
        driver.stdin.flush()
    manifest = {}
    directory.mkdir()
    for page in PAGES:
        marker, label, hwnd = driver.stdout.readline().split()
        assert (marker, label) == ('BEGIN', page)
        w, h, pixels = frame(pid, int(hwnd))
        # Exclude title bar, rail and status strip. A changing clock must not witness a transition.
        def sample():
            step = w * 4
            region = b''.join(pixels[y*step+w:y*step+3*w:8] for y in range(h//4, h*3//4, 3))
            return hashlib.sha256(region).digest()
        frames = {sample()}
        send('go')
        until = time.monotonic() + 1.2
        while time.monotonic() < until:
            width, height, pixels = frame(pid, int(hwnd))
            assert (width, height) == (w, h)
            frames.add(sample())
            time.sleep(.015)
        assert driver.stdout.readline().split() == ['END', page]
        assert len(frames) >= 3, 'No intermediate page frame observed'
        final_w, final_h, pixels = frame(pid, int(hwnd))
        assert (final_w, final_h) == (w, h)
        image = encode_page(w, h, pixels)
        (directory / (page + '.png')).write_bytes(image)
        manifest[page] = dict(width=w, height=h, frames=len(frames), sha256=hashlib.sha256(image).hexdigest())
        send('saved')
    assert len({entry['sha256'] for entry in manifest.values()}) == len(PAGES)
    return manifest


def probe(ui, workspace, mode, batch='', *, running=False):
    import threading
    scratch = hosted_scratch()
    app = Path(ui.args[0])
    assert app.resolve(strict=True) == app and ui.poll() is None
    assert app.parent.parent == scratch / 'candidate' or app.parent == scratch / '工作区 installed'
    args = ['pwsh.exe', '-NoProfile', '-NonInteractive', '-File', str(Path(__file__).with_suffix('.ps1')),
            str(ui.pid), workspace, mode, batch]
    env = dict(os.environ, YOMORI_UI_EXE=str(app))
    if mode != 'normal':
        result = subprocess.run(args, env=env, timeout=210 if mode in ('review', 'revert') else 85, capture_output=True)
        assert result.returncode == 0, 'Owned UI probe failed: ' + mode
        return
    folder = scratch / ('ui-running' if running else 'ui-evidence')
    with subprocess.Popen(args, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                          encoding='utf8') as driver:
        timer = threading.Timer(150, driver.kill)
        timer.start()
        try:
            manifest = capture_pages(driver, ui.pid, folder)
            assert driver.wait(timeout=20) == 0
            (folder / 'manifest.json').write_text(json.dumps(manifest), encoding='ascii')
        finally:
            timer.cancel()
            if driver.poll() is None:
                driver.kill()


def binding_path(data, root):
    key = hashlib.sha256(str(root).upper().encode('utf8')).hexdigest().upper()
    return data / 'WorkspaceLaunch' / key / 'default.id'


def stop_ui(ui):
    if ui.poll() is None:
        ui.kill()
        ui.wait(timeout=15)


def check_default_launch(root):
    from check_workspace_rollback import check_review, check_reverted, migration_fixture
    scratch = hosted_scratch()
    installed = root == scratch / '工作区 installed'
    assert installed or root.parent == scratch / 'candidate'
    app = root / 'Yomori.exe'
    assert app.resolve(strict=True) == app and app.is_file()
    data = Path(os.environ['LOCALAPPDATA']) / 'Yomori'
    binding = binding_path(data, root)
    state = data / 'HostMigration'
    workspace = uuid.uuid4().hex
    def unbound():
        assert binding.resolve() == binding and not binding.exists()
        assert not (state / 'pending.bin').exists() and not (state / 'owner.bin').exists()
        assert not (data / 'HostWorkspaces' / workspace).exists()
    unbound()
    with ExitStack() as cleanup:
        legacy = migration_fixture(root, installed, cleanup)
        if not installed:
            for args in (['--unknown'], ['--legacy-ui', 'extra'], ['--host-workspace'], ['--show-run', workspace],
                         ['--host-workspace', '0' * 32], ['--host-workspace', 'not-a-guid'],
                         ['--host-workspace', workspace, '--show-run'],
                         ['--host-workspace', workspace, '--show-run', str(uuid.uuid4())],
                         ['--host-workspace', workspace, '--show-run', '0' * 32],
                         ['--host-workspace', workspace, 'extra']):
                rejected = subprocess.run([str(app), *args], cwd=root, timeout=15)
                assert rejected.returncode == 2, 'Invalid launch did not fail closed'
                unbound()
            stale = subprocess.Popen([str(app), '--host-workspace', workspace, '--show-run', uuid.uuid4().hex], cwd=root)
            try:
                probe(stale, workspace, 'expired')
                assert stale.wait(timeout=15) == 0
                unbound()
            finally:
                stop_ui(stale)
        ui = subprocess.Popen([str(app)], cwd=root)
        try:
            probe(ui, workspace, 'preview')
            unbound()
            probe(ui, workspace, 'review')
            review = check_review(data, binding)
            target = binding.read_text('ascii')
            refused = subprocess.run([str(root / 'server/Yomori.Host.exe'), '--workspace', target],
                                     cwd=root / 'server', capture_output=True, timeout=15)
            assert refused.returncode in (4, 5) and check_review(data, binding) == review
        finally:
            # Simulate loss of the window after publishing but before user acceptance.
            stop_ui(ui)
        assert check_review(data, binding) == review
        reopened = subprocess.Popen([str(app)], cwd=scratch)
        try:
            probe(reopened, target, 'revert')
            assert reopened.wait(timeout=15) == 0
        finally:
            stop_ui(reopened)
        unbound()
        check_reverted(data, review)
        assert not list((root / 'logs').rglob('last_run.state')), 'Unexpected legacy startup'
        for path, before in legacy.items():
            assert (path.read_bytes(), path.stat().st_mtime_ns) == before, 'Legacy data modified'
    print('PASS default MainWindow, migration preview, restart and withdrawal', 'installed' if installed else 'portable', flush=True)


def undo_with_fault(root, ui, workspace, directory, call, saved):
    from concurrent.futures import ThreadPoolExecutor
    # Hold the new lookup index open without FILE_SHARE_DELETE. The acknowledged undo
    # cannot replace/clear it. A crash must leave the original operation queryable.
    index = directory.parent.parent / 'FrontendSessions' / workspace / 'pending'
    original = set((directory / 'operations').glob('*.json'))
    probe(ui, workspace, 'undo')
    assert not index.exists()
    with ThreadPoolExecutor(1) as pool:
        action = pool.submit(probe, ui, workspace, 'undo-fault')
        deadline = time.monotonic() + 20
        while True:
            try:
                lock = index.open('rb')
                break
            except (FileNotFoundError, PermissionError):
                if action.done():
                    action.result()
                assert time.monotonic() < deadline, 'Missed pending-index fault boundary'
        with lock:
            action.result()
            probe(ui, workspace, 'refresh-failed')
            record, = set((directory / 'operations').glob('*.json')) - original
            operation = uuid.UUID(record.stem)
            epoch = uuid.UUID(saved['Position']['Epoch'])
            assert lock.read() == bytes([0]) + (operation.hex + epoch.hex).encode('ascii')
            assert call('operation', Operation=str(operation))['Revision'] == saved['Revision'] + 1
            stop_ui(ui)
    retry = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
    try:
        probe(retry, workspace, 'query-undo')
        assert retry.wait(timeout=25) == 0 and not index.exists()
    finally:
        stop_ui(retry)
    result = call('snapshot')['Snapshot']
    assert result['Revision'] == saved['Revision'] + 1 and result['Position']['Epoch'] == saved['Position']['Epoch']
    assert set((directory / 'operations').glob('*.json')) == original | {record}
    return result


class RestartedHost:
    """Track the exact process the matching frontend started for this isolated test."""
    def __init__(self, pid, expected):
        import _winapi
        import ctypes as ct
        self.pid = pid
        self.handle = _winapi.OpenProcess(0x00101001, False, pid)
        try:
            name = ct.create_unicode_buffer(32768)
            size = ct.c_uint(len(name))
            assert ct.windll.kernel32.QueryFullProcessImageNameW(ct.c_void_p(self.handle), 0, name, ct.byref(size))
            assert Path(name.value) == expected.resolve(strict=True) == expected
            assert self.poll() is None
        except BaseException:
            _winapi.CloseHandle(self.handle)
            raise

    def poll(self):
        import _winapi
        if self.handle is None:
            return self.code
        if _winapi.WaitForSingleObject(self.handle, 0) == 258:
            return None
        self.code = _winapi.GetExitCodeProcess(self.handle)
        _winapi.CloseHandle(self.handle)
        self.handle = None
        return self.code

    def kill(self):
        import _winapi
        assert self.handle is not None
        _winapi.TerminateProcess(self.handle, 1)

    def wait(self, timeout):
        import _winapi
        if self.handle is not None and _winapi.WaitForSingleObject(self.handle, timeout * 1000) != 0:
            raise TimeoutError('Owned Host did not exit')
        return self.poll()


def assert_local_only(view, previous):
    policy = view['Profile']['Policy']
    assert view['Position']['Epoch'] != previous['Position']['Epoch']
    assert view['CanRunLocal'] and not view['AllowGraphics'] and not view['AllowInput'] and policy['Mcp'] == 'off'
    assert not any(policy[key] for key in ('AgentEnabled', 'DesktopEnabled', 'Replay', 'AgentReplay',
                                           'AgentRepair', 'Shots', 'SessionFinish', 'AutoConnect'))
    assert not view['Automatic'] and not view['Active'] and not view['Unresolved'] and not policy['WizardPending']
    assert view['Tasks'] == previous['Tasks'] and view['Revision'] == previous['Revision']
    assert '没有已核准' not in (view['Warning'] or '')


def authorize_worker(root, worker, directory, server, call):
    from check_workspace_rollback import digest
    scratch = hosted_scratch()
    assert worker == scratch.parent / 'ui-worker' and worker.resolve(strict=True) == worker
    assert directory.parent == Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces'
    image = directory / 'scripts' / 'HostWorker.exe'
    assert image.resolve(strict=True) == image and list(image.parent.glob('*.exe')) == [image]
    assert digest(image) == digest(worker / image.name)
    before = call('snapshot')['Snapshot']
    assert before['Profile']['Policy']['HostPid'] == server.pid and not before['CanRunLocal']
    assert not (directory / 'next-launch.programs.protected').exists()
    ui = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', directory.name], cwd=root)
    owned = None
    try:
        probe(ui, directory.name, 'authorize')
        assert server.wait(timeout=15) == 0
        deadline = time.monotonic() + 30
        while True:
            try:
                after = call('snapshot')['Snapshot']
                break
            except (ConnectionError, subprocess.CalledProcessError) as error:
                if getattr(error, 'returncode', 5) != 5 or time.monotonic() >= deadline:
                    raise
                time.sleep(.25)
        owned = RestartedHost(after['Profile']['Policy']['HostPid'], root / 'server/Yomori.Host.exe')
        assert_local_only(after, before)
        assert not (directory / 'next-launch.programs.protected').exists()
        probe(ui, directory.name, 'reopen')
        assert ui.wait(timeout=25) == 0 and owned.poll() is None
        assert call('snapshot')['Snapshot']['Position']['Epoch'] == after['Position']['Epoch']
        print('PASS isolated original UI selection and local-only grant', flush=True)
        return owned, after
    except BaseException:
        if owned is not None and owned.poll() is None:
            owned.kill()
            owned.wait(timeout=15)
        raise
    finally:
        stop_ui(ui)


def local_projection(run, *, paused=False):
    # ProjectActiveRun adds live controls to Active only. Keep the journal intact.
    if run is None:
        return None
    lane, = run['Channels']
    assert lane['Channel'] == '' and lane['State'] == 'running' and lane['Finished'] is None
    assert lane['CanPause'] is False and lane['CanResume'] is False
    return dict(run, Channels=[dict(lane, State='paused' if paused else 'running',
                                    CanPause=not paused, CanResume=paused)])


def exercise(root, worker=None):
    scratch = hosted_scratch()
    assert root.parent == scratch / 'candidate' and root.resolve(strict=True) == root
    assert worker is None or worker == scratch.parent / 'ui-worker'
    workspace = uuid.uuid4().hex
    directory = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces' / workspace
    assert not directory.exists()
    scripts = directory / 'scripts'
    starts = scripts / 'starts.txt'
    finish = scripts / 'finish.flag'
    command = [str(root / 'server/Yomori.Host.exe'), '--workspace', workspace]
    if worker is not None:
        assert sorted(f.name for f in worker.glob('*.exe')) == ['HostWorker.exe']
        shutil.copytree(worker, scripts)
        (scripts / 'fixture.flag').touch()
        (scripts / 'ui-lifecycle.flag').touch()
    stamp = None
    server = subprocess.Popen(command, cwd=root / 'server', creationflags=subprocess.CREATE_NO_WINDOW)

    def call(method, **fields):
        result = subprocess.run([str(root / 'client/Yomori.Control.exe'), workspace, 'request'],
                                input=json.dumps(dict(Method=method, **fields)) + '\n', stdout=subprocess.PIPE,
                                encoding='utf-8', timeout=20, check=True)
        reply = json.loads(result.stdout)
        assert reply['Error'] is None, reply['Error']
        return reply

    try:
        for attempt in range(4):
            try:
                state = call('snapshot')['Snapshot']
                break
            except subprocess.CalledProcessError as error:
                if error.returncode != 5 or attempt == 3 or server.poll() is not None:
                    raise
                time.sleep(.25)
        assert not state['Automatic'] and state['Profile']['Policy']['WizardPending']
        assert not state['CanRunLocal']
        call('complete-wizard', Revision=state['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
             Name='manual', Version=state['Profile']['Version'])
        if worker is None:
            shutil.copyfile(root / 'client/Yomori.Control.exe', scripts / 'never-run.exe')
        saved = call('save-task', Revision=state['Revision'], Operation=str(uuid.uuid4()), Name='界面重接测试',
                     Executable='never-run.exe' if worker is None else 'HostWorker.exe')
        task = saved['ObjectId']
        # Provision only the existing, freshly verified fixture. Compatibility links
        # cannot create bindings and opening a second desktop must wake the first.
        binding = binding_path(directory.parent.parent, root)
        assert not binding.exists() and binding.resolve() == binding
        binding.parent.mkdir(exist_ok=True, parents=True)
        with binding.open('xb') as output:
            output.write(workspace.encode('ascii'))
        stamp = binding.stat().st_mtime_ns
        app = str(root / 'Yomori.exe')
        def launch(*extra):
            return subprocess.Popen([app, '--host-workspace', workspace, *extra], cwd=root)

        running = None
        if worker is not None:
            slot = call('save-slot', Revision=saved['Revision'], Operation=str(uuid.uuid4()), Name=task)
            for option in ('task-notices', 'channel-notices'):
                profile = call('snapshot')['Snapshot']['Profile']
                call('profile', Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target=option,
                     Version=profile['Version'], Enabled=True)
            wait_op = uuid.uuid4().hex
            change = call('append-wait', Revision=slot['Revision'], Operation=str(uuid.UUID(wait_op)),
                          Target=slot['ObjectId'], Seconds=20, Enabled=True, Destination=0)
            intent = dict(Revision=change['Revision'], Operation=str(uuid.uuid4()), Target=slot['ObjectId'])
            server, state = authorize_worker(root, worker, directory, server, call)
            normal = launch()
            try:
                probe(normal, workspace, 'ready')
                running = call('start', **intent)['Run']
                deadline = time.monotonic() + 10
                while not (rows := call('activity', Target=running['Batch'])['Activity']):
                    assert time.monotonic() < deadline
                    time.sleep(.1)
                assert len(rows) == 1 and rows[0]['State'] == 'started' and rows[0]['Name'] == '连接前等待 20 秒'
                probe(normal, workspace, 'reopen')
                assert normal.wait(timeout=12) == 0
            finally:
                stop_ui(normal)
            crashed = launch()
            try:
                probe(crashed, workspace, 'crash')
                assert crashed.poll() is None
            finally:
                stop_ui(crashed)
            pending = call('snapshot')['Snapshot']
            assert pending['Active'] == local_projection(running) and pending['Position']['Epoch'] == state['Position']['Epoch']
            assert pending['Profile']['Policy']['HostPid'] == server.pid and not starts.exists()
            assert call('activity', Target=running['Batch'])['Activity'] == rows
            deadline = time.monotonic() + 35
            while not starts.exists() or not starts.stat().st_size:
                assert time.monotonic() < deadline, 'worker did not start'
                time.sleep(.1)
            receipt = starts.read_text().splitlines()
            assert len(receipt) == 1 and running['State'] == 'running'
            assert call('history')['History'] == [running]
            print('PASS pre-connect UI exit and crash before dispatch', server.pid, running['Batch'], receipt, flush=True)
        before = call('snapshot')['Snapshot']
        assert not before['Profile']['Policy']['WizardPending'] and before['Tasks'][0]['Id'] == task
        first = launch()
        try:
            probe(first, workspace, 'ready')
            for args in ([], ['--host-workspace', workspace], ['--legacy-ui']):
                duplicate = subprocess.run([app, *args], cwd=root, timeout=18)
                assert duplicate.returncode == 0 and first.poll() is None
            probe(first, workspace, 'legacy')
            if running is None:
                probe(first, workspace, 'save')
                edited = call('snapshot')['Snapshot']
                assert edited['Revision'] == before['Revision'] + 1 and edited['LastEdit']
                assert [(t['Id'], t['Name']) for t in edited['Tasks']] == [(task, '界面已保存')]
                assert edited['Position']['Epoch'] == before['Position']['Epoch']
                restored = call('undo', Revision=edited['Revision'], Operation=str(uuid.uuid4()),
                                Target=uuid.UUID(edited['LastEdit']).hex)
                before = call('snapshot')['Snapshot']
                assert before['Revision'] == restored['Revision'] == edited['Revision'] + 1
                assert before['Tasks'][0]['Name'] == '界面重接测试'
                probe(first, workspace, 'draft')
                winner = call('save-task', Operation=str(uuid.uuid4()), Revision=before['Revision'],
                              Target=task, Name='已保存的任务')
                assert winner['ObjectId'] == task
                probe(first, workspace, 'conflict')
                saved_view = call('snapshot')['Snapshot']
                assert saved_view['Revision'] == before['Revision'] + 1
                assert saved_view['Tasks'][0]['Name'] == '已保存的任务' and saved_view['Tasks'][0]['Id'] == task
                assert saved_view['Position']['Epoch'] == before['Position']['Epoch']
                before = undo_with_fault(root, first, workspace, directory, call, saved_view)
                assert before['Tasks'][0]['Id'] == task and before['Tasks'][0]['Name'] == '界面重接测试'
                print('PASS independent Control conflict, durable undo and original operation recovery', flush=True)
            else:
                probe(first, workspace, 'reopen')
                assert first.wait(timeout=25) == 0
                assert starts.read_text().splitlines() == receipt and call('history')['History'] == [running]
            shared = call('snapshot')['Snapshot']
            assert shared['Profile']['Policy']['HostPid'] == server.pid and shared['Active'] == local_projection(running)
            assert shared['Position']['Epoch'] == before['Position']['Epoch']
            print('PASS single MainWindow, duplicate launch and legacy activation', flush=True)
        finally:
            stop_ui(first)
        for mode in ('normal', 'crash', 'reopen'):
            ui = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
            try:
                probe(ui, workspace, mode, running=running is not None)
                if mode == 'crash':
                    assert ui.poll() is None
                    ui.kill()
                    ui.wait(timeout=15)
                else:
                    assert ui.wait(timeout=25) == 0
            finally:
                if ui.poll() is None:
                    ui.kill()
                    ui.wait(timeout=15)
            after = call('snapshot')['Snapshot']
            assert server.poll() is None and after['Profile']['Policy']['HostPid'] == server.pid
            assert after['Position']['Epoch'] == before['Position']['Epoch'] and after['Active'] == local_projection(running)
            assert after['Revision'] == before['Revision'] and after['Tasks'] == before['Tasks']
            assert call('history')['History'] == ([] if running is None else [running])
            assert not call('notices')['Notices']
            if running is not None:
                assert call('start', **intent)['Run'] == running and starts.read_text().splitlines() == receipt
            print('PASS reconnect', mode, 'server', server.pid, 'epoch', after['Position']['Epoch'], flush=True)
        if running is not None:
            finish.touch()
            deadline = time.monotonic() + 20
            while call('snapshot')['Snapshot']['Active'] is not None:
                assert time.monotonic() < deadline, 'worker did not settle'
                time.sleep(.2)
            result, = call('history')['History']
            assert result['Batch'] == running['Batch'] and result['State'] == 'completed'
            assert call('start', **intent)['Run'] == result and starts.read_text().splitlines() == receipt
            stats, = call('stats-page', Target=result['Batch'])['Activity']
            assert stats['State'] == 'completed' and stats['DurationMs'] > 0
            notices = call('notices')['Notices']
            assert sorted(n['Title'] for n in notices) == sorted(['批次已完成', '通道已完成', '任务已完成'])
            assert all(n['Batch'] == result['Batch'] for n in notices)
            print('PASS live frontend lifecycle', 'worker', receipt[0], 'batch', result['Batch'],
                  'starts=1 settlements=1 task-stats=1 notices=3', flush=True)
            notice_ui = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace,
                                          '--show-run', result['Batch']], cwd=root)
            try:
                probe(notice_ui, workspace, 'notice', result['Batch'])
                assert notice_ui.wait(timeout=25) == 0
                after_read = call('notices')['Notices']
                assert [n['Id'] for n in after_read] == [n['Id'] for n in notices]
                assert not any(n['Read'] for n in notices)
                assert [n['Read'] for n in after_read] == [n['Title'] == '批次已完成' for n in notices]
                assert starts.read_text().splitlines() == receipt and call('history')['History'] == [result]
                print('PASS notification launch and selected read, original batch, no duplicate execution', flush=True)
            finally:
                if notice_ui.poll() is None:
                    notice_ui.kill()
                    notice_ui.wait(timeout=15)
            # Open the actual window before the final job, then leave it unattended.
            profile = call('snapshot')['Snapshot']['Profile']
            assert not profile['AutoExit']
            restored = call('undo', Revision=change['Revision'], Operation=str(uuid.uuid4()), Target=wait_op)
            slot['Revision'] = intent['Revision'] = restored['Revision']
            call('profile', Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target='auto-exit',
                 Version=profile['Version'], Enabled=True)
            ui = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
            try:
                probe(ui, workspace, 'draft')
                protected = call('start', **dict(intent, Operation=str(uuid.uuid4())))['Run']
                probe(ui, workspace, 'veto')
                protected_view = call('snapshot')['Snapshot']
                assert protected_view['Latest']['Batch'] == protected['Batch']
                assert protected_view['Latest']['State'] == 'completed' and protected_view['AutoExitBatch'] is None
                assert protected_view['Profile']['Policy']['HostPid'] == server.pid and ui.poll() is None
                assert protected_view['Tasks'] == before['Tasks'] and len(starts.read_text().splitlines()) == 2
                print('PASS original task draft vetoed auto-exit', flush=True)
                final = call('start', **dict(intent, Operation=str(uuid.uuid4())))['Run']
                assert final['Batch'] != result['Batch']
                deadline = time.monotonic() + 20
                while True:
                    view = call('snapshot')['Snapshot']
                    if view['AutoExitBatch'] == final['Batch']:
                        break
                    assert time.monotonic() < deadline, 'auto-exit was not armed'
                    time.sleep(.15)
                assert view['Latest']['State'] == 'completed' and len(starts.read_text().splitlines()) == 3
                assert ui.wait(timeout=25) == 0 and server.wait(timeout=15) == 0
                print('PASS successful batch closed owned UI and host', ui.pid, server.pid, final['Batch'], flush=True)
            finally:
                if ui.poll() is None:
                    ui.kill()
                    ui.wait(timeout=15)
            return
        call('prepare-shutdown')
        call('shutdown')
        assert server.wait(timeout=20) == 0
    finally:
        if worker is not None:
            finish.touch(exist_ok=True)
        if server.poll() is None:
            server.kill()
            server.wait(timeout=15)
        if stamp is not None:
            assert binding.read_bytes() == workspace.encode('ascii') and binding.stat().st_mtime_ns == stamp
            binding.unlink()


def reject_mixed_package(candidate, scratch):
    # Compare complete, self-contained clients in disposable copies, never installed files.
    from check_workspace_rollback import retire_portable, rollback_available
    assert scratch == hosted_scratch() and rollback_available(scratch)
    previous = scratch / '工作区 portable'
    for name, host, other in [('old-client', candidate, previous), ('new-client', previous, candidate)]:
        root = scratch / ('mixed-' + name)
        workspace = uuid.uuid4().hex
        data = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces' / workspace
        assert not root.exists() and not data.exists()
        shutil.copytree(host / 'server', root / 'server')
        shutil.copytree(host / 'client', root / 'client')
        launcher = root / 'client/Yomori.Control.exe'
        def run(method, **fields):
            return subprocess.run([str(launcher), workspace, 'request'], encoding='utf8', timeout=18,
                                  input=json.dumps(dict(Method=method, **fields)) + '\n', capture_output=True)
        process = subprocess.Popen([str(root / 'server/Yomori.Host.exe'), '--workspace', workspace],
                                   cwd=root / 'server', creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            for attempt in range(4):
                ready = run('snapshot')
                if ready.returncode != 5 or process.poll() is not None:
                    break
                time.sleep(.25)
            ready.check_returncode()
            state = json.loads(ready.stdout)['Snapshot']
            assert state['Profile']['Policy']['HostPid'] == process.pid
            operation = uuid.uuid4()
            # The client process above has already exited. Preserve the matched directory.
            matched = root / 'matched'
            retire_portable(root / 'client', matched)
            shutil.copytree(other / 'client', root / 'client')
            rejected = run('settings', Revision=state['Settings']['Revision'], Operation=str(operation),
                           Enabled=not state['Settings']['Notifications'])
            assert rejected.returncode == 5 and not rejected.stdout.strip(), (name, rejected.returncode)
            assert not (data / 'operations' / (operation.hex + '.json')).exists()
            retire_portable(root / 'client', root / 'different')
            retire_portable(matched, root / 'client')
            checked = run('snapshot')
            checked.check_returncode()
            after = json.loads(checked.stdout)['Snapshot']
            assert after['Settings'] == state['Settings'] and after['Position']['Epoch'] == state['Position']['Epoch']
            run('prepare-shutdown').check_returncode()
            run('shutdown').check_returncode()
            assert process.wait(timeout=15) == 0
            print('PASS mismatched package rejected before write', name, flush=True)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=15)


def interrupted_rollback(candidate, scratch, worker):
    """Only kill the candidate we own. Leave the worker running through both old hosts."""
    from check_workspace_rollback import rollback_available
    assert scratch == hosted_scratch() and rollback_available(scratch)
    import _winapi

    workspace = uuid.uuid4().hex
    data = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces' / workspace
    assert not data.exists() and sorted(p.name for p in worker.glob('*.exe')) == ['HostWorker.exe']
    scripts = data / 'scripts'
    shutil.copytree(worker, scripts)
    (scripts / 'fixture.flag').touch()
    (scripts / 'ui-lifecycle.flag').touch()
    starts, finish = scripts / 'starts.txt', scripts / 'finish.flag'
    epochs = set()
    child = None
    launcher = None

    def protected():
        return {p.relative_to(data): hashlib.sha256(p.read_bytes()).digest() for p in data.rglob('*.json')}

    def request(method, error=None, **fields):
        result = subprocess.run([str(launcher), workspace, 'request'],
                                input=json.dumps(dict(Method=method, **fields)) + '\n', encoding='utf8',
                                stdout=subprocess.PIPE, timeout=18)
        if result.returncode == 5:
            raise ConnectionError(method)
        assert result.returncode == (3 if error else 0), (method, result.returncode)
        reply = json.loads(result.stdout)
        assert (reply['Error'] or {}).get('Code') == error, (method, reply['Error'])
        return reply

    server = None
    binding = binding_path(data.parent.parent, candidate)
    assert not binding.exists() and binding.resolve() == binding
    stamp_time = None
    try:
        for stage, folder in [('current', candidate), ('portable', scratch / '工作区 portable'),
                              ('installed', scratch / '工作区 installed'), ('restored', candidate)]:
            assert folder.resolve().is_relative_to(scratch) and not os.getenv('GH_TOKEN')
            launcher = folder / 'client/Yomori.Control.exe'
            server = subprocess.Popen([str(folder / 'server/Yomori.Host.exe'), '--workspace', workspace],
                                      cwd=folder / 'server', creationflags=subprocess.CREATE_NO_WINDOW)
            for attempt in range(4):
                try:
                    view = request('snapshot')['Snapshot']
                    break
                except ConnectionError:
                    if attempt == 3 or server.poll() is not None:
                        raise
                    time.sleep(.25)
            epoch = view['Position']['Epoch']
            assert epoch not in epochs and view['Profile']['Policy']['HostPid'] == server.pid
            epochs.add(epoch)
            assert not view['CanRunLocal'] and view['Active'] is None and not view['Automatic']
            if stage == 'current':
                request('complete-wizard', Revision=view['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
                        Name='manual', Version=view['Profile']['Version'])
                task = request('save-task', Revision=view['Revision'], Operation=str(uuid.uuid4()),
                               Name='中断回退', Executable='HostWorker.exe')
                slot = request('save-slot', Revision=task['Revision'], Name=task['ObjectId'], Operation=str(uuid.uuid4()))
                intent = dict(Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target=slot['ObjectId'])
                binding.parent.mkdir(parents=True, exist_ok=True)
                with binding.open('xb') as output:
                    output.write(workspace.encode('ascii'))
                stamp_time = binding.stat().st_mtime_ns
                server, approved = authorize_worker(candidate, worker, data, server, request)
                assert approved['Position']['Epoch'] not in epochs
                epochs.add(approved['Position']['Epoch'])
                running = request('start', **intent)['Run']
                limit = time.monotonic() + 15
                while not starts.exists() or not starts.stat().st_size:
                    assert time.monotonic() < limit, 'test process did not start'
                    time.sleep(.1)
                pid, = starts.read_text().splitlines()
                child = _winapi.OpenProcess(0x00101000, False, int(pid))  # synchronize + query only
                assert _winapi.WaitForSingleObject(child, 0) == 258 and running['State'] == 'running'
                evidence = data / 'logs' / (running['Batch'] + '.steps.processes.json')
                while not evidence.exists():
                    assert time.monotonic() < limit, 'worker stamp missing'
                    time.sleep(.1)
                stamp, = json.loads(evidence.read_text())
                assert stamp['Pid'] == int(pid) and stamp['Batch'] == running['Batch'] and stamp['StartedUtc'] > 0
                server.kill()
                server.wait(timeout=15)
                before = protected()
                continue
            assert view['Unresolved'] == intent['Operation'] and view['Revision'] == intent['Revision']
            assert _winapi.WaitForSingleObject(child, 0) == 258
            uncertain = request('start', error='uncertain', **intent)['Run']
            assert uncertain['State'] == 'uncertain' and uncertain['Batch'] == running['Batch']
            assert uncertain['Claim'] == running['Claim'] and uncertain['Finished'] is None
            assert request('history')['History'] == [uncertain] and not request('notices')['Notices']
            request('start', **dict(intent, Operation=str(uuid.uuid4())), error='busy')
            request('resume', error='busy')
            assert protected() == before and starts.read_text().splitlines() == [pid]
            if stage == 'restored':
                denied = request('acknowledge-interruption', Operation=intent['Operation'],
                                 Target=running['Batch'], Enabled=True, error='busy')
                assert pid in denied['Error']['Message'] and protected() == before
                assert _winapi.WaitForSingleObject(child, 0) == 258 and starts.read_text().splitlines() == [pid]
                print('PASS live original PID blocked acknowledgement after rollback', pid, flush=True)
                finish.touch()
                assert _winapi.WaitForSingleObject(child, 15000) == 0 and _winapi.GetExitCodeProcess(child) == 0
                acknowledgement = request('acknowledge-interruption', Operation=intent['Operation'],
                                          Target=running['Batch'], Enabled=True)['Run']
                assert acknowledgement['State'] == 'acknowledged' and acknowledgement['ExitCode'] is None
                request('resume')
                request('start', error='interrupted', **intent)
                assert starts.read_text().splitlines() == [pid] and not request('notices')['Notices']
            request('prepare-shutdown')
            request('shutdown')
            assert server.wait(timeout=20) == 0
            if stage != 'restored':
                assert protected() == before
            print('PASS interrupted rollback', stage, 'epoch', epoch, 'claim', running['Claim'],
                  'worker', pid, 'starts=1 no synthetic completion', flush=True)
    finally:
        finish.touch(exist_ok=True)
        if child is not None:
            _winapi.CloseHandle(child)
        if server is not None and server.poll() is None:
            server.kill()
            server.wait(timeout=15)
        if stamp_time is not None:
            assert binding.read_bytes() == workspace.encode('ascii') and binding.stat().st_mtime_ns == stamp_time
            binding.unlink()


if __name__ == '__main__':
    scratch = hosted_scratch()
    app, = (scratch / 'candidate').glob('*/Yomori.exe')
    assert app.resolve().is_relative_to(scratch / 'candidate')
    from check_workspace_rollback import rollback_available
    compatible = rollback_available(scratch)
    check_default_launch(app.parent)
    exercise(app.parent)
    exercise(app.parent, scratch.parent / 'ui-worker')
    from OriginalPlanUiChecks.driver import exercise_plans
    exercise_plans(app.parent)
    from OriginalPhaseUiChecks.driver import exercise_phases
    exercise_phases(app.parent)
    from OriginalUndoJourneyChecks.driver import exercise_undo
    exercise_undo(app.parent)
    if not compatible:
        print('BLOCKED no compatible predecessor for mixed-package and interrupted cold rollback', flush=True)
        raise SystemExit(0)
    reject_mixed_package(app.parent, scratch)
    interrupted_rollback(app.parent, scratch, scratch.parent / 'ui-worker')
