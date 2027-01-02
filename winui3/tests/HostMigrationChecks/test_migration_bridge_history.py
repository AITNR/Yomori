"""Offline wiring and input checks. The Windows behavior runs in HostMigrationChecks."""
import json
from pathlib import Path
import re
import unittest
from xml.etree import ElementTree

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
PART = HERE / 'BridgeHistory' / 'Program.BridgeHistory.cs'


def source(path):
    return re.sub(r'(?m)^\s*//[^\n]*', '', path.read_text(encoding='utf-8-sig'))


def body(code, name):
    # These static methods close at class indentation, including Main and its package branch.
    start = re.search(r'^    (?:private )?static void ' + name + r'\([^\n]*\)\s*\{', code, re.M)
    if not start:
        raise AssertionError('missing method ' + name)
    return code[start.end():].split('\n    }', 1)[0]


class BridgeHistoryWiring(unittest.TestCase):
    def setUp(self):
        self.program = source(HERE / 'Program.cs')
        self.part = source(PART)

    def test_package_returns_before_single_default_call(self):
        for code in (self.program, self.part):
            self.assertIn('static partial class Program', code)
        main = ' '.join(body(self.program, 'Main').split())
        package, gate, default = main.partition('Check(args.Length == 0);')
        self.assertTrue(gate)
        self.assertTrue(package.startswith('if (args is ["--verify-package", var portable, var trusted, var root]) {'))
        self.assertIn('VerifyPackage(portable, trusted, root);', package)
        self.assertTrue(package.rstrip().endswith(' return; }'))
        self.assertNotRegex(default, r'\b(return|goto|Environment\.Exit)\b')
        self.assertTrue(default.endswith('ManualAndInterruptedUpgrade(); BridgeHistoryChecks();'))
        self.assertEqual(self.program.count('BridgeHistoryChecks('), 1)
        self.assertNotIn('VerifyPackage', self.part)

    def test_checked_by_windows_lane(self):
        project = ElementTree.parse(HERE / 'HostMigrationChecks.csproj')
        self.assertRegex(project.findtext('.//TargetFramework'), r'^net\d+\.\d+-windows')
        self.assertNotEqual(project.findtext('.//EnableDefaultCompileItems'), 'false')
        self.assertFalse(project.findall('.//Compile[@Remove]'))
        self.assertIn('../../src/Yomori.Host/HostMigration*.cs', [n.get('Include') for n in project.iter('Compile')])
        workflow = source(WINUI.parent / '.github/workflows/build.yml')
        self.assertIn('python winui3/tools/ci_parallel.py', workflow)
        parallel = source(WINUI / 'tools/ci_parallel.py')
        self.assertRegex(parallel, r'LANES = \([^)]*"checks"')
        self.assertIn('f"ci_{name}.ps1"', parallel)
        checks = source(WINUI / 'tools/ci_checks.ps1')
        self.assertIn("'HostMigrationChecks'", checks.split('foreach ($project in @(', 1)[1].split(')) {', 1)[0])
        self.assertIn('dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release\n', checks)
        self.assertIn("'^(Original|Host|RunControl).*Checks$'", checks)
        self.assertIn("'^(test|check)_'", checks)

    def test_only_injected_inputs(self):
        self.assertIn('Directory.CreateTempSubdirectory(', self.program)
        self.assertIn('Directory.CreateDirectory(Path.Combine(App, "assets"))', self.program)
        self.assertIn('readonly Data Tree = new();', self.part)
        self.assertIn('History => Path.Combine(Tree.User, "history-fixture")', self.part)
        self.assertIn('new(Tree.User, Tree.App, () => [], _ => { }, checkCredentials: false,', ' '.join(self.part.split()))
        self.assertIn('syntheticHistoryRoot: History)', self.part)
        for forbidden in ('Tree.Store(', 'Tree.Probe(', 'Tree.Perform(', 'Tree.Choose(', 'SharedHistoryRoot(',
                          'GetFolderPath(', 'RdpCredentialStore', 'BridgeRoot()', 'Process.Start(', 'checkCredentials: true'):
            self.assertNotIn(forbidden, self.part)
        config = json.loads(re.search(r'File.WriteAllText\(Tree.Source, """(.+?)"""\)', self.part)[1])
        self.assertEqual(config, {'rdp': {'channels': [{'id': 'old-channel', 'host': '127.0.0.2',
                                                        'user': 'fixture', 'enabled': True}]}})
        rows = json.loads(re.search(r'BridgeRows = """(.+?)""";', self.part)[1])
        self.assertTrue(rows and all('SessionId' not in row and row['Time'] for row in rows))

    def test_real_recovery_and_archive_paths(self):
        groups = {
            'BridgeRestarts': ('"frozen", "prepared", "published", "bound"', 'f.Interrupt(step)', 'CheckBridgeArchive(workspace)',
                               'saved.SequenceEqual(', 'again.State == "ready"'),
            'BridgeCopies': ('f.Slot("agent")', 'f.Slot("agent_b")', 'session_local.json', 'HostMigrationHistory.Batches(',
                             '"other", "runtime_runs", Path.GetFileName(f.Run)', 'Reject<MigrationConflict>'),
            'BridgeChanges': ('File.Move(slot, original)', 'File.Copy(original, slot)', 'MigrationStorage.Stamp(slot) != stamp',
                              'Reject<MigrationConflict>', 'f.Revert(view)'),
            'BridgeBackupDamage': ('MigrationStorage.VerifyArchive(backup)', '"index.bin"', 'Reject<InvalidDataException>',
                                   'f.Act("accept", view)', 'f.Revert(view, prior)'),
            'BridgeLocks': ('FileShare.None', '"backed-up"', 'Reject<IOException>', 'f.Revert(review)'),
            'BridgeDirectoryBoundaries': ('CreateHardLinkW(', 'SetBridgeJunction(', 'FileAttributes.ReparsePoint',
                                          'finally { File.Delete(alias); }', 'finally { Directory.Delete(f.BridgeRoot, recursive: false); }'),
        }
        self.assertEqual(body(self.part, 'BridgeHistoryChecks').split(), [name + '();' for name in groups])
        for name, calls in groups.items():
            with self.subTest(group=name):
                group = body(self.part, name)
                for call in calls:
                    self.assertIn(call, group)
        self.assertIn('MigrationStorage.Exists(BridgeRoot, directory: true);', self.part)
        self.assertNotIn('CreateSymbolicLink', self.part)
        self.assertNotIn('SKIP', self.part)


if __name__ == '__main__':
    unittest.main()
