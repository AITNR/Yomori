using System.Text.Json;
using System.Text.Json.Nodes;
using Ready = Yomori.Services.SkydiveCommands.Ready;

namespace Yomori.Services;

// Only deterministic, pre-dispatch refusals are recoverable. No catch-all around a lease.
internal enum SkyDeny { Unsupported = 1, Shape, Policy, Cursor, Mode, Position, Budget, Stale, Superseded, Hold, Voice = 12 }
internal sealed class SkyRefusal(SkyDeny reason, int detail = 0) : Exception("Supervised request denied")
{
    internal SkyDeny Reason => reason;
    internal int Detail => detail;
}

internal sealed class SkyCommandGroup(long group, long seq, List<Ready> commands)
{
    private readonly List<object> _results = [];
    private long _until;
    private bool _waiting, _sent;
    internal long Number => group;
    internal bool Complete => _results.Count == commands.Count;
    internal bool Finish { get; private set; }
    internal long? Scene { get; set; }
    internal string? TargetBinding { get; set; }
    internal bool Interrupted { get; private set; }
    internal Ready Next => commands[_results.Count];
    internal bool Due(long now) => !Complete && now >= _until;
    internal bool RetiredBy(long highWater) => seq <= highWater;
    internal bool Superseded(long since, long highWater) => !Complete && (seq <= highWater || Next.Received <= since);

    internal static int Category(string kind) => kind switch
    {
        "move" or "move_relative" => 1, "click" => 2, "scroll" => 3, "drag" => 4,
        "key" or "hold" or "button_hold" or "release" => 5, "text" => 6,
        "note" or "annotations.clear" or "canvas.list" => 7, "wait" or "sleep" or "confirm" or "confirm.cancel" => 8,
        "inspect" => 9, "task.finish" or "done" => 10, "malformed" => 11, _ => 0
    };
    private void Add(string state, long unixMs)
    {
        _results.Add(new { id = Next.Id, s = state, t = state == "succeeded" ? unixMs + 2208988800000L : 0L });
    }
    private void SkipRest() { while (!Complete) Add("skipped", 0); }
    internal void ReplaceQueued() => SkipRest();
    internal void Deny(SkyDeny reason)
    {
        int category = Category(Next.Kind);
        FailureLog.Write("sky.command-refused", code: category * 100 + (int)reason, localOnly: true, level: FailureLog.Level.Warning);
        if (reason == SkyDeny.Unsupported) Add("skipped", 0);
        else { Add(reason == SkyDeny.Superseded ? "interrupted" : "failed", 0); SkipRest(); }
    }
    internal void Inspected(long now, long unixMs, long sequence, long captureMs, long pushMs, int width, int height, int waited)
    {
        if (Next.Kind != "inspect" || sequence <= 0 || !SkyInspect.ValidReceipt(unixMs, captureMs, pushMs) ||
            width is < 64 or > 1280 || height is < 64 or > 1280 || waited is < 0 or > 2000) throw SkydiveCommands.Invalid();
        _results.Add(new { id = Next.Id, s = "succeeded", t = unixMs + 2208988800000L,
            frame = new long[] { sequence, captureMs + 2208988800000L, pushMs + 2208988800000L, width, height, waited } });
        _waiting = false;
        _until = now + 55;
    }
    internal void Succeed(long now, long unixMs, int span = 1, bool end = false)
    {
        if (span < 1 || span > commands.Count - _results.Count) throw SkydiveCommands.Invalid();
        Finish = end || Next.Kind is "task.finish" or "done";
        for (int i = 0; i < span; i++) Add("succeeded", unixMs);
        _waiting = false;
        _until = now + 55;
        if (Finish) SkipRest();
    }
    internal void Interrupt(int completed, long unixMs, bool end = true)
    {
        if (completed < 0 || completed >= commands.Count - _results.Count) throw SkydiveCommands.Invalid();
        for (int i = 0; i < completed; ++i) Add("succeeded", unixMs);
        Add("interrupted", 0);
        SkipRest();
        Interrupted = true;
        Finish = end;
    }

    internal static bool NeedsPointer(Ready item) => Category(item.Kind) is >= 1 and <= 4 ||
        item.Kind == "button_hold" || item.Kind == "release" && item.Body.ContainsKey("button");

    // Called from the live pump. Waiting must never suspend the media loop or own any input.
    internal bool HandleNotice(long now, long unixMs, Action<string> show, Action inspect)
    {
        var cmd = Next;
        if (!Due(now)) return true;
        switch (cmd.Kind)
        {
            case "annotations.clear": show(""); break;
            case "note":
                if (cmd.Body["note"]?.GetValue<string>() is { Length: > 0 } text) show(text);
                break;
            case "inspect": inspect(); break;
            case "canvas.list": case "confirm.cancel": break;
            case "wait": case "sleep": case "confirm":
                if (!_waiting)
                {
                    if (cmd.Kind == "confirm" && cmd.Body["note"]?.GetValue<string>() is { Length: > 0 } msg) show(msg);
                    _until = now + SkydiveCommands.WaitMillis(cmd, unixMs);
                    _waiting = true;
                    if (_until > now) return true;
                }
                break;
            case "unsupported": Deny(SkyDeny.Unsupported); return true;
            case "expired": throw new SkyRefusal(SkyDeny.Superseded);
            case "malformed": throw new SkyRefusal(SkyDeny.Shape);
            default: return false;
        }
        Succeed(now, unixMs);
        return true;
    }

    // Preserve a contiguous operation run as one agent submission. Notices and service
    // outcomes remain on the host; they must never turn into synthetic key events.
    internal Ready[] Actions(bool desktop = false, bool shell = false, bool relative = false)
    {
        var items = new List<Ready>();
        foreach (var item in commands.Skip(_results.Count))
        {
            if (Category(item.Kind) is < 1 or > 6) break;
            // A preceding click may change the focused editor. Resolve it only after
            // the click and its observation, never during the click's preflight.
            // A relative move takes one input turn, not exclusive ownership of the service group.
            bool systemKey = desktop && item.Kind == "key" && item.Body["keys"] is JsonArray keys &&
                keys.Any(key => key is JsonValue value && value.TryGetValue<string>(out var name) && name == "win");
            bool turn = systemKey || item.Kind == "move_relative" || relative && item.Kind == "move";
            if (items.Count != 0 && (turn || item.Kind == "text" || NeedsPointer(item) != NeedsPointer(items[0]))) break;
            items.Add(item);
            if (turn || item.Kind == "text" || desktop && (shell || NeedsPointer(item))) break;
        }
        if (items.Count == 0) throw new SkyRefusal(SkyDeny.Unsupported);
        return items.ToArray();
    }
    internal byte[] TakeReceipt()
    {
        if (!Complete || _sent) throw SkydiveCommands.Invalid();
        _sent = true;
        return JsonSerializer.SerializeToUtf8Bytes(new { v = 1, group, seq, results = _results });
    }
}
