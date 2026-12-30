using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;

internal static class TaskMoveChecks
{
    public static void Run()
    {
        QueueMovesRespectFinishAndNoOps();
        RejectInvalidTargetsAndStaleGestures();
        CrossScopeUndoPreservesUnrelatedEdits();
        EmptyChannelRollbackAndRetry();
        RollbackContinuesAfterNotificationFailure();
        OrphanRecoveryAndChannelReplacement();
        SubtaskOwnershipAndStaleDrag();
        EditThenUndoRestoresMoveHistory();
        HistoryRetainsTwentySuccessfulEdits();
    }

    private static void QueueMovesRespectFinishAndNoOps()
    {
        var a = TaskConfig.CreateWait("", 8);
        var b = TaskConfig.CreateWait("", 8);
        var c = TaskConfig.CreateWait("", 9);
        var finish = TaskConfig.CreateFinish("", 10);
        var h = new Host(a, b, c, finish);
        var moves = h.Moves;
        Check(moves.ByOffset(moves.Capture(a), -1, "first").Undo is null, "first row has no previous slot");
        Check(moves.ByOffset(moves.Capture(c), 1, "last").Undo is null, "cannot exchange with finish");
        Check(moves.ToIndex(moves.Capture(c), 3, "end").Undo is null, "drop at end is unchanged");
        Check(moves.AcrossScopes(moves.Capture(a), "", "local").Undo is null, "same scope is unchanged");
        Check(h.Saves == 0 && a.Order == 8 && b.Order == 8, "no-op must not even normalize legacy orders");

        var button = moves.ByOffset(moves.Capture(b), -1, "button");
        Check(button.Succeeded && h.Rows("").SequenceEqual(new[] { b, a, c, finish }), "button swaps adjacent rows");
        Check(h.Selection.Task == a && h.Saves == 1 && !h.OutsideApply, "preserve selection and use one guarded save");
        var drag = moves.ToIndex(moves.Capture(b), 3, "drag");
        Check(drag.Succeeded && h.Rows("").SequenceEqual(new[] { a, c, b, finish }) && b.ScopeOrder == 3,
            "drag to bottom must stop before finish");
        Check(drag.Undo!("undo-drag") && button.Undo!("undo-button"), "consecutive moves can be undone");
        Check(h.Rows("").SequenceEqual(new[] { a, b, c, finish }) && h.Saves == 4, "restore queue order");
    }

    private static void RejectInvalidTargetsAndStaleGestures()
    {
        var a = TaskConfig.CreateWait("a", 1);
        var b = TaskConfig.CreateWait("a", 2);
        var finish = TaskConfig.CreateFinish("a", 3);
        var h = new Host(a, b, finish, TaskConfig.CreateWait("removed", 4));
        var m = h.Moves;
        var press = m.Capture(a);
        Check(!m.AcrossScopes(press, "removed", "missing").Succeeded, "orphan display row is not a destination");
        Check(!m.AcrossScopes(press, TaskScopePlanner.KeepOrphan, "sentinel").Succeeded, "reject dialog sentinel");
        Check(!m.AcrossScopes(m.Capture(finish), "b", "finish").Succeeded, "finish belongs to its channel");
        Check(!m.ToIndex(m.Capture(TaskConfig.CreateWait("a", 1)), 1, "deleted").Succeeded, "unknown task");
        h.IsRunning = true;
        Check(!m.ToIndex(press, 1, "running").Succeeded, "execution started after press");
        h.IsRunning = false;
        h.IsApplyingConfig = true;
        Check(!m.ByOffset(press, 1, "busy").Succeeded, "reject reentry before apply");
        h.IsApplyingConfig = false;
        h.HasEditAccess = false;
        Check(!m.AcrossScopes(press, "b", "thread").Succeeded, "do not touch bound state from a worker");
        h.HasEditAccess = true;
        (a.Order, b.Order) = (b.Order, a.Order);
        Check(!m.ToIndex(press, 1, "resorted").Succeeded, "same count, different queue");
        (a.Order, b.Order) = (b.Order, a.Order);
        b.ChannelId = "b";
        Check(!m.ToIndex(press, 1, "row-left").Succeeded, "queue membership changed");
        b.ChannelId = "a";
        a.ChannelId = "b";
        Check(!m.AcrossScopes(press, "", "new-owner").Succeeded, "source task moved while menu open");
        a.ChannelId = "a";
        h.TaskListRevision++;
        Check(!m.ToIndex(press, 1, "import").Succeeded && h.Saves == 0, "replaced task list cannot be edited");
    }

    private static void CrossScopeUndoPreservesUnrelatedEdits()
    {
        var selected = TaskConfig.CreateWait("a", 1);
        var moving = TaskConfig.CreateWait("a", 2);
        var step = new SubtaskConfig { Name = "child" };
        moving.Subtasks.Add(step);
        var aEnd = TaskConfig.CreateFinish("a", 3);
        var b = TaskConfig.CreateWait("b", 4);
        var bEnd = TaskConfig.CreateFinish("b", 5);
        var x = TaskConfig.CreateWait("", 6);
        var y = TaskConfig.CreateWait("", 7);
        var h = new Host(selected, moving, aEnd, b, bEnd, x, y);
        h.Channels[1].Enabled = false;
        var move = h.Moves.AcrossScopes(h.Moves.Capture(moving), " B ", "menu");
        Check(move.Succeeded && h.Rows("b").SequenceEqual(new[] { b, moving, bEnd }) && h.Selection.Task == moving,
            "disabled but configured channel accepts edits before finish");
        Check(moving.ChannelDisplay == "Beta" && moving.Subtasks.Single() == step && moving.ScopeOrder == 2,
            "rebuild display and keep children attached");
        (x.Order, y.Order) = (y.Order, x.Order);
        step.Name = "later edit";
        Check(move.Undo!("undo-menu") && h.Rows("a").SequenceEqual(new[] { selected, moving, aEnd }), "restore exact slot");
        Check(h.Selection == new TaskMoveSelection("a", selected) && moving.ChannelDisplay == "Alpha", "restore previous selection");
        Check(h.Rows("").SequenceEqual(new[] { y, x }) && step.Name == "later edit", "preserve unrelated edits");
        var next = h.Moves.AcrossScopes(h.Moves.Capture(moving), "b", "second");
        (b.Order, moving.Order) = (moving.Order, b.Order);
        var saves = h.Saves;
        Check(!next.Undo!("stale") && h.Saves == saves && h.Rows("b")[0] == moving,
            "stale undo cannot overwrite later changes in an affected queue");
    }

    private static void EmptyChannelRollbackAndRetry()
    {
        var first = TaskConfig.CreateWait("a", 12);
        var task = TaskConfig.CreateWait("a", 18);
        var end = TaskConfig.CreateFinish("a", 28);
        var h = new Host(first, task, end) { SaveOk = false };
        var original = h.Stored;
        var source = h.Moves.Capture(task);
        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskConfig.ChannelId) && !h.IsApplyingConfig) h.OutsideApply = true;
        };
        var failed = h.Moves.AcrossScopes(source, "b", "failed");
        Check(!failed.Succeeded && failed.Undo is null && !h.OutsideApply && h.Saves == 1, "apply and rollback stay guarded");
        Check(h.Stored == original && h.Rows("b").Count == 0 && h.Tasks.Count == 3, "no ghost finish in either list");
        Check(task.ChannelId == "a" && task.Order == 18 && first.Order == 12 && end.Order == 28
            && task.ChannelDisplay == "Alpha" && task.ScopeOrder == 2 && h.Selection.Task == first,
            "failed write restores all slots, display and original selection");
        h.SaveOk = true;
        h.FailNextPresent = true;
        Check(!h.Moves.AcrossScopes(source, "b", "apply-error").Succeeded && h.Saves == 1 && h.Tasks.Count == 3
            && h.Selection.Task == first && task.ChannelDisplay == "Alpha", "apply exception rolls back before save");
        var moved = h.Moves.AcrossScopes(source, "b", "empty");
        var created = h.Rows("b").Last();
        Check(moved.Succeeded && created.IsFinishTask && created != end && h.Tasks.Count == 4, "empty target gets one finish");
        var originalName = created.Name;
        var originalAction = created.PostTaskAction;
        var history = new TaskEditHistory();
        history.Record("task-move", h.TaskListRevision, moved.Undo!);
        h.Selection = new("a", end);
        h.SaveOk = false;
        Check(!history.TryUndo(h.TaskListRevision, "failed-undo", out _) && history.Count == 1, "retain failed undo");
        Check(h.Rows("b").SequenceEqual(new[] { task, created }) && h.Stored.Contains(created)
            && h.Selection == new TaskMoveSelection("a", end) && task.ChannelDisplay == "Beta", "undo failure restores pre-undo state");
        h.SaveOk = true;
        var saves = h.Saves;
        created.Name = "custom finish";
        Check(!history.TryUndo(h.TaskListRevision, "renamed-finish", out _) && history.Count == 1 && h.Saves == saves
            && h.Rows("b").SequenceEqual(new[] { task, created }) && h.Stored.Contains(created) && created.Name == "custom finish",
            "renaming the generated finish blocks undo without saving or losing the edit");
        created.Name = originalName;
        created.PostTaskAction = SessionFinishModes.Disconnect;
        Check(!history.TryUndo(h.TaskListRevision, "edited-finish", out _) && history.Count == 1 && h.Saves == saves
            && h.Rows("b").SequenceEqual(new[] { task, created }) && created.PostTaskAction == SessionFinishModes.Disconnect,
            "changing only the finish action also blocks undo without saving");
        created.PostTaskAction = originalAction;
        created.Order += 10;
        created.ScopeOrder += 2;
        created.ChannelDisplay = "renamed channel";
        Check(history.TryUndo(h.TaskListRevision, "retry", out _) && history.Count == 0 && h.Rows("b").Count == 0
            && h.Saves == saves + 1 && !h.Stored.Contains(created) && h.Selection.Task == first
            && h.Rows("a").SequenceEqual(new[] { first, task, end }),
            "retry after reverting edits ignores renumbering and display changes and removes only the generated finish");
    }

    private static void RollbackContinuesAfterNotificationFailure()
    {
        var moving = TaskConfig.CreateWait("a", 11);
        var other = TaskConfig.CreateWait("a", 23);
        var h = new Host(moving, other) { SaveOk = false, Selection = new("a", other) };
        moving.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(TaskConfig.ChannelId) && moving.ChannelId == "a")
                throw new InvalidOperationException("simulated observer failure");
        };
        var rollbackErrors = 0;
        var previousObserver = FailureLog.FailureObserver;
        FailureLog.FailureObserver = (operation, _, _) =>
        {
            if (operation == "task-edit.move-rollback") rollbackErrors++;
        };
        TaskMoveResult result;
        try { result = h.Moves.AcrossScopes(h.Moves.Capture(moving), "b", "observer-failure"); }
        finally { FailureLog.FailureObserver = previousObserver; }
        Check(!result.Succeeded && result.Undo is null && h.Failures.SequenceEqual(new[] { "task-edit.move-rejected" }),
            "reject the failed move once without recording undo");
        Check(rollbackErrors == 1, "report the failed rollback notification once through FailureLog");
        Check(moving.ChannelId == "a" && moving.Order == 11 && moving.ChannelDisplay == "Alpha"
            && other.Order == 23 && other.ScopeOrder == 2 && h.Selection.Task == other && h.Stored.Count == 2,
            "notification failure must not skip later properties, rows, configuration list or selection");
    }

    private static void OrphanRecoveryAndChannelReplacement()
    {
        var orphan = TaskConfig.CreateWait("lost", 1);
        var h = new Host(orphan);
        var moved = h.Moves.AcrossScopes(h.Moves.Capture(orphan), "", "rescue");
        Check(moved.Succeeded && h.Rows("lost").Count == 0 && h.Rows("").Count == 2, "last orphan can move to local");
        Check(moved.Undo!("restore") && h.Tasks.Count == 1 && orphan.ChannelId == "lost" && h.Selection.Task == orphan,
            "undo must reconstruct vanished orphan group");
        var again = h.Moves.AcrossScopes(h.Moves.Capture(orphan), "a", "rescue-again");
        h.Channels.Add(new RdpChannel { Id = "lost" });
        Check(!again.Undo!("reused-id") && orphan.ChannelId == "a", "reused orphan ID is not original owner");
        var press = h.Moves.Capture(orphan);
        h.Channels[0] = new RdpChannel { Id = "a" };
        Check(!h.Moves.AcrossScopes(press, "b", "replaced").Succeeded, "channel replaced while dragging");
    }

    private static void SubtaskOwnershipAndStaleDrag()
    {
        var a = TaskConfig.CreateWait("a", 1);
        var b = TaskConfig.CreateWait("a", 2);
        var first = new SubtaskConfig { Id = "same" };
        var second = first.Clone();
        var sibling = new SubtaskConfig();
        a.Subtasks.Add(first);
        b.Subtasks.AddRange(new[] { second, sibling });
        var h = new Host(a, b);
        var m = h.Moves;
        Check(TaskMoves.FindParent(h.Tasks, second) == b && TaskMoves.FindParent(h.Tasks, second.Clone()) is null,
            "duplicate IDs across parents require exact bound row");
        Check(!m.ReorderSubtask(m.Capture(a, second), 0, "wrong-parent").Succeeded, "never move between parents");
        var press = m.Capture(b, second);
        b.Subtasks[1] = sibling.Clone();
        Check(!m.ReorderSubtask(press, 1, "replaced-sibling").Succeeded, "same row index, new target");
        b.Subtasks[1] = sibling;
        b.Subtasks.Reverse();
        Check(!m.ReorderSubtask(press, 1, "reversed").Succeeded, "same IDs, different order");
        b.Subtasks.Reverse();
        b.ChannelId = "b";
        Check(!m.ReorderSubtask(press, 1, "parent-left").Succeeded, "parent has left source queue");
        b.ChannelId = "a";
        Check(m.ReorderSubtask(press, 0, "unchanged").Undo is null && h.Saves == 0, "invalid and unchanged gestures do not write");
        h.SaveOk = false;
        var original = b.Subtasks;
        Check(!m.ReorderSubtask(press, 1, "fail").Succeeded && b.Subtasks == original && a.Subtasks.Single() == first,
            "failed subtask save restores exact list and leaves other parent alone");
        h.SaveOk = true;
        var moved = m.ReorderSubtask(press, 1, "success");
        Check(moved.Succeeded && b.Subtasks[1] == second && h.Selection.Task == a, "preserve non-dragged selection");
        h.SaveOk = false;
        Check(!moved.Undo!("fail-undo") && b.Subtasks[1] == second, "failed undo retains committed order");
        h.SaveOk = true;
        Check(moved.Undo!("retry") && b.Subtasks[0] == second, "retry restores original children");
    }

    private static void EditThenUndoRestoresMoveHistory()
    {
        var parent = TaskConfig.CreateWait("a", 1);
        var item = new SubtaskConfig { Name = "typed before Alt" };
        var sibling = new SubtaskConfig();
        parent.Subtasks.AddRange(new[] { item, sibling });
        var h = new Host(parent);
        var history = new TaskEditHistory();
        var move = h.Moves.ReorderSubtask(h.Moves.Capture(parent, item), 1, "move");
        history.Record("subtask-move", 0, move.Undo!);
        var beforeEdit = parent.Subtasks.ToList();
        var edited = beforeEdit.Select(step => step.Clone()).ToList();
        edited[1].Name = "edited";
        Check(h.Save.TrySaveEdit("edit", "edit", () => parent.Subtasks = edited, () => parent.Subtasks = beforeEdit).Succeeded,
            "replace siblings with edited clones");
        history.RecordSubtaskEdit("subtask-edit", 0, parent, beforeEdit, (items, id) =>
            h.Save.TrySaveEdit("edit", id, () => parent.Subtasks = items, () => parent.Subtasks = edited).Succeeded);
        Check(history.TryUndo(0, "undo-edit", out _) && parent.Subtasks[1] == item, "restore instance for earlier move");
        Check(history.TryUndo(0, "undo-move", out _) && parent.Subtasks[0] == item && item.Name == "typed before Alt",
            "undo move after undoing a cloned edit");
    }

    private static void HistoryRetainsTwentySuccessfulEdits()
    {
        var history = new TaskEditHistory();
        var seen = new List<int>();
        for (var i = 0; i < 23; i++)
        {
            var value = i;
            history.Record("task-move", 7, _ => { seen.Add(value); return true; });
        }
        Check(history.Count == 20, "only twenty steps");
        while (history.Count > 0) Check(history.TryUndo(7, "undo", out _), "undo should succeed");
        Check(seen.SequenceEqual(Enumerable.Range(3, 20).Reverse()), "drop only oldest and undo newest first");
        history.Record("task-move", 7, _ => throw new InvalidOperationException("old list"));
        Check(!history.TryUndo(8, "import", out _) && history.Count == 0, "discard invalid history after import");
    }

    private sealed class Host : ITaskMoveHost, IConfigSaveHost
    {
        public bool HasEditAccess { get; set; } = true;
        public bool IsRunning { get; set; }
        public bool IsApplyingConfig { get; set; }
        public int TaskListRevision { get; set; }
        public IList<TaskConfig> Tasks { get; }
        public List<TaskConfig> Stored { get; private set; }
        public List<RdpChannel> Channels { get; } = new() { new() { Id = "a", Name = "Alpha" }, new() { Id = "b", Name = "Beta" } };
        public IReadOnlyList<RdpChannel> MoveChannels => Channels;
        public TaskMoveSelection Selection { get; set; }
        public ConfigSaveCoordinator Save { get; }
        public TaskMoves Moves { get; }
        public bool SaveOk { get; set; } = true;
        public bool FailNextPresent { get; set; }
        public bool OutsideApply { get; set; }
        public int Saves { get; private set; }

        public Host(params TaskConfig[] tasks)
        {
            Tasks = tasks.ToList();
            Stored = tasks.ToList();
            Selection = new(tasks[0].ChannelId, tasks[0]);
            Save = new ConfigSaveCoordinator(this);
            Moves = new TaskMoves(this, Save);
            foreach (var id in tasks.Select(t => t.ChannelId).Distinct()) TaskScopePlanner.RenumberScope(Rows(id));
            RefreshNames();
        }

        public List<TaskConfig> Rows(string id) => TaskScopePlanner.TasksForScope(Tasks, id);
        private void RefreshNames()
        {
            foreach (var task in Tasks)
                task.ChannelDisplay = task.ChannelId.Length == 0 ? "local" : Channels.FirstOrDefault(c => c.Id == task.ChannelId)?.Name ?? "missing";
        }

        public Action CaptureTaskListRestore()
        {
            var previous = Stored;
            return () => Stored = previous;
        }

        public void Present(TaskMoveSelection selection, bool rebuildScopes)
        {
            if (!IsApplyingConfig || !HasEditAccess) OutsideApply = true;
            Selection = selection;
            if (rebuildScopes) RefreshNames();
            if (!FailNextPresent) return;
            FailNextPresent = false;
            throw new InvalidOperationException("simulated presentation failure");
        }

        public void SetApplyingConfig(bool applying) => IsApplyingConfig = applying;
        public bool SaveConfigNow(bool announce, string? correlation, bool syncStartup)
        {
            Saves++;
            TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Channels);
            Stored = Tasks.ToList();
            return SaveOk;
        }

        public void WriteMoveFailure(string reason, string correlation) { }
        public List<string> Failures { get; } = new();
        public void WriteFailure(string operation, Exception? error, string? correlation, bool warning) => Failures.Add(operation);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
