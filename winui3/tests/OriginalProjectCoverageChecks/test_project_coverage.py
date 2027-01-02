"""Compare real Original test projects with the CI loop. Never execute the script."""
from pathlib import Path
import json
import re
import subprocess
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import read_csharp

CI = TESTS.parent / "tools/ci_checks.ps1"
REQUIRED = {
    "OriginalTrayControlChecks", "OriginalGraphicsInviteChecks", "OriginalStepPermissionsChecks",
    "OriginalOperationHistoryChecks", "OriginalHistoryParityChecks",
}

# Parse the actual top-level foreach, ignoring comments, Python paths and unrelated strings.
# The script is input data to the parser only. No dot-sourcing or expression evaluation.
PARSE = r"""
using namespace System.Management.Automation.Language
$ErrorActionPreference = 'Stop'
$errors = $null
$reader = [IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::UTF8)
$ast = [Parser]::ParseInput($reader.ReadToEnd(), [ref]$null, [ref]$errors)
if ($errors) { throw ($errors.Message -join ', ') }
$loops = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [ForEachStatementAst] -and $_.Variable.VariablePath.UserPath -eq 'project'
})
if ($loops.Count -ne 1) { throw 'Expected one project loop' }
$items = $loops[0].Condition.GetPureExpression().SubExpression.Statements
if ($items.Count -ne 1) { throw 'Expected one project array' }
$list = $items[0].GetPureExpression().Elements
foreach ($item in $list) {
    if ($item -isnot [StringConstantExpressionAst]) { throw 'Expected literal project names' }
}
$body = $loops[0].Body.Statements
$branches = @($body | Where-Object { $_ -is [IfStatementAst] -and $_.ElseClause })
if ($branches.Count -ne 1 -or $branches[0].Clauses.Count -ne 1) { throw 'Unexpected run branches' }
$run = $branches[0]
@{
    projects = @($list.Value)
    condition = $run.Clauses[0].Item1.Extent.Text
    special = $run.Clauses[0].Item2.Statements[-1].Extent.Text
    ordinary = @($run.ElseClause.Statements | ForEach-Object { $_.Extent.Text })
    gate = $body[$body.IndexOf($run) + 1].Extent.Text
} | ConvertTo-Json -Compress -EscapeHandling EscapeNonAscii
"""


def project_loop(script):
    result = subprocess.run(
        ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", PARSE],
        input=script, encoding="utf-8", capture_output=True, timeout=30,
    )
    if result.returncode:
        raise AssertionError(result.stderr)
    return json.loads(result.stdout)


class OriginalProjectCoverage(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.files = sorted(TESTS.glob("Original*/*.csproj"))
        cls.script = CI.read_text(encoding="utf-8-sig")
        cls.loop = project_loop(cls.script)

    def assert_coverage(self, loop):
        actual = [name for name in loop["projects"] if name.lower().startswith("original")]
        self.assertCountEqual(actual, [path.stem for path in self.files])

    def test_each_original_project_runs_once(self):
        self.assertLessEqual(REQUIRED, {path.stem for path in self.files})
        self.assert_coverage(self.loop)

    def test_project_paths_and_executable_inputs(self):
        for path in self.files:
            with self.subTest(project=path.stem):
                self.assertEqual(path.parent.name, path.stem)
                root = ET.parse(path).getroot()
                self.assertEqual(root.findtext("PropertyGroup/OutputType"), "Exe")
                framework = root.findtext("PropertyGroup/TargetFramework")
                self.assertIn(framework, ("net8.0", "net8.0-windows"))
                if path.stem in REQUIRED:
                    self.assertEqual(framework, "net8.0")
                for ref in root.findall(".//ProjectReference") + root.findall(".//Compile"):
                    pattern = ref.attrib["Include"]
                    self.assertTrue(any(p.is_file() for p in path.parent.glob(pattern)), pattern)

    def test_new_entries_need_no_command_line(self):
        # Some older projects use optional subprocess arguments for their own fixtures.
        for name in sorted(REQUIRED):
            with self.subTest(project=name):
                source = read_csharp(TESTS / name / "Program.cs", keep_literals=False)
                self.assertFalse(re.search(r"\b(args|GetCommandLineArgs)\b", source), "check argument use")
                main = re.search(r"\bstatic\s+async\s+Task\s+Main\s*\(\s*\)", source)
                top_level = re.search(r"^await\s+", source, re.M)
                self.assertTrue(main or top_level, "missing Main() or top-level await")

    def test_use_release_without_session_arguments_and_fail_on_errors(self):
        command = 'dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release'
        self.assertEqual(self.loop["condition"], "$project -eq 'HostSessionChecks'")
        self.assertEqual(self.loop["special"], command + " -- $sessionScratch")
        self.assertEqual(self.loop["ordinary"], [command])
        self.assertRegex(self.loop["gate"], r"^if\s*\(\$LASTEXITCODE -ne 0\)\s*\{\s*throw\b")

    def test_commented_name_does_not_cover_omission(self):
        item = "'OriginalTrayControlChecks',"
        changed = self.script.replace(item, f"<# {item} #>", 1)
        loop = project_loop(changed)
        with self.assertRaisesRegex(AssertionError, "OriginalTrayControlChecks"):
            self.assert_coverage(loop)

    def test_duplicate_is_not_hidden_by_set_comparison(self):
        item = "'OriginalStepPermissionsChecks',"
        loop = project_loop(self.script.replace(item, f"{item} {item}", 1))
        with self.assertRaisesRegex(AssertionError, "OriginalStepPermissionsChecks"):
            self.assert_coverage(loop)


if __name__ == "__main__":
    unittest.main()
