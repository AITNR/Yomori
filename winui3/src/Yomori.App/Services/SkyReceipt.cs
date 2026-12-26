using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Services;

// The passive test process recognizes this exact sequence. No arbitrary input or target selector.
internal enum SkyStep { Right, Open, ScrollDown, Select08, Back }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SkyProbeState
{
    public required string Run { get; init; }
    public required long Window { get; init; }
    public required int Focus { get; init; }
    public required int Step { get; init; }
    public required int Events { get; init; }
    public required int Held { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required bool Invalid { get; init; }
    public string? Proof { get; init; }
    public string? Pattern { get; init; }
    public required int Painted { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SkyReceipt
{
    public required SkyProbeState State { get; init; }
    public required string Seq { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Dpi { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required bool AtPoint { get; init; }
    public required bool Pending { get; init; }
    [JsonIgnore] internal long Started { get; private init; }
    internal static CodexFailure Invalid() => new("实测窗口、焦点、落点或事件不符，已停止。请检查副会话。");

    internal static SkyReceipt Parse(string data, string sequence, long started)
    {
        if (data.Length is 0 or > 2048) throw Invalid();
        var r = JsonSerializer.Deserialize<SkyReceipt>(data) ?? throw Invalid();
        if (r.State is not { } s || r.Seq != sequence || !Guid.TryParseExact(s.Run, "N", out _) || s.Window == 0 || s.Focus <= 0 ||
            s.Invalid || s.Step is < 0 or > 5 || s.Held is < 0 or > 2 || s.Events is < 0 or > 9 || s.Painted < 0 || s.Painted > s.Step ||
            (s.Pattern == null ? s.Proof != null : s.Proof is not { Length: 6 } || !s.Proof.All(char.IsAsciiDigit)) ||
            (s.Pattern is { } p && (p.Length != 5 || p.Count(c => c == 'R') != 1 || p.Count(c => c == 'W') != 1 || p.Count(c => c == 'C') != 3)) ||
            r.Dpi is < 48 or > 960 || r.Width is <= 0 or > 65535 || r.Height is <= 0 or > 65535 ||
            r.X < 0 || r.Y < 0 || r.X >= r.Width || r.Y >= r.Height) throw Invalid();
        return r with { Started = started };
    }

    internal void SameTarget(SkyReceipt baseline)
    {
        if (State.Run != baseline.State.Run || State.Window != baseline.State.Window || State.Focus != baseline.State.Focus || State.Pattern != baseline.State.Pattern ||
            (Width, Height, Dpi, X, Y) != (baseline.Width, baseline.Height, baseline.Dpi, baseline.X, baseline.Y)) throw Invalid();
    }

    // A challenge can change the order, but never the allowed target, buttons or keys.
    internal SkyStep ExpectedStep(int index)
    {
        if (index is < 0 or >= 5) throw Invalid();
        if (State.Pattern == null) return (SkyStep)index;
        return State.Pattern[index] switch { 'R' => SkyStep.Right, 'W' => SkyStep.ScrollDown, 'C' => SkyStep.Open, _ => throw Invalid() };
    }

    internal bool Complete(int expected, int cx, int cy)
    {
        if (expected is < 0 or > 5) throw Invalid();
        int events = 0;
        bool pointer = false;
        for (int i = 0; i < expected; i++)
        {
            var step = ExpectedStep(i);
            events += step == SkyStep.ScrollDown ? 1 : 2;
            pointer |= step != SkyStep.Right;
        }
        if (State.Step > expected || State.Step < expected - 1 || State.Events > events) throw Invalid();
        if (Pending || State.Step != expected || State.Painted != expected) return false;
        if (State.Events != events || State.Held != 0 || pointer && (State.X != cx || State.Y != cy)) throw Invalid();
        return true;
    }
}

internal static class SkyWire
{
    // FreeRDP uses a signed nine-bit wheel delta, not sign + magnitude.
    internal const uint WheelDown = 0x0200 | (0x0200 - 120);
    internal static bool Enqueue(SkyStep step, bool moveOnly, Func<uint, bool> mouse, Func<bool, bool> right)
    {
        if (moveOnly) return step is SkyStep.Open or SkyStep.Select08 or SkyStep.ScrollDown or SkyStep.Back && mouse(0x0800);
        if (step == SkyStep.ScrollDown) return mouse(WheelDown);
        if (step is not (SkyStep.Open or SkyStep.Select08 or SkyStep.Back or SkyStep.Right)) return false;
        bool Send(bool down) => step == SkyStep.Right ? right(down) : mouse(down ? 0x9000u : 0x1000u);
        if (!Send(true)) return false;
        // No cancellation point between down and up. One release-only cleanup on explicit refusal.
        if (Send(false)) return true;
        _ = Send(false);
        return false;
    }
}
