using System.Linq;
using Yomori.Models;

internal static class McpTaskStartChecks
{
    public static void Run()
    {
        CalendarEntry Step(string id, bool enabled = true) => new() { TaskId = id, Enabled = enabled };
        CalendarEntry Wait(int n) => new() { WaitSeconds = n };
        var slot = new CalendarSlot { Id = "s", Queues = [
            new() { ChannelId = "a", Finish = "logoff", Entries = [Wait(12), Step("repeated"), Wait(3),
                Step("off", false), Step("repeated"), Wait(17)] },
            new() { ChannelId = "b", Entries = [Step("other")] }] };
        slot.Queues[0].Entries[0].WaitTiming = "before_connect";
        static void Check(bool expected, string reason) { if (!expected) throw new Exception(reason); }
        Check(CalendarStepSelection.Select(slot, "a", [4], out var partial) == null, "exact occurrence");
        var q = partial.Queues.Single();
        Check(q.ChannelId == "a" && q.Finish == "logoff" && q.Entries.Count(e => e.TaskId != "") == 1 &&
            q.Entries.Where(e => e.TaskId == "").Select(e => e.WaitSeconds).SequenceEqual([12,3,17]), "no omitted wait/finish or extra script");
        Check(slot.Queues.Count == 2 && slot.Queues[0].Entries.Count == 6, "source not mutated");
        Check(CalendarStepSelection.Select(slot, "a", [1], out var first) == null &&
            first.Queues.Single().Entries.Select(e => e.WaitSeconds).First() == 12 &&
            first.Queues.Single().Entries.Count == 2, "first occurrence not widened, tail belongs to later script");
        foreach (var positions in new int[][] { [], [4,1], [1,1], [-1], [3], [6], [0] })
            Check(CalendarStepSelection.Select(slot, "a", positions, out _) != null, "invalid selection must never expand");
        Check(CalendarStepSelection.Select(slot, null, [1], out _) != null, "no implicit all-channel subset");
        var duplicate = slot.Copy(); duplicate.Queues.Add(duplicate.Queues[0].Copy());
        Check(CalendarStepSelection.Select(duplicate, "a", [1], out _) != null, "ambiguous channel");
        slot.Queues[0].Enabled = false;
        Check(CalendarStepSelection.Select(slot, "a", [1], out _) != null, "no dispatch from disabled queue");
    }
}
