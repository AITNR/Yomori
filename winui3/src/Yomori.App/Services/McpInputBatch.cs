using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.Services;

// One public spelling per operation. Both discovery and admission use these fields.
internal sealed record McpInputBatch(string Channel, string Scope, string Reference, string Request, string Commands, int Count)
{
    internal const string Migration = "INPUT_SCHEMA_CHANGED: yomori_input 仅接受 channel_id、target、request_id、commands。刷新 tools/list；例：{\"channel_id\":\"id\",\"target\":{\"scope\":\"desktop\"},\"request_id\":\"15aab416a26f493c85237204c92ff635\",\"commands\":[{\"type\":\"wait\",\"ms\":50}]}";
    private static readonly Dictionary<string, (string Required, string Optional)> Shapes = new(StringComparer.Ordinal)
    {
        ["move"] = ("x y", ""), ["move_relative"] = ("dx dy", ""), ["click"] = ("", "x y button count"),
        ["scroll"] = ("dy", "dx x y"), ["drag"] = ("points", "button ms"), ["press"] = ("keys", "ms"),
        ["hold"] = ("keys", "ms"), ["release"] = ("", "keys"), ["wait"] = ("ms", ""), ["text"] = ("text", "")
    };
    internal static bool WindowToken(string value) => value.Length == 32 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/');
    private static string[] Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    internal static string Schema()
    {
        static object Range(int min, int max) => new { type = "integer", minimum = min, maximum = max };
        static object Obj(object properties, string[] required) => new { type = "object", properties, required, additionalProperties = false };
        static object Target(string scope) => scope == "window"
            ? Obj(new { scope = new { @const = scope }, window_ref = new { type = "string", minLength = 32, maxLength = 32 } }, ["scope", "window_ref"])
            : Obj(new { scope = new { @const = scope } }, ["scope"]);
        var axis = new { oneOf = new object[] { Range(0, 65535), Obj(new { relative = Range(-65535, 65535) }, ["relative"]) } };
        object Spec(string k, string name) => name switch
        {
            "x" or "y" => axis,
            "dx" or "dy" => k == "scroll" ? Range(-2880, 2880) : Range(-20000, 20000),
            "button" => new { @enum = new[] { "left", "right", "middle" } },
            "count" => Range(1, 5), "ms" => Range(1, k == "wait" ? 15000 : 6000),
            "points" => new { type = "array", minItems = 2, maxItems = 12, items = Obj(new { x = axis, y = axis }, ["x", "y"]) },
            "keys" => new { type = "array", minItems = 1, maxItems = 4, uniqueItems = true, items = new { type = "string", pattern = "^[A-Za-z0-9]{1,24}$" } },
            "text" => new { type = "string", minLength = 1, maxLength = 2000 }, _ => throw new InvalidOperationException()
        };
        var items = Shapes.Select(pair =>
        {
            var (req, opt) = pair.Value;
            var props = Words(req + " " + opt).ToDictionary(x => x, x => Spec(pair.Key, x));
            props["type"] = new { @const = pair.Key };
            return Obj(props, ["type", .. Words(req)]);
        }).ToArray();
        return JsonSerializer.Serialize(Obj(new
        {
            channel_id = new { type = "string", minLength = 1, maxLength = 128 },
            target = new { oneOf = new[] { Target("window"), Target("desktop") } },
            request_id = new { type = "string", pattern = "^[0-9a-f]{32}$" },
            commands = new { type = "array", minItems = 1, maxItems = 64, items = new { oneOf = items } }
        }, ["channel_id", "target", "request_id", "commands"]));
    }
    private static bool Fields(JsonElement v, string required, string extra = "")
    {
        if (v.ValueKind != JsonValueKind.Object) return false;
        var allowed = Words(required + " " + extra).ToHashSet(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject()) if (!allowed.Remove(p.Name) || p.Value.ValueKind == JsonValueKind.Null) return false;
        return !Words(required).Any(allowed.Contains);
    }
    private static string Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static bool Number(JsonElement v, int min, int max) => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max;
    private static bool Axis(JsonElement v) => Number(v, 0, 65535) || Fields(v, "relative") && Number(v.GetProperty("relative"), -65535, 65535);
    private static bool Keys(JsonElement v) => v.ValueKind == JsonValueKind.Array && v.GetArrayLength() is >= 1 and <= 4 &&
        v.EnumerateArray().All(k => k.ValueKind == JsonValueKind.String && k.GetString() is { Length: > 0 and <= 24 } s && s.All(char.IsAsciiLetterOrDigit)) &&
        v.EnumerateArray().Select(k => k.GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == v.GetArrayLength();
    internal static McpInputBatch? Parse(JsonElement v)
    {
        if (!Fields(v, "channel_id target request_id commands")) return null;
        var channel = Text(v, "channel_id"); var request = Text(v, "request_id"); var target = v.GetProperty("target");
        if (channel.Length is 0 or > 128 || channel.Trim() != channel || channel.Any(char.IsControl) || request.Length != 32 ||
            !request.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f') || target.ValueKind != JsonValueKind.Object) return null;
        string scope = Text(target, "scope"), reference = Text(target, "window_ref");
        if (scope == "window" ? !Fields(target, "scope window_ref") || !WindowToken(reference) :
            scope != "desktop" || !Fields(target, "scope")) return null;
        var commands = v.GetProperty("commands");
        if (commands.ValueKind != JsonValueKind.Array || commands.GetArrayLength() is < 1 or > 64) return null;
        int elapsed = 0;
        var held = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands.EnumerateArray())
        {
            if (cmd.ValueKind != JsonValueKind.Object) return null;
            string k = Text(cmd, "type");
            if (!Shapes.TryGetValue(k, out var shape) || !Fields(cmd, "type " + shape.Required, shape.Optional) ||
                cmd.TryGetProperty("x", out _) != cmd.TryGetProperty("y", out _)) return null;
            int bound = k == "scroll" ? 2880 : 20000;
            foreach (var p in cmd.EnumerateObject())
            {
                var x = p.Value;
                bool valid = p.Name switch
                {
                    "type" => true, "x" or "y" => Axis(x), "dx" or "dy" => Number(x,-bound,bound),
                    "button" => Text(cmd,"button") is "left" or "right" or "middle", "count" => Number(x,1,5),
                    "ms" => Number(x,1,k == "wait" ? 15000 : 6000), "keys" => Keys(x),
                    "text" => Text(cmd,"text") is { Length: > 0 and <= 2000 } text && !text.Any(char.IsControl),
                    "points" => x.ValueKind == JsonValueKind.Array && x.GetArrayLength() is >= 2 and <= 12 &&
                        x.EnumerateArray().All(pt => Fields(pt,"x y") && Axis(pt.GetProperty("x")) && Axis(pt.GetProperty("y"))),
                    _ => false
                };
                if (!valid) return null;
            }
            if (k is "move_relative" or "scroll" && cmd.GetProperty("dy").GetInt32() == 0 &&
                (!cmd.TryGetProperty("dx",out var dx) || dx.GetInt32() == 0)) return null;
            var timed = cmd.TryGetProperty("ms", out var duration);
            if (cmd.TryGetProperty("keys", out var keys))
                foreach (var key in keys.EnumerateArray())
                {
                    var name = key.GetString()!;
                    if (k == "release") { if (!held.Remove(name)) return null; }
                    else if (held.ContainsKey(name)) return null;
                    else if (k == "hold" && !timed) held.Add(name, elapsed);
                }
            else if (k == "release") { if (held.Count == 0) return null; held.Clear(); }
            elapsed += timed ? duration.GetInt32() : k switch { "press" => 50, "drag" => 80, "click" => (cmd.TryGetProperty("count", out var n) ? n.GetInt32() : 1) * 80 - 45, _ => 0 };
            if (elapsed > 15000 || held.Values.Any(at => elapsed - at > 6000)) return null;
        }
        if (held.Count != 0) return null;
        string raw = commands.GetRawText();
        return Encoding.UTF8.GetByteCount(raw) > 65536 ? null : new(channel, scope, reference, request, raw, commands.GetArrayLength());
    }
    internal string Digest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Channel, Scope, Reference, Commands }))));
    public override string ToString() => "MCP input batch";
}

// Bounded, fail-closed ledger for this server instance. No command text or account credentials retained.
internal sealed class InputRequests
{
    private sealed record Entry(string Digest, string Caller, string Channel, CancellationToken Listener, string Generation, int Epoch, Task<object> Result);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    internal Task<object>? Lookup(string request, string channel, string caller, CancellationToken listener, string generation, int epoch)
    {
        lock (_entries)
        {
            if (listener.IsCancellationRequested || !_entries.TryGetValue(request, out var entry) || entry.Caller != caller ||
                entry.Channel != channel || entry.Listener != listener || entry.Generation != generation || entry.Epoch != epoch) return null;
            return entry.Result;
        }
    }
    internal Task<object> OnceAsync(McpInputBatch batch, string caller, CancellationToken listener, string generation, int epoch,
        Func<Task<object>> run, Func<string,object> error)
    {
        var digest = batch.Digest;
        lock (_entries)
        {
            if (listener.IsCancellationRequested) return Task.FromResult(error("INPUT_RETIRED"));
            if (_entries.TryGetValue(batch.Request, out var old))
                return old.Listener == listener && old.Caller == caller && old.Generation == generation && old.Epoch == epoch && old.Digest == digest
                    ? old.Result : Task.FromResult(error("INPUT_REQUEST_CONFLICT"));
            if (_entries.Count >= 16384) return Task.FromResult(error("INPUT_LEDGER_FULL"));
            Task<object> task = Task.Run(run);
            _entries.Add(batch.Request, new(digest, caller, batch.Channel, listener, generation, epoch, task));
            return task;
        }
    }
}
