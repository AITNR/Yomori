"""A09. Seed a disposable calendar once, then use only the original WinUI pages to edit it."""
from collections import Counter
import os
from pathlib import Path
import subprocess
import time
import uuid

from check_original_delivery import read_manifest, require
import check_workspace_ui as ui
from OriginalPlanUiChecks.driver import (check_target, claims, frontend, isolated, normal_host,
                                         ordinary, worker_hashes)
from OriginalUndoJourneyChecks import evidence


TASK = '撤销测试任务'
CHANNEL = '撤销测试通道'
CHILDREN = ('步骤甲', '步骤乙')
WORKER = 'HostWorker.exe'
LAYOUT = ('SurfaceMainChannel', 'SurfaceLayoutMode', 'SurfaceLayoutRatios', 'SurfaceSlotOrder')


def remaining(deadline):
    seconds = deadline - time.monotonic()
    require(seconds > 0, 'undo scenario timeout')
    return seconds


def prepare(call, view, deadline):
    require(view['Profile']['Policy']['WizardPending'] and not view['Automatic'] and not view['Tasks']
            and not view['Today'] and not view['Profile']['Channels'], 'nonempty undo fixture')
    revision = view['Revision']

    def write(method, **fields):
        nonlocal revision
        remaining(deadline)
        result = call(method, Operation=str(uuid.uuid4()), Revision=revision, **fields)
        revision = result['Revision']
        return result['ObjectId']

    write('complete-wizard', Enabled=True, Name='manual', Version=view['Profile']['Version'])
    channel = write('channel-target', Name=CHANNEL, Enabled=True,
                    Endpoint=dict(Host='192.0.2.12', Account='undo-fixture'),
                    Version=call('snapshot')['Snapshot']['Profile']['Version'])
    # Only the offline queue is enabled. No listener, credential, connection or launch grant.
    write('configure-channel', Channel=channel, Enabled=True,
          Version=call('snapshot')['Snapshot']['Profile']['Version'])
    task = write('save-task', Name=TASK, Executable=WORKER)
    for seconds, name in enumerate(CHILDREN, 1):
        write('save-child', Target=task, Name=name, Executable=WORKER, Seconds=seconds)
    slot = write('save-slot', Name=task, Scope='daily')
    for target, seconds in (('', 7), (channel, 13)):
        write('append-wait', Target=slot, Scope='daily', Channel=target, Destination=0, Seconds=seconds)
    basis = call('snapshot')['Snapshot']
    row, = basis['Tasks']
    remote, = basis['Profile']['Channels']
    require(basis['Revision'] == revision and basis['Today'][0]['Id'] == slot and
            (remote['Id'], remote['Name'], remote['Enabled']) == (channel, CHANNEL, True) and
            (row['Id'], row['Name'], row['Executable']) == (task, TASK, WORKER) and row['Enabled'], 'fixture identity')
    require(len({uuid.UUID(child['Id']) for child in row['Children']}) == 2 and
            [(c['Name'], c['DelaySeconds'], c['Kind'], c['Executable'], c['Enabled']) for c in row['Children']]
            == [(name, i, 'script', WORKER, True) for i, name in enumerate(CHILDREN, 1)], 'fixture children')
    return basis


def check_state(basis, view, depth, version):
    # depth counts retained edits in the original 21-step journey. After the last undo it is 1, not 0.
    profile = view['Profile']
    require(view['Position']['Epoch'] == basis['Position']['Epoch'] and
            profile['Policy']['HostPid'] == basis['Profile']['Policy']['HostPid'] and
            profile['Channels'] == basis['Profile']['Channels'] and
            all(profile['Window'][k] == basis['Profile']['Window'][k] for k in LAYOUT), 'host or layout changed')
    require(not profile['Policy']['WizardPending'] and not view['Automatic'] and not view['Agents'] and
            view['Active'] is None and view['Latest'] is None and view['Unresolved'] is None and
            view['TodayScope'] == 'daily', 'unexpected runtime state')
    original, = basis['Tasks']
    children = original['Children']
    if depth // 2 % 2:
        children = children[::-1]
    require(view['Tasks'] == [dict(original, Version=version, Children=children)], 'task identity, order or version')
    channels = ['', profile['Channels'][0]['Id']]
    queues = []
    for index, delay in enumerate((7, 13)):
        # Both queues keep a distinct wait. The original task and both children move together after it.
        has_task = (depth + 1) // 2 % 2 == index
        tasks = ['', original['Id']] if has_task else ['']
        queues.append(dict(Channel=channels[index], Enabled=True, Tasks=tasks, Waits=[delay, 0] if has_task else [delay],
                           EnabledEntries=[True] * len(tasks), BeforeConnect=[False] * len(tasks), Finish='keep'))
    slot, = basis['Today']
    require(not slot['Time'] and view['Today'] == [dict(slot, Channels=channels, Queues=queues,
            Tasks=[task for queue in queues for task in queue['Tasks']])], 'channel or entry order')


def check_step(basis, previous, view, record, operation, heads, index):
    undo = index > 21
    depth = 42 - index if undo else index
    moved = (depth + int(undo)) % 2 == 1
    intent = record['Intent']
    require(view['Revision'] == previous['Revision'] + 1 == record['Revision'] and
            intent['Revision'] == previous['Revision'] and intent['Version'] == previous['Profile']['Version'] and
            uuid.UUID(intent['Operation']).hex == operation and record['State'] == 'completed' and
            record['Run'] is None and record['Error'] is None, 'unconfirmed operation')
    if undo:
        require(intent['Method'] == 'undo' and intent['Target'] == heads[-1] == uuid.UUID(previous['LastEdit']).hex,
                'wrong saved undo target')
        # The first save is evicted by save 21. It cannot become the head again.
        expected = heads[-2] if len(heads) > 2 else None
    else:
        require(intent['Method'] == 'task-edit' and record['ObjectId'] == (None if moved else basis['Tasks'][0]['Id']),
                'missing original task edit')
        expected = operation
    head = view['LastEdit']
    require((uuid.UUID(head).hex if head is not None else None) == expected, 'incorrect next undo head')
    check_state(basis, view, depth, previous['Tasks'][0]['Version'] + int(not moved))
    if undo:
        heads.pop()
        return 'undoSteps'
    heads.append(operation)
    return 'moves' if moved else 'childReorders'


def probe(app, directory, mode, basis, deadline):
    args = ['pwsh.exe', '-NoProfile', '-NonInteractive', '-File', str(Path(__file__).with_name('probe.ps1')),
            str(app.pid), directory.name, mode, basis['Today'][0]['Id'], basis['Profile']['Channels'][0]['Id']]
    require(app.poll() is None, 'frontend lost')
    result = subprocess.run(args, env=dict(os.environ, YOMORI_UI_EXE=app.args[0]), capture_output=True,
                            timeout=min(30, remaining(deadline)))
    require(result.returncode == 0 and result.stdout.strip() == ('A09-' + mode).encode('ascii')
            and (mode == 'close' or app.poll() is None), 'missing original page observation')


def journey(app, directory, call, basis, deadline):
    # The only Control requests after seeding are reads. Never retry an action on stale or missing evidence.
    def snapshot():
        remaining(deadline)
        return call('snapshot')['Snapshot']

    def operations():
        return set((directory / 'operations').glob('*.json'))

    counts = Counter()
    heads = []
    view = snapshot()
    check_state(basis, view, 0, basis['Tasks'][0]['Version'])
    require(view['Revision'] == basis['Revision'] and view['LastEdit'] == basis['LastEdit'], 'baseline changed')
    seen = operations()
    for index in range(1, 42):
        previous = view
        mode = 'undo' if index > 21 else ('move-out', 'child-a', 'move-back', 'child-b')[(index - 1) % 4]
        probe(app, directory, mode, basis, deadline)
        limit = min(deadline, time.monotonic() + 10)
        view = snapshot()
        while view['Revision'] == previous['Revision']:
            remaining(limit)
            time.sleep(.1)
            view = snapshot()
        current = operations()
        require(seen < current, 'missing or replaced journal')
        new, = current - seen
        record = read_manifest(ordinary(new))
        kind = check_step(basis, previous, view, record, new.stem, heads, index)
        require(not claims(directory), 'unexpected calendar claim')
        counts[kind] += 1
        counts['checkedRevisions'] += 1
        seen = current
    probe(app, directory, 'exhausted', basis, deadline)
    final = snapshot()
    check_state(basis, final, 1, view['Tasks'][0]['Version'])
    require(final['Revision'] == view['Revision'] and final['LastEdit'] is None and len(heads) == 1 and
            operations() == seen, 'history not exhausted')
    counts['exhausted'] = True
    return dict(counts), final


def exercise_undo(root):
    deadline = time.monotonic() + 240
    scratch = ui.hosted_scratch()
    evidence.fresh(scratch)
    with isolated(root) as (directory, hashes, package):
        with normal_host(root, directory, set()) as (host, call, view):
            basis = prepare(call, view, deadline)
            with frontend(root, directory) as app:
                counts, final = journey(app, directory, call, basis, deadline)
                check_target(root, directory)
                probe(app, directory, 'close', basis, deadline)
                require(app.wait(timeout=min(20, remaining(deadline))) == 0, 'frontend exit')
            remaining(deadline)
            after = call('snapshot')['Snapshot']
            check_state(basis, after, 1, final['Tasks'][0]['Version'])
            require(after['Revision'] == final['Revision'] and after['LastEdit'] is None and host.poll() is None,
                    'unexpected edit on exit')
            counts['unexpectedStarts'] = len(call('history')['History'])
            require(not claims(directory) and worker_hashes(directory / 'scripts', staged=True) == hashes,
                    'unexpected run or script change')
    remaining(deadline)
    evidence.record(scratch, package, counts)
