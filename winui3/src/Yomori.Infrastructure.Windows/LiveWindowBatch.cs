using System.Text;
using System.Text.Json;

namespace Yomori.Backend.Windows;

// Only the normalized, window-scoped sky-r2 grammar. Rust preflights the complete
// plan against actual geometry, keyboard focus, key policy and held inputs.
internal sealed class LiveWindowBatch(string payload, int[] costs, int requested, bool pointer, bool relative)
{
    internal string Payload { get; } = payload;
    internal int[] Costs { get; } = costs;
    internal int Requested { get; } = requested;
    internal bool Pointer { get; } = pointer;
    internal bool Relative { get; } = relative;

    private static bool Fields(JsonElement obj, params string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in obj.EnumerateObject())
            if (!seen.Add(field.Name) || !allowed.Contains(field.Name) || field.Value.ValueKind == JsonValueKind.Null) return false;
        return true;
    }
    private static bool Axis(JsonElement row, string key, int size)
    {
        if (!row.TryGetProperty(key, out var v)) return true;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt32(out int n) && n >= 0 && n < size;
        return Fields(v, "relative") && v.GetProperty("relative").GetInt32() is >= -65535 and <= 65535;
    }
    private static bool Keys(JsonElement row) => row.GetProperty("keys") is { ValueKind: JsonValueKind.Array } keys &&
        keys.GetArrayLength() is > 0 and <= 4 && keys.EnumerateArray().All(k => k.GetString() is { Length: > 0 and <= 16 });
    private static bool Button(JsonElement row) => row.GetProperty("button").GetString() is "left" or "middle" or "right";
    private static bool Duration(JsonElement row, bool optional = false) =>
        row.TryGetProperty("ms", out var ms) ? ms.GetInt32() is >= 1 and <= 6000 : optional;
    private static bool Deltas(JsonElement row, int max)
    {
        int dx = row.GetProperty("dx").GetInt32(), dy = row.GetProperty("dy").GetInt32();
        return (dx | dy) != 0 && dx >= -max && dx <= max && dy >= -max && dy <= max;
    }

    internal static LiveWindowBatch? Read(string commands, int width, int height, bool relative)
    {
        if (width is < 64 or > 1280 || height is < 64 or > 1280 || commands is not { Length: > 0 and <= 65536 } ||
            Encoding.UTF8.GetByteCount(commands) > 65536) return null;
        try
        {
            using var doc = JsonDocument.Parse(commands, new() { MaxDepth = 8 });
            var rows = doc.RootElement;
            int count = rows.GetArrayLength();
            if (count is < 1 or > 64 || relative && count != 1) return null;
            bool pointer = false, release = false;
            var costs = new List<int>(count + 1);
            bool Point(JsonElement row) => Axis(row, "x", width) && Axis(row, "y", height);
            bool Path(JsonElement points)
            {
                if (points.GetArrayLength() is < 2 or > 12) return false;
                int i = 0;
                foreach (var point in points.EnumerateArray())
                {
                    if (!Fields(point, "x", "y") || !Point(point)) return false;
                    // The normalized drag-to form starts at the validated current cursor.
                    if (!point.EnumerateObject().Any() && (i != 0 || points.GetArrayLength() != 2)) return false;
                    i++;
                }
                return true;
            }
            foreach (var row in rows.EnumerateArray())
            {
                string? type = row.GetProperty("type").GetString();
                if (relative != (type == "move_relative")) return null;
                int cost = 1;
                bool valid = type switch
                {
                    "key" or "hold" => Fields(row, "type", "keys", "ms") && Keys(row) && Duration(row, type == "hold"),
                    "release" => Fields(row, "type", "keys", "button") && (!row.TryGetProperty("keys", out _) || Keys(row)) &&
                        (!row.TryGetProperty("button", out _) || !row.TryGetProperty("keys", out _) && Button(row)),
                    "text" => count == 1 && Fields(row, "type", "text") && row.GetProperty("text").GetString() is { Length: > 0 and <= 2000 } text &&
                        !text.Any(c => char.IsControl(c) || c is (char)0x2028 or (char)0x2029),
                    "move_relative" => Fields(row, "type", "dx", "dy") && Deltas(row, 240),
                    "move" => Fields(row, "type", "x", "y") && (row.TryGetProperty("x", out _) || row.TryGetProperty("y", out _)) && Point(row),
                    "scroll" => Fields(row, "type", "x", "y", "dx", "dy") && Point(row) && Deltas(row, 2880),
                    "button_hold" => Fields(row, "type", "x", "y", "button", "ms") && Button(row) && Duration(row, true) && Point(row),
                    "click" => Fields(row, "type", "x", "y", "button", "count", "modifiers", "ms") && Button(row) && Duration(row) && Point(row) &&
                        (cost = row.GetProperty("count").GetInt32()) is >= 1 and <= 5 && row.GetProperty("modifiers").EnumerateArray().All(m => m.GetString() is "shift" or "ctrl" or "alt"),
                    "drag" => Fields(row, "type", "button", "points", "ms") && Button(row) && Duration(row) && Path(row.GetProperty("points")),
                    _ => false
                };
                if (!valid) return null;
                pointer |= type is "click" or "move" or "drag" or "scroll" or "button_hold" or "move_relative" ||
                    type == "release" && row.TryGetProperty("button", out _);
                if (type is "hold" or "button_hold" && !row.TryGetProperty("ms", out _)) release = true;
                if (type == "release" && !row.TryGetProperty("button", out _) && !row.TryGetProperty("keys", out _)) release = false;
                costs.Add(type == "release" ? 0 : cost);
            }
            if (costs.Sum() > 60) return null;
            // The release belongs to the same serial. Never resend an uncertain action.
            if (release)
            {
                if (count == 64) return null;
                commands = rows.GetRawText()[..^1] + @",{""type"":""release""}]";
                if (Encoding.UTF8.GetByteCount(commands) > 65536) return null;
                costs.Add(0);
            }
            return new(commands, costs.ToArray(), count, pointer, relative);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    internal bool MatchesScene(string data, int width, int height)
    {
        if (data is not { Length: > 0 and <= 512 }) return false;
        using var doc = JsonDocument.Parse(data, new() { MaxDepth = 4 });
        var scene = doc.RootElement;
        if (scene.EnumerateObject().Count() != 3 || scene.GetProperty("client").EnumerateArray().Select(n => n.GetInt32()).ToArray() is not [0, 0, var w, var h] ||
            w != width || h != height || scene.GetProperty("mode").GetString() is not string mode || mode is not ("absolute" or "relative" or "unknown")) return false;
        var cursor = scene.GetProperty("cursor");
        if (cursor.ValueKind != JsonValueKind.Null && (mode != "absolute" || cursor.EnumerateArray().Select(n => n.GetInt32()).ToArray() is not [var x, var y] ||
            x < 0 || y < 0 || x >= width || y >= height)) return false;
        return !Pointer || mode == (Relative ? "relative" : "absolute");
    }
}
