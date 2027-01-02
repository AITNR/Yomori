"""Hosted-only local P3 boundaries. The two isolated batches do not exercise remote agents."""
from contextlib import contextmanager, ExitStack
import json
import os
from pathlib import Path
import subprocess
import time
import uuid

import check_original_delivery as delivery
import check_workspace_rollback as rollback
import check_workspace_ui as ui
from OriginalPlanUiChecks.driver import check_target, claims, isolated, ordinary, restricted, worker_hashes
from OriginalPhaseUiChecks import evidence


TASK = '退出阶段校验'
DELAY = 8
WAIT = f'连接前等待 {DELAY} 秒'
PREFLIGHT, WAITING, RUNNING, FINISHING = evidence.PHASES


def until(read, seconds=20):
    limit = time.monotonic() + seconds
    while time.monotonic() < limit:
        if value := read():
            return value
        time.sleep(.1)
    raise TimeoutError('phase barrier unavailable')


def prepare(call, view):
    assert view['Profile']['Policy']['WizardPending'] and not view['Automatic']
    assert not view['Tasks'] and not view['Today'] and not view['Latest']
    revision = view['Revision']

    def edit(method, **fields):
        nonlocal revision
        result = call(method, Operation=str(uuid.uuid4()), Revision=revision, **fields)
        revision = result['Revision']
        return result['ObjectId']

    edit('complete-wizard', Version=view['Profile']['Version'], Name='manual', Enabled=True)
    task = edit('save-task', Name=TASK, Executable='HostWorker.exe')
    slot = edit('save-slot', Name=task)
    edit('append-wait', Target=slot, Seconds=DELAY, Enabled=True, Destination=0)
    for option in ('notify_local_task_done', 'channel-notices'):
        profile = call('snapshot')['Snapshot']['Profile']
        edit('profile', Target=option, Enabled=True, Version=profile['Version'])
    return task, slot, revision


@contextmanager
def local_host(root, directory, hashes):
    check_target(root, directory)
    scratch = ui.hosted_scratch()
    scripts = directory / 'scripts'
    assert worker_hashes(scripts, staged=True) == hashes
    server = subprocess.Popen([str(root / 'server/Yomori.Host.exe'), '--workspace', directory.name],
                              cwd=root / 'server', creationflags=subprocess.CREATE_NO_WINDOW,
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    epoch = None
    sequence = -1

    def call(method, **fields):
        nonlocal sequence
        args = [str(root / 'client/Yomori.Control.exe'), directory.name, 'request']
        if epoch:
            assert server.poll() is None
            args.append(epoch)
        result = subprocess.run(args, input=json.dumps(dict(Method=method, **fields)) + '\n',
                                encoding='utf-8', capture_output=True, timeout=15, check=True,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        reply = json.loads(result.stdout)
        assert reply['Error'] is None and not reply['More']
        if epoch:
            assert reply['Position']['Epoch'] == epoch and reply['Position']['Sequence'] >= sequence
            sequence = reply['Position']['Sequence']
        if method == 'snapshot':
            assert reply['Snapshot']['Position'] == reply['Position']
        return reply

    try:
        def ready():
            assert server.poll() is None
            try:
                return call('snapshot')['Snapshot']
            except subprocess.CalledProcessError as error:
                if error.returncode != 5:
                    raise
        view = until(ready)
        restricted(view, server.pid)
        task, slot, revision = prepare(call, view)
        assert worker_hashes(scripts, staged=True) == hashes
        server, basis = ui.authorize_worker(root, scratch.parent / 'ui-worker', directory, server, call)
        epoch = basis['Position']['Epoch']
        sequence = basis['Position']['Sequence']
        assert uuid.UUID(epoch).int and basis['Revision'] == revision and sequence >= 0
        saved, = basis['Tasks']
        assert (saved['Id'], saved['Name'], saved['Executable']) == (task, TASK, 'HostWorker.exe')
        assert saved['Enabled'] and not saved['Children'] and saved['WaitMode'] == 'direct_process'
        assert basis['Profile']['Preferences']['NotifyLocalTaskDone'] and basis['Profile']['ChannelNotices']
        assert basis['Settings']['Notifications']
        today, = basis['Today']
        assert today['Id'] == slot and today['Time'] is None
        assert today['Queues'] == [dict(Channel='', Enabled=True, Tasks=['', task], Waits=[DELAY, 0],
                                      EnabledEntries=[True, True], BeforeConnect=[True, False], Finish='keep')]
        assert worker_hashes(scripts, staged=True) == hashes
        (scripts / 'ui-lifecycle.flag').touch(exist_ok=False)
        yield server, call, basis
    finally:
        try:
            (scripts / 'finish.flag').touch(exist_ok=True)
        finally:
            if server.poll() is None:
                server.kill()
                server.wait(timeout=15)


def check_view(view, basis, pid):
    policy = view['Profile']['Policy']
    assert policy['HostPid'] == pid == basis['Profile']['Policy']['HostPid']
    assert policy['Started'] == basis['Profile']['Policy']['Started']
    assert view['Position']['Epoch'] == basis['Position']['Epoch']
    assert all(view[k] == basis[k] for k in ('Revision', 'Tasks', 'TodayKey', 'Today', 'TodayScope'))
    assert view['Profile']['Version'] == basis['Profile']['Version'] and view['CanRunLocal'] is True
    assert not any(view[k] for k in ('Maintenance', 'Unresolved', 'Automatic', 'Desktop', 'Surfaces',
                                    'AllowInput', 'AllowGraphics', 'ShutdownBatch', 'AutoExitBatch'))
    assert not view['Profile']['AutoExit'] and policy['Mcp'] == 'off'
    assert not any(policy[k] for k in ('WizardPending', 'AgentEnabled', 'DesktopEnabled', 'AutoConnect',
                                      'Replay', 'AgentReplay', 'AgentRepair', 'Shots', 'SessionFinish',
                                      'Pending', 'Viewers'))


def check_claim(run, rows, basis, operation):
    row, = rows
    lane, = run['Channels']
    assert run['Operation'] == operation and run['Slot'] == basis['Today'][0]['Id']
    assert uuid.UUID(run['Batch']).hex == run['Batch'] and uuid.UUID(run['Claim']).hex == run['Claim']
    assert row['BatchId'] == run['Batch'] and row['Token'] == run['Claim'] == lane['Claim']
    assert row['SlotId'] == run['Slot'] and row['Day'] == basis['TodayKey'] and row['Status'] == 'dispatched'
    assert row['ChannelId'] == run['Channel'] == lane['Channel'] == '' and row['TaskNames'] == [WAIT, TASK]
    assert run['Generation'] is lane['Generation'] is run['CommandId'] is lane['CommandId'] is None
    assert run['State'] == 'running' and run['Finished'] is run['ExitCode'] is None
    assert lane['State'] == 'running' and lane['Finished'] is lane['ExitCode'] is None
    assert not lane['CanPause'] and not lane['CanResume']


def check_steps(page, run, phase):
    assert page['ObjectId'] == run['Batch'] and page['Run'] == run
    steps = list(reversed(page['Activity']))
    expected = [(1, WAIT, 'started')]
    if phase != WAITING:
        expected.extend([(1, WAIT, 'completed'), (2, TASK, 'started')])
    if phase == 'settled':
        expected.append((2, TASK, 'completed'))
    assert [(row['Index'], row['Name'], row['State']) for row in steps] == expected
    assert all(row['Channel'] == '' and row['Child'] is None for row in steps)
    return steps


def starts(directory):
    path = directory / 'scripts/starts.txt'
    return ordinary(path).read_text('ascii').splitlines() if path.exists() else []


def stamp_path(directory, batch):
    return directory / 'logs' / (batch + '.steps.processes.json')


@contextmanager
def observe_worker(directory, batch):
    # Read-only handle pins this specific creation, even if Windows reuses its PID later.
    import _winapi
    import ctypes as ct
    path = stamp_path(directory, batch)
    until(lambda: path.exists() and starts(directory), DELAY + 20)
    stamp, = delivery.read_manifest(ordinary(path))
    pid = stamp['Pid']
    assert stamp['Batch'] == batch and starts(directory) == [str(pid)] and type(pid) is int and pid > 0
    handle = _winapi.OpenProcess(0x00101000, False, pid)  # SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    try:
        kernel = ct.windll.kernel32
        native = ct.c_void_p(handle)
        image = ct.create_unicode_buffer(32768)
        size = ct.c_uint(len(image))
        assert kernel.QueryFullProcessImageNameW(native, 0, image, ct.byref(size))
        assert Path(image.value) == ordinary(directory / 'scripts/HostWorker.exe')
        times = [ct.c_uint64() for _ in range(4)]
        assert kernel.GetProcessTimes(native, *(ct.byref(t) for t in times))
        assert stamp['StartedUtc'] == times[0].value + 504911232000000000  # FILETIME -> .NET ticks
        session = ct.c_uint()
        assert kernel.ProcessIdToSessionId(pid, ct.byref(session)) and session.value == stamp['Session']

        def worker_exit(timeout=0):
            status = _winapi.WaitForSingleObject(handle, timeout)
            assert status in (0, 258)
            return _winapi.GetExitCodeProcess(handle) if status == 0 else None

        assert worker_exit() is None
        yield stamp, worker_exit
    finally:
        _winapi.CloseHandle(handle)


def barrier(phase, directory, server, call, basis, intent, run, worker, original_claims):
    assert phase in evidence.PHASES and server.poll() is None
    view = call('snapshot')['Snapshot']
    check_view(view, basis, server.pid)
    rows = claims(directory)
    assert rows == original_claims
    lines = starts(directory)
    paused = phase in (WAITING, FINISHING)
    assert view['Active'] == ui.local_projection(run, paused=paused) and view['Latest'] == run
    assert call('history')['History'] == ([] if run is None else [run])
    assert not call('notices')['Notices'] and view['Unread'] == 0
    exited = False
    if phase == PREFLIGHT:
        assert run is None and not rows and not lines
        fields = {k: v for k, v in intent.items() if k != 'Operation'}
        assert call('preflight', **fields)['Checks'] == [dict(Channel='', Steps=2, Problem=None, AgentWaitSeconds=0)]
    else:
        check_claim(run, rows, basis, intent['Operation'])
        check_steps(call('activity', Target=run['Batch']), run, phase)
        path = stamp_path(directory, run['Batch'])
        if phase == WAITING:
            assert not lines and not path.exists()
        else:
            stamp, poll = worker
            assert delivery.read_manifest(ordinary(path)) == [stamp] and lines == [str(stamp['Pid'])]
            code = poll()
            assert code == (0 if phase == FINISHING else None)
            exited = code == 0
    assert (directory / 'scripts/finish.flag').exists() == (phase == FINISHING)
    assert server.poll() is None
    return dict(claims=len(rows), starts=len(lines), settlements=int(bool(view['Latest'] and view['Latest']['Finished'])),
                workerExited=int(exited), paused=int(bool(run and view['Active']['Channels'][0]['CanResume'])),
                viewers=view['Profile']['Policy']['Viewers'])


def exit_and_reopen(mode, phase, app, launch, observe, workspace, batch=''):
    # The first waiting view belongs to the UI that preceded start. Every later
    # --show-run launch must display this exact active batch and the right control.
    assert mode in evidence.MODES and phase in evidence.PHASES and bool(batch) == (phase != PREFLIGHT)
    label = 'phase-confirm' if phase == PREFLIGHT else 'phase-running' if phase == RUNNING else 'phase-paused'
    ui.probe(app, workspace, label, '' if phase == WAITING else batch)
    before = observe()
    assert app.poll() is None
    if mode == 'normal':
        if phase == PREFLIGHT:
            ui.probe(app, workspace, 'phase-cancel')
        ui.probe(app, workspace, 'reopen')  # existing UIA menu: only exit the frontend
    else:
        app.kill()
    code = app.wait(timeout=25)
    assert code == (0 if mode == 'normal' else 1)
    assert observe() == before
    reopened = launch(batch)
    assert reopened.pid != app.pid
    ui.probe(reopened, workspace, label, batch)
    assert observe() == before and reopened.poll() is None
    if phase == PREFLIGHT:
        ui.probe(reopened, workspace, 'phase-cancel')
        assert observe() == before
    return reopened, dict(closed=app.pid, opened=reopened.pid,
                          counts=dict(before, frontendExit=code, reconnected=1))


def settlement(directory, server, call, basis, intent, run, worker, original_claims):
    stamp, poll = worker
    batch = run['Batch']
    until(lambda: call('snapshot')['Snapshot']['Active'] is None)
    result = call('operation', Operation=intent['Operation'])['Run']
    lane, = run['Channels']
    finished = result['Finished']
    terminal = dict(State='completed', ExitCode=0, Finished=finished)
    assert finished and result == dict(run, Channels=[dict(lane, **terminal)], **terminal)
    # Replay the very same intent only after the confirmed terminal result.
    assert call('start', **intent)['Run'] == result
    view = call('snapshot')['Snapshot']
    check_view(view, basis, server.pid)
    assert view['Active'] is None and view['Latest'] == result
    history = call('history')['History']
    assert history == [result]
    rows = claims(directory)
    assert rows == original_claims
    check_claim(run, rows, basis, intent['Operation'])
    lines = starts(directory)
    assert lines == [str(stamp['Pid'])] and poll() == 0
    assert delivery.read_manifest(ordinary(stamp_path(directory, batch))) == [stamp]
    steps = check_steps(call('activity', Target=batch), result, 'settled')
    page = call('stats-page', Target=batch)
    assert page['Run'] == result and page['ObjectId'] == batch and page['Activity'] == [steps[-1]]
    assert steps[-1]['DurationMs'] > 0 and steps[-1]['ExitCode'] == 0
    notices = call('notices')['Notices']
    assert sorted(n['Title'] for n in notices) == sorted(['任务已完成', '通道已完成', '批次已完成'])
    assert len({n['Id'] for n in notices}) == 3 and all(n['Batch'] == batch and not n['Read'] for n in notices)
    assert view['Unread'] == len(notices)
    totals, = call('totals')['Totals']
    assert totals['Channel'] == '' and totals['Completed'] == 1
    assert not any(totals[k] for k in ('Failed', 'Stopped', 'Uncertain'))
    return dict(claims=len(rows), starts=len(lines), channelSettlements=totals['Completed'],
                batchSettlements=len(history), taskStats=len(page['Activity']), notices=len(notices), workerExit=poll())


def scenario(root, directory, hashes, mode):
    with local_host(root, directory, hashes) as (server, call, basis), ExitStack() as owned:
        intent = dict(Target=basis['Today'][0]['Id'], Revision=basis['Revision'], Scope=basis['TodayKey'],
                      Version=basis['Profile']['Version'], Operation=str(uuid.uuid4()))
        run = worker = None
        original_claims = []
        points = {}

        def launch(batch):
            check_target(root, directory)
            assert server.poll() is None
            target = ['--show-run', uuid.UUID(batch).hex] if batch else []
            app = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', directory.name, *target],
                                   cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            owned.callback(ui.stop_ui, app)
            return app

        def cycle(phase, app):
            def observe():
                return barrier(phase, directory, server, call, basis, intent, run, worker, original_claims)
            fresh, points[phase] = exit_and_reopen(mode, phase, app, launch, observe, directory.name,
                                                   run['Batch'] if run else '')
            return fresh

        app = cycle(PREFLIGHT, launch(''))
        check_target(root, directory)
        for name, expected in hashes.items():
            assert delivery.digest(ordinary(directory / 'scripts' / name)) == expected
        run = call('start', **intent)['Run']
        batch = run['Batch']
        original_claims = claims(directory)
        check_claim(run, original_claims, basis, intent['Operation'])

        def pause():
            assert call('pause-run', Target=batch)['Run'] == ui.local_projection(run, paused=True)

        # Pause the admitted wait, not a scheduler tick or an arbitrary delay.
        until(lambda: call('activity', Target=batch)['Activity'], DELAY)
        pause()
        app = cycle(WAITING, app)
        assert call('resume-run', Target=batch)['Run'] == ui.local_projection(run)
        worker = owned.enter_context(observe_worker(directory, batch))
        app = cycle(RUNNING, app)
        pause()
        # LocalExecutor awaits LeaveLocalAsync after process exit. Hold that
        # boundary with the public pause command, never corrupt the journal.
        (directory / 'scripts/finish.flag').touch(exist_ok=False)
        stamp, poll = worker
        assert poll(15000) == 0
        app = cycle(FINISHING, app)
        ui.probe(app, directory.name, 'reopen')
        assert app.wait(timeout=25) == 0
        barrier(FINISHING, directory, server, call, basis, intent, run, worker, original_claims)
        resumed = call('resume-run', Target=batch)['Run']
        assert resumed['Batch'] == batch and resumed['Operation'] == run['Operation'] and resumed['Claim'] == run['Claim']
        final = settlement(directory, server, call, basis, intent, run, worker, original_claims)
        call('prepare-shutdown')
        call('shutdown')
        final['hostExit'] = server.wait(timeout=15)
        assert final['hostExit'] == 0
        rollback.require_cold(directory)
        final['lockReleased'] = 1
        policy = basis['Profile']['Policy']
        return dict(host=server.pid, started=policy['Started'], epoch=basis['Position']['Epoch'],
                    operation=run['Operation'], batch=batch, claim=run['Claim'], worker=stamp['Pid'],
                    workerStarted=stamp['StartedUtc'], points=points, final=final)


def exercise_phases(root):
    scratch = ui.hosted_scratch()
    cases = {}
    package = None
    for mode in evidence.MODES:
        started = time.monotonic_ns()
        # Only the disposable staging and hash checks are shared with the plan driver.
        with isolated(root) as (directory, hashes, source):
            if package is None:
                package = source
            assert source == package
            cases[mode] = scenario(root, directory, hashes, mode)
        assert not os.path.lexists(ui.binding_path(directory.parent.parent, root))
        cases[mode]['final']['bindingReleased'] = 1
        cases[mode]['elapsedMs'] = (time.monotonic_ns() - started) // 1_000_000
    receipt = dict(package=package, cases=cases)
    evidence.validate(receipt, package)
    with (scratch / 'phase-counts.json').open('x', encoding='ascii') as output:
        json.dump(receipt, output)
