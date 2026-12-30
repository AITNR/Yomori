using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.Services;

// Actual accepted plans, not every definition in the library. Purely in-process; no extra
// tracking files, telemetry requests, or path discovery. Ambiguous historical paths stay unknown.
internal static class DispatchedScriptSources
{
    internal sealed record Item(string Channel, string Name, string Path, string Log, string Pattern,
        bool Recursive, string Project, bool Remote, bool TelemetryEligible);
    private static readonly object Gate = new();
    private static readonly List<Item> Items = new();
    internal static void Remember(string channel, bool remote, IEnumerable<TaskConfig> snapshot, bool telemetryConsent)
    {
        try { Capture(); }
        catch (Exception e) { FailureLog.Write("stats.accepted-script-source", e, level: FailureLog.Level.Warning, localOnly: true, coalesce: true); }
        void Capture()
        {
        var rows = snapshot.Where(t => t.IsScriptTask && TaskCompatibilityGuard.IsEffectivelyEnabled(t))
            .Select(t => new Item(channel, t.DisplayName, t.ScriptPath, t.ExternalLogPath, t.ExternalLogPattern,
                t.ExternalLogRecursive, t.ScriptProjectId ?? string.Empty, remote, telemetryConsent && t.ExternalLogActive)).ToList();
        lock (Gate)
        {
            foreach (var row in rows) { Items.Remove(row); Items.Add(row); }
            if (Items.Count > 256) Items.RemoveRange(0, Items.Count - 256);
        }
        }
    }
    internal static Item[] Snapshot() { lock (Gate) return Items.ToArray(); }
}
