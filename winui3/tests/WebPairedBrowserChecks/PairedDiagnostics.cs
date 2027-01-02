using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Yomori.Lan;

// Test-only inspection. The production types expose no diagnostic hook for the send queue,
// so this reports only booleans, counts and elapsed milliseconds. It never serializes an
// address, SDP, cookie, token or frame payload.
internal readonly record struct PairedRegistrationEvidence(
    bool Available,
    bool ConnectionAlive,
    bool LeaseStreaming,
    bool LeaseHasSequence,
    bool ConnectionHasTimestamp,
    bool LeaseHasAcknowledged,
    bool ConnectionHasAcknowledged,
    bool LeaseFrameFresh,
    int LeaseSentCount,
    int ConnectionSentCount)
{
    internal static PairedRegistrationEvidence Read(WebObservationSession session, long sequence, uint timestamp)
    {
        try
        {
            var sessionType = session.GetType();
            var active = Field(sessionType, session, "_active");
            var lease = Field(sessionType, session, "_lease");
            var attempt = lease == null ? null : Field(lease.GetType(), lease, "_active");
            var leaseSent = attempt == null ? null : Field(attempt.GetType(), attempt, "Sent");
            var connectionSent = active == null ? null : Field(active.GetType(), active, "_sent");
            var leaseMatch = FindSequence(leaseSent, sequence, out var capturedAt);
            var connectionMatch = FindTimestamp(connectionSent, timestamp);
            var acknowledged = attempt == null ? null : Field(attempt.GetType(), attempt, "Acknowledged");
            var connectionAcknowledged = active == null ? null : Field(active.GetType(), active, "_acknowledged");
            var state = attempt == null ? null : Field(attempt.GetType(), attempt, "State");
            return new(
                Available: active != null && attempt != null,
                ConnectionAlive: active != null,
                LeaseStreaming: string.Equals(state?.ToString(), "Streaming", StringComparison.Ordinal),
                LeaseHasSequence: leaseMatch,
                ConnectionHasTimestamp: connectionMatch,
                LeaseHasAcknowledged: acknowledged != null,
                ConnectionHasAcknowledged: HasValue(connectionAcknowledged),
                LeaseFrameFresh: leaseMatch && capturedAt is { } at && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(1),
                LeaseSentCount: Count(leaseSent),
                ConnectionSentCount: Count(connectionSent));
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static object? Field(Type type, object instance, string name) =>
        type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(instance);

    private static int Count(object? value) => value is not IEnumerable items ? 0 : items.Cast<object?>().Count();

    private static bool FindSequence(object? value, long sequence, out long? capturedAt)
    {
        capturedAt = null;
        if (value is not IEnumerable items) return false;
        foreach (var item in items.Cast<object?>())
        {
            if (item == null) continue;
            var current = Property(item, "Sequence");
            if (current is not null && Convert.ToInt64(current) == sequence)
            {
                var capture = Property(item, "CapturedAt");
                if (capture is not null) capturedAt = Convert.ToInt64(capture);
                return true;
            }
        }
        return false;
    }

    private static bool FindTimestamp(object? value, uint timestamp)
    {
        if (value is not IEnumerable items) return false;
        foreach (var item in items.Cast<object?>())
        {
            if (item != null && Property(item, "Item1") is { } current && Convert.ToUInt32(current) == timestamp)
                return true;
        }
        return false;
    }

    private static object? Property(object value, string name) =>
        value.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value) ??
        value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value);

    private static bool HasValue(object? value) => value != null;
}
