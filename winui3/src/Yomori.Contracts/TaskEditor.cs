using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Contracts;

// These payloads are private to the local desktop. No raw task data is stored in an operation record.
public sealed record TaskEditorChange(string Kind, byte[]? Data = null, string? Source = null, string? Replacement = null)
{
    public override string ToString() => "TaskEditorChange";
}
public sealed record TaskEditorChunk(string Digest, string Version, int Offset, int Total, byte[] Bytes);

// Only generated identifiers and content go to the desktop task writer.
public sealed record ReplayBlob(Guid Id, byte[] Bytes, string Digest)
{
    public override string ToString() => nameof(ReplayBlob);
}
public sealed record ReplaySubmission<T>(T Task, ReplayBlob[] Profiles, ReplayBlob[] Templates)
{
    public override string ToString() => nameof(ReplaySubmission<T>);
}

// This is the import subset of v2. Existing profiles in scripts still go through
// ReplayFiles (including the original UIA, component and execution checks).
public static class ReplayImportFormat
{
    public const int MaxPng = 8 * 1024 * 1024;
    public const int MaxPixels = 16_000_000;
    public const int MaxFiles = 100;
    public const string TooLarge = "本次任务和定位素材压缩后须在 512 KiB 以内。请缩小模板或分次保存，草稿和原件已保留。";

    public static JsonObject Read(byte[] bytes, string mode)
    {
        static void Fields(JsonElement value, params string[] allowed)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in value.EnumerateObject())
                if (!seen.Add(p.Name) || !allowed.Contains(p.Name)) throw new InvalidDataException();
        }
        if (bytes.Length is <= 0 or > TaskEditorWire.ChunkSize || mode is not ("annotated" or "template"))
            throw new InvalidDataException();
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        Fields(root, "version", "window", "imageSize", "coordinateSpace", "steps");
        var window = root.GetProperty("window");
        Fields(window, "process", "titleContains");
        var process = window.GetProperty("process").GetString();
        var steps = root.GetProperty("steps");
        if (root.GetProperty("version").GetInt32() != 2 || steps.GetArrayLength() is < 1 or > 100 ||
            string.IsNullOrWhiteSpace(process) || process.Length > 260 || process.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            window.TryGetProperty("titleContains", out var title) && title.ValueKind != JsonValueKind.String ||
            root.TryGetProperty("coordinateSpace", out var space) && space.GetString() != "windowRect")
            throw new InvalidDataException();
        if (root.TryGetProperty("imageSize", out var size))
        {
            Fields(size, "w", "h");
            if (size.GetProperty("w").GetInt32() <= 0 || size.GetProperty("h").GetInt32() <= 0)
                throw new InvalidDataException();
        }
        int last = 0;
        foreach (var step in steps.EnumerateArray())
        {
            int ms = step.TryGetProperty("ms", out var time) ? time.GetInt32() : 0;
            if (step.GetProperty("kind").GetString() != mode || ms < last || ms > 110000 ||
                step.TryGetProperty("label", out var label) && label.ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            last = ms;
            if (mode == "template")
            {
                Fields(step, "kind", "ms", "imageFile", "scaleMin", "scaleMax", "label");
                var min = step.TryGetProperty("scaleMin", out var lower) ? lower.GetDouble() : 0.8;
                var max = step.TryGetProperty("scaleMax", out var upper) ? upper.GetDouble() : 1.2;
                if (string.IsNullOrWhiteSpace(step.GetProperty("imageFile").GetString()) ||
                    !(min >= 0.25 && min <= max && max <= 4)) throw new InvalidDataException();
            }
            else
            {
                Fields(step, "kind", "ms", "xRel", "yRel", "label");
                if (step.GetProperty("xRel").GetDouble() is not (>= 0 and < 1) ||
                    step.GetProperty("yRel").GetDouble() is not (>= 0 and < 1)) throw new InvalidDataException();
            }
        }
        return JsonNode.Parse(bytes)!.AsObject();
    }
}

public static class TaskEditorWire
{
    public const int ChunkSize = 512 * 1024;
    public const int Limit = 32 * 1024 * 1024;
    public static bool ValidEnvelope(Command c)
    {
        if (c.Method == "task-editor")
            return c == new Command(c.Method, Revision: c.Revision, Target: c.Target, Offset: c.Offset, Version: c.Version, Instance: c.Instance) &&
                (c.Target == null && c.Instance == Guid.Empty || c.Target == "package" && c.Instance != Guid.Empty && c.Offset == 0) &&
                c.Revision >= 0 && c.Offset is >= 0 and < Limit && c.Offset % ChunkSize == 0 && !string.IsNullOrWhiteSpace(c.Version);
        if (c.Method is "package-check" or "package-install" && c.TaskEdit != null)
            return c.TaskEdit is { Kind: "installed-entry", Source.Length: > 0 and <= 4096, Data: null, Replacement: null } &&
                c.Operation != Guid.Empty && c.Revision >= 0 && !string.IsNullOrWhiteSpace(c.Target) &&
                (c.Method == "package-install") == (c.Instance != Guid.Empty) && !string.IsNullOrWhiteSpace(c.Version) &&
                c == new Command(c.Method, c.Operation, c.Revision, c.Target, Enabled: true, Version: c.Version,
                    Instance: c.Instance, TaskEdit: c.TaskEdit);
        if (c.Method != "task-edit") return c.TaskEdit == null;
        if (c.TaskEdit is not { } change || c.Operation == Guid.Empty || c.Revision < 0 || c.Enabled != true ||
            string.IsNullOrWhiteSpace(c.Version) || c != new Command(c.Method, c.Operation, c.Revision, c.Target,
                Enabled: true, Version: c.Version, TaskEdit: change)) return false;
        bool data = change.Data is { Length: > 0 and <= ChunkSize };
        bool target = !string.IsNullOrWhiteSpace(c.Target) && c.Target.Length <= 160;
        if (change.Source != null && change.Kind is not ("restore" or "import") ||
            change.Replacement != null && change.Kind != "replace") return false;
        return change.Kind switch
        {
            "save" or "save-replay-assets" => (target || c.Target == null) && data,
            "rules" => c.Target == null && data,
            "archive" or "unarchive" or "delete" => target && change.Data == null,
            "replace" => target && change.Data == null && change.Replacement is { Length: > 0 and <= 160 } && change.Replacement != c.Target,
            "backup" => c.Target == null && change.Data == null,
            "restore" or "import" => c.Target == null && change.Source is { Length: > 0 and <= 4096 } &&
                (change.Kind == "import" ? data : change.Data == null),
            _ => false
        };
    }

    public static Command Journal(Command c) => c with
    {
        TaskEdit = null, Target = Digest(JsonSerializer.SerializeToUtf8Bytes(new { c.Target, c.TaskEdit }))
    };
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static byte[] Pack<T>(T data, int limit = ChunkSize, string? sizeError = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        if (bytes.Length > Limit) throw new InvalidOperationException(sizeError ?? "日历数据过大，请分批编辑。");
        using var buffer = new MemoryStream();
        using (var writer = new BrotliStream(buffer, CompressionLevel.Fastest, true)) writer.Write(bytes);
        if (buffer.Length > limit) throw new InvalidOperationException(sizeError ?? "本次编辑过大，请分批保存。");
        return buffer.ToArray();
    }

    public static T Unpack<T>(byte[] data)
    {
        if (data.Length is 0 or > Limit) throw new InvalidDataException("任务数据长度异常。");
        using var reader = new BrotliStream(new MemoryStream(data, false), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = reader.Read(buffer)) > 0)
        {
            if (output.Length + n > Limit) throw new InvalidDataException("任务数据超出限制。");
            output.Write(buffer, 0, n);
        }
        output.Position = 0;
        return JsonSerializer.Deserialize<T>(output) ?? throw new InvalidDataException("缺少完整任务内容。");
    }
}
