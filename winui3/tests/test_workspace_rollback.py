"""Disposable ZIP and directory fixtures. No installers or apps are run."""
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_workspace_rollback as check  # noqa: E402
from check_workspace_rollback import workspace_rollback as tool  # noqa: E402


OLD = {'Yomori.exe': b'old app', 'server/Yomori.Host.exe': b'old service',
       'client/Yomori.Control.exe': b'old client', 'unchanged.dll': b'same'}
ADDED = {'QRCoder.dll': b'library', 'Yomori.Lan.dll': b'lan', 'Yomori.Lan.deps.json': b'{}',
         'webbridge/Yomori.WebBridge.exe': b'bridge', 'web/Yomori.Web.exe': b'web',
         'web/wwwroot/index.html': b'index', 'web/wwwroot/assets/index-c1_Z2.js': b'js',
         'web/wwwroot/assets/index-Z3-tQ.css': b'css'}
NEW = {**OLD, 'Yomori.exe': b'new app', 'server/Yomori.Host.exe': b'new service', **ADDED}
USER = {'config.json': b'latest', 'logs/user.log': b'log', 'init-wizard.json': b'wizard',
        'web/wwwroot/assets/index-other.js': b'unknown', 'web/local.txt': b'user',
        'webbridge/settings.json': b'settings', 'HostWorkspaces/test/tasks.json': b'important'}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def write(root, files):
    for name, data in files.items():
        path = root / name
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_bytes(data)


def snapshot(root):
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in root.rglob('*') if p.is_file()}


def make_zip(path, files):
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as archive:
        for name, data in files.items():
            archive.writestr('package/' + name, data)
    return check.digest(path)


@unittest.skipUnless(os.name == 'nt', 'Windows file handles required')
class RollbackChecks(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix='rollback-')
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.target = self.root / '工作区 installed'
        write(self.target, {**NEW, **USER})
        self.command = [sys.executable, '-B', '-X', 'utf8', tool.__file__]
        self.images = []
        for label, files in [('previous', OLD), ('candidate', NEW)]:
            directory = self.root / label
            directory.mkdir()
            archive = directory / 'test-x64.zip'
            setup = directory / 'test-setup.exe'
            setup.write_bytes(b'inert fixture')
            sha = make_zip(archive, files)
            verified = {archive.name: sha, setup.name: check.digest(setup)}
            (directory / 'verified.json').write_text(json.dumps(verified), encoding='utf-8')
            self.command.extend(['--' + label, archive, '--' + label + '-sha256', sha])
            self.images.append(tool.package(archive, sha))

    def run_tool(self, *args):
        return subprocess.check_output(self.command + list(args), text=True, encoding='utf-8', timeout=30).strip()

    def backups(self):
        return list(self.root.glob('*.rollback-*'))

    def reject(self):
        with self.assertRaises((OSError, ValueError)):
            tool.relocate(self.target, *self.images)
        self.assertFalse(self.backups())

    def test_direct_overlay_leaves_mixed_files_and_assisted_rollback_does_not(self):
        old, new = (check.unpack(self.root / name) for name in ('previous', 'candidate'))
        direct = self.root / 'direct'
        write(direct, {**NEW, **USER})
        write(direct, OLD)  # Simulate the old installer's copy-only behavior in a separate tree.
        self.assertEqual(snapshot(direct), {**OLD, **ADDED, **USER})
        check.prepare_installed_rollback(self.target, old, new)
        write(self.target, OLD)
        self.assertEqual(snapshot(self.target), {**OLD, **USER})
        self.assertEqual(len(self.backups()), 1)
        self.assertEqual(snapshot(direct), {**OLD, **ADDED, **USER})
        with self.assertRaises(ValueError):
            tool.relocate(self.target, *self.images, self.backups()[0])
        self.assertEqual(snapshot(self.target), {**OLD, **USER})

    def test_public_diff_quarantine_and_restore(self):
        report = self.run_tool('diff')
        self.assertEqual(json.loads(report), [dict(path=p, size=len(data), sha256=digest(data))
                                               for p, data in sorted(ADDED.items())])
        target = ['--installed', self.target]
        first = Path(self.run_tool('quarantine', *target))
        self.assertEqual((first / 'manifest.json').read_bytes(), (report + '\n').encode('utf-8'))
        self.assertEqual(snapshot(self.target), {**{p: NEW[p] for p in OLD}, **USER})
        self.run_tool('restore', *target, '--backup', first)
        self.assertEqual(snapshot(self.target), {**NEW, **USER})
        tool.relocate(self.target, *self.images, first)  # A completed recovery can be rechecked.
        second = tool.relocate(self.target, *self.images)
        self.assertNotEqual(first, second)
        self.assertEqual(snapshot(second), {**ADDED, 'manifest.json': (report + '\n').encode('utf-8')})

    def test_already_shared_assets_and_root_dll_are_never_moved(self):
        old, new = self.images
        shared = [Path('QRCoder.dll'), Path('web/wwwroot/index.html'), Path('web/wwwroot/assets/index-c1_Z2.js')]
        old.update({p: (1, digest(b'x')) for p in shared})
        backup = tool.relocate(self.target, old, new)
        for p in shared:
            self.assertEqual((self.target / p).read_bytes(), NEW[p.as_posix()])
            self.assertFalse((backup / p).exists())

    def test_invalid_hash_modified_package_or_setup(self):
        folder = self.root / 'previous'
        archive = folder / 'test-x64.zip'
        with self.assertRaises(ValueError):
            tool.package(archive, '0' * 64)
        with archive.open('ab') as stream:
            stream.write(b'change')
        with self.assertRaises(ValueError):
            check.unpack(folder)
        (self.root / 'candidate/test-setup.exe').write_bytes(b'changed')
        with self.assertRaises(AssertionError):
            check.unpack(self.root / 'candidate')
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_malformed_names_links_and_protected_paths(self):
        path = self.root / 'bad.zip'
        for name in ('../QRCoder.dll', '/escape', 'web/../../evil', 'web/./x', 'web//x', 'C:/bad',
                     'web/nul.txt', 'CON', 'qrcoder.DLL', 'web/bad.', 'web/hidden ', 'web/js:ads',
                     'config.json', 'Config.broken.json', 'logs/current.log', 'runtime_stats/a',
                     'HostWorkspaces/a/task.json', 'init-wizard.json', 'server/Yomori.Host.exe/bad'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                tool.package(path, make_zip(path, {**NEW, name: b'user'}))
        # ZipFile.writestr normalizes backslashes on Windows. Simulate a raw entry.
        make_zip(path, {**NEW, 'web/x': b'user'})
        path.write_bytes(path.read_bytes().replace(b'package/web/x', b'package/web\\x'))
        with self.assertRaises(ValueError):
            tool.package(path, check.digest(path))
        for attrs in (stat.S_IFLNK << 16, stat.FILE_ATTRIBUTE_REPARSE_POINT):
            make_zip(path, NEW)
            with zipfile.ZipFile(path, 'a') as archive:
                info = zipfile.ZipInfo('package/link')
                info.external_attr = attrs
                archive.writestr(info, b'destination')
            with self.assertRaises(ValueError):
                tool.package(path, check.digest(path))
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_unreviewed_new_package_path_cannot_move_even_matching_file(self):
        self.images[1][Path('web/local.txt')] = (4, digest(b'user'))
        self.reject()
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_lock_tamper_missing_and_hardlink_abort_before_move(self):
        for name in ('server/Yomori.Host.exe', 'client/Yomori.Control.exe', 'web/Yomori.Web.exe',
                     'webbridge/Yomori.WebBridge.exe', 'web/wwwroot/assets/index-Z3-tQ.css'):
            with self.subTest(name=name), (self.target / name).open('rb'):
                self.reject()
        for name in ('unchanged.dll', 'web/wwwroot/assets/index-Z3-tQ.css'):
            path = self.target / name
            path.write_bytes(b'?' * len(NEW[name]))
            self.reject()
            path.unlink()
            self.reject()
            path.write_bytes(NEW[name])
        outside = self.root / 'outside.dll'
        outside.hardlink_to(self.target / 'QRCoder.dll')
        self.reject()
        self.assertEqual(outside.read_bytes(), NEW['QRCoder.dll'])
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_directory_junction_and_parent_traversal(self):
        import _winapi
        for path in (self.target / '../' / self.target.name, self.root / 'HostWorkspaces' / 'account'):
            with self.assertRaises(ValueError):
                tool.relocate(path, *self.images)
        web = self.target / 'web'
        outside = self.root / 'outside'
        web.rename(outside)
        _winapi.CreateJunction(str(outside), str(web))
        try:
            self.reject()
            self.assertEqual((outside / 'Yomori.Web.exe').read_bytes(), b'web')
        finally:
            web.rmdir()

    def test_file_symlink_refused(self):
        source = self.target / 'QRCoder.dll'
        outside = self.root / 'outside.dll'
        source.rename(outside)
        try:
            source.symlink_to(outside)
        except OSError as error:
            if error.winerror == 1314:
                self.skipTest('Creating symlinks requires Windows developer mode or privilege')
            raise
        self.reject()
        self.assertTrue(source.is_symlink())
        self.assertEqual(outside.read_bytes(), NEW[source.name])

    def test_directory_swap_and_destination_collision_during_move(self):
        rename = tool._rename

        def race(stream, dest):
            for directory in (self.target, self.target / 'web', dest.parent):
                with self.assertRaises(PermissionError):
                    directory.rename(self.root / 'replaced')
            dest.write_bytes(b'unknown')
            rename(stream, dest)

        with patch.object(tool, '_rename', race), self.assertRaises(FileExistsError):
            tool.relocate(self.target, *self.images)
        backup, = self.backups()
        self.assertEqual((backup / 'QRCoder.dll').read_bytes(), b'unknown')
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_automatic_reversal_and_interrupted_recovery(self):
        rename = tool._rename
        for partial in (False, True):
            count = 0

            def fail(stream, dest):
                nonlocal count
                count += 1
                if count == 3 or (partial and count == 4):
                    raise OSError('simulated interruption')
                rename(stream, dest)

            before = set(self.backups())
            with patch.object(tool, '_rename', fail), self.assertRaises(RuntimeError if partial else OSError):
                tool.relocate(self.target, *self.images)
            backup, = set(self.backups()) - before
            if partial:
                self.assertNotEqual(snapshot(self.target), {**NEW, **USER})
                tool.relocate(self.target, *self.images, backup)
            self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_recovery_after_process_exit_between_renames(self):
        # Abrupt exit bypasses both the rollback handler and the context manager.
        script = """
import os, sys
sys.path.insert(0, sys.argv.pop(1))
import workspace_rollback as tool
rename = tool._rename
def interrupt(stream, dest):
    rename(stream, dest)
    os._exit(73)
tool._rename = interrupt
tool.main()
"""
        child = subprocess.run([*self.command[:4], '-c', script, Path(tool.__file__).parent,
                                *self.command[5:], 'quarantine', '--installed', self.target], timeout=30)
        self.assertEqual(child.returncode, 73)
        backup, = self.backups()
        self.assertEqual(set(snapshot(backup)), {'manifest.json', 'QRCoder.dll'})
        self.assertEqual(snapshot(self.target), {p: b for p, b in {**NEW, **USER}.items() if p != 'QRCoder.dll'})
        self.run_tool('restore', '--installed', self.target, '--backup', backup)
        self.assertEqual(snapshot(self.target), {**NEW, **USER})

    def test_restore_rejects_redirected_backup_directory(self):
        import _winapi
        backup = tool.relocate(self.target, *self.images)
        current = snapshot(self.target)
        saved = snapshot(backup)
        outside = self.root / 'outside'
        backup.rename(outside)
        _winapi.CreateJunction(str(outside), str(backup))
        try:
            with self.assertRaises((ValueError, OSError)):
                tool.relocate(self.target, *self.images, backup)
            self.assertEqual(snapshot(self.target), current)
            self.assertEqual(snapshot(outside), saved)
        finally:
            backup.rmdir()

    def test_tampered_backup_and_restore_collision_are_refused(self):
        backup = tool.relocate(self.target, *self.images)
        quarantined = snapshot(backup)
        current = snapshot(self.target)
        for name in ('manifest.json', 'web/wwwroot/index.html'):
            path = backup / name
            path.write_bytes(b'changed')
            with self.assertRaises(ValueError):
                tool.relocate(self.target, *self.images, backup)
            self.assertEqual(snapshot(self.target), current)
            path.write_bytes(quarantined[name])
        write(self.target, {'web/wwwroot/index.html': b'unknown'})
        with self.assertRaises(FileExistsError):
            tool.relocate(self.target, *self.images, backup)
        self.assertEqual(snapshot(self.target), {**current, 'web/wwwroot/index.html': b'unknown'})
        self.assertEqual(snapshot(backup), quarantined)


if __name__ == '__main__':
    unittest.main()
