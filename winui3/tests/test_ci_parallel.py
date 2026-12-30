"""Non-compiling tests of the build barrier and failure propagation."""
from __future__ import annotations

import contextlib
import io
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'winui3/tools'))
import ci_parallel as ci


class ParallelTests(unittest.TestCase):
    def run_build(self, worker):
        with tempfile.TemporaryDirectory() as tmp:
            summary = Path(tmp) / 'summary.md'
            with patch.dict(os.environ, {'GITHUB_STEP_SUMMARY': str(summary)}), \
                    patch.object(ci, 'run_lane', side_effect=worker), \
                    contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                code = ci.main()
            return code, summary.read_text(encoding='utf-8')

    def test_three_lanes_actually_overlap(self):
        self.assertEqual(set(ci.LANES), {'host', 'agent', 'checks'})
        barrier = threading.Barrier(3, timeout=5)

        def worker(lane):
            barrier.wait()
            return 0, 1.25

        code, report = self.run_build(worker)
        self.assertEqual(code, 0)
        self.assertIn('Wall time', report)
        for lane in ci.LANES:
            self.assertEqual(report.count(f'| {lane} |'), 1)

    def test_any_failure_blocks_packaging_and_all_lanes_join(self):
        for bad in ci.LANES:
            with self.subTest(lane=bad):
                code, report = self.run_build(lambda lane: (17 if bad == lane else 0, 3.0))
                self.assertNotEqual(code, 0)
                self.assertIn(f'| {bad} | 3.0 | 17 |', report)
                for lane in ci.LANES:
                    self.assertIn(f'| {lane} |', report)

    def test_no_shell_is_not_success(self):
        def worker(lane):
            if lane == 'checks':
                raise FileNotFoundError('pwsh')
            return 0, 2.0

        code, report = self.run_build(worker)
        self.assertNotEqual(code, 0)
        self.assertRegex(report, r'\| checks \| [0-9.]+ \| 1 \|')

    def test_child_process_status_is_not_swallowed(self):
        with patch.object(ci.subprocess, 'Popen') as popen, contextlib.redirect_stdout(io.StringIO()) as log:
            child = popen.return_value.__enter__.return_value
            child.stdout = ['diagnostic\n']
            child.wait.return_value = 42
            self.assertEqual(ci.run_lane('agent')[0], 42)
            self.assertIn('[agent] diagnostic', log.getvalue())
            argv = popen.call_args.args[0]
            self.assertEqual(argv[-2:], ['-File', str(ROOT / 'winui3/tools/ci_agent.ps1')])
            self.assertEqual(popen.call_args.kwargs['cwd'], ROOT)

    def test_real_child_exit_codes(self):
        # Use Python stubs instead of ever running the actual build scripts locally.
        start = ci.subprocess.Popen
        for bad in (None, *ci.LANES):
            def launch(argv, **kwargs):
                lane = Path(argv[-1]).stem.removeprefix('ci_')
                stub = 'import sys; print(sys.argv[1]); sys.exit(int(sys.argv[2]))'
                return start([sys.executable, '-c', stub, lane, '9' if lane == bad else '0'], **kwargs)

            with self.subTest(lane=bad), patch.object(ci.subprocess, 'Popen', side_effect=launch), \
                    patch.dict(os.environ, {'GITHUB_STEP_SUMMARY': ''}), \
                    contextlib.redirect_stdout(io.StringIO()) as log:
                self.assertEqual(ci.main(), int(bad is not None))
                for lane in ci.LANES:
                    self.assertIn(f'[{lane}] {lane}', log.getvalue())

    def test_inputs_are_available_before_consumers(self):
        build = (ROOT / '.github/workflows/build.yml').read_text(encoding='utf-8')
        before, after = build.split('python winui3/tools/ci_parallel.py')
        self.assertIn('task-log-model-preview-20261213', before)
        checks = (ROOT / 'winui3/tools/ci_checks.ps1').read_text(encoding='utf-8')
        self.assertLess(checks.index('$env:YOMORI_TASK_LOG_PACKAGE_TEST_DIR ='), checks.index('dotnet run'))
        self.assertLess(checks.index('Move-Item -LiteralPath'), checks.index('dotnet run'))
        self.assertIn('task-log-model-preview-20261213', checks)
        agent = (ROOT / 'winui3/tools/ci_agent.ps1').read_text(encoding='utf-8')
        for suite in ('stall::tests', 'proc::stall_job::tests'):
            self.assertIn(suite, agent)
        self.assertLess(after.index('conditional_queue_wire_smoke.py'), after.index('id: pack'))
        self.assertIn('yomori-stall-evidence.json\') --stall', after)

    def test_skydive_payloads_and_probe_match_the_build(self):
        build = (ROOT / '.github/workflows/build.yml').read_text(encoding='utf-8')
        before, after = build.split('python winui3/tools/ci_parallel.py')
        project = (ROOT / 'winui3/src/Yomori.App/Yomori.App.csproj').read_text(encoding='utf-8-sig')
        probe = (ROOT / 'winui3/agent-rs/src/sky_probe.rs').read_text(encoding='utf-8')
        self.assertIn('option_env!("YOMORI_SKY_TARGET_SHA256")', probe)
        self.assertIn('YOMORI_SKY_TARGET_SHA256=$sha', before)
        self.assertIn('verify_skydive_payloads.ps1', before)
        self.assertIn("$target = 'x86_64-pc-windows-msvc'", before)
        self.assertEqual(before.count('--target $target --manifest-path $manifest'), 2)
        self.assertIn('PortableExecutable.Machine]::Amd64', before)
        self.assertIn('$env:YOMORI_SKY_PEER_PATH', after)
        for test in ('sky_frame_requires_current_epoch_and_exact_observation', 'paired_probe_hash_and_pipe'):
            self.assertIn(f'fn {test}()', probe)
            self.assertIn(f'sky_probe::{test} ' + r'\.\.\. ok$', after)
        self.assertIn('2 passed; 0 failed; 0 ignored;', after)
        for kind in ('NATIVE', 'PEER'):
            var = 'YOMORI_SKY_' + kind + '_SHA256'
            self.assertIn(var + '=', before)
            self.assertIn(f'$({var})', project)
            self.assertLess(after.index('$env:' + var), after.index('name: app-package'))
        gate = after.index("(Get-FileHash -LiteralPath 'sky-target/WindowInputProbe.exe' -Algorithm SHA256).Hash -ne $env:YOMORI_SKY_TARGET_SHA256")
        self.assertLess(gate, after.index('name: app-package'))
        self.assertLess(gate, after.index('name: window-input-probe'))
        self.assertIn('path: sky-target/WindowInputProbe.exe', after)

    def test_workflow_barrier_precedes_all_distributables(self):
        workflow = (ROOT / '.github/workflows/build.yml').read_text(encoding='utf-8')
        build = workflow.split('\n  package:\n', 1)[1]
        self.assertEqual(build.count('python winui3/tools/ci_parallel.py'), 1)
        before, after = build.split('python winui3/tools/ci_parallel.py')
        self.assertLess(before.index('还原 NuGet 缓存'), before.index('dotnet run --project'))
        self.assertIn('YOMORI_BUILD_VERSION: ${{ steps.ver.outputs.version }}', before)
        self.assertIn('YOMORI_SELF_CONTAINED: ${{ toJSON(inputs.self_contained) }}', before)
        self.assertNotIn('continue-on-error:', before.split('id: parallel_build')[-1])
        self.assertIn('if ($LASTEXITCODE -ne 0) { throw', after.split('\n      - ', 1)[0])
        upload = '          name: app-package'
        self.assertEqual(build.splitlines().count(upload), 1)
        self.assertIn(upload, after.splitlines())
        for gate in ('verify_native_symbols.py', 'winui3/tools/package_release.py', '--expect-admin',
                     "Install-AndVerify 'overwrite'", '-VerifyZip'):
            self.assertLess(after.index(gate), after.index(upload))
        for lane in ci.LANES:
            self.assertTrue((ROOT / f'winui3/tools/ci_{lane}.ps1').is_file())


if __name__ == '__main__':
    unittest.main()
