using System.IO;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    bool ITaskPage.CanEdit => TaskEditable;
    bool ITaskPage.IsRunning => Current?.Active != null;
    IReadOnlyList<KeyValuePair<string, string>> ITaskPage.TimeoutActionItems => TimeoutActions.Items;
    IReadOnlyList<KeyValuePair<string, string>> ITaskPage.WaitModeItems => WaitModes.Items;
    bool ITaskPage.RdpEnabled => Current?.Profile?.Channels.Any(c => c.Enabled) == true;
    bool ITaskPage.IsRemoteRdpChannel(string channelId) => channelId.Length != 0 &&
        (TaskChannel(channelId)?.Host is not { } host || !RdpTargets.IsLocal(host));
    bool ITaskPage.ScriptPreferMirrorChyan => Current?.Profile?.ScriptMirror == true;
    async Task ITaskPage.SetScriptPreferMirrorChyanAsync(bool enabled, string correlation)
    {
        var basis = TaskCheck(TaskCurrentBasis().Revision);
        await TaskWriteAsync(basis, new("profile", Guid.NewGuid(), basis.Revision, "script-mirror",
            Enabled: enabled, Version: basis.Version));
        if (Current?.Profile?.ScriptMirror != enabled) throw new InvalidOperationException("后台没有确认镜像偏好。");
        // The refresh may also include another client's changes. A preference receipt
        // cannot advance the version of an existing task or calendar draft.
    }
    UpdateNetworkSettings ITaskPage.CaptureUpdateNetworkSettings() => App.Settings.CaptureUpdateNetworkSettings();
    IReadOnlyList<ProcessSnapshotEntry> ITaskPage.CandidateProcessesFor(string? taskName) =>
        ProcessHelper.SnapshotProcesses().Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Name).ToArray();
    Task ITaskPage.ExportGuiImageProfileAsync(string output, string imagePath, string process, string title,
        int width, int height, bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation) =>
        GuiProfileArtifactStore.ExportImageProfileAsync(output, imagePath, process, title, width, height, annotated, marks, correlation, createOnly: true);
    GuiProfileArtifactStore.ScreenshotSaveResult ITaskPage.SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced) =>
        GuiProfileArtifactStore.SaveScreenshotProfile(snapshot, x, y, diagnosticId, commit, isReferenced, draftOnly: true);
    void ITaskPage.Navigate(string target) => Navigate(target);
    void ITaskPage.AppendLog(string message) => Report(message);
    void ITaskPage.OpenDirectory(string path)
    {
        if (!Directory.Exists(path)) throw new InvalidOperationException("所选目录不存在。");
        using var folder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }
}
