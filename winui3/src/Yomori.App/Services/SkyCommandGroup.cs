using System.Text.Json;
using System.Text.Json.Nodes;
using Ready = Yomori.Services.SkydiveCommands.Ready;

namespace Yomori.Services;

// Only deterministic, pre-dispatch refusals are recoverable. No catch-all around a lease.
internal enum SkyDeny { Unsupported = 1, Shape, Policy, Cursor, Mode, Position, Budget, Stale, Superseded, Hold, Ambiguous, Voice }
internal sealed class SkyRefusal(SkyDeny reason) : Exception("Supervised request denied")
{
    internal SkyDeny Reason => reason;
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
    internal Ready Next => commands[_results.Count];
    internal bool Due(long now) => !Complete && now >= _until;
    internal bool Superseded(long since, long highWater) => !Complete && (seq <= highWater || Next.Received <= since);

    internal static int Category(string kind) => kind switch
    {
        "move" or "move_relative" => 1, "click" => 2, "scroll" => 3, "drag" => 4,
        "key" or "hold" or "button_hold" or "release" => 5, "restricted" => 6,
        "note" or "annotations.clear" or "canvas.list" => 7, "wait" or "sleep" or "confirm" or "confirm.cancel" => 8,
        "inspect" => 9, "task.finish" or "done" => 10, "malformed" => 11, _ => 0
    };
    private void Add(string state, long unixMs)
    {
        _results.Add(new { id = Next.Id, s = state, t = state == "succeeded" ? unixMs + 2208988800000L : 0L });
    }
    private void SkipRest() { while (!Complete) Add("skipped", 0); }
    internal void Deny(SkyDeny reason)
    {
        int category = Category(Next.Kind);
        FailureLog.Write("sky.command-refused", code: category * 100 + (int)reason, localOnly: true, level: FailureLog.Level.Warning);
        if (reason == SkyDeny.Unsupported) Add("skipped", 0);
        else { Add(reason == SkyDeny.Superseded ? "interrupted" : "failed", 0); SkipRest(); }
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
            case "restricted": throw new SkyRefusal(SkyDeny.Policy);
            case "malformed": throw new SkyRefusal(SkyDeny.Shape);
            default: return false;
        }
        Succeed(now, unixMs);
        return true;
    }

    // A stateful mouse drag may only be expressed as one atomic, bounded lease.
    // Never hold across batches or apply an unpaired release to a user's input.
    internal Ready Gesture()
    {
        var first = Next;
        if (first.Kind != "drag" || first.Body["points"] is not JsonArray { Count: 0 }) return first;
        long oldest = first.Received;
        var points = new JsonArray(new JsonObject());
        for (int i = _results.Count + 1; i < commands.Count && points.Count <= 12; ++i)
        {
            var item = commands[i];
            oldest = Math.Min(oldest, item.Received);
            if (item.Kind == "release" && item.Body["keys"] == null && points.Count >= 2 &&
                (item.Body["button"] == null || JsonNode.DeepEquals(item.Body["button"], first.Body["button"])))
            {
                var body = first.Body.DeepClone().AsObject();
                body["points"] = points;
                return first with { Body = body, Span = i - _results.Count + 1, Received = oldest };
            }
            if (item.Kind != "move" || item.Body["x"] == null || item.Body["y"] == null) break;
            points.Add(new JsonObject { ["x"] = item.Body["x"]!.DeepClone(), ["y"] = item.Body["y"]!.DeepClone() });
        }
        throw new SkyRefusal(SkyDeny.Hold);
    }
    internal byte[] TakeReceipt()
    {
        if (!Complete || _sent) throw SkydiveCommands.Invalid();
        _sent = true;
        return JsonSerializer.SerializeToUtf8Bytes(new { v = 1, group, seq, results = _results });
    }
}
