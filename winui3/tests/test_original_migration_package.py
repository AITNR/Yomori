"""Exercise the package gate offline. Only the test-project invocation is mocked."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from xml.etree import ElementTree
from zipfile import ZipFile

import check_original_delivery as delivery
from HostMigrationChecks.Package import verify as gate


TESTS = Path(__file__).resolve().parent
PROJECT = TESTS / 'HostMigrationChecks/HostMigrationChecks.csproj'
WORKFLOW = TESTS.parents[1] / '.github/workflows/verify-host-package.yml'
COMPONENTS = ('Yomori.exe', 'Yomori.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe')


class Candidate(unittest.TestCase):
    def setUp(self):
        runner = Path(self.enterContext(tempfile.TemporaryDirectory(prefix='package gate '))).resolve()
        self.env = dict(GITHUB_ACTIONS='true', RUNNER_ENVIRONMENT='github-hosted', GH_TOKEN='',
                        GITHUB_REF_NAME='codex/host-split-test', GITHUB_RUN_ID='83', GITHUB_RUN_ATTEMPT='2',
                        GITHUB_SHA='a' * 40, PACKAGE_ID='47', PACKAGE_VERSION='1.2.3-dev.5', RUNNER_TEMP=str(runner))
        self.candidate = runner / 'rollback-83-2/candidate'
        self.receipt = runner / 'original-delivery.json'
        self.portable = self.candidate / 'Yomori-winui3-1.2.3-dev.5-x64.zip'
        self.root = self.portable.with_suffix('')
        self.root.mkdir(parents=True)
        with ZipFile(self.portable, 'x') as archive:
            for name in COMPONENTS:
                path = self.root / name
                path.parent.mkdir(exist_ok=True)
                path.write_bytes(name.encode())
                archive.write(path, self.root.name + '/' + name)
        self.setup = self.candidate / 'Yomori-1.2.3-dev.5-setup.exe'
        self.setup.write_bytes(b'setup')
        self.artifact = self.candidate / 'app-package.zip'
        with ZipFile(self.artifact, 'x') as archive:
            for path in (self.portable, self.setup):
                archive.write(path, path.name)
        self.record = delivery.record(self.candidate, dict(self.env, PACKAGE_DIGEST=delivery.digest(self.artifact)))
        self.receipt.write_text(json.dumps(self.record), encoding='utf-8')
        self.hashes = self.candidate / 'verified.json'
        hashes = {key: item['sha256'] for key, item in self.record['files'].items()}
        self.hashes.write_text(json.dumps(hashes), encoding='utf-8')
        self.enterContext(patch.dict(os.environ, self.env))
        self.enterContext(patch.object(sys, 'platform', 'win32'))
        self.run_check = self.enterContext(patch.object(subprocess, 'run'))

    def reject(self):
        with self.assertRaises((ValueError, OSError)):
            gate.verify()
        self.run_check.assert_not_called()

    def test_only_passes_current_zip_independent_digest_and_existing_tree(self):
        (self.candidate.parent / 'previous').mkdir()
        gate.verify()
        trusted = self.record['files'][self.portable.name]['sha256']
        self.run_check.assert_called_once_with(
            ['dotnet', 'run', '--project', str(PROJECT), '--configuration', 'Release', '--',
             '--verify-package', str(self.portable), trusted, str(self.root)], check=True)

    def test_requires_hosted_token_free_runner(self):
        for key, value in [('GH_TOKEN', 'fixture'), ('RUNNER_ENVIRONMENT', 'self-hosted'), ('GITHUB_REF_NAME', 'main')]:
            with self.subTest(key=key), patch.dict(os.environ, {key: value}), self.assertRaises(SystemExit):
                gate.verify()
        self.run_check.assert_not_called()

    def test_wrong_origin_or_duplicate_receipt_key_stops_before_dotnet(self):
        for key, value in dict(runId=82, attempt=1, headSha='b' * 40, version='1.2.3', artifactId=46,
                               artifactSha256='0' * 64, artifact='previous').items():
            with self.subTest(key=key):
                self.receipt.write_text(json.dumps(dict(self.record, **{key: value})), encoding='utf-8')
                self.reject()
        self.receipt.write_text('{"attempt":1,' + json.dumps(self.record)[1:], encoding='utf-8')
        self.reject()

    def test_same_size_substitution_and_missing_files_fail_closed(self):
        for path in (self.portable, self.setup, self.artifact, self.hashes, self.receipt):
            with self.subTest(name=path.name):
                original = path.read_bytes()
                path.write_bytes(b'x' * len(original))
                self.reject()
                path.unlink()
                self.reject()
                path.write_bytes(original)

    def test_download_hashes_and_build_receipt_must_agree_independently(self):
        hashes = delivery.read_manifest(self.hashes)
        original = self.portable.read_bytes()
        self.portable.write_bytes(b'x' * len(original))
        hashes[self.portable.name] = delivery.digest(self.portable)
        self.hashes.write_text(json.dumps(hashes), encoding='utf-8')
        self.reject()  # Replacement and matching download hashes, original build receipt.
        self.portable.write_bytes(original)
        self.reject()  # Correct ZIP and build receipt, stale download hashes.

    def test_rejects_stale_extraction_and_ambiguous_candidate(self):
        extra = self.candidate / 'another-x64.zip'
        extra.write_bytes(self.portable.read_bytes())
        self.reject()
        extra.unlink()
        self.root.rename(self.candidate / 'older-version')
        self.reject()
        self.assertFalse(self.root.exists())

    def test_missing_or_empty_component_is_not_reextracted(self):
        for name in COMPONENTS:
            with self.subTest(name=name):
                path = self.root / name
                original = path.read_bytes()
                path.unlink()
                self.reject()
                self.assertFalse(path.exists())
                path.write_bytes(b'')
                self.reject()
                path.write_bytes(original)

    def test_production_rejection_propagates(self):
        self.run_check.side_effect = subprocess.CalledProcessError(1, 'dotnet')
        with self.assertRaises(subprocess.CalledProcessError):
            gate.verify()
        self.run_check.assert_called_once()


class Wiring(unittest.TestCase):
    def test_package_mode_uses_linked_production_check_and_preserves_no_arg_suite(self):
        links = [node.get('Include') for node in ElementTree.parse(PROJECT).iter('Compile')]
        self.assertEqual([link for link in links if 'HostMigration' in link], ['../../src/Yomori.Host/HostMigration*.cs'])
        source = PROJECT.with_name('Program.cs').read_text('utf-8-sig')
        mode, original = source.split('Check(args.Length == 0);')
        mode = mode.split('private static void VerifyPackage(', 1)[1]
        for token in ('"--verify-package"', 'VerifyPackage(portable, trusted, root)', 'MigrationPackage.Check(portable, trusted)',
                      '!package.Monolith', 'package.VerifyInstalled(root)', 'SetEquals(installed)',
                      'Reject<MigrationConflict>(() => MigrationPackage.Check(portable, wrong))', 'Environment.ExitCode = 1'):
            self.assertIn(token, mode)
        for token in ('Process.Start', 'Assembly.Load', 'ExtractTo', 'File.Copy', 'File.Write', 'Directory.Delete'):
            self.assertNotIn(token, mode)
        for call in ('Transfers();', 'Crashes();', 'Queue();', 'ArchiveAndExit();', 'ManualAndInterruptedUpgrade();'):
            self.assertIn(call, original)

    def test_step_runs_unconditionally_between_sdk_and_worker(self):
        workflow = WORKFLOW.read_text('utf-8')
        candidate = workflow.split('\n  candidate:', 1)[1].split('\n  rollback:', 1)[0]
        steps = candidate.split('\n      - ')
        index, = [i for i, step in enumerate(steps) if 'HostMigrationChecks/Package/verify.py' in step]
        self.assertTrue(steps[index - 1].startswith('uses: actions/setup-dotnet@'))
        self.assertTrue(steps[index + 1].startswith('name: 在交付包外构建无害测试进程'))
        self.assertIn('check_workspace_rollback.py verify', steps[index - 2])
        self.assertEqual([line.strip() for line in steps[index].splitlines() if line.strip()], [
            'name: 复验当前绿色包的离线回退兼容性', 'env:', 'PACKAGE_VERSION: ${{ needs.desktop.outputs.version }}',
            'PACKAGE_ID: ${{ needs.desktop.outputs.artifact_id }}',
            'run: python -X utf8 -B winui3/tests/HostMigrationChecks/Package/verify.py'])


if __name__ == '__main__':
    unittest.main()
