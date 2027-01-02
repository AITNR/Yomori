namespace Yomori.Contracts;

// Ordinals describe the read-only archive only. They cannot identify a live run,
// select a channel for execution, or be used for notification activation.
public sealed record LegacyStatsRow(int Source, int Batch, int Ordinal, DateTime CompletedAt,
    string Task, string Status, long Seconds);
public sealed record LegacyStatsPage(long Count, long Seconds, LegacyStatsRow[] Rows,
    int Undated = 0, bool Loading = false);
