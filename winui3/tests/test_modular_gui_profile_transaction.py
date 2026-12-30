"""Offline guards on actual source transaction boundaries; no image/IO/C# execution."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"


class GuiProfileTransactionChecks(unittest.TestCase):
    def test_screenshot_assets_are_new_and_cleanup_is_owned_and_reference_aware(self):
        page = read_csharp(VIEWS / "TasksPage.SubtaskScreenshot.cs")
        service = read_csharp(APP / "Services/GuiProfileArtifactStore.cs")
        vm = " ".join(read_csharp(APP / "ViewModels/MainViewModel.TaskUiBoundary.cs").split())
        save = method(page, "SaveScreenshotPoint")
        self.assertNotIn("File.Write", save)
        self.assertNotIn("File.Delete", save)
        self.assertIn("VM.SaveSubtaskScreenshotProfile(snapshot, x, y, diagnosticId, profile =>", save)
        self.assertIn("return SaveSubtasksWithUndo(parent, updated, token: token);", save)
        self.assertIn("LibraryOwner is null ? LegacyTasks.IsProfileReferenced(parent, profile) :", save)
        self.assertIn("!IsEditorTarget(parent) ? null : parent.Subtasks.Any", save)
        self.assertIn("if (result.RetainedForSafety)", save)
        self.assertIn("draft.ProfilePath = result.ProfilePath;", save)
        self.assertIn("GuiProfileArtifactStore.SaveScreenshotProfile(snapshot, x, y, diagnosticId, commit, isReferenced);", vm)
        txn = method(service, "SaveScreenshotProfile")
        ordered = ["new FileStream(preview, FileMode.CreateNew", "previewCreated = true;", "marked.Save(stream, ImageFormat.Png);",
                   "new FileStream(profile, FileMode.CreateNew", "profileCreated = true;", "JsonSerializer.Serialize(stream, payload);",
                   "commitAttempted = true;", "saved = commit(profile);", "finally", "if (!saved)", "if (commitAttempted)",
                   "retained = isReferenced(profile) != false;", "retained = true;", "if (retained)",
                   "if (profileCreated) DeleteOwnedFile(profile,", "if (previewCreated) DeleteOwnedFile(preview,"]
        cursor = 0
        for token in ordered:
            cursor = txn.index(token, cursor) + len(token)
        self.assertIn('coordinateSpace = "windowRect"', " ".join((APP / "Services/GuiProfileArtifactStore.cs").read_text(encoding="utf-8").split()))
        self.assertNotIn("FileMode.Create,", txn)
        self.assertNotIn("File.Delete(", txn)

    def test_explicit_export_validates_then_publishes_completed_same_directory_file(self):
        page = read_csharp(VIEWS / "TasksPage.xaml.cs")
        compact = " ".join(page.split())
        self.assertIn("await DialogHelper.PickSaveFileAsync(", compact)
        self.assertIn("private Expander BuildGuiImageEditor(bool annotated,", compact)
        self.assertNotIn("private static Expander BuildGuiImageEditor", compact)
        self.assertIn("await VM.ExportGuiImageProfileAsync(output, selected,", compact)
        self.assertNotIn("File.WriteAllTextAsync(output,", compact)
        service = method(read_csharp(APP / "Services/GuiProfileArtifactStore.cs"), "ExportImageProfileAsync")
        ordered = ["Path.GetFullPath(output)", "Path.GetFullPath(imagePath)", "Path.GetExtension(fullOutput)",
                   "var directory = Path.GetDirectoryName(fullOutput)!;", "Path.Combine(directory,",
                   "new FileStream(temporary, FileMode.CreateNew", "temporaryCreated = true;", "SerializeAsync(",
                   "stream.FlushAsync()", "File.Move(temporary, fullOutput, overwrite: true);",
                   "temporaryCreated = false;", "if (temporaryCreated) DeleteOwnedFile(temporary,"]
        offsets = [service.index(x, (service.index("File.Move(") if x == "temporaryCreated = false;" else 0)) for x in ordered]
        self.assertEqual(offsets, sorted(offsets))
        self.assertNotIn("File.Delete(fullOutput)", service)
        self.assertNotIn("DeleteOwnedFile(fullOutput", service)
        self.assertNotIn("File.WriteAllText", service)
