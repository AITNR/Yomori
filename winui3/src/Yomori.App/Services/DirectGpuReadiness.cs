using System.Text.Json;

namespace Yomori.Services;

// One instance per presentation binding. DirectGpuBridge serializes transitions under its gate.
internal sealed class DirectGpuReadiness(
    AgentSessionServer server, string generation, string target, long rendererLuid, long started)
{
    internal enum StatusIssue
    {
        None = 0,
        EmptyResponse = 1,
        MalformedJson = 2,
        InvalidShape = 3,
        StaleTarget = 4,
        MissingAdapter = 5,
        AdapterMismatch = 6,
        DeadlineExpired = 7,
    }

    private readonly long _deadline = started + 25_000;
    private bool _inFlight;
    private volatile bool _cancelled;
    private long _next = started + 800;
    private long _luid;
    public int Attempts { get; private set; }
    public AgentSessionServer Server => server;
    public bool IsCurrentGeneration => server.IsCurrentGeneration(generation);
    public bool Current => !_cancelled && IsCurrentGeneration;
    public long AdapterLuid => Current ? _luid : 0;

    public void Cancel() => _cancelled = true;

    public bool TryBegin(long now, bool producerReady)
    {
        // Keep the initial diagnostic even if WGC is still settling. Subsequent
        // checks only run once the producer has actually activated GPU sharing.
        if (_luid != 0 || _inFlight || now < _next || now >= _deadline ||
            (Attempts != 0 && !producerReady) || !Current) return false;
        _inFlight = true;
        Attempts++;
        return true;
    }

    public string? Complete(long now, string? data)
        => Complete(now, data, out _, out _);

    internal string? Complete(long now, string? data, out StatusIssue issue, out Exception? parseError)
    {
        issue = StatusIssue.None;
        parseError = null;
        if (!_inFlight || !Current) return null;
        _inFlight = false;
        _next = now + 300;
        if (now >= _deadline)
        {
            issue = StatusIssue.DeadlineExpired;
            return null;
        }
        if (string.IsNullOrEmpty(data))
        {
            issue = StatusIssue.EmptyResponse;
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                issue = StatusIssue.InvalidShape;
                return null;
            }
            root.TryGetProperty("active", out var active);
            if (!root.TryGetProperty("sharedTexture", out var texture) || texture.ValueKind != JsonValueKind.String)
            {
                // An absent publisher reports only active=false while handoff is in progress.
                if (active.ValueKind != JsonValueKind.False || texture.ValueKind != JsonValueKind.Undefined)
                    issue = StatusIssue.InvalidShape;
                return null;
            }
            if (texture.GetString() != target)
            {
                issue = StatusIssue.StaleTarget;
                return null;
            }
            if (!root.TryGetProperty("fatal", out var fatal) || fatal.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                issue = StatusIssue.InvalidShape;
                return null;
            }
            if (fatal.ValueKind == JsonValueKind.True)
            {
                var reason = root.TryGetProperty("lastError", out var err) && err.ValueKind == JsonValueKind.String
                    ? err.GetString() : null;
                Cancel();
                return string.IsNullOrWhiteSpace(reason) ? "副会话显存代理报告致命错误" : reason;
            }
            if (active.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !root.TryGetProperty("gpuShared", out var shared) || shared.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                issue = StatusIssue.InvalidShape;
                return null;
            }
            if (active.ValueKind == JsonValueKind.False || shared.ValueKind == JsonValueKind.False) return null;
            if (!root.TryGetProperty("adapterLuid", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var luid) || luid == 0)
            {
                issue = StatusIssue.MissingAdapter;
                return null;
            }
            if (luid != rendererLuid)
            {
                issue = StatusIssue.AdapterMismatch;
                Cancel();
                return "显存代理与直呈渲染器的显卡不一致";
            }
            _luid = luid;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            issue = StatusIssue.MalformedJson;
            parseError = error;
        }
        return null;
    }
}
