using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Services;

internal static class TaskLogModelPackage
{
    private const long MaxBytes = 200_000_000;
    private const string ImportMarker = "imported-package.sha256";
    private static readonly Lazy<Manifest[]> Expected = new(ReadManifest);
    private static readonly SemaphoreSlim Imports = new(1);
    private static InstalledSnapshot? _installed;
    internal static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "task-log-model");
    private static string ImportLock => DirectoryPath + ".lock";
    internal static Manifest? Current
    {
        get
        {
            var now = Environment.TickCount64;
            var snapshot = Volatile.Read(ref _installed);
            if (snapshot is not null && now - snapshot.CheckedAt < 1000) return snapshot.Value;
            var observed = new InstalledSnapshot(now, ReadInstalled(DirectoryPath));
            // Don't overwrite the committed identity if an import finished during this probe.
            var previous = Interlocked.CompareExchange(ref _installed, observed, snapshot);
            return ReferenceEquals(previous, snapshot) ? observed.Value : previous?.Value;
        }
    }
    internal static bool Installed => Current is not null;

    internal sealed record Manifest(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("backend")] string Backend,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("files")] Dictionary<string, string> Files,
        [property: JsonPropertyName("extract")] Dictionary<string, string> Extract)
    {
        public string DisplayName => $"{Name} · {Version}";
        public string Identity => $"{Backend}-{Sha256}-input1";
    }

    private sealed record Catalog([property: JsonPropertyName("packages")] Manifest[] Packages);
    private sealed record InstalledSnapshot(long CheckedAt, Manifest? Value);

    private static Manifest[] ReadManifest()
    {
        using var file = typeof(TaskLogModelPackage).Assembly.GetManifestResourceStream("Yomori.TaskLogModelManifest.json")
            ?? throw new InvalidOperationException("缺少 GPU 日志模型校验清单。");
        return JsonSerializer.Deserialize<Catalog>(file)?.Packages ?? throw new InvalidDataException("GPU 日志模型校验清单无效。");
    }

    private static Manifest? Find(string hash) => Expected.Value.SingleOrDefault(item => HashMatches(hash, item.Sha256));

    internal static Manifest? ReadInstalled(string directory)
    {
        try
        {
            var marker = Path.Combine(directory, ImportMarker);
            if (!File.Exists(marker) || new FileInfo(marker).Length != 64) return null;
            var manifest = Find(File.ReadAllText(marker));
            return manifest is not null && manifest.Extract.Values.All(name => File.Exists(Path.Combine(directory, name))) ? manifest : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task<Manifest> ImportAsync(string archivePath)
    {
        await Imports.WaitAsync().ConfigureAwait(false);
        var parent = Path.GetDirectoryName(DirectoryPath)!;
        var temporary = Path.Combine(parent, ".task-log-model-import-" + Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(parent, ".task-log-model-previous-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = await Task.Run(() => ExtractVerified(archivePath, temporary)).ConfigureAwait(false);
            try
            {
                await TaskLogModel.SuspendForImportAsync().ConfigureAwait(false);
                using var exclusive = new FileStream(ImportLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                ReplaceDirectory(DirectoryPath, temporary, previous);
                Volatile.Write(ref _installed, new InstalledSnapshot(Environment.TickCount64, manifest));
                DeleteTemporary(previous);
                return manifest;
            }
            finally { TaskLogModel.ResumeAfterImport(); }
        }
        finally
        {
            DeleteTemporary(temporary);
            Imports.Release();
        }
    }

    internal static void ReplaceDirectory(string target, string temporary, string previous)
    {
        if (Directory.Exists(target)) Directory.Move(target, previous);
        try { Directory.Move(temporary, target); }
        catch
        {
            if (Directory.Exists(previous))
            {
                try { Directory.Move(previous, target); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"无法恢复原模型目录；原文件仍保存在 {previous}。", ex);
                }
            }
            throw;
        }
    }

    internal static Manifest ExtractVerified(string archivePath, string destination)
    {
        using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = file.Length <= MaxBytes ? Find(Convert.ToHexString(SHA256.HashData(file))) : null;
        if (manifest is null) throw new InvalidDataException("模型包不完整或不受支持。请选择已发布的 MiniMind3 Q4_0 或 Vulkan INT8 ZIP（不再支持 V33）。");
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        ExtractEntries(archive, destination, manifest);
        return manifest;
    }

    internal static void ExtractEntries(ZipArchive archive, string destination, Manifest manifest)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var bytes = 0L;
        if (archive.Entries.Count != manifest.Files.Count)
            throw new InvalidDataException("模型包的文件清单或解包大小无效。");
        foreach (var entry in archive.Entries)
        {
            if (!names.Add(entry.FullName) || !manifest.Files.ContainsKey(entry.FullName) || entry.Name.Length == 0 ||
                entry.Length < 0 || entry.Length > MaxBytes - bytes)
                throw new InvalidDataException("模型包的文件清单或解包大小无效。");
            bytes += entry.Length;
        }

        Directory.CreateDirectory(destination);
        foreach (var entry in archive.Entries)
        {
            using var input = entry.Open();
            if (!manifest.Extract.TryGetValue(entry.FullName, out var name))
            {
                if (!HashMatches(Convert.ToHexString(SHA256.HashData(input)), manifest.Files[entry.FullName]))
                    throw new InvalidDataException($"模型组件 {entry.FullName} 校验失败。");
                continue;
            }
            if (Path.GetFileName(name) != name || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("模型组件的目标名称无效。");
            var path = Path.Combine(destination, name);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            input.CopyTo(output);
            output.Position = 0;
            if (output.Length != entry.Length || !HashMatches(Convert.ToHexString(SHA256.HashData(output)), manifest.Files[entry.FullName]))
                throw new InvalidDataException($"模型组件 {name} 校验失败。");
        }
        File.WriteAllText(Path.Combine(destination, ImportMarker), manifest.Sha256);
    }

    // Keep these handles open in the worker while native libraries or model files are in use.
    internal static IDisposable LockVerifiedFiles(Manifest manifest)
    {
        var lease = new FileLease();
        try
        {
            // Another client instance cannot replace this directory while its files back a worker.
            lease.Files.Add(new FileStream(ImportLock, FileMode.Open, FileAccess.Read, FileShare.Read));
            if (ReadInstalled(DirectoryPath)?.Sha256 != manifest.Sha256 ||
                Directory.EnumerateFileSystemEntries(DirectoryPath).Count() != manifest.Extract.Count + 1 ||
                (File.GetAttributes(DirectoryPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("模型目录已变动，请重新导入。");
            foreach (var (entry, name) in manifest.Extract)
            {
                var path = Path.Combine(DirectoryPath, name);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"模型组件 {name} 不是普通文件。");
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                lease.Files.Add(file);
                if (file.Length > MaxBytes || !HashMatches(Convert.ToHexString(SHA256.HashData(file)), manifest.Files[entry]))
                    throw new InvalidDataException($"模型组件 {name} 校验失败，请重新导入。");
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class FileLease : IDisposable
    {
        public List<FileStream> Files { get; } = new();
        public void Dispose() { foreach (var file in Files) file.Dispose(); }
    }

    private static bool HashMatches(string value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static void DeleteTemporary(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
