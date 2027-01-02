"""No installation, compilation or process control. All package data is synthetic."""
from contextlib import redirect_stderr, redirect_stdout
from copy import deepcopy
import io
import json
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile
import traceback
import unittest
from unittest.mock import Mock, patch
import zlib

import check_original_delivery as delivery
import check_workspace_ui as ui


ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / 'winui3/tools'
WORKFLOWS = ROOT / '.github/workflows'
INSTALLER = (TOOLS / 'installer.iss').read_text('utf-8-sig')


class Evidence(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.runner = Path(temp.name).resolve()
        self.scratch = self.runner / 'rollback-987-4'
        self.path = self.scratch / 'candidate'
        self.path.mkdir(parents=True)
        self.output = self.runner / 'original-ui.json'
        for name in ('Yomori-1.2.3-dev.4-setup.exe', 'Yomori-winui3-1.2.3-dev.4-x64.zip', 'app-package.zip'):
            (self.path / name).write_bytes(name.encode())
        self.env = dict(RUNNER_TEMP=str(self.runner), PACKAGE_VERSION='1.2.3-dev.4', GITHUB_SHA='a' * 40, GITHUB_RUN_ID='987',
                        GITHUB_RUN_ATTEMPT='4', PACKAGE_ID='54', PACKAGE_DIGEST=delivery.digest(self.path / 'app-package.zip'))
        self.manifest = delivery.record(self.path, self.env)
        self.files = {k: v['sha256'] for k, v in self.manifest['files'].items()}
        (self.path / 'verified.json').write_text(json.dumps(self.files), encoding='utf-8')

    def test_bind_run_attempt_commit_and_artifact(self):
        delivery.verify(self.path, self.manifest, self.env)
        for key in ('runId', 'attempt', 'artifactId', 'artifact', 'headSha', 'artifactSha256', 'version'):
            with self.subTest(key=key), self.assertRaises(ValueError):
                delivery.verify(self.path, dict(self.manifest, **{key: 'b' * 40}), self.env)
        with self.assertRaises(ValueError):
            delivery.record(self.path, dict(self.env, GITHUB_SHA='a' * 7))

    def test_modified_bytes_size_and_receipt(self):
        for name in self.files:
            data = deepcopy(self.manifest)
            data['files'][name]['bytes'] = float(data['files'][name]['bytes'])
            with self.assertRaises(ValueError):
                delivery.verify(self.path, data, self.env)
            data = deepcopy(self.manifest)
            data['files'][name]['bytes'] += 1
            with self.assertRaises(ValueError):
                delivery.verify(self.path, data, self.env)
        for name in (*self.files, 'app-package.zip', 'verified.json'):
            path = self.path / name
            original = path.read_bytes()
            path.write_bytes(b'x' * len(original))
            with self.subTest(name=name), self.assertRaises(ValueError):
                delivery.verify(self.path, self.manifest, self.env)
            path.write_bytes(original)

    def test_rollback_is_independent_of_green_workflow(self):
        for candidate, check, source, status in (
                ('success', 'blocked', 'none', 'blocked'), ('success', 'blocked', 'upgrade-source', 'blocked'),
                ('success', 'verified', 'previous', 'verified'), ('success', 'verified', 'none', 'failed'),
                ('success', 'verified', 'upgrade-source', 'failed'), ('failure', 'verified', 'previous', 'failed'),
                ('success', '', '', 'failed'), ('success', 'blocked', 'previous', 'failed')):
            result = delivery.rollback_report(dict(self.env, CANDIDATE_RESULT=candidate,
                                                   ROLLBACK_STATUS=check, ROLLBACK_SOURCE=source))
            self.assertEqual(result['status'], status)
            self.assertEqual(result['accepted'], status == 'verified')
            self.assertEqual(result['headSha'], self.env['GITHUB_SHA'])

    def test_ui_allowlist(self):
        pages = {name: dict(width=1024, height=768, frames=3, sha256=f'{i:064x}')
                 for i, name in enumerate(delivery.PAGES)}
        self.assertEqual(delivery.sanitize_ui(pages), pages)
        for bad in (dict(pages, extra={}), {}, *[dict(pages, home=dict(pages['home'], **values))
                    for values in ({'path': 'unexpected'}, {'width': True}, {'height': 0}, {'frames': 2}, {'frames': 82},
                                   {'sha256': 'x' * 64}, {'sha256': 'a' * 65})]):
            with self.assertRaises(ValueError):
                delivery.sanitize_ui(bad)

    def capture_groups(self):
        (self.runner / 'original-delivery.json').write_text(json.dumps(self.manifest), encoding='utf-8')
        groups = {}
        # Use the real eight-page protocol and encoder, with only in-memory frames and streams.
        seeds = iter(range(64))
        def frame(pid, hwnd):
            seed = next(seeds)
            return 320, 240, bytes((i + seed) % 256 for i in range(256)) * 1200
        for group in ('ui-evidence', 'ui-running'):
            folder = self.scratch / group
            lines = ''.join(f'BEGIN {page} 1\nEND {page}\n' for page in ui.PAGES)
            driver = Mock(stdout=io.StringIO(lines), stdin=io.StringIO())
            with patch.object(ui, 'frame', frame), patch.object(ui, 'time') as clock:
                clock.monotonic.side_effect = [0, .1, .2, 2] * len(ui.PAGES)
                groups[group] = ui.capture_pages(driver, 1, folder)
            (folder / 'manifest.json').write_text(json.dumps(groups[group]), encoding='ascii')
        return groups

    def export_ui(self):
        with patch.dict(delivery.os.environ, self.env, clear=True):
            delivery.main('ui')

    def reject_ui(self):
        with self.assertRaises((ValueError, OSError)):
            self.export_ui()
        self.assertFalse(self.output.exists())

    def test_ui_exports_only_bound_numbers_and_digests(self):
        groups = self.capture_groups()
        self.export_ui()
        result = json.loads(self.output.read_text('utf-8'))
        packages = self.manifest['files']
        self.assertEqual(result, dict(groups, runId=987, attempt=4, headSha='a' * 40, artifactId=54,
                                      artifactSha256=self.env['PACKAGE_DIGEST'], packages={
                                          'setup': packages['Yomori-1.2.3-dev.4-setup.exe'],
                                          'portable': packages['Yomori-winui3-1.2.3-dev.4-x64.zip']}))
        for group in groups:
            self.assertEqual(len({page['sha256'] for page in result[group].values()}), 8)
            self.assertEqual(len(list((self.scratch / group).glob('*.png'))), 8)

    def test_ui_rechecks_candidate_after_capture(self):
        self.capture_groups()
        source = self.runner / 'original-delivery.json'
        for field, value in dict(runId=986, attempt=3, headSha='b' * 40, version='1.2.3', artifactId=55,
                                 artifactSha256='0' * 64, unexpected='raw').items():
            with self.subTest(field=field):
                source.write_text(json.dumps(dict(self.manifest, **{field: value})), encoding='utf-8')
                self.reject_ui()
        source.write_text(json.dumps(self.manifest), encoding='utf-8')
        for name in (*self.files, 'app-package.zip', 'verified.json'):
            with self.subTest(file=name):
                path = self.path / name
                original = path.read_bytes()
                path.write_bytes(b'x' * len(original))
                self.reject_ui()
                path.write_bytes(original)

    def test_ui_requires_each_manifest_and_its_own_pngs(self):
        for group, pages in self.capture_groups().items():
            folder = self.scratch / group
            for name in ('manifest.json', 'home.png'):
                with self.subTest(group=group, missing=name):
                    path = folder / name
                    original = path.read_bytes()
                    path.unlink()
                    self.reject_ui()
                    path.write_bytes(original)
            extra = folder / 'extra.png'
            extra.write_bytes(b'raw')
            self.reject_ui()
            extra.unlink()
            manifest = folder / 'manifest.json'
            for changes in ({'width': 321}, {'height': 241}, {'sha256': '0' * 64}, {'path': 'raw'}, {'frames': 2}):
                with self.subTest(group=group, changes=changes):
                    bad = dict(pages, home=dict(pages['home'], **changes))
                    manifest.write_text(json.dumps(bad), encoding='ascii')
                    self.reject_ui()
            original = json.dumps(pages)
            manifest.write_text('{"home":{},' + original[1:], encoding='ascii')
            self.reject_ui()
            manifest.write_text(original, encoding='ascii')

    def test_ui_rejects_invalid_or_recompressed_duplicate_pixels_even_with_matching_hash(self):
        pages = self.capture_groups()['ui-running']
        folder = self.scratch / 'ui-running'
        path = folder / 'home.png'
        original = path.read_bytes()
        other = (folder / 'board.png').read_bytes()
        rows = zlib.decompress(other[41:-16])

        def png(payload):
            data = b'IDAT' + payload
            return original[:33] + struct.pack('>I', len(payload)) + data + struct.pack('>I', zlib.crc32(data)) + original[-12:]

        for reason, image in {
            'not PNG': b'raw', 'truncated': original[:-1], 'trailing': original + b'extra',
            'bad CRC': original[:-1] + b'x', 'compression': png(b'bad'), 'partial': png(zlib.compress(rows)[:-1]),
            'extra data': png(zlib.compress(rows) + b'x'), 'too long': png(zlib.compress(rows + b'x')),
            'wrong filter': png(zlib.compress(b'x' + rows[1:])), 'blank': png(zlib.compress(bytes(len(rows)))),
            'duplicate': other, 'same pixels': png(zlib.compress(rows, 9)),
        }.items():
            with self.subTest(reason=reason):
                path.write_bytes(image)
                pages['home']['sha256'] = delivery.digest(path)
                if reason == 'same pixels':
                    self.assertNotEqual(pages['home']['sha256'], pages['board']['sha256'])
                (folder / 'manifest.json').write_text(json.dumps(pages), encoding='ascii')
                self.reject_ui()

    def test_ui_rejects_replaying_whole_capture_but_allows_unchanged_pages(self):
        groups = self.capture_groups()
        idle, running = self.scratch / 'ui-evidence', self.scratch / 'ui-running'
        home = (running / 'home.png').read_bytes()
        shutil.copytree(idle, running, dirs_exist_ok=True)
        pages = groups['ui-evidence']
        pages['home']['frames'] += 1
        (running / 'manifest.json').write_text(json.dumps(pages), encoding='ascii')
        self.reject_ui()
        (running / 'home.png').write_bytes(home)
        pages['home'] = groups['ui-running']['home']
        (running / 'manifest.json').write_text(json.dumps(pages), encoding='ascii')
        self.export_ui()
        self.assertTrue(self.output.is_file())

    def test_ui_driver_keeps_exact_exit_and_only_fixed_location(self):
        driver = Path(ui.__file__).resolve()
        line = ui.capture_pages.__code__.co_firstlineno
        trace = ('Traceback (most recent call last):\r\n'
                 f'  File "{driver}", line 1, in exercise\r\n'
                 f'  File "{driver}", line {line}, in capture_pages\r\n'
                 '    raw code\r\n  File "untrusted.py", line 5, in unauthorized\r\n'
                 'ValueError: raw receipt\r\n::error::untrusted\r\n').encode()
        for code, stderr, expected in ((0, trace, ''), (2, b'raw', 'Original UI failed stage=driver exit=2\n'),
                                       (37, trace, f'Original UI failed stage=capture script=ui line={line} exit=37\n')):
            result = subprocess.CompletedProcess([], code, stdout=b'raw output', stderr=stderr)
            out, err = io.StringIO(), io.StringIO()
            with self.subTest(code=code), patch.object(subprocess, 'run', return_value=result) as launch, \
                    redirect_stdout(out), redirect_stderr(err):
                if code:
                    with self.assertRaises(SystemExit) as caught:
                        delivery.main('run', 'check_workspace_ui.py')
                    self.assertEqual(caught.exception.code, code)
                else:
                    delivery.main('run', 'check_workspace_ui.py')
                launch.assert_called_once_with([delivery.sys.executable, '-X', 'utf8', '-B', str(driver)],
                                               stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
                self.assertEqual((out.getvalue(), err.getvalue()), (expected, ''))

    def test_ui_driver_locates_real_encoder_failure_without_echoing_its_message(self):
        try:
            ui.encode_page(320, 240, bytes(320 * 240 * 4))
        except AssertionError as error:
            line = traceback.extract_tb(error.__traceback__)[-1].lineno
            location = delivery.ui_failure_location(traceback.format_exc().encode())
            self.assertEqual(location, f'stage=encoding script=ui line={line}')
        else:
            self.fail('flat page accepted')

    def test_ui_driver_rejects_untrusted_commands_and_trace_text(self):
        with patch.object(subprocess, 'run') as launch:
            for args in ((), ('other.py',), ('../check_workspace_ui.py',), ('check_workspace_ui.py', 'extra')):
                with self.assertRaises(ValueError):
                    delivery.main('run', *args)
            launch.assert_not_called()
        header = 'Traceback (most recent call last):\n'
        frame = f'  File "{delivery.UI_DRIVER}", line 12, in frame'
        alternate = frame.replace(str(delivery.UI_DRIVER), delivery.UI_DRIVER.as_posix())
        self.assertEqual(delivery.ui_failure_location((header + alternate).encode()), 'stage=capture script=ui line=12')
        for text in (frame, header + frame.replace('line 12', 'line 99999'), header + frame + ' raw',
                     header + frame.replace(str(delivery.UI_DRIVER), 'elsewhere/check_workspace_ui.py'),
                     header + 'AssertionError: x\n' + frame, header + '::error::raw'):
            self.assertEqual(delivery.ui_failure_location(text.encode() + b'\n\xff'), 'stage=driver')
        rollback = delivery.UI_DRIVER.with_name('check_workspace_rollback.py')
        known = header + f'  File "{rollback}", line 12, in untrusted_name'
        self.assertEqual(delivery.ui_failure_location(known.encode()), 'stage=driver script=rollback line=12')


class Deployment(unittest.TestCase):
    def test_only_argument_free_shortcuts_and_finish(self):
        self.assertIn('#define MyAppExe "Yomori.exe"', INSTALLER)
        icons = INSTALLER.split('\n[Icons]\n', 1)[1].split('\n[Run]\n', 1)[0]
        entries = [line for line in icons.splitlines() if line.startswith('Name:') and '{uninstallexe}' not in line]
        self.assertEqual(len(entries), 2)
        run = INSTALLER.split('\n[Run]\n', 1)[1].split('\n[', 1)[0]
        launches = [line for line in run.splitlines() if line.startswith('Filename:')]
        self.assertEqual(len(launches), 1)
        for line in entries + launches:
            self.assertIn(r'Filename: "{app}\{#MyAppExe}"', line)
            self.assertNotIn('Parameters:', line)
        self.assertIn('postinstall runascurrentuser skipifsilent', launches[0])
        self.assertIn('RestartApplications=no', INSTALLER)

    def test_upgrade_boundaries(self):
        prepare = INSTALLER.split('function PrepareToInstall(', 1)[1].split('procedure ApplyInstallMcp', 1)[0]
        steps = INSTALLER.split('procedure CurStepChanged(', 1)[1].split('procedure KillAgentImage', 1)[0]
        before, after = steps.split('if CurStep = ssPostInstall then')
        for section, guard in ((prepare, 'StopDeployedAgents()'), (before, 'AgentCopiesAvailable()')):
            self.assertLess(section.index('HostCanBeReplaced('), section.index(guard))
            self.assertLess(section.index('PreviousInstallStopped('), section.index(guard))
        self.assertLess(after.index('DesktopPayloadsMatch('), after.index('DeploySessionAgent()'))
        stop = INSTALLER.split('function StopDeployedAgents()', 1)[1].split('function PrepareToInstall', 1)[0]
        for token in ('$p.Handle', '$p.MainModule.FileName', '$images -inotcontains $image',
                      '$p.Kill()', '$p.WaitForExit(5000)', 'if Code <> 0 then Exit;', 'Result := AgentCopiesAvailable()'):
            self.assertIn(token, stop)
        self.assertLess(stop.index('$p.Handle'), stop.index('$p.MainModule.FileName'))
        self.assertLess(stop.index('$images -inotcontains'), stop.index('$p.Kill()'))
        self.assertNotRegex(stop, r'(?i)taskkill|Stop-Process|--deploy-agent')
        for slot in ('agent', 'agent_b'):
            for name in ('Yomori.Agent.exe', 'Yomori.exe'):
                self.assertIn(f"WorkspaceFileAvailable(Root, '{slot}\\{name}')", INSTALLER)

    @unittest.skipUnless(shutil.which('pwsh'), 'requires PowerShell 7')
    def test_powershell_guards_and_parse_only_installer_command(self):
        # Parse the installer command without invoking it. Exercise only the three pure guards.
        raw = INSTALLER.split('function StopDeployedAgents()', 1)[1].split('Command :=', 1)[1].split('if not RunMaintenanceCommand', 1)[0]
        command = ''.join(s.replace("''", "'") for s in re.findall(r"'((?:''|[^'])*)'", raw))
        script = r"""
$ErrorActionPreference = 'Stop'
$e = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Resolve-Path 'winui3/tools/verify_modular_artifacts.ps1'), [ref]$null, [ref]$e)
if ($e) { throw 'invalid artifact script' }
$null = [Management.Automation.Language.Parser]::ParseInput([Console]::In.ReadToEnd(), [ref]$null, [ref]$e)
if ($e) { throw 'invalid installer command' }
foreach ($fn in $ast.FindAll({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst]}, $true)) {
  if ($fn.Name -in 'Assert-DesktopFiles','Assert-DesktopTypes','Assert-ProductVersion') {
    . ([scriptblock]::Create($fn.Extent.Text))
  }
}
function Expect-Rejected([scriptblock] $run) {
  try { & $run } catch { return }
  throw 'accepted invalid fixture'
}
$files = 'Yomori.exe','Yomori.dll','server/Yomori.Host.exe','client/Yomori.Control.exe'
Assert-DesktopFiles $files
Assert-DesktopTypes @('Yomori.MainWindow')
$sha = 'a' * 40
Assert-ProductVersion "1.0.0+$sha" '1.0.0' $sha
Expect-Rejected { Assert-ProductVersion "1.0.0+$sha" '1.0.0' ('b' * 40) }
Expect-Rejected { Assert-DesktopTypes @('Yomori.Other') }
Expect-Rejected { Assert-DesktopTypes @('Yomori.MainWindow', 'Yomori.Views.WorkspaceWindow') }
Expect-Rejected { Assert-DesktopFiles $files[1..3] }
foreach ($extra in 'other/Yomori.exe','Views/WorkspaceWindow.xbf','HostProgramFixture.exe','test/HostWorker.exe') {
  Expect-Rejected { Assert-DesktopFiles ($files + $extra) }
}
"""
        result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', script], cwd=ROOT,
                                text=True, input=command, capture_output=True, timeout=20)
        self.assertEqual(result.returncode, 0, result.stderr[:300])

    def test_workflow_guards(self):
        build, split, package, ci = [(WORKFLOWS / f'{name}.yml').read_text('utf-8')
                                     for name in ('build', 'verify-host-split', 'verify-host-package', 'ci')]
        for workflow in (split, package):
            self.assertIn("branches: ['codex/host-split-*']", workflow)
            self.assertNotIn('contents: write', workflow)
        self.assertIn("'winui3/tests/**'", package)
        self.assertIn('test_original_*.py', ci)
        self.assertIn('test_original_*.py', split)
        self.assertIn('test_original_delivery.py', build)
        package_job = build.split('\n  package:', 1)[1]
        before_payloads = package_job[:package_job.index('./winui3/tests/verify_skydive_payloads.ps1')]
        self.assertIn("dotnet-version: '8.0.x'", before_payloads)
        self.assertIn('/DVerifyOriginalDesktop=1', build)
        self.assertEqual(build.count('-HeadSha $env:GITHUB_SHA'), 2)
        self.assertIn('busy-registered-host', build)
        self.assertIn('check_original_delivery.py record', build)
        self.assertIn('steps.upload.outputs.artifact-digest', build)
        self.assertLess(package.index('check_original_delivery.py verify'), package.index('check_workspace_rollback.py verify'))
        self.assertIn('rollback=blocked', package)
        report = package.split('\n  rollback:', 1)[1]
        job, steps = report.split('\n    steps:', 1)
        self.assertIn('needs: [desktop, candidate]', job)
        self.assertIn("if: ${{ !cancelled() && needs.desktop.result == 'success' }}", job)
        self.assertIn('if: ${{ !cancelled() }}', steps)
        self.assertIn('check_original_delivery.py report', report)
        self.assertIn('path: ${{ runner.temp }}/original-rollback.json', report)
        self.assertIn("$code -eq 2 -and $record.role -cne 'previous'", package)
        self.assertLess(package.index('check_workspace_ui.py'), package.index('check_original_delivery.py ui'))
        self.assertIn('path: ${{ runner.temp }}/original-ui.json', package)
        self.assertNotIn('*.png', package)
        self.assertNotIn('HostProgramFixture', build)
        self.assertIn('HostProgramFixture/HostProgramFixture.csproj', split)

    def test_ui_step_binds_candidate_and_uploads_only_the_report(self):
        package = (WORKFLOWS / 'verify-host-package.yml').read_text('utf-8')
        candidate = package.split('\n  candidate:', 1)[1].split('\n  rollback:', 1)[0]
        steps = candidate.split('\n      - ')
        index, = [i for i, step in enumerate(steps) if 'check_original_delivery.py ui' in step]
        capture, upload = steps[index:index + 2]
        self.assertIn('PACKAGE_VERSION: ${{ needs.desktop.outputs.version }}', capture)
        self.assertIn('PACKAGE_ID: ${{ needs.desktop.outputs.artifact_id }}', capture)
        self.assertNotIn('GH_TOKEN', capture)
        self.assertIn('check_original_delivery.py run check_workspace_ui.py', capture)
        self.assertNotIn('*> $null', capture)
        self.assertNotIn('winui3/tests/check_workspace_ui.py', capture)
        self.assertLess(capture.index('check_workspace_ui.py'), capture.index('check_original_delivery.py ui'))
        self.assertEqual(capture.count('if ($LASTEXITCODE) { exit $LASTEXITCODE }'), 2)
        self.assertTrue(upload.startswith('uses: actions/upload-artifact@'))
        self.assertEqual(candidate.count('uses: actions/upload-artifact@'), 4)
        for offset, (name, module) in enumerate((('ui', None), ('plan', 'OriginalPlanUiChecks'),
                                                ('phases', 'OriginalPhaseUiChecks'), ('undo', 'OriginalUndoJourneyChecks'))):
            verify, upload = steps[index + offset * 2:index + offset * 2 + 2]
            if module:
                self.assertIn('PACKAGE_VERSION: ${{ needs.desktop.outputs.version }}', verify)
                self.assertIn('PACKAGE_ID: ${{ needs.desktop.outputs.artifact_id }}', verify)
                self.assertIn(f'run: python -X utf8 -B winui3/tests/{module}/evidence.py', verify)
            for step in (verify, upload):
                self.assertNotIn('continue-on-error:', step)
                self.assertNotIn('if:', step)
                self.assertNotIn('GH_TOKEN', step)
            self.assertEqual([line.strip() for line in upload.splitlines() if line.strip()], [
                'uses: actions/upload-artifact@v4', 'with:',
                'name: original-' + name + '-${{ github.run_id }}-${{ github.run_attempt }}-${{ github.sha }}',
                'path: ${{ runner.temp }}/original-' + name + '.json',
                'retention-days: 14', 'if-no-files-found: error'])


if __name__ == '__main__':
    unittest.main()
