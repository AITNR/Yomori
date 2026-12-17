"""Verify the desktop settings catalog wiring without building or running the application."""
import json
from collections import Counter
from pathlib import Path
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "winui3/src/Yomori.App"
XAML = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
projects = sorted((ROOT / "script-adaptations/projects").glob("*.json"))
assert projects, "settings catalog must include the adaptation projects"
ids = []
frontends = Counter()
for path in projects:
    row = json.loads(path.read_text(encoding="utf-8-sig"))
    assert row["name"].strip() and row["game"].strip() and row["entries"], path
    assert all(Path(entry).name == entry for entry in row["entries"]), path
    ids.append(path.stem.lower())
    frontends[row.get("frontend", "independent")] += 1
assert len(set(ids)) == len(ids), "duplicate case-insensitive project ID"
embedded = ET.parse(APP / "Yomori.App.csproj").findall(".//EmbeddedResource")
assert any("script-adaptations\\projects\\*.json" in node.get("Include", "") and
           node.get("LogicalName") == "Yomori.ScriptSettings.Projects.%(Filename).json"
           for node in embedded), "the offline catalog must be linked directly to the official source files"

window = ET.parse(APP / "Views/MainWindow.xaml")
items = [node for node in window.iter(XAML + "NavigationViewItem") if node.get("Tag") == "script-settings"]
assert len(items) == 1, "navigation must contain exactly one script settings entry"
navigation = (APP / "Views/MainWindow.xaml.cs").read_text(encoding="utf-8-sig")
assert 'case "script-settings":' in navigation and "Navigate(typeof(Views.ScriptSettingsPage))" in navigation
page = ET.parse(APP / "Views/ScriptSettingsPage.xaml")
ids = {node.get("AutomationProperties.AutomationId") for node in page.iter()}
assert {"ScriptSettings.ProjectList", "ScriptSettings.Installation", "ScriptSettings.Configuration",
        "ScriptSettings.Save", "ScriptSettings.Restore"} <= ids, "native automation identifiers missing"

print("Script settings: {} catalog entries ({}), offline embedding, navigation and UI automation identities OK."
      .format(len(projects), ", ".join(f"{family} {count}" for family, count in sorted(frontends.items()))))
