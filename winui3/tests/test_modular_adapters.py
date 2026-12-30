"""Offline P1b source and fixture checks. Run Yomori.LogChecks in Actions for real C# behavior."""
from collections import Counter
from itertools import product
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
MODULE = APP / "Modules/ScriptAdapters"
FAMILIES = {"March7th": "m7a", "BetterGI": "bgi", "MaaEnd": "maaend", "MaaBbb": "maabbb"}


def read(path):
    return path.read_text(encoding="utf-8-sig")


REGISTRY = read(APP / "Models/ExternalLogAdapter.cs")
CATALOG = read(MODULE / "BuiltInCatalog.cs")
DESCRIPTORS = {family: read(MODULE / f"BuiltIns/{family}/{family}AdapterDescriptor.cs") for family in FAMILIES}
CHECKS = read(WINUI / "tests/Yomori.LogChecks/Program.cs")


class ModularAdapters(unittest.TestCase):
    def test_compile_includes(self):
        sources = [*MODULE.rglob("*.cs"), *(APP / "Models").glob("*LogAdapter.cs"),
                   APP / "Models/ExternalLogGrammar.cs", APP / "Services/ExternalLogPipeline.cs"]
        for name in ("Yomori.LogChecks", "RunnerMemoryChecks"):
            directory = WINUI / "tests" / name
            project = ET.parse(directory / f"{name}.csproj")
            linked = Counter()
            for item in project.findall(".//Compile[@Include]"):
                for pattern in item.attrib["Include"].replace("\\", "/").split(";"):
                    if "$(" not in pattern:
                        linked.update(path.resolve() for path in directory.glob(pattern))
            for source in [directory / "Program.cs", *sources]:
                self.assertEqual(linked[source], 1, f"{name}: {source.name}")
        self.assertIn("'Yomori.LogChecks'", read(WINUI / "tools/ci_checks.ps1"))

    def test_registration_and_project_hints(self):
        self.assertEqual(re.findall(r"(\w+)AdapterDescriptor\.Description", CATALOG), list(FAMILIES))
        embedded = json.loads(read(APP / "Presets/launch_presets.json"))["projects"]
        for family, adapter in FAMILIES.items():
            source = DESCRIPTORS[family]
            self.assertIn(f'const string AdapterId = "{adapter}"', source)
            self.assertIn(f'const string {family}Id = "{adapter}"', REGISTRY)
            self.assertIn(f"static () => new {family}LogAdapter()", source)
            self.assertEqual("Probe: null" in source, family in ("MaaEnd", "MaaBbb"))
            project = next(item for item in embedded if item["id"] == adapter)
            shard = json.loads(read(WINUI.parent / f"script-adaptations/projects/{adapter}.json"))
            for settings in (project, shard):
                self.assertCountEqual(re.findall(r'"([^"\n]+\.exe)"', source), settings["entries"])
                if adapter == "maabbb":
                    self.assertEqual((settings["log"]["dirs"], settings["log"]["pattern"]), (["debug"], "maafw.log"))

    def test_registry_routes_only_initialization_failure_to_legacy(self):
        self.assertIn("catch (TypeInitializationException error)", REGISTRY)
        self.assertIn("LazyThreadSafetyMode.ExecutionAndPublication", REGISTRY)
        for entry, method, argument, fallback in (
            ("Select", "Select", "input", "LegacySelect(hint)"),
            ("DetectByContent", "Probe", "lines", "LegacyDetectByContent(lines)"),
        ):
            body = REGISTRY.split(f"internal static IExternalLogAdapter? {entry}(", 1)[1].split("\n    }", 1)[0]
            self.assertNotRegex(body, r"foreach|Grammar\.|LooksLike|AdapterDescriptor")
            self.assertIn(f"if (catalog is null) return {fallback};", body)
            self.assertIn(f"return catalog.{method}({argument}, out var selection) ? CreateAdapter(catalog, selection) : null;", body)
            self.assertEqual(REGISTRY.count(fallback), 1)
        legacy = REGISTRY.split("private static IExternalLogAdapter? LegacyDetectByContent(", 1)[1]
        self.assertNotRegex(legacy, r"BuiltInCatalog|AdapterDescriptor|MatchInput|catalogSource")
        for name in FAMILIES:
            self.assertIn(f"new {name}LogAdapter()", legacy)
        self.assertIn("bgiHeaders >= 2 && bgiBodies >= 1 && !hasStandard", legacy)
        self.assertIn("hasStandard && hasFrame", legacy)
        self.assertIn("headers >= 2 && bodies >= 1 && !hasMarch7thStandard", DESCRIPTORS["BetterGI"])
        self.assertIn("hasStandard && hasFrame", DESCRIPTORS["March7th"])
        for source in (legacy, DESCRIPTORS["BetterGI"], DESCRIPTORS["March7th"]):
            self.assertIn("March7thGrammar.IsForeignFamily(line) || BetterGIGrammar.IsForeignFamily(line)", source)

    def test_probe_budget_and_test_registration(self):
        pipeline = read(APP / "Services/ExternalLogPipeline.cs")
        self.assertIn("const int AdapterProbeLimit = 32;", pipeline)
        steps = ["if (_view == ExternalLogViews.Raw)", "if (_adapter is null && !_adapterProbeDone)",
                 "_adapterProbeLines.Add(raw)", "ExternalLogAdapterRegistry.DetectByContent(_adapterProbeLines)",
                 "_adapterProbeLines.Count >= AdapterProbeLimit", "_adapterProbeDone = true;"]
        positions = [pipeline.index(step) for step in steps]
        self.assertEqual(positions, sorted(positions))
        reset = pipeline.split("internal void Reset()", 1)[1].split("\n    }", 1)[0]
        for step in ("_adapter?.Reset()", "_adapterProbeDone = _adapter is not null", "_adapterProbeLines.Clear()"):
            self.assertIn(step, reset)
        registrations = CHECKS.split("var tests =", 1)[1].split("var failures =", 1)[0]
        for test in ("TestExternalLogSelection", "TestExternalLogProbe", "TestAdapterReplay",
                     "TestAdapterEntryPoints", "TestCatalogInitializationFailure", "TestFixtureAdapter",
                     "TestBetterGICatalog", "TestRemainingAdapterCatalog", "TestAdapterConflicts"):
            self.assertEqual(registrations.count(test), 1, test)
            self.assertIn(f"void {test}(", CHECKS)

    def test_conflict_matrix(self):
        # Exercise the actual registration order with synthetic *already matched* hints.
        # The real predicate inputs, nulls, filename handling and factories run in C#.
        legacy = REGISTRY.split("LegacySelect(ExternalLogAdapterHint hint)", 1)[1].split("return null;", 1)[0]
        hints = ["Preset", "Entry", "LogPath"]
        old = re.findall(r"LooksLike(\w+?)(Preset|Entry|LogPath)\(", legacy)
        self.assertEqual(old, list(product(FAMILIES, hints)))
        self.assertIn("left.Rule.LegacyOrder.CompareTo(right.Rule.LegacyOrder)", CATALOG)
        rules = []
        for family, source in DESCRIPTORS.items():
            for rule, order, predicate in re.findall(r'new\("([\w-]+)", (-?\d+), (.+)\),', source):
                kind = re.search(r"Matches(Preset|Entry|LogPath)", predicate)[1]
                kernel = rule.startswith("maabbb-")
                owner = "MaaBbb" if kernel else family
                if owner == "MaaBbb":
                    self.assertIn("PrefersMaafwKernel(input)", predicate)
                    self.assertEqual("!PrefersMaafwKernel" in predicate, not kernel)
                rules.append((int(order), owner, kind, kernel, family))
        rules.sort()
        orders = [order for order, *_ in rules]
        self.assertEqual(orders, [-30, -29, -28, 0, 1, 2, 100, 101, 102, 200, 201, 202, 210, 211, 212])
        fixture = CHECKS.split("sealed class FixtureLogAdapter", 1)[1]
        self.assertNotIn(int(re.search(r"const int Order = (\d+);", fixture)[1]), orders)
        for signals in product([None, *FAMILIES], repeat=3):
            matches = set(zip(signals, hints))
            first = next((name for name, kind in old if (name, kind) in matches), None)
            for kernel in (False, True):
                expected = "MaaEnd" if first == "MaaBbb" and kernel else first
                actual = next((target for _, name, kind, branch, target in rules
                               if (name, kind) in matches and (name != "MaaBbb" or branch == kernel)), None)
                self.assertEqual(actual, expected, (signals, kernel))

    def test_maabbb_file_and_pattern_precedence(self):
        # Check both independent copies of the filename / pattern conditions, in order.
        for source in (REGISTRY, DESCRIPTORS["MaaBbb"]):
            routing = source.split("var file = FileNameOf(path);", 1)[1].split("\n    }", 1)[0]
            files = re.findall(r'string.Equals\(file, "([^"]+)", StringComparison.OrdinalIgnoreCase\)', routing)
            patterns = re.findall(r'pattern.IndexOf\("([^"]+)", StringComparison.OrdinalIgnoreCase\)', routing)
            self.assertEqual(files, ["maafw.log", "maa.log"])
            self.assertEqual(patterns, ["gui.log", *files])
            self.assertLess(routing.index("return true;"), routing.index("return false;"))
            self.assertLess(routing.index("return false;"), routing.index("return pattern.IndexOf"))
            for path, pattern, expected in [
                (r"debug\MAA.LOG", "maafw.log;gui.log", True), ("debug/maafw.log", "gui.log", True),
                ("debug/maafw.log.bak", "", False), ("debug", "gui.log;maafw.log", False),
                ("debug", "MAA.LOG;GUI.LOG", False), ("", "maa.log", True), ("", "maafw.log", True),
            ]:
                file = path.replace("\\", "/").split("/")[-1].lower()
                pattern = pattern.lower()
                kernel = file in files or (patterns[0] not in pattern and any(p in pattern for p in patterns[1:]))
                self.assertEqual(kernel, expected, (path, pattern))

    def test_probe_samples(self):
        # Reuse the simple regexes from production on a fixed, finite corpus. This only
        # compares the old decision table and the descriptor order on these samples.
        grammar = read(APP / "Models/ExternalLogGrammar.cs")
        march, bgi = grammar.split("class March7thGrammar", 1)[1].split("class BetterGIGrammar", 1)

        def pattern(source, name):
            regex = re.search(rf'Regex {name} = new\(\s*@"([^"]+)"', source)[1]
            return re.compile(regex.replace("(?<", "(?P<"))

        standard = pattern(march, "StandardLine")
        frames = [pattern(march, name) for name in ("BoxRule", "BoxTitle", "DoneRule")]
        header = pattern(bgi, "HeaderLine")
        separators = [pattern(bgi, name) for name in ("SeparatorOnly", "DashRule", "EqualsTitle")]
        markers = {m for src in (march, bgi) for m in re.findall(
            r'"([^"]+)"', src.split("ForeignMarkers =", 1)[1].split("};", 1)[0])}
        line = "2026-11-05 21:32:05,502 | INFO | 当前界面"
        head = "[13:12:46.935] [INF] [Primary:S3] BetterGenshinImpact.Service.Instance"
        samples = [(None, [line]), (None, [head, "---", head]), (None, [head, line, head]),
                   ("bgi", [head, "读取失败", head]), ("m7a", [line, "+---+", head, "正文", head]),
                   ("m7a", ["| 开始 |", line]), ("m7a", [line, "--- 完成 ---"])]
        for expected, lines in samples:
            for extra in ["", *markers]:
                rows = [*lines, extra]
                foreign = any(marker in row for row in rows for marker in markers)
                has_standard = any(map(standard.match, rows))
                has_frame = any(regex.match(row) for row in rows for regex in frames)
                heads = [bool((m := header.match(row)) and "bettergenshinimpact." in m["mod"].lower()) for row in rows]
                body = any(row.strip() and not h and not any(regex.match(row) for regex in separators)
                           for row, h in zip(rows, heads))
                is_bgi = sum(heads) >= 2 and body and not has_standard
                is_march = has_standard and has_frame
                old = None if foreign else "bgi" if is_bgi else "m7a" if is_march else None
                new = None if foreign else "m7a" if is_march else "bgi" if is_bgi else None
                self.assertEqual(old, None if extra else expected, rows)
                self.assertEqual(new, old, rows)


if __name__ == "__main__":
    unittest.main()
