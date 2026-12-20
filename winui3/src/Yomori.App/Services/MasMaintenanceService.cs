using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal sealed record MasMaintenanceOptions
{
    internal Uri Source { get; init; } =
        new("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan SuccessTtl { get; init; } = TimeSpan.FromHours(1);
    internal TimeSpan RetryTtl { get; init; } = TimeSpan.FromSeconds(60);
    internal int MaxBytes { get; init; } = 1024 * 1024;
    internal int MaxRedirects { get; init; } = 4;
    internal string? CachePath { get; init; }
}

internal sealed record MasMaintenanceWindow(DateTimeOffset Start, DateTimeOffset End);

internal sealed record MasMaintenanceFetchResult(bool NotModified, byte[]? Bytes, string? EntityTag);

internal sealed record MasMaintenanceCacheState(string Content, string EntityTag, DateTimeOffset CheckedAt);

/// <summary>
/// 查询 AUTO-MAS 公开维护公告。只消费 arknights 与 endfield；刷新失败或超时降级为无维护，
/// 用户取消必须原样传播。时间输出限制为最多 6 位小数，兼容 Python fromisoformat。
/// </summary>
internal sealed class MasMaintenanceService : IDisposable
{
    private static readonly string[] SupportedGames = ["arknights", "endfield"];
    private static readonly Regex ExplicitOffset = new(
        @"(?:[zZ]|[+-]\d{2}:?\d{2}(?::?\d{2}(?:\.\d+)?)?)$", RegexOptions.CultureInvariant);

    private readonly HttpClient _client;
    private readonly MasMaintenanceOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _gate = new();
    private Dictionary<string, MasMaintenanceWindow> _windows = new(StringComparer.Ordinal);
    private DateTimeOffset _nextRefresh = DateTimeOffset.MinValue;
    private bool _disposed;

    internal MasMaintenanceService(HttpMessageHandler handler, MasMaintenanceOptions? options = null,
        TimeProvider? time = null)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        _options = options ?? new MasMaintenanceOptions();
        if (_options.MaxBytes <= 0 || _options.MaxRedirects < 0 || _options.Timeout <= TimeSpan.Zero ||
            _options.SuccessTtl <= TimeSpan.Zero || _options.RetryTtl <= TimeSpan.Zero)
            throw new ArgumentException("MAS 维护查询配置无效");
        _time = time ?? TimeProvider.System;
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Yomori/1.0");
    }

    internal static bool ValidGame(string? game) =>
        game is { Length: > 0 and <= 64 } &&
        game.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    internal async Task<JsonArray?> GetActiveAsync(string game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ValidGame(game)) throw new InvalidDataException("MAS 维护查询游戏标识无效");
        if (_time.GetUtcNow() >= NextRefresh()) await RefreshIfNeededAsync(token).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        MasMaintenanceWindow? window;
        lock (_gate)
        {
            _windows.TryGetValue(game, out window);
        }
        if (window is null || now < window.Start || now >= window.End) return null;
        return new JsonArray(FormatIso(window.Start), FormatIso(window.End));
    }

    private DateTimeOffset NextRefresh()
    {
        lock (_gate)
        {
            return _nextRefresh;
        }
    }

    private async Task RefreshIfNeededAsync(CancellationToken token)
    {
        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_time.GetUtcNow() < NextRefresh()) return;
            await RefreshCoreAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshCoreAsync(CancellationToken token)
    {
        var now = _time.GetUtcNow();
        var cache = LoadCache();
        Dictionary<string, MasMaintenanceWindow>? cachedWindows = null;
        if (cache is not null)
        {
            try
            {
                cachedWindows = Parse(Encoding.UTF8.GetBytes(cache.Content));
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.maintenance.cache-invalid", level: FailureLog.Level.Info,
                    code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            }
        }
        if (cachedWindows is not null && cache is not null)
        {
            var remaining = _options.SuccessTtl - (now - cache.CheckedAt);
            if (remaining > TimeSpan.Zero && remaining <= _options.SuccessTtl)
            {
                lock (_gate)
                {
                    _windows = cachedWindows;
                    _nextRefresh = now + remaining;
                }
                return;
            }
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            var result = await FetchAsync(timeout.Token,
                cachedWindows is not null ? cache?.EntityTag : null).ConfigureAwait(false);
            Dictionary<string, MasMaintenanceWindow> windows;
            string content;
            string entityTag;
            if (result.NotModified)
            {
                if (cachedWindows is null || cache is null)
                    throw new InvalidDataException("维护信息未变更但本地缓存无效");
                windows = cachedWindows;
                content = cache.Content;
                entityTag = cache.EntityTag;
            }
            else
            {
                var bytes = result.Bytes ?? throw new InvalidDataException("维护信息响应为空");
                windows = Parse(bytes);
                content = Encoding.UTF8.GetString(bytes);
                entityTag = result.EntityTag ?? string.Empty;
            }
            SaveCache(_time.GetUtcNow(), content, entityTag);
            lock (_gate)
            {
                _windows = windows;
                _nextRefresh = _time.GetUtcNow() + _options.SuccessTtl;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("mas.maintenance.cancelled", level: FailureLog.Level.Info);
            throw;
        }
        catch (Exception error) when (Degradable(error))
        {
            FailureLog.Write("mas.maintenance.refresh-failed",
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal), level: FailureLog.Level.Warning);
            lock (_gate)
            {
                _windows = new Dictionary<string, MasMaintenanceWindow>(StringComparer.Ordinal);
                _nextRefresh = _time.GetUtcNow() + _options.RetryTtl;
            }
        }
    }

    private async Task<MasMaintenanceFetchResult> FetchAsync(CancellationToken token, string? ifNoneMatch)
    {
        var uri = _options.Source;
        for (var hop = 0; hop <= _options.MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/json");
            if (!string.IsNullOrEmpty(ifNoneMatch))
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                if (location is null || hop == _options.MaxRedirects || !Uri.TryCreate(uri, location, out var next))
                    throw new InvalidDataException("MAS 维护信息重定向无效");
                ValidateRedirect(next);
                uri = next;
                continue;
            }
            if (status == 304)
                return new MasMaintenanceFetchResult(true, null, null);
            if (status != 200)
                throw new HttpRequestException($"MAS 维护信息 HTTP {status}", null, response.StatusCode);
            var length = response.Content.Headers.ContentLength;
            if (length is > 0 && length.Value > _options.MaxBytes)
                throw new InvalidDataException("MAS 维护信息过大");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, token).ConfigureAwait(false);
            return new MasMaintenanceFetchResult(false, bytes, ReadEntityTag(response));
        }
        throw new InvalidDataException("MAS 维护信息重定向次数过多");
    }

    private static string? ReadEntityTag(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("ETag", out var values)) return null;
        var value = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 256 || value.Any(char.IsControl)) return null;
        return value;
    }

    private MasMaintenanceCacheState? LoadCache()
    {
        var path = _options.CachePath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > (long)_options.MaxBytes * 2 + 1024) return null;
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject root) return null;
            if (root["content"] is not JsonValue contentValue ||
                !contentValue.TryGetValue<string>(out var content) ||
                content.Length > _options.MaxBytes)
                return null;
            if (root["etag"] is not JsonValue etagValue ||
                !etagValue.TryGetValue<string>(out var etag) ||
                etag.Length > 256 || etag.Any(char.IsControl))
                return null;
            if (root["checked_at"] is not JsonValue checkedValue ||
                !checkedValue.TryGetValue<string>(out var checkedText) ||
                !DateTimeOffset.TryParse(checkedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var checkedAt))
                return null;
            return new MasMaintenanceCacheState(content, etag, checkedAt);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mas.maintenance.cache-read", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            return null;
        }
    }

    private void SaveCache(DateTimeOffset checkedAt, string content, string entityTag)
    {
        var path = _options.CachePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var payload = new JsonObject
            {
                ["content"] = content,
                ["etag"] = entityTag,
                ["checked_at"] = checkedAt.ToString("O", CultureInfo.InvariantCulture),
            }.ToJsonString(new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, payload, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mas.maintenance.cache-write", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.maintenance.cache-cleanup", level: FailureLog.Level.Info,
                        code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
                }
            }
        }
    }

    private static void ValidateRedirect(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Port != 443 ||
            uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || uri.Fragment.Length != 0)
            throw new InvalidDataException("MAS 维护信息重定向来源无效");
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host is not ("data.auto-mas.top" or "data2.auto-mas.top"))
            throw new InvalidDataException("MAS 维护信息重定向来源无效");
        var decoded = Uri.UnescapeDataString(uri.AbsolutePath);
        var query = Uri.UnescapeDataString(uri.Query);
        if (decoded.Length == 0 || decoded.Length > 2048 || decoded.Contains('\\') ||
            decoded.Any(char.IsControl) || query.Any(char.IsControl) ||
            decoded.Split('/').Any(segment => segment is "." or ".."))
            throw new InvalidDataException("MAS 维护信息重定向路径无效");
    }

    private async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > _options.MaxBytes)
                throw new InvalidDataException("MAS 维护信息过大");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static Dictionary<string, MasMaintenanceWindow> Parse(byte[] bytes)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(bytes) as JsonObject
                ?? throw new InvalidDataException("MAS 维护信息不是对象");
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.maintenance.parse-failed", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            throw new InvalidDataException("MAS 维护信息不是有效 JSON", error);
        }
        if (root["schema_version"] is not JsonValue versionValue ||
            versionValue.GetValueKind() != JsonValueKind.Number ||
            !versionValue.TryGetValue<int>(out var version) || version != 1 ||
            versionValue.ToJsonString() != "1")
            throw new InvalidDataException("MAS 维护信息版本无效");
        if (root["games"] is not JsonObject games)
            throw new InvalidDataException("MAS 维护信息游戏列表无效");

        var windows = new Dictionary<string, MasMaintenanceWindow>(StringComparer.Ordinal);
        foreach (var game in SupportedGames)
        {
            if (!games.TryGetPropertyValue(game, out var itemNode)) continue;
            if (itemNode is not JsonObject item || !item.ContainsKey("maintenance"))
                throw new InvalidDataException("MAS 维护记录无效");
            var maintenance = item["maintenance"];
            if (maintenance is null) continue;
            if (maintenance is not JsonObject data)
                throw new InvalidDataException("MAS 维护时段无效");
            if (data["planned_start_at"] is not JsonValue startNode ||
                !startNode.TryGetValue<string>(out var startText) ||
                data["planned_end_at"] is not JsonValue endNode ||
                !endNode.TryGetValue<string>(out var endText))
                throw new InvalidDataException("MAS 维护时间无效");
            if (!TryParseAware(startText, out var start) || !TryParseAware(endText, out var end) || start >= end)
                throw new InvalidDataException("MAS 维护时间无效");
            windows[game] = new MasMaintenanceWindow(start, end);
        }
        return windows;
    }

    private static bool TryParseAware(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > 64 || trimmed.Any(char.IsControl)) return false;
        if (!ExplicitOffset.IsMatch(trimmed)) return false;
        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    internal static string FormatIso(DateTimeOffset value)
    {
        var local = value.DateTime;
        var text = local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var micros = (local.Ticks % TimeSpan.TicksPerSecond) / 10;
        if (micros != 0)
            text += "." + micros.ToString("D6", CultureInfo.InvariantCulture).TrimEnd('0');
        var offset = value.Offset;
        if (offset == TimeSpan.Zero)
        {
            text += "+00:00";
        }
        else
        {
            text += offset < TimeSpan.Zero ? "-" : "+";
            var duration = offset.Duration();
            text += duration.ToString(duration.Seconds == 0 ? @"hh\:mm" : @"hh\:mm\:ss",
                CultureInfo.InvariantCulture);
        }
        return text;
    }

    private static bool Degradable(Exception error) =>
        error is HttpRequestException or IOException or TimeoutException or OperationCanceledException or
            JsonException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        _refreshGate.Dispose();
    }
}
