namespace Yomori.Domain.Skydive;

// A published frame is evidence of progress, not permission to control the foreground.
public static class ControlPolicy
{
    public static bool CanPreview(bool headerOwns, bool controlled, bool monitor, bool localConsole, bool desktopControl) =>
        (!localConsole || headerOwns && controlled) && (!desktopControl || headerOwns && localConsole && monitor);

    public static bool CanContinue(bool enabled, bool controlled, bool controlEnabled, bool manualLock, bool totalLock) =>
        enabled && !totalLock && (controlled ? controlEnabled : !manualLock);

    public static bool ExternalAllowed(bool enabled, bool control, bool external) => enabled && control && external;

    public static bool Evidence(bool sampled, long ticks, long floor) => !sampled && ticks > floor;

    public static bool PublishedEvidence(string? binding, bool stableObservation, bool sampled, long ticks, long floor) =>
        Evidence(sampled, ticks, floor) && (binding switch
        {
            null or "" or "desk3:change" or "desk3:wait" or "window-only" or "desk3:observed" => false,
            "monitor-only" => stableObservation,
            _ => !stableObservation
        });

    public static bool Released(bool reserved, bool uncertain, int held, long floor) =>
        reserved && !uncertain && held == 0 && floor > 0;

    // A partial delivery must be a success prefix, one interruption and only skipped rows thereafter.
    public static int MatchedPrefix(int[] costs, string[] states, int dispatched, int held, int reason, bool attempted)
    {
        if (costs.Length == 0 || costs.Length != states.Length) return -1;
        int completed = 0;
        long sent = 0;
        while (completed < costs.Length && states[completed] == "succeeded") sent += costs[completed++];
        if (sent != dispatched) return -1;
        if (completed == costs.Length) return reason == 0 && !attempted ? completed : -1;
        if (held != 0 || reason is < 1 or > 7 || states[completed] != "interrupted") return -1;
        for (int i = completed + 1; i < states.Length; ++i)
            if (states[i] != "skipped") return -1;
        return completed;
    }
}
