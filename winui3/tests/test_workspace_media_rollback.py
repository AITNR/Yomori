"""Synthetic files only. No Yomori program, installer or Web service is started."""
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

TOOLS = Path(__file__).resolve().parents[1] / 'tools'
sys.path.insert(0, str(TOOLS))
import package_release as pack  # noqa: E402
import workspace_rollback as tool  # noqa: E402


PICKER = 'server/' + pack._PICKER
WORKER = 'webbridge/' + pack._WORKER
NOTICES = 'webbridge/' + pack._NOTICES
MEDIA = {PICKER, WORKER, NOTICES, *(f'server/webcapture/{name}.dll' for name in pack._PICKER_DEPS)}
ASSETS = {'web/wwwroot/assets/index-BnjPX4od.js': b'new js', 'web/wwwroot/assets/index-C4_K29kf.css': b'new css'}
BASE = {name: name.encode() for name in ('Yomori.exe', *pack._WORKSPACE_IMAGES, 'web/wwwroot/index.html',
                                         'YomoriSkydive.dll', 'WinRT.Runtime.dll', 'Microsoft.Windows.SDK.NET.dll')}
ORDINARY = {**BASE, **ASSETS}
SPECIAL = {**ORDINARY, **{name: name.encode() for name in sorted(MEDIA)}}
USER = {'config.json': b'latest', 'HostWorkspaces/demo/tasks.json': b'queue', 'logs/test.log': b'log',
        'webbridge/Yomori.WebMedia.Pion.exe.sha256': b'unknown sidecar', 'server/webcapture/other.dll': b'user',
        'server/WinRT.Runtime.dll': b'private', 'web/wwwroot/assets/local.js': b'unrelated'}


def image(files):
    output = io.BytesIO()
    with zipfile.ZipFile(output, 'w') as archive:
        for name, contents in files.items():
            archive.writestr('package/' + name, contents)
    return output.getvalue()


def write(root, files):
    for name, contents in files.items():
        path = root / name
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_bytes(contents)


def snapshot(root):
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in root.rglob('*') if p.is_file()}


class LayoutTests(unittest.TestCase):
    def test_exact_install_and_rollback_media_lists(self):
        self.assertEqual(len(MEDIA), 11)
        self.assertEqual(tool.MEDIA, MEDIA)
        script = (TOOLS / 'installer.iss').read_text(encoding='utf-8-sig')
        pins = re.findall(r'^#expr Media\[\d+\] = "([^"]+)"', script, re.M)
        self.assertCountEqual([name.replace('\\', '/') for name in pins], MEDIA)
        self.assertIn('FileExists(SourceFile) != HasMedia', script)
        self.assertIn('GetSHA256OfFile(SourceFile)', script)
        self.assertIn('WorkspacePayloadsMatch(Directory, False)', script)
        self.assertIn('WorkspaceFileInfo(Handle, Info)', script)
        self.assertIn('Info.Links = 1', script)
        self.assertIn('WorkspaceDirectorySafe(Parent)', script)
        self.assertIn('WorkspaceFileAvailable(Directory, RelativeName)', script)
        self.assertIn('if RequirePresent or IsUninstaller then', script)
        post = script.split('if CurStep = ssPostInstall then', 1)[1]
        self.assertLess(post.index("WorkspacePayloadsMatch(ExpandConstant('{app}'), True)"),
                        post.index('DeploySessionAgent();'))
        for section in ('InstallDelete', 'UninstallDelete'):
            rules = script.split(f'[{section}]\n', 1)[1].split('\n[', 1)[0]
            self.assertNotRegex(rules, r'(?im)^Type:.*\{app\}\\(?:server|web|webbridge)\\')

    def test_both_packages_must_have_complete_media_and_site(self):
        for missing in sorted(MEDIA | ASSETS.keys() | {'web/wwwroot/index.html', 'webbridge/Yomori.WebBridge.exe'}):
            malformed = SPECIAL.copy()
            del malformed[missing]
            with self.subTest(missing=missing), zipfile.ZipFile(io.BytesIO(image(malformed))) as archive:
                with self.assertRaises(ValueError):
                    tool.members(archive)
        for malformed in ({**ORDINARY, NOTICES: b'orphan'}, {**SPECIAL, WORKER: b''},
                          {**SPECIAL, 'web/wwwroot/index.html': b''}, {**SPECIAL, **dict.fromkeys(ASSETS, b'')}):
            with zipfile.ZipFile(io.BytesIO(image(malformed))) as archive, self.assertRaises(ValueError):
                tool.members(archive)


@unittest.skipUnless(os.name == 'nt', 'requires Windows file handles')
class MediaRecoveryTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix='media-rollback-')
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.app = self.root / '隔离 样本'

    def stage(self, current=SPECIAL, target=ORDINARY):
        write(self.app, {**current, **USER})
        args = [sys.executable, '-B', '-X', 'utf8', tool.__file__]
        packages = []
        for label, files in [('previous', target), ('candidate', current)]:
            path = self.root / (label + '.zip')
            data = image(files)
            path.write_bytes(data)
            sha = hashlib.sha256(data).hexdigest()
            args.extend(['--' + label, path, '--' + label + '-sha256', sha])
            packages.append(tool.package(path, sha))
        self.packages = packages
        self.args = args

    def cli(self, *args):
        return subprocess.check_output([*self.args, *args], text=True, encoding='utf-8', timeout=20).strip()

    def refuse(self):
        before = snapshot(self.app)
        with self.assertRaises((OSError, ValueError)):
            tool.relocate(self.app, *self.packages)
        self.assertEqual(snapshot(self.app), before)
        self.assertEqual(list(self.root.glob('*.rollback-*')), [])

    def test_special_to_ordinary_with_new_web_assets_and_back(self):
        target = {**BASE, 'web/wwwroot/assets/index-old.js': b'old js', 'web/wwwroot/assets/main-old.css': b'css'}
        self.stage(target=target)
        expected = MEDIA | ASSETS.keys()
        report = json.loads(self.cli('diff'))
        self.assertEqual([item['path'] for item in report], sorted(expected))
        backup = Path(self.cli('quarantine', '--installed', self.app))
        self.assertEqual(snapshot(self.app), {**BASE, **USER})
        self.assertEqual(json.loads((backup / 'manifest.json').read_bytes()), report)
        self.assertEqual(set(snapshot(backup)), expected | {'manifest.json'})
        self.cli('restore', '--installed', self.app, '--backup', backup)
        self.assertEqual(snapshot(self.app), {**SPECIAL, **USER})
        tool.relocate(self.app, *self.packages)
        write(self.app, target)
        self.assertEqual(snapshot(self.app), {**target, **USER})

    def test_ordinary_to_special_and_regular_web_changes_do_not_isolate_shared_files(self):
        target = {**SPECIAL, 'web/wwwroot/index.html': b'different', **dict.fromkeys(ASSETS, b'changed')}
        self.stage(ORDINARY, target)
        self.assertEqual(json.loads(self.cli('diff')), [])
        write(self.app, target)
        self.assertEqual(snapshot(self.app), {**target, **USER})

    def test_special_to_special_only_changed_pins_move_even_at_identical_paths(self):
        changed = {PICKER, WORKER, NOTICES, 'server/webcapture/WinRT.Runtime.dll'}
        target = {**SPECIAL, **dict.fromkeys(changed, b'other version'), 'WinRT.Runtime.dll': b'new desktop'}
        self.stage(target=target)
        report = json.loads(self.cli('diff'))
        self.assertEqual([item['path'] for item in report], sorted(changed))
        backup = Path(self.cli('quarantine', '--installed', self.app))
        self.assertEqual(snapshot(self.app), {k: v for k, v in {**SPECIAL, **USER}.items() if k not in changed})
        self.cli('restore', '--installed', self.app, '--backup', backup)
        self.assertEqual(snapshot(self.app), {**SPECIAL, **USER})
        backup = tool.relocate(self.app, *self.packages)
        write(self.app, {WORKER: target[WORKER]})  # A replacement has started.
        with self.assertRaises(FileExistsError):
            tool.relocate(self.app, *self.packages, backup)
        self.assertEqual((self.app / WORKER).read_bytes(), target[WORKER])
        self.assertEqual((backup / WORKER).read_bytes(), SPECIAL[WORKER])
        write(self.app, target)
        self.assertEqual(snapshot(self.app), {**target, **USER})

    def test_wrong_source_digest_or_unknown_same_name_prevents_special_upgrade(self):
        self.stage(target={**SPECIAL, WORKER: b'new worker'})
        self.args[-1] = '0' * 64
        failed = subprocess.run([*self.args, 'quarantine', '--installed', self.app], capture_output=True,
                                text=True, encoding='utf-8', timeout=20)
        self.assertNotEqual(failed.returncode, 0)
        self.assertIn('SHA256', failed.stderr)
        self.assertFalse(list(self.root.glob('*.rollback-*')))
        self.assertEqual(snapshot(self.app), {**SPECIAL, **USER})
        write(self.app, {WORKER: b'unknown worker'})
        self.refuse()

    def test_unchanged_media_remain_locked_until_changed_pin_move_completes(self):
        self.stage(target={**SPECIAL, WORKER: b'new worker'})
        rename = tool._rename

        def verify_locks(stream, dest):
            for shared in (PICKER, NOTICES, *ASSETS):
                with self.assertRaises(PermissionError), (self.app / shared).open('rb'):
                    self.fail('shared file unlocked while isolating the worker')
            rename(stream, dest)

        with patch.object(tool, '_rename', verify_locks):
            backup = tool.relocate(self.app, *self.packages)
        self.assertEqual((backup / WORKER).read_bytes(), SPECIAL[WORKER])

    def test_each_locked_missing_or_tampered_file_stops_before_first_move(self):
        self.stage()
        for name in sorted(MEDIA | ASSETS.keys()):
            path = self.app / name
            with self.subTest(path=name):
                with path.open('rb'):
                    self.refuse()
                path.write_bytes(b'?' * len(SPECIAL[name]))
                self.refuse()
                path.unlink()
                self.refuse()
                path.write_bytes(SPECIAL[name])

    def test_ordinary_source_with_unlisted_media_refuses_even_if_other_changes_are_valid(self):
        self.stage(ORDINARY, {**BASE, 'web/wwwroot/assets/a.js': b'old', 'web/wwwroot/assets/b.css': b'old'})
        write(self.app, {WORKER: b'unknown'})
        self.refuse()

    def test_no_wildcard_for_sidecars_unreviewed_dll_or_assets(self):
        for name in ('server/webcapture/other.dll', WORKER + '.sha256', 'web/wwwroot/assets/index.js.map'):
            with self.subTest(path=name):
                self.stage({**SPECIAL, name: USER.get(name, b'unknown')})
                self.refuse()

    def test_media_hardlink_and_junction_rejected_without_modifying_targets(self):
        import _winapi
        self.stage()
        outside = self.root / 'copy'
        outside.hardlink_to(self.app / WORKER)
        self.refuse()
        self.assertEqual(outside.read_bytes(), SPECIAL[WORKER])
        outside.unlink()
        folder = self.app / 'server/webcapture'
        folder.rename(outside)
        before = snapshot(outside)
        _winapi.CreateJunction(str(outside), str(folder))
        try:
            self.refuse()
            self.assertEqual(snapshot(outside), before)
        finally:
            folder.rmdir()

    def test_restore_stops_if_target_update_has_started_outside_backup(self):
        self.stage(target={**ORDINARY, 'web/wwwroot/index.html': b'changed'})
        backup = tool.relocate(self.app, *self.packages)
        write(self.app, {'web/wwwroot/index.html': b'changed'})
        saved, current = snapshot(backup), snapshot(self.app)
        with self.assertRaises(ValueError):
            tool.relocate(self.app, *self.packages, backup)
        self.assertEqual(snapshot(backup), saved)
        self.assertEqual(snapshot(self.app), current)

    def test_interrupted_move_and_restore_are_resumable(self):
        self.stage()
        rename = tool._rename

        def interrupted(stream, dest):
            rename(stream, dest)
            raise OSError('lost progress immediately after rename')

        with patch.object(tool, '_rename', interrupted), self.assertRaises(OSError):
            tool.relocate(self.app, *self.packages)
        backup, = self.root.glob('*.rollback-*')
        self.assertEqual(len(snapshot(backup)), 2)  # manifest and one durable move
        tool.relocate(self.app, *self.packages, backup)
        self.assertEqual(snapshot(self.app), {**SPECIAL, **USER})
        backup = tool.relocate(self.app, *self.packages)
        with patch.object(tool, '_rename', interrupted), self.assertRaises(OSError):
            tool.relocate(self.app, *self.packages, backup)
        tool.relocate(self.app, *self.packages, backup)
        self.assertEqual(snapshot(self.app), {**SPECIAL, **USER})


if __name__ == '__main__':
    unittest.main()
