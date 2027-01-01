using Yomori.Domain.Skydive;
using System.Text.Json;

namespace Yomori.Services;

internal sealed record InputReport(string[] Statuses, int Dispatched, int Held, long Ticks, long? FirstUs, long ElapsedUs,
    int Reason, bool Attempted, bool Handoff = false)
{
    internal int MatchedPrefix(int[] costs) =>
        Yomori.Domain.Skydive.ControlPolicy.MatchedPrefix(costs, Statuses, Dispatched, Held, Reason, Attempted);
}

// No authority comes from a model message. One anonymous owner token per authenticated connection.
internal sealed class UnifiedInputSession(AgentSessionServer server, string generation, int epoch,
    string scope, string reference, CancellationToken lifetime)
{
    internal const string Capability = "unified_input_v1";
    internal const string ReceiptCapability = "sky-receipt-v2";
    internal const string ShellCapability = "sky-shell-v3";
    internal bool LocalConsole { get; init; }
    internal bool StrictWindowReceipts { get; init; }
    private bool ValidEnvelope(McpReplyFrame reply) => !StrictWindowReceipts ||
        reply.Error == "" && reply.Data != null && reply.WindowBinding == null && reply.FrameSeq == 0 &&
        reply.Width == 0 && reply.Height == 0 && reply.SourceWidth == 0 && reply.SourceHeight == 0 && reply.FrameTimingUs == null;
    private readonly bool _supervised = scope is "sky" or "sky-desktop" or "sky-monitor";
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
    private sealed record ActiveBatch(int Serial, Func<bool>? Allowed);
    private ActiveBatch? _activeBatch;
    internal int Serial => Volatile.Read(ref _serial);
    private bool _requested;
    internal bool Current => !_stop.IsCancellationRequested && server.CaptureEpoch(generation) == epoch;
    private Task<McpReplyFrame> Send(McpCallFrame frame, int timeout, CancellationToken ct, AgentWriteProgress? progress = null, Func<bool>? stillAllowed = null) =>
        server.CallMcpAsync(generation, frame, timeout < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(timeout), ct, () => Current && !ct.IsCancellationRequested && (stillAllowed?.Invoke() ?? true), progress);
    internal const string McpEvidence = "mcp-receipt-v1";
    internal bool Evidence { get; init; }
    internal string? Handoff { get; init; }
    internal bool ReleaseRequested => _requested;
    internal string? Rejection { get; private set; }
    internal string OpenError { get; private set; } = "INPUT_CAPABILITY_UNAVAILABLE";
    internal static string? McpRejection(McpReplyFrame reply, string id, int serial)
    {
        if (serial < 1 || !reply.Ok || reply.Error != "" || reply.Id != id || reply.DeliveryUncertain ||
            reply.WindowBinding != null || reply.FrameSeq != 0 || reply.Width != 0 || reply.Height != 0 ||
            reply.SourceWidth != 0 || reply.SourceHeight != 0 || reply.FrameTimingUs != null || reply.CapturedAtMs < 0) return null;
        string prefix = FormattableString.Invariant($"mcp_zero_v1:{serial}:");
        if (reply.Data?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var reason = reply.Data[prefix.Length..];
        return reason is "reference_expired" or "foreground" or "window_changed" or "target_validation" or "retired" or "busy" or
            "INPUT_POLICY" or "INPUT_KEYS" or "INPUT_POSITION" or "INPUT_CURSOR" or "INPUT_RELEASE_REQUIRED" or "INPUT_DURATION" or
            "INPUT_DUPLICATE_DOWN" or "INPUT_RELATIVE" or "INPUT_WHEEL" or "INPUT_SHAPE" or "INPUT_PATH" or "INPUT_MODE" or
            "INPUT_SCHEMA_CHANGED" ? reason : null;
    }
    internal async Task<bool> OpenAsync()
    {
        var probe = Evidence ? McpEvidence : Capability;
        var cap = await Send(new() { Op = "window_input_capabilities", Text = probe }, 3, _stop.Token).ConfigureAwait(false);
        if (!cap.Ok || cap.DeliveryUncertain || !ValidEnvelope(cap) || !Current) return false;
        if (cap.Data != probe) { OpenError = "INPUT_UPDATE_AGENT"; return false; }
        OpenError = "INPUT_OPEN_UNCONFIRMED";
        _requested = true;
        if (Handoff != null && (scope != "window" || !Evidence)) { _requested = false; return false; }
        var reply = await Send(new() { Op = Handoff == null ? "input_open_v1" : "handoff_input_v1", Key = _owner,
            Button = scope == "sky-monitor" ? (LocalConsole ? "sky-monitor-r5" : "sky-monitor-r4") : LocalConsole && scope == "sky" ? "sky-r3" : _supervised ? scope + "-r2" : scope,
            Text = Handoff == null ? reference : Handoff + ":" + reference }, 3, _stop.Token).ConfigureAwait(false);
        if (!reply.Ok && !reply.DeliveryUncertain)
        {
            _requested = false;
            if (reply.Error == "INPUT_BUSY") OpenError = "INPUT_BUSY";
        }
        if (!reply.Ok || reply.DeliveryUncertain || !ValidEnvelope(reply) || reply.Data != Capability || !Current) return false;
        _pulse = RenewAsync();
        return true;
    }
    private async Task RenewAsync()
    {
        var ct = _stop.Token;
        int observed = 0, idle = 0;
        while (Current)
        {
            await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!Current) return;
            var batch = Volatile.Read(ref _activeBatch);
            int serial = batch?.Serial ?? 0;
            if (observed != serial) { observed = serial; idle = 0; }
            var r = await Send(new() { Op = "input_pulse_v1", Key = _owner, Delta = serial,
                Button = batch?.Allowed?.Invoke() == false ? "cut" : "" }, 2, ct).ConfigureAwait(false);
            bool working = serial > 0 && r.Data == "working";
            if (!r.Ok || r.DeliveryUncertain || (!working && r.Data != "renewed")) { _stop.Cancel(); return; }
            // An alive connection without a running worker cannot mask a lost final receipt.
            if (working || batch == null || !ReferenceEquals(batch, Volatile.Read(ref _activeBatch))) idle = 0;
            else if (++idle >= 5) { _stop.Cancel(); return; }
        }
    }
    internal async Task<(InputReport? Report, string Error)> ExecuteAsync(string commands, int count, string binding = "",
        int width = 0, int height = 0, int sourceWidth = 0, int sourceHeight = 0, bool relative = false, int remaining = 0, int remainingMs = 16000, AgentWriteProgress? progress = null, Func<bool>? voiceCurrent = null)
    {
        ZeroReason = 0;
        LastRequest = null;
        if (!Current || _pulse == null) return (null, "INPUT_RETIRED");
        int serial = Interlocked.Increment(ref _serial);
        var call = new McpCallFrame { Op = "input_batch_v1", Id = Guid.NewGuid().ToString("N")[..12], Key = _owner,
            Button = Evidence ? McpEvidence : binding, Delta = serial, Text = commands, Width = width, Height = height, EndX = sourceWidth,
            EndY = sourceHeight, X = relative ? 1 : 0, Y = remaining, HoldMs = LocalConsole ? int.MaxValue : Math.Min(16000, remainingMs) };
        LastRequest = call.Id;
        long started = Environment.TickCount64;
        McpReplyFrame reply;
        if (LocalConsole) Volatile.Write(ref _activeBatch, new ActiveBatch(serial, voiceCurrent));
        try { reply = await Send(call, LocalConsole ? -1 : 20, _stop.Token, progress, voiceCurrent).ConfigureAwait(false); }
        finally { if (LocalConsole) Volatile.Write(ref _activeBatch, null); }
        if (Evidence)
        {
            Rejection = null;
            if (!Current || reply.DeliveryUncertain || reply.Id != call.Id || progress?.Flushed != true) return (null, "INPUT_UNKNOWN");
            if (reply.Data?.StartsWith("mcp_zero_v1:", StringComparison.Ordinal) == true)
            {
                Rejection = McpRejection(reply, call.Id, serial);
                return (null, Rejection switch { null => "INPUT_UNKNOWN", "busy" => "INPUT_BUSY", "retired" => "INPUT_RETIRED",
                    string code when code.StartsWith("INPUT_", StringComparison.Ordinal) => code, _ => "INPUT_TARGET" });
            }
            if (!reply.Ok || !string.IsNullOrEmpty(reply.Error)) return (null, "INPUT_UNKNOWN");
        }
        if (_supervised)
        {
            if (progress?.Started != true)
            {
                // Only a definitely unwritten request leaves the agent serial unconsumed.
                if (progress != null && voiceCurrent != null && !voiceCurrent() && Current && !reply.DeliveryUncertain &&
                    Interlocked.CompareExchange(ref _serial, serial - 1, serial) == serial) return (null, "VOICE_RETIRED");
                return (null, "INPUT_NOT_SENT");
            }
            if (!progress.Flushed || !Current || reply.DeliveryUncertain || reply.Id != call.Id || !ValidEnvelope(reply)) return (null, "INPUT_UNKNOWN");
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
        if (reply.Data == null) return (null, "INPUT_UNKNOWN");
        try { return ParseReport(reply.Data, serial, count); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            FailureLog.Write("sky.input-report-invalid", correlation: call.Id, code: 1, level: FailureLog.Level.Warning, localOnly: true);
            return (null, "INPUT_UNKNOWN");
        }
    }
    private (InputReport? Report, string Error) ParseReport(string data, int serial, int count)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count())
            return (null, "INPUT_UNKNOWN");
        var rows = root.GetProperty("statuses").EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
        int sent = root.GetProperty("dispatched").GetInt32(), held = root.GetProperty("held").GetInt32();
        long ticks = root.GetProperty("ticks").GetInt64();
        if (root.GetProperty("serial").GetInt32() != serial || rows.Length != count || rows.Any(x => x is not ("succeeded" or "interrupted" or "failed" or "skipped")) ||
            sent < 0 || held < 0 || (!LocalConsole && (sent > count * 5 || held > 8)) || ticks <= 0) return (null, "INPUT_UNKNOWN");
        int reason = _supervised || Evidence ? root.GetProperty("reason").GetInt32() : 0;
        bool attempted = (_supervised || Evidence) && root.GetProperty("attempted").GetBoolean();
        var first = root.GetProperty("first_us");
        long? firstUs = first.ValueKind == JsonValueKind.Number ? first.GetInt64() : null;
        long elapsed = root.GetProperty("elapsed_us").GetInt64();
        // Only an explicit null can prove no event reached dispatch. A malformed
        // timestamp must never be treated as evidence for removing a pending marker.
        if (_supervised && (root.EnumerateObject().Count() != (scope == "sky-monitor" ? 10 : 9) || reason is < 0 or > 7 ||
            reason == 7 && (!LocalConsole || !attempted || held != 0) ||
            first.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number) || elapsed < 0 ||
            firstUs is < 0 || firstUs > elapsed || (sent > 0 || attempted) && firstUs == null ||
            reason == 5 && !attempted)) return (null, "INPUT_UNKNOWN");
        if (Evidence)
        {
            int failed = Array.FindIndex(rows, x => x != "succeeded");
            if (root.EnumerateObject().Count() != 9 || held != 0 || reason is < 0 or > 8 ||
                first.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number) || elapsed < 0 || firstUs is < 0 ||
                firstUs > elapsed || attempted && firstUs == null || reason is 5 or 7 && !attempted ||
                (failed < 0) != (reason == 0) || reason == 0 && attempted ||
                failed >= 0 && (rows[failed] != "interrupted" || rows.Skip(failed + 1).Any(x => x != "skipped")))
                return (null, "INPUT_UNKNOWN");
        }
        bool handoff = scope == "sky-monitor" && root.GetProperty("handoff").GetBoolean();
        if (handoff && (held != 0 || attempted || reason != 0 || sent is < 1 or > 2 || rows is not ["succeeded"]))
            return (null, "INPUT_UNKNOWN");
        return (new(rows, sent, held, ticks, firstUs, elapsed, reason, attempted, handoff), "");
    }
    // One reviewed navigation request owns one session, even if the peer loses the reply.
    private int _navigationUsed;
    internal static bool NavigationKey(string? key) => key is "up" or "down" or "left" or "right";
    internal async Task<string> NavigateOnceAsync(string key, string binding, int width, int height, Func<bool> current)
    {
        bool click = ReviewedPointer.TryRead(key, out var point) && point.Width == width && point.Height == height;
        if (scope != "sky" || LocalConsole || Evidence || (!ReviewedKey.Allowed(key) && !click) || binding.Length != 32 ||
            !DirectFrameLayout.SupportsSize(width, height) || Interlocked.Exchange(ref _navigationUsed, 1) != 0)
            return "rejected";
        int columns = Math.Clamp(width, 64, 1280), rows = Math.Clamp(height, 64, 1280);
        if (click)
        {
            if (!point.TryGrid(out var grid)) return "rejected";
            (columns, rows) = (grid.Width, grid.Height);
        }
        var progress = new AgentWriteProgress(() => { });
        try
        {
            if (!current() || !await OpenAsync().ConfigureAwait(false) || !current()) return "rejected";
            var payload = click
                ? point.Payload()
                : JsonSerializer.Serialize(new[] { new { type = "key", keys = key.Split('+'), ms = 40 } });
            var result = await ExecuteAsync(payload,
                1, binding, columns, rows, width, height, remaining: 1, progress: progress, voiceCurrent: current).ConfigureAwait(false);
            if (progress.Flushed && result.Report is { Held: 0 } report && report.MatchedPrefix([1]) == 1)
                return "delivered";
            return progress.Started && ZeroReason == 0 ? "unknown" : "rejected";
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.navigation-write", code: error.HResult, localOnly: true);
            return progress.Started ? "unknown" : "rejected";
        }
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
            if (reply.Ok && !reply.DeliveryUncertain && ValidEnvelope(reply) && reply.Data == "released") return true;
            if (StrictWindowReceipts) return false;
            return await VerifyIdleAsync(server, generation, epoch).ConfigureAwait(false);
        }
        finally { if (_pulse != null) await _pulse.ConfigureAwait(false); _stop.Dispose(); }
    }
}
