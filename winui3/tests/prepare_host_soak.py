"""Prepare or recheck an isolated soak from two Actions ZIPs. No payload is run.

Run from the trusted checkout of the reviewed SHA. Separately save authenticated
GitHub REST responses for AITNR/Yomori actions/runs/{id} and actions/runs/{id}/artifacts
as TRUST/run.json and TRUST/artifacts.json. These files are the trust anchor.
Never take them from the test bundle. Save the original artifact downloads under
ZIP as backend.zip and host-soak.zip. Keep TRUST outside the new OUT directory.

    prepare_host_soak.py prepare OUT --archives ZIP --trusted TRUST --head-sha SHA
    prepare_host_soak.py verify OUT --trusted TRUST --head-sha SHA

Only after separate authorization, check_backend.py --local-soak OUT smoke|8h
accepts the same --trusted TRUST --head-sha SHA. Preparation is not a soak pass.
"""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import re
import shutil
import stat
import tempfile
from zipfile import BadZipFile, ZipFile


HERE = Path(__file__).resolve().parent
ROLES = {'server': 'Yomori.Host', 'client': 'Yomori.Control'}
SUFFIXES = ('.exe', '.dll', '.deps.json', '.runtimeconfig.json')
WORKER = {'worker/HostWorker' + suffix for suffix in SUFFIXES}
SCRIPTS = ('check_backend.py', 'backend_programs.py', 'summarize_host_soak.py', 'prepare_host_soak.py')
SOAK_ZIP = 'host-soak.zip'
SOURCE = 'backend/source.txt'
# replay_checks() leaves the GUI helpers in the diagnostic artifact. Keep them
# there, never copy or execute them as part of a soak.
DIAGNOSTICS = {'backend.log', 'package-recovery.log', 'agent-wire.json',
               'original-batch-recovery/offline.log', 'original-batch-recovery/live.log',
               'original-batch-recovery/evidence.json', 'agent-rust/gui/GuiReplay.ps1',
               'agent-rust/gui/GuiLocatorMath.cs', 'agent-rust/gui/GuiTemplateMatch.cs'}


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def positive(value):
    return type(value) is int and value > 0


def sha256(value):
    require(isinstance(value, str) and re.fullmatch('[a-f0-9]{64}', value), 'invalid SHA-256')
    return value


def ordinary(path, directory=False):
    info = path.lstat()
    require(not getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT and
            (stat.S_ISDIR(info.st_mode) if directory else
             stat.S_ISREG(info.st_mode) and info.st_nlink == 1), 'linked or unexpected file')
    return path


def digest(path):
    with ordinary(path).open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def inventory(folder, prefix=''):
    for path in ordinary(folder, directory=True).iterdir():
        name = prefix + path.name
        if path.is_dir():
            yield from inventory(path, name + '/')
        else:
            yield name, ordinary(path)


def check_layout(names):
    for role, entry in ROLES.items():
        prefix = 'backend/' + role + '/'
        required = {prefix + entry + ext for ext in SUFFIXES}
        required.update(prefix + lib + '.dll' for lib in ('Yomori.Contracts', 'Yomori.Transport'))
        require(required <= names, 'incomplete ' + role)
    require(WORKER | {SOURCE} <= names, 'missing worker or source')
    for name in names - WORKER - {SOURCE}:
        require(name.startswith(('backend/server/', 'backend/client/')), 'unexpected payload')
        leaf = name.rsplit('/', 1)[-1].lower()
        require(not leaf.startswith(('hostworker.', 'hostprogramfixture.', 'microsoft.ui.xaml.', 'yomori.app.'))
                and leaf != 'yomori.dll', 'test or UI dependency in backend')
        if leaf.endswith('.exe'):
            require(name in {f'backend/{role}/{entry}.exe' for role, entry in ROLES.items()}, 'foreign executable')


def check_source(data, identity):
    expected = 'sha={headSha} run={runId} attempt={attempt}'.format(**identity)
    require(data.decode('utf-8-sig').splitlines() == [expected], 'backend source mismatch')


def stage(env):
    """Actions only. Pin the already uploaded backend ZIP, never change its contents."""
    require(env.get('GITHUB_ACTIONS') == 'true' and env.get('GITHUB_JOB') == 'backend', 'Actions backend only')
    root = Path(env['RUNNER_TEMP'])
    identity = dict(runId=int(env['GITHUB_RUN_ID']), attempt=int(env['GITHUB_RUN_ATTEMPT']),
                    headSha=env['GITHUB_SHA'], backendId=int(env['BACKEND_ID']),
                    backendSha256=sha256(env['BACKEND_SHA256'].removeprefix('sha256:')))
    require(re.fullmatch('[a-f0-9]{40}', identity['headSha']) and
            all(positive(identity[key]) for key in ('runId', 'attempt', 'backendId')), 'invalid run identity')
    check_source((root / SOURCE).read_bytes(), identity)
    files = {SOURCE: digest(root / SOURCE)}
    for role in ROLES:
        for key, path in inventory(root / 'backend' / role, 'backend/' + role + '/'):
            files[key] = digest(path)
    folder = root / 'host-soak'
    folder.mkdir()
    (folder / 'worker').mkdir()
    (folder / 'scripts').mkdir()
    for key in sorted(WORKER):
        shutil.copyfile(ordinary(root / key), folder / key)
        files[key] = digest(folder / key)
    for script in SCRIPTS:
        shutil.copyfile(HERE / script, folder / 'scripts' / script)
    check_layout(files.keys())
    (folder / 'soak.json').write_text(json.dumps(dict(schema=1, **identity, files=files), sort_keys=True), 'utf-8')


def read_trust(trusted, head_sha):
    """Use independently saved REST records, never a receipt written by prepare."""
    require(re.fullmatch('[a-f0-9]{40}', head_sha), 'expected full head SHA')
    run = json.loads(ordinary(trusted / 'run.json').read_bytes())
    require(run['repository']['full_name'] == run['head_repository']['full_name'] == 'AITNR/Yomori'
            and run['path'] == '.github/workflows/verify-host-split.yml' and run['event'] == 'push'
            and re.fullmatch('codex/host-split-[^/]+', run['head_branch']) and run['head_sha'] == head_sha,
            'wrong Actions source')
    require(run['status'] == 'completed' and run['conclusion'] == 'success', 'run did not succeed')
    run_id, attempt = run['id'], run['run_attempt']
    require(positive(run_id) and positive(attempt), 'invalid run identity')
    artifacts = json.loads(ordinary(trusted / 'artifacts.json').read_bytes())['artifacts']

    def lookup(kind):
        name = f'{kind}-{run_id}-{attempt}-{head_sha}'
        matches = [item for item in artifacts if item['name'] == name]
        require(len(matches) == 1, 'missing or ambiguous ' + kind)
        item, = matches
        origin = item['workflow_run']
        require(item['expired'] is False and positive(item['id']) and positive(item['size_in_bytes'])
                and origin['id'] == run_id and origin['head_sha'] == head_sha
                and item['digest'].startswith('sha256:'), 'invalid ' + kind + ' provenance')
        sha256(item['digest'][7:])
        return item

    backend, soak = lookup('backend'), lookup('host-soak')
    require(backend['id'] != soak['id'], 'duplicate artifact ID')
    identity = dict(runId=run_id, attempt=attempt, headSha=head_sha,
                    backendId=backend['id'], backendSha256=backend['digest'][7:])
    return identity, backend, soak


@contextmanager
def archive(path, item):
    with ordinary(path).open('rb') as stream:
        require(os.fstat(stream.fileno()).st_size == item['size_in_bytes'] and
                hashlib.file_digest(stream, 'sha256').hexdigest() == item['digest'][7:], 'artifact digest mismatch')
        stream.seek(0)
        with ZipFile(stream) as bundle:
            seen = set()
            for entry in bundle.infolist():
                name = entry.filename
                parts = name.removesuffix('/').split('/')
                require(name == entry.orig_filename and name.casefold() not in seen and
                        not stat.S_ISLNK(entry.external_attr >> 16) and
                        all(part and not part.endswith(('.', ' ')) and not PureWindowsPath(part).is_reserved()
                            and not re.search(r'[\\:<>"|?*\x00-\x1f]', part) for part in parts), 'unsafe ZIP member')
                seen.add(name.casefold())
            yield bundle


def read_kit(path, identity, item, output=None):
    with archive(path, item) as kit:
        members = set(kit.namelist()) - {'scripts/', 'worker/'}
        require(members == WORKER | {'soak.json'} | {'scripts/' + name for name in SCRIPTS}, 'unexpected soak kit layout')
        manifest = json.loads(kit.read('soak.json'))
        files = manifest.pop('files')
        require(manifest == dict(schema=1, **identity) and isinstance(files, dict), 'mixed backend and soak kit')
        check_layout(files.keys())
        for name in SCRIPTS:
            require(kit.read('scripts/' + name).replace(b'\r\n', b'\n') ==
                    (HERE / name).read_bytes().replace(b'\r\n', b'\n'), 'use the matching checkout scripts')
        for name in WORKER:
            data = kit.read(name)
            require(data and hashlib.sha256(data).hexdigest() == files[name], 'worker mismatch')
            if output is not None:
                (output / name).write_bytes(data)
        return files


def check_files(root, files):
    paths = dict(inventory(root))
    require(paths.keys() == files.keys() | {SOAK_ZIP}, 'missing or extra prepared files')
    for name, expected in files.items():
        require(digest(paths[name]) == expected, 'prepared file mismatch')


def prepare(root, archives, trusted, head_sha):
    identity, backend, soak = read_trust(trusted, head_sha)
    require(not root.exists() and not root.is_symlink(), 'output must be a new directory')
    with tempfile.TemporaryDirectory(dir=root.parent, prefix='.soak-') as temp:
        pending = Path(temp) / 'ready'
        (pending / 'worker').mkdir(parents=True)
        shutil.copyfile(ordinary(archives / SOAK_ZIP), pending / SOAK_ZIP)
        files = read_kit(pending / SOAK_ZIP, identity, soak, pending)
        with archive(archives / 'backend.zip', backend) as bundle:
            members = {entry.filename for entry in bundle.infolist() if not entry.is_dir()}
            selected = {name for name in members if name == 'source.txt' or name.startswith(('server/', 'client/'))}
            require({'backend/' + name for name in selected} == files.keys() - WORKER,
                    'backend inventory mismatch')
            require(members - selected <= DIAGNOSTICS, 'foreign backend content')
            check_source(bundle.read('source.txt'), identity)
            for name in selected:
                target = pending / 'backend' / name
                target.parent.mkdir(parents=True, exist_ok=True)
                with bundle.open(name) as source, target.open('xb') as dest:
                    shutil.copyfileobj(source, dest)
        check_files(pending, files)
        pending.rename(root)


def verify(root, trusted, head_sha):
    require(not trusted.resolve().is_relative_to(root.resolve()), 'trust records must be external')
    identity, _, soak = read_trust(trusted, head_sha)
    files = read_kit(root / SOAK_ZIP, identity, soak)
    check_files(root, files)
    check_source((root / SOURCE).read_bytes(), identity)
    return files, source_record(identity, soak)


def source_record(identity, soak):
    return dict(identity, soakId=soak['id'], soakSha256=soak['digest'][7:])


def copy_soak_inputs(build, scratch, files):
    """Verify the private copies before opening a workspace or starting a process."""
    for folder in ('backend', 'worker'):
        shutil.copytree(build / folder, scratch / folder, symlinks=True)
    copies = dict(inventory(scratch))
    require(copies.keys() == files.keys() and all(digest(copies[key]) == value for key, value in files.items()),
            'soak inputs changed while copying')
    return scratch / 'backend', scratch / 'worker'


def arguments(parser):
    parser.add_argument('root', type=Path)
    parser.add_argument('--trusted', type=Path, required=True, help='external GitHub run.json and artifacts.json')
    parser.add_argument('--head-sha', required=True, help='independently reviewed 40-character SHA')


def verify_soak(argv):
    parser = argparse.ArgumentParser(prog='check_backend.py --local-soak')
    arguments(parser)
    parser.add_argument('mode', choices=('smoke', '8h'))
    args = parser.parse_args(argv)
    files, source = verify(args.root, args.trusted, args.head_sha)
    return args.root.resolve(strict=True), args.mode, files, dict(source, mode=args.mode)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('stage', help='Actions backend only')
    build = commands.add_parser('prepare', help='prepare a fresh directory without running any programs')
    arguments(build)
    build.add_argument('--archives', type=Path, required=True)
    arguments(commands.add_parser('verify', help='verify a prepared directory without launching the soak'))
    args = parser.parse_args()
    try:
        if args.command == 'stage':
            stage(os.environ)
        else:
            if args.command == 'prepare':
                prepare(args.root, args.archives, args.trusted, args.head_sha)
            else:
                verify(args.root, args.trusted, args.head_sha)
            print('Verified isolated soak inputs only, headSha=' + args.head_sha)
    except (OSError, BadZipFile, KeyError, ValueError, TypeError, AttributeError) as error:
        parser.error(str(error))


if __name__ == '__main__':
    main()
