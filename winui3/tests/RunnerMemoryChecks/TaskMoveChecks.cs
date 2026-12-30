using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

internal static class TaskMoveChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
        var dir = Directory.CreateTempSubdirectory("yomori-queue-history-");
        try
        {
            var store = new CalendarStore(Path.Combine(dir.FullName, "daily_orchestration.v2.json"));
            var slot = new CalendarSlot { Id = "slot", Queues = [new() { ChannelId = "a", Finish = "disconnect",
                Entries = [new() { TaskId = "one" }, new() { TaskId = "two" }] },
                new() { ChannelId = "b", Finish = "logoff", Entries = [new() { TaskId = "other" }] }] };
            Check(store.Save(new CalendarDocument { Daily = [slot] }, 0), "seed");
            var editor = new CalendarEditor(store);
            Check(editor.TryEdit("daily", list => CalendarEntryRules.TryMoveAcross(list.Single(), "a", 0, "b")), "move a to b");
            var next = editor.Document.Daily[0];
            Check(next.Queues[0].Entries.Single().TaskId == "two" && next.Queues[1].Entries.Select(t => t.TaskId)
                .SequenceEqual(["other", "one"]), "source removed, destination append");
            editor.Undo(); var prev = editor.Document.Daily[0];
            Check(prev.Queues[0].Entries.Select(t => t.TaskId).SequenceEqual(["one","two"]) &&
                prev.Queues[1].Entries.Count == 1 && prev.Queues[0].Finish == "disconnect" && prev.Queues[1].Finish == "logoff",
                "one undo restores both channel orders and finishes");
            slot.Queues[0].Entries.Insert(0, new() { WaitTiming = "before_connect", WaitSeconds = 20 });
            Check(!CalendarEntryRules.TryMoveAcross(slot,"a",0,"b") && slot.Queues[0].Entries.Count == 3 &&
                slot.Queues[1].Entries.Count == 1, "invalid before-connect wait move leaves both unchanged");
            var parent = new TaskConfig(); var ring = new TaskEditHistory();
            for (var i = 0; i < 21; i++)
            {
                var before = parent.Subtasks.ToList();
                parent.Subtasks = [..before, new SubtaskConfig { Name = "step " + i }];
                ring.RecordSubtaskEdit("library", 1, parent, before, (restore, _) => { parent.Subtasks = restore; return true; });
            }
            Check(ring.Count == 20, "twenty edits retained");
            for (var i = 0; i < 20; i++) Check(ring.TryUndo(1,"test",out _), "own draft can undo");
            Check(parent.Subtasks.Count == 1 && !ring.TryUndo(1,"test",out _), "21st oldest edit outside the ring");
            var draft = parent.Subtasks.ToList(); parent.Subtasks = [new SubtaskConfig { Name = "expected" }];
            ring.RecordSubtaskEdit("library",1,parent,draft, (_,_) => throw new Exception("stale restore"));
            parent.Subtasks[0].Name = "late edit";
            Check(!ring.TryUndo(1,"test",out _), "never overwrite a changed row");
        }
        finally { dir.Delete(recursive:true); }
    }
}
