using System.Text.Json.Nodes;

namespace Yomori.Services;

internal sealed record ControlAction(string Kind, string Mode, long Epoch, long Frame, long Received,
    int X = 0, int Y = 0, int EndX = 0, int EndY = 0, int Delta = 0, int Hold = 50, string Key = "", SkyGesture? Gesture = null)
{
    public override string ToString() => "Bound control action";
    internal int Cost => Gesture?.Count ?? 1;
}

internal sealed record ControlReceipt(long Sequence, long ReleasedAt, long After, bool EffectVerified = false);
internal interface IControlExecutor
{
    Task<ControlReceipt> ExecuteAsync(ControlAction action, CancellationToken ct);
}

internal static class CameraFeedback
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

internal sealed record SkyGesture(string Button, int Count, bool Shift, int WheelX, int[]? Cursor, int[][]? Path);

internal sealed record SkyPointer(string Mode, int Left, int Top, int Right, int Bottom, int[]? Cursor)
{
    internal bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    internal static SkyPointer Read(string data, int width, int height)
    {
        if (data.Length > 512 || JsonNode.Parse(data) is not JsonObject obj ||
            obj["mode"]?.GetValue<string>() is not ("absolute" or "relative" or "unknown") ||
            obj["client"] is not JsonArray { Count: 4 } bounds) throw SkydiveCommands.Invalid();
        var b = bounds.Select(v => v!.GetValue<int>()).ToArray();
        if (b[0] < 0 || b[1] < 0 || b[2] > width || b[3] > height || b[2] <= b[0] || b[3] <= b[1]) throw SkydiveCommands.Invalid();
        int[]? cursor = obj["cursor"]?.AsArray().Select(v => v!.GetValue<int>()).ToArray();
        var scene = new SkyPointer(obj["mode"]!.GetValue<string>(), b[0], b[1], b[2], b[3], cursor);
        if (cursor != null && (cursor.Length != 2 || scene.Mode != "absolute" || !scene.Contains(cursor[0], cursor[1]))) throw SkydiveCommands.Invalid();
        return scene;
    }
}

// Only normalized IPC commands reach this mapper. Remote wire aliases are handled in Rust.
internal sealed partial class SkydiveCommands
{
    internal static readonly string[] AllowedKeys = ["up", "down", "left", "right", "space", "escape", "tab", "backspace",
        .. "abcdefghijklmnopqrstuvwxyz0123456789".Select(c => c.ToString())];
    private static int Integer(JsonNode? v) => v is JsonValue j && j.TryGetValue<int>(out int n) ? n : throw new SkyRefusal(SkyDeny.Shape);
    internal static ControlAction Project(Ready cmd, InputModeResolver resolver, InputPolicy policy, long frame,
        int width, int height, int clientWidth, int clientHeight, SkyPointer? pointer, int remaining)
    {
        if (!resolver.Stable || !policy.Valid || pointer == null || resolver.Mode != pointer.Mode || frame <= 0)
            throw new SkyRefusal(SkyDeny.Mode);
        if (width is < 64 or > 1280 || height is < 64 or > 1280 || clientWidth < 1 || clientHeight < 1) throw Invalid();
        var c = cmd.Body;
        string mode = resolver.Mode;
        int Hold()
        {
            if (c["ms"] == null) throw new SkyRefusal(SkyDeny.Hold);
            int ms = Integer(c["ms"]);
            return ms is >= 1 and <= 300 ? ms : throw new SkyRefusal(SkyDeny.Hold);
        }
        ControlAction Action(string kind) => new(kind, mode, resolver.Epoch, frame, cmd.Received);
        if (remaining < 1) throw new SkyRefusal(SkyDeny.Budget);
        if (cmd.Kind is "key" or "hold")
        {
            if (c["keys"] is not JsonArray keys || keys.Count is < 1 or > 2 || keys.Count == 2 && keys[0]?.GetValue<string>() != "shift")
                throw new SkyRefusal(SkyDeny.Policy);
            string key = keys[keys.Count - 1]!.GetValue<string>();
            if (!AllowedKeys.Contains(key)) throw new SkyRefusal(SkyDeny.Policy);
            return Action("key") with { Key = keys.Count == 2 ? "shift+" + key : key, Hold = Hold() };
        }
        if (cmd.Kind == "release") throw new SkyRefusal(SkyDeny.Hold);
        if (cmd.Kind == "move_relative")
        {
            if (mode != "relative") throw new SkyRefusal(SkyDeny.Mode);
            int Scale(int delta, int gain)
            {
                if (delta is < -240 or > 240) throw new SkyRefusal(SkyDeny.Position);
                return Math.Clamp((int)Math.Round(delta * gain / 100d), -240, 240);
            }
            int x = Scale(Integer(c["dx"]), policy.Horizontal), y = Scale(Integer(c["dy"]), policy.Vertical);
            if ((x | y) == 0) throw new SkyRefusal(SkyDeny.Position);
            return Action("relative") with { X = x, Y = policy.Invert ? -y : y };
        }
        if (mode != "absolute") throw new SkyRefusal(SkyDeny.Mode);
        // Preserve the exact physical position for omitted axes. A relative pixel in the
        // video is a scaled pointer offset, never a raw camera increment.
        bool needsCursor = false;
        int Axis(JsonNode? v, int axis, int[]? basis)
        {
            int pixels = axis == 0 ? clientWidth : clientHeight, video = axis == 0 ? width : height;
            if (v == null || v is JsonObject)
            {
                if (basis == null) { needsCursor = true; basis = pointer.Cursor ?? throw new SkyRefusal(SkyDeny.Cursor); }
                if (v == null) return basis[axis];
                if (v is not JsonObject { Count: 1 } obj) throw new SkyRefusal(SkyDeny.Shape);
                int delta = Integer(obj["relative"]);
                if (delta < -video || delta > video) throw new SkyRefusal(SkyDeny.Position);
                return basis[axis] + (int)Math.Round(delta * (double)pixels / video, MidpointRounding.AwayFromZero);
            }
            int value = Integer(v);
            if (value < 0 || value >= video) throw new SkyRefusal(SkyDeny.Position);
            return (int)((value + .5) * pixels / video);
        }
        int[] Point(JsonObject point, int[]? basis = null)
        {
            int x = Axis(point["x"], 0, basis), y = Axis(point["y"], 1, basis);
            if (!pointer.Contains(x, y)) throw new SkyRefusal(SkyDeny.Position);
            return [x, y];
        }
        string button = c["button"]?.GetValue<string>() ?? "left";
        if (button is not ("left" or "right" or "middle")) throw new SkyRefusal(SkyDeny.Policy);
        int count = 1, wheelX = 0, wheelY = 0, hold = 50;
        bool shift = false;
        int[][]? path = null;
        int[] start;
        string kind;
        switch (cmd.Kind)
        {
            case "drag":
                if (c["points"] is not JsonArray points || points.Count is < 2 or > 12) throw new SkyRefusal(SkyDeny.Hold);
                path = new int[points.Count][];
                for (int i = 0; i < path.Length; ++i)
                {
                    if (points[i] is not JsonObject point || point.Count == 0 && i != 0) throw new SkyRefusal(SkyDeny.Shape);
                    path[i] = Point(point, i == 0 ? null : path[i - 1]);
                }
                start = path[0];
                if (path.All(p => p.SequenceEqual(start))) throw new SkyRefusal(SkyDeny.Position);
                hold = Hold(); kind = "drag"; break;
            case "move":
                if (c["x"] == null && c["y"] == null) throw new SkyRefusal(SkyDeny.Shape);
                start = Point(c); kind = "move"; break;
            case "button_hold": case "click":
                if (cmd.Kind == "click")
                {
                    count = Integer(c["count"]);
                    if (count is < 1 or > 5 || count > remaining) throw new SkyRefusal(SkyDeny.Budget);
                    if (c["modifiers"] is not JsonArray mods || mods.Count > 1 || mods.Count == 1 && mods[0]?.GetValue<string>() != "shift")
                        throw new SkyRefusal(SkyDeny.Policy);
                    shift = mods.Count == 1;
                }
                hold = Hold();
                if (count * hold + (count - 1) * 45 > 500) throw new SkyRefusal(SkyDeny.Budget);
                start = Point(c); kind = "click"; break;
            case "scroll":
                wheelX = Integer(c["dx"]); wheelY = Integer(c["dy"]);
                if ((wheelX | wheelY) == 0 || wheelX is < -2880 or > 2880 || wheelY is < -2880 or > 2880)
                    throw new SkyRefusal(SkyDeny.Position);
                start = Point(c); kind = "wheel"; break;
            default: throw new SkyRefusal(SkyDeny.Unsupported);
        }
        return Action(kind) with { X = start[0], Y = start[1], EndX = path?[^1][0] ?? 0, EndY = path?[^1][1] ?? 0,
            Delta = wheelY, Hold = hold, Gesture = new(button, count, shift, wheelX, needsCursor ? pointer.Cursor : null, path) };
    }
}
