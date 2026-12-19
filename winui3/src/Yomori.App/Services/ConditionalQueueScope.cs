using System.Text.Json;

namespace Yomori.Services;

internal static class ConditionalQueueScope
{
    internal static bool IsValid(string? requested, IEnumerable<string> configured)
        => requested is null || (ConditionalQueueJournal.Token(requested)
            && configured.Where(id => string.Equals(id, requested, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray() is [var single] && Includes(requested, single));

    internal static bool Includes(string? requested, string? channel)
        => requested is null || string.Equals(requested, channel, StringComparison.Ordinal);

    internal static bool ValidSelection(string[] ids) => ids.Length is >= 1 and <= 128
        && ids.All(ConditionalQueueJournal.Token) && ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Length;

    internal static bool ValidGroup(string?[] ids) => ids.Length == ConditionalQueueJournal.GroupChannels
        && ids.All(ConditionalQueueJournal.Token) && ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Length;

    internal static bool DistinctLiveSessions(int?[] sessions) => sessions.Length == ConditionalQueueJournal.GroupChannels
        && sessions.All(id => id is > 0) && sessions.Distinct().Count() == sessions.Length;

    internal static bool SupportsTaskKind(bool script, bool finish) => script || finish;

    // Explicit null is different from a missing field in the conditional queue wire contract.
    internal static JsonElement WireValue(object value) => JsonSerializer.SerializeToElement(value);
}
