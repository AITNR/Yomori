using System.Text.Json.Nodes;

namespace Yomori.Services;

internal sealed record SkyPointer(string Mode, int Left, int Top, int Right, int Bottom, int[]? Cursor)
{
    // Only monitor scenes report shell membership. Absence is not an application grant.
    internal bool? Shell { get; private init; }

    internal static JsonObject ForInput(SkydiveCommands.Ready item, string mode, bool application, InputPolicy policy, bool live = false)
    {
        var body = item.Body.DeepClone().AsObject();
        bool raw = item.Kind == "move_relative";
        if (!raw && item.Kind != "move") return body;
        if (mode != "relative")
        {
            if (raw) throw new SkyRefusal(SkyDeny.Mode);
            // Preserve ordinary cursor rounding. No camera gain on desktop/menu coordinates.
            foreach (string key in new[] { "x", "y" })
                if (body[key] is JsonObject axis && axis["relative"] is JsonNode n)
                    axis["relative"] = checked((int)Math.Round(Number(n), MidpointRounding.AwayFromZero));
            return body;
        }
        if (!raw && !application) throw new SkyRefusal(SkyDeny.Mode);
        int Delta(string key, int gain)
        {
            JsonNode? value = body[raw ? "d" + key : key];
            if (!raw)
            {
                if (!body.ContainsKey(key)) return 0;
                if (value is not JsonObject { Count: 1 } axis) throw new SkyRefusal(SkyDeny.Shape);
                value = axis["relative"];
            }
            double n = Number(value);
            if (live)
            {
                double scaled = Math.Round(n * gain / 100d);
                if (!double.IsFinite(scaled) || scaled < -int.MaxValue || scaled > int.MaxValue) throw new SkyRefusal(SkyDeny.Position);
                return (int)scaled;
            }
            if (n is < -240 or > 240) throw new SkyRefusal(SkyDeny.Position);
            return Math.Clamp((int)Math.Round(n * gain / 100d), -240, 240);
        }
        int dx = Delta("x", policy.Horizontal), dy = Delta("y", policy.Vertical);
        if ((dx | dy) == 0) throw new SkyRefusal(SkyDeny.Position);
        return new JsonObject { ["type"] = "move_relative", ["dx"] = dx, ["dy"] = policy.Invert ? -dy : dy };
    }

    private static double Number(JsonNode? value)
    {
        if (value is JsonValue v)
        {
            if (v.TryGetValue<int>(out int i)) return i;
            if (v.TryGetValue<double>(out double n) && double.IsFinite(n)) return n;
        }
        throw new SkyRefusal(SkyDeny.Shape);
    }
    internal bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    internal static SkyPointer Read(string data, int width, int height)
    {
        if (data.Length > 512 || JsonNode.Parse(data) is not JsonObject obj ||
            obj["mode"]?.GetValue<string>() is not ("absolute" or "relative" or "unknown") ||
            obj["client"] is not JsonArray { Count: 4 } bounds) throw SkydiveCommands.Invalid();
        var b = bounds.Select(v => v!.GetValue<int>()).ToArray();
        if (b[0] < 0 || b[1] < 0 || b[2] > width || b[3] > height || b[2] <= b[0] || b[3] <= b[1]) throw SkydiveCommands.Invalid();
        int[]? cursor = obj["cursor"]?.AsArray().Select(v => v!.GetValue<int>()).ToArray();
        var scene = new SkyPointer(obj["mode"]!.GetValue<string>(), b[0], b[1], b[2], b[3], cursor) { Shell = obj["shell"]?.GetValue<bool>() };
        if (cursor != null && (cursor.Length != 2 || scene.Mode != "absolute" || !scene.Contains(cursor[0], cursor[1]))) throw SkydiveCommands.Invalid();
        return scene;
    }
}
