using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Services;

internal static class TaskLogModelPackage
{
    private const long MaxBytes = 200_000_000;
    private const string ZipFolder = "task-log-model/";
    private const string ImportMarker = "imported-package.sha256";
    private static readonly Lazy<Manifest> Expected = new(ReadManifest);
    private static readonly SemaphoreSlim Imports = new(1);

    internal static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "task-log-model");
    internal static string Version => Expected.Value.Version;
    internal static bool Installed
    {
        get
        {
            try
            {
                var marker = Path.Combine(DirectoryPath, ImportMarker);
                return File.Exists(marker) && new FileInfo(marker).Length == 64 &&
                    string.Equals(File.ReadAllText(marker), Expected.Value.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    Expected.Value.Files.Keys.All(name => File.Exists(Path.Combine(DirectoryPath, name)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private sealed record Manifest(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("files")] Dictionary<string, string> Files);

    private static Manifest ReadManifest()
    {
        using var file = typeof(TaskLogModelPackage).Assembly.GetManifestResourceStream("Yomori.TaskLogModelManifest.json")
            ?? throw new InvalidOperationException("缺少 GPU 日志模型校验清单。");
        return JsonSerializer.Deserialize<Manifest>(file) ?? throw new InvalidDataException("GPU 日志模型校验清单无效。");
    }

    internal static async Task ImportAsync(string archivePath)
    {
        await Imports.WaitAsync().ConfigureAwait(false);
        var parent = Path.GetDirectoryName(DirectoryPath)!;
        var temporary = Path.Combine(parent, ".task-log-model-import-" + Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(parent, ".task-log-model-previous-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Task.Run(() => ExtractVerified(archivePath, temporary)).ConfigureAwait(false);
            try
            {
                await TaskLogModel.SuspendForImportAsync().ConfigureAwait(false);
                if (Directory.Exists(DirectoryPath)) Directory.Move(DirectoryPath, previous);
                try { Directory.Move(temporary, DirectoryPath); }
                catch
                {
                    if (Directory.Exists(previous)) Directory.Move(previous, DirectoryPath);
                    throw;
                }
                DeleteTemporary(previous);
            }
            finally { TaskLogModel.ResumeAfterImport(); }
        }
        finally
        {
            DeleteTemporary(temporary);
            Imports.Release();
        }
    }

    private static void ExtractVerified(string archivePath, string destination)
    {
        using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = Expected.Value;
        if (file.Length > MaxBytes || !HashMatches(file, manifest.Sha256))
            throw new InvalidDataException($"模型包不完整，或与当前支持的版本 {manifest.Version} 不匹配。");
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count != manifest.Files.Count || archive.Entries.Sum(entry => entry.Length) > MaxBytes)
            throw new InvalidDataException("模型包的文件清单或解包大小无效。");
        Directory.CreateDirectory(destination);
        foreach (var (name, digest) in manifest.Files)
        {
            var entry = archive.GetEntry(ZipFolder + name) ?? throw new InvalidDataException($"模型包缺少 {name}。");
            var path = Path.Combine(destination, name);
            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
            using var verified = File.OpenRead(path);
            if (!HashMatches(verified, digest)) throw new InvalidDataException($"模型组件 {name} 校验失败。");
        }
        File.WriteAllText(Path.Combine(destination, ImportMarker), manifest.Sha256);
    }

    internal static void VerifyInstalled(CancellationToken cancellation)
    {
        var manifest = Expected.Value;
        if (Directory.EnumerateFileSystemEntries(DirectoryPath).Count() != manifest.Files.Count + 1)
            throw new InvalidDataException("模型目录的文件清单有变动，请重新导入。");
        foreach (var (name, digest) in manifest.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = File.OpenRead(Path.Combine(DirectoryPath, name));
            if (!HashMatches(file, digest)) throw new InvalidDataException($"模型组件 {name} 校验失败，请重新导入。");
        }
    }

    private static bool HashMatches(Stream file, string digest) =>
        Convert.ToHexString(SHA256.HashData(file)).Equals(digest, StringComparison.OrdinalIgnoreCase);

    private static void DeleteTemporary(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
