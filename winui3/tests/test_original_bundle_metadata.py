"""Offline, inert PE/CLI fixtures for the original WinUI rollback package.

Run directly for the independent delivery reader and source guards. With
--checks PATH_TO_BUILT_CHECKS_DLL on Actions, also exercise the production
MigrationPackage.Check entry point via the existing --verify-package command.
No fixture contains executable code or needs a compiler.
"""
from hashlib import sha256
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys
import tempfile
import unittest
from zipfile import ZipFile, ZIP_DEFLATED

from test_modular_host_delivery import BUNDLE, Failed, check_assemblies, read_bundle


HERE = Path(__file__).resolve().parent
HOST = HERE.parent / 'src/Yomori.Host'
SERVER, CLIENT = 'Yomori.Host', 'Yomori.Control'
BUILD = '1.2.3+fixture'
ZERO = bytes(1)


def align(data, size):
    return data + bytes(-len(data) % size)


def image(data, managed=False):
    """PE32+ with one data section. A managed image only has a CLI metadata directory."""
    header = bytearray(512)
    header[:2] = b'MZ'
    pack_into('<I', header, 60, 128)
    pack_into('<4sHHIIIHH', header, 128, b'PE', 0x8664, 1, 0, 0, 0, 240, 0x2022 if managed else 0x22)
    pack_into('<H', header, 152, 0x20b)
    pack_into('<II', header, 184, 4096, 512)
    pack_into('<II', header, 208, 16384, 512)
    pack_into('<I', header, 260, 16)
    if managed:
        pack_into('<II', header, 264 + 14 * 8, 8192, 72)
        data = pack('<IHHIII', 72, 2, 5, 8192 + 72, len(data), 1) + bytes(52) + data
    body = align(data, 512)
    pack_into('<8sIIII12xI', header, 392, b'.data', len(data), 8192, len(body), 512, 0xc0000040)
    return bytes(header) + body


def assembly(name, build=BUILD, *, nested=True):
    """Minimal ECMA-335 rows. The fixture distinguishes a nested type from a namesake."""
    strings, blobs = bytearray(1), bytearray(1)

    def text(value):
        index = len(strings)
        strings.extend(value.encode() + ZERO)
        return index

    def blob(value):
        index = len(blobs)
        blobs.extend(bytes([len(value)]) + value)
        return index

    types = {SERVER: ['HostMigrationMode', 'MigrationStore', 'OfflineTransfer'],
             CLIENT: ['Program'], 'Yomori': ['MainWindow', 'HostMigration', 'CalendarStore', 'CalendarRun',
                 'CalendarBinding', 'CalendarSlot', 'CalendarQueue', 'CalendarEntry', 'ConfigManager',
                 'LegacyQueueRetirement', 'CalendarDocument']}[name]
    version = pack('<HB', 1, len(build)) + build.encode() + bytes(2)
    rows = {
        0: [pack('<5H', 0, text(name + '.dll'), 1, 0, 0)],  # Module
        1: [pack('<3H', 0, text('AssemblyInformationalVersionAttribute'), text('System.Reflection'))],
        2: [pack('<I5H', 0, text('<Module>'), 0, 0, 1, 1)],
        10: [pack('<3H', 9, text('.ctor'), blob(bytes([32, 1, 1, 14])))],  # MemberRef
        12: [pack('<3H', 46, 11, blob(version))],  # CustomAttribute on Assembly
        32: [pack('<I4HI3H', 0, 1, 2, 3, 0, 0, 0, text(name), 0)],
    }
    for item in types:
        child = item == 'OfflineTransfer' and nested
        rows[2].append(pack('<I5H', 3 if child else 0, text(item), 0 if child else text(name), 0, 1, 1))
    if name == SERVER and nested:
        rows[41] = [pack('<HH', 4, 3)]  # NestedClass -> MigrationStore
    if name == 'Yomori':
        rows[4] = [pack('<3H', 0x8056, text('CurrentSchemaVersion'), blob(bytes([6, 8])))]
        rows[11] = [pack('<3H', 8, 4, blob(pack('<i', 2)))]  # Int32 constant on Field 1
    valid = sum(1 << key for key in rows)
    tables = pack('<IBBBBQQ', 0, 2, 0, 0, 1, valid, valid)
    tables += b''.join(pack('<I', len(rows[key])) for key in sorted(rows))
    tables += b''.join(row for key in sorted(rows) for row in rows[key])
    streams = {b'#~': tables, b'#Strings': strings, b'#Blob': blobs, b'#GUID': bytes(16)}
    root = pack('<4sHHII12sHH', b'BSJB', 1, 1, 0, 12, b'v4.0.30319', 0, len(streams))
    offset = len(root) + sum(8 + len(align(key + ZERO, 4)) for key in streams)
    payload = b''
    for key, value in streams.items():
        root += pack('<II', offset + len(payload), len(value)) + align(key + ZERO, 4)
        payload += align(value, 4)
    return image(root + payload, managed=True)


def string(value):
    data = value.encode()
    size = len(data)
    prefix = [size] if size < 128 else [(size & 127) | 128, size >> 7]
    return bytes(prefix) + data


def apphost(name, pointer=0):
    return image(pack('<q', pointer) + BUNDLE + bytes(32) + name.encode() + b'.dll' + ZERO)


def bundle(name, *, build=BUILD, nested=True, change=None, flags=0):
    """Uncompressed v6 with a native dependency, a two-byte path and a marker in the overlay."""
    data = apphost(name)
    records = []
    for kind, path, body in [(1, name + '.dll', assembly(name, build, nested=nested)),
                             (2, 'native/' + 'x' * 125 + '.dll', b'MZ' + BUNDLE),
                             (3, name + '.deps.json', b'{}'), (4, name + '.runtimeconfig.json', b'{}')]:
        records.append([len(data), len(body), 0, kind, path])
        data += body
    indexes = records[2][:2] + records[3][:2]
    if change:
        change(records)
    header = pack('<iii', 6, 0, len(records)) + string('fixture') + pack('<qqqqQ', *indexes, flags)
    manifest = b''.join(pack('<qqqB', start, size, compressed, kind) + string(path)
                        for start, size, compressed, kind, path in records)
    return apphost(name, len(data)) + data[len(apphost(name)):] + header + manifest


class BundleMetadata(unittest.TestCase):
    def inspect(self, name, body):
        with tempfile.TemporaryDirectory() as scratch:
            path = Path(scratch) / (name + '.exe')
            path.write_bytes(body)
            return read_bundle(path, name)[1]

    def test_real_clr_metadata_in_both_roles_and_native_payload(self):
        images = {'Yomori.dll': assembly('Yomori')}
        for name in (SERVER, CLIENT):
            entries = self.inspect(name, bundle(name))
            self.assertEqual(entries, {name + '.dll': assembly(name)})
            images.update(entries)
        check_assemblies(images)

    def test_loose_apphosts_have_zero_bundle_pointer_and_separate_metadata(self):
        images = {}
        for name in (SERVER, CLIENT):
            body = apphost(name)
            self.assertIn(name.encode() + b'.dll' + ZERO, body)
            self.assertIn(bytes(8) + BUNDLE, body)
            with self.assertRaisesRegex(Failed, 'bundle-header'):
                self.inspect(name, body)
            images[name + '.dll'] = assembly(name)
        check_assemblies(images)

    def test_invalid_identity_metadata_and_build_are_not_evidence(self):
        cases = [('assembly-identity', assembly(CLIENT)), ('assembly-metadata', b'MZ'),
                 ('mixed-assembly-versions', assembly(SERVER, '1.2.3+different'))]
        for reason, body in cases:
            with self.subTest(reason=reason), self.assertRaisesRegex(Failed, reason):
                check_assemblies({'Yomori.dll': assembly('Yomori'), SERVER + '.dll': body})

    def test_independent_reader_rejects_damaged_ranges_and_indexes(self):
        for reason, change in [
            ('bundle-range', lambda r: r[0].__setitem__(0, -1)),
            ('bundle-range', lambda r: r[1].__setitem__(1, 2**63 - 1)),
            ('bundle-range', lambda r: r[0].__setitem__(2, 1)),
            ('bundle-manifest', lambda r: r[2].__setitem__(0, r[0][0])),
            ('bundle-manifest', lambda r: r[3].__setitem__(3, 2)),
            ('duplicate-bundle-item', lambda r: r.append(r[0])),
        ]:
            with self.subTest(reason=reason), self.assertRaisesRegex(Failed, reason):
                self.inspect(SERVER, bundle(SERVER, change=change))

    def test_production_guards_and_no_load_or_extraction(self):
        package = (HOST / 'HostMigrationPackage.cs').read_text(encoding='utf-8')
        reader = (HOST / 'HostMigrationBundle.cs').read_text(encoding='utf-8')
        self.assertIn(BUNDLE.hex().upper(), reader)
        self.assertIn('NativeBinary = 2', reader)
        self.assertIn('kind != FileType.Assembly', reader)
        self.assertIn('size > header - start', reader)
        self.assertIn('ranges[i].Start < ranges[i - 1].End', reader)
        self.assertIn('header == 0 && image.Length == end', reader)
        self.assertIn('Replace(' + repr(chr(92)) + ', ', reader)
        self.assertLess(package.index('Same.Equals(hash, trusted)'), package.index('new ZipArchive('))
        self.assertIn('assembly != null && loose == null', package)
        self.assertIn('assembly == null && loose != null', package)
        self.assertIn('(hostDll == null) != (controlDll == null)', package)
        self.assertIn('type.GetDeclaringType()', package)
        self.assertIn('metadata.GetString(outer.Name) != "MigrationStore"', package)
        self.assertIn('host.Build != app.Build || client.Build != app.Build', package)
        for token in ('Assembly.Load', 'AssemblyName.GetAssemblyName', 'Process.Start', 'ExtractTo', 'File.Write'):
            self.assertNotIn(token, package + reader)


def check_production(checks):
    """Run inert cases through an already built, trusted Actions test harness only."""
    host = 'server/Yomori.Host.exe'
    client = 'client/Yomori.Control.exe'
    base = {'Yomori.exe': apphost('Yomori'), 'Yomori.dll': assembly('Yomori'), 'assets/icon': b'x',
            'Yomori.deps.json': b'{}', 'Yomori.runtimeconfig.json': b'{}',
            host: bundle(SERVER), client: bundle(CLIENT)}

    def run_case(label, edits, expected=False):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch) / 'original'
            portable = root.with_suffix('.zip')
            with ZipFile(portable, 'w', compression=ZIP_DEFLATED) as archive:
                for key, data in (base | edits).items():
                    dest = root / key
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    dest.write_bytes(data)
                    archive.writestr('original/' + key, data)
            # Only this test creates both the archive and its expected hash.
            digest = sha256(portable.read_bytes()).hexdigest()
            result = subprocess.run(['dotnet', str(checks), '--verify-package', str(portable), digest, str(root)],
                                    capture_output=True, timeout=30)
            if expected:
                ok = result.returncode == 0 and b'PASS offline package' in result.stdout
            else:
                ok = result.returncode == 1 and b'(MigrationConflict)' in result.stderr
            if not ok:
                raise AssertionError('unexpected production result for ' + label)

    run_case('matching bundle and full manifest', {}, True)
    run_case('loose and embedded', {'server/Yomori.Host.dll': assembly(SERVER)})
    run_case('both shadow assemblies', {'server/Yomori.Host.dll': assembly(SERVER),
                                       'client/Yomori.Control.dll': assembly(CLIENT)})
    run_case('stale sibling manifest', {'client/Yomori.Control.deps.json': b'{}'})
    run_case('wrong apphost', {client: base[host]})
    run_case('top-level namesake', {host: bundle(SERVER, nested=False)})
    run_case('mixed information versions', {client: bundle(CLIENT, build='1.2.3+other')})
    run_case('truncated index', {host: base[host][:-1]})
    run_case('unindexed tail', {host: base[host] + ZERO})
    run_case('missing native marker', {host: base[host].replace(BUNDLE, bytes(len(BUNDLE)), 1)})
    run_case('zeroed header and overlay', {host: apphost(SERVER) + base[host][len(apphost(SERVER)):]})
    run_case('legacy extraction flags', {host: bundle(SERVER, flags=1)})
    run_case('no fallback', {host: base[host][:-1], client: apphost(CLIENT),
                             'server/Yomori.Host.dll': assembly(SERVER), 'client/Yomori.Control.dll': assembly(CLIENT)})
    for label, change in [('missing assembly', lambda r: r.pop(0)),
                          ('case alias', lambda r: r.append(r[0][:4] + [r[0][4].upper()])),
                          ('overlap', lambda r: r[1].__setitem__(0, r[0][0])),
                          ('path outside', lambda r: r[1].__setitem__(4, '../native.dll')),
                          ('wrong kind', lambda r: r[0].__setitem__(3, 2)),
                          ('compressed', lambda r: r[1].__setitem__(2, 4)),
                          ('oversized range', lambda r: r[0].__setitem__(1, 2**63 - 1))]:
        run_case(label, {host: bundle(SERVER, change=change)})
    print('PASS bundle cases via built HostMigrationChecks')


if __name__ == '__main__':
    if len(sys.argv) == 3 and sys.argv[1] == '--checks':
        check_production(Path(sys.argv[2]).resolve(strict=True))
    else:
        unittest.main()
