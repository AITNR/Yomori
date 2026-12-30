"""Offline source and fixture checks. Behavioral tests run in RunnerMemoryChecks on Windows."""
from collections import Counter
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
RUNNER = WINUI / "tests/RunnerMemoryChecks"
COORDINATOR = APP / "Application/Configuration/ConfigSaveCoordinator.cs"
STATE = APP / "Services/ConfigAutoSaver.cs"
MANAGER = APP / "Services/ConfigManager.cs"
CHECKS = RUNNER / "TaskEditingChecks.cs"
VM = APP / "ViewModels/MainViewModel.cs"


def read(path):
    return path.read_text(encoding="utf-8-sig")


class ModularSaveChecks(unittest.TestCase):
    def test_runner_compiles_real_save_path_and_runs_every_case(self):
        project = ET.parse(RUNNER / "RunnerMemoryChecks.csproj")
        linked = Counter()
        for item in project.findall(".//Compile[@Include]"):
            for pattern in item.get("Include").replace("\\", "/").split(";"):
                linked.update(path.resolve() for path in RUNNER.glob(pattern))
        for path in (CHECKS, COORDINATOR, STATE, MANAGER):
            self.assertEqual(linked[path], 1, path.name)
        program = read(RUNNER / "Program.cs").split("var tests =", 1)[1].split("foreach (var test in tests)", 1)[0]
        self.assertEqual(program.count("TaskEditingChecks.Run();"), 1)
        checks = read(CHECKS)
        cases = re.findall(r"^    private static void (\w+)\(\)", checks, re.M)
        run = checks.split("public static void Run()", 1)[1].split("private static void SuccessfulToggle", 1)[0]
        self.assertTrue(cases)
        self.assertEqual(Counter(cases), Counter(re.findall(r"\b(\w+)\(\);", run)) & Counter({case: 2 for case in cases}))

    def test_save_state_is_owner_thread_only_and_does_not_schedule_retries(self):
        state = read(STATE)
        coordinator = read(COORDINATOR)
        self.assertRegex(state, r"const int DefaultDelayMs\s*=\s*600;")
        self.assertNotRegex(state + coordinator, r"\b(?:Timer|DispatcherQueueTimer|Thread|Task\.Run|Task\.Delay|Microsoft\.UI)\b")
        self.assertIn("!IsApplying && MarkEdited(", state)
        self.assertIn("ReferenceEquals(_active, attempt)", state)
        self.assertIn("_pending.Version <= attempt.Version", state)
        self.assertNotIn("_state.Clear(", coordinator)
        self.assertNotRegex(coordinator, r"\b(?:while|do)\b")
        vm = read(APP / "ViewModels/MainViewModel.ConfigSaving.cs")
        self.assertIn("IConfigSaveHost.AutoSaver => _autoSaver", vm)
        self.assertIn("IConfigSaveHost.RunOnConfigThread", vm)
        self.assertIn("_dispatcher.HasThreadAccess", vm)
        self.assertIn("RunOnUiThreadAsync(", vm)
        self.assertIn("_host.RunOnConfigThread(", coordinator)

    def test_single_file_commit_and_publication_order(self):
        coordinator, commit = read(COORDINATOR).split("internal static class ConfigFileCommit", 1)
        self.assertEqual(coordinator.count("_host.SaveConfigNow("), 1)
        self.assertLess(coordinator.index("_state.EndApply(attempt, saved)"), coordinator.index("_host.ConfigSavedHandlers"))
        self.assertIn("handlers.GetInvocationList()", coordinator)
        self.assertIn('"config.saved-subscriber"', coordinator)
        self.assertEqual(commit.count("manager.Save("), 1)
        ordered = ["syncStartup?.Invoke()", "var snapshot = ConfigManager.SnapshotForSave(config)",
                   "config.Rdp.Channels.Zip(snapshot.Rdp.Channels)", "snapshot.Rdp.AssignMissingAgentPorts()",
                   "manager.Save(snapshot, correlation)", "PublishAgentPorts(config, pending, correlation)",
                   "live.AgentPort != 0", "rdp.Channels.Contains(live)", "live.AgentPort = saved.AgentPort"]
        self.assertNotIn("config.Tasks", commit)
        offsets = [commit.index(step) for step in ordered]
        self.assertEqual(offsets, sorted(offsets))
        self.assertNotRegex(coordinator + commit, r"\b(?:File|FileStream|JsonSerializer|Registry|WindowsStartupService)\b")
        self.assertIn("File.Move(temp, ConfigPath, overwrite);", read(MANAGER))

    def test_production_saves_share_one_writer_and_publish_once(self):
        vm = read(VM)
        self.assertEqual(vm.count("SaveConfigNow("), 1)
        self.assertEqual(vm.count("ConfigFileCommit.Write("), 1)
        self.assertIn("IConfigSaveHost.ConfigSavedHandlers => ConfigSaved;", vm)
        self.assertNotRegex(vm, r"ConfigSaved\s*(?:is|\?|\.|\()|_autoSaver\.(?:Clear|BeginApply|EndApply)\(")
        self.assertIn("ConfigSaveCoordinator.SaveNow(announce: true, correlation: correlation", vm)
        self.assertIn("ConfigSaveCoordinator.TrySaveEdit(operation, correlation, apply, rollback, syncStartup)", vm)
        model = vm.split("private string? SaveTaskLogModelSettings(", 1)[1].split("\n    }", 1)[0]
        self.assertLess(model.index("TrySaveEdit("), model.index("TaskLogModel.SetEnabled("))
        self.assertIn("Config.UseTaskLogModel = previous;", model)
        self.assertIn("Config.UseTaskLogModelForErrors = previousErrors;", model)
        imported = vm.split('stage = "config.import-save";', 1)[1].split("if (!saved) throw", 1)[0]
        self.assertLess(imported.index("RunOnUiThreadAsync("), imported.index("ConfigSaveCoordinator.SaveNow(announce: false"))
        self.assertIn("if (!saved) ScheduleAutoSave();", imported)
        fallback = vm.split("internal async Task OfferFreeRdpFallbackAsync(", 1)[1].split(
            "public MstscaxCaptureSession? GetOrCreateCaptureSession(", 1)[0]
        self.assertLess(fallback.index("ClientModes.Embedded"), fallback.index("ClientModes.MstscaxCapture"))
        save_gate = fallback.split("ConfigSaveCoordinator.TrySaveAnnouncedEdit(", 1)[1]
        self.assertLess(save_gate.index("return;"), save_gate.index("TryCloseMstscaxChannel(channelId, target)"))
        self.assertLess(save_gate.index("TryCloseMstscaxChannel(channelId, target)"),
                        save_gate.index("ConnectChannelSurfaceCore(channel, closeExistingMstscax: false)"))
        host = vm.split("bool IConfigSaveHost.SaveConfigNow(", 1)[1].split("\n    }", 1)[0]
        self.assertIn("syncStartup ? () => WindowsStartupService.Apply(Config.WindowsStartup, id) : null", host)
        self.assertLess(host.index("ConfigFileCommit.Write("), host.index("_agentSessions.ReconcileBindings("))
        self.assertNotIn("return false;", host.split("_windowPreferencesPending = false;", 1)[1])
        self.assertIn("finally { _applyingConfig = false; }", host)

    def test_timer_dispatch_and_exit_share_state(self):
        vm = read(VM)
        self.assertIn("ConfigSaveCoordinator.ApplyPending(flush: true);", vm)
        self.assertIn("ConfigSaveCoordinator.ApplyPending();", vm)
        self.assertIn("timer.IsRepeating = false;", vm)
        self.assertIn("TimeSpan.FromMilliseconds(_autoSaver.DelayMs)", vm)
        self.assertIn("if (!_autoSaveScheduled", vm)
        schedule = vm.split("private void ScheduleAutoSave()", 1)[1].split("\n    }", 1)[0]
        self.assertLess(schedule.index("_dispatcher.HasThreadAccess"), schedule.index("_applyingConfig"))
        self.assertLess(schedule.index("_autoSaver.DeferEdit()"), schedule.index("!EnqueueUi("))
        self.assertIn("if (_autoSaver.AcceptDeferredEdit()) RestartAutoSaveTimer();", vm)
        coordinator = read(COORDINATOR)
        self.assertLess(coordinator.index("_state.AcceptDeferredEdit();"), coordinator.index("result = save();"))

    def test_legacy_movement_entries_delegate_without_target_bypass(self):
        page = read(APP / "Views/DailyOrchestrationPage.Channels.cs")
        self.assertIn("CalendarEntryRules.TryMoveAcross(slot, from.Channel, from.EntryIndex, target)", page)
        rules = read(APP / "Models/CalendarEntryRules.cs")
        self.assertIn("TryMoveAcross(", rules)
        self.assertIn("WaitTimings.IsBeforeConnect", rules)
        self.assertNotIn("MoveTaskAcrossScopes", read(VM))

    def test_window_flush_survives_page_commit_exception(self):
        method = read(APP / "Views/MainWindow.xaml.cs").split("private void TryFlushAutoSave()", 1)[1].split("\n    }", 1)[0]
        self.assertEqual(method.count("CommitAndFlushBeforeLeaving();"), 1)
        self.assertEqual(method.count("VM.FlushAutoSave();"), 1)
        page, flush = method.split("VM.FlushAutoSave();")
        self.assertRegex(page, r"(?s)catch \(Exception error\).*?\}\s*(?://[^\n]*\n\s*)?try\s*\{\s*$")
        self.assertIn("catch (Exception error)", flush)
        self.assertIn('"config.flush-on-window-transition"', flush)

    def test_preferences_import_and_export_cannot_rebuild_queue_or_swap_referenced_account(self):
        vm = read(VM)
        upload = vm.split("public async Task ImportConfigAsync()", 1)[1].split("private void EnsureImportedChannelsPreserveCalendarTargets",1)[0]
        self.assertIn('string.Equals(p.Name, "tasks", StringComparison.OrdinalIgnoreCase)', upload)
        self.assertNotIn("LegacyQueueRetirement.ImportSelected(", upload)
        self.assertLess(upload.index("EnsureImportedChannelsPreserveCalendarTargets(imported.Rdp)"),
                        upload.index("ApplyImportedRdp(imported.Rdp)"))
        guard = vm.split("private void EnsureImportedChannelsPreserveCalendarTargets",1)[1].split("private void ApplyImportedRdp",1)[0]
        self.assertIn("referenced.Contains(imported.Id)", guard)
        self.assertIn("plan.Prompt.References.Count == 0", guard)
        self.assertIn("targets.Length != 1", guard)
        self.assertIn("targets[0].Host, existing.Host", guard)
        self.assertIn("targets[0].User, existing.User", guard)
        self.assertIn("LegacyQueueRetirement.RemoveRetiredProperties(exported)", vm)

    def test_round_trip_fixture_exercises_actual_migrations_and_missing_fields(self):
        program = read(RUNNER / "Program.cs")
        sample = program.split('const string legacyWithComments = """', 1)[1].split('""";', 1)[0]
        self.assertIn('"game_window_keywords"', sample)
        self.assertIn('"start_process"', sample)
        self.assertNotIn('"window_keywords"', sample)
        self.assertNotIn('"launcher_process"', sample)
        manager = read(MANAGER)
        for old, current in (("game_window_keywords", "window_keywords"), ("start_process", "launcher_process")):
            self.assertIn(f'task["{current}"] = task["{old}"]!.DeepClone();', manager)
        self.assertIn("ConfigManager.ProjectHistoricalQueue(LegacyQueueSource.Capture(path).ParseObject())", program)
        fixture = read(RUNNER / "LegacyQueueRetirementChecks.cs")
        self.assertIn("RoundTrip(stop)", fixture)
        self.assertIn('File.ReadAllText(Path.Combine(result.Backup!, "config.v1.json")) == original', fixture)
        self.assertIn("UnknownV2IsNotOverwritten();", fixture)


if __name__ == "__main__":
    unittest.main()
