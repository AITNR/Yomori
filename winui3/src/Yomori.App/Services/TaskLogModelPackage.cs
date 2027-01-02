using System.Diagnostics;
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
    private static readonly object ProbeLogGate = new();
    private static string? _probeStage;
    private static FailureLog.RepeatedFailure? _probeFailure;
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
        // Bump when the text handed to the model changes so cached findings and
        // model-formatted history excerpts are regenerated.
        public string Identity => $"{Backend}-{Sha256}-input2";
    }

    private sealed record Catalog([property: JsonPropertyName("packages")] Manifest[] Packages);
    private sealed record InstalledSnapshot(long CheckedAt, Manifest? Value);
    private static readonly IReadOnlyDictionary<string, string[]> RequiredRuntime = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["minimind3-q4_0"] = ["model-q4_0.gguf", "llama.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu-x64.dll", "ggml-vulkan.dll", "tokenizer.json", "libomp.dll"],
        ["vulkan-int8"] = ["classifier-int8.bin", "classifier.spv"],
        ["miniyuanyuan-15f-vulkan"] = ["model.gguf", "miniyuanyuan-vocab.bin", "minibicross-tasklog.dll", "llama.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu.dll", "ggml-vulkan.dll"],
        ["miniyuanyuan-16e-vulkan"] = ["model.gguf", "miniyuanyuan-vocab.bin", "minibicross-tasklog.dll", "llama.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu.dll", "ggml-vulkan.dll"],
    };

    private static Manifest[] ReadManifest()
    {
        using var file = typeof(TaskLogModelPackage).Assembly.GetManifestResourceStream("Yomori.TaskLogModelManifest.json")
            ?? throw new InvalidOperationException("缺少 GPU 日志模型校验清单。");
        return JsonSerializer.Deserialize<Catalog>(file)?.Packages ?? throw new InvalidDataException("GPU 日志模型校验清单无效。");
    }

    private static Manifest? Find(string hash) => Expected.Value.SingleOrDefault(item => HashMatches(hash, item.Sha256));

    internal static Manifest? ReadInstalled(string directory)
    {
        var stage = "log-model.read-install-marker";
        try
        {
            string hash;
            using (var marker = new FileStream(Path.Combine(directory, ImportMarker), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                stage = "log-model.validate-install-marker";
                if (marker.Length != 64) throw new InvalidDataException("Unexpected model marker length.");
                using var reader = new StreamReader(marker);
                hash = reader.ReadToEnd();
            }
            var manifest = Find(hash) ?? throw new InvalidDataException("Unknown model marker.");
            stage = "log-model.probe-installed-files";
            foreach (var name in manifest.Extract.Values)
            {
                if ((File.GetAttributes(Path.Combine(directory, name)) & FileAttributes.Directory) != 0)
                    throw new InvalidDataException("Model component is a directory.");
            }
            ReportProbe(directory, stage, null);
            return manifest;
        }
        catch (Exception ex) when (stage == "log-model.read-install-marker" && ex is (FileNotFoundException or DirectoryNotFoundException))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-model-package.read-installed.edf1b87b", handledRoute: true);
            ReportProbe(directory, stage, null);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.task-log-model-package.read-installed.d00c5831", handledRoute: true);
            ReportProbe(directory, stage, ex);
            return null;
        }
    }

    private static void ReportProbe(string directory, string stage, Exception? error)
    {
        if (!string.Equals(directory, DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            if (error is not null) FailureLog.Write(stage, error);
            return;
        }

        lock (ProbeLogGate)
        {
            if (error is null || _probeStage != stage)
            {
                _probeFailure?.End(recovered: error is null && stage == "log-model.probe-installed-files");
                _probeFailure = null;
                _probeStage = null;
            }
            if (error is null) return;
            _probeStage = stage;
            (_probeFailure ??= new FailureLog.RepeatedFailure(stage)).Report(error);
        }
    }

    internal static async Task<Manifest> ImportAsync(string archivePath)
    {
        using var prepared = await PrepareImportAsync(archivePath, CancellationToken.None).ConfigureAwait(false);
        await prepared.SuspendAsync().ConfigureAwait(false);
        return prepared.Commit(CancellationToken.None);
    }

    internal static async Task<PreparedImport> PrepareImportAsync(string archivePath, CancellationToken cancellationToken)
    {
        var correlation = Guid.NewGuid().ToString("N");
        var startedAt = Stopwatch.GetTimestamp();
        var parent = Path.GetDirectoryName(DirectoryPath)!;
        var temporary = Path.Combine(parent, ".task-log-model-import-" + correlation);
        var previous = Path.Combine(parent, ".task-log-model-previous-" + correlation);
        await Imports.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Once extraction starts, join it before cleaning its directory, even on cancellation.
            var manifest = await Task.Run(() => ExtractVerified(archivePath, temporary), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedImport(manifest, temporary, previous, correlation, startedAt);
        }
        catch (Exception ex)
        {
            try
            {
                FailureLog.Write("log-model.import-verify-archive", ex, correlation,
                    elapsedMs: (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                DeleteTemporary(temporary, "log-model.import-remove-staging", correlation);
            }
            finally { Imports.Release(); }
            throw;
        }
    }

    // Single owner, from verified staging through publication or rollback. No live change during preparation.
    internal sealed class PreparedImport(Manifest manifest, string temporary, string previous, string correlation,
        long startedAt) : IDisposable
    {
        private Task? _stopping;
        private bool _suspended, _attempted, _published, _disposed;

        internal async Task SuspendAsync()
        {
            if (_disposed || _suspended) throw new InvalidOperationException();
            _suspended = true;
            try
            {
                _stopping = TaskLogModel.SuspendForImportAsync();
                await _stopping.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailureLog.Write("log-model.import-stop-worker", ex, correlation,
                    elapsedMs: (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                throw;
            }
        }

        internal Manifest Commit(CancellationToken cancellationToken)
        {
            if (_disposed || _attempted || _stopping?.IsCompletedSuccessfully != true)
                throw new InvalidOperationException();
            _attempted = true;
            var stage = "log-model.import-lock";
            try
            {
                using var exclusive = new FileStream(ImportLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                cancellationToken.ThrowIfCancellationRequested();
                stage = "log-model.import-replace";
                ReplaceDirectory(DirectoryPath, temporary, previous, correlation);
                Volatile.Write(ref _installed, new InstalledSnapshot(Environment.TickCount64, manifest));
                _published = true;
                return manifest;
            }
            catch (Exception ex)
            {
                FailureLog.Write(stage, ex, correlation, elapsedMs: (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_suspended) TaskLogModel.ResumeAfterImport();
                // Failed restoration leaves previous in place for recovery. Never remove it on a failed commit.
                if (_published) DeleteTemporary(previous, "log-model.import-remove-previous", correlation);
                else DeleteTemporary(temporary, "log-model.import-remove-staging", correlation);
            }
            finally { Imports.Release(); }
        }
    }

    internal static void ReplaceDirectory(string target, string temporary, string previous, string? correlation = null)
    {
        if (Directory.Exists(target)) Directory.Move(target, previous);
        try { Directory.Move(temporary, target); }
        catch (Exception replaceError)
        {
            if (Directory.Exists(previous))
            {
                try
                {
                    Directory.Move(previous, target);
                    FailureLog.Write("log-model.import-rollback-restored", correlation: correlation, level: FailureLog.Level.Info);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("log-model.import-rollback-failed", ex, correlation);
                    FailureLog.Write("log-model.import-publish-failed", replaceError, correlation);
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
        if (manifest is null) throw new InvalidDataException("模型包不完整或不受支持。请选择已发布的 MiniMind3 Q4_0、Vulkan INT8、MiniYuanYuan 15f 或 16e Q8 ZIP（不再支持 V33）。");
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        ExtractEntries(archive, destination, manifest);
        return manifest;
    }

    internal static void ExtractEntries(ZipArchive archive, string destination, Manifest manifest)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (manifest.Extract.Values.Distinct(StringComparer.Ordinal).Count() != manifest.Extract.Count)
            throw new InvalidDataException("模型包组件目标名称重复。");
        if (RequiredRuntime.TryGetValue(manifest.Backend, out var required))
        {
            var extracted = manifest.Extract.Values.ToHashSet(StringComparer.Ordinal);
            if (required.Any(name => !extracted.Contains(name)))
                throw new InvalidDataException("模型包缺少必需的运行时文件。");
        }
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
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.task-log-model-package.lock-verified-files.07876be8", handledRoute: true);
            lease.Dispose(); throw;
        }
    }

    private sealed class FileLease : IDisposable
    {
        public List<FileStream> Files { get; } = new();
        public void Dispose() { foreach (var file in Files) file.Dispose(); }
    }

    private static bool HashMatches(string value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static void DeleteTemporary(string path, string operation, string correlation)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-model-package.delete-temporary.103814c6", handledRoute: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write(operation, ex, correlation, level: FailureLog.Level.Warning);
        }
    }
}
