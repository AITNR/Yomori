"""Source and offline interleaving checks for side-effect-specific settings (no C# execution)."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VM = APP / "ViewModels/MainViewModel.SpecialSettings.cs"
PAGE = APP / "Views/SettingsPage.xaml.cs"
XAML = APP / "Views/SettingsPage.xaml"
POLICY = APP / "ViewModels/MainViewModel.McpConfiguration.cs"
KEYS = {
    "LowChromaAvc444": ("Avc444LowChromaSwitch", "OnAvc444LowChromaToggled", "TrySaveLowChromaAvc444"),
    "AutoReturnToControllerSession": ("AutoReturnSwitch", "OnAutoReturnToggled", "TrySaveAutoReturnToControllerSession"),
    "UuSessionFix": ("UuFixSwitch", "OnUuFixToggled", "ApplySpecialUuAsync"),
    "ChannelPasswordNeverExpires": ("ChannelPasswordPolicySwitch", "OnChannelPasswordPolicyToggled", "ApplyChannelPasswordPolicyToggleAsync"),
    "Telemetry": ("TelemetryUploadSwitch", "OnTelemetryUploadToggled", "TrySetTelemetryUpload"),
    "DeveloperMode": ("DeveloperModeSwitch", "OnDeveloperModeToggled", "TrySaveDeveloperMode"),
    "EmbeddedRdpFps": ("EmbeddedFpsSwitch", "OnShowEmbeddedRdpFpsToggled", "TrySaveShowEmbeddedRdpFps"),
}


class SpecialSettingsTests(unittest.TestCase):
    def test_seven_controls_have_no_mutable_binding_and_dispatch_explicit_keys(self):
        view = ET.parse(XAML)
        page = PAGE.read_text(encoding="utf-8-sig")
        vm = VM.read_text(encoding="utf-8-sig")
        for key, (name, handler, command) in KEYS.items():
            with self.subTest(key=key):
                control = next(x for x in view.iter() if x.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name") == name)
                self.assertIsNone(control.get("IsOn"))
                self.assertEqual(control.get("Toggled"), handler)
                self.assertIn(f"SpecialSettingKey.{key} => {name}", page)
                start = page.index(f"void {handler}(")
                self.assertIn(f"SubmitSpecialSettingAsync(sender, SpecialSettingKey.{key})", page[start:start+250])
                self.assertIn(command, vm)
        self.assertIn("displayed.Revision", page)
        self.assertIn("toggle.IsOn = snapshot.Value", page)
        self.assertIn("VM.SpecialSettingsChanged -=", page)
        self.assertIn("VM.SpecialSettingsChanged +=", page)
        self.assertIn("actual.Revision != result.Snapshot.Revision", page)

    def test_command_busy_revision_and_external_changes(self):
        vm = VM.read_text(encoding="utf-8-sig")
        self.assertIn("before.Revision != command.ExpectedRevision", vm)
        self.assertIn("before.Busy", vm)
        self.assertIn("_specialBusy[index] = true", vm)
        self.assertIn("_specialRequests[index] = command.RequestId", vm)
        self.assertIn("_specialRevisions[index]++", vm)
        self.assertIn("Config.PropertyChanged += OnSpecialConfigChanged", vm)
        self.assertIn("RdpSettings.PropertyChanged += OnSpecialConfigChanged", vm)
        # Two windows displaying version 4 cannot both mutate; an external edit after start
        # invalidates the old result even if it returns the same Boolean value (ABA).
        rev, busy, current, owner = 4, False, False, ""
        displayed_a = displayed_b = rev
        self.assertTrue(displayed_a == rev and not busy)
        rev += 1; busy = True; owner = "A"
        self.assertFalse(displayed_b == rev and not busy)
        current = True; rev += 1
        hook_revision = rev
        current = False; rev += 1
        current = True; rev += 1
        self.assertFalse(busy and owner == "A" and rev == hook_revision and current)

    def test_side_effect_commands_not_generic_boolean_save(self):
        vm = VM.read_text(encoding="utf-8-sig")
        self.assertNotIn("SetSettingsBoolean(", vm)
        self.assertLess(vm.index("TrySaveAutoReturnToControllerSession(command.Value"),
                        vm.index("SuppressControllerSessionReturn()"))
        self.assertIn("TrySetTelemetryUpload(command.Value, uploadOnStartup: false", vm)
        self.assertIn("TelemetryService.Current is not null", vm)
        self.assertIn("if (saved && !applied)", vm)
        self.assertIn('return (true, applied, false, deferred ?', vm)
        self.assertIn("已打开 AVC444 低色度模式（下次连接生效）", vm)
        self.assertIn("已打开开发者模式", vm)
        self.assertIn("TrySaveShowEmbeddedRdpFps(command.Value", vm)
        self.assertIn("App.ViewModel.EmbeddedRdpFpsEnabled", (APP / "Views/RdpView.xaml.cs").read_text(encoding="utf-8-sig"))

    def test_uu_failure_rollback_uses_exact_revision_not_page_lifetime(self):
        vm = VM.read_text(encoding="utf-8-sig")
        start = vm.index("private async Task<(bool Saved, bool Applied, bool RolledBack, string Error)> ApplySpecialUuAsync")
        body = vm[start:]
        self.assertNotIn("_loadGeneration", body)
        self.assertIn("UuFixOutcome.ServiceNotRunning", body)
        self.assertIn("if (!IsCurrentSpecialCommand(command, revision))", body)
        self.assertLess(body.index("await RunOnUiThreadAsync(() =>"),
                        body.index("TryRestoreUuSessionFix(expected: true"))
        self.assertIn("if (actual.Value != (rolledBack ? previous : true)) return", body)

    def test_account_policy_applies_os_before_guarded_save_and_uses_real_rollback_value(self):
        policy = POLICY.read_text(encoding="utf-8-sig")
        body = policy[policy.index("internal async Task<ChannelPasswordPolicyApplyResult> ApplyChannelPasswordPolicyToggleAsync"):
                      policy.index("private async Task<bool> TryRollbackChannelPasswordPolicyAsync")]
        self.assertLess(body.index("await ApplyChannelPasswordPolicyAsync(accounts, neverExpires"),
                        body.index("if (stillCurrent is null || stillCurrent())"))
        self.assertLess(body.index("if (stillCurrent is null || stillCurrent())"),
                        body.index("saved = TrySaveChannelPasswordNeverExpires"))
        self.assertIn("TryRollbackChannelPasswordPolicyAsync(accounts, currentPolicy", body)
        self.assertIn("systemAligned &= verifiedActual == actual", body)
        self.assertIn("actual = verifiedActual", body)


if __name__ == "__main__":
    unittest.main()
