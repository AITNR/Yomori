using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Services;

// Writes only the controller-owned settings section of its fixed config, not a script-supplied path.
internal static class ManagedScriptSettingsStore
{
    private const string Key = "managed_script_profiles";
    private const int MaxConfigSize = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static byte[]? ReadBytes(string path)
    {
        var item = File.GetAttributes(path);
        if ((item & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaxConfigSize) return null;
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }

    internal static byte[]? Capture(string path, IReadOnlyList<ManagedScriptProfile> expected)
    {
        try
        {
            if (ReadBytes(path) is not { } data) return null;
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var sections = root.EnumerateObject().Where(x => string.Equals(x.Name, Key, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (sections.Length != 1 || sections[0].Name != Key || sections[0].Value.ValueKind != JsonValueKind.Array
                || sections[0].Value.GetArrayLength() != expected.Count) return null;
            var stored = sections[0].Value.Deserialize<ManagedScriptProfile[]>();
            return stored is not null && stored.SequenceEqual(expected) ? data : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            FailureLog.Write("mcp.managed-settings.capture-failed", code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    internal static bool Commit(string path, byte[] baseline, IReadOnlyList<ManagedScriptProfile> next)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".managed-settings.tmp";
        var prepared = false;
        try
        {
            if (JsonNode.Parse(baseline, documentOptions: new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) is not JsonObject root) return false;
            root[Key] = JsonSerializer.SerializeToNode(next);
            var payload = JsonSerializer.SerializeToUtf8Bytes(root, WriteOptions);
            if (payload.Length > MaxConfigSize) return false;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                prepared = true;
                output.Write(payload);
                output.Flush(flushToDisk: true);
            }
            // UI serializes writes. Recheck any out-of-process change before atomic replacement.
            if (ReadBytes(path) is not { } current || !current.AsSpan().SequenceEqual(baseline)) return false;
            File.Replace(temp, path, destinationBackupFileName: null);
            prepared = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            FailureLog.Write("mcp.managed-settings.save-failed", code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
        finally
        {
            if (prepared)
            {
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mcp.managed-settings.cleanup-failed", code: error.HResult,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                }
            }
        }
    }
}
