using System.Text.Json;

namespace Yomori.Services;

// The detector starts only after binding the agent attempt. The source clock is the
// same Windows boot clock in both processes. No pixels or agent tickets are persisted.
internal sealed record WorkspaceStallEvidence(Guid Observation, Guid Task, long Source, long Duration, int Stable)
{
    internal bool Valid(Guid observation, Guid task, long boundAt, int seconds, long now) =>
        observation != Guid.Empty && task != Guid.Empty && Observation == observation && Task == task &&
        seconds is >= 60 and <= 3600 && Stable is >= 12 and <= 16 && Duration >= seconds * 1000L &&
        boundAt > 0 && Source > boundAt && Duration <= Source - boundAt &&
        now >= Source && now - Source <= PreviewStallDetector.MaxSourceLagMs;
}

internal sealed class WorkspaceStall(string command, int index, int total, int seconds, Guid observation)
{
    private int _busy, _sent;
    internal bool Sent => Volatile.Read(ref _sent) != 0;
    internal sealed record Binding(string Attempt, long BoundAt, Guid Token);
    internal Binding? Bind(McpReplyFrame reply, long now)
    {
        var attempt = Read(reply, null);
        return attempt == null ? null : new(attempt, now, Guid.NewGuid());
    }
    private string? Read(McpReplyFrame reply, string? expected)
    {
        if (!reply.Ok || reply.DeliveryUncertain || reply.Error != "" || string.IsNullOrEmpty(reply.Data)) return null;
        try
        {
            using var doc = JsonDocument.Parse(reply.Data);
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object || data.GetProperty("id").GetString() != command ||
                data.GetProperty("index").GetInt32() != index || data.GetProperty("total").GetInt32() != total ||
                data.GetProperty("state").GetString() != "ready" || data.GetProperty("requestId").GetString() != "" ||
                data.GetProperty("attemptId").GetString() is not { Length: 32 } attempt) return null;
            if (expected == null) return attempt;
            return attempt == expected && data.GetProperty("ticket").GetString() is { Length: 32 } ticket ? ticket : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return null; }
    }
    internal async Task<string> ConfirmAsync(Binding binding, WorkspaceStallEvidence evidence, Func<long> clock,
        Func<bool> current, Func<Task<McpReplyFrame>> confirm, Func<TaskStallFailFrame, Func<bool>, Task<string>> send)
    {
        bool Valid() => evidence.Valid(observation, binding.Token, binding.BoundAt, seconds, clock()) && current();
        if (Sent || !Valid() || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return "not_sent";
        try
        {
            if (Sent || !Valid()) return "not_sent";
            var ticket = Read(await confirm().ConfigureAwait(false), binding.Attempt);
            if (ticket == null) return "invalid_attempt";
            if (!Valid() || Interlocked.Exchange(ref _sent, 1) != 0) return "not_sent";
            // A lost response must never cause a second delivery for this queue item.
            return await send(new TaskStallFailFrame { Id = command, Index = index, AttemptId = binding.Attempt,
                RequestId = Guid.NewGuid().ToString("N"), Ticket = ticket, ObservedMs = evidence.Duration,
                StableTiles = evidence.Stable }, Valid).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
