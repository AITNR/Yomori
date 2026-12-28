"""Offline source gates for the first TasksPage business-API separation slice."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"


class TaskPageBoundaryChecks(unittest.TestCase):
    def test_manual_installer_requires_original_dialog_and_vm_command(self):
        page = read_csharp(VIEWS / "TasksPage.ScriptCatalog.cs")
        command = method(page, "ShowManualScriptInstallationAsync")
        ordered = ["await DialogHelper.ShowAsync(", "await DialogHelper.ToUiThreadAsync(window, correlation)",
                   "if (action != ContentDialogResult.Primary || !canContinue()) return;",
                   "VM.OpenManualScriptInstaller(installerPath, correlation);"]
        offsets = [command.index(x) for x in ordered]
        self.assertEqual(offsets, sorted(offsets))
        self.assertNotIn("Process.Start(", page)
        vm = " ".join(read_csharp(APP / "ViewModels/MainViewModel.TaskUiBoundary.cs").split())
        self.assertIn("OpenManualScriptInstaller(string installerPath, string correlation) => "
                      "ScriptPackageService.OpenManualInstaller(installerPath, correlation);", vm)
        service = method(read_csharp(APP / "Services/ScriptPackageService.cs"), "OpenManualInstaller")
        ordered = ["if (!File.Exists(installerPath)) throw", "if (!IsWindowsExecutable(installerPath, correlation)) throw",
                   "Process.Start(new ProcessStartInfo(installerPath)", "UseShellExecute = true",
                   "WorkingDirectory = Path.GetDirectoryName(installerPath)!", "FailureLog.Write("]
        offsets = [service.index(x) for x in ordered]
        self.assertEqual(offsets, sorted(offsets))

    def test_persistence_selftest_uses_detached_disk_snapshot_not_live_config(self):
        page = read_csharp(VIEWS / "TasksPage.xaml.cs")
        self.assertNotIn("new ConfigManager(", page)
        self.assertEqual(page.count("vm.ReadPersistedTaskSnapshotForSelfTest()"), 1)
        vm = " ".join(read_csharp(APP / "ViewModels/MainViewModel.TaskUiBoundary.cs").split())
        self.assertIn("ReadPersistedTaskSnapshotForSelfTest() => new ConfigManager(Path.Combine(AppPaths.BaseDir, "
                      "AppPaths.ConfigFileName)).Load().Tasks .Select(task => task.Clone()).ToArray();", vm)
