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


# The existing online probe waits for an enabled home button. Offline, wait for
# the initial connection attempt to finish and invoke only the owned exit button.
OFFLINE_PROBE = r"""
using namespace System.Windows.Automation
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$process = Get-Process -Id ([int]$env:YOMORI_UI_PID)
if ($process.Path -ne $env:YOMORI_UI_EXE) { throw 'Unexpected frontend' }
$owned = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $process.Id)
$deadline = [DateTime]::UtcNow.AddSeconds(30)
do {
    if ($process.HasExited) { throw 'Frontend exited before workspace opened' }
    foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $owned)) {
        if ($window.Current.Name -ne 'Yomori · 独立工作区') { continue }
        $controls = $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)
        $names = @($controls | ForEach-Object { $_.Current.Name })
        if (!($names -match $env:YOMORI_UI_WORKSPACE) -or '选择工作区' -notin $names) { continue }
        $buttons = $controls | Where-Object {
            $_.Current.ControlType -eq [ControlType]::Button -and $_.Current.IsEnabled -and $_.Current.ProcessId -eq $process.Id
        }
        $launch = @($buttons | Where-Object { $_.Current.Name -eq '启动独立后端' })
        if ($launch.Count -ne 1) { continue }
        $close = @($buttons | Where-Object { $_.Current.Name -eq '仅退出界面' })
        if ($close.Count -ne 1) { throw 'Missing or ambiguous owned exit button' }
        $close[0].GetCurrentPattern([InvokePattern]::Pattern).Invoke()
        exit 0
    }
    Start-Sleep -Milliseconds 200
} while ([DateTime]::UtcNow -lt $deadline)
throw 'Expected offline workspace with default ID and manual launch'
"""


def check_default_launch(root):
    scratch = hosted_scratch()
    installed = root == scratch / '工作区 installed'
    assert installed or root.parent == scratch / 'candidate'
    app = root / 'Yomori.exe'
    assert app.resolve(strict=True) == app and app.is_file()
    data = Path(os.environ['LOCALAPPDATA']) / 'Yomori'
    key = hashlib.sha256(str(root).upper().encode('utf8')).hexdigest().upper()
    binding = data / 'WorkspaceLaunch' / key / 'default.id'
    assert not binding.exists() and binding.resolve() == binding

    with ExitStack() as cleanup:
        # The installer test already owns a config sentinel. Create only missing
        # fixtures and remove only those files before the old package is restored.
        legacy = {}
        for name in ('config.json', 'init-wizard.json', 'daily_orchestration.json', 'daily_orchestration.v2.json'):
            path = root / name
            if installed and name == 'config.json':
                assert path.read_bytes() == b'{"sentinel":"latest"}'
            else:
                with path.open('xb') as stream:
                    cleanup.callback(path.unlink)
                    stream.write(b'{"sentinel":"legacy"}')
            legacy[path] = path.read_bytes(), path.stat().st_mtime_ns

        if not installed:
            workspace = uuid.uuid4().hex
            for args in (['--unknown'], ['--legacy-ui', 'extra'], ['--host-workspace'],
                         ['--host-workspace', '0' * 32], ['--host-workspace', 'not-a-guid'],
                         ['--host-workspace', workspace, '--show-run'],
                         ['--host-workspace', workspace, '--show-run', str(uuid.uuid4())],
                         ['--host-workspace', workspace, '--show-run', '0' * 32],
                         ['--host-workspace', workspace, 'extra']):
                rejected = subprocess.run([str(app), *args], cwd=root, timeout=15)
                assert rejected.returncode == 2 and not binding.exists(), 'Invalid launch did not fail closed'

        for cwd in (root, scratch):
            ui = subprocess.Popen([str(app)], cwd=cwd)
            try:
                deadline = time.monotonic() + 20
                while not binding.is_file():
                    assert ui.poll() is None and time.monotonic() < deadline, 'No default binding'
                    time.sleep(.1)
                if cwd == root:
                    workspace = binding.read_bytes().decode('ascii')
                    assert uuid.UUID(workspace).int and uuid.UUID(workspace).hex == workspace
                    stamp = binding.stat().st_mtime_ns
                # Do not forward UIA diagnostics, process paths or the inline script on failure.
                try:
                    probe = subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', OFFLINE_PROBE],
                                           env=dict(os.environ, YOMORI_UI_PID=str(ui.pid), YOMORI_UI_EXE=str(app),
                                                    YOMORI_UI_WORKSPACE=workspace), capture_output=True, timeout=45)
                except (OSError, subprocess.TimeoutExpired):
                    raise AssertionError('Offline UI probe unavailable or timed out') from None
                assert probe.returncode == 0, 'Offline workspace or owned controls unavailable'
                assert ui.wait(timeout=15) == 0
            finally:
                if ui.poll() is None:
                    ui.kill()
                    ui.wait(timeout=15)
            assert binding.read_bytes() == workspace.encode('ascii') and binding.stat().st_mtime_ns == stamp
            assert not (data / 'HostWorkspaces' / workspace).exists(), 'Unexpected Host startup'
            assert not list((root / 'logs').rglob('last_run.state')), 'Unexpected legacy startup'
            for path, before in legacy.items():
                assert (path.read_bytes(), path.stat().st_mtime_ns) == before, 'Legacy data modified'
    print('PASS default workspace and restart, offline, no legacy writes', 'installed' if installed else 'portable', flush=True)
    return binding


def exercise(root, worker=None):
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
        command.append('--allow-local')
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
        assert state['CanRunLocal'] == (worker is not None)
        call('complete-wizard', Revision=state['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
             Name='manual', Version=state['Profile']['Version'])
        if worker is None:
            shutil.copyfile(root / 'client/Yomori.Control.exe', scripts / 'never-run.exe')
        saved = call('save-task', Revision=state['Revision'], Operation=str(uuid.uuid4()), Name='界面重接测试',
                     Executable='never-run.exe' if worker is None else 'HostWorker.exe')
        task = saved['ObjectId']
        def probe(process, mode, *args):
            subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                            '-File', str(Path(__file__).with_suffix('.ps1')), str(process.pid), workspace, mode, *args],
                           check=True, timeout=65)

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
            waiting_views = []
            try:
                for _ in range(2):
                    view = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
                    waiting_views.append(view)
                    probe(view, 'ready')
                running = call('start', **intent)['Run']
                deadline = time.monotonic() + 10
                while not (rows := call('activity', Target=running['Batch'])['Activity']):
                    assert time.monotonic() < deadline
                    time.sleep(.1)
                assert len(rows) == 1 and rows[0]['State'] == 'started' and rows[0]['Name'] == '连接前等待 20 秒'
                normal, crashed = waiting_views
                probe(normal, 'reopen')
                assert normal.wait(timeout=12) == 0 and crashed.poll() is None
                crashed.kill()
                crashed.wait(timeout=5)
                pending = call('snapshot')['Snapshot']
                assert pending['Active'] == running and pending['Position']['Epoch'] == state['Position']['Epoch']
                assert pending['Profile']['Policy']['HostPid'] == server.pid and not starts.exists()
                assert call('activity', Target=running['Batch'])['Activity'] == rows
            finally:
                for view in waiting_views:
                    if view.poll() is None:
                        view.kill()
                        view.wait(timeout=15)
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
        pair = []
        try:
            for _ in range(2):
                pair.append(subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root))
            first, second = pair
            probe(first, 'ready')
            probe(second, 'ready')
            assert first.pid != second.pid and all(p.poll() is None for p in pair)
            if running is None:
                probe(first, 'draft')
                probe(second, 'winner')
                deadline = time.monotonic() + 15
                while call('snapshot')['Snapshot']['Revision'] == before['Revision']:
                    assert time.monotonic() < deadline, 'second frontend did not save'
                    time.sleep(.2)
                probe(first, 'conflict')
                saved_view = call('snapshot')['Snapshot']
                assert saved_view['Revision'] == before['Revision'] + 1
                assert saved_view['Tasks'][0]['Name'] == '已保存的任务' and saved_view['Tasks'][0]['Id'] == task
                assert saved_view['Position']['Epoch'] == before['Position']['Epoch']
                before = saved_view
            second.kill()
            second.wait(timeout=15)
            if running is None:
                # This fixture has no authorized script handles. Undo writes the calendar
                # without reading programs. Only the subsequent scripts page will fail.
                parked = directory / 'parked-scripts'
                original_ops = set((directory / 'operations').glob('*.json'))
                scripts.rename(parked)
                try:
                    probe(first, 'undo-fault')
                    deadline = time.monotonic() + 15
                    while True:
                        changed = set((directory / 'operations').glob('*.json')) - original_ops
                        if changed and call('snapshot')['Snapshot']['Revision'] == before['Revision'] + 1:
                            break
                        assert time.monotonic() < deadline, 'no acknowledged undo'
                        time.sleep(.2)
                    record, = changed
                    operation = str(uuid.UUID(record.stem))
                    assert call('operation', Operation=operation)['Revision'] == before['Revision'] + 1
                    probe(first, 'refresh-failed', operation)
                finally:
                    parked.rename(scripts)
                probe(first, 'query-undo', operation)
                before = call('snapshot')['Snapshot']
                assert before['Tasks'][0]['Id'] == task and before['Tasks'][0]['Name'] == '界面重接测试'
                assert before['Revision'] == saved_view['Revision'] + 1
                assert set((directory / 'operations').glob('*.json')) == original_ops | {record}
                print('PASS durable undo, refresh fault and original operation recovery', operation, flush=True)
            probe(first, 'reopen')
            assert first.wait(timeout=25) == 0
            shared = call('snapshot')['Snapshot']
            assert shared['Profile']['Policy']['HostPid'] == server.pid and shared['Active'] == running
            assert shared['Position']['Epoch'] == before['Position']['Epoch']
            if running is not None:
                assert starts.read_text().splitlines() == receipt and call('history')['History'] == [running]
            print('PASS concurrent frontends', first.pid, second.pid, 'draft conflict' if running is None else 'single dispatch', flush=True)
        finally:
            for process in pair:
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=15)
        for mode in ('normal', 'crash', 'reopen'):
            ui = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
            try:
                subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                '-File', str(Path(__file__).with_suffix('.ps1')), str(ui.pid), workspace, mode],
                               check=True, timeout=150)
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
            assert after['Position']['Epoch'] == before['Position']['Epoch'] and after['Active'] == running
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
                subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                '-File', str(Path(__file__).with_suffix('.ps1')), str(notice_ui.pid), workspace,
                                'notice', result['Batch']], check=True, timeout=115)
                assert notice_ui.wait(timeout=25) == 0
                after_read = call('notices')['Notices']
                assert [n['Id'] for n in after_read] == [n['Id'] for n in notices]
                assert [n['Read'] for n in after_read] == [True, False, False]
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
                subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                '-File', str(Path(__file__).with_suffix('.ps1')), str(ui.pid), workspace, 'ready'],
                               check=True, timeout=60)
                editor = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', workspace], cwd=root)
                try:
                    probe(editor, 'draft')
                    protected = call('start', **dict(intent, Operation=str(uuid.uuid4())))['Run']
                    probe(editor, 'veto')
                    protected_view = call('snapshot')['Snapshot']
                    assert protected_view['Latest']['Batch'] == protected['Batch']
                    assert protected_view['Latest']['State'] == 'completed' and protected_view['AutoExitBatch'] is None
                    assert protected_view['Profile']['Policy']['HostPid'] == server.pid and ui.poll() is None
                    assert protected_view['Tasks'] == before['Tasks'] and len(starts.read_text().splitlines()) == 2
                    probe(editor, 'reopen')
                    assert editor.wait(timeout=25) == 0
                    print('PASS second frontend draft vetoed auto-exit', protected['Batch'], flush=True)
                finally:
                    if editor.poll() is None:
                        editor.kill()
                        editor.wait(timeout=15)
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


def reject_mixed_package(candidate, scratch):
    # Compare complete, self-contained clients in disposable copies, never installed files.
    from check_workspace_rollback import retire_portable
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
    import _winapi
    import hashlib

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
    try:
        for stage, folder in [('current', candidate), ('portable', scratch / '工作区 portable'),
                              ('installed', scratch / '工作区 installed'), ('restored', candidate)]:
            assert folder.resolve().is_relative_to(scratch) and not os.getenv('GH_TOKEN')
            launcher = folder / 'client/Yomori.Control.exe'
            server = subprocess.Popen([str(folder / 'server/Yomori.Host.exe'), '--workspace', workspace, '--allow-local'],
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
            assert view['CanRunLocal'] and view['Active'] is None and not view['Automatic']
            if stage == 'current':
                request('complete-wizard', Revision=view['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
                        Name='manual', Version=view['Profile']['Version'])
                task = request('save-task', Revision=view['Revision'], Operation=str(uuid.uuid4()),
                               Name='中断回退', Executable='HostWorker.exe')
                slot = request('save-slot', Revision=task['Revision'], Name=task['ObjectId'], Operation=str(uuid.uuid4()))
                intent = dict(Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target=slot['ObjectId'])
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


if __name__ == '__main__':
    scratch = hosted_scratch()
    app, = (scratch / 'candidate').glob('*/Yomori.exe')
    assert app.resolve().is_relative_to(scratch / 'candidate')
    binding = check_default_launch(app.parent)
    before = binding.read_bytes(), binding.stat().st_mtime_ns
    exercise(app.parent)
    exercise(app.parent, scratch.parent / 'ui-worker')
    assert (binding.read_bytes(), binding.stat().st_mtime_ns) == before, 'Explicit launch changed the default'
    reject_mixed_package(app.parent, scratch)
    interrupted_rollback(app.parent, scratch, scratch.parent / 'ui-worker')
