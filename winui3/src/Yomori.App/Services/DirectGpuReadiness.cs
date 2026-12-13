using System.Text.Json;

namespace Yomori.Services;

// One instance per presentation binding. DirectGpuBridge serializes transitions under its gate.
internal sealed class DirectGpuReadiness(
    AgentSessionServer server, string generation, string target, long rendererLuid, long started)
{
    private readonly long _deadline = started + 25_000;
    private bool _inFlight;
    private volatile bool _cancelled;
    private long _next = started + 800;
    private long _luid;
    public int Attempts { get; private set; }
    public AgentSessionServer Server => server;
    public bool Current => !_cancelled && server.IsCurrentGeneration(generation);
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
    {
        if (!_inFlight || !Current) return null;
        _inFlight = false;
        _next = now + 300;
        if (now >= _deadline || string.IsNullOrEmpty(data)) return null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sharedTexture", out var texture) || texture.ValueKind != JsonValueKind.String ||
                texture.GetString() != target) return null;
            if (!root.TryGetProperty("fatal", out var fatal)) return null;
            if (fatal.ValueKind == JsonValueKind.True)
            {
                Cancel();
                return root.TryGetProperty("lastError", out var err) && err.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(err.GetString()) ? err.GetString() : "副会话显存代理报告致命错误";
            }
            if (fatal.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("gpuShared", out var shared) || shared.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("adapterLuid", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var luid) || luid == 0) return null;
            if (luid != rendererLuid)
            {
                Cancel();
                return "显存代理与直呈渲染器的显卡不一致";
            }
            _luid = luid;
        }
        catch (JsonException) { /* An incomplete diagnostic cannot authorize capture. */ }
        return null;
    }
}
