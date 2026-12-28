"""Offline source contracts for the three Home drawer settings; no C# execution."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

VIEWS = Path(__file__).resolve().parents[1] / "src/Yomori.App/Views"


class HomeDrawerSettingsChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.code = read_csharp(VIEWS / "HomePage.xaml.cs")
        cls.xaml = ET.parse(VIEWS / "HomePage.xaml")
        cls.compact = " ".join(cls.code.split())

    def test_controls_submit_their_displayed_key_and_revision(self):
        body = method(self.code, "RequestDrawerSetting")
        self.assertIn("_drawerDisplayedSettings is not { } displayed", body)
        self.assertNotIn("VM.SettingsSnapshot", body)
        for control, handler, key in [
            ("DrawerShutdownSwitch", "OnDrawerShutdownToggled", "ShutdownAfterDone"),
            ("DrawerAutoStartSwitch", "OnDrawerAutoStartToggled", "AutoStartTasks"),
            ("DrawerTrimRamSwitch", "OnDrawerTrimRamToggled", "TrimWorkingSetOnIdle"),
        ]:
            named = [e for e in self.xaml.iter()
                     if e.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name") == control]
            self.assertEqual(len(named), 1)
            self.assertEqual(named[0].get("Toggled"), handler)
            self.assertIn(f"void {handler}(object sender, RoutedEventArgs e) => RequestDrawerSetting(SettingKey.{key}, sender);",
                          self.compact)
            self.assertIn(f"SettingKey.{key} => (displayed.{key}, displayed.{key}Revision)", body)
            self.assertNotIn(f"VM.Config.{key}", self.code)
        self.assertIn("new MainViewModel.SetSettingsBooleanCommand(key, requested, revision, Guid.NewGuid()", body)

    def test_trim_is_synchronous_and_queued_commands_die_on_navigation(self):
        body = method(self.code, "RequestDrawerSetting")
        self.assertIn("if (key == SettingKey.TrimWorkingSetOnIdle) { SubmitDrawerSetting(command, generation); return; } "
                      "if (!DispatcherQueue.TryEnqueue(() => SubmitDrawerSetting(command, generation)))", body)
        self.assertIn("_drawerPendingSettings.Remove(key); SyncDrawerSwitches();", body)
        submit = method(self.code, "SubmitDrawerSetting")
        self.assertTrue(submit.startswith("if (!_isPageActive || generation != _drawerNavigationGeneration) return;"))
        self.assertIn("finally { if (_isPageActive && generation == _drawerNavigationGeneration) { "
                      "_drawerPendingSettings.Remove(command.Key); SyncDrawerSwitches();", submit)
        self.assertIn("_drawerNavigationGeneration++; _drawerDisplayedSettings = null; _drawerPendingSettings.Clear();",
                      self.compact)
        self.assertEqual(self.code.count("VM.PropertyChanged += OnVmPropertyChanged;"), 1)
        self.assertEqual(self.code.count("VM.PropertyChanged -= OnVmPropertyChanged;"), 1)

    def test_external_changes_pending_and_calendar_masks_are_display_only(self):
        sync = method(self.code, "SyncDrawerSwitches")
        self.assertIn("var snapshot = VM.SettingsSnapshot;", sync)
        self.assertIn("_drawerDisplayedSettings = snapshot;", sync)
        self.assertIn("DrawerAutoStartSwitch.IsOn = !calendar && _drawerPendingSettings.GetValueOrDefault("
                      "SettingKey.AutoStartTasks, snapshot.AutoStartTasks);", sync)
        self.assertIn("finally { _syncingDrawerSwitches = wasSyncing; }", sync)
        self.assertNotIn("SetSettingsBoolean(", sync)
        self.assertIn("_drawerPendingSettings.ContainsKey(key)", method(self.code, "RequestDrawerSetting"))
        self.assertIn("if (command.Key == SettingKey.AutoStartTasks && VM.CalendarModeActive) return; "
                      "var result = VM.SetSettingsBoolean(command);", method(self.code, "SubmitDrawerSetting"))
        notify = method(self.code, "OnVmPropertyChanged")
        self.assertIn("nameof(MainViewModel.SettingsSnapshot)", notify)
        self.assertIn("if (_isPageActive && generation == _drawerNavigationGeneration) SyncDrawerSwitches();", notify)

    def test_home_quick_queue_contains_values_and_uses_rollback_command(self):
        vm = read_csharp(VIEWS.parent / "ViewModels/MainViewModel.HomeQueue.cs")
        capture = method(vm, "CaptureHomeQuickTasks")
        self.assertIn("_homeQuickTargets.Clear();", capture)
        self.assertIn("task.CanToggleEnabled && Tasks.Contains(task)", capture)
        self.assertIn("result.Add(new(token, task.DisplayName, task.Enabled, editable));", capture)
        command = method(vm, "SetHomeQuickTaskEnabled")
        self.assertIn("_homeQuickTargets.TryGetValue(token, out var task)", command)
        self.assertIn("!Tasks.Contains(task) || !task.CanToggleEnabled || task.Enabled != expected", command)
        self.assertIn("return TaskToggleApplier.Apply([new TaskToggleChange(task, desired, expected)], correlation).Succeeded;", command)
        self.assertNotIn("TrySaveTaskToggles(", read_csharp(VIEWS.parent / "ViewModels/MainViewModel.cs"))
        row = method(self.code, "BuildQuickTaskRow")
        self.assertIn("VM.SetHomeQuickTaskEnabled(task.Token, task.Enabled, desired,", row)
        self.assertIn("if (!_isPageActive || generation != _drawerNavigationGeneration) return;", row)
        self.assertIn("RefreshTaskListsAndCta();", row)
        self.assertNotIn("targetTask.Enabled =", row)
        self.assertIn("VM.ReleaseHomeQuickTasks();", method(self.code.replace("protected override void OnNavigatedFrom", "private void OnNavigatedFrom"), "OnNavigatedFrom"))
        self.assertNotIn("VM.Config.", self.code)
        self.assertIn("VM.CaptureHomeCalendar()", method(self.code, "ShowCalendarTasks"))
