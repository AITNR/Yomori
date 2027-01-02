"""Offline checks for the hosted original-contracts job. Never build or run a product."""
import contextlib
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

import check_original_contracts as contracts


SHA = "a" * 40
IDENTITY = dict(headSha=SHA, runId=42, attempt=2)
MODULAR = "...\n----------------------------------------------------------------------\nRan 3 tests in 0.012s\n\nOK\n"
CALENDAR = "PASS first\nPASS second\n全部通过：2 项回归检查\n"
RUNNER = "PASS calendar V2 MCP task isolation and backup/restore\n"
GOLDEN = """
running 4 tests
test slug_matches_controller_normalization ... ok
test malformed_frames_are_rejected ... ok
test golden_samples_roundtrip_byte_for_byte ... ok
test auth_vectors_match_c_sharp ... ok

test result: ok. 4 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

"""
WORKFLOW = contracts.ROOT / ".github/workflows/verify-host-split.yml"


class ContractJobTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.report = Path(temp.name) / "original-contracts.json"
        self.env = dict(GITHUB_ACTIONS="true", RUNNER_ENVIRONMENT="github-hosted", GITHUB_JOB="original-contracts",
                        GITHUB_EVENT_NAME="push", GITHUB_REF="refs/heads/codex/host-split-demo",
                        GITHUB_RUN_ID="42", GITHUB_RUN_ATTEMPT="2", GITHUB_SHA=SHA, RUNNER_TEMP=temp.name)

    def simulate(self, *, change=None, exit_at=None):
        outputs = [SHA, MODULAR, CALENDAR, RUNNER, GOLDEN, SHA]
        if change:
            outputs[change[0]] = change[1]
        calls = []

        def child(args, **kwargs):
            self.assertEqual(kwargs["cwd"], contracts.ROOT)
            i = len(calls)
            calls.append(args)
            return subprocess.CompletedProcess(args, 7 if i == exit_at else 0,
                                              "" if i == 1 else outputs[i], outputs[i] if i == 1 else "")

        with patch.dict(os.environ, self.env, clear=True), patch.object(contracts.subprocess, "run", child), \
                contextlib.redirect_stdout(io.StringIO()):
            contracts.main()
        return calls

    def test_same_head_commands_and_report_match_the_real_test_entry_points(self):
        calls = self.simulate()
        head = ("git", "rev-parse", "HEAD")
        self.assertEqual(calls, [
            head,
            (sys.executable, "-X", "utf8", "-B", "-m", "unittest", "discover", "-s", "winui3/tests", "-p", "test_modular_*.py"),
            ("dotnet", "run", "--project", "winui3/tests/CalendarV2Checks/CalendarV2Checks.csproj", "--configuration", "Release"),
            ("dotnet", "run", "--project", "winui3/tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj", "--configuration", "Release", "--", "--calendar-v2"),
            ("cargo", "test", "--locked", "--manifest-path", "winui3/agent-rs/Cargo.toml", "--test", "golden", "--", "--format", "pretty", "--color", "never"),
            head,
        ])
        source = (contracts.ROOT / "winui3/agent-rs/tests/golden.rs").read_text("utf-8")
        names = sorted(re.findall(r"#\[test\]\s+fn (\w+)\(", source))
        self.assertEqual(len(names), 4)
        runner = (contracts.ROOT / "winui3/tests/RunnerMemoryChecks/Program.cs").read_text("utf-8")
        self.assertIn(f'Console.WriteLine("{RUNNER.strip()}");', runner)
        self.assertEqual(json.loads(self.report.read_text("utf-8")), dict(
            IDENTITY, schema=1, modularTests=3, calendarAssertions=2, runner=RUNNER.strip(), goldenTests=names))

    def test_outside_hosted_branch_push_no_process_is_started(self):
        for key, value in (('GITHUB_ACTIONS', 'false'), ('RUNNER_ENVIRONMENT', 'self-hosted'),
                           ('GITHUB_JOB', 'backend'), ('GITHUB_EVENT_NAME', 'pull_request'),
                           ('GITHUB_REF', 'refs/heads/main'), ('GITHUB_SHA', 'abc')):
            with self.subTest(key=key), patch.dict(os.environ, {**self.env, key: value}, clear=True), \
                    patch.object(contracts.subprocess, 'run') as child:
                with self.assertRaises(ValueError):
                    contracts.main()
                child.assert_not_called()

    def test_exit_codes_override_success_markers_and_head_must_stay_fixed(self):
        for i in range(6):
            with self.subTest(exit_at=i), self.assertRaisesRegex(ValueError, "exit 7"):
                self.simulate(exit_at=i)
            self.assertFalse(self.report.exists())
        for i in (0, 5):
            with self.subTest(head_at=i), self.assertRaises(ValueError):
                self.simulate(change=(i, "b" * 40))
            self.assertFalse(self.report.exists())

    def test_empty_partial_and_wrong_results_never_publish(self):
        cases = {
            1: ("", "Ran 0 tests in 0.000s\n\nOK\n", MODULAR.replace("OK", "OK (skipped=1)"), "OK\n",
                MODULAR.replace("...", ".."), MODULAR.replace("...", "")),
            2: ("", "全部通过：0 项回归检查\n", "PASS first\n", CALENDAR.replace("2 项", "3 项"), CALENDAR * 2),
            3: ("", "PASS other runner tests\n", "prefix " + RUNNER, RUNNER * 2, RUNNER.strip() + " extra\n"),
            4: ("", GOLDEN.replace("running 4", "running 0"), GOLDEN.replace("4 passed", "0 passed"),
                GOLDEN.replace("0 filtered", "1 filtered"), GOLDEN.replace("0 ignored", "1 ignored"),
                GOLDEN.replace("auth_vectors_match_c_sharp", "slug_matches_controller_normalization"),
                GOLDEN.replace("auth_vectors_match_c_sharp", "unrelated_case"),
                GOLDEN.replace(" ... ok", " ... FAILED", 1), GOLDEN + "test extra ... ok\n"),
        }
        for i, outputs in cases.items():
            for j, output in enumerate(outputs):
                with self.subTest(child=i, case=j), self.assertRaises(ValueError):
                    self.simulate(change=(i, output))
                self.assertFalse(self.report.exists())

    def test_report_rejects_substitution_and_malformed_counts(self):
        self.simulate()
        data = json.loads(self.report.read_text("utf-8"))
        for update in (dict(schema=True), dict(runId=41), dict(attempt=1), dict(headSha="b" * 40),
                       dict(modularTests=False), dict(calendarAssertions=0), dict(calendarAssertions=2.0),
                       dict(runner="PASS"), dict(goldenTests=data["goldenTests"][:-1]), dict(extra=1)):
            with self.subTest(field=list(update)), self.assertRaises(ValueError):
                contracts.validate_evidence({**data, **update}, IDENTITY)


class ContractWiringTests(unittest.TestCase):
    def test_unconditional_job_and_plan_label_guard(self):
        workflow = WORKFLOW.read_text("utf-8-sig")
        self.assertIn("\non:\n  push:\n    branches: ['codex/host-split-*']", workflow)
        self.assertEqual(workflow.count("\n  original-contracts:\n"), 1)
        self.assertIn("\n  isolated:\n", workflow)
        job = workflow.split("\n  original-contracts:\n")[1].split("\n  isolated:\n")[0]
        self.assertNotRegex(job, r"(?m)^  [^ ]|^    (?:name|needs):|^ *(?:if|continue-on-error):")
        self.assertIn("ref: ${{ github.sha }}", job)
        self.assertIn("persist-credentials: false", job)
        self.assertEqual(re.findall(r"^      - name: (.+)$", job, re.MULTILINE), [
            "验证完整模块化、日历 V2、Runner 与 Rust golden", "核对长期计划选择标签", "归档原版契约验证结果"])
        self.assertIn("        run: python -X utf8 -B winui3/tests/check_original_contracts.py\n", job)
        label_step = job.split("      - name: 核对长期计划选择标签\n")[1].split("      - name:")[0]
        self.assertEqual([line.strip() for line in label_step.splitlines()], [
            "shell: pwsh", "run: |",
            "$result = @(pwsh -NoProfile -NonInteractive -File winui3/tests/OriginalPlanUiChecks/test_rows.ps1)",
            "if ($LASTEXITCODE -ne 0 -or $result.Count -ne 1 -or $result[0] -cne 'PASS plan labels 14') {",
            "throw '长期计划选择标签检查失败'", "}", "Write-Output $result[0]",
        ])
        self.assertIn("uses: actions/upload-artifact@", job)
        self.assertIn("name: original-contracts-${{ github.run_id }}-${{ github.run_attempt }}-${{ github.sha }}", job)
        self.assertIn("path: ${{ runner.temp }}/original-contracts.json", job)
        self.assertIn("if-no-files-found: error", job)

        # Exercise the exact, checked guard above with simulated pwsh exit codes and output.
        guard = "\n".join(label_step.splitlines()[3:])
        script = "function Check-Labels($result, $LASTEXITCODE) {\n" + guard + "\n}\n" + r"""
$ErrorActionPreference = 'Stop'
$pass = 'PASS plan labels 14'
Check-Labels @($pass) 0
foreach ($case in @(
    @{rows=@($pass); code=1}, @{rows=@(); code=0}, @{rows=@($pass,$pass); code=0},
    @{rows=@('PASS plan labels 13'); code=0}, @{rows=@("prefix $pass"); code=0},
    @{rows=@("$pass extra"); code=0}, @{rows=@($pass.ToLowerInvariant()); code=0}
)) {
    try { Check-Labels $case.rows $case.code } catch { 'rejected'; continue }
    throw 'accepted invalid label result'
}
"""
        result = subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", script],
                                capture_output=True, encoding="utf-8", timeout=20, check=True)
        self.assertEqual(result.stdout.splitlines(), ["PASS plan labels 14"] + ["rejected"] * 7)


if __name__ == "__main__":
    unittest.main()
