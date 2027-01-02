namespace Yomori.Contracts;

// Only the paired local settings UI can request these details. The client returns indices,
// never paths or a replacement plan. A mixed slot is admitted as one atomic unit.
public sealed record PlanQueueChoice(string Channel, string Label, string[] Tasks, int[] Programs);
public sealed record PlanChoice(string Scope, string Slot, string Time, PlanQueueChoice[] Queues);
public sealed record PlanApprovalOffer(Guid Ticket, PlanChoice[] Plans, ProgramApproval[] Programs, int Unavailable);
public sealed record PlanApprovalStatus(bool Saved, bool Active, string Message, PlanChoice[] Plans, ProgramApproval[] Programs);
public sealed record PlanApprovalSelection(int[] Plans, string[] Channels, int[] Programs)
{
    public bool Matches(PlanApprovalOffer offer)
    {
        if (Plans is not { Length: > 0 } || Channels is not { Length: > 0 } || Programs is not { Length: > 0 } ||
            Plans.Length > offer.Plans.Length || Programs.Length > offer.Programs.Length || Channels.Length > 33 ||
            Plans.Distinct().Count() != Plans.Length || Programs.Distinct().Count() != Programs.Length ||
            Channels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Channels.Length ||
            Plans.Any(i => i < 0 || i >= offer.Plans.Length) || Programs.Any(i => i < 0 || i >= offer.Programs.Length)) return false;
        var queues = Plans.SelectMany(i => offer.Plans[i].Queues).ToArray();
        return queues.Select(q => q.Channel).ToHashSet(StringComparer.Ordinal).SetEquals(Channels) &&
            queues.SelectMany(q => q.Programs).ToHashSet().SetEquals(Programs);
    }
}
