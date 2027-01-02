"""Static boundaries for the explicitly authorized settings maintenance commands."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
PAGE = APP / "Views/SettingsPage.xaml.cs"
MAINTENANCE = APP / "Application/Configuration/SettingsMaintenanceCommands.cs"


class SettingsMaintenanceBoundaryChecks(unittest.TestCase):
    def test_maintenance_paths_and_effects_are_not_owned_by_the_page(self):
        page = read_csharp(PAGE)
        for operation in ("DiagnosticWatchdog.", "DiagnosticRun.Current", "DiagnosticBundle.ExportAsync(",
                          "RdpSessionService.AgentPayloadRoot", "TaskLogModelPackage.Current",
                          "TaskLogModelPackage.ImportAsync(", "ExternalLogStore.GetUsage(",
                          "ExternalLogStore.Prune(", "ExternalLogStore.PreferredRoot(", "VM.TrySaveEdit("):
            self.assertNotIn(operation, page)
        source = read_csharp(MAINTENANCE)
        for operation in ("DiagnosticWatchdog.SetEnabledAsync(enabled, window)", "DiagnosticRun.Current",
                          "AppPaths.LogDir", "RdpSessionService.AgentPayloadRoot", "DiagnosticBundle.ExportAsync(destination, logDir, dataDir",
                          "TaskLogModelPackage.ImportAsync(explicitlyPickedArchive)", "ExternalLogStore.GetUsage(correlation)",
                          "ExternalLogStore.Prune(displayedKeepFiles, correlation)", "ExternalLogStore.PreferredRoot()"):
            self.assertIn(operation, source)
        self.assertNotIn("Microsoft.UI", source)

    def test_explicit_picker_cancellation_and_generation_precede_maintenance(self):
        page = read_csharp(PAGE)
        for fn, tokens in (("OnExportDiagnostic", ["await DialogHelper.PickSaveFileAsync(",
                      "if (destination is null || !IsCurrentLoad(generation)) return;",
                      "await SettingsMaintenanceCommands.ExportDiagnosticAsync(lease, destination);"]),
                      ("OnImportTaskLogModel", ["await DialogHelper.PickOpenFileAsync(",
                      "if (string.IsNullOrEmpty(path) || !IsCurrentLoad(generation)) return;",
                      'await VM.MaintenanceAsync("model", path)'])):
            body = method(page, fn)
            self.assertEqual([body.index(t) for t in tokens], sorted(body.index(t) for t in tokens))
        prune = method(page, "OnExternalLogPrune")
        self.assertIn("sender is not Button { IsEnabled: true }", prune)
        self.assertIn("VM.CaptureSettingsUiSnapshot().ExternalLogKeepFiles", prune)
        self.assertIn("PruneExternalLogsAsync(lease, keep, button, DispatcherQueue, _loadGeneration)", prune)
        self.assertIn('SettingsMaintenanceCommands.TryBegin(MaintenanceAction.ExternalLogPrune)', prune)
        cleanup = method(page, 'PruneExternalLogsAsync')
        self.assertIn('await VM.MaintenanceAsync("prune", keep.ToString())', cleanup)
        self.assertIn('!IsCurrentLoad(generation) || !lease.IsLatest', cleanup)
        model = read_csharp(APP / 'ViewModels/HostPageModels.Settings.Network.cs')
        self.assertIn('ConfirmSettingsRequestAsync(now, action, value', model)
        host = method(read_csharp(APP.parent / 'Yomori.Host/HostState.Settings.cs'), 'SettingsRequestAsync')
        for before, after in [('approval.Peer != peer', 'SettingsLogUsage(keep)'),
                              ('keep == _config.Preferences.ExternalLogKeepFiles', 'SettingsLogUsage(keep)'),
                              ('Workspace.CheckPath(value)', 'await TaskLogModelPackage.PrepareImportAsync(value, wait)'),
                              ('await TaskLogModelPackage.PrepareImportAsync(value, wait)', 'if (!CurrentImport())'),
                              ('await stopping;', 'prepared.Commit(wait)')]:
            self.assertLess(host.index(before), host.index(after))

    def test_models_and_dump_read_back_live_not_intent(self):
        page = read_csharp(PAGE)
        dump = method(page, "OnHangDumpToggled")
        self.assertIn("toggle.IsOn = SettingsMaintenanceCommands.ReadWatchdog().Enabled", dump)
        model = method(page, "RefreshTaskLogModelSettings")
        self.assertIn("TaskLogModelToggle.IsOn = snapshot.Enabled", model)
        self.assertIn("TaskLogModelErrorToggle.IsOn = snapshot.ErrorsEnabled", model)
        source = read_csharp(MAINTENANCE)
        self.assertIn("installed && TaskLogModel.Enabled, installed && TaskLogModel.ErrorsEnabled", source)

    def test_application_lease_protects_reloaded_or_recreated_page(self):
        source = read_csharp(MAINTENANCE)
        claim = method(source, "TryBegin")
        self.assertIn("if (Owners[(int)action] is not null) return null;", claim)
        self.assertIn("Owners[(int)action] = lease;", claim)
        owner = method(source, "RequireOwner")
        self.assertIn("!ReferenceEquals(Owners[(int)action], lease)", owner)
        release = method(source, "Release")
        self.assertIn("if (!ReferenceEquals(Owners[(int)lease.Action], lease)) return;", release)
        self.assertIn("Owners[(int)lease.Action] = null;", release)
        self.assertIn("if (Interlocked.Exchange(ref _released, 1) == 0) Release(this);", source)
        page = read_csharp(PAGE)
        self.assertIn("SettingsMaintenanceCommands.BusyChanged += OnMaintenanceBusyChanged;", page)
        self.assertIn("SettingsMaintenanceCommands.BusyChanged -= OnMaintenanceBusyChanged;", page)
        sync = method(page, "SyncMaintenanceBusyControls")
        for action in ("Watchdog", "ExternalLogPrune"):
            self.assertIn("!SettingsMaintenanceCommands.IsBusy(MaintenanceAction." + action + ")", sync)
        self.assertIn("var exporting = SettingsMaintenanceCommands.IsBusy(MaintenanceAction.DiagnosticExport);", sync)
        self.assertIn("ExportDiagnosticButton.IsEnabled = !exporting;", sync)
        self.assertIn("!exporting && DiagnosticExportStatus.Text is (DiagnosticExportPending or DiagnosticExportCollecting)", sync)
        self.assertIn("DiagnosticExportStatus.Text = string.Empty;", sync)
        self.assertIn("SyncWatchdogSnapshotStatus();", method(page, "OnMaintenanceBusyChanged"))
        watchdog = method(page, "SyncWatchdogSnapshotStatus")
        self.assertIn("HangDumpToggle.IsOn = snapshot.Enabled;", watchdog)
        self.assertIn(': "已关闭转储。";', watchdog)
        for name, action in (("OnHangDumpToggled", "Watchdog"), ("OnExportDiagnostic", "DiagnosticExport"),
                             ("PruneExternalLogsAsync", "ExternalLogPrune")):
            body = method(page, name)
            self.assertIn("lease.Dispose();", body, name)
            self.assertIn("!lease.IsLatest || SettingsMaintenanceCommands.IsBusy(MaintenanceAction." + action, body)
            self.assertLess(body.index("lease.Dispose();"), body.index("!lease.IsLatest"), name)
        self.assertIn("RequireOwner(lease, MaintenanceAction.Watchdog);", source)
        self.assertIn("RequireOwner(lease, MaintenanceAction.DiagnosticExport);", source)
        self.assertIn("RequireOwner(lease, MaintenanceAction.ExternalLogPrune);", source)
