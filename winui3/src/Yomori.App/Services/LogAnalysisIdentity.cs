using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 历史日志扫描、实时分析台账和历史摘录缓存共用的身份。
/// 当前没有独立的 LEX 规则类型或修订号，适配、解析和渲染阶段保守地绑定应用构建身份
/// （信息版本含源码修订哈希）。版本号或缺失的信息版本不能证明源码修订，此时使用进程唯一身份，
/// 宁可全部重建，也不跨进程复用旧缓存。
/// </summary>
internal sealed record LogAnalysisIdentity(
    int StructureVersion,
    string AdapterRuleRevision,
    string ParseRuleRevision,
    string RenderRuleRevision,
    string ModelIdentity)
{
    internal const int CurrentStructureVersion = 2;
    internal const string NoModelIdentity = "no-model";

    internal static string BuildIdentity { get; } = ResolveBuildIdentity();
    internal static string LabelIdentity(string? scriptPath) => ResolveLabelIdentity(scriptPath);

    internal static LogAnalysisIdentity For(string? modelIdentity) => new(
        CurrentStructureVersion, BuildIdentity, BuildIdentity, BuildIdentity,
        string.IsNullOrWhiteSpace(modelIdentity) ? NoModelIdentity : modelIdentity);

    internal string Key => JsonSerializer.Serialize(new
    {
        StructureVersion,
        AdapterRuleRevision,
        ParseRuleRevision,
        RenderRuleRevision,
        ModelIdentity,
    });

    private static string ResolveBuildIdentity()
    {
        try
        {
            var assembly = typeof(LogAnalysisIdentity).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (HasSourceRevision(informational)) return informational!.Trim();
        }
        catch (Exception error)
        {
            FailureLog.Write("log-analysis-identity.read-build", error, level: FailureLog.Level.Warning);
        }
        return "unknown-build-" + Guid.NewGuid().ToString("N");
    }

    private static bool HasSourceRevision(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational)) return false;
        var separator = informational.IndexOf('+');
        if (separator <= 0 || separator == informational.Length - 1) return false;
        var metadata = informational[(separator + 1)..];
        foreach (var token in metadata.Split(new[] { '+', '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 7 || token.Length > 64) continue;
            var hexadecimal = true;
            var hasLetter = false;
            foreach (var ch in token)
            {
                if (!Uri.IsHexDigit(ch))
                {
                    hexadecimal = false;
                    break;
                }
                if ((ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')) hasLetter = true;
            }
            if (hexadecimal && (hasLetter || token.Length >= 40)) return true;
        }
        return false;
    }

    private static string ResolveLabelIdentity(string? scriptPath)
    {
        var directory = ResolveLabelDirectory(scriptPath);
        if (directory.Length == 0) return "no-labels";
        try
        {
            var interfacePath = Path.Combine(directory, "interface.json");
            var interfaceText = File.Exists(interfacePath) ? ReadSharedText(interfacePath) : null;
            var files = LabelResourceFiles(directory, interfaceText);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
                var content = File.ReadAllBytes(file);
                hash.AppendData(Encoding.UTF8.GetBytes($"{relative}\0{content.Length}\0"));
                hash.AppendData(content);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or JsonException)
        {
            FailureLog.Write("log-analysis-identity.read-labels", error, level: FailureLog.Level.Warning);
            return "unverified-labels-" + Guid.NewGuid().ToString("N");
        }
    }

    private static string ResolveLabelDirectory(string? scriptPath)
    {
        var text = (scriptPath ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        try
        {
            if (File.Exists(text)) return Path.GetDirectoryName(text) ?? string.Empty;
            return Directory.Exists(text) ? text : string.Empty;
        }
        catch (Exception error)
        {
            FailureLog.Write("log-analysis-identity.resolve-labels", error, level: FailureLog.Level.Warning);
            return string.Empty;
        }
    }

    private static SortedSet<string> LabelResourceFiles(string directory, string? interfaceText)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string path)
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full)) files.Add(full);
        }

        void AddDirectory(string root, string pattern, SearchOption option)
        {
            if (!Directory.Exists(root)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, pattern, option))
                    files.Add(Path.GetFullPath(file));
            }
            catch (DirectoryNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.log-analysis-identity.add-directory.766187c5", handledRoute: true);
            }
        }

        AddFile(Path.Combine(directory, "interface.json"));
        AddDirectory(Path.Combine(directory, "tasks"), "*.json", SearchOption.AllDirectories);
        AddDirectory(Path.Combine(directory, "locales"), "zh_cn.json", SearchOption.AllDirectories);
        AddDirectory(Path.Combine(directory, "resource", "pipeline"), "*.json", SearchOption.TopDirectoryOnly);
        AddDirectory(Path.Combine(directory, "pipeline"), "*.json", SearchOption.TopDirectoryOnly);
        if (interfaceText is null) return files;

        using var document = LenientJson.Parse(interfaceText);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object) return files;
        var root = document.RootElement;
        if (root.TryGetProperty("import", out var imports) && imports.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in imports.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var relative = (item.GetString() ?? string.Empty).Trim();
                if (relative.Length > 0)
                    AddFile(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        if (root.TryGetProperty("resource", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind != JsonValueKind.Object ||
                    !resource.TryGetProperty("path", out var paths)) continue;
                foreach (var relative in FlattenPaths(paths))
                {
                    var resourceRoot = ResolveLabelResourceRoot(directory, relative);
                    if (resourceRoot.Length > 0)
                        AddDirectory(Path.Combine(resourceRoot, "pipeline"), "*.json", SearchOption.TopDirectoryOnly);
                }
            }
        }
        return files;
    }

    private static IEnumerable<string> FlattenPaths(JsonElement paths)
    {
        if (paths.ValueKind == JsonValueKind.String)
        {
            var single = (paths.GetString() ?? string.Empty).Trim();
            if (single.Length > 0) yield return single;
            yield break;
        }
        if (paths.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in paths.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var value = (item.GetString() ?? string.Empty).Trim();
            if (value.Length > 0) yield return value;
        }
    }

    private static string ResolveLabelResourceRoot(string directory, string relative)
    {
        var trimmed = relative.Replace('/', Path.DirectorySeparatorChar).TrimStart('.', '\\', '/');
        var full = Path.GetFullPath(Path.Combine(directory, trimmed));
        var basePath = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
        if (!full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), basePath.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return Directory.Exists(full) ? full : string.Empty;
    }

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
