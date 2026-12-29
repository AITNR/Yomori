using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal GuiProfileArtifactStore.ScreenshotSaveResult SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced) =>
        GuiProfileArtifactStore.SaveScreenshotProfile(snapshot, x, y, diagnosticId, commit, isReferenced);

    internal Task ExportGuiImageProfileAsync(string output, string imagePath, string process, string title,
        int width, int height, bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation) =>
        GuiProfileArtifactStore.ExportImageProfileAsync(output, imagePath, process, title, width, height, annotated, marks, correlation);

    internal void OpenManualScriptInstaller(string installerPath, string correlation) =>
        ScriptPackageService.OpenManualInstaller(installerPath, correlation);

    // Only the explicit UI persistence selftest calls this. Do not expose the live ConfigManager or
    // the shared AppConfig/lists to TasksPage. This returns a detached snapshot of what is on disk.
    internal IReadOnlyList<TaskConfig> ReadPersistedTaskSnapshotForSelfTest() =>
        new ConfigManager(Path.Combine(AppPaths.BaseDir, AppPaths.ConfigFileName)).Load().Tasks
            .Select(task => task.Clone()).ToArray();
}
