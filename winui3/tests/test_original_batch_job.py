"""Offline contracts for the independent original-batches workflow job."""

import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from textwrap import dedent
import unittest

from check_original_batch_recovery import EVIDENCE_COUNTS, EVIDENCE_FLAGS, LIVE_BUDGET_SECONDS


ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = (ROOT / '.github/workflows/verify-host-split.yml').read_text('utf-8-sig')
LIVE = '原版百批次恢复、分页、重接防重发和结算判据'


def job(name):
    start = f'\n  {name}:\n'
    if WORKFLOW.count(start) != 1:
        raise AssertionError(f'Expected one {name} job')
    return re.split(r'(?m)^  [\w-]+:', WORKFLOW.split(start)[1], maxsplit=1)[0]


class OriginalBatchJobTests(unittest.TestCase):
    def test_independent_same_commit_and_full_backend_preflight(self):
        batch, backend = job('original-batches'), job('backend')
        self.assertLess(WORKFLOW.index('\n  original-batches:'), WORKFLOW.index('\n  backend:'))
        self.assertNotRegex(batch, r'(?m)^    (?:name|needs|if):|continue-on-error:|download-artifact')
        self.assertNotRegex(backend, r'(?m)original-batch|original_batch|^    needs:')
        self.assertIn('check_backend.py', backend)
        self.assertIn('runs-on: windows-latest', batch)
        self.assertNotRegex(batch, r'cargo build|ci-agent|check_backend\.py|host-soak|Yomori\.App')
        checkout, dotnet, python, build, offline, live, upload = batch.split('      - ')[1:]
        self.assertIn('actions/checkout@', checkout)
        self.assertIn('ref: ${{ github.sha }}', checkout)
        self.assertIn('persist-credentials: false', checkout)
        self.assertIn('actions/setup-dotnet@', dotnet)
        self.assertIn('actions/setup-python@', python)
        self.assertIn('"sha=$env:GITHUB_SHA run=$env:GITHUB_RUN_ID attempt=$env:GITHUB_RUN_ATTEMPT" '
                      '| Set-Content "$out/source.txt"', build)
        self.assertIn('test_modular_host_delivery.py --backend $out', backend)
        position = -1
        for token in ('if ((git rev-parse HEAD) -cne $env:GITHUB_SHA) { throw', '$out/source.txt',
                      'Yomori.Host.csproj', '"$out/server"', 'Yomori.Control.csproj', '"$out/client"',
                      'test_modular_host_delivery.py --backend $out', 'HostWorker.csproj',
                      'HostProgramFixture.csproj', '-p:HostWorkerDir=$env:RUNNER_TEMP/worker'):
            position = build.index(token, position + 1)
        self.assertEqual(build.count('if ($LASTEXITCODE'), 5)
        self.assertIn('test_original_batch_recovery.py', offline)
        self.assertIn('if ($offlineExit) { throw', offline)
        self.assertTrue(live.startswith('name: ' + LIVE + '\n'))
        self.assertIn('check_original_batch_recovery.py', live)
        self.assertIn('"$out" "$env:RUNNER_TEMP/worker"', live)
        self.assertIn('--program-fixture "$env:RUNNER_TEMP/program-fixture/HostProgramFixture.exe"', live)
        self.assertIn('--evidence "$evidence"', live)
        self.assertIn('if ($LASTEXITCODE) { throw', live)
        self.assertIn('actions/upload-artifact@', upload)

    def test_reserves_setup_and_diagnostics_outside_driver_budget(self):
        batch = job('original-batches')
        job_limit = int(re.search(r'(?m)^    timeout-minutes: (\d+)$', batch)[1])
        step_limits = [int(m) for m in re.findall(r'(?m)^        timeout-minutes: (\d+)$', batch)]
        self.assertEqual(len(step_limits), 4)
        self.assertGreaterEqual(step_limits[2] * 60, LIVE_BUDGET_SECONDS + 120)
        self.assertGreaterEqual(job_limit - sum(step_limits), 3)

    def test_failure_upload_is_limited_to_diagnostics_and_source(self):
        batch = job('original-batches')
        self.assertEqual(batch.count("$out = Join-Path $env:RUNNER_TEMP 'original-batches'"), 3)
        self.assertEqual(batch.count("$evidenceDir = Join-Path $out 'original-batch-recovery'"), 2)
        self.assertIn("$evidence = Join-Path $evidenceDir 'evidence.json'", batch)
        for log in ('offline.log', 'live.log'):
            self.assertIn(f"Tee-Object -FilePath (Join-Path $evidenceDir '{log}')", batch)
        upload = batch.rsplit('      - ', 1)[1]
        self.assertIn('if: ${{ !cancelled() }}', upload)
        self.assertIn('name: original-batches-${{ github.run_id }}-${{ github.run_attempt }}-${{ github.sha }}', upload)
        self.assertIn('if-no-files-found: error', upload)
        paths = upload.split('path: |\n')[1].split('          if-no-files-found:')[0]
        expected = ['source.txt', 'original-batch-recovery/offline.log',
                    'original-batch-recovery/live.log', 'original-batch-recovery/evidence.json']
        self.assertEqual(dedent(paths).splitlines(), ['${{ runner.temp }}/original-batches/' + p for p in expected])

    def test_actual_powershell_guard_rejects_missing_malformed_and_coerced_evidence(self):
        # Exercise only the file reader and typed assertions, never the build or driver.
        step = job('original-batches').split('      - name: ' + LIVE + '\n')[1].split('      - ')[0]
        guard = dedent(step[step.index('          if (!(Test-Path -LiteralPath $evidence '):])
        self.assertNotRegex(guard, r'(?i)\b(?:dotnet|python|cargo|start-process)\b|\.exe')
        valid = {**EVIDENCE_COUNTS, **dict.fromkeys(EVIDENCE_FLAGS, True), 'settlementState': 'completed'}
        raw = json.dumps(valid)
        cases = [raw, None, '', '  ', '{', '[]', raw[:-1] + ', "schema": 1}',
                 json.dumps({**valid, 'extra': 1}), json.dumps({**valid, 'settlementState': 'Completed'})]
        for key, value in valid.items():
            cases.append(json.dumps({k: v for k, v in valid.items() if k != key}))
            if type(value) in (bool, int):
                for wrong in ([False, 1, 'true'] if type(value) is bool else [value + 1, str(value), float(value)]):
                    cases.append(json.dumps({**valid, key: wrong}))
        script = "$ErrorActionPreference = 'Stop'\nfunction Test-Record($evidence) {\n" + guard + "\n}\n" + r"""
foreach ($path in ([Console]::In.ReadToEnd() | ConvertFrom-Json)) {
  try { Test-Record $path } catch { 'rejected'; continue }
  'accepted'
}
"""
        with TemporaryDirectory() as folder:
            files = [Path(folder) / f'{i}.json' for i in range(len(cases))]
            for path, content in zip(files, cases):
                if content is not None:
                    path.write_text(content, encoding='ascii')
            result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', script],
                                    input=json.dumps(list(map(str, files))), encoding='utf-8',
                                    capture_output=True, timeout=20)
        self.assertEqual(result.returncode, 0, result.stderr[:300])
        self.assertEqual(result.stdout.splitlines(), ['accepted'] + ['rejected'] * (len(cases) - 1))


if __name__ == '__main__':
    unittest.main()
