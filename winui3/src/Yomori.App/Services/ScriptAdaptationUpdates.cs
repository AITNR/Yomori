using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

internal static class ScriptAdaptationUpdates
{
    private const string ReleaseBase = "https://github.com/AITNR/Yomori/releases/download/" + ScriptAdaptationPackage.ReleaseTag + "/";
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "ScriptAdaptations", "v1");
    private static string CachePath => Path.Combine(CacheDirectory, ScriptAdaptationPackage.AssetName);
    private static string BackupPath => CachePath + ".previous";
    private static string IconCachePath => Path.Combine(CacheDirectory, ScriptAdaptationIconPackage.AssetName);
    private static readonly object Gate = new();
    private static readonly Version AppVersion = typeof(ScriptAdaptationUpdates).Assembly.GetName().Version ?? new Version(0, 0, 0);
    private static readonly Lazy<byte[]> PublicKey = new(ReadPublicKey);
    private static ScriptAdaptationPackage? _installed;
    private static EntityTagHeaderValue? _etag;
    private static string? _etagPayloadHash;
    private static EntityTagHeaderValue? _iconEtag;
    private static string? _iconEtagPayloadHash;
    private static ScriptAdaptationIconPackage? _icons;
    private static Task<string>? _inFlight;
    private static string _inFlightCorrelation = "";
    private static string _lastResult = string.Empty;

    internal static string LastResult => Volatile.Read(ref _lastResult);
    internal static event Action<string>? Changed;
    internal static event Action<string>? LibraryChanged;
    internal static event Action<string>? IconsChanged;
    internal static bool IsConfigured => PublicKey.Value.Length != 0;

    internal static byte[]? FindIcon(string id) => Volatile.Read(ref _icons)?.Icons.GetValueOrDefault(id);

    internal static (Task<string> Result, string Correlation) CheckAsync(UpdateNetworkSettings network, string correlation)
    {
        lock (Gate)
        {
            if (_inFlight is { IsCompleted: false }) return (_inFlight, _inFlightCorrelation);
            _inFlightCorrelation = correlation;
            _inFlight = Task.Run(async () =>
            {
                try
                {
                    if (!IsConfigured) return SetResult("当前构建使用内置脚本适配。", correlation);
                    var icons = CheckIconsAsync(network, correlation);
                    var adaptations = CheckCoreAsync(network, correlation);
                    await Task.WhenAll((Task)adaptations, icons).ConfigureAwait(false);
                    var result = await adaptations.ConfigureAwait(false);
                    var iconResult = await icons.ConfigureAwait(false);
                    return SetResult(iconResult is null ? result : $"{result} {iconResult}", correlation);
                }
                catch (Exception error)
                {
                    FailureLog.Write("script-adaptation.check", error, correlation);
                    return SetResult($"脚本适配检查未完成，继续使用已加载的内容。诊断编号 {correlation}。", correlation);
                }
            });
            return (_inFlight, correlation);
        }
    }

    private static async Task<string> CheckCoreAsync(UpdateNetworkSettings network, string correlation)
    {
        var stage = "script-adaptation.library-load-cache";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var initial = ReadCache(CachePath, "script-adaptation.library-primary", correlation);
            var restored = initial ?? ReadCache(BackupPath, "script-adaptation.library-backup", correlation);
            if (initial is null && restored is not null)
                FailureLog.Write("script-adaptation.library-use-backup", correlation: correlation, code: restored.Library.Rev, level: FailureLog.Level.Info);
            Activate(restored, correlation);
            if (initial?.PayloadHash != _installed?.PayloadHash || initial?.PayloadHash != _etagPayloadHash) _etag = null;

            stage = "script-adaptation.library-request";
            using var response = await DownloadAsync(ScriptAdaptationPackage.AssetName, _etag, network, budget.Token, correlation).ConfigureAwait(false);
            stage = "script-adaptation.library-http";
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                RequireRequestedNotModified(_etag);
                return "脚本适配已是最新。";
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                FailureLog.Write("script-adaptation.library-unpublished", correlation: correlation, code: 404, level: FailureLog.Level.Info);
                return "暂无在线适配包，继续使用当前版本。";
            }
            response.EnsureSuccessStatusCode();
            stage = "script-adaptation.library-read-body";
            if (response.Content.Headers.ContentLength > ScriptAdaptationPackage.MaxBytes)
                throw new InvalidDataException("适配包超过 1 MiB。");

            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, budget.Token).ConfigureAwait(false);
            stage = "script-adaptation.library-validate";
            var package = ScriptAdaptationPackage.Read(bytes, PublicKey.Value, AppVersion, LaunchPresetStore.Baseline);
            if (package.Library.Rev == LaunchPresetStore.Baseline.Rev && _installed is null)
            {
                _etagPayloadHash = null;
                _etag = response.Headers.ETag;
                return "脚本适配已是最新。";
            }
            stage = "script-adaptation.library-revision";
            var unchanged = CheckRevision(package, _installed);

            stage = "script-adaptation.library-create-directory";
            Directory.CreateDirectory(CacheDirectory);
            stage = "script-adaptation.library-lock-cache";
            ScriptAdaptationPackage? cached;
            using (await LockCacheAsync(CacheDirectory, stage, correlation, budget.Token).ConfigureAwait(false))
            {
                var onDisk = ReadCache(CachePath, "script-adaptation.library-primary", correlation);
                cached = onDisk ?? ReadCache(BackupPath, "script-adaptation.library-backup", correlation);
                if (cached is null || cached.Library.Rev <= package.Library.Rev)
                {
                    stage = "script-adaptation.library-compare-cache";
                    if (!CheckRevision(package, cached) || onDisk is null)
                    {
                        stage = "script-adaptation.library-save-cache";
                        await WriteCacheAsync(CachePath, bytes, onDisk is not null, "script-adaptation.library", correlation, budget.Token).ConfigureAwait(false);
                    }
                }
            }
            if (cached is not null && cached.Library.Rev > package.Library.Rev)
            {
                Activate(cached, correlation);
                FailureLog.Write("script-adaptation.library-keep-newer-cache", correlation: correlation,
                    code: cached.Library.Rev, level: FailureLog.Level.Info);
                return $"已使用本机较新的脚本适配 v{cached.Library.Rev}。";
            }

            stage = "script-adaptation.library-activate";
            Activate(package, correlation);
            _etagPayloadHash = package.PayloadHash;
            _etag = response.Headers.ETag;
            return unchanged ? "脚本适配已是最新。" : $"已更新脚本适配至 v{package.Library.Rev}。";
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.script-adaptation-upda.check-core-async.dd331934", handledRoute: true);
            RecordFailure(stage, ex, correlation);
            return $"适配检查失败（{DescribeFailure(stage, ex)}），继续使用 v{LaunchPresetStore.Library.Rev}。诊断编号 {correlation}。";
        }
    }

    private static async Task<string?> CheckIconsAsync(UpdateNetworkSettings network, string correlation)
    {
        ScriptAdaptationIconPackage Decode(byte[] bytes) => ScriptAdaptationIconPackage.Read(bytes, PublicKey.Value);
        var stage = "script-adaptation.icon-load-cache";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var initial = ReadCache(IconCachePath, Decode, "script-adaptation.icon-primary", correlation);
            var restored = initial ?? ReadCache(IconCachePath + ".previous", Decode, "script-adaptation.icon-backup", correlation);
            if (initial is null && restored is not null)
                FailureLog.Write("script-adaptation.icon-use-backup", correlation: correlation, code: restored.Revision, level: FailureLog.Level.Info);
            ActivateIcons(restored, correlation);
            if (initial?.PayloadHash != _icons?.PayloadHash || initial?.PayloadHash != _iconEtagPayloadHash) _iconEtag = null;

            stage = "script-adaptation.icon-request";
            using var response = await DownloadAsync(ScriptAdaptationIconPackage.AssetName, _iconEtag, network, budget.Token, correlation).ConfigureAwait(false);
            stage = "script-adaptation.icon-http";
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                RequireRequestedNotModified(_iconEtag);
                return null;
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                FailureLog.Write("script-adaptation.icon-unpublished", correlation: correlation, code: 404, level: FailureLog.Level.Info);
                return null;
            }
            response.EnsureSuccessStatusCode();
            stage = "script-adaptation.icon-read-body";
            if (response.Content.Headers.ContentLength > ScriptAdaptationPackage.MaxBytes)
                throw new InvalidDataException("脚本图标包超过 1 MiB。");
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, budget.Token).ConfigureAwait(false);
            stage = "script-adaptation.icon-validate";
            var candidate = Decode(bytes);
            stage = "script-adaptation.icon-revision";
            if (_icons is { } current && (candidate.Revision < current.Revision ||
                candidate.Revision == current.Revision && candidate.PayloadHash != current.PayloadHash))
                throw new InvalidDataException("脚本图标包版本倒退或同版本内容不一致。");

            stage = "script-adaptation.icon-create-directory";
            Directory.CreateDirectory(CacheDirectory);
            stage = "script-adaptation.icon-lock-cache";
            ScriptAdaptationIconPackage? cached;
            using (await LockCacheAsync(CacheDirectory, stage, correlation, budget.Token).ConfigureAwait(false))
            {
                var onDisk = ReadCache(IconCachePath, Decode, "script-adaptation.icon-primary", correlation);
                cached = onDisk ?? ReadCache(IconCachePath + ".previous", Decode, "script-adaptation.icon-backup", correlation);
                stage = "script-adaptation.icon-compare-cache";
                if (cached?.Revision == candidate.Revision && cached.PayloadHash != candidate.PayloadHash)
                    throw new InvalidDataException("脚本图标包同版本内容不一致。");
                if ((cached is null || cached.Revision <= candidate.Revision) && onDisk?.PayloadHash != candidate.PayloadHash)
                {
                    stage = "script-adaptation.icon-save-cache";
                    await WriteCacheAsync(IconCachePath, bytes, onDisk is not null, "script-adaptation.icon", correlation, budget.Token).ConfigureAwait(false);
                }
            }
            if (cached is not null && cached.Revision > candidate.Revision)
            {
                FailureLog.Write("script-adaptation.icon-keep-newer-cache", correlation: correlation,
                    code: cached.Revision, level: FailureLog.Level.Info);
                return ActivateIcons(cached, correlation) ? "已更新脚本图标。" : null;
            }
            stage = "script-adaptation.icon-activate";
            var activated = ActivateIcons(candidate, correlation);
            _iconEtagPayloadHash = candidate.PayloadHash;
            _iconEtag = response.Headers.ETag;
            return activated ? "已更新脚本图标。" : null;
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.script-adaptation-upda.check-icons-async.60485e86", handledRoute: true);
            RecordFailure(stage, ex, correlation);
            return $"图标检查失败（{DescribeFailure(stage, ex)}），继续使用当前图标。诊断编号 {correlation}。";
        }
    }

    private static bool ActivateIcons(ScriptAdaptationIconPackage? package, string correlation)
    {
        if (package is null || package.Revision <= (_icons?.Revision ?? 0)) return false;
        Volatile.Write(ref _icons, package);
        FailureLog.Write("script-adaptation.icon-activated", correlation: correlation, code: package.Revision, level: FailureLog.Level.Info);
        Notify(IconsChanged, "script-adaptation.icon-observer", correlation);
        return true;
    }

    private static bool IsUpdateError(Exception ex) => ex is HttpRequestException or OperationCanceledException or IOException
        or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException or ArgumentException
        or InvalidOperationException or KeyNotFoundException or NotSupportedException or FormatException or OverflowException;

    private static void RequireRequestedNotModified(EntityTagHeaderValue? etag)
    {
        if (etag is null) throw new HttpRequestException("未发送版本条件却收到 304。", null, HttpStatusCode.NotModified);
    }

    private static string DescribeFailure(string stage, Exception error) => error switch
    {
        OperationCanceledException => stage.EndsWith("lock-cache", StringComparison.Ordinal) ? "等待缓存锁超时" : "操作超时",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        CryptographicException => "签名验证失败",
        _ when stage.EndsWith("validate", StringComparison.Ordinal) => "适配包校验失败",
        _ when stage.EndsWith("revision", StringComparison.Ordinal) || stage.EndsWith("compare-cache", StringComparison.Ordinal) => "适配版本或内容冲突",
        _ => error.GetType().Name,
    };

    private static void RecordFailure(string stage, Exception error, string correlation) =>
        FailureLog.Write(error is CryptographicException ? stage + "-signature" : stage, error, correlation,
            level: FailureLog.Level.Warning);

    private static async Task<HttpResponseMessage> DownloadAsync(string asset, EntityTagHeaderValue? etag,
        UpdateNetworkSettings network, CancellationToken token, string correlation)
    {
        var client = UpdateService.NetworkClient(network, allowAutoRedirect: false);
        var uri = new Uri(ReleaseBase + asset);
        for (var hop = 0; hop <= 3; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            if (etag is not null) request.Headers.IfNoneMatch.Add(etag);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;

            var location = response.Headers.Location;
            var status = (int)response.StatusCode;
            response.Dispose();
            if (location is null || !Uri.TryCreate(uri, location, out var next) || next.Scheme != Uri.UriSchemeHttps
                || next.UserInfo.Length != 0 || !next.IsDefaultPort
                || next.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                FailureLog.Write("script-adaptation.redirect-rejected", correlation: correlation, code: status,
                    observations: hop + 1, level: FailureLog.Level.Warning);
                throw new InvalidDataException("适配包下载被重定向到未知来源。");
            }
            uri = next;
        }
        FailureLog.Write("script-adaptation.redirect-limit", correlation: correlation, observations: 4, level: FailureLog.Level.Warning);
        throw new InvalidDataException("适配包下载重定向过多。");
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > ScriptAdaptationPackage.MaxBytes)
                throw new InvalidDataException("适配包超过 1 MiB。");
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static ScriptAdaptationPackage? ReadCache(string path, string operation, string correlation) => ReadCache(path,
        bytes => ScriptAdaptationPackage.Read(bytes, PublicKey.Value, AppVersion, LaunchPresetStore.Baseline), operation, correlation);

    internal static T? ReadCache<T>(string path, Func<byte[], T> decode, string operation, string correlation) where T : class
    {
        var stage = operation + "-read";
        try
        {
            byte[] bytes;
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                var length = stream.Length;
                if (length is < 1 or > ScriptAdaptationPackage.MaxBytes)
                {
                    FailureLog.Write(operation + "-invalid-length", correlation: correlation,
                        code: (int)Math.Min(length, int.MaxValue), level: FailureLog.Level.Warning);
                    return null;
                }
                bytes = new byte[(int)length];
                stream.ReadExactly(bytes);
            }
            stage = operation + "-validate";
            return decode(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-adaptation-upda.read-cache.0501be43", handledRoute: true);
            return null;
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.script-adaptation-upda.read-cache.7ca5ee12", handledRoute: true);
            RecordFailure(stage, ex, correlation);
            return null;
        }
    }

    internal static async Task WriteCacheAsync(string path, byte[] bytes, bool hasValidPrevious, string operation,
        string correlation, CancellationToken token)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var stage = operation + "-write-temporary";
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                created = true;
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                stage = operation + "-flush-temporary";
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            stage = operation + "-publish-cache";
            if (hasValidPrevious) File.Replace(temporary, path, path + ".previous", ignoreMetadataErrors: true);
            else File.Move(temporary, path, overwrite: true);
            created = false;
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.script-adaptation-upda.write-cache-async.65f220b6", handledRoute: true);
            RecordFailure(stage, error, correlation);
            throw;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.script-adaptation-upda.write-cache-async.8487dcca", handledRoute: true);
                    RecordFailure(operation + "-delete-temporary", error, correlation);
                }
            }
        }
    }

    internal static async Task<FileStream> LockCacheAsync(string directory, string operation, string correlation, CancellationToken token)
    {
        var path = Path.Combine(directory, "update.lock");
        var clock = Stopwatch.StartNew();
        var retries = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (retries > 0) FailureLog.Write(operation + "-recovered", correlation: correlation,
                        observations: retries, elapsedMs: clock.ElapsedMilliseconds, level: FailureLog.Level.Info);
                    return stream;
                }
                catch (IOException error) when (retries < 20 && (error.HResult & 0xffff) is 32 or 33)
                {
                    if (retries++ == 0) FailureLog.Write(operation + "-busy", error, correlation, level: FailureLog.Level.Info);
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            FailureLog.Write(operation + "-unavailable", error, correlation, observations: retries,
                elapsedMs: clock.ElapsedMilliseconds, level: FailureLog.Level.Warning);
            throw;
        }
    }

    private static bool CheckRevision(ScriptAdaptationPackage candidate, ScriptAdaptationPackage? current)
    {
        if (current is null || candidate.Library.Rev > current.Library.Rev) return false;
        if (candidate.Library.Rev == current.Library.Rev && candidate.PayloadHash == current.PayloadHash) return true;
        throw new InvalidDataException("远端适配包版本倒退或同版本内容不一致。");
    }

    private static void Activate(ScriptAdaptationPackage? package, string correlation)
    {
        if (package is null || package.Library.Rev <= LaunchPresetStore.Library.Rev) return;
        _installed = package;
        LaunchPresetStore.Activate(package.Library);
        FailureLog.Write("script-adaptation.library-activated", correlation: correlation, code: package.Library.Rev, level: FailureLog.Level.Info);
        Notify(LibraryChanged, "script-adaptation.library-observer", correlation);
        Notify(Changed, "script-adaptation.status-observer", correlation);
    }

    private static string SetResult(string result, string correlation)
    {
        Volatile.Write(ref _lastResult, result);
        Notify(Changed, "script-adaptation.status-observer", correlation);
        return result;
    }

    internal static void Notify(Action<string>? observers, string operation, string correlation)
    {
        if (observers is null) return;
        foreach (Action<string> observer in observers.GetInvocationList())
        {
            try { observer(correlation); }
            catch (Exception error) { FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning); }
        }
    }

    private static byte[] ReadPublicKey()
    {
        try
        {
            var base64 = typeof(ScriptAdaptationUpdates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "YomoriAdaptationPublicKey")?.Value;
            if (string.IsNullOrEmpty(base64)) return Array.Empty<byte>();
            var bytes = Convert.FromBase64String(base64);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var length);
            if (length != bytes.Length || key.KeySize != 256) throw new CryptographicException("适配公钥格式无效。");
            return bytes;
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            FailureLog.Write("script-adaptation.read-public-key", error);
            return Array.Empty<byte>();
        }
    }
}
