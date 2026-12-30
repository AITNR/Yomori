"""Offline guards for the explicit Windows-startup setting transaction. No registry IO."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp as source
else:
    from _csharp_checks import method, read_csharp as source

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VM = APP / "ViewModels/MainViewModel.StartupPreference.cs"
SERVICE = APP / "Services/SystemServices.cs"
PAGE = APP / "Views/SettingsPage.WindowsStartup.cs"


class StartupPreferenceChecks(unittest.TestCase):
    def ordered(self, text, *values):
        previous = -1
        for value in values:
            at = text.find(value, previous + 1)
            self.assertGreater(at, previous, value)
            previous = at

    def require_vm_transaction(self, vm):
        command = method(vm, "SetStartupPreference")
        self.ordered(command,
            "command.ExpectedRevision != current.Revision",
            "return new(current, false, true);",
            "var saved = TrySaveEdit(",
            "registration = new WindowsStartupService.RegistrationEdit();",
            "registration.ApplyChecked(command.Enabled);",
            "Config.WindowsStartup = command.Enabled;",
            "try { Config.WindowsStartup = current.Enabled; }",
            "finally { try { registration?.RestoreChecked(); }",
            "restored = false;",
            "syncStartup: false",
            "return new(StartupSettings, saved, restored);")

    def require_service_ownership(self, service):
        self.assertIn("private readonly Registration _previous = ReadRegistration();", service)
        nested = service.replace("\n        ", "\n    ")
        apply = method(nested, "ApplyChecked")
        self.ordered(apply, "_intended = new(", "WriteRegistration(_intended);", "_writeReturned = true;",
            "if (!Same(ReadRegistration(), _intended)) throw")
        restore = method(nested, "RestoreChecked")
        self.ordered(restore, "if (_intended is null) return;",
            "var current = ReadRegistration();",
            "if (Same(current, _previous)) return;",
            "if (!_writeReturned) throw",
            "if (!Same(current, _intended)) throw",
            "WriteRegistration(_previous);",
            "if (!Same(ReadRegistration(), _previous)) throw")
        read = method(nested, "ReadRegistration")
        self.ordered(read, "key.GetValueNames().Contains(ValueName, StringComparer.OrdinalIgnoreCase)",
            "return new(null, RegistryValueKind.Unknown);", "var kind = key.GetValueKind(ValueName);",
            "if (kind is not (", "throw new IOException(", "RegistryValueOptions.DoNotExpandEnvironmentNames",
            "?? throw new IOException(", "return new(value, kind);")
        self.assertIn("RegistryValueOptions.DoNotExpandEnvironmentNames", service)
        self.assertIn("key.SetValue(ValueName, registration.Value, registration.Kind);", service)

    def test_explicit_transaction_restores_only_its_own_prior_registry_value(self):
        vm, service = source(VM), source(SERVICE)
        self.require_vm_transaction(vm)
        self.require_service_ownership(service)
        for before, after in [
            ("registration.ApplyChecked(command.Enabled);", ""),
            ("syncStartup: false", "syncStartup: true"),
            ("registration?.RestoreChecked();", ""),
        ]:
            with self.subTest(before=before), self.assertRaises(AssertionError):
                self.require_vm_transaction(vm.replace(before, after))
        with self.assertRaises(AssertionError):
            self.require_service_ownership(service.replace("if (!Same(current, _intended))", "if (false)"))

    def test_page_uses_the_displayed_revision_and_discards_unloaded_requests(self):
        page = source(PAGE)
        xaml = (APP / "Views/SettingsPage.xaml").read_text(encoding="utf-8-sig")
        self.assertIn('x:Name="WindowsStartupSwitch"', xaml)
        self.assertNotIn("VM.Config.WindowsStartup", xaml)
        self.ordered(method(page, "OnWindowsStartupToggled"),
            "_startupDisplayed is not { } displayed",
            "var generation = _loadGeneration;",
            "displayed.Revision",
            "_startupPending = toggle.IsOn;",
            "SubmitStartupPreference(command, generation)")
        self.ordered(method(page, "SubmitStartupPreference"),
            "if (!IsCurrentLoad(generation)) return;",
            "VM.SetStartupPreference(command)",
            "if (!result.Saved) ShowSaveStatus",
            "if (!result.RegistryRestored)",
            "finally", "if (IsCurrentLoad(generation))",
            "_startupPending = null;", "SyncStartupPreference();")
        self.assertNotIn("Registry.", page)
        self.assertNotIn("Config.WindowsStartup", page)
