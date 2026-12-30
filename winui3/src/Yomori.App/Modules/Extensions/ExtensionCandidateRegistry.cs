using System.Collections.Immutable;

namespace Yomori.Modules.Extensions;

/// <summary>按稳定 ID 保存不可变确认快照；候选失败不写盘、不启用、不替换任何活动适配器。</summary>
internal sealed record ExtensionRegistrySnapshot(
    ImmutableDictionary<string, EnabledExtension> Confirmed,
    ImmutableDictionary<string, string> Failures,
    ImmutableArray<ExtensionCandidateReport> Candidates,
    string? Failure)
{
    internal static ExtensionRegistrySnapshot Empty { get; } = new(
        ImmutableDictionary<string, EnabledExtension>.Empty.WithComparers(StringComparer.Ordinal),
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal),
        [],
        null);

    internal EnabledExtension? Find(string extensionId) =>
        Confirmed.TryGetValue(extensionId, out var snapshot) ? snapshot : null;
}

/// <summary>显式扫描或单 ID 预检时发布新快照。不同 ID 互不继承，失败只保留同一 ID 的旧快照。</summary>
internal sealed class ExtensionCandidateRegistry(ExtensionPackageReader reader, ExtensionRegistrySnapshot? previous = null)
{
    private readonly object _gate = new();
    private ExtensionRegistrySnapshot _snapshot = previous ?? ExtensionRegistrySnapshot.Empty;

    internal ExtensionRegistrySnapshot Snapshot
    {
        get
        {
            lock (_gate) return _snapshot;
        }
    }

    internal ExtensionRegistrySnapshot Scan(CancellationToken scanToken = default)
    {
        lock (_gate)
        {
            scanToken.ThrowIfCancellationRequested();
            var discovery = reader.Discover(scanToken);
            var confirmed = _snapshot.Confirmed.ToBuilder();
            var failures = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            if (discovery.Failure is not null)
            {
                foreach (var extensionId in _snapshot.Confirmed.Keys) failures[extensionId] = discovery.Failure;
                scanToken.ThrowIfCancellationRequested();
                _snapshot = new(confirmed.ToImmutable(), failures.ToImmutable(), discovery.Candidates, discovery.Failure);
                return _snapshot;
            }

            var grouped = discovery.Candidates
                .Where(candidate => candidate.ExtensionId is not null)
                .GroupBy(candidate => candidate.ExtensionId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var (extensionId, candidates) in grouped)
            {
                if (candidates.Length != 1)
                {
                    failures[extensionId] = "同一扩展 ID 存在多个候选包，请先确认版本。";
                    continue;
                }

                var candidate = candidates[0];
                if (candidate.Accepted && candidate.Snapshot is { } snapshot &&
                    snapshot.Manifest.Id == extensionId && snapshot.Manifest.Kind == ExtensionKind.DataPack)
                {
                    if (!confirmed.ContainsKey(extensionId) && confirmed.Count >= ExtensionContract.MaxRetainedSnapshots)
                    {
                        const string limit = "已确认的扩展快照达到数量上限，本次未更新任何快照。";
                        var retainedFailures = _snapshot.Confirmed.Keys.ToImmutableDictionary(
                            id => id, _ => limit, StringComparer.Ordinal);
                        scanToken.ThrowIfCancellationRequested();
                        _snapshot = new(_snapshot.Confirmed, retainedFailures, discovery.Candidates, limit);
                        return _snapshot;
                    }
                    confirmed[extensionId] = snapshot;
                    continue;
                }
                failures[extensionId] = candidate.Failure ?? "候选扩展未通过校验。";
            }
            foreach (var extensionId in _snapshot.Confirmed.Keys)
                if (!grouped.ContainsKey(extensionId))
                    failures[extensionId] = "未发现该扩展 ID 的候选包，保留上次确认的快照。";

            scanToken.ThrowIfCancellationRequested();
            _snapshot = new(confirmed.ToImmutable(), failures.ToImmutable(), discovery.Candidates, null);
            return _snapshot;
        }
    }

    internal ExtensionDecision Check(string expectedId, IReadOnlyList<string> candidates)
    {
        lock (_gate)
        {
            if (!ExtensionManifestValidator.IsIdentifier(expectedId))
                return new(null, "扩展 ID 必须是稳定的小写标识符。");

            var previous = _snapshot.Confirmed.GetValueOrDefault(expectedId);
            if (previous is null && _snapshot.Confirmed.Count >= ExtensionContract.MaxRetainedSnapshots)
                return new(null, "已确认的扩展快照达到数量上限，本次未更新任何快照。");
            var decision = reader.Check(expectedId, candidates, previous);
            var confirmed = _snapshot.Confirmed.ToBuilder();
            var failures = _snapshot.Failures.ToBuilder();
            if (decision.Failure is null && decision.Enabled is { } snapshot &&
                snapshot.Manifest.Id == expectedId && snapshot.Manifest.Kind == ExtensionKind.DataPack)
            {
                confirmed[expectedId] = snapshot;
                failures.Remove(expectedId);
            }
            else if (decision.Failure is not null)
            {
                // The direct Check API may be called repeatedly with unrelated IDs.
                // Always report this call's decision, but bound remembered failures
                // that have no confirmed same-ID snapshot.
                if (previous is not null || failures.ContainsKey(expectedId) ||
                    failures.Keys.Count(id => !confirmed.ContainsKey(id)) < ExtensionContract.MaxCandidateDirectories)
                    failures[expectedId] = decision.Failure;
            }
            _snapshot = _snapshot with
            {
                Confirmed = confirmed.ToImmutable(),
                Failures = failures.ToImmutable(),
            };
            return decision;
        }
    }
}
