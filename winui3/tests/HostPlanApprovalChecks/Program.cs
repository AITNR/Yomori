using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

// Isolated contract and calendar checks. No Host, listener, program or real workspace is started.
int count = 0;
void Check(bool value)
{
    if (!value) throw new InvalidOperationException($"Plan check {count + 1} failed");
    count++;
}
var local = new PlanQueueChoice("", "本机", ["任务", "子任务"], [0, 1]);
var remote = new PlanQueueChoice("A", "通道 A", ["绑定任务"], [2]);
var offer = new PlanApprovalOffer(Guid.NewGuid(),
    [new("daily", "one", "09:00", [local]), new("week-0", "one", "09:00", [local, remote]), new("daily", "two", "10:00", [remote])],
    [new("local", "1", 1, "A"), new("child", "2", 1, "B"), new("bound", "3", 1, "C")], 0);
bool Matches(int[] plans, string[] channels, int[] images) => new PlanApprovalSelection(plans, channels, images).Matches(offer);
Check(Matches([0], [""], [0, 1]));
Check(Matches([1], ["A", ""], [2, 1, 0]));
Check(Matches([2], ["A"], [2]));
Check(Matches([0, 2], ["", "A"], [0, 1, 2]));
Check(!Matches([], [], []));
Check(!Matches([1], ["A"], [0, 1, 2]));
Check(!Matches([1], ["", "A"], [0, 2]));
Check(!Matches([0], [""], [0, 1, 2]));
Check(!Matches([2], ["A", ""], [2]));
Check(!Matches([2], ["a"], [2]));
Check(!Matches([2], ["A", "A"], [2]));
Check(!Matches([2, 2], ["A"], [2]));
Check(!Matches([2], ["A"], [2, 2]));
Check(!Matches([-1], ["A"], [2]));
Check(!Matches([3], ["A"], [2]));
Check(!Matches([2], ["A"], [3]));

// Changing authority between validation and durable admission must leave no claim behind.
var temp = Directory.CreateTempSubdirectory("Yomori-PlanChecks-");
try
{
    var store = new CalendarStore(Path.Combine(temp.FullName, "plan.json"));
    var doc = store.Read();
    var requests = new[] { new CalendarRun { Day = "2030-01-01", SlotId = "one", ChannelId = "A" } };
    bool checkedInside = false;
    try
    {
        store.TryClaimMany(requests, doc.Revision, requireAll: true, validateCurrent: current =>
        {
            checkedInside = current.Revision == doc.Revision && current.Runs.Count == 0;
            throw new InvalidOperationException("withdrawn");
        });
        throw new Exception("Missing admission guard");
    }
    catch (InvalidOperationException e) when (e.Message == "withdrawn") { }
    Check(checkedInside && store.Read().Runs.Count == 0);
    Check(store.TryClaimMany(requests, doc.Revision, requireAll: true, validateCurrent: _ => { }).Count == 1);
    Check(store.TryClaimMany(requests, doc.Revision, requireAll: true).Count == 0);
}
finally { temp.Delete(recursive: true); }
await WindowPlacementChecks.RunAsync(Check);
Console.WriteLine($"Plan approval checks passed: {count}");
