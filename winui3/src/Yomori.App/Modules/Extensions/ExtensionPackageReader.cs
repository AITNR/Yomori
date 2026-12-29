using System.Collections.Immutable;
using static Yomori.Modules.Extensions.ExtensionContract;

namespace Yomori.Modules.Extensions;

/// <summary>只保存已检查的快照。旧调用方不需要按路径重新打开可能已被替换的文件。</summary>
internal sealed record EnabledExtension(string PackageDirectory, ExtensionManifest Manifest,
    ImmutableDictionary<string, ExtensionResource> Resources);

internal sealed record ExtensionDecision(EnabledExtension? Enabled, string? Failure);

internal sealed record ExtensionCandidateReport(string PackageDirectory, ExtensionManifest? Manifest,
    EnabledExtension? Snapshot, string? Failure, string? StableId = null)
{
    internal string? ExtensionId => Manifest?.Id ?? StableId;
    internal bool Accepted => Snapshot is { } snapshot && Failure is null && Manifest?.Id == snapshot.Manifest.Id;
}

internal sealed record ExtensionDiscoveryResult(ImmutableArray<ExtensionCandidateReport> Candidates, string? Failure);

/// <summary>宿主提供专用本地根目录。显式调用时只读发现和预检数据包，不写入启用记录或加载代码。</summary>
internal sealed class ExtensionPackageReader(string extensionRoot, ExtensionManifestValidator validator, ExtensionTraceSink? trace = null)
{
    internal ExtensionDiscoveryResult Discover(CancellationToken scanToken = default)
    {
        try
        {
            using var root = ExtensionFileSystemRoot.Open(extensionRoot, scanToken, trace);
            var candidates = ImmutableArray.CreateBuilder<ExtensionCandidateReport>();
            foreach (var folder in root.EnumerateDirectories())
            {
                scanToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(folder)) continue;
                candidates.Add(ExtensionPaths.IsSegment(folder)
                    ? ReadCandidate(root, folder)
                    : new ExtensionCandidateReport(folder, null, null, "扩展包目录名无效。"));
            }
            scanToken.ThrowIfCancellationRequested();
            return new(candidates.ToImmutable(), null);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.Discover);
            return new([], Describe(error));
        }
    }

    internal ExtensionDecision Check(string expectedId, IReadOnlyList<string> candidates, EnabledExtension? previous)
    {
        ExtensionDecision Reject(string reason) => new(previous, reason);

        if (previous is not null && previous.Manifest.Id != expectedId)
            return new(null, "旧启用记录与目标扩展 ID 不一致。");
        if (candidates.Count == 0) return Reject("没有待检查的数据包。");
        if (candidates.Count != 1) return Reject("同一扩展 ID 存在多个候选包，请先确认版本。");
        var folder = candidates[0];
        if (!ExtensionPaths.IsSegment(folder)) return Reject("扩展包目录名无效。");

        try
        {
            using var root = ExtensionFileSystemRoot.Open(extensionRoot, trace: trace);
            using var directory = root.OpenDirectory(folder);
            var manifest = validator.ReadDataPack(directory.ReadFile(ManifestName, MaxManifestBytes), trace: trace);
            if (manifest.Id != expectedId) return Reject("清单 ID 与目标扩展 ID 不一致。");

            var resources = ImmutableDictionary.CreateBuilder<string, ExtensionResource>(StringComparer.OrdinalIgnoreCase);
            var remaining = MaxTotalResourceBytes;
            foreach (var path in manifest.Resources)
            {
                var bytes = directory.ReadFile(path, Math.Min(MaxResourceBytes, remaining));
                remaining -= bytes.Length;
                resources.Add(path, ExtensionManifestValidator.ReadResource(manifest, bytes, trace));
            }

            return new(new EnabledExtension(folder, manifest, resources.ToImmutable()), null);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.Check);
            return Reject(error switch
            {
                InvalidDataException => error.Message,
                FileNotFoundException or DirectoryNotFoundException => "扩展目录、清单或资源文件不存在。",
                UnauthorizedAccessException or System.Security.SecurityException => "没有权限读取扩展目录、清单或资源。",
                _ => "无法读取扩展清单或资源，请检查目录、文件和访问权限。",
            });
        }
    }

    private ExtensionCandidateReport ReadCandidate(ExtensionFileSystemRoot root, string folder)
    {
        ExtensionManifest? manifest = null;
        string? stableId = null;
        try
        {
            using var directory = root.OpenDirectory(folder);
            var parsed = validator.ReadDataPackCandidate(directory.ReadFile(ManifestName, MaxManifestBytes), trace);
            stableId = parsed.StableId;
            if (parsed.Manifest is null)
                return new(folder, null, null, parsed.Failure ?? "候选扩展未通过校验。", stableId);
            manifest = parsed.Manifest;
            var resources = ImmutableDictionary.CreateBuilder<string, ExtensionResource>(StringComparer.OrdinalIgnoreCase);
            var remaining = MaxTotalResourceBytes;
            foreach (var path in manifest.Resources)
            {
                var bytes = directory.ReadFile(path, Math.Min(MaxResourceBytes, remaining));
                remaining -= bytes.Length;
                resources.Add(path, ExtensionManifestValidator.ReadResource(manifest, bytes, trace));
            }
            return new(folder, manifest, new EnabledExtension(folder, manifest, resources.ToImmutable()), null, stableId);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.ReadCandidate);
            return new(folder, manifest, null, Describe(error), stableId ?? manifest?.Id);
        }
    }

    private static string Describe(Exception error) => error switch
    {
        InvalidDataException => error.Message,
        FileNotFoundException or DirectoryNotFoundException => "扩展目录、清单或资源文件不存在。",
        UnauthorizedAccessException or System.Security.SecurityException => "没有权限读取扩展目录、清单或资源。",
        _ => "无法读取扩展清单或资源，请检查目录、文件和访问权限。",
    };

    internal static void CheckAttributes(FileAttributes attributes, bool directory)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("扩展路径不允许重解析点。");
        if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new InvalidDataException("扩展路径类型不符。");
    }
}
