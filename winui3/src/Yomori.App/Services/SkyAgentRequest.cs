using System.Text.Json;

namespace Yomori.Services;

// No bearer tokens in JSON. The caller nonce and operation id must both match for a mutation.
internal sealed record SkyAgentRequest(string Action, string Caller, string Operation, string Request,
    string Channel, string Target, string Scope, string Strategy, string Text)
{
    public override string ToString() => "Skydive request";
    internal static bool Token(string? value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && value == id.ToString("N");
    internal static SkyAgentRequest? Parse(JsonElement args, string? caller)
    {
        if (!Token(caller) || args.ValueKind != JsonValueKind.Object) return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in args.EnumerateObject())
            if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: > 0 and <= 800 } s ||
                string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl) || !fields.TryAdd(p.Name, s)) return null;
        string Get(string name) => fields.GetValueOrDefault(name, "");
        var req = new SkyAgentRequest(Get("action"), caller!, Get("operation"), Get("request"), Get("channel"), Get("target"),
            Get("scope"), Get("strategy"), Get("text"));
        bool valid = req.Action switch
        {
            "status" or "targets" => fields.Count == 1,
            "start" => fields.Count == 7 && Token(req.Request) && Token(req.Target) && req.Channel.Length is > 0 and <= 128 &&
                req.Scope is "window" or "desktop" && req.Strategy is "auto" or "absolute" or "relative" && req.Text.Length > 0,
            "instruct" => fields.Count == 4 && Token(req.Operation) && Token(req.Request) && req.Text.Length is > 0 and <= 256,
            "pause" or "resume" or "stop" or "handoff" or "progress" or "result" => fields.Count == 2 && Token(req.Operation),
            _ => false
        };
        return valid ? req : null;
    }
}

internal sealed class SkyAgentProgress(string caller, string request, long started, CancellationToken listener)
{
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal bool Current(CancellationToken lifetime) => listener == lifetime && !listener.IsCancellationRequested;
    internal bool BelongsTo(string owner, string id) => caller == owner && Id == id;
    internal bool Replay(string owner, string key) => caller == owner && request == key;
    internal long LastContact { get; private set; } = started;
    internal long FinishedAt { get; private set; }
    internal bool Terminal { get; private set; }
    internal string Phase { get; private set; } = "pending_local_preview";
    internal int Steps { get; private set; }
    private long _cursor = 1;
    private string _instruction = "none";
    private string _instructionId = "";
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    internal bool Fresh(long now) => !Terminal && !listener.IsCancellationRequested && now - LastContact is >= 0 and < 15000 && now - started is >= 0 and < 120000;
    internal bool Touch(long now)
    {
        if (!Fresh(now)) return false;
        LastContact = now;
        return true;
    }
    internal void Update(string phase, int? steps = null)
    {
        if (Terminal || Phase == "stopping" && phase != "stopping") return;
        if (Phase == phase && (!steps.HasValue || Steps == steps)) return;
        Phase = phase;
        if (phase == "paused" && _instruction == "sending") _instruction = "unknown";
        if (steps.HasValue) Steps = Math.Max(Steps, steps.Value);
        _cursor++;
    }
    internal bool Queue(SkyRunControl control, string id, string text)
    {
        if (Terminal || Phase != "running" || _used.Count >= 8 || _used.Contains(id) || id == request ||
            _instruction is "queued" or "sending" || !control.Enqueue(id, text)) return false;
        _used.Add(id);
        _instructionId = id;
        Instruction(id, "queued");
        return true;
    }
    internal void Instruction(string id, string status)
    {
        if (Terminal || id != _instructionId) return;
        _instruction = status;
        _cursor++;
    }
    internal void Finish(string phase, long now)
    {
        if (Terminal) return;
        Terminal = true;
        FinishedAt = now;
        if (_instruction is "queued" or "sending") _instruction = "unknown";
        Phase = phase;
        _cursor++;
    }
    internal object Snapshot() => new { operation = Id, cursor = _cursor, phase = Phase, terminal = Terminal, steps = Steps,
        instruction = _instruction, instructionId = _instructionId, serviceConfirmed = false, effectVerified = false,
        evidence = Phase == "uncertain" ? "unknown" : Steps > 0 ? "released_and_new_frame" : "none",
        needsHuman = Terminal || Phase is "pending_local_preview" or "pending_confirmation" or "paused" };
}
