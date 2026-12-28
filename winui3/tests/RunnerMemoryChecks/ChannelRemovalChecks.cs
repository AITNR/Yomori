using System.Collections.ObjectModel;
using Yomori.Models;
using Yomori.UseCases.Editing;
using Yomori.UseCases.Configuration;

internal static class ChannelRemovalChecks
{
    public static Task Run()
    {
        CancelDoesNotTouchLiveRows();
        RejectStaleDecisions();
        ReassignOnlyOrdinaryTasks();
        UnrelatedEditsArePreserved();
        EmptyAndFinishOnlyChannels();
        RemovalCommitBoundary();
        return Task.CompletedTask;
    }

    private static void CancelDoesNotTouchLiveRows()
    {
        var f = new Fixture();
        var original = f.Tasks.ToArray();
        var plan = f.Prepare();
        Check(plan.Prompt.TaskNames.SequenceEqual(new[] { "脚本", "等待" }), "finish excluded from dialog");
        Check(plan.Prompt.Targets.Select(t => t.Key).SequenceEqual(new[] { "", "b", TaskScopePlanner.KeepOrphan }),
            "local once, other channels and orphan only");
        Check(f.Edits == 0, "leaving the prompt open must not schedule auto-save");
        Check(f.Apply(plan, null) == ChannelRemovalResult.Cancelled, "close or cancel");
        Check(f.Apply(plan, "b") == ChannelRemovalResult.Stale, "cancelled decision cannot be replayed");
        Check(f.Edits == 0 && f.Tasks.SequenceEqual(original) && f.Finish.PostTaskAction == SessionFinishModes.Disconnect,
            "cancel must not mutate or temporarily remove and restore a finish row");
    }

    private static void RejectStaleDecisions()
    {
        static void Reject(Action<Fixture> change, string target = "b", int revision = 1, bool busy = false)
        {
            var f = new Fixture();
            var plan = f.Prepare();
            change(f);
            var edits = f.Edits;
            var snapshot = f.Tasks.ToArray();
            var result = plan.Commit(target, f.Tasks, f.Channels, revision, busy, new ConfigSaveCoordinator(new Save(true)), () => { });
            Check(result == ChannelRemovalResult.Stale && edits == f.Edits && snapshot.SequenceEqual(f.Tasks),
                "a stale or busy prompt cannot apply any changes");
        }

        Reject(_ => { }, busy: true);
        Reject(_ => { }, revision: 2);
        Reject(_ => { }, target: "missing");
        Reject(_ => { }, target: "a");
        Reject(_ => { }, target: " ");
        Reject(f => f.Channels[0] = f.Source.Clone());
        Reject(f => f.Channels[1] = f.Target.Clone());
        Reject(f => f.Channels.Remove(f.Target));
        Reject(f => f.Source.User = "other");
        Reject(f => f.Target.Host = "new-host");
        Reject(f => f.TargetFinish.PostTaskAction = SessionFinishModes.Keep);
        Reject(f => f.Tasks.Add(TaskConfig.CreateWait("b", 6)));
        Reject(f => f.Tasks[0].ScriptPath = "changed.exe");
        Reject(f => f.Channels.Add(f.Target.Clone()));
        Reject(f => f.Tasks.Add(TaskConfig.CreateWait("a", 7)));
        Reject(f => f.Tasks[0] = f.Tasks[0].Clone());
        Reject(f => f.Tasks[0].ChannelId = "b");
        Reject(f => f.Tasks[0].Order = 99);
        Reject(f => f.Tasks[0].TaskKind = TaskKinds.Finish);
        Reject(f => f.Finish.PostTaskAction = SessionFinishModes.Logoff);
        Reject(f => f.Tasks.Remove(f.Finish), target: TaskScopePlanner.KeepOrphan);

        var old = new Fixture();
        Check(ChannelRemovalPlan.Prepare(old.Source.Clone(), old.Tasks, old.Channels, 1) is null,
            "reject an already replaced source before opening the dialog");
    }

    private static void UnrelatedEditsArePreserved()
    {
        var f = new Fixture();
        var unrelated = TaskConfig.CreateWait("c", 6);
        f.Channels.Add(new RdpChannel { Id = "c" });
        f.Tasks.Add(unrelated);
        var plan = f.Prepare();
        unrelated.WaitSeconds = 42;
        Check(f.Apply(plan, "b") == ChannelRemovalResult.Applied && unrelated.WaitSeconds == 42,
            "unrelated queue edits are independent");

        var ambiguous = new Fixture();
        ambiguous.Channels.Add(new RdpChannel { Id = "B" });
        var invalid = ambiguous.Prepare();
        Check(!invalid.Prompt.Targets.Any(t => t.Key == "b"), "duplicate IDs must not be offered");
        ambiguous.Channels.RemoveAt(2);
        Check(ambiguous.Apply(invalid, "b") == ChannelRemovalResult.Stale, "cannot inject an unlisted target");
    }

    private static void ReassignOnlyOrdinaryTasks()
    {
        foreach (var target in new[] { "b", TaskScopePlanner.LocalScopeId, TaskScopePlanner.KeepOrphan })
        {
            var f = new Fixture();
            var script = f.Tasks[0];
            var wait = f.Tasks[1];
            var plan = f.Prepare();
            ChannelRemovalResult? reentry = null;
            f.Tasks.CollectionChanged += (_, _) => reentry = f.Apply(plan, target);
            Check(f.Apply(plan, target) == ChannelRemovalResult.Applied, "apply once");
            Check(reentry == ChannelRemovalResult.Stale && f.Apply(plan, target) == ChannelRemovalResult.Stale,
                "reject reentry during collection notification and after commit");
            Check(!f.Tasks.Contains(f.Finish) && f.Tasks.Contains(f.TargetFinish), "only remove source finish");
            var orphan = target == TaskScopePlanner.KeepOrphan;
            var scope = orphan ? "a" : target;
            Check(script.ChannelId == scope && wait.ChannelId == scope, "ordinary tasks use actual target, never sentinel");
            var rows = TaskScopePlanner.TasksForScope(f.Tasks, scope);
            Check(rows.IndexOf(script) < rows.IndexOf(wait), "preserve moved queue order");
            Check(rows.Count(t => t.IsFinishTask) == (orphan ? 0 : 1), "finish count");
            if (!orphan) Check(rows[^1].IsFinishTask, "finish stays last");
            Check(f.TargetFinish.PostTaskAction == SessionFinishModes.Logoff, "preserve target finish action");
        }
    }

    private static void EmptyAndFinishOnlyChannels()
    {
        foreach (var finishOnly in new[] { false, true })
        {
            var f = new Fixture();
            f.Tasks.Clear();
            if (finishOnly) f.Tasks.Add(f.Finish);
            var plan = f.Prepare();
            Check(plan.Prompt.TaskNames.Count == 0, "no reassignment dialog required");
            Check(f.Apply(plan, TaskScopePlanner.LocalScopeId) == ChannelRemovalResult.Applied && f.Tasks.Count == 0,
                "remove finish without creating a local queue");
        }
    }

    private sealed class Save(bool ok) : IConfigSaveHost
    {
        public int Writes;
        public int Notifications;
        public bool IsApplyingConfig { get; private set; }
        public void SetApplyingConfig(bool value) => IsApplyingConfig = value;
        public bool SaveConfigNow(bool announce, string? correlation, bool syncStartup) { Writes++; return ok; }
        public Action? ConfigSavedHandlers => () => { Notifications++; throw new IOException("subscriber"); };
        public void WriteFailure(string operation, Exception? error, string? correlation, bool warning) { }
    }

    private static void RemovalCommitBoundary()
    {
        foreach (var mode in new[] { "apply", "write", "success", "cancel", "busy" })
        {
            var f = new Fixture();
            f.Tasks.Remove(f.TargetFinish); // creates a new finish during reassignment
            var rows = f.Tasks.Select(t => (t, t.ChannelId, t.Order)).ToArray();
            var plan = f.Prepare();
            var host = new Save(mode == "success");
            var save = new ConfigSaveCoordinator(host);
            if (mode == "apply") f.Tasks.CollectionChanged += (_, e) =>
            {
                if (e.NewItems != null && !e.NewItems.Contains(f.Finish)) throw new IOException("collection");
            };
            var restored = 0;
            ChannelRemovalResult Commit() => plan.Commit(mode == "cancel" ? null : "b", f.Tasks, f.Channels,
                1, mode == "busy", save, () => restored++);
            var result = Commit();
            Check(Commit() == ChannelRemovalResult.Stale, "no second commit or release");
            Check(host.Writes == (mode is "write" or "success" ? 1 : 0), "write count");
            if (mode == "success")
            {
                Check(result == ChannelRemovalResult.Applied && host.Notifications == 1 && restored == 0 &&
                    f.Channels.SequenceEqual(new[] { f.Target }) && f.Tasks.Count(t => t.IsFinishTask) == 1,
                    "subscriber cannot roll back published removal");
                continue;
            }
            Check(result != ChannelRemovalResult.Applied && host.Notifications == 0 &&
                restored == (mode is "cancel" or "busy" ? 0 : 1) && f.Channels.SequenceEqual(new[] { f.Source, f.Target }) &&
                rows.SequenceEqual(f.Tasks.Select(t => (t, t.ChannelId, t.Order))), "restore exact rows: " + mode);
        }
    }

    private sealed class Fixture
    {
        internal RdpChannel Source { get; } = new() { Id = "a", User = "A" };
        internal RdpChannel Target { get; } = new() { Id = "b", User = "B" };
        internal List<RdpChannel> Channels { get; }
        internal ObservableCollection<TaskConfig> Tasks { get; } = new();
        internal TaskConfig Finish { get; } = TaskConfig.CreateFinish("a", 3);
        internal TaskConfig TargetFinish { get; } = TaskConfig.CreateFinish("b", 5);
        internal int Edits { get; private set; }

        internal Fixture()
        {
            Channels = new() { Source, Target };
            Finish.PostTaskAction = SessionFinishModes.Disconnect;
            TargetFinish.PostTaskAction = SessionFinishModes.Logoff;
            Tasks.Add(new TaskConfig { ChannelId = "a", Name = "脚本", TaskKind = TaskKinds.Script, Order = 1 });
            Tasks.Add(TaskConfig.CreateWait("a", 2));
            Tasks.Add(Finish);
            Tasks.Add(TaskConfig.CreateWait("b", 4));
            Tasks.Add(TargetFinish);
            Tasks.CollectionChanged += (_, _) => Edits++;
            foreach (var task in Tasks) task.PropertyChanged += (_, _) => Edits++;
        }

        internal ChannelRemovalPlan Prepare() => ChannelRemovalPlan.Prepare(Source, Tasks, Channels, 1)
            ?? throw new InvalidOperationException("valid channel expected");
        internal ChannelRemovalResult Apply(ChannelRemovalPlan plan, string? target) =>
            plan.Commit(target, Tasks, Channels, 1, false, new ConfigSaveCoordinator(new Save(true)), () => { });
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Channel removal: " + message);
    }
}
