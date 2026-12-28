using System.Text.Json;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Yomori.Services;

// MARYCOMPLEX/OpenDive src/input/protocol.rs, adapted for bounded, single-use visual challenges.
// Stream order is a fence, not evidence that an input was delivered.
internal sealed partial class SkydiveCommands
{
    internal sealed record Ready(string Id, JsonObject Body, long Received)
    {
        internal bool IntegerPan { get; init; }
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
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();
    internal static long SubmissionTime(ulong sent, ulong? boot = null, long? host = null)
    {
        long now = host ?? Environment.TickCount64;
        ulong tick = boot ?? GetTickCount64();
        if (sent == 0 || sent > tick || tick - sent > 5000 || now < (long)(tick - sent)) throw Invalid();
        return now - (long)(tick - sent);
    }
    private long _batch = -1, _group;
    internal long HighestBatch => Interlocked.Read(ref _batch);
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

    // The RTC worker owns the only accumulator. Validate its versioned, ordered envelope
    // and translate the callback boot clock to the host clock without resetting queue age.
    internal SkyCommandGroup ReadGroup(byte[] bytes, ulong? boot = null, long? host = null)
    {
        if (bytes.Length is 0 or > 65536) throw Invalid();
        using var doc = JsonDocument.Parse(bytes, new() { MaxDepth = 16 });
        var root = doc.RootElement;
        Unique(root);
        long group = root.GetProperty("group").GetInt64(), seq = root.GetProperty("seq").GetInt64();
        if (root.GetProperty("v").GetInt32() != 1 || group != _group + 1 || seq < 0 || seq < _batch ||
            root.GetProperty("items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() is < 1 or > 64)
            throw Invalid();
        long now = host ?? Environment.TickCount64;
        ulong tick = boot ?? GetTickCount64();
        var list = new List<Ready>();
        foreach (var item in items.EnumerateArray())
        {
            if (CodexRpc.Text(item, "id") is not { Length: > 0 and <= 128 } id ||
                !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || _used.Count >= 4096 || !_used.Add(id)) throw Invalid();
            ulong at = item.GetProperty("at").GetUInt64();
            if (at > tick || tick - at > (ulong)long.MaxValue) throw Invalid();
            var body = JsonNode.Parse(item.GetProperty("cmd").GetRawText())?.AsObject() ?? throw Invalid();
            var ready = new Ready(id, body, checked(now - (long)(tick - at)))
            {
                IntegerPan = item.TryGetProperty("integer_pan", out var pan) && pan.ValueKind == JsonValueKind.True
            };
            if (ready.Kind is "stop" or "hangup") throw new CodexFailure("已撤回本轮输入。", CodexIssue.Cancelled);
            list.Add(ready);
        }
        _group = group;
        Interlocked.Exchange(ref _batch, seq);
        return new(group, seq, list);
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
}
