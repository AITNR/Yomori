using System.Text.Json;

namespace Yomori.Host;

// Only the original viewer can approve this immutable order. Each accepted step
// consumes a distinct capability. Neither the order nor capabilities go to disk.
internal sealed record NavigationSequence(string Order, int Delivered, Guid Ticket)
{
    internal static string Parse(JsonElement keys)
    {
        if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is < 2 or > 5) throw new ArgumentException();
        var directions = new List<string>();
        foreach (var element in keys.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not ("up" or "down" or "left" or "right"))
                throw new ArgumentException();
            directions.Add(element.GetString()!);
        }
        return string.Join(',', directions);
    }

    internal int Count => Order.Count(c => c == ',') + 1;
    internal NavigationSequence Resume() => this with { Ticket = Guid.NewGuid() };
    internal string? Resolve(Guid ticket) => ticket != Guid.Empty && ticket == Ticket && Delivered < Count
        ? Order.Split(',')[Delivered] : null;
    internal NavigationSequence? Advance(string delivery, bool released, bool current) =>
        current && released && delivery == "delivered" && Delivered + 1 < Count
            ? new(Order, Delivered + 1, Guid.NewGuid()) : null;
}
