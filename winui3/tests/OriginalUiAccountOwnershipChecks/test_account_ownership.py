"""Check production ownership and test links without evaluating MSBuild or running Yomori."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
SHARED = 'Yomori.Shared.Windows'
INFRA = 'Yomori.Infrastructure.Windows'
HOST = 'Yomori.Host'

# Only the picker performs node measurements. Uninstall and release resolution run in Host.
EXPECTED = {
    APP.name: 'RdpAccelerationProbe',
    HOST: ('LocalUserDirectory RdpIniMerge RdpOperationLock RdpReleaseResolver RdpSystemIntegrity '
           'RdpToolDownloader RdpToolHashes RdpUninstallService RdpUnlockService'),
    SHARED: ('LocalGroupMembershipService LocalUserAccountService LocalUserPasswordPolicy '
             'LocalUserVisibility RdpAccountModels RdpAccelerationSettings RdpReleaseModels '
             'RdpTransactionModels RdpUnlockModels RdpAcceleration RdpBundledWrapper '
             'RdpReadOnlyDetector RdpRegistryService RdpServiceControl RdpToolProcessTree '
             'RdpToolRunner RdpTransactionStore ProcessHelper MonitoredProcess GitHubTokenProbe '
             'GitHubTokenStore CodexRpc SkyReceipt'),
}


def entries(item, attribute):
    return [part.strip().replace('\\', '/') for part in item.get(attribute, '').split(';') if part.strip()]


def sources(project, root):
    # Count repeated Includes too. App's SDK glob covers files before explicit Remove items.
    directory = project.parent
    result = []
    if directory == APP and root.findtext('.//EnableDefaultCompileItems', 'true') != 'false':
        for folder in ('Models', 'Services'):
            result.extend((APP / folder).glob('*.cs'))
    for item in root.iter('Compile'):
        for pattern in entries(item, 'Include'):
            result.extend(path.resolve() for path in directory.glob(pattern))
        for pattern in entries(item, 'Remove'):
            removed = {path.resolve() for path in directory.glob(pattern)}
            result = [path for path in result if path not in removed]
    return result


class AccountOwnership(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        projects = {p.stem: p for p in SRC.glob('Yomori.*/*.csproj')}
        cls.roots = {name: ET.parse(p).getroot() for name, p in projects.items()}
        cls.files = {name: sources(p, cls.roots[name]) for name, p in projects.items()}

    def test_each_source_has_its_required_owner(self):
        for owner, names in EXPECTED.items():
            for name in names.split():
                with self.subTest(name=name):
                    matches = [APP / folder / (name + '.cs') for folder in ('Models', 'Services')]
                    paths = [p for p in matches if p.is_file()]
                    self.assertEqual(len(paths), 1)
                    self.assertEqual([project for project, items in self.files.items()
                                      for path in items if path == paths[0]], [owner])

    def test_internal_types_reach_the_consumers(self):
        refs = {name: {Path(path).stem for node in root.iter('ProjectReference')
                       for path in entries(node, 'Include')} for name, root in self.roots.items()}
        self.assertEqual(refs[SHARED], {'Yomori.Core'})
        self.assertIn(SHARED, refs[APP.name])
        self.assertNotIn(INFRA, refs[APP.name])
        self.assertIn(INFRA, refs[HOST])
        self.assertIn(SHARED, refs[INFRA])
        friends = {n.get('Include') for n in self.roots[SHARED].iter('InternalsVisibleTo') if not n.get('Condition')}
        for project in (APP.name, HOST, INFRA):
            self.assertIn(self.roots[project].findtext('.//AssemblyName', project), friends)
        self.assertNotIn('YOMORI_PROBE_HOST', (APP / 'Services/SkyReceipt.cs').read_text('utf-8-sig'))

    def test_wrapper_manifest_follows_the_type_and_single_file_host_uses_suite_files(self):
        resource = 'Yomori.RdpWrapper.manifest.json'
        manifest = '$(RdpWrapperPackageDir)/manifest.json'
        embedded = [(name, item) for name, root in self.roots.items() for item in root.iter('EmbeddedResource')
                    if item.get('LogicalName') == resource]
        self.assertEqual([name for name, _ in embedded], [SHARED])
        self.assertEqual(embedded[0][1].get('Include'), manifest)
        markers = [(name, item.get('Value'), item.get('Condition')) for name, root in self.roots.items()
                   for item in root.iter('AssemblyMetadata') if item.get('Include') == 'YomoriRdpWrapperSingleFile']
        self.assertEqual(markers, [(HOST, 'true', "'$(PublishSingleFile)' == 'true'")])
        for name in (APP.name, HOST):
            condition = "'$(RdpWrapperPackageDir)' != ''"
            if name == HOST:
                condition += " and '$(PublishSingleFile)' != 'true'"
            items = [item for item in self.roots[name].iter('Content')
                     if item.get('Link') == 'rdp-wrapper/%(Filename)%(Extension)']
            for item in items:
                self.assertEqual(item.get('Condition'), condition)
                self.assertEqual(item.get('CopyToOutputDirectory'), 'PreserveNewest')
                self.assertEqual(item.get('CopyToPublishDirectory'), 'PreserveNewest')
            deployed = [file for item in items for file in entries(item, 'Include')]
            self.assertCountEqual(deployed, ['$(RdpWrapperPackageDir)/' + f for f in
                                            ('manifest.json', 'rdpwrap.dll', 'rdpwrap.ini', 'LICENSE.txt')])
        workflow = (TESTS.parents[1] / '.github/workflows/build.yml').read_text('utf-8-sig')
        for token in ('ci-build/Yomori.Shared.Windows.dll', 'Yomori.Services.RdpBundledWrapper',
                      resource, 'Get-FileHash -InputStream', 'ci-build/rdp-wrapper/manifest.json',
                      'Assert-DeploymentAcl $existing', 'Assert-DeploymentAcl $fresh', '$prepare.Invoke($junction'):
            self.assertIn(token, workflow, token)

    def test_standalone_checks_keep_their_production_sources(self):
        for name, linked in {
            'DiagnosticChecks': 'LocalGroupMembershipService RdpAccountModels CodexRpc SkyReceipt',
            'ProcessHelperChecks': ('ProcessHelper MonitoredProcess RdpToolRunner RdpToolProcessTree '
                                    'RdpOperationLock RdpTransactionModels GitHubTokenProbe'),
            'RunnerMemoryChecks': ('GitHubTokenProbe RdpUnlockModels RdpReadOnlyDetector RdpSystemIntegrity '
                                   'RdpReleaseModels RdpTransactionModels RdpTransactionStore '
                                   'RdpAccelerationSettings MonitoredProcess ProcessHelper'),
            'OriginalSkyChecks': 'SkyReceipt CodexRpc',
            'WorkspaceLiveControlChecks': 'SkyReceipt CodexRpc',
        }.items():
            project = TESTS / name / (name + '.csproj')
            files = sources(project, ET.parse(project).getroot())
            for stem in linked.split():
                with self.subTest(project=name, file=stem):
                    self.assertEqual(sum(p.stem == stem and p.is_relative_to(APP) for p in files), 1)


if __name__ == '__main__':
    unittest.main()
