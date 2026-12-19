using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

// Only the format produced by WinUI's annotated screenshot editor. No caller-supplied path,
// template, title, coordinates, commands or profile contents enter through MCP.
internal static class McpSubtaskMaterial
{
    private const int MaxBytes = 16_384;
    private const int MaxEntries = 1_024;
    internal sealed record Material(string Id, string Path, string Digest);
    internal sealed record Public(string material_id, string kind);

    internal static Public[] List(string root)
    {
        try
        {
            if (!PlainLocalDirectory(root)) return [];
            var entries = Directory.EnumerateFiles(root, "*.json").Take(MaxEntries + 1).ToArray();
            if (entries.Length > MaxEntries) return [];
            return entries.Select(Path.GetFileNameWithoutExtension)
                .Where(id => Read(root, id) is not null).Order(StringComparer.Ordinal)
                .Select(id => new Public(id!, "annotated")).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mcp.subtask-material-list", code: error.HResult, localOnly: true, coalesce: true);
            return [];
        }
    }

    internal static Material? Read(string root, string? id)
    {
        if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id) return null;
        try
        {
            if (!PlainLocalDirectory(root)) return null;
            var path = Path.Combine(root, id + ".json");
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 1 or > MaxBytes) return null;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            using var doc = JsonDocument.Parse(bytes.AsMemory(), new JsonDocumentOptions { MaxDepth = 8 });
            return SafeAnnotated(doc.RootElement) ? new(id, path,
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.subtask-material-read", code: error.HResult, localOnly: true, coalesce: true);
            return null;
        }
    }

    private static bool PlainLocalDirectory(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || !Directory.Exists(root)) return false;
        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static bool SafeAnnotated(JsonElement json)
    {
        if (!McpConfiguration.Fields(json, "version", "window", "imageSize", "coordinateSpace", "steps")
            || !Whole(json, "version", 2, 2) || McpConfiguration.Text(json, "coordinateSpace") != "windowRect"
            || !json.TryGetProperty("window", out var window) || !McpConfiguration.Fields(window, "process", "titleContains")
            || !json.TryGetProperty("imageSize", out var size) || !McpConfiguration.Fields(size, "w", "h")
            || !Whole(size, "w", 1, 16_384) || !Whole(size, "h", 1, 16_384)
            || !json.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() != 1)
            return false;
        if (McpConfiguration.Text(window, "process") is not { Length: > 4 and <= 128 } process
            || !process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !process.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' or '.')
            || McpConfiguration.Text(window, "titleContains") is not { Length: > 0 and <= 256 } title
            || title.Any(char.IsControl)) return false;
        var step = steps[0];
        return McpConfiguration.Fields(step, "kind", "xRel", "yRel", "ms")
            && McpConfiguration.Text(step, "kind") == "annotated" && Whole(step, "ms", 0, 0)
            && Fraction(step, "xRel") && Fraction(step, "yRel");
    }

    private static bool Whole(JsonElement source, string key, int minimum, int maximum)
        => source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number) && number >= minimum && number <= maximum;

    private static bool Fraction(JsonElement source, string key)
        => source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var number) && number is >= 0 and <= 1;
}
