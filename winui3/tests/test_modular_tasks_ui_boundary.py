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

    def test_package_workspace_owns_staging_and_explicit_publication(self):
        page = read_csharp(VIEWS / "TasksPage.ScriptCatalog.cs")
        body = method(page, "TransferScriptAsync")
        for writer in ("Directory.CreateDirectory(", "Directory.Move(", "Directory.Delete(", "File.Move(", "File.Delete(", "File.Write"):
            self.assertNotIn(writer, page)
        steps = ["if (confirmation != ContentDialogResult.Primary) return;",
                 "if (folder is null || !CanContinue()) return;",
                 "workspace ??= ScriptPackageWorkspace.Create(folder, correlation);",
                 "workspace.PrepareDownload(package);", "await DownloadScriptCandidateAsync(",
                 "if (!result.Ok)", "workspace.IdentifyMirrorPackage(project, package.Version);"]
        self.assertEqual([body.index(x) for x in steps], sorted(body.index(x) for x in steps))
        steps = ["await ChooseScriptEntryAsync(", "if (path is not null && CanContinue() && !token.IsCancellationRequested)",
                 "workspace.PublishChosenEntry(package, path, token);", "SetCatalogScriptPath(task, library, project, entry);"]
        self.assertEqual([body.index(x) for x in steps], sorted(body.index(x) for x in steps))
        self.assertIn("workspace.PublishDownloadedInstaller(package, token);", body)
        self.assertIn("if (!workspace!.IsInstaller(package)) throw", body)
        self.assertIn("workspace.ApplyArchiveUpdateAsync(project, package, installedEntry, token)", body)

    def test_package_workspace_does_not_overwrite_or_claim_existing_staging(self):
        service = read_csharp(APP / "Application/Editing/ScriptPackageWorkspace.cs")
        create = method(service, "Create")
        steps = ["File.Exists(stage) || Directory.Exists(stage)", 'throw new IOException("脚本下载临时目录已存在。")',
                 "Directory.CreateDirectory(stage);", "FileMode.CreateNew", "workspace.RequireOwnership();", "return workspace;"]
        self.assertEqual([create.index(x) for x in steps], sorted(create.index(x) for x in steps))
        self.assertNotIn("overwrite:", service)
        self.assertNotIn("Process.Start(", service)
        adapter = read_csharp(APP / "Services/ScriptWorkspaceFiles.cs")
        self.assertIn("new(File.Move, Directory.Move,", adapter)
        self.assertNotIn("overwrite:", adapter)
        self.assertIn("files ?? ScriptWorkspaceFiles.Local", create)
        for name, move in (("PublishDownloadedInstaller", "_files.MoveFile("),
                           ("PublishExtractedInstaller", "_files.MoveFile("),
                           ("PublishOneDragonBundle", "_files.MoveDirectory("),
                           ("PublishChosenEntry", "_files.MoveDirectory(")):
            body = method(service, name)
            self.assertLess(body.index("cancellationToken.ThrowIfCancellationRequested();"), body.index(move), name)
            self.assertLess(body.index("AvailableDownloadPath("), body.index(move), name)
        self.assertIn("RequireExtractedEntry(entry)", method(service, "PublishChosenEntry"))
        self.assertIn("StringComparison.OrdinalIgnoreCase", method(service, "RequireExtractedEntry"))
        self.assertIn("Path.GetFileName(name) != name", method(service, "FileName"))
        self.assertIn("if (File.Exists(target) || Directory.Exists(target))", method(service, "AvailableDownloadPath"))

    def test_package_workspace_failed_update_keeps_original_recovery_directory(self):
        page = read_csharp(VIEWS / "TasksPage.ScriptCatalog.cs")
        body = method(page, "TransferScriptAsync")
        self.assertIn("ex is ScriptPackageService.UpdateRollbackException && workspace is not null) workspace.KeepWorkspace = true;", body)
        self.assertIn("if (!token.IsCancellationRequested && workspace is { HasDownload: true })", body)
        self.assertIn("workspace.PreserveFailedDownload()", body)
        self.assertIn("workspace.KeepWorkspace = true;", body)
        self.assertIn("if (workspace is not null && !workspace.KeepWorkspace)", body)
        self.assertIn("await workspace.CleanupAsync();", body)
        service = read_csharp(APP / "Application/Editing/ScriptPackageWorkspace.cs")
        self.assertIn("KeepWorkspace ? Task.CompletedTask : Task.Run(() =>", service)
        cleanup = method(service, "CleanupAsync") if "CleanupAsync() {" in service else service[service.index("CleanupAsync()") : service.index("private void RequireOwnership()")]
        self.assertLess(cleanup.index("RequireOwnership();"), cleanup.index("_files.DeleteTree(_stage);"))
        self.assertIn("Directory.Delete(path, recursive: true)", read_csharp(APP / "Services/ScriptWorkspaceFiles.cs"))
        self.assertIn("if (ReferenceEquals(_scriptTransfer, transfer))", body)
        self.assertIn("IsCurrentPage(generation) && ReferenceEquals(_scriptTransfer, transfer)", page)
        offer = method(page, "OfferScriptDownloadPageAsync")
        self.assertIn("var generation = _loadGeneration;", offer)
        self.assertIn("result == ContentDialogResult.Primary && IsCurrentPage(generation)", offer)

    def test_package_workspace_verifies_ownership_before_any_recursive_cleanup(self):
        service = read_csharp(APP / "Application/Editing/ScriptPackageWorkspace.cs")
        create = method(service, "Create")
        for token in ("Guid.TryParseExact(correlation,", "Guid.NewGuid().ToString(", "RequireDirectChild(folder, stage);",
                      "RequireOrdinaryDirectory(folder);", "RequireOrdinaryDirectory(stage);", "entries.MoveNext()",
                      "FileMode.CreateNew, FileAccess.Write, FileShare.None", "workspace.RequireOwnership();"):
            self.assertIn(token, create)
        owner = method(service, "RequireOwnership")
        for token in ("RequireDirectChild(_folder, _stage);", "RequireOrdinaryDirectory(_folder);", "RequireOrdinaryDirectory(_stage);",
                      "RequireDirectChild(_stage, _ownerMarker);", "FileAttributes.ReparsePoint", "owner.Length != bytes.Length",
                      "owner.ReadExactly(actual);", "actual.AsSpan().SequenceEqual(bytes)"):
            self.assertIn(token, owner)
        self.assertIn("FileAttributes.ReparsePoint", method(service, "RequireOrdinaryDirectory"))
        self.assertIn("Path.GetDirectoryName(fullChild)", method(service, "RequireDirectChild"))
