"""Offline source checks for next-connection settings; no native binding/compile execution."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"


class RdpPreferenceBoundaryChecks(unittest.TestCase):
    def test_backend_selection_is_read_only_page_projection_and_revisioned_vm_command(self):
        root = ET.parse(VIEWS / "SettingsPage.xaml")
        for control in ("RenderBackendCombo", "DecodeBackendCombo"):
            elems = [e for e in root.iter() if e.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name") == control]
            self.assertEqual(len(elems), 1)
            self.assertIsNone(elems[0].get("SelectedValue"))
            self.assertEqual(elems[0].get("SelectionChanged"), "OnRdpBackendSelectionChanged")
        page = read_csharp(VIEWS / "SettingsPage.RdpBackends.cs")
        vm = read_csharp(APP / "ViewModels/MainViewModel.RdpPreferences.cs")
        self.assertNotIn("VM.RdpSettings", page)
        self.assertNotIn("VM.Config.", page)
        sync = method(page, "SyncRdpBackendSelection")
        self.assertIn("if (_rdpPendingBackends.TryGetValue(key, out var pending)) value = pending; "
                      "else _rdpDisplayedBackends[key] = snapshot;", sync)
        self.assertIn("_syncingRdpBackend = true;", sync)
        self.assertIn("finally { _syncingRdpBackend = wasSyncing; }", sync)
        click = method(page, "OnRdpBackendSelectionChanged")
        self.assertIn("_rdpDisplayedBackends.TryGetValue(key, out var displayed)", click)
        self.assertIn("displayed.RenderRevision : displayed.DecodeRevision", click)
        self.assertNotIn("VM.RdpBackendSettings", click)
        self.assertIn("DispatcherQueue.TryEnqueue(() => SubmitRdpBackendSelection(command, generation))", click)
        submit = method(page, "SubmitRdpBackendSelection")
        self.assertTrue(submit.startswith("if (!IsCurrentLoad(generation)) return;"))
        self.assertIn("finally { if (IsCurrentLoad(generation)) { _rdpPendingBackends.Remove(command.Key); "
                      "SyncRdpBackendSelection(command.Key);", submit)
        command = method(vm, "SetRdpBackend")
        self.assertIn("command.ExpectedRevision != revision", command)
        self.assertIn("!IsRdpBackendChoice(command.Key, command.Requested)", command)
        self.assertIn("TrySaveEdit(operation, command.RequestId, () => WriteRdpBackend(command.Key, command.Requested), "
                      "() => WriteRdpBackend(command.Key, actual));", command)
        self.assertIn("ReadRdpBackend(RdpBackendSettings, command.Key); return new(retained, currentRevision, saved);", command)
        self.assertNotIn("RdpBridge", command)
        self.assertNotIn("Mstscax", command)

    def test_backend_watchers_and_page_reset_match_both_controls(self):
        vm = read_csharp(APP / "ViewModels/MainViewModel.RdpPreferences.cs")
        compact = " ".join(vm.split())
        self.assertEqual(vm.count("Config.Rdp.PropertyChanged += OnRdpBackendPropertyChanged;"), 1)
        self.assertIn("if (!_rdpBackendWatching) { _rdpBackendWatching = true; Config.Rdp.PropertyChanged +=", compact)
        changed = method(vm, "OnRdpBackendPropertyChanged")
        self.assertTrue(changed.startswith("if (!ReferenceEquals(sender, Config.Rdp)) return;"))
        self.assertIn("case nameof(RdpConfig.RenderBackend): _renderBackendRevision++; break;", changed)
        self.assertIn("case nameof(RdpConfig.DecodeBackend): _decodeBackendRevision++; break;", changed)
        self.assertIn("Post(() => OnPropertyChanged(nameof(RdpBackendSettings)));", changed)
        write = method(vm, "WriteRdpBackend")
        self.assertIn("case RdpBackendSettingKey.Render: Config.Rdp.RenderBackend = value; break;", write)
        self.assertIn("case RdpBackendSettingKey.Decode: Config.Rdp.DecodeBackend = value; break;", write)
        page = read_csharp(VIEWS / "SettingsPage.xaml.cs")
        compact = " ".join(page.split())
        self.assertIn("_loadGeneration++; ResetExtensionPreflightOnUnload(); ResetRdpBackendSelection();", compact)
        self.assertIn("var generation = ++_loadGeneration; ResetRdpBackendSelection();", compact)
        changed = method(page, "OnReadinessPropertyChanged")
        self.assertIn("case nameof(ISettingsPage.RdpBackendSettings): RunOnUi(DispatcherQueue, () => { "
                      "if (!IsCurrentLoad(generation)) return; SyncRenderBackendSelection(); SyncDecodeBackendSelection();", changed)
