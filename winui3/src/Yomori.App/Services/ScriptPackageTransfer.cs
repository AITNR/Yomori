using Yomori.Models;
using Package = Yomori.Services.ScriptPackageService.Package;

namespace Yomori.Services;

internal static class ScriptPackageTransfer
{
    internal sealed record Candidate(Package Package, string? MirrorPlatform)
    {
        internal string Source => MirrorPlatform is null ? "upstream" : "mirrorchyan";
    }

    // The UI and the MCP worker share download timeout, partial-file and hash handling.
    internal static async Task<(bool Ok, string Message)> DownloadAsync(Package package, string path,
        UpdateNetworkSettings network, string? expectedSha256, IProgress<double> progress, CancellationToken token,
        string? correlation = null, bool? mirrorDelivery = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (expectedSha256 is not null) budget.CancelAfter(TimeSpan.FromMinutes(30));
        var result = await UpdateService.DownloadAsync(package.Url, path, network, progress, budget.Token,
            timeout: TimeSpan.FromMinutes(60), expectedSha256: expectedSha256, correlation: correlation,
            mirrorDelivery: mirrorDelivery).ConfigureAwait(false);
        if (budget.IsCancellationRequested && !token.IsCancellationRequested)
            FailureLog.Write("script-package.mirror-download-budget-expired", correlation: correlation, level: FailureLog.Level.Warning);
        return result;
    }

    internal static async Task<Candidate?> ResolveAsync(LaunchProject project, UpdateNetworkSettings network,
        bool mirror, string? installed, CancellationToken token,
        Func<LaunchProject, UpdateNetworkSettings, CancellationToken, string?, Task<ScriptPackageService.Release?>>? readRelease = null,
        Action<string>? report = null)
    {
        if (installed is not null && project.Id == "okap") return null; // server/variant must be picked manually
        if (mirror && project.MirrorChyanRid.Length > 0)
        {
            var platform = project.Id == OneDragonInstallation.ProjectId ? MirrorChyanUpdate.WindowsX64 : null;
            var (release, _) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network, null, token, platform);
            if (release is not null)
                return new Candidate(new Package(release.Version, "mirror-script.download", ""), release.Platform);
        }
        if (ScriptPackageService.GetSource(project) is null) return null;
        var latest = await (readRelease is null ? ScriptPackageService.GetLatestAsync(project, network, token, installed)
            : readRelease(project, network, token, installed)).ConfigureAwait(false);
        if (latest?.Package is { } upstream) return new Candidate(upstream, null);
        report?.Invoke(latest is null ? "release_not_found" : latest.Failure ?? "asset_not_matched");
        return null;
    }

    // A preview must never request a paid delivery URL. A source change needs a fresh preview.
    internal static async Task<(Package Package, string? Sha256)?> DeliveryAsync(Candidate candidate,
        LaunchProject project, UpdateNetworkSettings network, CancellationToken token)
    {
        if (candidate.MirrorPlatform is null)
            return candidate.Package.Sha256 is { } pinned ? (candidate.Package, pinned) : null;
        if (MirrorChyanUpdate.ReadCdk() is not { Length: > 0 } cdk) return null;
        var (file, _) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network, cdk, token,
            candidate.MirrorPlatform);
        if (file is not { Url: { Length: > 0 } url } || file.Version != candidate.Package.Version
            || ScriptPackageService.NormalizeSha256(file.Sha256) is not { } hash)
            return null;
        return (candidate.Package with { Url = url }, hash);
    }
}
