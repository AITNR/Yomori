using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal static partial class MasCatalog
{
    private static readonly SemaphoreSlim ReleaseLookupSlots = new(2);
    private static readonly ConcurrentDictionary<string, (ReleaseChoices Releases, DateTimeOffset Fetched)> ReleaseCache = new();
    private static readonly TimeSpan ReleaseFreshness = TimeSpan.FromMinutes(5);
    internal sealed record ReleaseChoices(MasListing? Stable, MasListing? Preview);

    private static string ReleaseCacheKey(MasListing listing) =>
        NormalizeDistribution(listing.Package) + "|" + listing.UpstreamPluginId;

    internal static ReleaseChoices? CachedReleaseChoices(MasListing listing, out bool fresh)
    {
        var found = ReleaseCache.TryGetValue(ReleaseCacheKey(listing), out var item);
        fresh = found && DateTimeOffset.UtcNow - item.Fetched < ReleaseFreshness;
        return found ? item.Releases : null;
    }

    internal static string NormalizeDistribution(string package) =>
        System.Text.RegularExpressions.Regex.Replace(package, @"[-_.]+", "-").ToLowerInvariant();

    // Discovery only. File URLs in the index are never consumed by the client; only the
    // fixed PyPI metadata endpoint and metadata of the matching upstream plugin are read.
    internal static async Task<ReleaseChoices?> ReadReleaseChoicesAsync(
        MasListing listing, UpdateNetworkSettings settings, CancellationToken token)
    {
        if (!listing.FromUpstream || !IsPackage(listing.Package) || listing.UpstreamPluginId.Length == 0)
            return null;
        var cached = CachedReleaseChoices(listing, out var fresh);
        if (fresh) return cached;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await ReleaseLookupSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cached = CachedReleaseChoices(listing, out fresh);
            if (fresh) return cached;
            var client = UpdateService.NetworkClient(settings, allowAutoRedirect: false);
            var package = NormalizeDistribution(listing.Package);
            var uri = "https://pypi.org/pypi/" + Uri.EscapeDataString(package) + "/";
            using var project = await ReadReleaseJsonAsync(client, uri + "json", ct).ConfigureAwait(false);
            if (project.RootElement.ValueKind != JsonValueKind.Object ||
                !project.RootElement.TryGetProperty("info", out var info) ||
                info.ValueKind != JsonValueKind.Object ||
                NormalizeDistribution(Field(info, "name")) != package ||
                !project.RootElement.TryGetProperty("releases", out var releases) ||
                releases.ValueKind != JsonValueKind.Object) return null;

            var available = releases.EnumerateObject().Where(release => IsText(release.Name, 80) &&
                HasPublishedWheel(release.Value)).Select(release => release.Name).Take(2001).ToArray();
            if (available.Length > 2000) throw new InvalidDataException("插件发布版本过多。");
            var ordered = MasReleaseVersion.Latest(available);

            async Task<MasListing?> ReadExactAsync(string? version)
            {
                if (version is null) return null;
                if (!available.Contains(version, StringComparer.Ordinal))
                    throw new InvalidDataException("版本不在官方发布清单。");
                using var exact = await ReadReleaseJsonAsync(client, uri + Uri.EscapeDataString(version) + "/json", ct)
                    .ConfigureAwait(false);
                return MatchRelease(exact.RootElement, listing, package, version)
                    ?? throw new InvalidDataException("所选版本没有可核对的 AUTO-MAS 插件身份和发布元数据。");
            }

            var stable = ReadExactAsync(ordered.Stable);
            var preview = ReadExactAsync(ordered.Preview);
            await Task.WhenAll(stable, preview).ConfigureAwait(false);
            var choices = new ReleaseChoices(await stable.ConfigureAwait(false), await preview.ConfigureAwait(false));
            if (ReleaseCache.Count < 500 || ReleaseCache.ContainsKey(ReleaseCacheKey(listing)))
                ReleaseCache[ReleaseCacheKey(listing)] = (choices, DateTimeOffset.UtcNow);
            return choices;
        }
        finally { ReleaseLookupSlots.Release(); }
    }

    internal static MasListing? MatchRelease(JsonElement root, MasListing origin, string package, string version)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object ||
            NormalizeDistribution(Field(info, "name")) != package || Field(info, "version") != version ||
            !root.TryGetProperty("urls", out var files) || !HasPublishedWheel(files)) return null;
        var words = Field(info, "keywords").Split(new[] { ',', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var identities = words.Where(word => word.StartsWith("auto-mas-id:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!words.Contains("auto-mas-plugin", StringComparer.Ordinal) || identities.Length != 1 ||
            identities[0] != "auto-mas-id:" + origin.UpstreamPluginId) return null;

        if (!info.TryGetProperty("requires_dist", out var requirements) ||
            requirements.ValueKind != JsonValueKind.Array || requirements.GetArrayLength() > 128 ||
            requirements.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String ||
                                                  !IsText(r.GetString(), 2048))) return null;
        var declared = requirements.EnumerateArray().Select(r => r.GetString()!.Trim()).ToArray();
        return origin with { Version = version, UpstreamRequirements = declared,
            RequiresDist = declared, Dependencies = Text(string.Join("、", declared.Take(20)), 500) };
    }

    private static bool HasPublishedWheel(JsonElement files) => files.ValueKind == JsonValueKind.Array &&
        files.EnumerateArray().Any(file => file.ValueKind == JsonValueKind.Object &&
            Field(file, "packagetype") == "bdist_wheel" && file.TryGetProperty("yanked", out var yanked) &&
            yanked.ValueKind == JsonValueKind.False);

    private static async Task<JsonDocument> ReadReleaseJsonAsync(HttpClient client, string url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if ((int)response.StatusCode != 200) throw new InvalidDataException("插件版本接口未返回元数据。");
        await response.Content.LoadIntoBufferAsync(Limit).WaitAsync(token).ConfigureAwait(false);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }
}
