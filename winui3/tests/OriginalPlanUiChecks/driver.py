"""P3. Run only from the hosted original UI driver, after its other workspaces shut down."""
from contextlib import contextmanager
from datetime import datetime, timedelta
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import time
from typing import NamedTuple
import uuid

import check_original_delivery as delivery
import check_workspace_ui as ui
from OriginalPlanUiChecks import evidence as reports


TASK = '长期计划校验'
WORKER = ('HostWorker.exe', 'HostWorker.dll', 'HostWorker.deps.json', 'HostWorker.runtimeconfig.json')
REFUSED = '此时段不在长期授权内，未认领。请在设置中核对本次规则和全部通道。'
DISABLED = '长期计划授权已关闭。未获得本次执行授权时，自动计划暂停。'


def ordinary(path):
    info = path.lstat()
    assert stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and path.resolve(strict=True) == path
    assert not getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    return path


def worker_hashes(folder, *, staged=False):
    assert folder.resolve(strict=True) == folder
    names = {file.name for file in folder.iterdir()}
    if staged:
        assert names == set(WORKER) | {'fixture.flag'}
        assert ordinary(folder / 'fixture.flag').stat().st_size == 0
    else:
        assert names - {'HostWorker.pdb'} == set(WORKER)
    return {name: delivery.digest(ordinary(folder / name)) for name in WORKER}


@contextmanager
def isolated(root):
    # Same checkout/attempt as the package. The UI also checks the published DLL's commit.
    scratch = ui.hosted_scratch()
    assert root.parent == scratch / 'candidate' and root.resolve(strict=True) == root
    for name in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'):
        ordinary(root / name)
    identity = reports.identity(scratch)
    assert 'YOMORI_PROGRAM_APPROVAL' not in os.environ
    source = scratch.parent / 'ui-worker'
    hashes = worker_hashes(source)
    base = Path(os.environ['LOCALAPPDATA']) / 'Yomori'
    directory = base / 'HostWorkspaces' / uuid.uuid4().hex
    assert directory.resolve() == directory
    directory.mkdir()
    scripts = directory / 'scripts'
    scripts.mkdir()
    for name in WORKER:
        shutil.copyfile(source / name, scripts / name)
    (scripts / 'fixture.flag').touch(exist_ok=False)
    assert worker_hashes(scripts, staged=True) == hashes
    binding = ui.binding_path(base, root)
    assert binding.resolve() == binding
    binding.parent.mkdir(exist_ok=True, parents=True)
    ident = directory.name.encode('ascii')
    with binding.open('xb') as stream:
        stream.write(ident)
    stamp = binding.stat()
    try:
        yield directory, hashes, identity
    finally:
        current = ordinary(binding).stat()
        assert os.path.samestat(stamp, current) and current.st_mtime_ns == stamp.st_mtime_ns
        assert binding.read_bytes() == ident
        binding.unlink()


def check_target(root, directory):
    scratch = ui.hosted_scratch()
    assert root.parent == scratch / 'candidate' and root.resolve(strict=True) == root
    base = Path(os.environ['LOCALAPPDATA']) / 'Yomori'
    assert directory == base / 'HostWorkspaces' / uuid.UUID(directory.name).hex
    assert directory.resolve(strict=True) == directory
    assert ordinary(ui.binding_path(base, root)).read_bytes() == directory.name.encode('ascii')
    assert 'YOMORI_PROGRAM_APPROVAL' not in os.environ
    assert not os.path.lexists(directory / 'next-launch.programs.protected')


def restricted(view, pid):
    policy = view['Profile']['Policy']
    assert policy['HostPid'] == pid and policy['Mcp'] == 'off'
    assert not any(policy[k] for k in ('AgentEnabled', 'DesktopEnabled', 'Replay', 'AgentReplay', 'AgentRepair',
                                       'SessionFinish', 'Shots', 'AutoConnect'))
    assert not any(view[k] for k in ('CanRunLocal', 'AllowGraphics', 'AllowInput', 'Maintenance', 'Unresolved'))


@contextmanager
def normal_host(root, directory, epochs):
    # No launch ticket, fixture approval utility, or additional capabilities. Never retry writes.
    check_target(root, directory)
    cmd = [str(root / 'server/Yomori.Host.exe'), '--workspace', directory.name]
    host = subprocess.Popen(cmd, cwd=root / 'server', stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    epoch = None

    def call(method, *, denied=False, **fields):
        assert host.poll() is None
        result = subprocess.run([str(root / 'client/Yomori.Control.exe'), directory.name, 'request'],
                                input=json.dumps(dict(Method=method, **fields)) + '\n', encoding='utf-8',
                                capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW, timeout=15)
        if result.returncode == 5 and epoch is None and method == 'snapshot':
            raise ConnectionError()
        assert result.returncode == (3 if denied else 0) and (method == 'shutdown' or host.poll() is None)
        reply = json.loads(result.stdout)
        if denied:
            fault = reply['Error']
            assert fault['Code'] == 'denied' and fault['Stage'] == 'preflight' and not fault['MayHaveApplied']
            assert reply['Run'] is None
        else:
            assert reply['Error'] is None
        assert epoch is None or reply['Position']['Epoch'] == epoch
        if method == 'snapshot':
            restricted(reply['Snapshot'], host.pid)
            assert reply['Snapshot']['Position'] == reply['Position']
        return reply

    try:
        for attempt in range(4):
            try:
                view = call('snapshot')['Snapshot']
                break
            except ConnectionError:
                if attempt == 3 or host.poll() is not None:
                    raise
                time.sleep(.25)
        epoch = view['Position']['Epoch']
        assert uuid.UUID(epoch).int and epoch not in epochs and view['Active'] is None
        epochs.add(epoch)
        yield host, call, view
        call('prepare-shutdown')
        call('shutdown')
        assert host.wait(timeout=15) == 0
    finally:
        if host.poll() is None:
            host.kill()
            host.wait(timeout=15)


@contextmanager
def frontend(root, directory, batch=None):
    check_target(root, directory)
    args = [] if batch is None else ['--show-run', uuid.UUID(batch).hex]
    app = subprocess.Popen([str(root / 'Yomori.exe'), '--host-workspace', directory.name, *args], cwd=root,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        yield app
        assert app.wait(timeout=25) == 0
    finally:
        ui.stop_ui(app)


def slots(now):
    # Local calendar minutes, including 23:59 -> 00:00. Keep full dates for the evidence checks.
    first = now.replace(second=0, microsecond=0) + timedelta(minutes=2)
    return first, first + timedelta(minutes=1)


def prepare(call, view):
    assert view['Profile']['Policy']['WizardPending'] and not view['Automatic'] and not view['Tasks']
    revision = view['Revision']

    def edit(method, **fields):
        nonlocal revision
        result = call(method, Revision=revision, Operation=str(uuid.uuid4()), **fields)
        revision = result['Revision']
        return result['ObjectId']

    edit('complete-wizard', Enabled=True, Name='manual', Version=view['Profile']['Version'])
    task = edit('save-task', Name=TASK, Executable=WORKER[0])
    rules = {due: edit('save-slot', Name=task, Scope='daily', Time=due.strftime('%H:%M')) for due in slots(datetime.now())}
    edit('automatic', Enabled=True)
    current = call('snapshot')['Snapshot']
    assert current['Automatic'] and not current['Profile']['Policy']['WizardPending']
    assert current['Revision'] == revision and len(set(rules.values())) == 2
    row, = current['Tasks']
    assert (row['Id'], row['Name'], row['Executable']) == (task, TASK, WORKER[0]) and row['Enabled'] and not row['Children']
    assert len(current['Today']) == 2 and current['TodayScope'] == 'daily'
    assert {r['Id']: r['Time'] for r in current['Today']} == {s: t.strftime('%H:%M') for t, s in rules.items()}
    for slot in current['Today']:
        queue, = slot['Queues']
        assert queue['Channel'] == '' and queue['Enabled'] and queue['Tasks'] == [task] and queue['Finish'] == 'keep'
    return current, rules

def unchanged(directory, basis, view, config, grant):
    assert view['Automatic'] and not view['Profile']['Policy']['WizardPending']
    assert all(view[k] == basis[k] for k in ('Revision', 'Tasks', 'Today', 'TodayScope'))
    assert view['Profile']['Version'] == basis['Profile']['Version']
    assert delivery.digest(ordinary(directory / 'config.json')) == config
    manifest = directory / 'scheduled-plans.protected'
    if grant is None:
        assert not os.path.lexists(manifest)
    else:
        assert delivery.digest(ordinary(manifest)) == grant
    assert not os.path.lexists(directory / 'next-launch.programs.protected')


def placement(directory, view):
    path = ordinary(directory / 'window-placement.json')
    record = delivery.read_manifest(path)
    window = view['Profile']['Window']
    assert uuid.UUID(record['Revision']).int and record['Maximized'] is True
    assert all(record[k] == window[k] for k in ('X', 'Y', 'Width', 'Height', 'Maximized'))
    assert window['PlacementVersion'] == delivery.digest(path).upper()
    return window['PlacementVersion']


def claims(directory):
    calendar = ordinary(directory / 'daily_orchestration.v2.json')
    return json.loads(calendar.read_text('utf-8-sig'))['Runs']


def empty(directory, call):
    assert not os.path.lexists(directory / 'scripts/starts.txt')
    rows = claims(directory)
    assert rows == [] and call('history')['History'] == []
    return len(rows)


def deny_manual(call, revision, slot):
    call('start', denied=True, Target=slot, Revision=revision, Operation=str(uuid.uuid4()))


def wait_for(host, when, ready, seconds=15):
    # Do not keep a client open at a clock boundary. Never start a second Host on timeout.
    limit = time.monotonic() + (when - datetime.now()).total_seconds() + seconds
    while True:
        assert host.poll() is None and time.monotonic() < limit
        now = datetime.now()
        assert now < when + timedelta(seconds=seconds)
        if now >= when and (value := ready()):
            assert host.poll() is None and datetime.now() < when + timedelta(seconds=seconds)
            return value
        time.sleep(.25)


def check_refusal(host, call, directory, due):
    def refused():
        view = call('snapshot')['Snapshot']
        assert not view['Active'] and not view['Latest'] and view['Warning'] in (None, REFUSED)
        return view if view['Warning'] == REFUSED else None

    before = call('snapshot')['Snapshot']
    assert before['Warning'] is None and not before['Active'] and not before['Latest']
    assert (due - datetime.now()).total_seconds() >= 8
    after = wait_for(host, due, refused)
    assert after['Position']['Sequence'] > before['Position']['Sequence']
    assert after['TodayKey'] == due.date().isoformat()
    return empty(directory, call)


def start_and_finish(host, call, directory, due, slot):
    starts = directory / 'scripts/starts.txt'
    wait_for(host, due, lambda: starts.exists() and starts.stat().st_size)
    active = call('snapshot')['Snapshot']['Active']
    assert active['Slot'] == slot and active['State'] == 'running' and active['Claim']
    (directory / 'scripts/finish.flag').touch(exist_ok=False)
    wait_for(host, due, lambda: call('snapshot')['Snapshot']['Active'] is None, seconds=30)
    return active


class Outcome(NamedTuple):
    result: dict
    claim: dict
    pid: str
    counts: tuple[int, int, int, int]


def outcome(directory, call, active, due):
    runs = call('history')['History']
    result, = runs
    assert all(result[k] == active[k] for k in ('Operation', 'Batch', 'Claim', 'Started', 'Slot'))
    assert result['State'] == 'completed' and result['Finished'] and result['Channel'] == ''
    lane, = result['Channels']
    assert lane['State'] == 'completed' and lane['Channel'] == '' and lane['Claim'] == result['Claim']
    rows = claims(directory)
    row, = rows
    assert row['ChannelId'] == '' and row['Day'] == due.date().isoformat() and row['Time'] == due.strftime('%H:%M')
    assert row['SlotId'] == result['Slot'] and row['Token'] == result['Claim'] and row['BatchId'] == result['Batch']
    assert row['TaskNames'] == [TASK] and row['Status'] == 'dispatched'
    for timestamp in (row['ClaimedAt'], result['Started']):
        instant = datetime.fromisoformat(timestamp)
        assert instant.tzinfo and 0 <= instant.timestamp() - due.timestamp() < 15
    lines = ordinary(directory / 'scripts/starts.txt').read_text('ascii').splitlines()
    pid, = lines
    assert pid.isdecimal() and int(pid) > 0
    page = call('stats-page', Target=result['Batch'])
    assert page['Run'] == result and page['ObjectId'] == result['Batch'] and not page['More']
    stats = page['Activity']
    step, = stats
    assert step['State'] == 'completed' and step['Channel'] == '' and step['Name'] == TASK
    return Outcome(result, row, pid, (len(rows), len(lines), len(runs), len(stats)))


def exercise_plans(root):
    scratch = ui.hosted_scratch()
    epochs = set()
    with isolated(root) as (directory, hashes, identity):
        scripts = directory / 'scripts'
        with normal_host(root, directory, epochs) as (_, call, view):
            basis, rules = prepare(call, view)
            first, due = rules
            times = ','.join(t.strftime('%H:%M') for t in rules)
            config = delivery.digest(ordinary(directory / 'config.json'))
            unchanged(directory, basis, basis, config, None)
            deny_manual(call, basis['Revision'], rules[due])
            with frontend(root, directory) as app:
                ui.probe(app, directory.name, 'plan-select', times)
                grant = delivery.digest(ordinary(directory / 'scheduled-plans.protected'))
                pending = call('snapshot')['Snapshot']
                assert '长期计划授权已保存，当前未生效' in pending['Warning']
                assert pending['Profile']['Window']['Maximized'] is False
                unchanged(directory, basis, pending, config, grant)
                ui.probe(app, directory.name, 'plan-close')
            closed = call('snapshot')['Snapshot']
            unchanged(directory, basis, closed, config, grant)
            saved = placement(directory, closed)
            assert saved != pending['Profile']['Window']['PlacementVersion']
            empty(directory, call)
        assert worker_hashes(scripts, staged=True) == hashes
        with normal_host(root, directory, epochs) as (host, call, view):
            unchanged(directory, basis, view, config, grant)
            assert placement(directory, view) == saved
            deny_manual(call, basis['Revision'], rules[due])
            empty(directory, call)
            refused = check_refusal(host, call, directory, first)
            assert worker_hashes(scripts, staged=True) == hashes
            active = start_and_finish(host, call, directory, due, rules[due])
            evidence = outcome(directory, call, active, due)
            result = evidence.result
            current = call('snapshot')['Snapshot']
            assert current['Latest'] == result and current['Active'] is None
            unchanged(directory, basis, current, config, grant)
            with frontend(root, directory, result['Batch']) as app:
                ui.probe(app, directory.name, 'plan-revoke', times + ',' + result['Batch'])
            revoked = call('snapshot')['Snapshot']
            assert DISABLED in revoked['Warning'] and revoked['Latest'] == result
            unchanged(directory, basis, revoked, config, None)
            deny_manual(call, basis['Revision'], rules[due])
            assert outcome(directory, call, active, due) == evidence
        with normal_host(root, directory, epochs) as (_, call, view):
            unchanged(directory, basis, view, config, None)
            assert view['Warning'] == DISABLED and view['Latest'] == result
            assert placement(directory, view) == saved
            deny_manual(call, basis['Revision'], rules[due])
            final = outcome(directory, call, active, due)
            assert final == evidence
    # Persist just the candidate identity and numeric counts. No workspace or process identifiers.
    accepted, starts, runs, steps = evidence.counts
    receipt = dict(unselectedClaims=refused, selectedClaims=accepted, starts=starts, settlements=runs,
                   taskStats=steps, epochs=len(epochs), revokedRestartClaims=final.counts[0] - accepted)
    with (scratch / 'plan-counts.json').open('x', encoding='ascii') as output:
        json.dump(dict(identity, counts=receipt), output)
