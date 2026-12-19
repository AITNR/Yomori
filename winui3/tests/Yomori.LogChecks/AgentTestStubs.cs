using System.Security.Principal;
using Yomori.Models;

namespace Yomori.Services;

internal static class RdpSessionService
{
    internal static Func<string?, string?, string?>? CredentialReader { get; set; }

    internal static string? ResolvePassword(string? host, string? user) =>
        (CredentialReader ?? throw new InvalidOperationException("Use a synthetic credential reader."))(host, user);

    internal static string AgentProgramDir => throw new InvalidOperationException("Use an explicit test directory.");
    internal static string AgentProgramDirSpare => throw new InvalidOperationException("Use an explicit test directory.");
}


public readonly record struct UpdateNetworkSettings(string ProxyMode, string ProxyUrl);

internal static class MasComponents
{
    internal sealed record Asset(string Name, string Hash, long Bytes);

    internal sealed record Package(string Name, string Module, string Tag, Asset Runtime, Asset Plugin, bool SupportsExecution);

    internal static Package? FindTarget(string name) => null;

    internal static string TrustedAssetUrl(string packageName, bool runtime) =>
        throw new InvalidOperationException("Use a synthetic MAS manifest.");

    internal static Task DownloadTrustedAssetAsync(string packageName, bool runtime, string targetPath,
        UpdateNetworkSettings network, CancellationToken token) =>
        throw new InvalidOperationException("Use a synthetic MAS manifest.");
}

internal static class MasRunHost
{
    internal static Task RunRemoteAsync(TaskConfig task, SecurityIdentifier sid, Stream duplex, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Use a synthetic MAS host.");
}
