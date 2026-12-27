using System.Text.Json;

namespace Yomori.Services;

internal sealed record InputReport(string[] Statuses, int Dispatched, int Held, long Ticks, long? FirstUs, long ElapsedUs);

// No authority comes from a model message. One anonymous owner token per authenticated connection.
internal sealed class UnifiedInputSession(AgentSessionServer server, string generation, int epoch,
    string scope, string reference, CancellationToken lifetime)
{
    internal const string Capability = "unified_input_v1";
    internal const string ReceiptCapability = "sky-receipt-v1";
    private readonly bool _supervised = scope is "sky" or "sky-desktop";
    internal int ZeroReason { get; private set; }
    internal string? LastRequest { get; private set; }
    internal static int ParseZero(McpReplyFrame reply, string id, int serial)
    {
        if (serial < 1 || !reply.Ok || reply.Error != "" || reply.Id != id || reply.DeliveryUncertain ||
            reply.WindowBinding != null || reply.FrameSeq != 0 || reply.Width != 0 || reply.Height != 0 ||
            reply.SourceWidth != 0 || reply.SourceHeight != 0 || reply.FrameTimingUs != null) return 0;
        var prefix = FormattableString.Invariant($"sky_zero_v1:{serial}:");
        return reply.Data is { } data && data.Length == prefix.Length + 1 && data.StartsWith(prefix, StringComparison.Ordinal) &&
            data[^1] is >= '1' and <= '9' ? data[^1] - '0' : 0;
    }
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private Task? _pulse;
    private int _serial, _ending;
    private bool _requested;
    internal bool Current => !_stop.IsCancellationRequested && server.CaptureEpoch(generation) == epoch;
    private Task<McpReplyFrame> Send(McpCallFrame frame, int timeout, CancellationToken ct, AgentWriteProgress? progress = null) =>
        server.CallMcpAsync(generation, frame, TimeSpan.FromSeconds(timeout), ct, () => Current && !ct.IsCancellationRequested, progress);
    internal async Task<bool> OpenAsync()
    {
        var cap = await Send(new() { Op = "window_input_capabilities", Text = Capability }, 3, _stop.Token).ConfigureAwait(false);
        if (!cap.Ok || cap.DeliveryUncertain || cap.Data != Capability || !Current) return false;
        _requested = true;
        var reply = await Send(new() { Op = "input_open_v1", Key = _owner, Button = _supervised ? scope + "-r1" : scope, Text = reference }, 3, _stop.Token).ConfigureAwait(false);
        if (!reply.Ok && !reply.DeliveryUncertain) _requested = false;
        if (!reply.Ok || reply.DeliveryUncertain || reply.Data != Capability || !Current) return false;
        _pulse = RenewAsync();
        return true;
    }
    private async Task RenewAsync()
    {
        var ct = _stop.Token;
        while (Current)
        {
            await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!Current) return;
            var r = await Send(new() { Op = "input_pulse_v1", Key = _owner }, 2, ct).ConfigureAwait(false);
            if (!r.Ok || r.DeliveryUncertain || r.Data != "renewed") { _stop.Cancel(); return; }
        }
    }
    internal async Task<(InputReport? Report, string Error)> ExecuteAsync(string commands, int count, string binding = "",
        int width = 0, int height = 0, int sourceWidth = 0, int sourceHeight = 0, bool relative = false, int remaining = 0, int remainingMs = 16000, AgentWriteProgress? progress = null)
    {
        ZeroReason = 0;
        LastRequest = null;
        if (!Current || _pulse == null) return (null, "INPUT_RETIRED");
        int serial = Interlocked.Increment(ref _serial);
        var call = new McpCallFrame { Op = "input_batch_v1", Id = Guid.NewGuid().ToString("N")[..12], Key = _owner,
            Button = binding, Delta = serial, Text = commands, Width = width, Height = height, EndX = sourceWidth,
            EndY = sourceHeight, X = relative ? 1 : 0, Y = remaining, HoldMs = Math.Min(16000, remainingMs) };
        LastRequest = call.Id;
        long started = Environment.TickCount64;
        var reply = await Send(call, 20, _stop.Token, progress).ConfigureAwait(false);
        if (_supervised)
        {
            if (progress?.Started != true) return (null, "INPUT_NOT_SENT");
            if (!progress.Flushed || !Current || reply.DeliveryUncertain || reply.Id != call.Id) return (null, "INPUT_UNKNOWN");
            if (reply.Data?.StartsWith("sky_zero_v1:", StringComparison.Ordinal) == true)
            {
                ZeroReason = ParseZero(reply, call.Id, serial);
                FailureLog.Write("sky.input-preflight", correlation: call.Id, code: ZeroReason,
                    level: FailureLog.Level.Info, elapsedMs: Environment.TickCount64 - started, localOnly: true);
                return (null, ZeroReason == 0 ? "INPUT_UNKNOWN" : "INPUT_NOT_DISPATCHED");
            }
        }
        if (!Current || reply.DeliveryUncertain) return (null, "INPUT_UNKNOWN");
        if (!reply.Ok) return (null, reply.Error switch
        {
            "INPUT_POLICY" or "INPUT_KEYS" or "INPUT_POSITION" or "INPUT_CURSOR" or "INPUT_RELEASE_REQUIRED" or "INPUT_DURATION" or
            "INPUT_DUPLICATE_DOWN" or "INPUT_RELATIVE" or "INPUT_WHEEL" or "INPUT_SHAPE" or "INPUT_PATH" or "INPUT_MODE" or
            "INPUT_SCHEMA_CHANGED" or "INPUT_TARGET" or "INPUT_RETIRED" => reply.Error,
            _ => "INPUT_UNKNOWN"
        });
        try { return ParseReport(reply.Data, serial, count); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            FailureLog.Write("sky.input-report-invalid", correlation: call.Id, code: 1, level: FailureLog.Level.Warning, localOnly: true);
            return (null, "INPUT_UNKNOWN");
        }
    }
    private static (InputReport? Report, string Error) ParseReport(string data, int serial, int count)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count())
            return (null, "INPUT_UNKNOWN");
        var rows = root.GetProperty("statuses").EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
        int sent = root.GetProperty("dispatched").GetInt32(), held = root.GetProperty("held").GetInt32();
        long ticks = root.GetProperty("ticks").GetInt64();
        if (root.GetProperty("serial").GetInt32() != serial || rows.Length != count || rows.Any(x => x is not ("succeeded" or "interrupted" or "failed" or "skipped")) ||
            sent < 0 || sent > count * 5 || held is < 0 or > 8 || ticks <= 0) return (null, "INPUT_UNKNOWN");
        return (new(rows, sent, held, ticks, root.GetProperty("first_us").ValueKind == JsonValueKind.Number ? root.GetProperty("first_us").GetInt64() : null,
            root.GetProperty("elapsed_us").GetInt64()), "");
    }
    internal static async Task<bool> VerifyIdleAsync(AgentSessionServer server, string generation, int epoch)
    {
        var probe = await server.CallMcpAsync(generation, new McpCallFrame { Op = "input_idle_v1" },
            TimeSpan.FromSeconds(2), CancellationToken.None, () => server.CaptureEpoch(generation) == epoch).ConfigureAwait(false);
        return probe.Ok && !probe.DeliveryUncertain && probe.Data == "idle" && server.CaptureEpoch(generation) == epoch;
    }
    internal async Task<bool> EndAsync()
    {
        if (Interlocked.Exchange(ref _ending, 1) != 0) return false;
        _stop.Cancel();
        try
        {
            if (!_requested) return true;
            var reply = await server.CallMcpAsync(generation, new McpCallFrame { Op = "input_end_v1", Key = _owner },
                TimeSpan.FromSeconds(3), CancellationToken.None, () => server.IsCurrentGeneration(generation)).ConfigureAwait(false);
            if (reply.Ok && !reply.DeliveryUncertain && reply.Data == "released") return true;
            return await VerifyIdleAsync(server, generation, epoch).ConfigureAwait(false);
        }
        finally { if (_pulse != null) await _pulse.ConfigureAwait(false); _stop.Dispose(); }
    }
}
