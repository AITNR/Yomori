using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Services;

internal static partial class GuiProfileArtifactStore
{
    internal static ReplayDraft[] SubmissionAssets(TaskConfig task)
    {
        var assets = new HashSet<ReplayDraft>();
        foreach (var step in task.Subtasks)
        {
            if (step.Kind != SubtaskConfig.GuiClickKind || step.Locator is not ("annotated" or "template"))
            {
                if (step.ReplayAsset is { Published: false })
                    throw new InvalidOperationException("请先撤销未保存的截图或模板，再切换定位方式。草稿已保留。");
                continue;
            }
            if (step.ProfilePath.Length != 0 && (step.ProfilePath != Path.GetFileName(step.ProfilePath) ||
                step.ProfilePath.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !step.ProfilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("请重新截图、浏览模板配置，或填写后台 scripts 中已有的 JSON 文件名。草稿已保留。");
            if (step.ReplayAsset is not { Published: false } asset) continue;
            if (asset.Leaf != step.ProfilePath || (asset.Templates.Count != 0) != (step.Locator == "template"))
                throw new InvalidOperationException("定位方式与素材不一致，请重新选择。草稿已保留。");
            assets.Add(asset);
        }
        return assets.ToArray();
    }

    internal static byte[] PackSubmission(TaskConfig submitted, ReplayDraft[] assets)
    {
        static ReplayBlob Blob(Guid id, byte[] bytes) => new(id, bytes, TaskEditorWire.Digest(bytes));
        if (assets.Sum(a => 1 + a.Templates.Count) > ReplayImportFormat.MaxFiles)
            throw new InvalidOperationException("每次最多导入 100 份定位文件，请分次保存。草稿和原件已保留。");
        if (assets.Any(a => a.Profile.Length > TaskEditorWire.ChunkSize) ||
            assets.Sum(a => (long)a.Profile.Length + a.Templates.Values.Sum(b => (long)b.Length)) > TaskEditorWire.Limit)
            throw new InvalidOperationException(ReplayImportFormat.TooLarge);
        var bundle = new ReplaySubmission<TaskConfig>(submitted,
            assets.Select(a => Blob(a.Id, a.Profile)).ToArray(),
            assets.SelectMany(a => a.Templates.Select(t => Blob(t.Key, t.Value))).ToArray());
        return TaskEditorWire.Pack(bundle, sizeError: ReplayImportFormat.TooLarge);
    }

    internal static async Task<(int Width, int Height, byte[] Pixels)> DecodeTemplateAsync(IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var w = checked((int)decoder.OrientedPixelWidth);
        var h = checked((int)decoder.OrientedPixelHeight);
        if (w <= 0 || h <= 0 || (long)w * h > ReplayImportFormat.MaxPixels || decoder.FrameCount != 1 ||
            decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId && decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId)
            throw new InvalidDataException("请选择不超过 1600 万像素的单帧 PNG 或 JPEG 图片。");
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var pixels = data.DetachPixelData();
        if (pixels.Length != checked(w * h * 4)) throw new InvalidDataException("图片解码尺寸异常。");
        return (w, h, pixels);
    }

    private static async Task<byte[]> EncodeAsync(int width, int height, byte[] pixels)
    {
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memory);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        if (memory.Size is 0 or > ReplayImportFormat.MaxPng) throw new InvalidDataException(ReplayImportFormat.TooLarge);
        memory.Seek(0);
        using var reader = new DataReader(memory);
        var bytes = new byte[checked((int)memory.Size)];
        if (await reader.LoadAsync((uint)bytes.Length) != bytes.Length) throw new InvalidDataException("模板读取不完整。");
        reader.ReadBytes(bytes);
        return bytes;
    }

    // Use the actual raster the user reviewed, including EXIF orientation. The separately
    // exported document and the original image are never staging files.
    internal static async Task<ReplayDraft> CreateTemplateAsync(string process, string title, int w, int h, byte[] pixels)
    {
        var id = Guid.NewGuid();
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 2, window = new { process, titleContains = title }, imageSize = new { w, h },
            steps = new[] { new { kind = "template", imageFile = id.ToString("N") + ".png", ms = 0 } }
        });
        return new(Guid.NewGuid(), json, new Dictionary<Guid, byte[]> { [id] = await EncodeAsync(w, h, pixels) }, null);
    }

    internal static async Task<ReplayDraft?> PickedTemplateAsync(string chosen, Func<string, Task<string?>> pickImage)
    {
        byte[] bytes;
        await using (var file = File.OpenRead(chosen))
        {
            if (file.Length is <= 0 or > TaskEditorWire.ChunkSize) throw new InvalidDataException("请选择不超过 512 KiB 的模板 JSON。");
            bytes = new byte[checked((int)file.Length)];
            await file.ReadExactlyAsync(bytes);
        }
        var root = ReplayImportFormat.Read(bytes, "template");
        var images = new Dictionary<Guid, byte[]>();
        var selected = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var total = bytes.Length;
        foreach (var step in root["steps"]!.AsArray())
        {
            // JSON can only describe the expected selection. Never open a path supplied by it.
            var expected = Path.GetFullPath(step!["imageFile"]!.GetValue<string>(), Path.GetDirectoryName(chosen)!);
            if (!selected.TryGetValue(expected, out var id))
            {
                var picked = await pickImage(expected);
                if (picked == null) return null;
                if (!string.Equals(Path.GetFullPath(picked), expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("选中的图片与模板配置不一致。");
                var image = await Windows.Storage.StorageFile.GetFileFromPathAsync(picked);
                using var stream = await image.OpenReadAsync();
                var (w, h, pixels) = await DecodeTemplateAsync(stream);
                var png = await EncodeAsync(w, h, pixels);
                total = checked(total + png.Length);
                if (total > TaskEditorWire.Limit) throw new InvalidDataException(ReplayImportFormat.TooLarge);
                id = Guid.NewGuid();
                images.Add(id, png);
                selected.Add(expected, id);
            }
            step["imageFile"] = id.ToString("N") + ".png";
        }
        return new(Guid.NewGuid(), JsonSerializer.SerializeToUtf8Bytes(root), images, null);
    }

    // An untrusted task must not make the desktop open a sibling of an arbitrary path.
    internal static string? LocalPreview(string leaf, bool create = false)
    {
        if (leaf.Length != 37 || !leaf.EndsWith(".json", StringComparison.Ordinal) ||
            !Guid.TryParseExact(leaf[..32], "N", out var id) || id == Guid.Empty) return null;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local)) return null;
        var directory = Path.Combine(local, "Yomori", "AnnotationPreviews");
        for (var d = new DirectoryInfo(directory); d != null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        if (create) Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id.ToString("N") + ".preview.png");
        if (create) return path;
        return File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ? path : null;
    }

    internal static void Accept(ReplayDraft asset)
    {
        asset.Published = true;
        if (asset.Preview == null) return;
        try
        {
            var path = LocalPreview(asset.Leaf, create: true) ?? throw new IOException();
            PublishNew(path, asset.Preview);
        }
        catch (Exception)
        {
            // A best-effort local thumbnail must not turn a confirmed task into a retry.
            FailureLog.Write("subtask-capture.local-preview-unavailable", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint attributes, IntPtr template);

    // Same-volume FILE_RENAME_INFO, with ReplaceIfExists left zero. The temporary
    // file stays exclusive until publication. Failure can only retire this handle.
    private static void PublishNew(string destination, byte[] bytes)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".tmp");
        const uint writeDelete = 0x40010000, openReparse = 0x00200000;
        using var handle = CreateFileW(temporary, writeDelete, FileShare.None, IntPtr.Zero, FileMode.CreateNew,
            openReparse, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法创建临时定位文件。");
        using var output = new FileStream(handle, FileAccess.Write);
        var published = false;
        try
        {
            output.Write(bytes);
            output.Flush(true);
            var name = System.Text.Encoding.Unicode.GetBytes(destination);
            var offset = 2 * IntPtr.Size;
            var info = new byte[checked(offset + sizeof(uint) + name.Length + sizeof(char))];
            BitConverter.TryWriteBytes(info.AsSpan(offset), name.Length);
            name.CopyTo(info, offset + sizeof(uint));
            published = SetFileInformationByHandle(output.SafeFileHandle, 3, info, (uint)info.Length);
            if (!published) throw new IOException("文件已存在或无法写入，请选择新文件名。");
        }
        finally
        {
            if (!published && !SetFileInformationByHandle(output.SafeFileHandle, 4, [1], 1))
                FailureLog.Write("task-edit.local-staging-retained", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
    }
}
