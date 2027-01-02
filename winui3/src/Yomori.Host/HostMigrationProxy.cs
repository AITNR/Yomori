using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    // Only these two published names carry a live restriction. A sealed archive
    // or an unpublished temp file is neither a recovery instruction nor portable.
    private static IEnumerable<string> ProxyInputs(string root)
    {
        foreach (var name in new[] { Config + ".proxy.pending", Config + ".proxy.paused" })
        {
            var path = Path.Combine(root, name);
            if (Exists(path)) yield return path;
        }
    }

    private const string ProxyReview = "请先在原后台的设置中核对上次代理更改，解除网络暂停后再迁移或回退。";

    private static void RequireResolvedProxy(string root)
    {
        if (ProxyInputs(root).Any()) throw new MigrationConflict(ProxyReview);
    }

    // Switching from A to an existing B copies nothing, but publishing B as the
    // owner would hide A's only recovery entry on subsequent ordinary launches.
    private bool NeedsProxyReview(Guid? id) => id is Guid value &&
        Exists(Workspace(value), true) && ProxyInputs(Workspace(value)).Any();

    private bool LeavesUnresolvedProxy(Guid? bound, Guid? owner, Guid? target) =>
        bound != target && NeedsProxyReview(bound) ||
        owner != bound && owner != target && NeedsProxyReview(owner);

    // Withdrawal may leave an original in place with a newly created restriction.
    // A replacement/deletion of a previously stamped marker, or a config change,
    // cannot match the original digest. Never use this for a copy or for release.
    private static bool OriginalForRevert(string path, string expected, bool ignoreHold = false) =>
        ProxyInputs(path).Any() && Digest(path, true, ignoreHold, includeProxy: false) == expected ||
        Digest(path, true, ignoreHold) == expected;

    // A locked journal must not prevent an already bound Host from opening its
    // recovery UI. This fallback digest is for discovery only, never for writes.
    private static string InspectDigest(string root, bool host, out bool restricted, out bool readable)
    {
        restricted = false;
        readable = true;
        try
        {
            foreach (var file in ProxyInputs(root))
            {
                using var pin = Open(file);
                restricted = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            restricted = true;
            readable = false;
            return Fingerprint(new { UnavailableProxy = true, Data = Digest(root, host, includeProxy: false) });
        }
        return Digest(root, host);
    }

    private void CheckProxyTransfer(Transfer job)
    {
        if (LeavesUnresolvedProxy(job.Previous, job.Prior?.Target, job.Target))
            throw new MigrationConflict(ProxyReview);
        // In-place adoption preserves both the workspace and the file identities.
        // Even a same-workspace upgrade replaces the journal and config file IDs.
        if (!job.Copy)
        {
            if (job.Source?.Id != job.Target || !Same.Equals(job.Source.Path, Workspace(job.Target))) throw Changed();
            return;
        }
        if (job.Source is { Id: null } legacy) RequireResolvedProxy(legacy.Path);
        if (job.Replace && Exists(Parked(job), true)) RequireResolvedProxy(Parked(job));
        string target = Workspace(job.Target);
        if (Exists(target, true)) RequireResolvedProxy(target);
        if (job.Candidate != null)
        {
            string candidate = Path.Combine(Transaction(job), job.Candidate, "data");
            if (Exists(candidate, true)) RequireResolvedProxy(candidate);
        }
    }
}
