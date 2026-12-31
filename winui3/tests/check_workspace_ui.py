"""Exercise only the just-verified disposable candidate. No real credentials, tasks or input."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid


def exercise(root):
    workspace = uuid.uuid4().hex
    directory = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces' / workspace
    assert not directory.exists()
    server = subprocess.Popen([str(root / 'server/Yomori.Host.exe'), '--workspace', workspace],
                              cwd=root / 'server', creationflags=subprocess.CREATE_NO_WINDOW)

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
        assert not state['Automatic'] and state['Profile']['Policy']['WizardPending'] and not state['CanRunLocal']
        call('complete-wizard', Revision=state['Revision'], Operation=str(uuid.uuid4()), Enabled=True,
             Name='manual', Version=state['Profile']['Version'])
        shutil.copyfile(root / 'client/Yomori.Control.exe', directory / 'scripts/never-run.exe')
        task = call('save-task', Revision=state['Revision'], Operation=str(uuid.uuid4()),
                    Name='界面重接测试', Executable='never-run.exe')['ObjectId']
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
            assert after['Position']['Epoch'] == before['Position']['Epoch'] and not after['Active']
            assert after['Revision'] == before['Revision'] and after['Tasks'] == before['Tasks']
            assert not call('history')['History'] and not call('notices')['Notices']
            print('PASS reconnect', mode, 'server', server.pid, 'epoch', after['Position']['Epoch'], flush=True)
        call('prepare-shutdown')
        call('shutdown')
        assert server.wait(timeout=20) == 0
    finally:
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
