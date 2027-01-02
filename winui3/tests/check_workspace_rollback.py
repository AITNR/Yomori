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

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import workspace_rollback  # noqa: E402


LATEST = b'{"sentinel":"latest","theme":"dark"}'


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def api(route):
    repo = os.environ['GITHUB_REPOSITORY']
    return json.loads(subprocess.check_output(['gh', 'api', f'repos/{repo}/{route}']))


def package_role(types, protocol, current):
    if 'WorkspaceWindow' in types:
        return 'upgrade-only'
    required = {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'}
    if not required.issubset(types) or not protocol or not current or protocol != current:
        return 'incompatible'
    return 'compatible'


def package_types(image):
    # Inspect metadata, never load code from a downloaded assembly. Include nested types.
    command = """
    $ErrorActionPreference = 'Stop'
    $stream = [IO.File]::OpenRead($env:YOMORI_METADATA_IMAGE)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        foreach ($handle in $reader.TypeDefinitions) {
            $name = $reader.GetString($reader.GetTypeDefinition($handle).Name)
            if ($name -cin 'MainWindow','HostSession','HostPageModels','HostMigrationDialog','WorkspaceWindow') { $name }
        }
    } finally { $stream.Dispose() }
    """
    result = subprocess.run(['pwsh.exe', '-NoProfile', '-NonInteractive', '-Command', command], check=True,
                            capture_output=True, text=True, timeout=40, env=dict(os.environ, YOMORI_METADATA_IMAGE=str(image), GH_TOKEN=''))
    return set(result.stdout.splitlines())


def source_contract(sha):
    # Use exact Git blobs for the data/transport boundary. Only the authenticated fetch step
    # reads GitHub. A source match is eligibility, not evidence of a successful downgrade.
    tree = api(f'git/trees/{sha}?recursive=1')
    assert not tree['truncated']
    entries = {i['path']: i['sha'] for i in tree['tree'] if i['type'] == 'blob'}
    app = 'winui3/src/Yomori.App/'
    old = app + 'Views/WorkspaceWindow.cs' in entries
    boundary = ('winui3/src/Yomori.Contracts/Protocol.cs', 'winui3/src/Yomori.Contracts/HostMigration.cs',
                'winui3/src/Yomori.Host/HostMigrationTransaction.cs', 'winui3/src/Yomori.Host/HostMigrationStorage.cs')
    return old, tuple(entries[k] for k in boundary) if all(k in entries for k in boundary) else None


def select_predecessor(current, runs, package, contract):
    upgrade = None
    for prior in runs:
        if (prior['run_number'] >= current['run_number'] or prior['head_branch'] != current['head_branch'] or
                prior['head_sha'] == current['head_sha'] or prior['conclusion'] != 'success' or prior['event'] != 'push' or
                prior['head_repository']['id'] != current['repository']['id'] or prior['workflow_id'] != current['workflow_id']):
            continue
        artifact = package(prior)
        if not artifact or api(f"compare/{prior['head_sha']}...{current['head_sha']}?per_page=1")['status'] != 'ahead':
            continue
        legacy, other = source_contract(prior['head_sha'])
        if not legacy and other == contract:
            return 'previous', prior, artifact, other
        if legacy and upgrade is None:
            upgrade = ('upgrade-source', prior, artifact, other)
    return upgrade


def rollback_available(scratch):
    record = json.loads((scratch / 'eligibility.json').read_text('ascii'))
    assert record['head'] == os.environ['GITHUB_SHA'] and record['run'] == int(os.environ['GITHUB_RUN_ID'])
    assert record['role'] in ('previous', 'upgrade-source', 'none')
    assert (scratch / 'previous').exists() == (record['role'] == 'previous')
    assert (scratch / 'upgrade-source').exists() == (record['role'] == 'upgrade-source')
    return record['role'] == 'previous'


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
    legacy, contract = source_contract(sha)
    assert not legacy and contract, 'Candidate is missing the original-only desktop or migration boundary'
    predecessor = select_predecessor(current, history['workflow_runs'], package, contract)
    images = [('candidate', current, package(current))]
    if predecessor:
        images.append(predecessor[:3])
    for name, run, artifact in images:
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
            verified = {}
            for ext in ('-setup.exe', '-x64.zip'):
                entry, = [n for n in z.namelist() if n.endswith(ext)]
                assert Path(entry).name == entry
                workspace_rollback.check_part(entry)
                with z.open(entry) as stream:
                    verified[entry] = hashlib.file_digest(stream, 'sha256').hexdigest()
                z.extract(entry, target)
        # Pass the hashes from the authenticated artifact to the token-free step.
        (target / 'verified.json').write_text(json.dumps(verified), encoding='utf-8')
    (folder / 'eligibility.json').write_text(json.dumps(dict(head=sha, run=run_id,
        role=predecessor[0] if predecessor else 'none', contract=contract,
        predecessor=predecessor[3] if predecessor else None)), encoding='ascii')


def verified_hash(path):
    return json.loads((path.parent / 'verified.json').read_text(encoding='utf-8'))[path.name]


def unpack(folder):
    portable, = folder.glob('*-x64.zip')
    setup, = folder.glob('*-setup.exe')
    assert digest(setup) == verified_hash(setup)
    with workspace_rollback.verified_zip(portable, verified_hash(portable)) as (archive, entries):
        assert archive.testzip() is None
        assert all((folder / n).resolve().is_relative_to(folder) for n in archive.namelist())
        archive.extractall(folder)
    root, = [p.parent for p in folder.glob('*/Yomori.exe')]
    files = {p.relative_to(root): digest(p) for p in root.rglob('*') if p.is_file()}
    assert files.keys() == entries.keys()
    assert all(Path(p) in files for p in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'))
    return root, setup, files


def prepare_installed_rollback(target, old, new):
    # A previous installer cannot know the new payload. Use the same public
    # command as a real cold downgrade, never delete residual files in the test.
    added = sorted(new[2].keys() - old[2].keys(), key=Path.as_posix)
    expected = [dict(path=p.as_posix(), size=(new[0] / p).stat().st_size, sha256=new[2][p]) for p in added]
    print('installed candidate-only files', json.dumps(expected), flush=True)
    if not added:
        print('installed direct downgrade, no candidate-only files', flush=True)
        return
    args = [sys.executable, '-B', '-X', 'utf8', workspace_rollback.__file__, 'quarantine', '--installed', target]
    for label, image in [('previous', old), ('candidate', new)]:
        portable, = image[0].parent.glob('*-x64.zip')
        args.extend(['--' + label, portable, '--' + label + '-sha256', verified_hash(portable)])
    print('installed assisted downgrade, direct overwrite is not being tested', flush=True)
    backup = Path(subprocess.check_output(args, text=True, encoding='utf-8', timeout=180).strip())
    assert backup.parent == target.parent and backup != target
    assert json.loads((backup / 'manifest.json').read_text(encoding='utf-8')) == expected
    assert {p.relative_to(backup) for p in backup.rglob('*') if p.is_file()} == {*added, Path('manifest.json')}
    for p in added:
        assert digest(backup / p) == new[2][p] and not (target / p).exists(), p
    for p in new[2].keys() & old[2].keys():
        assert digest(target / p) == new[2][p], p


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


def migration_fixture(root, installed, cleanup):
    # A valid calendar with a completed claim and unknown fields. Losing either is a failure.
    calendar = dict(SchemaVersion=2, Revision=4, CalendarMode=True, Library=[], Days={}, Week={}, Daily=[], Bindings=[],
                    Runs=[dict(Token='record', SlotId='retired', ChannelId='', Day='2026-11-02', Status='completed')],
                    futureCalendarSetting=True)
    legacy = {}
    for name, value in [('config.json', {'theme': 'dark', 'sentinel': 'latest'}),
                        ('init-wizard.json', {'version': 1, 'completed': True}),
                        ('daily_orchestration.json', {}), ('daily_orchestration.v2.json', calendar)]:
        path = root / name
        if installed and name == 'config.json':
            assert path.read_bytes() == LATEST
        else:
            with path.open('xb') as stream:
                cleanup.callback(path.unlink)
                stream.write(json.dumps(value).encode('ascii'))
        legacy[path] = path.read_bytes(), path.stat().st_mtime_ns
    return legacy


def check_review(data, binding):
    state = data / 'HostMigration'
    target = binding.read_bytes().decode('ascii')
    assert uuid.UUID(target).hex == target and uuid.UUID(target).int
    root = data / 'HostWorkspaces' / target
    assert root.resolve(strict=True) == root
    transaction = uuid.UUID(json.loads((root / 'recovery-hold.json').read_bytes())).hex
    folder = state / transaction
    assert folder.resolve(strict=True) == folder
    assert not (folder / 'completed.bin').exists() and not (folder / 'reverted.bin').exists()
    backup, = folder.glob('*/source/index.bin')
    assert len(list(backup.parent.glob('*.bin'))) >= 5
    for evidence in (backup, backup.parent.parent / 'binding.bin', state / 'pending.bin', state / 'owner.bin'):
        assert evidence.stat().st_size > 0 and evidence.resolve(strict=True) == evidence
    calendar = json.loads((root / 'daily_orchestration.v2.json').read_bytes())
    assert calendar['CalendarMode'] is False and calendar['futureCalendarSetting'] is True
    assert [(r['Token'], r['Status']) for r in calendar['Runs']] == [('record', 'completed')]
    assert json.loads((root / 'config.json').read_bytes())['sentinel'] == 'latest'
    assert not list((root / 'operations').glob('*.json'))
    return target, transaction, portable_manifest(root), digest(backup), digest(state / 'pending.bin'), digest(state / 'owner.bin')


def check_reverted(data, review):
    target, transaction, before, backup_hash, _, _ = review
    state = data / 'HostMigration'
    folder = state / transaction
    assert not (data / 'HostWorkspaces' / target).exists()
    assert not (state / 'pending.bin').exists() and not (state / 'owner.bin').exists()
    assert (folder / 'reverted.bin').stat().st_size and not (folder / 'completed.bin').exists()
    assert portable_manifest(folder / 'withdrawn') == before
    source, = folder.glob('*/source/index.bin')
    rollback, = folder.glob('rollback-*/index.bin')
    assert digest(source) == backup_hash and rollback.stat().st_size > 0


def require_cold(data):
    # Only disposable workspaces with all writers gone and no uncertain operations can move.
    state = data.parent.parent / 'HostMigration'
    for file in (state / 'pending.bin', state / 'owner.bin', state / 'offline.bin', data / 'recovery-hold.json'):
        if file.exists():
            raise RuntimeError('Migration requires review before rollback')
    for path in (data / 'operations').glob('*.json'):
        op = json.loads(path.read_bytes())
        if (uuid.UUID(path.stem) != uuid.UUID(op['Intent']['Operation']) or
                op['State'] != 'completed'):
            raise RuntimeError('Operation requires review before rollback')
    for lock in (data / '.host.lock', state / 'transaction.lock'):
        if lock == data / '.host.lock' or lock.exists():
            assert lock.resolve(strict=True) == lock
            with lock.open('rb'):
                pass  # FileShare.None held by a Host or migration fails this open on Windows.


def exercise(scratch, old, new, installed, *, upgrade_only=False):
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
    stages = [('baseline', old), ('upgrade', new)]
    if not upgrade_only:
        assert old[0].parent == scratch / 'previous' and rollback_available(scratch)
        stages.append(('rollback', old))
    for stage, (source, setup, files) in stages:
        if stage != 'baseline':
            require_cold(data)
        if stage == 'rollback':
            # Preserve the latest state. Never copy the pre-upgrade workspace over it.
            shutil.copytree(data, scratch / (mode + '-latest'))
            before = protected()
            assert portable_manifest(data) == portable_manifest(scratch / (mode + '-latest'))
            if installed:
                prepare_installed_rollback(target, old, new)
                assert before == protected() and (target / 'config.json').read_bytes() == LATEST
        if stage == 'upgrade' and upgrade_only:
            pre_upgrade = portable_manifest(data)
        elif stage == 'upgrade':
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
            (target / 'config.json').write_bytes(LATEST)
        elif not installed:
            shutil.copyfile(scratch / 'retired-rollback/config.json', target / 'config.json')
        for relative, expected in files.items():
            assert digest(target / relative) == expected, (mode, stage, relative)
        if installed and stage == 'upgrade':
            # The installed directory contains the ancestor again after the rollback.
            from check_workspace_ui import check_default_launch
            check_default_launch(target)
        if stage == 'rollback':
            assert (target / 'config.json').read_bytes() == LATEST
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
            require_cold(data)
            assert before == protected(), 'rollback altered current workspace data'
        print('PASS', mode, stage, 'files', len(files), 'pid', proc.pid, 'epoch', epoch, flush=True)
    if upgrade_only:
        assert not (scratch / ('retired-rollback')).exists()
        print('PASS historical upgrade input only', mode, flush=True)
        return
    if installed:
        # Exercise the candidate uninstaller, not the one restored by the cold downgrade.
        install(new[1], target, 'before-uninstall')
        uninstall, = target.glob('unins*.exe')
        assert uninstall.resolve().parent == target.resolve() and target.resolve().parent == scratch
        command = [str(uninstall), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART']
        host = target / 'server/Yomori.Host.exe'
        sentinel = target / 'config.json'
        kept = {file.relative_to(data): digest(file) for file in data.rglob('*') if file.is_file()}
        assert protected() == before and kept and sentinel.read_bytes() == LATEST
        with host.open('rb'):
            refused = subprocess.run(command + [f'/LOG={scratch / "locked-uninstall.log"}'], timeout=100)
            assert refused.returncode != 0 and uninstall.exists(), 'locked uninstall was not blocked'
            for relative, expected in new[2].items():
                assert digest(target / relative) == expected, ('locked uninstall', relative)
        subprocess.run(command + [f'/LOG={scratch / "uninstall.log"}'], check=True, timeout=150)
        assert not any((target / f).exists() for f in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'))
        assert sentinel.read_bytes() == LATEST
        assert kept == {file.relative_to(data): digest(file) for file in data.rglob('*') if file.is_file()}
        print('PASS candidate uninstall blocked with locked host, retry preserved workspace and config', flush=True)
        # The later interrupted-run exercise needs the installed ancestor alongside the portable one.
        install(old[1], target, 'restore-ancestor')
        for relative, expected in old[2].items():
            assert digest(target / relative) == expected, ('restored ancestor', relative)
        assert not [p for p in new[2].keys() - old[2].keys() if (target / p).exists()]
        assert sentinel.read_bytes() == LATEST and protected() == before
        print('PASS restored verified installed ancestor for interrupted rollback', flush=True)


def verify(scratch):
    from check_workspace_ui import hosted_scratch
    assert scratch == hosted_scratch()
    available = rollback_available(scratch)
    candidate = unpack(scratch / 'candidate')
    eligibility = json.loads((scratch / 'eligibility.json').read_text('ascii'))
    contract = eligibility['contract']
    assert contract and len(contract) == 4 and all(contract)
    types = package_types(candidate[0] / 'Yomori.dll')
    assert 'WorkspaceWindow' not in types and {'MainWindow', 'HostSession', 'HostMigrationDialog', 'HostPageModels'} <= types
    if available or (scratch / 'upgrade-source').exists():
        previous = unpack(scratch / ('previous' if available else 'upgrade-source'))
        assert previous[2] != candidate[2]
        prior_types = package_types(previous[0] / 'Yomori.dll')
        role = package_role(prior_types, eligibility.get('predecessor'), contract)
        assert role == ('compatible' if available else 'upgrade-only')
        if available:
            portable_faults(scratch, previous[0], candidate[0])
        for installed in (False, True):
            exercise(scratch, previous, candidate, installed, upgrade_only=not available)
    else:
        from check_workspace_ui import check_default_launch
        target = scratch / '工作区 installed'
        assert not target.exists()
        install(candidate[1], target, 'clean')
        for relative, expected in candidate[2].items():
            assert digest(target / relative) == expected
        with (target / 'config.json').open('xb') as sentinel:
            sentinel.write(LATEST)
        check_default_launch(target)
    if not available:
        print('BLOCKED no verified compatible original WinUI ancestor, cold rollback not accepted', flush=True)
        return 2
    return 0


if __name__ == '__main__':
    if len(sys.argv) == 4 and sys.argv[1] == 'local-portable':
        import tempfile
        with tempfile.TemporaryDirectory(prefix='Yomori-portable-') as folder:
            portable_faults(Path(folder), *(Path(p).resolve(strict=True) for p in sys.argv[2:]))
        raise SystemExit(0)
    if (sys.platform != 'win32' or os.getenv('GITHUB_ACTIONS') != 'true' or os.getenv('RUNNER_ENVIRONMENT') != 'github-hosted' or
            not os.environ['GITHUB_REF_NAME'].startswith('codex/host-split-') or not __debug__):
        raise SystemExit('Requires a disposable GitHub-hosted Windows runner')
    run, attempt = os.environ['GITHUB_RUN_ID'], os.environ['GITHUB_RUN_ATTEMPT']
    assert run.isdecimal() and attempt.isdecimal()
    scratch = Path(os.environ['RUNNER_TEMP']).resolve(strict=True) / f'rollback-{run}-{attempt}'
    if sys.argv[1:] == ['fetch']:
        scratch.mkdir()
        retrieve(scratch)
    elif sys.argv[1:] == ['verify'] and not os.getenv('GH_TOKEN'):
        raise SystemExit(verify(scratch))
    else:
        raise SystemExit('Use fetch, then verify without a token')
