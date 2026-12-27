using System.Collections.Immutable;
using static Yomori.Modules.Extensions.ExtensionContract;

namespace Yomori.Modules.Extensions;

/// <summary>只保存已检查的快照。旧调用方不需要按路径重新打开可能已被替换的文件。</summary>
internal sealed record EnabledExtension(string PackageDirectory, ExtensionManifest Manifest,
    ImmutableDictionary<string, ExtensionResource> Resources);

internal sealed record ExtensionDecision(EnabledExtension? Enabled, string? Failure);

/// <summary>宿主提供专用本地根目录和同一 ID 的候选子目录名。只读预检，不扫描目录、不写入启用记录。</summary>
internal sealed class ExtensionPackageReader(string extensionRoot, ExtensionManifestValidator validator)
{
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
            var directory = CheckDirectory(extensionRoot, folder);
            var manifest = validator.ReadDataPack(ReadFile(directory, ManifestName, MaxManifestBytes));
            if (manifest.Id != expectedId) return Reject("清单 ID 与目标扩展 ID 不一致。");

            var resources = ImmutableDictionary.CreateBuilder<string, ExtensionResource>(StringComparer.OrdinalIgnoreCase);
            var remaining = MaxTotalResourceBytes;
            foreach (var path in manifest.Resources)
            {
                var bytes = ReadFile(directory, path, Math.Min(MaxResourceBytes, remaining));
                remaining -= bytes.Length;
                resources.Add(path, ExtensionManifestValidator.ReadResource(manifest, bytes));
            }

            return new(new EnabledExtension(folder, manifest, resources.ToImmutable()), null);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return Reject(error switch
            {
                InvalidDataException => error.Message,
                FileNotFoundException or DirectoryNotFoundException => "扩展目录、清单或资源文件不存在。",
                UnauthorizedAccessException or System.Security.SecurityException => "没有权限读取扩展目录、清单或资源。",
                _ => "无法读取扩展清单或资源，请检查目录、文件和访问权限。",
            });
        }
    }

    private static string CheckDirectory(string root, string folder)
    {
        if (!Path.IsPathFullyQualified(root) || !char.IsAsciiLetter(root[0]) || root[1] != ':')
            throw new InvalidDataException("扩展根目录必须是本地盘符下的绝对路径。");

        // 从盘符到候选目录依次检查，不能先沿着父目录的链接去查询子项。
        var package = new DirectoryInfo(Path.Combine(root, folder));
        var ancestors = new Stack<string>();
        for (DirectoryInfo? part = package; part is not null; part = part.Parent) ancestors.Push(part.FullName);
        foreach (var path in ancestors) CheckAttributes(File.GetAttributes(path), directory: true);
        return package.FullName;
    }

    private static byte[] ReadFile(string directory, string relative, int limit)
    {
        // 相对路径已经逐段通过白名单，清单和资源仍须逐级排除重解析点。
        var path = directory;
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            path = Path.Combine(path, segments[i]);
            CheckAttributes(File.GetAttributes(path), directory: i < segments.Length - 1);
        }

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = file.Length;
        if (length <= 0 || length > limit) throw new InvalidDataException("扩展文件为空、过大或资源合计超过限制。");
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static void CheckAttributes(FileAttributes attributes, bool directory)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("扩展路径不允许重解析点。");
        if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new InvalidDataException("扩展路径类型不符。");
    }
}
