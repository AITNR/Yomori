"""Check the Actions fixture's source boundary without building or starting it."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
INFRA = WINUI / 'src/Yomori.Infrastructure.Windows'


class JournalSandbox(unittest.TestCase):
    def test_no_system_credential_provider(self):
        project = ET.parse(HERE / 'HostProxyJournalChecks.csproj')
        self.assertEqual(project.findtext('.//EnableDefaultCompileItems'), 'false')
        for tag in ('ProjectReference', 'PackageReference', 'Reference', 'Import'):
            self.assertFalse(project.findall('.//' + tag))
        sources = [(HERE / item.attrib['Include']).resolve(strict=True) for item in project.iter('Compile')]
        self.assertEqual(len(sources), len(set(sources)))
        for name in ('ProxySettingsJournal.cs', 'ProxyFileReplacement.cs', 'Workspace.cs', 'WorkspaceConfiguration.Proxy.cs',
                     'WorkspaceConfiguration.ProxyRecovery.cs', 'WorkspaceConfiguration.ProxyIsolation.cs'):
            self.assertIn(INFRA / name, sources)
        providers = []
        for path in sources:
            source = path.read_text(encoding='utf-8-sig')
            if 'class RdpCredentialStore' in source:
                providers.append(path)
            self.assertIsNone(re.search(r'(?i)advapi32|credui[.]dll|Cred(Read|Write|Delete|Enumerate)[AW]? *[(]',
                                        source), path.name)
            self.assertIsNone(re.search(r'new +(?:Workspace|ConfigManager) *[(]', source), path.name)
        self.assertEqual(providers, [HERE / 'Sandbox.cs'])
        fixture = (HERE / 'Sandbox.cs').read_text(encoding='utf-8-sig')
        self.assertIn('return (CredentialReadStatus.Missing, "", "");', fixture)
        self.assertEqual(fixture.count('=> Forbidden();'), 2)

    def test_probe_keeps_production_cases_mandatory(self):
        entry = (HERE / 'Program.cs').read_text(encoding='utf-8-sig')
        cases = entry.split('var cases =', 1)[1].split('int failed', 1)[0]
        for name in ('PinnedReplacement', 'SealedEnvelope', 'ChangedIdentity', 'InterruptedIsolation',
                     'TransactionSupport'):
            self.assertIn(f'(nameof({name}), f => f.{name}())', cases)
        self.assertIn('if (failed != 0) return 1;', entry)
        self.assertIn('new ProxyFileReplacement(Stage, Config).Dispose()', entry)
        self.assertIn('foreach (bool commit in new[] { false, true })', entry)
        self.assertIn('File.Move(other, path, overwrite: true)', entry)
        self.assertIn('Snapshot(Config) == before && Snapshot(Stage) == staged', entry)

    def test_windows_actions_only(self):
        entry = (HERE / 'Program.cs').read_text(encoding='utf-8-sig')
        main = entry.split('private static int Main', 1)[1].split('if (args.Length == 0)', 1)[0]
        for required in ('OperatingSystem.IsWindows()', 'GetEnvironmentVariable("GITHUB_ACTIONS") == "true"',
                         'GetEnvironmentVariable("RUNNER_TEMP")', 'DriveType.Fixed'):
            self.assertIn(required, main)
        checks = (WINUI / 'tools/ci_checks.ps1').read_text(encoding='utf-8-sig')
        projects = checks.split('foreach ($project in @(', 1)[1].split(')) {', 1)[0]
        self.assertEqual(projects.count("'HostProxyJournalChecks'"), 1)


if __name__ == '__main__':
    unittest.main()
