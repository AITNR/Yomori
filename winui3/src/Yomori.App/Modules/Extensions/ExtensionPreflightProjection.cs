using System.Collections.Immutable;

namespace Yomori.Modules.Extensions;

/// <summary>将数据包的只读快照映射为显示结果。无 UI、目录访问或状态写入。</summary>
internal static class ExtensionPreflightProjection
{
    internal enum ExtensionPreflightRowStatus
    {
        Passed,
        FailedWithRetainedSnapshot,
        Failed,
        Unrecognized,
    }

    internal enum ExtensionPreflightViewStatus
    {
        Unselected,
        Empty,
        Passed,
        Warning,
        Failed,
    }

    internal sealed record ExtensionPreflightResourceView(string Path, string Aliases, string Fields);

    internal sealed record ExtensionPreflightRowView(
        ExtensionPreflightRowStatus Status,
        string Id,
        IReadOnlyList<string> PackageDirectories,
        string? RetainedPackageDirectory,
        Version? PackageVersion,
        Version? MinimumHostVersion,
        Version HostVersion,
        string? RequiredCapabilities,
        string? OptionalCapabilities,
        IReadOnlyList<string> ResourcePaths,
        IReadOnlyList<ExtensionPreflightResourceView> ResourceDetails,
        string? Failure);

    internal sealed record ExtensionPreflightView(
        ExtensionPreflightViewStatus Status,
        string Title,
        string Message,
        IReadOnlyList<ExtensionPreflightRowView> Rows);

    internal static ExtensionPreflightView BuildExtensionPreflightView(
        ExtensionRegistrySnapshot snapshot,
        Version hostVersion)
    {
        var rows = new List<ExtensionPreflightRowView>();
        var handled = new HashSet<string>(StringComparer.Ordinal);
        var rootFailure = snapshot.Failure;
        var stableGroups = snapshot.Candidates
            .Where(candidate => candidate.ExtensionId is not null)
            .GroupBy(candidate => candidate.ExtensionId!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();

        foreach (var group in stableGroups)
        {
            var id = group.Key;
            var candidates = group.OrderBy(candidate => candidate.PackageDirectory, StringComparer.Ordinal).ToArray();
            handled.Add(id);

            if (rootFailure is null && candidates.Length == 1 &&
                candidates[0] is { Accepted: true, Snapshot: { } accepted } &&
                accepted.Manifest.Id == id && !snapshot.Failures.ContainsKey(id))
            {
                rows.Add(BuildPassedExtensionRow(id, candidates[0], accepted, hostVersion));
                continue;
            }

            var retained = snapshot.Confirmed.GetValueOrDefault(id);
            var failure = snapshot.Failures.TryGetValue(id, out var knownFailure) && knownFailure is not null
                ? knownFailure
                : rootFailure ?? (candidates.Length > 1
                    ? "同一扩展 ID 存在多个候选包，请先确认版本。"
                    : candidates[0].Failure ?? "候选扩展未通过校验。");

            if (rootFailure is null && candidates.Length > 1 && retained is null)
            {
                foreach (var candidate in candidates)
                {
                    var candidateFailure = candidate.Failure ??
                        "同一扩展 ID 存在多个候选包，请先确认版本。";
                    rows.Add(BuildFailedExtensionRow(
                        id,
                        new[] { candidate },
                        null,
                        candidateFailure,
                        hostVersion));
                }
                continue;
            }

            rows.Add(BuildFailedExtensionRow(id, candidates, retained, failure, hostVersion));
        }

        foreach (var pair in snapshot.Confirmed.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!handled.Add(pair.Key)) continue;
            var failure = snapshot.Failures.TryGetValue(pair.Key, out var knownFailure) && knownFailure is not null
                ? knownFailure
                : rootFailure ?? "未发现该扩展 ID 的候选包，保留上次确认的快照。";
            rows.Add(BuildFailedExtensionRow(
                pair.Key, Array.Empty<ExtensionCandidateReport>(), pair.Value, failure, hostVersion));
        }

        foreach (var pair in snapshot.Failures.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!handled.Add(pair.Key)) continue;
            rows.Add(BuildFailedExtensionRow(
                pair.Key, Array.Empty<ExtensionCandidateReport>(), null, pair.Value, hostVersion));
        }

        foreach (var candidate in snapshot.Candidates
                     .Where(candidate => candidate.ExtensionId is null)
                     .OrderBy(candidate => candidate.PackageDirectory, StringComparer.Ordinal))
        {
            rows.Add(new ExtensionPreflightRowView(
                ExtensionPreflightRowStatus.Unrecognized,
                "无法识别的候选",
                new[] { candidate.PackageDirectory },
                null,
                null,
                null,
                hostVersion,
                null,
                null,
                Array.Empty<string>(),
                Array.Empty<ExtensionPreflightResourceView>(),
                candidate.Failure ?? rootFailure ?? "候选包缺少稳定扩展 ID。"));
        }

        if (rows.Count == 0)
        {
            return rootFailure is null
                ? new ExtensionPreflightView(
                    ExtensionPreflightViewStatus.Empty, "未发现扩展包", "所选目录中没有可检查的扩展包。", rows)
                : new ExtensionPreflightView(
                    ExtensionPreflightViewStatus.Failed, "目录检查未通过", rootFailure, rows);
        }

        var passed = rows.Count(row => row.Status == ExtensionPreflightRowStatus.Passed);
        var retainedCount = rows.Count(row => row.Status == ExtensionPreflightRowStatus.FailedWithRetainedSnapshot);
        var failedCount = rows.Count(row => row.Status == ExtensionPreflightRowStatus.Failed);
        var unrecognizedCount = rows.Count(row => row.Status == ExtensionPreflightRowStatus.Unrecognized);

        if (rootFailure is not null)
        {
            return new ExtensionPreflightView(
                ExtensionPreflightViewStatus.Failed,
                "目录检查未通过",
                $"{rootFailure} 已确认的旧快照不视为本次通过。",
                rows);
        }

        if (failedCount == 0 && retainedCount == 0 && unrecognizedCount == 0)
        {
            return new ExtensionPreflightView(
                ExtensionPreflightViewStatus.Passed,
                "预检通过",
                $"共检查 {passed} 个扩展包，全部通过本次只读预检。",
                rows);
        }

        if (failedCount == 0 && unrecognizedCount == 0 && retainedCount > 0)
        {
            return new ExtensionPreflightView(
                ExtensionPreflightViewStatus.Warning,
                "部分候选未通过",
                $"本次通过 {passed} 个，未通过 {retainedCount} 个；未通过项仅保留同一 ID 的旧快照，不作为本次通过。",
                rows);
        }

        return new ExtensionPreflightView(
            ExtensionPreflightViewStatus.Failed,
            "扩展预检未通过",
            $"本次通过 {passed} 个，未通过 {failedCount + retainedCount} 个，无法识别 {unrecognizedCount} 个。失败项保留原有结果，不作为本次通过。",
            rows);
    }

    private static ExtensionPreflightRowView BuildPassedExtensionRow(
        string id,
        ExtensionCandidateReport candidate,
        EnabledExtension snapshot,
        Version hostVersion)
    {
        var manifest = candidate.Manifest ?? snapshot.Manifest;
        return new ExtensionPreflightRowView(
            ExtensionPreflightRowStatus.Passed,
            id,
            new[] { candidate.PackageDirectory },
            null,
            manifest.PackageVersion,
            manifest.MinimumHostVersion,
            hostVersion,
            DescribeExtensionValues(manifest.RequiredCapabilities),
            DescribeExtensionValues(manifest.OptionalCapabilities),
            DescribeExtensionResourcePaths(manifest),
            DescribeExtensionResources(manifest, snapshot.Resources),
            null);
    }

    private static ExtensionPreflightRowView BuildFailedExtensionRow(
        string id,
        IReadOnlyList<ExtensionCandidateReport> candidates,
        EnabledExtension? retained,
        string failure,
        Version hostVersion)
    {
        var directories = new List<string>();
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate.PackageDirectory) &&
                !directories.Contains(candidate.PackageDirectory))
                directories.Add(candidate.PackageDirectory);
        }
        var manifest = retained?.Manifest;
        ImmutableDictionary<string, ExtensionResource>? resources = retained?.Resources;
        if (manifest is null && candidates.Count == 1 && candidates[0].Manifest is { } candidateManifest)
        {
            manifest = candidateManifest;
            resources = candidates[0].Snapshot?.Resources;
        }

        return new ExtensionPreflightRowView(
            retained is not null
                ? ExtensionPreflightRowStatus.FailedWithRetainedSnapshot
                : ExtensionPreflightRowStatus.Failed,
            id,
            directories,
            retained?.PackageDirectory,
            manifest?.PackageVersion,
            manifest?.MinimumHostVersion,
            hostVersion,
            manifest is null ? null : DescribeExtensionValues(manifest.RequiredCapabilities),
            manifest is null ? null : DescribeExtensionValues(manifest.OptionalCapabilities),
            manifest is null ? Array.Empty<string>() : DescribeExtensionResourcePaths(manifest),
            manifest is null
                ? Array.Empty<ExtensionPreflightResourceView>()
                : DescribeExtensionResources(manifest, resources),
            failure);
    }

    private static IReadOnlyList<string> DescribeExtensionResourcePaths(ExtensionManifest manifest) =>
        manifest.Resources.IsDefaultOrEmpty
            ? Array.Empty<string>()
            : manifest.Resources.ToArray();

    private static string DescribeExtensionValues(ImmutableArray<string> values) =>
        values.IsDefaultOrEmpty ? "无" : string.Join("、", values);

    private static IReadOnlyList<ExtensionPreflightResourceView> DescribeExtensionResources(
        ExtensionManifest manifest,
        ImmutableDictionary<string, ExtensionResource>? resources)
    {
        if (manifest.Resources.IsDefaultOrEmpty)
            return Array.Empty<ExtensionPreflightResourceView>();

        var rows = new List<ExtensionPreflightResourceView>();
        foreach (var path in manifest.Resources)
        {
            ExtensionResource? resource = null;
            if (resources is not null && resources.TryGetValue(path, out var found))
                resource = found;

            var aliases = resource is null
                ? "未读取"
                : resource.Aliases.IsDefaultOrEmpty ? "无" : string.Join("、", resource.Aliases);
            var fields = resource is null
                ? "未读取"
                : resource.Fields.IsEmpty
                    ? "无"
                    : string.Join("；", resource.Fields
                        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => $"{pair.Key}：{pair.Value}"));
            rows.Add(new ExtensionPreflightResourceView(path, aliases, fields));
        }

        return rows;
    }
}
