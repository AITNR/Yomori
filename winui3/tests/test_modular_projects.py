"""Offline checks for the SDK source layout and the CI lanes that share Yomori.Core."""
from collections import Counter
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET


WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
sys.path.insert(0, str(WINUI / "tools"))
import ci_validation_reuse as reuse

CORE = WINUI / "src/Yomori.Core/Yomori.Core.csproj"
APP = WINUI / "src/Yomori.App/Yomori.App.csproj"
RUNNER = WINUI / "tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj"
LOG = WINUI / "tests/Yomori.LogChecks/Yomori.LogChecks.csproj"
SESSION = APP.parent / "Services/RdpChannelSession.cs"


def source_tree(directory, pattern):
    for path in directory.rglob(pattern):
        if not {"bin", "obj"}.intersection(path.relative_to(directory).parts):
            yield path


def includes(project, *kinds):
    # Resolve the physical Include, not the virtual Link displayed by Visual Studio.
    for item in ET.parse(project).iter():
        if item.tag in kinds and "Include" in item.attrib:
            for pattern in item.attrib["Include"].replace("\\", "/").split(";"):
                paths = list(project.parent.glob(pattern))
                if not paths:
                    raise AssertionError(f"{project.name} has no match for {pattern}")
                yield from (path.resolve() for path in paths)


def compiled(project):
    tree = ET.parse(project)
    paths = Counter(includes(project, "Compile"))
    if all(tree.findtext(f".//{option}") != "false" for option in ("EnableDefaultItems", "EnableDefaultCompileItems")):
        paths.update(source_tree(project.parent, "*.cs"))
    return paths


class ModularProjects(unittest.TestCase):
    def test_core_uses_default_sdk_sources_and_no_app_dependencies(self):
        core = ET.parse(CORE)
        self.assertEqual(core.getroot().get("Sdk"), "Microsoft.NET.Sdk")
        self.assertEqual(core.findtext(".//TargetFramework"), "net8.0")
        for kind in ("ProjectReference", "PackageReference", "Reference", "Compile", "Import"):
            self.assertFalse(core.findall(f".//{kind}"), kind)
        sources = compiled(CORE)
        for name in ("Domain/Runs/DispatchAttempt.cs", "Domain/Runs/DispatchCompletion.cs",
                     "UseCases/Configuration/ConfigEditResult.cs",
                     "UseCases/Editing/TaskToggleApplyResult.cs"):
            self.assertEqual(sources[CORE.parent / name], 1, name)

    def test_all_session_consumers_reference_core_without_compiling_a_copy(self):
        core_sources = compiled(CORE)
        consumers = set()
        for project in source_tree(WINUI, "*.csproj"):
            if project == CORE:
                continue
            with self.subTest(project=project.name):
                files = compiled(project)
                self.assertEqual(files.keys() & core_sources.keys(), set())
                if SESSION in files:
                    consumers.add(project)
                    self.assertEqual(files[SESSION], 1)
                    self.assertEqual(Counter(includes(project, "ProjectReference"))[CORE], 1)
        self.assertTrue({APP, RUNNER, LOG} <= consumers, consumers)

    def test_runner_links_each_edit_and_dispatch_source_once(self):
        files = compiled(RUNNER)
        for name in ("Application/Configuration/ConfigSaveCoordinator.cs", "Application/Editing/ApplyTaskToggles.cs",
                     "Application/Editing/TaskMoves.cs", "Services/RunBatch.cs"):
            self.assertEqual(files[APP.parent / name], 1, name)
        for name in ("Program.cs", "TaskEditingChecks.cs", "TaskMoveChecks.cs", "DispatchObservationChecks.cs"):
            self.assertEqual(files[RUNNER.parent / name], 1, name)
        program = (RUNNER.parent / "Program.cs").read_text(encoding="utf-8-sig")
        default_tests = program.split("var tests =", 1)[1].split("foreach (var test in tests)", 1)[0]
        for check in ("TestCoreAssemblyBoundary", "TaskEditingChecks.Run", "TaskMoveChecks.Run",
                      "DispatchObservationChecks.Run"):
            self.assertEqual(default_tests.count(check), 1, check)

    def test_reuse_covers_the_actual_runner_inputs(self):
        self.assertEqual(ROOT / reuse.PROJECT, RUNNER)
        self.assertEqual(ROOT / reuse.CORE, CORE)
        self.assertTrue(reuse.selected(reuse.PROJECT.as_posix(), "adaptations", reuse.read_json(reuse.RULES)))
        files = {*compiled(RUNNER), *compiled(CORE), CORE, *includes(RUNNER, "EmbeddedResource", "None")}
        paths = {path.relative_to(ROOT).as_posix() for path in files}
        self.assertEqual(reuse.project_inputs(ROOT, paths), paths)

    def test_core_solution_configurations(self):
        solution = (WINUI / "Yomori.sln").read_text(encoding="utf-8-sig").replace("\\", "/")
        entries = re.findall(r'^Project\(.+?\) = "Yomori.Core", "([^"]+)", "([^"]+)"', solution, re.M)
        self.assertEqual(len(entries), 1)
        path, guid = entries[0]
        self.assertEqual((WINUI / path).resolve(), CORE)
        for config in ("Debug", "Release"):
            for key in ("ActiveCfg", "Build.0"):
                self.assertIn(f"{guid}.{config}|x64.{key} = {config}|Any CPU", solution)

    def test_checks_and_host_have_separate_outputs(self):
        host = (WINUI / "tools/ci_host.ps1").read_text(encoding="utf-8-sig").split("dotnet build", 1)[0]
        checks = (WINUI / "tools/ci_checks.ps1").read_text(encoding="utf-8-sig")
        for key, folder in (("MSBuildProjectExtensionsPath", "obj"), ("IntermediateOutputPath", "obj"),
                            ("OutputPath", "bin")):
            self.assertIn(f"$env:{key} = '{folder}/host/", host)
            self.assertNotIn(f"$env:{key} = '{folder}/host/", checks)
        loop = checks.split("foreach ($project in @(", 1)[1].split("\n}", 1)[0]
        for project in (RUNNER, LOG):
            self.assertEqual(loop.count(f"'{project.stem}'"), 1)
        self.assertIn('dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release',
                      [line.strip() for line in loop.splitlines()])
        ci = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8-sig")
        self.assertEqual(ci.count(f"dotnet run --project {RUNNER.relative_to(ROOT).as_posix()} "
                                  "--configuration Release -- --adaptations "), 1)


if __name__ == "__main__":
    unittest.main()
