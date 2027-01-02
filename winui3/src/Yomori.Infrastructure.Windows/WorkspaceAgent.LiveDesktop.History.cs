using System.Text.Json;

namespace Yomori.Backend.Windows;

// Access is serialized with capture and dispatch by DesktopStream._gate. The reader
// receipt is necessary but cannot prove that focus survived an intervening change.
internal sealed class DesktopFrameHistory
{
    private readonly Queue<(long Ticks, long Milliseconds)> _frames = new();
    private string? _focus;
    private long _last;

    internal void Observe(long ticks, long milliseconds, string? focus)
    {
        if (ticks <= _last || milliseconds <= 0) throw new InvalidOperationException();
        _last = ticks;
        if (focus != _focus || focus == null) _frames.Clear();
        _focus = focus;
        if (focus == null) return;
        if (_frames.Count == 64) _frames.Dequeue();
        _frames.Enqueue((ticks, milliseconds));
    }

    internal string? Focus(long ticks, long milliseconds, long now) =>
        milliseconds > 0 && now >= milliseconds && now - milliseconds < 1500 && _frames.Contains((ticks, milliseconds))
            ? _focus : null;

    internal void Consume() => _frames.Clear();

    internal static bool MatchesScene(string data, int width, int height, LiveWindowBatch batch)
    {
        if (data is not { Length: > 0 and <= 512 } || data[0] != '{') return false;
        try
        {
            using var doc = JsonDocument.Parse(data, new() { MaxDepth = 4 });
            var scene = doc.RootElement;
            // desk_pointer reports full monitor coordinates, including when a
            // smaller foreground client is focused. Never rescale a subrectangle.
            if (scene.EnumerateObject().Count() != 4 || scene.GetProperty("shell").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                scene.GetProperty("client").EnumerateArray().Select(n => n.GetInt32()).ToArray() is not [0, 0, var w, var h] ||
                w != width || h != height || scene.GetProperty("mode").GetString() is not string mode ||
                mode is not ("absolute" or "relative" or "unknown")) return false;
            var cursor = scene.GetProperty("cursor");
            if (cursor.ValueKind != JsonValueKind.Null && (mode != "absolute" ||
                cursor.EnumerateArray().Select(n => n.GetInt32()).ToArray() is not [var x, var y] ||
                x < 0 || y < 0 || x >= w || y >= h)) return false;
            if (batch.Pointer && mode != (batch.Relative ? "relative" : "absolute")) return false;
            bool shell = scene.GetProperty("shell").GetBoolean();
            if ((shell || batch.Pointer) && batch.Costs.Length != 1) return false;
            if (!shell) return true;
            using var actions = JsonDocument.Parse(batch.Payload);
            return actions.RootElement[0].GetProperty("type").GetString() is "move" or "click" or "key";
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or KeyNotFoundException or JsonException)
        {
            return false;
        }
    }
}
