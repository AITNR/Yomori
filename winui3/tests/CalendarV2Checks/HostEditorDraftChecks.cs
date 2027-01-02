using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

// These sources are linked into CalendarV2Checks. No desktop or live store is used.
internal static class HostEditorDraftChecks
{
    public static void Run(Action<bool, string> check)
    {
        static bool Reject(Action action)
        {
            try { action(); return false; }
            catch (InvalidOperationException) { return true; }
        }
        var remote = new CalendarDocument { Revision = 11 };
        var library = TaskLibrarySession.FromSnapshot(() => remote.Copy());
        library.Create(new TaskConfig { Name = "first", Subtasks = [new() { Name = "child" }] });
        var editing = library.Draft!;
        var child = editing.Subtasks.Single();
        var sent = editing.Clone();
        var writer = TaskLibrarySession.FromSnapshot(() => remote.Copy());
        writer.SetSubmittedDraft(null, sent);
        check(writer.Draft!.Subtasks.Single().Id == child.Id, "new draft keeps the desktop child identity");
        remote.Library.Add(new() { Id = "a", Task = writer.Draft.Clone(), Version = 1 });
        remote.Revision++;
        editing.Name = "typed while saving";
        child.Name = "changed child";
        library.AcceptSaved(editing, sent, "a", remote.Revision);
        check(ReferenceEquals(editing, library.Draft) && ReferenceEquals(child, editing.Subtasks.Single()) &&
            library.SelectedId == "a" && !library.IsNew && library.IsDirty && editing.Name == "typed while saving" &&
            child.Name == "changed child" && library.Document.Library.Single().Task.Name == "first",
            "receipt advances the baseline without overwriting late parent or child input");
        sent = editing.Clone();
        remote.Library.Single().Task = sent.Clone();
        remote.Library.Single().Version++;
        remote.Revision++;
        library.AcceptSaved(editing, sent, "a", remote.Revision);
        check(!library.IsDirty && ReferenceEquals(editing, library.Draft) && ReferenceEquals(child, editing.Subtasks.Single()),
            "second receipt accepts the same form and child objects");
        child.Name = "third change";
        check(library.IsDirty && remote.Library.Single().Task.Subtasks.Single().Name == "changed child",
            "continued editing uses a detached baseline");
        var basis = library.Document;
        sent = editing.Clone();
        remote.Revision++;
        remote.Library.Single().Version++;
        check(Reject(() => library.AcceptSaved(editing, sent, "a", remote.Revision)) &&
            Reject(() => library.AcceptSaved(editing, sent, "wrong", remote.Revision)) &&
            Reject(() => library.AcceptSaved(editing, sent, "a", basis.Revision)) &&
            ReferenceEquals(basis, library.Document) && library.IsDirty, "mismatched receipts preserve the original basis");
        remote.Library.Single().Task = sent.Clone();
        library.Discard();
        var replacement = library.Draft;
        check(Reject(() => library.AcceptSaved(editing, sent, "a", remote.Revision)) &&
            ReferenceEquals(library.Draft, replacement), "late save cannot rebind a replaced editor");

        remote.Daily = [new() { Id = "slot", Queues = [
            new() { ChannelId = "a", Finish = "disconnect", Entries = [new() { WaitSeconds = 15, WaitTiming = "before_connect" },
                new() { TaskId = "a" }, new() { TaskId = "b", Enabled = false }] },
            new() { ChannelId = "b", Finish = "logoff", Entries = [new() { TaskId = "c" }] } ] }];
        remote.Library.AddRange([new() { Id = "b", Task = new() { Name = "same" } },
            new() { Id = "c", Task = new() { Name = "same" } }]);
        var calendar = new CalendarEditor(() => remote.Copy());
        // A legacy repeated reference in a different queue must survive every move.
        remote.Daily.Single().Queues[1].Entries.Add(new() { TaskId = "c", Enabled = false });
        calendar.Reload();
        var snapshots = new Stack<string>();
        for (var i = 0; i < 21; i++)
        {
            var src = i % 2;
            snapshots.Push(JsonSerializer.Serialize(calendar.Document.Daily));
            check(calendar.TryEdit("daily", slots =>
            {
                var slot = slots.Single();
                var from = slot.Queues[src];
                return CalendarEntryRules.TryMoveAcross(slot, from.ChannelId,
                    from.Entries.FindIndex(row => row.TaskId == "a"), slot.Queues[1 - src].ChannelId);
            }), "one cross-channel edit");
        }
        check(calendar.Document.Daily.Single().Queues[1].Entries.Count(r => r.TaskId == "c") == 2,
            "unrelated repeated references survive normalization");
        for (var i = 0; i < 20; i++)
            check(calendar.Undo() == "daily" && JsonSerializer.Serialize(calendar.Document.Daily) == snapshots.Pop(),
                "one undo restores both orders, disabled rows, waits and finishes");
        check(!calendar.CanUndo && calendar.IsDirty, "the 21st edit evicts only the oldest state");
        calendar.Reload();
        var collision = calendar.Document.Daily.Single().Copy();
        collision.Queues[1].Entries.Add(new() { TaskId = "A", Enabled = false });
        var initial = JsonSerializer.Serialize(collision);
        check(!CalendarEntryRules.TryMoveAcross(collision, "a", 1, "b") &&
            JsonSerializer.Serialize(collision) == initial, "duplicate destination does not consume the source");
        check(!calendar.TryEdit("w1", list => CalendarEntryRules.TryMoveAcross(list.Single(), "a", 0, "b")) &&
            !calendar.CanUndo && calendar.IsInherited("w1"), "failed move leaves inheritance and history untouched");
        calendar.Edit("daily", list => list.Single().Time = "08:00");
        var submitted = calendar.Document.Copy();
        calendar.Edit("daily", list => list.Single().Time = "09:00");
        remote = submitted.Copy();
        remote.Revision++;
        remote.Runs.Add(new() { Token = "after-send" });
        calendar.AcceptSaved(submitted, remote.Revision);
        check(calendar.IsDirty && calendar.Document.Daily.Single().Time == "09:00" &&
            calendar.Document.Revision == remote.Revision && calendar.Undo() == "daily" && !calendar.IsDirty &&
            calendar.Document.Runs.Single().Token == "after-send", "late edit undoes to saved rule with current run records");
        calendar.Edit("daily", list => list.Single().Time = "10:00");
        var retained = calendar.Document;
        submitted = retained.Copy();
        remote.Revision++;
        check(Reject(() => calendar.AcceptSaved(submitted, remote.Revision)) && ReferenceEquals(retained, calendar.Document) &&
            calendar.IsDirty && calendar.CanUndo, "different rule content cannot advance a draft");
    }
}
