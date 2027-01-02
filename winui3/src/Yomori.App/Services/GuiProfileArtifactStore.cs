using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>Owns only the files created by the current GUI profile operation; never references a page.</summary>
internal static partial class GuiProfileArtifactStore
{
    internal readonly record struct Marker(double X, double Y);
    internal readonly record struct ScreenshotSaveResult(bool Saved, string ProfilePath, string Error, bool RetainedForSafety,
        ReplayDraft? Asset = null);

    internal static ScreenshotSaveResult SaveScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced,
        bool draftOnly = false)
    {
        var directory = Path.Combine(AppPaths.BaseDir, "gui_profiles");
        var profile = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        var preview = Path.ChangeExtension(profile, ".preview.png");
        var image = snapshot.Image;
        var saved = false;
        var previewCreated = false;
        var profileCreated = false;
        var commitAttempted = false;
        var retained = false;
        var error = string.Empty;
        var stage = "create-profile-directory";
        try
        {
            stage = "render-marker";
            var (windowX, windowY) = snapshot.ToWindowRelative(x, y);
            var payload = new
            {
                version = 2,
                window = new { process = snapshot.Process + ".exe", titleContains = snapshot.Title },
                imageSize = new { w = snapshot.WindowBounds.Width, h = snapshot.WindowBounds.Height },
                coordinateSpace = "windowRect",
                steps = new[] { new { kind = "annotated", xRel = windowX, yRel = windowY, ms = 0 } }
            };
            var ratio = Math.Min(1.0, 960.0 / Math.Max(image.Width, image.Height));
            using var marked = new Bitmap(image, Math.Max(1, (int)(image.Width * ratio)),
                Math.Max(1, (int)(image.Height * ratio)));
            using (var graphics = Graphics.FromImage(marked))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var left = (float)(marked.Width * x - 6);
                var top = (float)(marked.Height * y - 6);
                graphics.FillEllipse(Brushes.Red, left, top, 12, 12);
                graphics.DrawEllipse(Pens.White, left, top, 12, 12);
            }
            if (draftOnly)
            {
                using var bytes = new MemoryStream();
                marked.Save(bytes, ImageFormat.Png);
                var asset = new ReplayDraft(Guid.NewGuid(), JsonSerializer.SerializeToUtf8Bytes(payload),
                    new Dictionary<Guid, byte[]>(), bytes.ToArray());
                saved = commit(asset.Leaf);
                return new(saved, asset.Leaf, string.Empty, false, asset);
            }
            Directory.CreateDirectory(directory);
            stage = "write-marker-preview";
            using (var stream = new FileStream(preview, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                previewCreated = true;
                marked.Save(stream, ImageFormat.Png);
            }
            stage = "write-profile";
            using (var stream = new FileStream(profile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                profileCreated = true;
                JsonSerializer.Serialize(stream, payload);
            }
            stage = "save-subtask";
            commitAttempted = true;
            saved = commit(profile);
            if (!saved) FailureLog.Write("subtask-capture.save-subtask-rejected", correlation: diagnosticId);
        }
        catch (Exception ex)
        {
            if (draftOnly)
            {
                FailureLog.Write("subtask-capture.prepare-draft", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                error = "无法生成标注草稿，请重新截图。";
            }
            else
            {
                FailureLog.Write($"subtask-capture.{stage}", ex, diagnosticId);
                error = ex.Message;
            }
        }
        finally
        {
            if (!saved)
            {
                // Never remove a profile still referenced after a partial business commit, or when
                // the reference could not be checked (e.g. the task/draft was replaced).
                if (commitAttempted)
                {
                    try { retained = isReferenced(profile) != false; }
                    catch (Exception ex)
                    {
                        retained = true;
                        FailureLog.Write("subtask-capture.verify-profile-reference", ex, diagnosticId);
                    }
                }
                if (retained)
                {
                    FailureLog.Write("subtask-capture.retain-unconfirmed-profile", correlation: diagnosticId);
                }
                else
                {
                    if (profileCreated) DeleteOwnedFile(profile, "subtask-capture.cleanup-profile", diagnosticId);
                    if (previewCreated) DeleteOwnedFile(preview, "subtask-capture.cleanup-preview", diagnosticId);
                }
            }
        }
        return new(saved, profile, error, retained);
    }

    internal static async Task ExportImageProfileAsync(string output, string imagePath,
        string process, string title, int width, int height, bool annotated, IReadOnlyList<Marker> marks, string correlation,
        bool createOnly = false)
    {
        var fullOutput = Path.GetFullPath(output);
        if (string.Equals(fullOutput, Path.GetFullPath(imagePath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fullOutput), ".json", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择不同于原图的 .json 文件。");
        var directory = Path.GetDirectoryName(fullOutput)!;
        object steps = annotated
            ? marks.Select((p, i) => new { kind = "annotated", xRel = p.X, yRel = p.Y, ms = i * 400, label = $"标记 {i + 1}" }).ToArray()
            : new[] { new { kind = "template", imageFile = Path.GetRelativePath(directory, imagePath), ms = 0 } };
        var payload = new { version = 2, window = new { process, titleContains = title }, imageSize = new { w = width, h = height }, steps };
        if (createOnly)
        {
            await Task.Run(() => PublishNew(fullOutput, JsonSerializer.SerializeToUtf8Bytes(payload,
                new JsonSerializerOptions { WriteIndented = true }))).ConfigureAwait(false);
            return;
        }
        // The Host desktop never replaces an earlier export. Legacy explicit replacement
        // remains limited to the original file picker flow.
        var temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        var temporaryCreated = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                temporaryCreated = true;
                await JsonSerializer.SerializeAsync(stream, payload, new JsonSerializerOptions { WriteIndented = true }).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            File.Move(temporary, fullOutput, overwrite: true);
            temporaryCreated = false;
        }
        finally
        {
            if (temporaryCreated) DeleteOwnedFile(temporary, "task-edit.gui-image-profile-cleanup", correlation);
        }
    }

    private static void DeleteOwnedFile(string path, string operation, string correlation)
    {
        try { File.Delete(path); }
        catch (Exception error) { FailureLog.Write(operation, error, correlation); }
    }
}
