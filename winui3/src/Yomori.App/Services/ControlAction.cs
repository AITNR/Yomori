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
    private long _modeEpoch;
    internal ControlAction? Interpret(Ready command, string proof, InputModeResolver resolver, InputPolicy policy,
        long frame, int width, int height, int clientWidth, int clientHeight)
    {
        command.Fresh();
        if (!resolver.Stable || frame <= 0 || proof.Length != 6 || !proof.All(char.IsAsciiDigit) || !policy.Valid ||
            width is < 160 or > 1280 || height is < 64 or > 1280 || clientWidth < 1 || clientHeight < 1) throw Invalid();
        var c = command.Body;
        var mode = resolver.Mode;
        if (command.Kind == "label")
        {
            Only(c, "type", "text", "x", "y");
            string expected = proof + (mode == "absolute" ? " menu" : " camera");
            if (_proof != null || c["text"]?.GetValue<string>() != expected) throw Invalid();
            _proof = proof;
            _proofAt = command.Received;
            _modeEpoch = resolver.Epoch;
            return null;
        }
        var armed = _proof;
        _proof = null;
        if (armed != proof || _modeEpoch != resolver.Epoch || command.Received < _proofAt || Environment.TickCount64 - _proofAt is < 0 or >= 3000) throw Invalid();
        int Hold()
        {
            int ms = c["hold_ms"]?.GetValue<int>() ?? 50;
            return ms is >= 1 and <= 300 ? ms : throw Invalid();
        }
        int Scale(int value, int gain)
        {
            if (value is < -240 or > 240) throw Invalid();
            return Math.Clamp((int)Math.Round(value * gain / 100d), -240, 240);
        }
        (int X, int Y) Point(string a, string b)
        {
            int x = Pixel(c[a]), y = Pixel(c[b]);
            if (x < 0 || x >= width || y < 0 || y >= height || (x < 160 && y < 48)) throw Invalid();
            return ((int)((x + .5) * clientWidth / width), (int)((y + .5) * clientHeight / height));
        }
        ControlAction Action(string kind) => new(kind, mode, resolver.Epoch, frame, command.Received);
        if (command.Kind is "press" or "key")
        {
            Only(c, "type", "key", "hold_ms");
            var key = c["key"]?.GetValue<string>().ToLowerInvariant() ?? throw Invalid();
            var single = key.StartsWith("shift+", StringComparison.Ordinal) ? key[6..] : key;
            if (single == "shift" || !AllowedKeys.Contains(single)) throw Invalid();
            return Action("key") with { Key = key, Hold = Hold() };
        }
        if (mode == "relative")
        {
            if (command.Kind != "move_relative") throw Invalid();
            Only(c, "type", "dx", "dy");
            int dx = Scale(c["dx"]?.GetValue<int>() ?? throw Invalid(), policy.Horizontal);
            int dy = Scale(c["dy"]?.GetValue<int>() ?? throw Invalid(), policy.Vertical);
            if ((dx | dy) == 0) throw Invalid();
            return Action("relative") with { X = dx, Y = policy.Invert ? -dy : dy };
        }
        var (x, y) = Point("x", "y");
        if (c["button"]?.GetValue<string>() is not (null or "left")) throw Invalid();
        switch (command.Kind)
        {
            case "move":
                Only(c, "type", "x", "y");
                return Action("move") with { X = x, Y = y };
            case "click":
                Only(c, "type", "x", "y", "button", "count", "hold_ms");
                if ((c["count"]?.GetValue<int>() ?? 1) != 1) throw Invalid();
                return Action("click") with { X = x, Y = y, Hold = Hold() };
            case "scroll":
                Only(c, "type", "x", "y", "dx", "dy");
                int dy = c["dy"]?.GetValue<int>() ?? throw Invalid();
                if ((c["dx"]?.GetValue<int>() ?? 0) != 0 || dy is not (-120 or -1 or 1 or 120)) throw Invalid();
                return Action("wheel") with { X = x, Y = y, Delta = Math.Sign(dy) };
            case "drag":
                Only(c, "type", "x", "y", "end_x", "end_y", "button", "hold_ms");
                var end = Point("end_x", "end_y");
                return Action("drag") with { X = x, Y = y, EndX = end.X, EndY = end.Y, Hold = Hold() };
            default: throw Invalid();
        }
    }
}
