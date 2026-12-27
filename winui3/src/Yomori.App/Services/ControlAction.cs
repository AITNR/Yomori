using System.Text.Json.Nodes;

namespace Yomori.Services;

internal sealed record ControlAction(string Kind, string Mode, long Epoch, long Frame, long Received,
    int X = 0, int Y = 0, int EndX = 0, int EndY = 0, int Delta = 0, int Hold = 50, string Key = "")
{
    public override string ToString() => "Bound control action";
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

internal sealed partial class SkydiveCommands
{
    internal static readonly string[] AllowedKeys = ["up", "down", "left", "right", "space", "escape", "tab", "backspace", "shift",
        .. "abcdefghijklmnopqrstuvwxyz0123456789".Select(c => c.ToString())];
    private static int Integer(JsonNode? value) => value is JsonValue node && node.TryGetValue<int>(out var n) ? n : throw Invalid();
    private static string Name(JsonNode? value) => value is JsonValue node && node.TryGetValue<string>(out var text) &&
        text is { Length: > 0 and <= 32 } && text.All(char.IsAscii) ? text.ToLowerInvariant() : throw Invalid();

    // Different wire shapes converge on exactly the same restricted, self-releasing key.
    // Never merge overlapping key descriptions or discard an unknown modifier.
    private static string BoundKey(JsonObject c, string kind)
    {
        string key;
        bool shift = false;
        if (c["keys"] is JsonArray keys)
        {
            if (keys.Count is < 1 or > 2 || c.ContainsKey("key") || c.ContainsKey("character") || c.ContainsKey("modifiers")) throw Invalid();
            if (keys.Count == 2)
            {
                if (Name(keys[0]) != "shift") throw Invalid();
                shift = true;
            }
            key = Name(keys[keys.Count - 1]);
        }
        else
        {
            if (kind is "hotkey" or "keys" || c.ContainsKey("keys") || c.ContainsKey("key") == c.ContainsKey("character")) throw Invalid();
            key = Name(c["key"] ?? c["character"]);
            if (c.ContainsKey("modifiers"))
            {
                if (c["modifiers"] is not JsonArray mods || mods.Count > 1 || mods.Count == 1 && Name(mods[0]) != "shift") throw Invalid();
                shift = mods.Count == 1;
            }
            else if (key.StartsWith("shift+", StringComparison.Ordinal)) { key = key[6..]; shift = true; }
        }
        if (key == "shift" || !AllowedKeys.Contains(key)) throw Invalid();
        return shift ? "shift+" + key : key;
    }

    // A finish cannot be correlated by arrival time. Consume only the explicit
    // proof for this scene, independently of the one-use action permission.
    private string? _finishProof;
    internal bool AcceptFinishLabel(Ready command, string proof, long epoch)
    {
        if (command.Kind != "label" || command.Body["text"]?.GetValue<string>() != proof + " done") return false;
        Only(command.Body, "type", "text", "x", "y");
        command.Fresh();
        _proof = null;
        _finishProof = proof;
        _modeEpoch = epoch;
        _proofAt = command.Received;
        return true;
    }
    internal bool ConsumeFinish(Ready command, string proof, long epoch)
    {
        var armed = _finishProof;
        _finishProof = null;
        return command.Kind is "task.finish" or "done" && armed == proof && epoch == _modeEpoch &&
            command.Received >= _proofAt && Environment.TickCount64 - _proofAt is >= 0 and < 3000;
    }

    private long _modeEpoch;
    internal ControlAction? Interpret(Ready command, string proof, InputModeResolver resolver, InputPolicy policy,
        long frame, int width, int height, int clientWidth, int clientHeight)
    {
        command.Fresh();
        if (!resolver.Stable || frame <= 0 || proof.Length != 6 || !proof.All(char.IsAsciiDigit) || !policy.Valid ||
            width is < 160 or > 1280 || height is < 64 or > 1280 || clientWidth < 1 || clientHeight < 1) throw Invalid();
        var c = command.Body;
        var mode = resolver.Mode;
        _finishProof = null;
        if (command.Kind == "label")
        {
            Only(c, "type", "text", "x", "y");
            string expected = proof + (mode == "absolute" ? " menu" : " camera");
            // A freshly issued challenge replaces an unused proof after a scene change or correction.
            if ((_proof == proof && _modeEpoch == resolver.Epoch) || c["text"]?.GetValue<string>() != expected) throw Invalid();
            _proof = proof;
            _proofAt = command.Received;
            _modeEpoch = resolver.Epoch;
            return null;
        }
        var armed = _proof;
        _proof = null;
        if (armed != proof || _modeEpoch != resolver.Epoch || command.Received < _proofAt || Environment.TickCount64 - _proofAt is < 0 or >= 3000) throw Invalid();
        int Hold(bool required = false)
        {
            int supplied = (c.ContainsKey("hold_ms") ? 1 : 0) + (c.ContainsKey("duration_ms") ? 1 : 0) + (c.ContainsKey("ms") ? 1 : 0);
            if (supplied == 0 && !required) return 50;
            if (supplied != 1) throw Invalid();
            int ms = Integer(c["hold_ms"] ?? c["duration_ms"] ?? c["ms"]);
            return ms is >= 1 and <= 300 ? ms : throw Invalid();
        }
        int Scale(int value, int gain)
        {
            if (value is < -240 or > 240) throw Invalid();
            return Math.Clamp((int)Math.Round(value * gain / 100d), -240, 240);
        }
        (int X, int Y) Point(JsonNode? a, JsonNode? b)
        {
            int Absolute(JsonNode? value)
            {
                if (value is JsonObject obj) { Only(obj, "absolute"); value = obj["absolute"]; }
                return Integer(value);
            }
            int x = Absolute(a), y = Absolute(b);
            if (x < 0 || x >= width || y < 0 || y >= height || (x < 160 && y < 48)) throw Invalid();
            return ((int)((x + .5) * clientWidth / width), (int)((y + .5) * clientHeight / height));
        }
        (int X, int Y) Endpoint(JsonNode? item)
        {
            if (item is not JsonObject obj) throw Invalid();
            Only(obj, "x", "y");
            return Point(obj["x"], obj["y"]);
        }
        ControlAction Action(string kind) => new(kind, mode, resolver.Epoch, frame, command.Received);
        if (command.Kind is "press" or "key" or "keys" or "hotkey" or "hold")
        {
            Only(c, "type", "key", "character", "keys", "modifiers", "hold_ms", "ms", "duration_ms");
            return Action("key") with { Key = BoundKey(c, command.Kind), Hold = Hold(command.Kind == "hold") };
        }
        if (mode == "relative")
        {
            if (command.Kind != "move_relative") throw Invalid();
            Only(c, "type", "dx", "dy");
            int dx = Scale(Integer(c["dx"]), policy.Horizontal);
            int dy = Scale(Integer(c["dy"]), policy.Vertical);
            if ((dx | dy) == 0) throw Invalid();
            return Action("relative") with { X = dx, Y = policy.Invert ? -dy : dy };
        }
        if (c.ContainsKey("button") && Name(c["button"]) != "left") throw Invalid();
        if (command.Kind == "drag")
        {
            (int X, int Y) start, end;
            if (c.ContainsKey("points"))
            {
                Only(c, "type", "points", "button", "hold_ms");
                if (c["points"] is not JsonArray { Count: 2 } path) throw Invalid();
                start = Endpoint(path[0]); end = Endpoint(path[1]);
            }
            else if (c.ContainsKey("from") || c.ContainsKey("to"))
            {
                Only(c, "type", "from", "to", "button", "hold_ms");
                start = Endpoint(c["from"]); end = Endpoint(c["to"]);
            }
            else
            {
                Only(c, "type", "x", "y", "end_x", "end_y", "button", "hold_ms");
                start = Point(c["x"], c["y"]); end = Point(c["end_x"], c["end_y"]);
            }
            if (start == end) throw Invalid();
            return Action("drag") with { X = start.X, Y = start.Y, EndX = end.X, EndY = end.Y, Hold = Hold() };
        }
        var (x, y) = Point(c["x"], c["y"]);
        switch (command.Kind)
        {
            case "move":
                Only(c, "type", "x", "y");
                return Action("move") with { X = x, Y = y };
            case "click":
                Only(c, "type", "x", "y", "button", "count", "hold_ms", "modifiers");
                if (c.ContainsKey("count") && Integer(c["count"]) != 1 ||
                    c.ContainsKey("modifiers") && c["modifiers"] is not JsonArray { Count: 0 }) throw Invalid();
                return Action("click") with { X = x, Y = y, Hold = Hold() };
            case "scroll":
                Only(c, "type", "x", "y", "dx", "dy", "delta_x", "delta_y", "scroll_x", "scroll_y");
                string prefix = c.ContainsKey("dy") ? "d" : c.ContainsKey("delta_y") ? "delta_" : "scroll_";
                if (c.Any(p => p.Key is not ("type" or "x" or "y") && p.Key != prefix + "x" && p.Key != prefix + "y")) throw Invalid();
                int dy = Integer(c[prefix + "y"]);
                if (c.ContainsKey(prefix + "x") && Integer(c[prefix + "x"]) != 0 || dy is not (-120 or -1 or 1 or 120)) throw Invalid();
                return Action("wheel") with { X = x, Y = y, Delta = Math.Sign(dy) };
            default: throw Invalid();
        }
    }
}
