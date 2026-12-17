using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Services;

/// <summary>
/// One sequential daily run. Never retain queue text, paths, remote identifiers or exception objects.
/// Flush outside the queue lock, including on cancellation and on a partially completed batch.
/// </summary>
internal sealed class TelemetryDiagnostics
{
    private readonly Dictionary<(string Stage, int? Code), int> _counts = new();
    private bool _queueInspected;

    internal string TraceId { get; } = Guid.NewGuid().ToString("N");

    internal void Count(string stage, int? code = null)
    {
        var key = (stage, code);
        _counts.TryGetValue(key, out var count);
        if (count < int.MaxValue) _counts[key] = count + 1;
    }

    internal void Flush()
    {
        foreach (var (key, count) in _counts)
            FailureLog.Write(key.Stage, correlation: TraceId, code: key.Code, level: FailureLog.Level.Warning,
                observations: count, localOnly: true);
        _counts.Clear();
    }

    // The same queue is read for batch creation, retries and acknowledged-row removal.
    // Only the initial scan contributes bad rows. Removal still keeps every unrecognised line.
    internal IEnumerable<(string Id, JsonObject Item)> ReadEvents(IEnumerable<string> lines)
    {
        var report = _queueInspected ? null : this;
        _queueInspected = true;
        foreach (var line in lines)
        {
            var item = ParseEvent(line, report);
            if (item?["event_id"]?.GetValue<string>() is { } id) yield return (id, item);
        }
    }

    internal static JsonObject? ParseEvent(string line, TelemetryDiagnostics? report = null)
    {
        try
        {
            var item = JsonNode.Parse(line) as JsonObject;
            if (item?["event_id"] is null) report?.Count("telemetry.queue.invalid-row");
            return item;
        }
        catch (JsonException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.telemetry-diagnostics.parse-event.77ad886c", handledRoute: true);
            report?.Count("telemetry.queue.invalid-json", error.HResult);
            return null;
        }
    }

    internal bool CheckEventReceipt(JsonElement root, int expected)
    {
        var accepted = root.GetProperty("accepted").GetInt32();
        var duplicate = root.GetProperty("duplicate").GetInt32();
        var rejected = root.GetProperty("rejected").GetInt32();
        var consumed = accepted + duplicate + rejected;
        if (consumed != expected)
        {
            FailureLog.Write("telemetry.daily.events-mismatch", correlation: TraceId, code: consumed,
                level: FailureLog.Level.Warning, observations: expected, localOnly: true);
            return false;
        }
        // Existing protocol: a rejected row with a complete receipt has been consumed.
        if (rejected > 0)
            FailureLog.Write("telemetry.daily.events-rejected", correlation: TraceId, level: FailureLog.Level.Warning,
                observations: rejected, localOnly: true);
        return true;
    }

    internal bool CheckAttachmentReceipt(JsonElement root, string id, long bytes, string sha256)
    {
        if (root.GetProperty("report_id").GetString() == id && root.GetProperty("bytes").GetInt64() == bytes &&
            root.GetProperty("sha256").GetString() == sha256) return true;
        Count("telemetry.daily.attachment-mismatch");
        return false;
    }
}
