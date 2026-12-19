using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal sealed record MasDownloadOptions
{
    internal long MaxFileBytes { get; init; } = 4L * 1024 * 1024 * 1024;
    internal long MaxTotalBytes { get; init; } = 8L * 1024 * 1024 * 1024;
    internal int MaxRedirects { get; init; } = 4;
    internal int Attempts { get; init; } = 3;
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan TotalTimeout { get; init; } = TimeSpan.FromHours(2);
    internal int MaxConcurrent { get; init; } = 4;
}

/// <summary>
/// MAS 执行器的下载中心宿主服务。只允许固定可信来源，按请求身份隔离目录，
/// 通过 .part 临时文件写入、校验后原子改名；未完成或取消的轮次不会报告成功。
/// </summary>
internal sealed class MasDownloadService : IAsyncDisposable
{
    private static readonly HashSet<string> TrustedGitHubRepositories = new(StringComparer.OrdinalIgnoreCase)
    {
        "babalae/better-genshin-impact",
        "MaaAssistantArknights/MaaAssistantArknights",
        "MaaAssistantArknights/MaaRelease",
        "MaaAssistantArknights/MaaResource",
        "nikkigallery/Whimbox",
        "BlueArchiveArisHelper/BAAH",
    };

    private sealed class DownloadSizeLimitException : Exception
    {
    }

    private sealed class DownloadHashMismatchException : Exception
    {
    }

    private sealed class DownloadTimeoutException : TimeoutException
    {
        internal bool TotalExpired { get; }

        internal DownloadTimeoutException(string message, bool totalExpired) : base(message)
        {
            TotalExpired = totalExpired;
        }
    }

    private sealed class Entry
    {
        internal Entry(MasDownloadRequest request)
        {
            Request = request;
        }

        internal MasDownloadRequest Request { get; }
        internal CancellationTokenSource Cancel { get; } = new();
        internal string Generation = Guid.NewGuid().ToString("N");
        internal string State = "pending";
        internal string? Path;
        internal string? ErrorCode;
        internal bool WriterUnconfirmed;
        internal long Downloaded;
        internal long Total;
        internal double Speed;
        internal bool SucceededCounted;
        internal Task Task = Task.CompletedTask;
    }

    private readonly HttpClient _client;
    private readonly string _root;
    private readonly MasDownloadOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _slots;
    private long _totalCommitted;
    private bool _disposed;

    internal MasDownloadService(string root, HttpMessageHandler handler, MasDownloadOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("MAS 下载目录无效", nameof(root));
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        _root = Path.GetFullPath(root);
        _options = options ?? new MasDownloadOptions();
        if (_options.MaxFileBytes <= 0 || _options.MaxTotalBytes <= 0 || _options.MaxRedirects < 0 ||
            _options.Attempts < 1 || _options.MaxConcurrent < 1 || _options.RetryDelay < TimeSpan.Zero)
            throw new ArgumentException("MAS 下载限制无效");
        _slots = new SemaphoreSlim(_options.MaxConcurrent, _options.MaxConcurrent);
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Yomori/1.0");
    }

    internal JsonObject Handle(JsonObject data)
    {
        if (data["request"] is not JsonObject requestNode)
            throw new InvalidDataException("MAS 下载请求缺失");
        if (data["start"] is not JsonValue startValue || !startValue.TryGetValue<bool>(out var start))
            throw new InvalidDataException("MAS 下载启动标记无效");
        var request = ParseRequest(requestNode);
        var key = request.CacheKey;
        lock (_gate)
        {
            if (_disposed) throw new InvalidOperationException("MAS 宿主正在关闭");
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (!start) throw new InvalidOperationException("执行器未登记该下载请求");
                entry = new Entry(request);
                _entries[key] = entry;
                Start(entry);
            }
            else
            {
                if (!SameRequest(entry.Request, request))
                    throw new InvalidOperationException("下载请求与已登记请求不一致");
                if (entry.State == "succeeded" && (entry.Path is null || !File.Exists(entry.Path)))
                {
                    if (entry.SucceededCounted)
                    {
                        _totalCommitted = Math.Max(0, _totalCommitted - entry.Downloaded);
                        entry.SucceededCounted = false;
                    }
                    entry.Generation = Guid.NewGuid().ToString("N");
                    entry.State = "pending";
                    entry.Path = null;
                    entry.ErrorCode = null;
                    entry.WriterUnconfirmed = false;
                    entry.Downloaded = 0;
                    entry.Total = 0;
                    entry.Speed = 0;
                    Start(entry);
                }
            }
            return SnapshotLocked(entry);
        }
    }

    private void Start(Entry entry)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, entry.Cancel.Token);
        entry.Task = Task.Run(() => RunAsync(entry, linked));
    }

    private async Task RunAsync(Entry entry, CancellationTokenSource linked)
    {
        using var linkedScope = linked;
        var token = linked.Token;
        var request = entry.Request;
        var generation = entry.Generation;
        var directory = Path.Combine(_root, ResourceKey(request.CacheKey),
            $"{request.IdentityType}-{IdentityKey(request)}-{generation}");
        var finalPath = EnsureUnderRoot(Path.Combine(directory, "package"));
        var partPath = finalPath + ".part";
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    if (entry.State != "cancelling") entry.State = "running";
                    entry.ErrorCode = null;
                    entry.Downloaded = 0;
                    entry.Total = 0;
                    entry.Speed = 0;
                }
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        await DownloadAttemptAsync(entry, request, partPath, finalPath, token).ConfigureAwait(false);
                        return;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        FailureLog.Write("mas.download.cancelled", level: FailureLog.Level.Info);
                        throw;
                    }
                    catch (Exception error) when (attempt < _options.Attempts && IsRetryable(error))
                    {
                        FailureLog.Write("mas.download.retry", level: FailureLog.Level.Info,
                            code: ErrorCode(error).GetHashCode(StringComparison.Ordinal));
                        CleanupPartial(entry, partPath, directory);
                        if (entry.WriterUnconfirmed) throw;
                        var delay = TimeSpan.FromTicks(_options.RetryDelay.Ticks * (1L << Math.Min(attempt - 1, 8)));
                        lock (_gate)
                        {
                            entry.State = "retrying";
                            entry.ErrorCode = ErrorCode(error);
                            entry.Downloaded = 0;
                            entry.Total = 0;
                            entry.Speed = 0;
                        }
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("mas.download.cancelled", level: FailureLog.Level.Info);
            CleanupPartial(entry, partPath, directory);
            lock (_gate)
            {
                entry.State = "cancelled";
                entry.ErrorCode = "OperationCanceledException";
                entry.Path = null;
            }
        }
        catch (Exception error)
        {
            CleanupPartial(entry, partPath, directory);
            var code = ErrorCode(error);
            FailureLog.Write("mas.download.failed", code: code.GetHashCode(StringComparison.Ordinal),
                level: FailureLog.Level.Warning);
            lock (_gate)
            {
                entry.State = "failed";
                entry.ErrorCode = code;
                entry.Path = null;
            }
        }
    }

    private async Task DownloadAttemptAsync(Entry entry, MasDownloadRequest request, string partPath,
        string finalPath, CancellationToken token)
    {
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (_options.TotalTimeout != Timeout.InfiniteTimeSpan) totalCts.CancelAfter(_options.TotalTimeout);
        var attemptToken = totalCts.Token;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
            if (File.Exists(partPath)) File.Delete(partPath);
            using var response = await SendWithRedirectsAsync(request.Url, attemptToken, token).ConfigureAwait(false);
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > 0)
            {
                if (contentLength.Value > _options.MaxFileBytes) throw new DownloadSizeLimitException();
                lock (_gate)
                {
                    if (_totalCommitted + ActiveBytesLocked() + contentLength.Value > _options.MaxTotalBytes)
                        throw new DownloadSizeLimitException();
                    entry.Total = contentLength.Value;
                }
            }

            await using var input = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            IncrementalHash? hash = request.ExpectedSha256 is null
                ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                await using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, 81920, useAsync: true))
                {
                    while (true)
                    {
                        int read;
                        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(attemptToken))
                        {
                            if (_options.IdleTimeout != Timeout.InfiniteTimeSpan) readCts.CancelAfter(_options.IdleTimeout);
                            try
                            {
                                read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                                                                     !attemptToken.IsCancellationRequested)
                            {
                                FailureLog.Write("mas.download.read-timeout", level: FailureLog.Level.Info);
                                throw new DownloadTimeoutException("MAS 下载读取超时", totalExpired: false);
                            }
                        }
                        if (read == 0) break;
                        lock (_gate)
                        {
                            if (entry.Downloaded + read > _options.MaxFileBytes ||
                                _totalCommitted + ActiveBytesLocked() + read > _options.MaxTotalBytes)
                                throw new DownloadSizeLimitException();
                            entry.Downloaded += read;
                            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                            entry.Speed = elapsed > 0 ? entry.Downloaded / elapsed : 0;
                        }
                        hash?.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), attemptToken).ConfigureAwait(false);
                    }
                    await output.FlushAsync(attemptToken).ConfigureAwait(false);
                }

                if (hash is not null)
                {
                    var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actual, request.ExpectedSha256, StringComparison.Ordinal))
                        throw new DownloadHashMismatchException();
                }
            }
            finally
            {
                hash?.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var finalSize = new FileInfo(partPath).Length;
            if (contentLength is > 0 && finalSize != contentLength.Value)
                throw new IOException("MAS 下载字节数与响应长度不一致");
            if (finalSize > _options.MaxFileBytes) throw new DownloadSizeLimitException();
            File.Move(partPath, finalPath, overwrite: false);
            lock (_gate)
            {
                _totalCommitted += finalSize;
                entry.State = "succeeded";
                entry.Path = finalPath;
                entry.ErrorCode = null;
                entry.WriterUnconfirmed = false;
                entry.Downloaded = finalSize;
                entry.Total = contentLength is > 0 ? contentLength.Value : finalSize;
                entry.SucceededCounted = true;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && totalCts.IsCancellationRequested)
        {
            FailureLog.Write("mas.download.total-timeout", level: FailureLog.Level.Info);
            throw new DownloadTimeoutException("MAS 下载总超时", totalExpired: true);
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(string url, CancellationToken attemptToken,
        CancellationToken cancelToken)
    {
        var uri = new Uri(url, UriKind.Absolute);
        for (var hop = 0; hop <= _options.MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
            if (_options.ConnectTimeout != Timeout.InfiniteTimeSpan) sendCts.CancelAfter(_options.ConnectTimeout);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested &&
                                                       !attemptToken.IsCancellationRequested)
            {
                FailureLog.Write("mas.download.request-timeout", level: FailureLog.Level.Info);
                throw new DownloadTimeoutException("MAS 下载请求超时", totalExpired: false);
            }

            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop == _options.MaxRedirects ||
                    !Uri.TryCreate(uri, location, out var next))
                    throw new InvalidDataException("MAS 下载重定向无效");
                ValidateSource(next, initial: false);
                uri = next;
                continue;
            }
            if (status is < 200 or >= 300)
            {
                response.Dispose();
                throw new HttpRequestException($"MAS 下载 HTTP {status}", null, (HttpStatusCode)status);
            }
            return response;
        }
        throw new InvalidDataException("MAS 下载重定向次数过多");
    }

    private void CleanupPartial(Entry entry, string partPath, string directory)
    {
        try
        {
            if (File.Exists(partPath)) File.Delete(partPath);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate)
            {
                entry.WriterUnconfirmed = true;
            }
            FailureLog.Write("mas.download.cleanup", level: FailureLog.Level.Warning,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
        }
    }

    private long ActiveBytesLocked()
    {
        long total = 0;
        foreach (var entry in _entries.Values)
        {
            if (entry.State is "pending" or "running" or "retrying" or "cancelling")
                total += entry.Downloaded;
        }
        return total;
    }

    private JsonObject SnapshotLocked(Entry entry)
    {
        var request = entry.Request;
        return new JsonObject
        {
            ["url"] = request.Url,
            ["key"] = request.Key,
            ["identity_type"] = request.IdentityType,
            ["identity"] = request.Identity,
            ["generation"] = entry.Generation,
            ["state"] = entry.State,
            ["path"] = entry.State == "succeeded" ? entry.Path : null,
            ["error_code"] = entry.ErrorCode,
            ["writer_unconfirmed"] = entry.WriterUnconfirmed,
            ["downloaded"] = entry.Downloaded,
            ["total"] = entry.Total,
            ["speed"] = entry.Speed,
        };
    }

    private string EnsureUnderRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var prefix = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MAS 下载路径越界");
        return full;
    }

    private static MasDownloadRequest ParseRequest(JsonObject request)
    {
        foreach (var (name, node) in request)
        {
            if (name is not ("url" or "key" or "rid" or "content_hash" or "downloader"))
                throw new InvalidDataException("MAS 下载请求包含未知字段");
            if (node is not null && node is not JsonValue)
                throw new InvalidDataException("MAS 下载请求字段类型无效");
        }
        var url = RequiredText(request, "url", 2048);
        var key = OptionalText(request, "key", 512);
        var rid = OptionalText(request, "rid", 256);
        var contentHash = OptionalText(request, "content_hash", 128);
        if (contentHash is not null)
        {
            var raw = contentHash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? contentHash[7..] : contentHash;
            if (raw.Length != 64 || !raw.All(Uri.IsHexDigit))
                throw new InvalidDataException("MAS 下载内容哈希无效");
        }
        var downloader = OptionalText(request, "downloader", 16);
        if (downloader is not (null or "builtin" or "fluxdown"))
            throw new InvalidDataException("MAS 下载器类型无效");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("MAS 下载地址无效");
        ValidateSource(uri, initial: true);
        return new MasDownloadRequest(url, key, rid, contentHash, downloader);
    }

    private static string RequiredText(JsonObject source, string name, int max)
    {
        if (source[name] is JsonValue value && value.TryGetValue<string>(out var text) &&
            ValidText(text, max))
            return text;
        throw new InvalidDataException("MAS 下载请求字段无效");
    }

    private static string? OptionalText(JsonObject source, string name, int max)
    {
        if (!source.ContainsKey(name) || source[name] is null) return null;
        if (source[name] is JsonValue value && value.TryGetValue<string>(out var text) &&
            ValidText(text, max))
            return text;
        throw new InvalidDataException("MAS 下载请求字段无效");
    }

    private static bool ValidText(string? text, int max) =>
        !string.IsNullOrEmpty(text) && text.Length <= max && text.All(ch => !char.IsControl(ch));

    private static bool SameRequest(MasDownloadRequest left, MasDownloadRequest right) =>
        string.Equals(left.Url, right.Url, StringComparison.Ordinal) &&
        string.Equals(left.Key, right.Key, StringComparison.Ordinal) &&
        string.Equals(left.Rid, right.Rid, StringComparison.Ordinal) &&
        string.Equals(left.ContentHash, right.ContentHash, StringComparison.Ordinal) &&
        string.Equals(left.Downloader, right.Downloader, StringComparison.Ordinal);

    private static void ValidateSource(Uri uri, bool initial)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAS 下载仅允许 HTTPS");
        if (uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Port != 443)
            throw new InvalidDataException("MAS 下载地址端口或凭据无效");
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            throw new InvalidDataException("MAS 下载不允许 IP 地址");
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host is "localhost" || host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".localhost", StringComparison.Ordinal) || host.Any(char.IsWhiteSpace))
            throw new InvalidDataException("MAS 下载来源主机无效");
        if (uri.Fragment.Length != 0 || uri.AbsolutePath.Length == 0 || uri.AbsolutePath.Length > 2048)
            throw new InvalidDataException("MAS 下载地址路径无效");
        var decoded = Uri.UnescapeDataString(uri.AbsolutePath);
        var query = Uri.UnescapeDataString(uri.Query);
        if (decoded.Contains('\\') || decoded.Any(char.IsControl) || query.Any(char.IsControl) ||
            decoded.Split('/').Any(segment => segment is "." or ".."))
            throw new InvalidDataException("MAS 下载地址路径无效");
        if (!TrustedSource(host, uri.AbsolutePath, initial))
            throw new InvalidDataException("MAS 下载来源不在受信任范围");
    }

    private static bool TrustedSource(string host, string path, bool initial)
    {
        if (host == "github.com") return TrustedGitHubPath(path);
        if (host is "data.auto-mas.top" or "data2.auto-mas.top")
            return path.StartsWith("/api/v1/files/auto-mas/", StringComparison.Ordinal);
        if (host == "mirrorchyan.com" || host.EndsWith(".mirrorchyan.com", StringComparison.Ordinal))
            return true;
        if (!initial && host == "codeload.github.com") return TrustedGitHubPath(path);
        if (!initial && host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
            return true;
        return false;
    }

    private static bool TrustedGitHubPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && TrustedGitHubRepositories.Contains(parts[0] + "/" + parts[1]);
    }

    private static string ResourceKey(string cacheKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))).ToLowerInvariant();

    private static string IdentityKey(MasDownloadRequest request)
    {
        var identity = JsonSerializer.Serialize(new[] { request.IdentityType, request.Identity ?? string.Empty });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static bool IsRetryable(Exception error) => error switch
    {
        DownloadTimeoutException timeout => !timeout.TotalExpired,
        DownloadSizeLimitException or DownloadHashMismatchException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException => false,
        HttpRequestException { StatusCode: { } status } =>
            (int)status is 408 or 425 or 429 || (int)status >= 500,
        HttpRequestException => true,
        TimeoutException => true,
        IOException => true,
        _ => false,
    };

    private static string ErrorCode(Exception error) => error switch
    {
        DownloadSizeLimitException => "DownloadSizeLimit",
        DownloadHashMismatchException => "DownloadHashMismatch",
        DownloadTimeoutException or TimeoutException => "TimeoutException",
        HttpRequestException { StatusCode: not null } => "HTTPStatusError",
        HttpRequestException => "HttpRequestException",
        OperationCanceledException => "OperationCanceledException",
        InvalidDataException => "InvalidDataException",
        IOException => "IOException",
        UnauthorizedAccessException => "UnauthorizedAccessException",
        _ => error.GetType().Name,
    };

    public async ValueTask DisposeAsync()
    {
        List<Entry> entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = _entries.Values.ToList();
            foreach (var entry in entries)
            {
                if (IsActive(entry.State)) entry.State = "cancelling";
            }
        }
        _shutdown.Cancel();
        foreach (var entry in entries) entry.Cancel.Cancel();
        try
        {
            await Task.WhenAll(entries.Select(entry => entry.Task)).WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            FailureLog.Write("mas.download.dispose-timeout", level: FailureLog.Level.Info);
        }
        lock (_gate)
        {
            foreach (var entry in entries)
            {
                if (IsActive(entry.State))
                {
                    entry.State = "cancelled";
                    entry.ErrorCode = "OperationCanceledException";
                    entry.Path = null;
                }
                entry.Cancel.Dispose();
            }
        }
        _slots.Dispose();
        _client.Dispose();
        _shutdown.Dispose();
    }

    private static bool IsActive(string state) =>
        state is "pending" or "running" or "retrying" or "cancelling";
}

internal sealed record MasDownloadRequest(string Url, string? Key, string? Rid, string? ContentHash,
    string? Downloader)
{
    internal string CacheKey => Key ?? Url;

    internal string IdentityType => Rid is not null ? "rid" : ContentHash is not null ? "hash" : "null";

    internal string? Identity => Rid ?? ContentHash;

    internal string? ExpectedSha256
    {
        get
        {
            if (ContentHash is null) return null;
            var raw = ContentHash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? ContentHash[7..] : ContentHash;
            return raw.ToLowerInvariant();
        }
    }
}
