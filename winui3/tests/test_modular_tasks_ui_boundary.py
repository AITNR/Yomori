"""Offline checks for the task editor, Host package flow and isolated file operations."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
MODELS = APP / "ViewModels"
BACKEND = APP.parent / "Yomori.Infrastructure.Windows"


def ordered(body, *steps):
    start = 0
    for step in steps:
        pos = body.find(step, start)
        if pos < 0:
            raise AssertionError(f"missing or out of order: {step}")
        start = pos + len(step)


class TaskPageBoundaryChecks(unittest.TestCase):
    def test_manual_installer_only_opens_the_confirmed_host_directory(self):
        page = read_csharp(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
        flow = method(page, "TransferScriptAsync")
        manual = flow[flow.index('if (result.Phase == "manual")'):flow.index('if (!update && result.Phase')]
        ordered(manual, "var paths = await VM.PackageEntriesAsync(result);",
                "if (!CurrentTarget() || paths.Length != 1) return;",
                'await ShowScriptPackageDialogAsync("需要手动安装", result.Message, "关闭", "打开保存目录")',
                "== ContentDialogResult.Primary && CurrentTarget()) VM.OpenDirectory(paths[0]);", "return;")
        for old in ("Process.Start(", "OpenManualInstaller(", "OpenManualScriptInstaller("):
            self.assertNotIn(old, page)
        self.assertNotIn("SetCatalogScriptPath(", manual)
        entries = " ".join(read_csharp(MODELS / "HostPageModels.Tasks.Packages.cs").split())
        ordered(entries, "ITaskPage.PackageEntriesAsync(", "Current?.Package?.Operation != package.Operation",
                'Target: "package"', "Instance: package.Operation", "reply.Position.Epoch != basis.Epoch",
                "Current?.Package?.Operation != package.Operation", "payload.Digest != TaskEditorWire.Digest(payload.Bytes)",
                "TaskEditorWire.Unpack<string[]>", "!Path.IsPathFullyQualified(p)")
        peer = method(read_csharp(APP.parent / "Yomori.Host/HostState.TaskEditor.cs"), "ReadTaskEditor")
        ordered(peer, 'command.Target == "package"', 'command.Instance != package.Operation',
                'package.Phase == "manual"', 'Path.Combine(_workspace.Scripts, "packages", "Installers")',
                'TaskEditorWire.Pack(paths)')
        scripts = read_csharp(MODELS / "HostPageModels.Tasks.Scripts.cs")
        ordered(scripts, "ITaskPage.OpenDirectory(", "!Directory.Exists(path)", "Process.Start(")
        stage = method(read_csharp(APP / "Services/ScriptPackageInstall.cs"), "StageAsync")
        ordered(stage, "!ScriptPackageService.IsWindowsExecutable(installer)", 'Path.Combine(root, "Installers")',
                "!ScriptSetup.LocalPath(inbox)", "if (!File.Exists(target)) File.Move(installer, target);",
                'return "manual_required";', "if (!runnable)", "if (!Directory.Exists(target)) Directory.Move(extracted, target);",
                'return "manual_required";')
        self.assertNotIn("Process.Start(", stage)
        self.assertIn('resultCode == "manual_required" ? "manual"', method(read_csharp(BACKEND / "WorkspacePackages.cs"), "Start"))

    def test_persistence_sends_detached_draft_and_rechecks_late_input(self):
        page = read_csharp(VIEWS / "TaskEditorControl.xaml.cs")
        self.assertNotIn("new ConfigManager(", page)
        self.assertNotIn("CalendarPlans.Save", page)
        editor = read_csharp(VIEWS / "TaskWorkspacePage.Library.cs")
        self.assertNotIn("_library.Save(", editor)
        ordered(method(editor, "SaveLibraryAsync"), "!_form.CommitLibraryFields()", "await PersistDraftAsync()")
        ordered(method(editor, "PersistDraftAsync"), "await VM.SaveTaskAsync(_library);",
                "generation != _loadGeneration", "!ReferenceEquals(library, _library)",
                "_form.CommitLibraryFields()", "_library.IsDirty || _form.PendingLibraryInput", "return false;",
                'Inform("任务已保存"')
        model = " ".join(read_csharp(MODELS / "HostPageModels.Tasks.cs").split())
        ordered(model, "ICalendarPage.SaveTaskAsync(", "TaskCheck(library.Document.Revision, library)",
                "var submitted = editing.Clone();", "TaskEditorWire.Pack(submitted)", 'new("save", data)',
                "library.AcceptSaved(editing, submitted, reply.ObjectId, reply.Revision.Value)")

    def test_host_owns_staging_and_explicit_publication(self):
        page = read_csharp(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
        body = method(page, "TransferScriptAsync")
        for writer in ("Directory.CreateDirectory(", "Directory.Move(", "Directory.Delete(", "File.Move(", "File.Delete(",
                       "File.Write", "ScriptPackageWorkspace.Create(", "ScriptPackageTransfer.DownloadAsync("):
            self.assertNotIn(writer, page)
        ordered(body, "if (update && await ShowScriptPackageDialogAsync(", "if (!CurrentTarget()) return;",
                "await VM.ManagePackageAsync(project.Id, selected, null, progress, transfer.Token)",
                'if (result.Phase == "preview")', "await ShowScriptPackageDialogAsync(",
                "!= ContentDialogResult.Primary || !CurrentTarget()) return;",
                "await VM.ManagePackageAsync(project.Id, selected, result, progress, transfer.Token)",
                'if (!update && result.Phase is "installed" or "updated" or "checked"', "await VM.PackageEntriesAsync(result)",
                "await ChooseScriptEntryAsync(", "if (path == null || !CurrentTarget()) return;",
                "SetCatalogScriptPath(task, library, project, path);")
        start = method(read_csharp(BACKEND / "WorkspacePackages.cs"), "Start")
        ordered(start, "selected != preview.Selected", "command.Instance != preview.Id", "command.Version != preview.Version",
                "install && !canReplace", "EntryDigest(current[0].Path) == preview.Digest", "if (!Valid()) throw",
                "ScriptPackageInstall.StageAsync(", "ScriptPackageTransfer.DownloadAsync(",
                "recheckInstalled: path => path == preview.Installed?.Path && Valid()", "if (published) workspace.RefreshManaged()")
        stage = method(read_csharp(APP / "Services/ScriptPackageInstall.cs"), "StageAsync")
        ordered(stage, "Directory.CreateDirectory(stage)", "await download(archive)", "token.ThrowIfCancellationRequested()",
                "SHA256.HashDataAsync(", "ScriptPackageService.ExtractAsync(", "!await stillValid()", "roots.Count != 1",
                "!recheckInstalled(installed)", "ScriptPackageService.ApplyArchiveUpdate(", "Directory.Move(extracted, folder)")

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
        page = read_csharp(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
        body = method(page, "TransferScriptAsync")
        stage = method(read_csharp(APP / "Services/ScriptPackageInstall.cs"), "StageAsync")
        ordered(stage, "ScriptPackageService.ApplyArchiveUpdate(", "catch (ScriptPackageService.UpdateRollbackException)",
                "keep = true; throw;", "finally", "if (!keep && Directory.Exists(stage))",
                "Directory.Delete(stage, recursive: true)")
        start = method(read_csharp(BACKEND / "WorkspacePackages.cs"), "Start")
        ordered(start, "catch (Exception error)", "if (published)", 'Phase = "uncertain"',
                'error is ScriptPackageService.UpdateRollbackException ? "uncertain" : "failed"')
        package = " ".join(read_csharp(MODELS / "HostPageModels.Tasks.Packages.cs").split())
        ordered(package, "catch (OperationCanceledException) when (ct.IsCancellationRequested)",
                "p.Operation == command.Operation", 'new("package-cancel", Instance: command.Operation', 'basis.Epoch')
        service = read_csharp(APP / "Application/Editing/ScriptPackageWorkspace.cs")
        self.assertIn("KeepWorkspace ? Task.CompletedTask : Task.Run(() =>", service)
        cleanup = method(service, "CleanupAsync") if "CleanupAsync() {" in service else service[service.index("CleanupAsync()") : service.index("private void RequireOwnership()")]
        self.assertLess(cleanup.index("RequireOwnership();"), cleanup.index("_files.DeleteTree(_stage);"))
        self.assertIn("Directory.Delete(path, recursive: true)", read_csharp(APP / "Services/ScriptWorkspaceFiles.cs"))
        self.assertIn("if (ReferenceEquals(_scriptTransfer, transfer))", body)
        ordered(body, "bool CurrentTarget() => !transfer.IsCancellationRequested && IsCurrentPage(generation)",
                "IsEditorTarget(task)", "ReferenceEquals(transfer, _scriptTransfer)", "task.ScriptPath == original",
                "task.ScriptProjectId == project.Id", "LibraryEnvironment == environment", "!ScriptRunsOnRemoteHost(task)")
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
