using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Services;

// MARYCOMPLEX/OpenDive src/input/protocol.rs, adapted for bounded, single-use visual challenges.
// Stream order is a fence, not evidence that an input was delivered.
internal sealed partial class SkydiveCommands
{
    internal sealed record Ready(string Id, JsonObject Body, long Received)
    {
        internal string Kind => Body["type"]?.GetValue<string>() switch
        {
            string t when t.StartsWith("computer.", StringComparison.Ordinal) => t[9..],
            string t => t,
            _ => throw Invalid()
        };
        internal void Fresh()
        {
            if (Environment.TickCount64 - Received is < 0 or >= 5000) throw Invalid();
        }
        public override string ToString() => "Skydive command";
    }
    private readonly Func<long> _clock;
    internal SkydiveCommands() : this(() => Environment.TickCount64) { }
    internal SkydiveCommands(Func<long> clock) => _clock = clock;
    private long _batch = -1;
    private int _updates;
    // Per-connection replay retention stays bounded, even across many local instructions.
    private const int MaxCommandIds = 4096;
    private readonly Dictionary<string, (JsonObject Body, long Started)> _drafts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private string? _proof;
    private long _proofAt;
    internal static CodexFailure Invalid() => new("实时指令无效、重复或已过期，已停止，不会重放。", CodexIssue.Protocol);

    private static void Unique(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array) { foreach (var value in item.EnumerateArray()) Unique(value); return; }
        if (item.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw Invalid();
            Unique(field.Value);
        }
    }

    // Called by the single pipe reader. A cancelled or malformed batch invalidates the whole run,
    // including items already queued on the UI thread.
    internal List<Ready> Ingest(byte[] utf8)
    {
        if (utf8.Length is 0 or > 65536) throw Invalid();
        using var doc = JsonDocument.Parse(utf8, new() { MaxDepth = 12 });
        var root = doc.RootElement;
        Unique(root);
        if (CodexRpc.Text(root, "type") != "computer.commands" || !root.GetProperty("batch_seq").TryGetInt64(out var seq) ||
            seq < 0 || seq < _batch || root.GetProperty("updates") is not { ValueKind: JsonValueKind.Array } updates ||
            updates.GetArrayLength() is < 1 or > 64) throw Invalid();
        // A single batch can span several transport messages. A repeated number may
        // only advance an open command, never reopen a completed batch or add a new id.
        bool continuing = seq == _batch;
        long received = _clock();
        _batch = seq;
        var ready = new List<Ready>();
        foreach (var change in updates.EnumerateArray())
        {
            if (++_updates > 65536 || CodexRpc.Text(change, "command_id") is not { Length: > 0 and <= 128 } id ||
                !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || _used.Contains(id)) throw Invalid();
            bool open = _drafts.TryGetValue(id, out var draft);
            if ((continuing && !open) || (open && received - draft.Started is < 0 or >= 5000)) throw Invalid();
            JsonObject? body = change.TryGetProperty("command", out var payload) ? JsonNode.Parse(payload.GetRawText())?.AsObject() : null;
            switch (CodexRpc.Text(change, "op"))
            {
                case "begin":
                    if (_drafts.Count >= 16 || !_drafts.TryAdd(id, (body ?? new JsonObject(), received))) throw Invalid();
                    break;
                case "delta":
                    if (body != null || !open ||
                        CodexRpc.Text(change, "field") is not ("text" or "title") ||
                        CodexRpc.Text(change, "append") is not string suffix) throw Invalid();
                    var field = change.GetProperty("field").GetString()!;
                    var text = (draft.Body[field]?.GetValue<string>() ?? "") + suffix;
                    if (text.Length > 256) throw Invalid();
                    draft.Body[field] = text;
                    break;
                case "ready":
                    if (open && body != null && draft.Body.Any(field => !JsonNode.DeepEquals(field.Value, body[field.Key])))
                        throw Invalid(); // A final payload cannot silently change the streamed action.
                    _drafts.Remove(id);
                    if (_used.Count >= MaxCommandIds || !_used.Add(id)) throw Invalid();
                    ready.Add(new(id, body ?? draft.Body ?? throw Invalid(), open ? draft.Started : received));
                    break;
                case "cancelled": throw new CodexFailure("服务已撤回操作，已停止本轮。", CodexIssue.Cancelled);
                default: throw Invalid();
            }
        }
        // Stop preempts the whole batch before the pump publishes even its first action.
        // task.finish / done are normal ordered completions, not emergency stops.
        if (ready.Any(command => command.Kind is "stop" or "hangup"))
            throw new CodexFailure("服务已请求立即停止，本轮输入已撤销。", CodexIssue.Cancelled);
        return ready;
    }

    private static void Only(JsonObject obj, params string[] allowed)
    {
        if (obj.Any(p => p.Value == null || !allowed.Contains(p.Key, StringComparer.Ordinal))) throw Invalid();
    }
    private static int Pixel(JsonNode? n)
    {
        if (n is JsonObject o) { Only(o, "absolute"); n = o["absolute"]; }
        return n?.GetValue<int>() ?? throw Invalid();
    }
    private static void Center(JsonObject c, int width, int height)
    {
        int x = Pixel(c["x"]), y = Pixel(c["y"]);
        if (width is < 64 or > 1280 || height is < 64 or > 1280 || x < 0 || y < 0 || x >= width || y >= height ||
            Math.Abs(x - width / 2) >= width / 4 || Math.Abs(y - height / 2) >= height / 8) throw Invalid();
    }
    // The service does not guarantee a capture id. Require a fresh one-use visual challenge
    // from the *current* step. It is never included in the initial task or in an acknowledgement.
    internal SkyStep? Authorize(Ready command, string proof, int width, int height)
    {
        command.Fresh();
        if (proof.Length != 6 || !proof.All(char.IsAsciiDigit)) throw Invalid();
        var c = command.Body;
        if (command.Kind == "label")
        {
            Only(c, "type", "text", "x", "y");
            if (_proof != null || c["text"]?.GetValue<string>() != proof) throw Invalid();
            _proof = proof;
            _proofAt = command.Received;
            return null; // Proof only. Never inject or display arbitrary text.
        }
        var armed = _proof;
        _proof = null;
        if (armed != proof || Environment.TickCount64 - _proofAt is < 0 or >= 5000)
            throw new CodexFailure("未核实当前测试画面的校验码，未发送本步操作。", CodexIssue.Target);
        switch (command.Kind)
        {
            case "key" or "press":
                Only(c, "type", "key");
                if (c["key"]?.GetValue<string>() is not ("right" or "Right")) throw Invalid();
                return SkyStep.Right;
            case "click":
                Only(c, "type", "x", "y", "button", "count");
                Center(c, width, height);
                if (c["button"]?.GetValue<string>() is not (null or "left") || (c["count"]?.GetValue<int>() ?? 1) != 1) throw Invalid();
                return SkyStep.Open;
            case "scroll":
                Only(c, "type", "x", "y", "dx", "dy");
                Center(c, width, height);
                if ((c["dx"]?.GetValue<int>() ?? 0) != 0 || c["dy"]?.GetValue<int>() is not (-1 or -120)) throw Invalid();
                return SkyStep.ScrollDown;
            default: throw Invalid();
        }
    }
    internal static int WaitMillis(Ready command, long unixMs)
    {
        bool confirm = command.Kind == "confirm";
        if (command.Kind == "wait" && command.Body["timestamp"] is JsonValue value && value.TryGetValue<long>(out long until))
        {
            long now = unixMs + 2208988800000L;
            return until <= now ? 20 : (int)Math.Clamp(until - now, 20L, 4000L);
        }
        int ms = (command.Body["ms"] ?? command.Body["duration_ms"])?.GetValue<int>() ?? (confirm ? 0 : 300);
        return Math.Clamp(ms, confirm ? 0 : 20, 4000);
    }

    internal static byte[] Receipt(Ready command, bool succeeded, object? output = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "computer.command.results", event_id = "evt_" + Guid.NewGuid().ToString("N"),
        results = new object[] { succeeded ? output != null ? (object)new { command_id = command.Id, status = "succeeded", output } : (object)new { command_id = command.Id, status = "succeeded",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 2208988800000L } :
            new { command_id = command.Id, status = "failed", code = "not_authorized" } }
    });
}
