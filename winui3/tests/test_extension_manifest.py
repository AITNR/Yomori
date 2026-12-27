"""Offline source checks for the restricted extension module. No build or installed app needed."""
from collections import Counter
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


WINUI = Path(__file__).resolve().parents[1]
MODULE = WINUI / "src/Yomori.App/Modules/Extensions"
CHECKS = WINUI / "tests/Yomori.LogChecks"


class ExtensionBoundaryTests(unittest.TestCase):
    def test_logchecks_links_each_source_once(self):
        project = ET.parse(CHECKS / "Yomori.LogChecks.csproj")
        linked = Counter()
        for item in project.findall(".//Compile[@Include]"):
            for pattern in item.attrib["Include"].replace("\\", "/").split(";"):
                if "$(" not in pattern:
                    linked.update(path.resolve() for path in CHECKS.glob(pattern))
        tests = CHECKS / "ExtensionManifestChecks.cs"
        for source in [tests, *MODULE.rglob("*.cs")]:
            self.assertEqual(linked[source], 1, source.name)
        program = (CHECKS / "Program.cs").read_text(encoding="utf-8-sig")
        methods = re.findall(r"public static void (Check\w+)\(\)", tests.read_text(encoding="utf-8-sig"))
        self.assertTrue(methods)
        for method in methods:
            self.assertEqual(program.count("ExtensionManifestChecks." + method + ")"), 1, method)

    def test_no_execution_download_or_app_dependencies(self):
        # A source guard for accidental coupling, not a runtime sandbox.
        forbidden = re.compile(
            r"\b(?:Process|ProcessStartInfo|Assembly|AssemblyLoadContext|Activator|NativeLibrary|DllImport|LibraryImport|"
            r"HttpClient|WebClient|WebRequest|Socket|PowerShell|CSharpScript|AppConfig|MainViewModel)\b"
            r"|\b(?:System\.(?:Net|Reflection|Runtime\.Loader)|Microsoft\.UI|Yomori\.(?:Services|Models))\b")
        sources = list(MODULE.rglob("*.cs"))
        self.assertTrue(sources)
        for source in sources:
            self.assertNotRegex(source.read_text(encoding="utf-8-sig"), forbidden, source.name)

    def test_only_reader_touches_the_file_system(self):
        for source in MODULE.rglob("*.cs"):
            text = source.read_text(encoding="utf-8-sig")
            if source.name != "ExtensionPackageReader.cs":
                self.assertNotRegex(text, r"\b(?:File|Directory|FileInfo|DirectoryInfo|FileStream)\b", source.name)
                continue
            self.assertEqual(set(re.findall(r"\bFileAccess\.(\w+)", text)), {"Read"})
            self.assertEqual(set(re.findall(r"\bFileMode\.(\w+)", text)), {"Open"})
            self.assertEqual(set(re.findall(r"\b(?:File|Directory)\.(\w+)", text)), {"GetAttributes"})


if __name__ == "__main__":
    unittest.main()
