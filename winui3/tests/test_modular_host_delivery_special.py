"""Synthetic .NET v6 images. Never build, load or run a delivery program."""
import hashlib
import json
from pathlib import Path
import struct
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import test_modular_host_delivery as gate


def digest(data):
    return hashlib.sha256(data).hexdigest()


def blob(path):
    return path.encode().ljust(1024, b'\0')


def image(name, members, libraries):
    target = {lib + '/1.0': {'runtime': {lib + '.dll': {}}} for lib in libraries}
    deps = json.dumps({'libraries': dict.fromkeys(target, {}), 'runtimeTarget': {'name': 'win'},
                       'targets': {'win': target}}).encode()
    data = bytearray(1024)
    data[:2] = b'MZ'
    struct.pack_into('<I', data, 60, 64)
    data[64:68] = b'PE\0\0'
    data[104:136] = gate.BUNDLE
    table = bytearray()
    for path, kind, contents in [(name + '.deps.json', 3, deps), (name + '.runtimeconfig.json', 4, b'{}'), *members]:
        table.extend(struct.pack('<qqqBB', len(data), len(contents), 0, kind, len(path)) + path.encode())
        data.extend(contents)
    struct.pack_into('<q', data, 96, len(data))
    header = struct.pack('<iii', 6, 0, len(members) + 2) + b'\x01x'
    return data + header + struct.pack('<qqqqQ', 1024, len(deps), 1024 + len(deps), 2, 0) + table


class PickerDeliveryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / 'backend'
        self.manifest = self.root.parent / 'payload-sha256.json'
        self.args = ['--backend', str(self.root)]
        self.media = [(p, 1, blob(p)) for p in gate.PICKER_FILES]
        self.pins = {'server/' + p: digest(data) for p, _, data in self.media}
        self.records = {}
        for role in gate.ENTRIES:
            (self.root / role).mkdir(parents=True)
        self.stage('server', self.media)
        self.stage('client', [])

    def stage(self, role, media, extra=(), replace=None):
        name = gate.ENTRIES[role]
        libraries = [name, 'Yomori.Contracts', 'Yomori.Transport', *extra]
        if role == 'server':
            # Also present in the private directory. These two paths must not collapse.
            libraries.extend(['Yomori.Application', 'Yomori.Core', 'Yomori.Infrastructure.Windows',
                              'Yomori.Shared.Windows', 'Yomori.WebCapture', 'SharpGen.Runtime'])
        else:
            libraries.append('Yomori.Client')
        members = [(lib + '.dll', 1, blob(lib + '.dll')) for lib in libraries] + media
        if replace:
            members = [(p, kind, replace.get(p, data)) for p, kind, data in members]
        content = image(name, members, libraries)
        key = f'{role}/{name}.exe'
        (self.root / key).write_bytes(content)
        # Re-pin the test EXE to exercise the independent inner checks.
        self.pins[key] = digest(content)

    def options(self):
        raw = json.dumps(self.pins).encode()
        self.manifest.write_bytes(raw)
        return self.args + ['--special-manifest', str(self.manifest), '--manifest-sha256', digest(raw)]

    def metadata(self, *args, input, **kwargs):
        # Decode the actual length-prefixed input to the CLR reader in these tests.
        rows = []
        pos = 0
        while (length := struct.unpack_from('<i', input, pos)[0]):
            path = input[pos + 4:pos + 4 + length].rstrip(b'\0').decode()
            pos += 4 + length
            pins = {key: digest(blob(p)) for p, key in gate.PICKER_FILES.items()} if path == 'Yomori.Host.dll' else {}
            row = {'Name': Path(path).stem, 'Pins': pins, 'Build': 'vendor' if '/' in path else '1.0',
                   'References': ['Yomori.WebCapture'] if path == gate.PICKER else []}
            row.update(self.records.get(path, {}))
            rows.append(json.dumps(row).encode())
        return SimpleNamespace(returncode=0, stdout=b'\n'.join(rows))

    def test_contract_matches_host_project(self):
        project = ET.parse(gate.SRC / 'Yomori.Host/Yomori.Host.csproj')
        names = project.find('.//PickerDependency').get('Include').split(';')
        self.assertEqual(8, len(names))
        self.assertCountEqual(names, gate.PICKER_DEPS)

    def test_explicit_only_and_s9_still_blocks(self):
        self.assertEqual(gate.preflight(self.args), (1, 'FAIL server-dependencies'))
        args = self.options()
        for bad in (args[:-2], args[2:], args[:-1] + ['0' * 64], args + args[2:]):
            self.assertEqual(gate.preflight(bad)[0], 1)
        # The real CLR reader must refuse fake bytes despite matching digests.
        self.assertEqual(gate.preflight(args), (1, 'FAIL assembly-metadata'))
        with patch.object(gate.subprocess, 'run', self.metadata):
            self.assertEqual(gate.preflight(args),
                             (0, 'PASS source backend=single-file picker=verified | S9 BLOCKED pending=6'))
            self.assertEqual(gate.preflight(args + ['--require-acceptance']),
                             (2, 'BLOCKED S9 pending=6 | checked source backend=single-file picker=verified'))

    def test_external_record_is_pinned_and_unambiguous(self):
        args = self.options()
        original = self.manifest.read_bytes()
        self.manifest.write_bytes(original + b' ')
        self.assertEqual(gate.preflight(args), (1, 'FAIL manifest-digest'))
        self.manifest = self.root / 'self-report.json'
        self.assertEqual(gate.preflight(self.options()), (1, 'FAIL special-manifest'))
        self.manifest.unlink()
        self.manifest = self.root.parent / 'external.json'
        for name in list(self.pins):
            value = self.pins.pop(name)
            with self.subTest(missing=name):
                self.assertEqual(gate.preflight(self.options()), (1, 'FAIL special-manifest'))
            self.pins[name] = value
        for path in ('server/rogue.dll', 'client/' + gate.PICKER, 'server/../server/other', 'SERVER/Yomori.Host.exe'):
            with self.subTest(extra=path):
                self.pins[path] = 'a' * 64
                self.assertIn(gate.preflight(self.options())[1], ('FAIL special-manifest', 'FAIL duplicate-key'))
                del self.pins[path]

    def test_ordinary_missing_extra_wrong_role_and_wrong_type(self):
        path, _, data = self.media[1]
        for items in ([], self.media[1:], self.media[:1] + self.media[2:], self.media + [('rogue.dll', 1, data)],
                      self.media + [('webcapture/extra.dll', 1, data)], [*self.media, self.media[1]],
                      [*self.media[:1], (path, 2, data), *self.media[2:]],
                      [*self.media[:1], (path.upper(), 1, data), *self.media[2:]]):
            self.stage('server', items)
            self.assertIn(gate.preflight(self.options())[1], ('FAIL special-bundle', 'FAIL duplicate-bundle-item'))
        self.stage('server', self.media)
        for item in self.media:
            self.stage('client', [item])
            self.assertEqual(gate.preflight(self.options()), (1, 'FAIL special-bundle'))
        self.stage('client', [])
        self.stage('server', self.media[1:], [gate.PICKER[:-4]])
        self.assertEqual(gate.preflight(self.options()), (1, 'FAIL picker-in-deps'))
        self.stage('server', self.media, ['Yomori.Control'])
        self.assertEqual(gate.preflight(self.options()), (1, 'FAIL special-projects'))
        self.stage('server', self.media)
        self.stage('client', [], ['WinRT.Runtime'])
        self.assertEqual(gate.preflight(self.options()), (1, 'FAIL picker-role'))

    def test_each_digest_and_mixed_sources(self):
        for name, _, _ in self.media:
            with self.subTest(path=name):
                self.stage('server', self.media, replace={name: bytes(1024)})
                self.assertEqual(gate.preflight(self.options()), (1, 'FAIL picker-digest'))
        self.stage('server', self.media)
        self.stage('client', [], replace={'Yomori.Contracts.dll': b'other'})
        self.assertEqual(gate.preflight(self.options()), (1, 'FAIL mixed-build'))
        self.stage('client', [])
        args = self.options()
        for role, name in gate.ENTRIES.items():
            exe = self.root / role / (name + '.exe')
            original = exe.read_bytes()
            exe.write_bytes(original + b'changed')
            self.assertEqual(gate.preflight(args), (1, f'FAIL {role}-digest'))
            exe.write_bytes(original)
        (self.root / 'server' / gate.PICKER).touch()
        self.assertEqual(gate.preflight(args), (1, 'FAIL special-layout'))

    def test_metadata_and_isolation_remain_mandatory(self):
        private = self.media[1][0]
        with patch.object(gate.subprocess, 'run', self.metadata):
            for path, change, reason in (
                    ('Yomori.Host.dll', {'Pins': {}}, 'picker-metadata'),
                    ('Yomori.Host.dll', {'References': [gate.PICKER[:-4]]}, 'picker-reference'),
                    ('Yomori.Control.dll', {'Pins': {'WebCaptureWindowsHash': 'a' * 64}}, 'picker-metadata'),
                    (gate.PICKER, {'Build': 'other'}, 'mixed-assembly-versions'),
                    (gate.PICKER, {'References': []}, 'picker-contract'),
                    (private, {'Name': 'Wrong'}, 'assembly-identity'),
                    (private, {'Build': None}, 'missing-build'),
                    (private, {'References': ['Yomori.Control']}, 'picker-reference'),
                    (private, {'References': ['Microsoft.UI.Xaml']}, 'frontend-assembly')):
                with self.subTest(path=path, reason=reason):
                    self.records = {path: change}
                    self.assertEqual(gate.preflight(self.options()), (1, 'FAIL ' + reason))


if __name__ == '__main__':
    unittest.main()
