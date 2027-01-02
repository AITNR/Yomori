"""Cold downgrade exercise on a fresh Windows Actions runner, without a user session or live tasks."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid
import zipfile


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def api(route):
    repo = os.environ['GITHUB_REPOSITORY']
    return json.loads(subprocess.check_output(['gh', 'api', f'repos/{repo}/{route}']))


def retrieve(folder):
    run_id = int(os.environ['GITHUB_RUN_ID'])
    sha, branch = os.environ['GITHUB_SHA'], os.environ['GITHUB_REF_NAME']
    current = api(f'actions/runs/{run_id}')
    assert current['head_sha'] == sha and current['head_branch'] == branch and current['event'] == 'push'
    history = api(f"actions/workflows/{current['workflow_id']}/runs?event=push&status=success&branch={branch}&per_page=30")
    def package(run):
        artifacts = api(f"actions/runs/{run['id']}/artifacts")['artifacts']
        return next((a for a in artifacts if a['name'] == 'app-package' and not a['expired'] and
                     a['workflow_run']['id'] == run['id'] and a['workflow_run']['head_sha'] == run['head_sha']), None)
    for prior in history['workflow_runs']:
        if (prior['run_number'] >= current['run_number'] or prior['head_branch'] != branch or
                prior['head_sha'] == sha or prior['conclusion'] != 'success' or prior['event'] != 'push' or
                prior['head_repository']['id'] != current['repository']['id']):
            continue
        old = package(prior)
        if old and api(f"compare/{prior['head_sha']}...{sha}?per_page=1")['status'] == 'ahead':
            break
    else:
        raise RuntimeError('No retained successful ancestor package from this branch')
    for name, run, artifact in [('previous', prior, old), ('candidate', current, package(current))]:
        assert artifact and artifact['digest'].startswith('sha256:')
        target = folder / name
        target.mkdir()
        archive = target / 'app-package.zip'
        with archive.open('xb') as output:
            subprocess.run(['gh', 'api', f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/artifacts/{artifact['id']}/zip",
                            '--allow-escape-sequences'], stdout=output, check=True, timeout=240)
        assert archive.stat().st_size == artifact['size_in_bytes'] and 'sha256:' + digest(archive) == artifact['digest']
        print(name, run['id'], run['head_sha'], artifact['id'], artifact['digest'], flush=True)
        with zipfile.ZipFile(archive) as z:
            assert z.testzip() is None
            for ext in ('-setup.exe', '-x64.zip'):
                entry, = [n for n in z.namelist() if n.endswith(ext)]
                assert Path(entry).name == entry
                z.extract(entry, target)


def unpack(folder):
    portable, = folder.glob('*-x64.zip')
    setup, = folder.glob('*-setup.exe')
    with zipfile.ZipFile(portable) as archive:
        assert archive.testzip() is None
        assert all((folder / n).resolve().is_relative_to(folder) for n in archive.namelist())
        archive.extractall(folder)
    root, = [p.parent for p in folder.glob('*/Yomori.exe')]
    files = {p.relative_to(root): digest(p) for p in root.rglob('*') if p.is_file()}
    assert all(Path(p) in files for p in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'))
    return root, setup, files


def install(setup, target, stage):
    import winreg
    log = target.parent / (stage + '.log')
    subprocess.run([str(setup), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS',
                    '/NOCLOSEAPPLICATIONS', f'/DIR={target}', f'/LOG={log}'], check=True, timeout=150)
    uninstall = r'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D7A2C45E-9F3B-4A61-8C2D-1E5B7F0A93C6}_is1'
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, uninstall, 0, winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as key:
        assert Path(winreg.QueryValueEx(key, 'InstallLocation')[0]).resolve() == target.resolve()


def retire_portable(target, retired):
    # Both clients have exited. Windows can still refuse a directory rename briefly.
    # Never remove, merge with or overwrite an existing rollback source.
    for attempt in range(9):
        if retired.exists():
            raise FileExistsError(retired)
        try:
            target.rename(retired)
            return
        except OSError as error:
            if getattr(error, 'winerror', None) not in (5, 32, 33) or attempt == 8:
                raise
            print('portable rename retry', attempt + 1, error, flush=True)
            time.sleep(min(.1 * (2 ** attempt), 1))


def portable_manifest(root):
    return {p.relative_to(root): digest(p) for p in root.rglob('*') if p.is_file()}


def _interrupt_portable_copy(root, stop):
    # Only receives the disposable directory made by portable_faults().
    target = root / 'active'
    retire_portable(target, root / 'ancestor')
    if stop == 'retired':
        os._exit(71)
    target.mkdir()
    shutil.copytree(root / 'candidate/server', target / 'server')
    if stop == 'server':
        os._exit(72)
    shutil.copytree(root / 'candidate', target, dirs_exist_ok=True)
    if stop == 'before_config':
        os._exit(73)
    shutil.copyfile(root / 'ancestor/config.json', target / 'config.json')
    os._exit(74)


def recover_portable_copy(root, expected):
    target, backup = root / 'active', root / 'ancestor'
    if expected and not backup.exists() and portable_manifest(target) == expected:
        return False
    if not expected or portable_manifest(backup) != expected:
        raise ValueError('unverified rollback source')
    if target.exists():
        retire_portable(target, root / 'interrupted')
    retire_portable(backup, target)
    if portable_manifest(target) != expected:
        raise ValueError('restored image changed')
    return True


def portable_faults(scratch, previous, candidate):
    import multiprocessing
    import tempfile
    if not __debug__ or sys.platform != 'win32':
        raise RuntimeError('requires normal Windows Python')
    assert all((source / part).is_dir() for source in (previous, candidate) for part in ('client', 'server'))
    assert portable_manifest(previous / 'server') != portable_manifest(candidate / 'server')
    for code, phase in enumerate(('retired', 'server', 'before_config', 'after_config'), 71):
        with tempfile.TemporaryDirectory(dir=scratch, prefix='portable-') as folder:
            root = Path(folder)
            target = root / 'active'
            shutil.copytree(previous, target)
            shutil.copytree(candidate, root / 'candidate')
            (target / 'config.json').write_bytes(b'{"sentinel":"original"}')
            original = portable_manifest(target)
            incoming = portable_manifest(root / 'candidate')
            assert Path('config.json') not in incoming
            data = root / 'workspace'
            data.mkdir()
            journal = data / 'claims.json'
            journal.write_bytes(b'{"state":"unresolved","launches":1}')
            child = multiprocessing.get_context('spawn').Process(target=_interrupt_portable_copy, args=(root, phase))
            child.start()
            child.join(90)
            if child.is_alive():
                child.terminate()
                child.join(10)
                raise TimeoutError(phase)
            assert child.exitcode == code, (phase, child.exitcode)
            interrupted = portable_manifest(target)
            if phase == 'retired':
                assert not target.exists()
            elif phase == 'server':
                assert interrupted == {p: value for p, value in incoming.items() if p.parts[0] == 'server'}
            else:
                expected = dict(incoming)
                if phase == 'after_config':
                    expected[Path('config.json')] = original[Path('config.json')]
                assert interrupted == expected
            assert recover_portable_copy(root, original)
            assert not recover_portable_copy(root, original)
            assert portable_manifest(root / 'interrupted') == interrupted
            assert journal.read_bytes() == b'{"state":"unresolved","launches":1}'
            print('PASS portable interruption, exact restore and idempotent recheck', phase, flush=True)


def replacement_state(target, previous, candidate):
    # Ignore a missing/locked file during Inno's rename. Only complete, distinct
    # images can witness either side of the interrupted upgrade.
    changed, untouched = [], []
    for name in map(Path, ('Yomori.exe', 'client/Yomori.Control.exe', 'server/Yomori.Host.exe')):
        if previous[name] == candidate[name]:
            continue
        try:
            current = digest(target / name)
        except OSError:
            continue
        if current == candidate[name]:
            changed.append(str(name))
        elif current == previous[name]:
            untouched.append(str(name))
    return changed, untouched


def interrupt_setup(scratch, target, setup, images=None):
    # Only the verified candidate on a disposable, elevated runner. Start suspended so
    # no Inno child can outlive the private job. Never search for installers by name.
    if os.getenv('RUNNER_ENVIRONMENT') != 'github-hosted' or os.getenv('GITHUB_ACTIONS') != 'true' or os.getenv('GH_TOKEN'):
        raise RuntimeError('Installer interruption requires the hosted rollback fixture')
    import _winapi
    import ctypes as ct
    from ctypes import wintypes as wt
    if (not __debug__ or not ct.windll.shell32.IsUserAnAdmin() or
            scratch.resolve().parent != Path(os.environ['RUNNER_TEMP']).resolve() or
            setup.resolve().parent != scratch / 'candidate' or target.resolve() != scratch / '工作区 installed'):
        raise RuntimeError('Installer interruption requires the hosted rollback fixture')
    kernel = ct.WinDLL('kernel32', use_last_error=True)
    def bind(name, result, *args):
        fn = getattr(kernel, name)
        fn.restype, fn.argtypes = result, args
        return fn
    def check(ok):
        if not ok:
            raise ct.WinError(ct.get_last_error())
    create = bind('CreateJobObjectW', wt.HANDLE, wt.LPVOID, wt.LPCWSTR)
    assign = bind('AssignProcessToJobObject', wt.BOOL, wt.HANDLE, wt.HANDLE)
    terminate = bind('TerminateJobObject', wt.BOOL, wt.HANDLE, wt.UINT)
    resume = bind('ResumeThread', wt.DWORD, wt.HANDLE)
    query = bind('QueryInformationJobObject', wt.BOOL, wt.HANDLE, ct.c_int, wt.LPVOID, wt.DWORD, wt.LPVOID)
    # [InstallDelete] removes this legacy directory after the install checks and before copying files.
    marker = target / 'agent' / 'obsolete.fixture'
    marker.parent.mkdir()
    marker.write_text('disposable')
    log = scratch / ('interrupted-copy.log' if images else 'interrupted-setup.log')
    args = [str(setup), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS',
            '/NOCLOSEAPPLICATIONS', f'/DIR={target}', f'/LOG={log}']
    job = create(None, None)
    check(job)
    process = thread = None
    assigned = False
    try:
        process, thread, pid, _ = _winapi.CreateProcess(str(setup), subprocess.list2cmdline(args), None, None,
            False, 0x00000004, None, str(scratch), subprocess.STARTUPINFO())  # CREATE_SUSPENDED
        check(assign(job, process))
        assigned = True
        check(resume(thread) == 1)
        deadline = time.monotonic() + 90
        while marker.exists() or (images and not replacement_state(target, *images)[0]):
            if time.monotonic() >= deadline or _winapi.WaitForSingleObject(process, 5) == 0:
                raise RuntimeError('Installer did not reach the replacement boundary')
        assert _winapi.WaitForSingleObject(process, 0) == 258  # WAIT_TIMEOUT
    finally:
        try:
            if assigned:
                check(terminate(job, 73))
                # JOBOBJECT_BASIC_ACCOUNTING_INFORMATION has 4 LARGE_INTEGERs followed by 4 DWORDs.
                counters = (wt.DWORD * 12)()
                deadline = time.monotonic() + 15
                while True:
                    check(query(job, 1, ct.byref(counters), ct.sizeof(counters), None))
                    if counters[10] == 0:
                        break
                    if time.monotonic() >= deadline:
                        raise TimeoutError('Installer process tree did not exit')
                    time.sleep(.05)
            elif process:
                _winapi.TerminateProcess(process, 74)
        finally:
            for handle in (thread, process, job):
                if handle:
                    _winapi.CloseHandle(handle)
    assert log.is_file() and not marker.exists() and counters[9] >= 2
    if images:
        changed, untouched = replacement_state(target, *images)
        assert changed and untouched, (changed, untouched)
        print('PASS interrupted actual setup during replacement', changed, untouched, pid, counters[9], flush=True)
        return
    print('PASS interrupted actual setup at legacy cleanup, isolated job drained', pid, counters[9], flush=True)


def interrupt_replacement(scratch, target, data, old, new, installed):
    # Exercise the actual installer boundary and the exact mixed-file state separately.
    assert target.resolve().parent == scratch and data.parent.name == 'HostWorkspaces'
    def snapshot():
        return {p.relative_to(data): digest(p) for p in data.rglob('*') if p.is_file()}
    saved = snapshot()
    control = Path('client/Yomori.Control.exe')
    host = Path('server/Yomori.Host.exe')
    assert saved and old[2][control] != new[2][control] and old[2][host] != new[2][host]
    if installed:
        # The host is idle, but the other member of the pair is locked.
        log = scratch / 'blocked-control.log'
        with (target / control).open('rb'):
            refused = subprocess.run([str(new[1]), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS',
                                      '/NOCLOSEAPPLICATIONS', f'/DIR={target}', f'/LOG={log}'], timeout=120)
            assert refused.returncode != 0 and log.exists()
            assert all(digest(target / name) == expected for name, expected in old[2].items())
        for phase, images in [('cleanup', None), ('copy', (old[2], new[2]))]:
            interrupt_setup(scratch, target, new[1], images)
            assert snapshot() == saved and (target / 'config.json').read_bytes() == b'{"sentinel":"original"}'
            install(old[1], target, 'recover-interrupted-setup-' + phase)
            assert all(digest(target / name) == expected for name, expected in old[2].items())
            assert snapshot() == saved and (target / 'config.json').read_bytes() == b'{"sentinel":"original"}'
            print('PASS reinstalled verified ancestor after real setup interruption', phase, flush=True)
        # Interruption after the host was replaced, before the paired client was copied.
        shutil.copyfile(new[0] / host, target / host)
        assert digest(target / host) == new[2][host] and digest(target / control) == old[2][control]
        print('PASS control lock blocked upgrade; staged partial installed replacement', flush=True)
    else:
        # A portable update loses its process between the two directory switches.
        backup = scratch / 'interrupted-original'
        retire_portable(target, backup)
        assert not target.exists() and (backup / 'config.json').read_bytes() == b'{"sentinel":"original"}'
        retire_portable(backup, target)
        assert all(digest(target / name) == expected for name, expected in old[2].items())
        print('PASS portable directory restored before publishing candidate', flush=True)
    assert (target / 'config.json').read_bytes() == b'{"sentinel":"original"}' and snapshot() == saved
    return saved


def exercise(scratch, old, new, installed):
    mode = 'installed' if installed else 'portable'
    target = scratch / ('工作区 ' + mode)
    workspace = uuid.uuid4().hex
    data = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'HostWorkspaces' / workspace
    assert not target.exists() and not data.exists()
    data.mkdir(parents=True)
    scripts = data / 'scripts'
    scripts.mkdir()
    shutil.copyfile(old[0] / 'client/Yomori.Control.exe', scripts / 'never-run.exe')
    operation = str(uuid.uuid4())
    epochs = set()
    def protected():
        return {file.relative_to(data): digest(file) for file in data.rglob('*.json') if file.is_file()}
    for stage, (source, setup, files) in [('baseline', old), ('upgrade', new), ('rollback', old)]:
        if stage == 'rollback':
            # Preserve the latest state. Never copy the pre-upgrade workspace over it.
            shutil.copytree(data, scratch / (mode + '-latest'))
            before = protected()
        if stage == 'upgrade':
            pre_upgrade = interrupt_replacement(scratch, target, data, old, new, installed)
        if installed:
            install(setup, target, stage)
        else:
            if target.exists():
                retire_portable(target, scratch / ('retired-' + stage))
            shutil.copytree(source, target)
        if stage == 'baseline':
            (target / 'config.json').write_bytes(b'{"sentinel":"original"}')
        elif stage == 'upgrade':
            if not installed:
                shutil.copyfile(scratch / 'retired-upgrade/config.json', target / 'config.json')
            assert (target / 'config.json').read_bytes() == b'{"sentinel":"original"}'
            assert pre_upgrade == {p.relative_to(data): digest(p) for p in data.rglob('*') if p.is_file()}
            (target / 'config.json').write_bytes(b'{"sentinel":"latest"}')
        elif not installed:
            shutil.copyfile(scratch / 'retired-rollback/config.json', target / 'config.json')
        for relative, expected in files.items():
            assert digest(target / relative) == expected, (mode, stage, relative)
        if installed and stage == 'upgrade':
            # The installed directory contains the ancestor again after the rollback.
            from check_workspace_ui import check_default_launch
            check_default_launch(target)
        if stage == 'rollback':
            assert (target / 'config.json').read_bytes() == b'{"sentinel":"latest"}'
            assert not [p for p in new[2].keys() - files.keys() if (target / p).exists()], 'mixed package files'
        proc = subprocess.Popen([str(target / 'server/Yomori.Host.exe'), '--workspace', workspace],
                                cwd=target / 'server', creationflags=subprocess.CREATE_NO_WINDOW)
        def call(method, **values):
            reply = subprocess.run([str(target / 'client/Yomori.Control.exe'), workspace, 'request'],
                                   input=json.dumps(dict(Method=method, **values)) + '\n', stdout=subprocess.PIPE,
                                   text=True, encoding='utf-8', timeout=18, check=True)
            result = json.loads(reply.stdout)
            assert not result['Error']
            return result
        try:
            for attempt in range(4):
                try:
                    state = call('snapshot')['Snapshot']
                    break
                except subprocess.CalledProcessError as err:
                    if err.returncode != 5 or proc.poll() is not None or attempt == 3:
                        raise
                    time.sleep(.25)
            epoch = state['Position']['Epoch']
            assert epoch not in epochs and not state['Active'] and not state['Unresolved'] and not state['CanRunLocal']
            epochs.add(epoch)
            if stage == 'baseline':
                task = call('save-task', Operation=str(uuid.uuid4()), Revision=state['Revision'], Name='旧版任务', Executable='never-run.exe')['ObjectId']
            elif stage == 'upgrade':
                assert [t['Id'] for t in state['Tasks']] == [task]
                call('save-task', Operation=operation, Revision=state['Revision'], Target=task, Name='新版已保存')
                call('settings', Operation=str(uuid.uuid4()), Revision=state['Settings']['Revision'], Enabled=False)
            else:
                assert [(t['Id'], t['Name']) for t in state['Tasks']] == [(task, '新版已保存')]
                assert not state['Settings']['Notifications'] and not call('history')['History']
                assert call('operation', Operation=operation)['ObjectId'] == task
            call('prepare-shutdown')
            call('shutdown')
            assert proc.wait(timeout=20) == 0
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=15)
        if stage == 'rollback':
            assert before == protected(), 'rollback altered current workspace data'
        print('PASS', mode, stage, 'files', len(files), 'pid', proc.pid, 'epoch', epoch, flush=True)
    if installed:
        # Exercise the candidate uninstaller, not the one restored by the cold downgrade.
        install(new[1], target, 'before-uninstall')
        uninstall, = target.glob('unins*.exe')
        assert uninstall.resolve().parent == target.resolve() and target.resolve().parent == scratch
        command = [str(uninstall), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART']
        host = target / 'server/Yomori.Host.exe'
        sentinel = target / 'config.json'
        kept = {file.relative_to(data): digest(file) for file in data.rglob('*') if file.is_file()}
        assert protected() == before and kept and sentinel.read_bytes() == b'{"sentinel":"latest"}'
        with host.open('rb'):
            refused = subprocess.run(command + [f'/LOG={scratch / "locked-uninstall.log"}'], timeout=100)
            assert refused.returncode != 0 and uninstall.exists(), 'locked uninstall was not blocked'
            for relative, expected in new[2].items():
                assert digest(target / relative) == expected, ('locked uninstall', relative)
        subprocess.run(command + [f'/LOG={scratch / "uninstall.log"}'], check=True, timeout=150)
        assert not any((target / f).exists() for f in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'))
        assert sentinel.read_bytes() == b'{"sentinel":"latest"}'
        assert kept == {file.relative_to(data): digest(file) for file in data.rglob('*') if file.is_file()}
        print('PASS candidate uninstall blocked with locked host, retry preserved workspace and config', flush=True)
        # The later interrupted-run exercise needs the installed ancestor alongside the portable one.
        install(old[1], target, 'restore-ancestor')
        for relative, expected in old[2].items():
            assert digest(target / relative) == expected, ('restored ancestor', relative)
        assert not [p for p in new[2].keys() - old[2].keys() if (target / p).exists()]
        assert sentinel.read_bytes() == b'{"sentinel":"latest"}' and protected() == before
        print('PASS restored verified installed ancestor for interrupted rollback', flush=True)


if __name__ == '__main__':
    if len(sys.argv) == 4 and sys.argv[1] == 'local-portable':
        import tempfile
        with tempfile.TemporaryDirectory(prefix='Yomori-portable-') as folder:
            portable_faults(Path(folder), *(Path(p).resolve(strict=True) for p in sys.argv[2:]))
        raise SystemExit(0)
    if (sys.platform != 'win32' or os.getenv('GITHUB_ACTIONS') != 'true' or os.getenv('RUNNER_ENVIRONMENT') != 'github-hosted' or
            not os.environ['GITHUB_REF_NAME'].startswith('codex/host-split-') or not __debug__):
        raise SystemExit('Requires a disposable GitHub-hosted Windows runner')
    scratch = Path(os.environ['RUNNER_TEMP']).resolve() / ('rollback-' + os.environ['GITHUB_RUN_ID'] + '-' + os.environ['GITHUB_RUN_ATTEMPT'])
    if sys.argv[1:] == ['fetch']:
        scratch.mkdir()
        retrieve(scratch)
    elif sys.argv[1:] == ['verify'] and not os.getenv('GH_TOKEN'):
        previous, candidate = (unpack(scratch / name) for name in ('previous', 'candidate'))
        assert previous[2] != candidate[2]
        portable_faults(scratch, previous[0], candidate[0])
        for installed in (False, True):
            exercise(scratch, previous, candidate, installed)
    else:
        raise SystemExit('Use fetch, then verify without a token')
