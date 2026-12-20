using System.Net.Http;

namespace Yomori.Services;

public readonly record struct UpdateNetworkSettings(string ProxyMode, string ProxyUrl);

internal static class UpdateService
{
    internal static Func<UpdateNetworkSettings, bool, HttpClient>? NetworkClientFactory { get; set; }
    internal static Func<string, string, string?, CancellationToken, Task<(bool Ok, string Message)>>? DownloadHandler { get; set; }

    internal static HttpClient NetworkClient(UpdateNetworkSettings network, bool allowAutoRedirect = true) =>
        (NetworkClientFactory ?? throw new InvalidOperationException("Use a synthetic HTTP client."))(
            network, allowAutoRedirect);

    internal static Task<(bool Ok, string Message)> DownloadAsync(
        string url, string targetPath, UpdateNetworkSettings network, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null, string? expectedSha256 = null,
        string? correlation = null, TimeSpan? readIdleTimeout = null, bool? mirrorDelivery = null) =>
        (DownloadHandler ?? throw new InvalidOperationException("Use a synthetic download handler."))(
            url, targetPath, expectedSha256, cancellationToken);
}
