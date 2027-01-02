"""Five isolated Host/Control scenarios. Called only after the hosted job verifies its inputs."""
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import io
import json
import shutil
import subprocess
import time
import uuid

import backend_programs
import check_workspace_ack_recovery as ack
import check_workspace_input_recovery as inputs
from .evidence import require
from .observers import concurrent_control_checks, disconnect_during_dispatch


class Control:
    def __init__(self, client, root):
        self.client, self.root = client, root
        self.epoch = None

    def call(self, method, error=None, **fields):
        command = [str(self.client), self.root.name, 'request']
        if self.epoch:
            command.append(self.epoch)
        reply = subprocess.run(command, input=json.dumps(dict(Method=method, **fields)) + chr(10),
                               encoding='utf-8', capture_output=True, timeout=18, cwd=self.client.parent)
        require(reply.returncode == (3 if error else 0), 'control-exit')
        row = json.loads(reply.stdout)
        require((row['Error'] or {}).get('Code') == error, 'control-result')
        current = row['Position']['Epoch']
        require(uuid.UUID(current).int and self.epoch in (None, current), 'epoch')
        self.epoch = current
        return row

    def snapshot(self):
        return self.call('snapshot')['Snapshot']

    def edit(self, method, **fields):
        return self.call(method, Revision=self.snapshot()['Revision'], Operation=str(uuid.uuid4()), **fields)

    def launches(self):
        marker = self.root / 'scripts/starts.txt'
        return marker.read_text().splitlines() if marker.exists() else []

    @staticmethod
    def wait(read, ready, seconds=20):
        end = time.monotonic() + seconds
        while True:
            value = read()
            if ready(value):
                return value
            require(time.monotonic() < end, 'observation-timeout')
            time.sleep(.1)


def check_policy(view, pid, scope):
    policy = view['Profile']['Policy']
    require(policy['HostPid'] == pid and view['CanRunLocal'] is (scope == 'local') and
            policy['AgentEnabled'] is (scope == 'agent') and policy['Mcp'] == 'off' and
            all(policy[k] is False for k in ('DesktopEnabled', 'Replay', 'AgentRepair', 'AutoConnect',
                                           'SessionFinish', 'Shots', 'AgentReplay')) and
            view['AllowInput'] is False and view['AllowGraphics'] is False and not view['Surfaces'] and
            view['Automatic'] is False and view['Active'] is None, 'unexpected-capability')


@contextmanager
def host(app, root, worker, epochs, scope=None, *, interrupt=False):
    require(scope in (None, 'local', 'agent') and uuid.UUID(root.name).hex == root.name and
            root.resolve(strict=True) == root, 'host-scope')
    inputs.plain(root)
    control = Control(app / inputs.CONTROL, root)
    command = [str(app / inputs.HOST), '--workspace', root.name]
    if scope:
        process = backend_programs.start_approved_host(command + ['--allow-' + scope], client=control.client,
            workspace_root=root, worker=worker, programs=('HostWorker.exe',))
    else:
        process = backend_programs.start_unapproved_host(command)
    try:
        view = control.snapshot()
        check_policy(view, process.pid, scope)
        require(control.epoch not in epochs, 'reused-epoch')
        epochs.add(control.epoch)
        yield process, control, view
        if interrupt:
            require(process.poll() is not None, 'missing-interruption')
        else:
            require(process.poll() is None, 'unexpected-host-exit')
            control.call('prepare-shutdown')
            control.call('shutdown')
            require(process.wait(timeout=15) == 0, 'shutdown')
    finally:
        if process.poll() is None:
            process.kill()
            process.wait(timeout=10)
        process.stdout.close()


@contextmanager
def workspace(base, worker):
    root = base / uuid.uuid4().hex
    root.mkdir()
    scripts = root / 'scripts'
    scripts.mkdir()
    if worker:
        for ext in ('.exe', '.dll', '.deps.json', '.runtimeconfig.json'):
            name = 'HostWorker' + ext
            shutil.copyfile(worker / name, scripts / name)
        (scripts / 'fixture.flag').touch()
    try:
        yield root
    except BaseException:
        # Never remove the private fixture after a timeout or an unconfirmed exit.
        if worker and scripts.resolve(strict=True) == scripts:
            (scripts / 'finish.flag').touch()
        raise
    require(root.resolve(strict=True) == root and root.parent == base, 'workspace-changed')
    inputs.plain(root)
    for path in root.rglob('*'):
        inputs.plain(path)
    shutil.rmtree(root)


def setup(control, view):
    require(not view['Tasks'] and not view['Today'] and not view['Unresolved'] and not view['Maintenance'] and
            view['Profile']['Policy']['WizardPending'] is True, 'dirty-workspace')
    control.edit('complete-wizard', Name='manual', Version=view['Profile']['Version'], Enabled=True)
    require(not control.snapshot()['Profile']['Policy']['WizardPending'], 'pending-wizard')
    return control.edit('save-task', Name='isolated worker', Executable='HostWorker.exe')['ObjectId']


def verify_uncertain(control, intent, running, launches):
    row = control.call('start', error='uncertain', **intent)['Run']
    require(row['State'] == 'uncertain' and row['Finished'] is None and row['ExitCode'] is None and
            all(row[k] == running[k] for k in ('Batch', 'Operation', 'Claim')) and len(row['Channels']) == 1 and
            row['Channels'][0]['State'] == 'uncertain', 'false-settlement')
    control.edit('start', Target=intent['Target'], error='busy')
    require(control.launches() == launches and control.snapshot()['Unresolved'] == intent['Operation'] and
            not any(n['Batch'] == running['Batch'] for n in control.call('notices')['Notices']), 'duplicate-or-notice')


def locked_terminal_check(boot, root):
    epochs = set()
    finish = root / 'scripts/finish.flag'
    op = uuid.uuid4()
    journal = root / 'operations' / (op.hex + '.json')
    with boot(epochs, 'local') as (_, control, view):
        task = setup(control, view)
        slot = control.edit('save-slot', Name=task)['ObjectId']
        # A task may legitimately finish before publication of the terminal batch journal.
        # Exercise channel and batch notices in isolation and prove both on the first run.
        for target, enabled in [('notify_local_task_done', False), ('channel-notices', True), ('auto-exit', True)]:
            control.edit('profile', Target=target, Version=control.snapshot()['Profile']['Version'], Enabled=enabled)
        configured = control.snapshot()
        require(configured['Profile']['Preferences']['NotifyLocalTaskDone'] is False and
                configured['Profile']['ChannelNotices'] is True and configured['Settings']['Notifications'] is True,
                'notification-isolation')
        finish.touch()
        first = control.edit('start', Target=slot)['Run']
        pending = control.wait(control.snapshot, lambda value: value['AutoExitBatch'] == first['Batch'])
        prior = control.launches()
        require(len(prior) == 1, 'first-launch')
        # A directory at the journal path blocks admission before a second process can start.
        journal.mkdir()
        try:
            error = control.call('start', 'storage', Revision=pending['Revision'], Target=slot, Operation=str(op))['Error']
            require(error['Stage'] == 'journal' and not list(journal.parent.glob(journal.name + '.*.tmp')) and
                    control.snapshot()['AutoExitBatch'] == first['Batch'], 'failed-admission')
            control.call('operation', 'unknown', Operation=str(op))
            require(control.launches() == prior, 'launch-on-failure')
        finally:
            journal.rmdir()
        control.call('cancel-auto-exit', Target=first['Batch'])
        notices = control.call('notices')['Notices']
        require(len(notices) == 2 and all(n['Batch'] == first['Batch'] for n in notices) and
                len({n['Id'] for n in notices}) == 2, 'missing-baseline-notice')
        control.edit('profile', Target='auto-exit', Version=pending['Profile']['Version'], Enabled=False)
        finish.unlink()
        intent = dict(Revision=control.snapshot()['Revision'], Target=slot, Operation=str(op))
        running = control.call('start', **intent)['Run']
        launches = control.wait(control.launches, lambda rows: len(rows) == 2)
        require(launches[:1] == prior and running['Operation'] == str(op), 'second-launch')
        # Windows denies delete sharing while this stream holds the running journal.
        with journal.open('rb') as held:
            original = held.read()
            require(json.loads(original)['State'] == 'running', 'journal-state')
            finish.touch()
            control.wait(control.snapshot, lambda v: v['Unresolved'] == str(op))
            require(journal.read_bytes() == original and not list(journal.parent.glob(journal.name + '.*.tmp')),
                    'journal-replacement')
        verify_uncertain(control, intent, running, launches)
    with boot(epochs) as (_, control, _):
        verify_uncertain(control, intent, running, launches)
        require(journal.read_bytes() == original, 'journal-on-restart')
    return dict(launches=len(launches), epochs=len(epochs), admissionRejected=True,
                journalPreserved=True, unresolvedAfterRestart=True, falseNotices=0)


def ack_recovery(work, base):
    previous, candidate, worker = work / 'previous', work / 'backend', work / 'worker'

    @contextmanager
    def launch(app, ident, epochs):
        index = len(epochs)
        require(app == (candidate, candidate, previous, candidate)[index], 'ack-boot-order')
        with host(app, base / ident, worker, epochs, 'local' if index == 0 else None,
                  interrupt=index < 2) as (process, control, state):
            yield process, control.call, state

    # Keep the local command's workspace diagnostics out of hosted logs.
    with redirect_stderr(io.StringIO()), redirect_stdout(io.StringIO()):
        return ack._exercise(previous, candidate, worker, launch)


def input_recovery(package, base):
    report = dict(passed=[], boots=0, clean_exits=0, requests=0, no_replay_observations=0)

    class HostedProbe(inputs.Probe):
        def boot(self):
            view = super().boot()
            check_policy(view, self.host.pid, None)
            return view

    probe = HostedProbe(package, report)
    try:
        require(probe.parent == base, 'input-workspace')
        probe.run()
    finally:
        probe.cleanup()
    require(len(report['passed']) == 6 and not report.get('forced_cleanup') and
            len(probe.acked) == len(probe.rows) == 6 and len(probe.epochs) == 4, 'incomplete-input')
    return dict(records=len(probe.acked), invalidConfirmations=4, boots=report['boots'],
                cleanExits=report['clean_exits'], requests=report['requests'],
                noReplayObservations=report['no_replay_observations'], workspaceRemoved=report['workspace_removed'])


def execute(action, work, base):
    app, worker = work / 'backend', work / 'worker'
    if action == 'ack_recovery':
        return ack_recovery(work, base)
    if action == 'input_recovery':
        return input_recovery(app, base)
    with workspace(base, None if action == 'concurrent_control_checks' else worker) as root:
        def boot(epochs, scope=None):
            return host(app, root, worker, epochs, scope)

        if action == 'locked_terminal_check':
            return locked_terminal_check(boot, root)
        if action == 'disconnect_during_dispatch':
            return disconnect_during_dispatch(boot, root, setup)
        require(action == 'concurrent_control_checks', 'scenario')
        with boot(set()) as (_, control, view):
            return concurrent_control_checks(control, view)
