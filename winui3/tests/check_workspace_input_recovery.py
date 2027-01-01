"""A10/A12 input recovery on Windows using a trusted build and a disposable workspace.

Run with Python 3.11 or later, for example
    py -3.11 -B winui3/tests/check_workspace_input_recovery.py <build-directory-or-zip>

Accepts server/ and client/ in a directory, its backend/ child or a ZIP with a
single such pair. Never issues input commands or enables agent, graphics or input.
Checks for replay via the operation journal, change feed and history. Each run
prints the location of an isolated temporary directory with a redacted result.json.
"""
import ctypes
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import queue
import shutil
import stat
import subprocess
import sys
import tempfile
import threading
import time
import uuid
import zipfile

METHODS = ('manual-input', 'sky-navigation', 'control.live')
ALLOWED = {'snapshot', 'operation', 'acknowledge-interruption', 'resume', 'prepare-shutdown',
           'shutdown', 'save-task', 'changes', 'history'}
ROLES = ('server', 'client')
HOST = 'server/Yomori.Host.exe'
CONTROL = 'client/Yomori.Control.exe'


class CheckFailed(Exception):
    """Only static, non-sensitive check labels may be written to the report."""


def check(ok, label):
    if not ok:
        raise CheckFailed(label)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def plain(path):
    check(not (path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT), 'reparse point')


def source_path(arg):
    path = Path(arg)
    check(arg.strip() and not path.drive.startswith('\\') and '..' not in path.parts and
          (not path.drive or path.is_absolute()) and ':' not in arg[len(path.drive):], 'invalid source path')
    path = path.absolute()
    check(path != Path(path.anchor) and path.drive and not path.drive.startswith('\\') and
          ctypes.windll.kernel32.GetDriveTypeW(path.anchor) == 3, 'expected local build path')
    for part in (*reversed(path.parents), path):
        check(not part.is_reserved(), 'reserved source path')
        plain(part)
    check(path.is_dir() or path.is_file() and path.suffix.lower() == '.zip', 'expected directory or ZIP')
    return path


def workspace_base():
    # Resolve the same known folder as Environment.SpecialFolder.LocalApplicationData.
    buf = ctypes.create_unicode_buffer(32768)
    check(ctypes.windll.shell32.SHGetFolderPathW(None, 28, None, 0, buf) == 0, 'local app data')
    parent = Path(buf.value).resolve(strict=True)
    for part in ('Yomori', 'HostWorkspaces'):
        parent /= part
        parent.mkdir(exist_ok=True)
        plain(parent)
    return parent


def stage_zip(source, dst):
    # Validate the entire index first, including the prefix stripped from backend paths.
    with zipfile.ZipFile(source) as archive:
        files = {}
        for item in archive.infolist():
            name = item.filename.removesuffix('/')
            parts = name.split('/')
            check(':' not in name and '\\' not in name and all(
                part and part not in ('.', '..') and not part.endswith((' ', '.')) and
                not PureWindowsPath(part).is_reserved() for part in parts), 'unsafe ZIP path')
            check(not stat.S_ISLNK(item.external_attr >> 16) and
                  not item.external_attr & stat.FILE_ATTRIBUTE_REPARSE_POINT, 'ZIP link')
            if not item.is_dir():
                check(name not in files, 'duplicate ZIP entry')
                files[name] = item
        roots = [name.removesuffix(HOST) for name in files if name == HOST or name.endswith('/' + HOST)]
        check(len(roots) == 1 and roots[0] + CONTROL in files, 'expected one Host and Control pair')
        prefix = roots[0]
        for name, item in files.items():
            if not name.startswith((prefix + 'server/', prefix + 'client/')):
                continue
            out = dst / name.removeprefix(prefix)
            check(out.resolve().is_relative_to(dst), 'unsafe extraction target')
            out.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(item) as src, out.open('xb') as fp:
                shutil.copyfileobj(src, fp)


def stage(source, dst):
    if source.is_file():
        stage_zip(source, dst)
    else:
        if not (source / 'server').exists():
            source /= 'backend'
            plain(source)
        for role in ROLES:
            plain(source / role)
        check((source / HOST).is_file() and (source / CONTROL).is_file(), 'missing executables')
        for role in ROLES:
            for child in (source / role).rglob('*'):
                plain(child)
            shutil.copytree(source / role, dst / role)
    files = (HOST, CONTROL, 'server/Yomori.Host.dll', 'client/Yomori.Control.dll',
             'server/Yomori.Contracts.dll', 'client/Yomori.Contracts.dll')
    hashes = {name: sha(dst / name) for name in files if (dst / name).is_file()}
    check(set(files[:2]) <= hashes.keys(), 'missing executables')
    check(hashes.get(files[4]) == hashes.get(files[5]), 'mismatched Contracts')
    return hashes


class Probe:
    def __init__(self, package, report):
        self.package, self.report = package, report
        self.env = {k: v for k, v in os.environ.items() if k.upper() in {
            'SYSTEMROOT', 'WINDIR', 'PATH', 'TEMP', 'TMP', 'LOCALAPPDATA', 'APPDATA', 'USERPROFILE',
            'PROGRAMDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)', 'PROGRAMW6432', 'DOTNET_ROOT', 'DOTNET_ROOT_X64'}}
        self.ident = uuid.uuid4().hex
        self.parent = workspace_base()
        self.root = self.parent / self.ident
        self.ops = self.root / 'operations'
        self.hold = self.root / 'recovery-hold.json'
        self.host = None
        self.epochs, self.rows, self.acked = set(), {}, set()
        self.root.mkdir(exist_ok=False)
        self.report['workspace_created'] = True

    def cleanup(self):
        if self.host is not None and self.host.poll() is None:
            self.host.kill()
            self.host.wait(timeout=5)
            self.report['forced_cleanup'] = True
        plain(self.root)
        check(self.root.resolve(strict=True) == self.parent / self.ident and uuid.UUID(self.ident).hex == self.ident,
              'cleanup identity')
        for child in self.root.rglob('*'):
            plain(child)
        shutil.rmtree(self.root)
        check(not self.root.exists(), 'cleanup failed')
        self.report['workspace_removed'] = True

    def boot(self):
        check(self.host is None, 'host running')
        self.host = subprocess.Popen([str(self.package / 'server/Yomori.Host.exe'), '--workspace', self.ident],
            cwd=self.package, env=self.env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
        ready = queue.Queue()
        stream = self.host.stdout
        threading.Thread(target=lambda: ready.put(stream.readline(1024)), daemon=True).start()
        check(ready.get(timeout=12).startswith(b'ready pid='), 'Host startup')
        snap = self.snap()
        epoch = snap['Position']['Epoch']
        check(epoch not in self.epochs, 'Host epoch reused')
        self.epochs.add(epoch)
        self.report['boots'] += 1
        return snap

    def close(self):
        self.call('prepare-shutdown')
        self.call('shutdown')
        check(self.host.wait(timeout=8) == 0, 'Host exit')
        self.host.stdout.close()
        self.host = None
        self.report['clean_exits'] += 1

    def call(self, method, error=None, **fields):
        check(method in ALLOWED and method not in METHODS, 'disallowed command')
        proc = subprocess.run([str(self.package / 'client/Yomori.Control.exe'), self.ident, 'request'],
            input=json.dumps(dict(Method=method, **fields)).encode() + bytes([10]), env=self.env, cwd=self.package,
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=10, creationflags=subprocess.CREATE_NO_WINDOW)
        check(proc.returncode in (0, 3), method + ' client exit ' + str(proc.returncode))
        reply = json.loads(proc.stdout)
        code = (reply.get('Error') or {}).get('Code')
        check(proc.returncode == (3 if error else 0) and code == error, method + ' unexpected result')
        check(reply.get('LiveResult') is None and reply.get('LivePipe') is None, 'unexpected live payload')
        self.report['requests'] += 1
        return reply

    def snap(self):
        view = self.call('snapshot')['Snapshot']
        check(not view['AllowInput'] and not view['AllowGraphics'] and not view['CanRunLocal'] and
              not view['Surfaces'] and not view['Active'] and not view['Tasks'] and not view['Agents'], 'unsafe capabilities')
        return view

    def seed(self):
        self.ops.mkdir(exist_ok=False)
        for method in METHODS:
            for state in ('pending', 'uncertain'):
                key = uuid.uuid4()
                row = dict(Intent=dict(Method=method, Operation=str(key), Channel='isolated', Instance=str(uuid.uuid4())), State=state)
                self.rows[key] = row
                (self.ops / (key.hex + '.json')).write_text(json.dumps(row), encoding='utf-8')

    def files(self):
        return {p.name: sha(p) for p in self.ops.glob('*.json')}

    def no_replay(self):
        view = self.snap()
        check(not self.call('history')['History'], 'unexpected run history')
        changes = self.call('changes', After=dict(Epoch=view['Position']['Epoch'], Sequence=0))['Changes']
        check(not any(event['Kind'] in METHODS for event in changes), 'unexpected input event')
        check(set(self.files()) == {key.hex + '.json' for key in self.rows}, 'unexpected operation')
        for key, row in self.rows.items():
            entry = json.loads((self.ops / (key.hex + '.json')).read_bytes())
            check(entry['Intent']['Method'] == row['Intent']['Method'] and entry['Intent']['Operation'] == str(key)
                  and entry['Intent']['Instance'] == row['Intent']['Instance'] and not entry.get('Run')
                  and not entry['Intent'].get('LiveControl') and not entry['Intent'].get('Gesture'), 'journal identity')
            if key in self.acked:
                check(entry['State'] == 'acknowledged' and entry['Error']['Code'] == 'interrupted', 'false settlement')
            else:
                check(entry == row, 'unconfirmed entry changed')
        self.report['no_replay_observations'] += 1

    def blocked(self):
        view = self.snap()
        check(uuid.UUID(view['Unresolved']) == min(self.rows.keys() - self.acked), 'wrong unresolved operation')
        self.call('resume', 'busy')
        self.call('save-task', 'busy', Operation=str(uuid.uuid4()), Revision=view['Revision'], Name='isolated')

    def describe(self):
        for key, row in self.rows.items():
            if key in self.acked:
                reply = self.call('operation', 'interrupted', Operation=str(key))
                check(reply['Run'] is None and reply['Error']['Stage'] == 'recovery', 'manufactured success')
            else:
                reply = self.call('operation', 'uncertain', Operation=str(key))
                fault = reply['Error']
                check(fault['Stage'] == 'input-recovery' and fault['MayHaveApplied'] and reply['Run'] is None,
                      row['Intent']['Method'] + ' recovery classification')
                check('断开' in fault['Action'] and '按键' in fault['Action'], 'missing recovery guidance')

    def run(self):
        plain(self.root)
        self.seed()
        initial = self.files()
        first = self.boot()
        check(not first['Maintenance'], 'fixture already in maintenance')
        self.describe()
        self.blocked()
        self.no_replay()
        self.report['passed'].append('6 input-recovery records, explicit guidance, edit and resume blocked')
        key = str(min(self.rows))
        for fields in [dict(Operation=key), dict(Operation=key, Enabled=False), dict(Operation=key, Enabled=True, Target='other'),
                       dict(Operation=str(uuid.uuid4()), Enabled=True)]:
            self.call('acknowledge-interruption', 'invalid', **fields)
        check(self.files() == initial and not self.hold.exists(), 'invalid confirmation mutated journal')
        self.blocked()
        self.close()
        self.report['passed'].append('4 invalid confirmations rejected with unchanged journal')
        self.boot()
        check(initial == self.files(), 'restart modified pending records')
        self.blocked()
        self.no_replay()
        self.report['passed'].append('unacknowledged restart remained blocked')
        for key in sorted(self.rows):
            self.call('acknowledge-interruption', Operation=str(key), Enabled=True)
            self.acked.add(key)
            check(self.hold.exists() and uuid.UUID(json.loads(self.hold.read_bytes())) == key, 'hold identity')
            view = self.snap()
            check(view['Maintenance'], 'maintenance not entered')
            if len(self.acked) < len(self.rows):
                self.blocked()
            else:
                check(view['Unresolved'] is None, 'pending after final confirmation')
        settled = self.files()
        self.call('acknowledge-interruption', Operation=str(key), Enabled=True)
        check(self.files() == settled, 'duplicate confirmation modified journal')
        self.describe()
        self.no_replay()
        self.close()
        self.report['passed'].append('per-operation confirmation, idempotence, interrupted retained, hold on disk')
        held = self.boot()
        check(held['Maintenance'] and held['Unresolved'] is None and self.files() == settled, 'recovery hold lost')
        self.call('save-task', 'busy', Operation=str(uuid.uuid4()), Revision=held['Revision'], Name='isolated')
        self.call('resume')
        check(not self.hold.exists() and not self.snap()['Maintenance'], 'explicit resume failed')
        self.close()
        self.report['passed'].append('restart preserves maintenance until explicit resume')
        final = self.boot()
        check(not final['Maintenance'] and final['Unresolved'] is None, 'hold returned after restart')
        self.describe()
        self.no_replay()
        self.close()
        check(self.files() == settled, 'journal changed after resume')
        self.report['passed'].append('post-resume restart, original records unchanged, no new input events or run history')


def main():
    started = time.monotonic()
    out = Path(tempfile.mkdtemp(prefix='yomori-input-recovery-')).resolve()
    print(out, flush=True)
    report = dict(status='FAIL', phase='source', boots=0, clean_exits=0, requests=0,
                  no_replay_observations=0, passed=[], script_sha256=sha(Path(__file__)),
                  limits='Synthetic journal and real Host/Control only. No physical input, active surface, GPU or agent tests.')
    try:
        check(len(sys.argv) == 2, 'expected one build directory or ZIP')
        source = source_path(sys.argv[1])
        if source.is_file():
            report['zip_sha256'] = sha(source)
        report['phase'] = 'stage'
        # Keep just the redacted report. Never copy the input package into the repository.
        with tempfile.TemporaryDirectory(dir=out, prefix='bin-') as scratch:
            package = Path(scratch)
            report['binaries'] = stage(source, package)
            report['phase'] = 'workspace'
            probe = Probe(package, report)
            try:
                report['phase'] = 'recovery'
                probe.run()
            finally:
                probe.cleanup()
        report.update(status='PASS', phase='complete')
    except Exception as exc:
        # No exception messages from processes, parsers, paths or the OS.
        report['failure'] = str(exc) if isinstance(exc, CheckFailed) else type(exc).__name__
    finally:
        report['elapsed_seconds'] = round(time.monotonic() - started, 2)
        (out / 'result.json').write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding='utf-8')
    print(report['status'], report.get('failure', ''), 'boots', report['boots'], 'requests', report['requests'],
          'clean exits', report['clean_exits'], 'cleaned', report.get('workspace_removed', 'not created'))
    return int(report['status'] != 'PASS')


if __name__ == '__main__':
    sys.exit(main())
