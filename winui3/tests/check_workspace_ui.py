"""Exercise only the just-verified disposable candidate. No real credentials, tasks or input."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid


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
        running = None
        if worker is not None:
            slot = call('save-slot', Revision=saved['Revision'], Operation=str(uuid.uuid4()), Name=task)
            for option in ('task-notices', 'channel-notices'):
                profile = call('snapshot')['Snapshot']['Profile']
                call('profile', Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target=option,
                     Version=profile['Version'], Enabled=True)
            intent = dict(Revision=slot['Revision'], Operation=str(uuid.uuid4()), Target=slot['ObjectId'])
            running = call('start', **intent)['Run']
            deadline = time.monotonic() + 15
            while not starts.exists() or not starts.stat().st_size:
                assert time.monotonic() < deadline, 'worker did not start'
                time.sleep(.1)
            receipt = starts.read_text().splitlines()
            assert len(receipt) == 1 and running['State'] == 'running'
        before = call('snapshot')['Snapshot']
        assert not before['Profile']['Policy']['WizardPending'] and before['Tasks'][0]['Id'] == task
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
        call('prepare-shutdown')
        call('shutdown')
        assert server.wait(timeout=20) == 0
    finally:
        if worker is not None:
            finish.touch(exist_ok=True)
        if server.poll() is None:
            server.kill()
            server.wait(timeout=15)


if __name__ == '__main__':
    if (sys.platform != 'win32' or os.getenv('GITHUB_ACTIONS') != 'true' or os.getenv('RUNNER_ENVIRONMENT') != 'github-hosted'
            or not os.environ['GITHUB_REF_NAME'].startswith('codex/host-split-') or os.getenv('GH_TOKEN') or not __debug__):
        raise SystemExit('Requires a disposable hosted Windows runner')
    scratch = Path(os.environ['RUNNER_TEMP']).resolve() / ('rollback-' + os.environ['GITHUB_RUN_ID'] + '-' + os.environ['GITHUB_RUN_ATTEMPT'])
    app, = (scratch / 'candidate').glob('*/Yomori.exe')
    assert app.resolve().is_relative_to(scratch / 'candidate')
    exercise(app.parent)
    exercise(app.parent, scratch.parent / 'ui-worker')
