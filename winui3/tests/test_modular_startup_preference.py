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
SETTINGS = APP / "ViewModels/HostPageModels.Settings.cs"
WINDOWS = APP.parent / "Yomori.Infrastructure.Windows"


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

    def require_workspace_transaction(self, service):
        self.assertIn('private readonly string _name = $"Yomori.Workspace.{id:N}";', service)
        self.assertIn(r'private readonly string _command = $"\"{Environment.ProcessPath}\" --workspace {id:N} --tray";', service)
        self.ordered(method(service, "ReadOwned"),
            "!key.GetValueNames().Contains(_name, StringComparer.OrdinalIgnoreCase)) return null;",
            "key.GetValueKind(_name) != RegistryValueKind.String",
            "key.GetValue(_name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string text",
            "!string.Equals(text, _command, StringComparison.OrdinalIgnoreCase)",
            "throw new InvalidOperationException(", "return text;")
        self.ordered(method(service, "Status"), 'ReadOwned(key) == null ? "off" : "on"',
            'return "conflict";', 'return "unavailable";')
        self.ordered(method(service, "Write"), "if (value == null) key.DeleteValue(_name);",
            "else key.SetValue(_name, value, RegistryValueKind.String);")
        self.ordered(method(service, "Set"),
            'expected is not ("on" or "off")', "Registry.CurrentUser.CreateSubKey(RunKey, writable: true)",
            "var previous = ReadOwned(key);",
            'if ((previous != null) != (expected == "on")) throw',
            "if (enable == (previous != null)) return;",
            "var intended = enable ? _command : null;", "bool writeReturned = false;",
            "Write(key, intended);", "writeReturned = true;",
            "if (ReadOwned(key) != intended) throw", "catch (Exception error)",
            "RestoreChecked(key, previous, intended, writeReturned);",
            "catch (Exception restoreError)", "throw new IOException(", "throw new InvalidOperationException(")
        self.ordered(method(service, "RestoreChecked"),
            "var current = ReadOwned(key);", "if (current == previous) return;",
            "if (!writeReturned || current != intended) throw",
            "Write(key, previous);", "if (ReadOwned(key) != previous) throw")

    def test_workspace_rechecks_ownership_and_preserves_exact_registration(self):
        config = source(WINDOWS / "WorkspaceConfiguration.cs")
        self.ordered(method(config, "Edit"), "CheckCurrent();",
            'case "startup" when enabled.HasValue: Startup.Set(enabled.Value, name); return;')
        service = source(WINDOWS / "WorkspaceStartup.cs")
        self.require_workspace_transaction(service)
        for old, new in (
            ("--tray", "--tray --allow-local"),
            ("key.GetValueKind(_name) != RegistryValueKind.String", "false"),
            ('(previous != null) != (expected == "on")', 'false'),
            ("ReadOwned(key) != intended", "false"),
            ("!writeReturned || current != intended", "current != intended"),
            ("!writeReturned || current != intended", "!writeReturned"),
            ("Write(key, previous);", "Write(key, _command);"),
            ("ReadOwned(key) != previous", "false"),
        ):
            with self.subTest(change=old, replacement=new), self.assertRaises(AssertionError):
                self.require_workspace_transaction(service.replace(old, new, 1))

    def require_host_preference(self, settings):
        self.assertIn('StartupPreference ISettingsPage.StartupSettings => new(Current?.Profile?.Policy?.Startup == "on", _settingsGeneration);', settings)
        # Explicit interface members have no access modifier for method() to match.
        _, signature, body = settings.partition('ISettingsPage.SetStartupPreferenceAsync(StartupPreferenceCommand command)')
        self.assertTrue(signature)
        body = " ".join(body.partition("\n    }")[0].split())
        self.ordered(body, "var basis = Current; var state = basis?.Profile?.Policy?.Startup; "
            "if (basis == null || !SettingsOnline || _session.HasPending || command.ExpectedRevision != _settingsGeneration || "
            'state is not ("on" or "off")) {',
            "return new(SettingsPageModel.StartupSettings, false, true); } if (command.Enabled) {",
            "暂不能开启自启动", "return new(SettingsPageModel.StartupSettings, false, true); } "
            'bool ok = await SavePreferenceAsync("startup", state, command.Enabled, command.ExpectedRevision); '
            "if (!ok) { try { await _session.RefreshAsync(); } "
            "catch { if (FailureLog.HandledRouteTraceEnabled) "
            'FailureLog.Write("catch-route.delegated.settings.startup-refresh.9f6a1d2d", handledRoute: true); '
            "return new(SettingsPageModel.StartupSettings, false, false); } } "
            "var actual = SettingsPageModel.StartupSettings; var observed = Current?.Profile?.Policy?.Startup; "
            "bool verified = SettingsOnline && !_session.HasPending && Current?.Position.Epoch == basis.Position.Epoch; "
            'bool saved = verified && ok && observed == "off"; '
            "return new(actual, saved, saved || (verified && observed == state));")
        self.assertEqual(body.count("FailureLog"), 2)  # The switch and its one fixed route.
        self.assertEqual(body.count("SavePreferenceAsync("), 1)
        for forbidden in ("Registry.", "WindowsStartupService", "Process.Start", "RunAs"):
            self.assertNotIn(forbidden, body)
        self.ordered(method(settings, "SavePreferenceAsync"), "generation != _settingsGeneration",
            "return Task.FromResult(false);", 'SendSettingsAsync(basis, new("profile", Guid.NewGuid(),',
            "basis?.Revision ?? -1, key, name, Enabled: enabled, Version: basis?.Profile?.Version")
        self.ordered(method(settings, "SendSettingsAsync"), "!SettingsSame(basis) || _session.HasPending",
            "await _session.SendForEpochAsync(command, basis.Position.Epoch)", "if (reply.Error is { } error)",
            "return false;", "await _session.RefreshAsync();", "Current?.Position.Epoch == basis.Position.Epoch")

    def test_host_refuses_unverified_enable_and_checks_actual_state_after_failure(self):
        settings = source(SETTINGS)
        self.require_host_preference(settings)
        # Other settings have similar refresh handlers. Mutate this interface member only.
        start = settings.index('ISettingsPage.SetStartupPreferenceAsync(')
        end = settings.index("\n    }", start)
        member = settings[start:end]
        for old, new in (
            ("basis == null ||", ""),
            ("if (command.Enabled)", "if (false)"),
            ('SavePreferenceAsync("startup", state, command.Enabled, command.ExpectedRevision)',
             'SavePreferenceAsync("startup", state, command.Enabled)'),
            ("if (!ok)", "if (ok)"),
            ("try { await _session.RefreshAsync(); }", "try { }"),
            ("if (FailureLog.HandledRouteTraceEnabled)", ""),
            ("settings.startup-refresh.9f6a1d2d", "settings.special-refresh.cd3f474d"),
            ("handledRoute: true", "handledRoute: false"),
            ("handledRoute: true", "correlation: state, handledRoute: true"),
            ("return new(SettingsPageModel.StartupSettings, false, false);",
             "return new(SettingsPageModel.StartupSettings, false, true);"),
            ("var actual = SettingsPageModel.StartupSettings;",
             'FailureLog.Write("extra"); var actual = SettingsPageModel.StartupSettings;'),
            ("bool verified = SettingsOnline && !_session.HasPending &&", "bool verified ="),
            ("Current?.Position.Epoch == basis.Position.Epoch", "true"),
            ('observed == "off"', "!actual.Enabled"),
            ("verified && observed == state", "verified"),
        ):
            with self.subTest(change=old, replacement=new):
                self.assertEqual(member.count(old), 1)
                with self.assertRaises(AssertionError):
                    self.require_host_preference(settings[:start] + member.replace(old, new, 1) + settings[end:])

    def test_page_uses_the_displayed_revision_and_discards_unloaded_requests(self):
        page = source(PAGE)
        xaml = (APP / "Views/SettingsPage.xaml").read_text(encoding="utf-8-sig")
        self.assertIn('x:Name="WindowsStartupSwitch"', xaml)
        self.assertIn('Toggled="OnWindowsStartupToggled"', xaml)
        self.assertNotIn("VM.Config.WindowsStartup", xaml)
        self.assertIn('ISettingsPage Settings => PageModels;', source(APP / "App.xaml.cs"))
        self.assertIn('ISettingsPage VM => App.Settings;', source(APP / "Views/SettingsPage.xaml.cs"))
        self.ordered(method(page, "SyncStartupPreference"), "_startupPending is not null) return;",
            "var snapshot = VM.StartupSettings;", "_startupDisplayed = snapshot;", "RenderStartupToggle(snapshot.Enabled);")
        self.ordered(method(page, "OnWindowsStartupToggled"),
            "_startupDisplayed is not { } displayed",
            "var generation = _loadGeneration;",
            "displayed.Revision",
            "_startupPending = toggle.IsOn;",
            "SubmitStartupPreference(command, generation)", "_startupPending = null;", "SyncStartupPreference();")
        self.ordered(method(page, "SubmitStartupPreference"),
            "if (!IsCurrentLoad(generation)) return;",
            "var result = await VM.SetStartupPreferenceAsync(command);",
            "if (!IsCurrentLoad(generation)) return;",
            "if (!result.Saved) ShowSaveStatus",
            "if (!result.RegistryRestored)",
            "catch (Exception error)", "if (IsCurrentLoad(generation)) ShowSaveStatus",
            "finally", "if (IsCurrentLoad(generation))",
            "_startupPending = null;", "SyncStartupPreference();")
        self.assertNotIn("Registry.", page)
        self.assertNotIn("Config.WindowsStartup", page)
