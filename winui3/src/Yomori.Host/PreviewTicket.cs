namespace Yomori.Host;

// The client sees one unpredictable ticket per approved frame. Never persist it or
// accept a numeric index that could be submitted before a previous frame completes.
internal static class PreviewTicket
{
    internal static bool Accept(bool approved, int remaining, Guid expected, Guid supplied) =>
        approved && remaining is >= 1 and <= 5 && supplied != Guid.Empty && supplied == expected;

    internal static (int Remaining, Guid Next) Consume(bool multiple, int remaining)
    {
        if (remaining is < 1 or > 5 || !multiple && remaining != 5) throw new InvalidOperationException();
        // Remaining is also used for the common delivered counter (5 - remaining).
        return (remaining - 1, multiple && remaining > 1 ? Guid.NewGuid() : Guid.Empty);
    }
}
