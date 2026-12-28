using System.Text.Json.Nodes;

namespace Yomori.Services;

internal static partial class CameraFeedback
{
    internal static bool Consistent(byte[] before, byte[] after, int dx, int dy)
    {
        if (before.Length != 256 || after.Length != 256 || (dx | dy) == 0) return false;
        var stride = Math.Abs(dx) >= Math.Abs(dy) ? Math.Sign(dx) : Math.Sign(dy) * 16;
        int same = 0, forward = 0, reverse = 0;
        for (int y = 2; y < 14; ++y)
            for (int x = 2; x < 14; ++x)
            {
                int i = y * 16 + x;
                same += Math.Abs(after[i] - before[i]);
                forward += Math.Abs(after[i] - before[i + stride]);
                reverse += Math.Abs(after[i] - before[i - stride]);
            }
        return same > 144 * 3 && forward * 10 < reverse * 9 && forward < same;
    }
}

internal sealed record SkyPointer(string Mode, int Left, int Top, int Right, int Bottom, int[]? Cursor)
{
    internal bool Shell { get; private init; }
    internal bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    internal static SkyPointer Read(string data, int width, int height)
    {
        if (data.Length > 512 || JsonNode.Parse(data) is not JsonObject obj ||
            obj["mode"]?.GetValue<string>() is not ("absolute" or "relative" or "unknown") ||
            obj["client"] is not JsonArray { Count: 4 } bounds) throw SkydiveCommands.Invalid();
        var b = bounds.Select(v => v!.GetValue<int>()).ToArray();
        if (b[0] < 0 || b[1] < 0 || b[2] > width || b[3] > height || b[2] <= b[0] || b[3] <= b[1]) throw SkydiveCommands.Invalid();
        int[]? cursor = obj["cursor"]?.AsArray().Select(v => v!.GetValue<int>()).ToArray();
        var scene = new SkyPointer(obj["mode"]!.GetValue<string>(), b[0], b[1], b[2], b[3], cursor) { Shell = obj["shell"]?.GetValue<bool>() == true };
        if (cursor != null && (cursor.Length != 2 || scene.Mode != "absolute" || !scene.Contains(cursor[0], cursor[1]))) throw SkydiveCommands.Invalid();
        return scene;
    }
}
