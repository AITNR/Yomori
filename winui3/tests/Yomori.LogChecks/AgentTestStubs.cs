using System.Security.Principal;
using System.Text.Json.Nodes;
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

    internal sealed record ServicePlugin(
        string Name, string Module, string Phase, JsonObject? Config, string Package, string Hash);

    internal sealed record Package(string Name, string Module, string Tag, Asset Runtime, Asset Plugin, bool SupportsExecution)
    {
        internal bool RequiresElevation { get; init; }
        internal bool InheritAdmin { get; init; }
        internal IReadOnlyList<ServicePlugin> ServicePlugins { get; init; } = Array.Empty<ServicePlugin>();
    }

    private static readonly Dictionary<string, Package> Targets = new(StringComparer.Ordinal);

    internal static Func<Package, string?>? RemoteCompatibilityFailure { get; set; }

    internal static int RemoteCompatibilityCalls { get; private set; }

    internal static Func<string, bool, string> TrustedAssetUrlHandler { get; set; } =
        (_, _) => throw new InvalidOperationException("Use a synthetic MAS manifest.");

    internal static void SetTargetsForTests(params Package[] packages)
    {
        Targets.Clear();
        foreach (var package in packages) Targets[package.Name] = package;
    }

    internal static Package? FindTarget(string name) =>
        Targets.TryGetValue(name, out var package) ? package : null;

    internal static Package? Find(string name) => FindTarget(name);

    internal static void RequireRemoteCompatible(Package package)
    {
        RemoteCompatibilityCalls++;
        if (RemoteCompatibilityFailure?.Invoke(package) is { Length: > 0 } failure)
            throw new InvalidOperationException(failure);
    }

    internal static void ResetRemoteCompatibilityForTests()
    {
        RemoteCompatibilityCalls = 0;
        RemoteCompatibilityFailure = null;
        TrustedAssetUrlHandler = (_, _) => throw new InvalidOperationException("Use a synthetic MAS manifest.");
    }

    internal static string TrustedAssetUrl(string packageName, bool runtime) =>
        TrustedAssetUrlHandler(packageName, runtime);

    internal static Task DownloadTrustedAssetAsync(string packageName, bool runtime, string targetPath,
        UpdateNetworkSettings network, CancellationToken token) =>
        throw new InvalidOperationException("Use a synthetic MAS manifest.");
}

internal static class MasPluginResolver
{
    internal static bool IsCommunity(TaskConfig task) => false;

    internal static MasComponents.Package? Resolve(TaskConfig task, bool remote)
    {
        var name = (task.MasPlugin ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        return remote
            ? MasComponents.FindTarget(name)
            : MasComponents.Find(name) ?? MasComponents.FindTarget(name);
    }
}

internal static class MasRunHost
{
    internal static Task RunRemoteAsync(TaskConfig task, SecurityIdentifier sid, Stream duplex, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Use a synthetic MAS host.");
}
