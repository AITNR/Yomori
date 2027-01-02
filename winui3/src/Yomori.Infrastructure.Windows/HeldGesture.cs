namespace Yomori.Backend.Windows;

// One short, continuously renewed gesture on the graphics thread. Only this
// object issues the corresponding release, even if the viewer disappears.
internal sealed class HeldGesture(Guid operation, long start, double x, double y,
    Func<bool> current, Func<string, double, double, bool> send)
{
    // An attempted press always gets one matching release. Never press the main key
    // after a failed modifier or a focus change. Release in reverse order.
    internal static string Chord(Func<bool> current, Func<bool, bool> modifier, Func<bool, bool> key)
    {
        if (!current()) return "rejected";
        bool sent = false, keyUp = false, modifierUp = false;
        try
        {
            if (modifier(true) && current())
            {
                try { sent = key(true); }
                finally { keyUp = key(false); }
            }
        }
        finally { modifierUp = modifier(false); }
        return sent && keyUp && modifierUp ? "queued" : "unknown";
    }
    internal Guid Operation { get; } = operation;
    private long _last = start;
    private double _x = x, _y = y;
    private bool _down, _finished;
    internal string? Begin()
    {
        if (_finished || _down || !current()) return "rejected";
        _down = true;
        return send("down", _x, _y) ? null : Finish("unknown");
    }
    internal string? Check(long now)
    {
        if (!_down || _finished) return null;
        return now - _last >= 400 || now - start >= 6000 || !current() ? Finish("cancelled") : null;
    }
    internal string? Update(long now, long issued, double nextX, double nextY, bool end)
    {
        if (Check(now) is { } stopped) return stopped;
        if (!_down || _finished || issued < _last || issued > now || now - issued > 350) return null;
        _last = issued;
        if (_x != nextX || _y != nextY)
        {
            if (!send("move", nextX, nextY)) return Finish("unknown");
            (_x, _y) = (nextX, nextY);
        }
        return end ? Finish("queued") : null;
    }
    internal string? Finish(string result = "cancelled")
    {
        if (_finished || !_down) return null;
        _finished = true;
        return send("up", _x, _y) ? result : "unknown";
    }
}
