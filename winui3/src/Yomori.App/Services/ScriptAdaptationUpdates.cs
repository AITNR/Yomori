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
    private static EntityTagHeaderValue? _iconEtag;
    private static ScriptAdaptationIconPackage? _icons;
    private static Task<string>? _inFlight;
    private static string _lastResult = string.Empty;

    internal static string LastResult => Volatile.Read(ref _lastResult);
    internal static event Action? Changed;
    internal static event Action? LibraryChanged;
    internal static event Action? IconsChanged;
    internal static bool IsConfigured => PublicKey.Value.Length != 0;

    internal static byte[]? FindIcon(string id) => Volatile.Read(ref _icons)?.Icons.GetValueOrDefault(id);

    internal static Task<string> CheckAsync(UpdateNetworkSettings network)
    {
        lock (Gate)
        {
            if (_inFlight is { IsCompleted: false }) return _inFlight;
            return _inFlight = Task.Run(async () =>
            {
                if (!IsConfigured) return SetResult("当前构建使用内置脚本适配。");
                var icons = CheckIconsAsync(network);
                var result = await CheckCoreAsync(network).ConfigureAwait(false);
                var iconResult = await icons.ConfigureAwait(false);
                return iconResult is null ? result : SetResult($"{result} {iconResult}");
            });
        }
    }

    private static async Task<string> CheckCoreAsync(UpdateNetworkSettings network)
    {
        var initial = ReadCache(CachePath);
        Activate(initial ?? ReadCache(BackupPath));
        if (initial?.PayloadHash != _installed?.PayloadHash) _etag = null;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            using var response = await DownloadAsync(ScriptAdaptationPackage.AssetName, _etag, network, budget.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified) return SetResult("脚本适配已是最新。");
            if (response.StatusCode == HttpStatusCode.NotFound) return SetResult("暂无在线适配包，继续使用当前版本。");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > ScriptAdaptationPackage.MaxBytes)
                throw new InvalidDataException("适配包超过 1 MiB。");

            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, budget.Token).ConfigureAwait(false);
            var package = ScriptAdaptationPackage.Read(bytes, PublicKey.Value, AppVersion, LaunchPresetStore.Baseline);
            if (package.Library.Rev == LaunchPresetStore.Baseline.Rev && _installed is null)
            {
                _etag = response.Headers.ETag;
                return SetResult("脚本适配已是最新。");
            }
            var unchanged = CheckRevision(package, _installed);

            Directory.CreateDirectory(CacheDirectory);
            using var cacheLock = await LockCacheAsync(budget.Token).ConfigureAwait(false);
            var onDisk = ReadCache(CachePath);
            var cached = onDisk ?? ReadCache(BackupPath);
            if (cached is not null && cached.Library.Rev > package.Library.Rev)
            {
                Activate(cached);
                return SetResult($"已使用本机较新的脚本适配 v{cached.Library.Rev}。");
            }

            var cachedSame = CheckRevision(package, cached);
            if (!cachedSame || onDisk is null)
            {
                await WriteCacheAsync(CachePath, bytes, onDisk is not null, budget.Token).ConfigureAwait(false);
            }

            Activate(package);
            _etag = response.Headers.ETag;
            return SetResult(unchanged ? "脚本适配已是最新。" : $"已更新脚本适配至 v{package.Library.Rev}。");
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            var reason = ex switch
            {
                InvalidDataException => ex.Message,
                OperationCanceledException => "请求超时",
                _ => ex.GetType().Name,
            };
            return SetResult($"适配检查失败（{reason}），继续使用 v{LaunchPresetStore.Library.Rev}。");
        }
    }

    private static async Task<string?> CheckIconsAsync(UpdateNetworkSettings network)
    {
        ScriptAdaptationIconPackage Decode(byte[] bytes) => ScriptAdaptationIconPackage.Read(bytes, PublicKey.Value);
        var initial = ReadCache(IconCachePath, Decode);
        ActivateIcons(initial ?? ReadCache(IconCachePath + ".previous", Decode));
        if (initial?.PayloadHash != _icons?.PayloadHash) _iconEtag = null;

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            using var response = await DownloadAsync(ScriptAdaptationIconPackage.AssetName, _iconEtag, network, budget.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > ScriptAdaptationPackage.MaxBytes)
                throw new InvalidDataException("脚本图标包超过 1 MiB。");
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, budget.Token).ConfigureAwait(false);
            var candidate = Decode(bytes);
            if (_icons is { } current && (candidate.Revision < current.Revision ||
                candidate.Revision == current.Revision && candidate.PayloadHash != current.PayloadHash))
                throw new InvalidDataException("脚本图标包版本倒退或同版本内容不一致。");

            Directory.CreateDirectory(CacheDirectory);
            using var cacheLock = await LockCacheAsync(budget.Token).ConfigureAwait(false);
            var onDisk = ReadCache(IconCachePath, Decode);
            var cached = onDisk ?? ReadCache(IconCachePath + ".previous", Decode);
            if (cached is not null && cached.Revision > candidate.Revision)
                return ActivateIcons(cached) ? "已更新脚本图标。" : null;
            if (cached?.Revision == candidate.Revision && cached.PayloadHash != candidate.PayloadHash)
                throw new InvalidDataException("脚本图标包同版本内容不一致。");
            if (onDisk?.PayloadHash != candidate.PayloadHash)
                await WriteCacheAsync(IconCachePath, bytes, onDisk is not null, budget.Token).ConfigureAwait(false);

            _iconEtag = response.Headers.ETag;
            return ActivateIcons(candidate) ? "已更新脚本图标。" : null;
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            Trace.TraceWarning("Script icon update unavailable: {0}", ex.GetType().Name);
            return "图标检查失败，继续使用当前图标。";
        }
    }

    private static bool ActivateIcons(ScriptAdaptationIconPackage? package)
    {
        if (package is null || package.Revision <= (_icons?.Revision ?? 0)) return false;
        Volatile.Write(ref _icons, package);
        IconsChanged?.Invoke();
        return true;
    }

    private static bool IsUpdateError(Exception ex) => ex is HttpRequestException or OperationCanceledException or IOException
        or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException or ArgumentException
        or InvalidOperationException or KeyNotFoundException or NotSupportedException or FormatException or OverflowException;

    private static async Task<HttpResponseMessage> DownloadAsync(string asset, EntityTagHeaderValue? etag,
        UpdateNetworkSettings network, CancellationToken token)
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
            response.Dispose();
            if (location is null || !Uri.TryCreate(uri, location, out var next) || next.Scheme != Uri.UriSchemeHttps
                || next.UserInfo.Length != 0 || !next.IsDefaultPort
                || next.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                throw new InvalidDataException("适配包下载被重定向到未知来源。");
            }
            uri = next;
        }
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

    private static ScriptAdaptationPackage? ReadCache(string path) => ReadCache(path,
        bytes => ScriptAdaptationPackage.Read(bytes, PublicKey.Value, AppVersion, LaunchPresetStore.Baseline));

    private static T? ReadCache<T>(string path, Func<byte[], T> decode) where T : class
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is < 1 or > ScriptAdaptationPackage.MaxBytes) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return decode(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            Trace.TraceWarning("Script adaptation cache unavailable: {0}", ex.GetType().Name);
            return null;
        }
    }

    private static async Task WriteCacheAsync(string path, byte[] bytes, bool hasValidPrevious, CancellationToken token)
    {
        var temp = Path.Combine(CacheDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
            if (hasValidPrevious) File.Replace(temp, path, path + ".previous", ignoreMetadataErrors: true);
            else File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static async Task<FileStream> LockCacheAsync(CancellationToken token)
    {
        var path = Path.Combine(CacheDirectory, "update.lock");
        for (var retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (retry < 20) { await Task.Delay(100, token).ConfigureAwait(false); }
        }
    }

    private static bool CheckRevision(ScriptAdaptationPackage candidate, ScriptAdaptationPackage? current)
    {
        if (current is null || candidate.Library.Rev > current.Library.Rev) return false;
        if (candidate.Library.Rev == current.Library.Rev && candidate.PayloadHash == current.PayloadHash) return true;
        throw new InvalidDataException("远端适配包版本倒退或同版本内容不一致。");
    }

    private static void Activate(ScriptAdaptationPackage? package)
    {
        if (package is null || package.Library.Rev <= LaunchPresetStore.Library.Rev) return;
        _installed = package;
        LaunchPresetStore.Activate(package.Library);
        LibraryChanged?.Invoke();
        Changed?.Invoke();
    }

    private static string SetResult(string result)
    {
        Volatile.Write(ref _lastResult, result);
        Changed?.Invoke();
        return result;
    }

    private static byte[] ReadPublicKey()
    {
        var base64 = typeof(ScriptAdaptationUpdates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "YomoriAdaptationPublicKey")?.Value;
        try { return Convert.FromBase64String(base64 ?? string.Empty); }
        catch (FormatException) { return Array.Empty<byte>(); }
    }
}
