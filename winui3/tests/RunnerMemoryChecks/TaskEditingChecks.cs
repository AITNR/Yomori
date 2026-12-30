using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Yomori.Services;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;
using Yomori.UseCases.Runs;
using Yomori.Models;

internal static class TaskEditingChecks
{
    public static void Run()
    {
        using var logs = new RunnerFixture();
        FailureLog.Configure(logs.LogDir, logs.LogDir);
        try { RunCases(); }
        finally { FailureLog.Configure(null); }
    }

    private static void RunCases()
    {
        McpQueueUsesOwnerTransaction();
        DraftInsertionAndAccess();
        PreferenceWritesPreservePendingTasks();
        SuccessfulToggleClearsPendingSave();
        ProjectedTogglesAreAtomicAndUndoOnlyOwnWrites();
        FailedSaveRollsBackToggle();
        ValidationOrderMatchesLegacyEntryPoint();
        ConfigReentryIsRejectedBeforeApply();
        LaterEditsAndRetriedVersionsSurviveStaleCompletions();
        CallbackFailureDoesNotRollBackOrReenter();
        SaveFailureKeepsOnlyRetryableChanges();
        ExitFlushIsBounded();
        CommitAndRollbackRunOnOwnerThread();
        DeferredEditSurvivesRejectedDispatchAndExit();
        AnnouncedEditPreservesRollbackAndStartupPolicy();
        NewChannelPortsFollowFileCommit();
        LockedFileAndLegacyConfigRoundTrip();
        UpdateRestoresAfterThrowingSubscriber();
        LastChannelRoundTrip();
    }

    private static void DraftInsertionAndAccess()
    {
        var tasks = new List<TaskConfig>();
        RdpChannel[] channels = [new() { Id = "a" }, new() { Id = "b" }];
        var first = TaskListEdits.InsertDraft(tasks, channels, "a", TaskKinds.Script, null, null, out var created);
        Assert(created && first.Name == "新任务1" && first.Enabled && first.McpTaskId?.Length == 32 &&
            first.TimeoutMinutes == 30 && first.WaitMode == WaitModes.DirectProcess && tasks.Single(t => t.IsFinishTask).ChannelId == "a",
            "Script defaults and exactly one finish task");
        var wait = TaskListEdits.InsertDraft(tasks, channels, "a", TaskKinds.Wait, null, first, out created);
        Assert(!created && wait.Name == "新等待3" && wait.McpTaskId is null && tasks[1] == wait,
            "Insert after selection, without duplicating the finish task");
        var project = new LaunchProject { Id = "demo", Name = "Demo" };
        var other = TaskListEdits.InsertDraft(tasks, channels, "b", TaskKinds.Script, project, first, out created);
        Assert(created && tasks[3] == other && other.Name == project.Name && other.ScriptProjectId == project.Id,
            "An anchor in another channel is ignored");
        var last = TaskListEdits.InsertDraft(tasks, channels, "a", TaskKinds.Script, null, null, out created);
        Assert(!created && tasks[^1] == last && tasks.Count(t => t.IsFinishTask) == 2, "Manual append");
        // Baseline: the anchor governs collection position, not the independent Order projection.
        TaskScopePlanner.NormalizeOrdersByChannel(tasks, channels);
        var inserted = TaskListEdits.InsertDraft(tasks, channels, "a", TaskKinds.Wait, null, first, out created);
        TaskScopePlanner.NormalizeOrdersByChannel(tasks, channels);
        var projected = TaskScopePlanner.TasksForScope(tasks, "a");
        Assert(tasks[1] == inserted && !created && projected[^1].IsFinishTask &&
            projected.Take(4).SequenceEqual(new[] { first, wait, last, inserted }),
            "Relative insertion preserves the established collection and execution ordering separately");
        Assert(TaskEditPolicy.Live(true, true) == TaskToggleFailureReason.Running &&
            TaskEditPolicy.Live(false, true) == TaskToggleFailureReason.ConfigInProgress &&
            TaskEditPolicy.Live(false, false) == TaskToggleFailureReason.None &&
            TaskEditPolicy.CanPatch(false) && !TaskEditPolicy.CanPatch(true), "Keep distinct edit contracts");
    }

    private static void PreferenceWritesPreservePendingTasks()
    {
        using var fixture = new RunnerFixture();
        var path = Path.Combine(fixture.Path, "preferences.json");
        var manager = new ConfigManager(path);
        var config = new AppConfig();
        var state = new ConfigAutoSaver();
        state.MarkDirty("tasks");
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        var writer = new ConfigSaveCoordinator(host);
        var writes = 0;
        var notifications = 0;
        host.ConfigSavedHandlers = () => notifications++;
        host.OnPreference = id =>
        {
            writes++;
            if (writer.TrySavePreferences("nested", id).Succeeded) throw new InvalidOperationException();
            manager.Save(ConfigManager.SnapshotForSave(config), id);
        };
        var before = config.HomeBannerPath;
        bool Change(string value) => writer.TrySavePreferences("banner", "id",
            () => config.HomeBannerPath = value, () => config.HomeBannerPath = before).Succeeded;
        Assert(Change("banner.jpg") && manager.LoadExisting().HomeBannerPath == "banner.jpg", "publish preference");
        before = config.HomeBannerPath;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert(!Change("next.jpg") && config.HomeBannerPath == before, "rollback preference only");
        Assert(!writer.TrySavePreferences("stale", "id", current: () => false).Succeeded && writes == 2 &&
            host.SavedCount == 0 && notifications == 0 && !host.IsApplyingConfig && state.HasPending &&
            state.Correlation == "tasks" && state.SavedVersion == 0, "no full-save side effects");
        host.OnPreference = _ => writer.ApplyPending(flush: true);
        Assert(writer.TrySavePreferences("exit", "id").Succeeded && host.SavedCount == 1 && notifications == 1 &&
            !state.HasPending, "reentrant exit flushes pending edits once");
    }

    private static void NewChannelPortsFollowFileCommit()
    {
        using var fixture = new RunnerFixture();
        var path = Path.Combine(fixture.Path, "config.json");
        var manager = new ConfigManager(path);
        var config = new AppConfig();
        var channels = config.Rdp.Channels;
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        host.OnSave = () => ConfigFileCommit.Write(config, config.Tasks, manager, host.LastCorrelation!, null, out _);
        var writer = new ConfigSaveCoordinator(host);
        bool Save() => writer.SaveNow(announce: true, syncStartup: false);
        // LoadExisting would allocate missing ports again and hide an incomplete file.
        RdpConfig Saved() => System.Text.Json.JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!.Rdp;

        var first = new RdpChannel { Id = "a0000001" };
        first.Sanitize(1);
        channels.Add(first);
        var notifiedPort = -1;
        host.ConfigSavedHandlers = () => notifiedPort = first.AgentPort;
        Assert(Save(), "Save a new channel");
        var port = Saved().Channels.Single().AgentPort;
        Assert(port == RdpConfig.AgentPortStart + 1 && first.AgentPort == port && notifiedPort == port &&
            ReferenceEquals(first, config.Rdp.Channels.Single()),
            $"New channel agent port: live={first.AgentPort}, saved={port}, notified={notifiedPort}");

        first.User = "fixture";
        var next = new RdpChannel { Id = "b0000002" };
        var last = new RdpChannel { Id = "c0000003" };
        channels.AddRange([next, last]);
        var changes = 0;
        next.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(RdpChannel.AgentPort)) return;
            changes++;
            state.MarkDirty();
            throw new InvalidOperationException("port refresh");
        };
        var before = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert(!Save() && state.HasPending && changes == 0 && next.AgentPort == 0 && last.AgentPort == 0 &&
                File.ReadAllText(path) == before, "A failed replacement cannot publish new agent ports");
        Assert(writer.ApplyPending() && !state.HasPending && changes == 1 && first.AgentPort == port &&
            next.AgentPort == port + 1 && last.AgentPort == port + 2 &&
            Saved().Channels.Select(c => c.AgentPort).SequenceEqual(channels.Select(c => c.AgentPort)),
            "Retry publishes distinct ports even if one property subscriber throws");

        channels.Remove(first);
        var added = new RdpChannel { Id = "d0000004" };
        channels.Add(added);
        Assert(Save() && added.AgentPort == port && next.AgentPort == port + 1 && last.AgentPort == port + 2 &&
            changes == 1 && Saved().Channels.Select(c => (c.Id, c.AgentPort)).SequenceEqual(
                channels.Select(c => (c.Id, c.AgentPort))), "Reuse a free port without moving existing endpoints");

        var duplicate = new RdpChannel { Id = "D0000004" };
        channels.Add(duplicate);
        Assert(Save() && duplicate.AgentPort == 0 && added.AgentPort == port && duplicate.Id == "D0000004",
            "A regenerated snapshot ID cannot donate its port to an ambiguous channel");

        channels.Clear();
        config.Rdp.TargetAgentPort = port;
        var pending = new RdpChannel { Id = "e0000005" };
        var stale = new RdpChannel { Id = "f0000006" };
        var replacement = new RdpChannel { Id = stale.Id };
        var existing = new RdpChannel { Id = "a0000007", AgentPort = RdpConfig.AgentPortStart };
        channels.AddRange([pending, stale, existing]);
        pending.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(RdpChannel.AgentPort)) channels[1] = replacement;
        };
        Assert(Save() && pending.AgentPort == port + 1 && Saved().TargetAgentPort == port &&
            Saved().Channels.Last().AgentPort == existing.AgentPort && ReferenceEquals(channels[1], replacement) &&
            stale.AgentPort == 0 && replacement.AgentPort == 0,
            "Reserve settings and existing ports and skip targets replaced during notification");
    }

    private static void LastChannelRoundTrip()
    {
        using var fixture = new RunnerFixture();
        var path = Path.Combine(fixture.Path, "channels.json");
        File.WriteAllText(path, """{"rdp":{"target_user":"legacy"},"tasks":[]}""");
        var manager = new ConfigManager(path);
        var config = manager.LoadExisting();
        Assert(config.Rdp.Channels.Count == 1, "missing channels must migrate");
        var task = TaskConfig.CreateWait(config.Rdp.Channels.Single().Id, 1);
        var finish = TaskConfig.CreateFinish(task.ChannelId, 2);
        var tasks = new List<TaskConfig> { task, finish };
        var children = finish.Subtasks;
        var source = config.Rdp.Channels.Single();
        var original = config.Tasks;
        var state = new ConfigAutoSaver();
        state.MarkDirty("earlier");
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        host.OnSave = () => ConfigFileCommit.Write(config, tasks, manager, host.LastCorrelation!, null, out _);
        var coordinator = new ConfigSaveCoordinator(host);
        ChannelRemovalResult Remove() => ChannelRemovalPlan.Prepare(source, tasks, config.Rdp.Channels, 1)!
            .Commit("", tasks, config.Rdp.Channels, 1, false, coordinator, () => { });
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert(Remove() == ChannelRemovalResult.SaveFailed && host.SavedCount == 1 && state.HasPending &&
                state.Correlation == "earlier" && ReferenceEquals(config.Tasks, original) &&
                ReferenceEquals(config.Rdp.Channels.Single(), source) && tasks.SequenceEqual(new[] { task, finish }) &&
                task.ChannelId == source.Id && ReferenceEquals(finish.Subtasks, children), "locked removal rollback");
        }
        Assert(Remove() == ChannelRemovalResult.Applied && !state.HasPending && host.SavedCount == 2 &&
            tasks.Single(t => t.IsFinishTask).ChannelId == "", "fresh removal commits once after unlock");
        var loaded = manager.LoadExisting();
        Assert(loaded.Rdp.Channels.Count == 0 && loaded.Rdp.TargetUser == "legacy" &&
            loaded.Tasks.All(t => t.ChannelId == "") && ReferenceEquals(children, finish.Subtasks),
            "explicit empty channels must stay empty without mutating nested references");
    }

    private sealed class QueueHost(TaskConfig[] tasks) : IMcpQueueHost
    {
        public bool StartPending { get; set; }
        public IReadOnlyList<TaskConfig> ConfiguredTasks => tasks;
        public IReadOnlyList<RdpChannel> Channels => [new() { Id = "a", User = "userA" }];
        public string CurrentTask => "now";
        public string Progress => "1/2";
        public bool IsRunning { get; set; }
        public List<(string?, bool)> Stops { get; } = [];
        public bool RequestStop(string? channel, bool scriptOnly)
        {
            if (channel is not (null or "a")) return false;
            Stops.Add((channel, scriptOnly));
            return true;
        }
    }

    private static void McpQueueUsesOwnerTransaction()
    {
        var target = new TaskConfig { Name = "same", ChannelId = "a", Enabled = true };
        var host = new QueueHost([new() { ChannelId = "b", Name = "same" }, TaskConfig.CreateFinish("a", 1), target]);
        var gate = new ToggleHost(target);
        var save = new SaveHost();
        var queue = new McpQueue(host, new ApplyTaskToggles(gate, new ConfigSaveCoordinator(save)));
        var before = queue.Read();
        Assert(queue.Resolve("userA").Id == "a" && queue.Resolve("missing").Error != null &&
            before.Rows.Count == 2 && before.Rows[1].Index == 2, "global ordinary numbering");
        Assert(queue.Toggle("1", "a", false).Error != null, "cross-channel edit");
        gate.IsRunning = true;
        Assert(queue.Toggle("2", "a", true).Error == null && queue.Toggle("2", "a", false).Error != null, "running/no-op");
        gate.IsRunning = false;
        gate.IsApplyingConfig = true;
        Assert(queue.Toggle("2", "a", false).Error != null && save.SavedCount == 0, "busy wrote config");
        gate.IsApplyingConfig = false;
        Assert(queue.Toggle("2", "a", false).Error != null && target.Enabled && save.SavedCount == 1, "failed edit leaked");
        save.SaveResult = true;
        Assert(queue.Toggle("same", "a", false).Error == null && !target.Enabled && before.Rows[1].Enabled &&
            queue.Toggle("2", "a", false).Error == null && save.SavedCount == 2, "duplicate save or mutable reply");
        Assert(!queue.Stop(null, true).Requested && !queue.Stop("a", true).Requested && host.Stops.Count == 0, "idle stop routing");
        host.IsRunning = true;
        Assert(!queue.Stop("missing", false).Requested && queue.Stop("a", true).Requested, "owner must accept the scope");
        Assert(queue.Stop(null, false).IsRunning && host.Stops.Count == 2 && host.Stops[0] == ("a", true) &&
            host.Stops[1] == ((string?)null, false), "stop request is not completion");
        host.IsRunning = false;
        host.StartPending = true;
        Assert(queue.Stop(null, true) == (true, false) && host.Stops.Count == 3 &&
            host.Stops[2] == ((string?)null, true), "global stop reaches pending preflight without claiming a running batch");
    }

    private static void ProjectedTogglesAreAtomicAndUndoOnlyOwnWrites()
    {
        var live = new TaskConfig { Enabled = true };
        var row = live.Clone();
        var other = live.Clone();
        var save = new SaveHost { SaveResult = true };
        var editor = new ApplyTaskToggles(new ToggleHost(live), new ConfigSaveCoordinator(save));
        TaskConfig? Resolve(TaskConfig value) => ReferenceEquals(value, row) ? live : null;
        Assert(!editor.ApplyProjected([(row, false, true), (other, false, true)], Resolve, "stale", out var stale).Succeeded
            && stale.Length == 0 && live.Enabled && save.SavedCount == 0, "stale row rejects whole edit");
        Assert(!editor.ApplyProjected([(row, false, true), (other, false, true)], _ => live, "duplicate", out _).Succeeded
            && live.Enabled && save.SavedCount == 0, "two detached rows cannot alias a target");
        Assert(!editor.ApplyProjected([(row, false, false)], Resolve, "conflict", out _).Succeeded,
            "mismatched previous state is not a write");
        Assert(editor.ApplyProjected([(row, false, true)], Resolve, "disable", out var applied).Succeeded
            && applied.Length == 1 && ReferenceEquals(applied[0], row) && !live.Enabled && row.Enabled,
            "return detached identities, not mutable source tasks");
        Assert(editor.ApplyProjected([(row, false, true)], Resolve, "same", out var noop).Succeeded
            && noop.Length == 0 && save.SavedCount == 1, "already applied is not undoable");
        save.SaveResult = false;
        Assert(!editor.ApplyProjected([(row, true, false)], Resolve, "undo", out var failed).Succeeded
            && failed.Length == 0 && !live.Enabled, "failed undo rolls back without a new undo record");
        save.SaveResult = true;
        Assert(editor.ApplyProjected([(row, true, false)], Resolve, "retry", out _).Succeeded && live.Enabled,
            "the same undo can be retried");
    }

    private static void SuccessfulToggleClearsPendingSave()
    {
        var task = new TaskConfig { Enabled = true };
        var saveHost = new SaveHost { SaveResult = true };
        var toggleHost = new ToggleHost(task);
        var applier = new ApplyTaskToggles(toggleHost, new ConfigSaveCoordinator(saveHost));

        var result = applier.Apply(new[] { new TaskToggleChange(task, false, true) }, "toggle-success");

        Assert(result.Succeeded, "a successful toggle should report success");
        Assert(!task.Enabled, "the requested enabled value should be applied");
        Assert(saveHost.ClearCount == 1, "successful edits clear the pending auto-save state once");
        Assert(saveHost.SavedCount == 1, "successful edits save once");
        Assert(saveHost.Events.SequenceEqual(new[] { "set:true", "set:false", "save", "clear" }),
            "apply, release, save and clear must retain their legacy order");
    }

    private static void FailedSaveRollsBackToggle()
    {
        var task = new TaskConfig { Enabled = true };
        var saveHost = new SaveHost { SaveResult = false };
        var toggleHost = new ToggleHost(task);
        var applier = new ApplyTaskToggles(toggleHost, new ConfigSaveCoordinator(saveHost));

        var result = applier.Apply(new[] { new TaskToggleChange(task, false, true) }, "toggle-failure");

        Assert(!result.Succeeded && result.FailureReason == TaskToggleFailureReason.SaveRejected,
            "a failed save should return a save rejection");
        Assert(result.SaveResult.FailureStage == ConfigEditFailureStage.Save,
            "a failed save should retain the save failure stage after rollback");
        Assert(task.Enabled, "a failed save should restore the previous toggle value");
        Assert(saveHost.ClearCount == 0, "a failed save must leave auto-save retry state intact");
        Assert(saveHost.Failures.Contains("task-edit.task-toggle-rejected"),
            "a failed save should retain the legacy rejection diagnostic");
    }

    private static void ValidationOrderMatchesLegacyEntryPoint()
    {
        var task = new TaskConfig { Enabled = true };
        var saveHost = new SaveHost { SaveResult = true };
        var toggleHost = new ToggleHost(task) { IsRunning = true };
        var applier = new ApplyTaskToggles(toggleHost, new ConfigSaveCoordinator(saveHost));

        var running = applier.Apply(new[] { new TaskToggleChange(task, false, true) }, "toggle-running");
        Assert(running.FailureReason == TaskToggleFailureReason.Running, "running must be checked first");
        Assert(saveHost.SavedCount == 0 && task.Enabled, "running rejection must not apply or save");

        toggleHost.IsRunning = false;
        toggleHost.IsFinish = true;
        var finish = applier.Apply(new[] { new TaskToggleChange(task, false, true) }, "toggle-finish");
        Assert(finish.FailureReason == TaskToggleFailureReason.InvalidTask,
            "finish tasks must be rejected as invalid targets");
        Assert(saveHost.SavedCount == 0 && task.Enabled, "invalid target rejection must not save");
    }

    private static void ConfigReentryIsRejectedBeforeApply()
    {
        var saveHost = new SaveHost { IsApplyingConfig = true };
        var coordinator = new ConfigSaveCoordinator(saveHost);
        var applied = false;

        var result = coordinator.TrySaveEdit("test-edit", "config-busy", () => applied = true, () => { });

        Assert(!result.Succeeded && result.FailureStage == ConfigEditFailureStage.ConfigInProgress,
            "config reentry should return a distinct failure stage");
        Assert(!applied && saveHost.SavedCount == 0, "config reentry must not apply or save");
    }

    private static void LaterEditsAndRetriedVersionsSurviveStaleCompletions()
    {
        var state = new ConfigAutoSaver();
        Assert(state.DelayMs == 600 && state.MarkDirty("first") && state.MarkDirty(), "each edit resets the 600 ms timer");
        var first = state.BeginPending()!;
        Assert(first.Version == 2 && !state.MarkDirty() && !state.BeginApply(), "normalization must not enqueue a save");
        state.MarkEdited("later");
        state.EndApply(first, succeeded: true);
        Assert(state.SavedVersion == first.Version && state.HasPending && state.Correlation == "later",
            "a newer edit survives the older successful write");

        var failed = state.BeginPending()!;
        state.EndApply(failed, succeeded: false);
        var retry = state.BeginPending()!;
        state.EndApply(failed, succeeded: true);
        Assert(state.IsApplying && failed.Version == retry.Version && retry.Version > first.Version,
            "a delayed completion cannot complete a new attempt for the same version");
        state.EndApply(retry, succeeded: true);
        Assert(!state.HasPending && !state.IsApplying && state.Correlation is null && state.SavedVersion == retry.Version,
            "the correct completion confirms exactly the retry version");
    }

    private static void CallbackFailureDoesNotRollBackOrReenter()
    {
        var state = new ConfigAutoSaver();
        state.MarkDirty("old");
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        var coordinator = new ConfigSaveCoordinator(host);
        var rolledBack = false;
        var nestedApplied = false;
        var callbacks = 0;
        var reentered = true;
        host.ConfigSavedHandlers = () => throw new InvalidOperationException("subscriber");
        host.ConfigSavedHandlers += () =>
        {
            callbacks++;
            reentered = coordinator.TrySaveEdit("nested", "id", () => nestedApplied = true, () => { }).Succeeded
                || coordinator.SaveNow(announce: false) || coordinator.ApplyPending();
            state.MarkDirty("new");
        };

        var subscriberErrors = 0;
        var previousObserver = FailureLog.FailureObserver;
        FailureLog.FailureObserver = (operation, _, _) =>
        {
            if (operation == "config.saved-subscriber") subscriberErrors++;
        };
        ConfigEditResult result;
        try { result = coordinator.TrySaveEdit("edit", "explicit", () => { }, () => rolledBack = true, syncStartup: false); }
        finally { FailureLog.FailureObserver = previousObserver; }
        Assert(result.Succeeded && !rolledBack && !reentered && !nestedApplied && callbacks == 1,
            "only one write and one publication occur despite nested saves and a throwing subscriber");
        Assert(host.SavedCount == 1 && !host.SyncStartup && !host.Announce && subscriberErrors == 1,
            "the subscriber failure is reported separately and the startup opt-out is preserved");
        Assert(state.HasPending && state.Correlation == "new" && host.ClearCount == 0,
            "a subscriber edit is retained independently of the published edit");
        host.ConfigSavedHandlers = null;
        Assert(coordinator.ApplyPending() && host.SavedCount == 2 && host.LastCorrelation == "new" && host.SyncStartup,
            "the next tick writes the latest version and honors normal startup policy");
        Assert(coordinator.ApplyPending() && host.SavedCount == 2, "a stale timer must not rewrite a saved version");
    }

    private static void SaveFailureKeepsOnlyRetryableChanges()
    {
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state };
        var coordinator = new ConfigSaveCoordinator(host);
        var value = false;
        var rejected = coordinator.TrySaveEdit("edit", "rolled-back", () => value = true, () => value = false);
        Assert(!rejected.Succeeded && !value && !state.HasPending, "do not schedule a rolled-back edit");
        state.MarkDirty("previous");
        host.OnSave = () => throw new IOException("write");
        rejected = coordinator.TrySaveEdit("edit", "failed", () => value = true, () => value = false);
        Assert(rejected.FailureStage == ConfigEditFailureStage.Save && !value && state.HasPending && state.Correlation == "previous",
            "an unrelated pending change survives a failed edit");
        Assert(!coordinator.ApplyPending(flush: true) && host.SavedCount == 3 && state.HasPending && !state.IsApplying,
            "a failed exit flush stops after one attempt");
        host.OnSave = null;
        host.SaveResult = true;
        Assert(state.MarkDirty() && coordinator.ApplyPending() && host.LastCorrelation == "previous" && !state.HasPending,
            "a new edit lets the timer retry with the original diagnostic ID");
        host.SaveResult = false;
        Assert(!coordinator.SaveNow(announce: true, correlation: "manual") && host.Announce && state.HasPending,
            "manual save retains changes even without an earlier timer");
        host.SaveResult = true;
        Assert(coordinator.ApplyPending(flush: true) && host.LastCorrelation == "manual" && !state.HasPending,
            "exit can retry the failed manual write");
    }

    private static void ExitFlushIsBounded()
    {
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        var coordinator = new ConfigSaveCoordinator(host);
        host.ConfigSavedHandlers = () =>
        {
            state.MarkDirty();
            coordinator.ApplyPending(flush: true);
        };
        Assert(coordinator.SaveNow(announce: true) && host.SavedCount == 2 && state.HasPending,
            "reentrant exit gets a single follow-up write and never loops on a persistent subscriber");
        Assert(host.Failures.Contains("config.flush-pending"), "remaining edits are diagnosed");
        host.ConfigSavedHandlers = null;
        Assert(coordinator.ApplyPending(flush: true) && !state.HasPending && host.SavedCount == 3,
            "a later explicit flush drains the retained version");
    }

    private static void CommitAndRollbackRunOnOwnerThread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var owner = 0;
        var calls = new List<int>();
        void Record() => calls.Add(Environment.CurrentManagedThreadId);
        var host = new SaveHost { AutoSaver = new ConfigAutoSaver(), SaveResult = true, OnSave = Record, ConfigSavedHandlers = Record };
        var coordinator = new ConfigSaveCoordinator(host);
        using var work = new System.Collections.Concurrent.BlockingCollection<Action>();
        var thread = new Thread(() =>
        {
            owner = Environment.CurrentManagedThreadId;
            foreach (var item in work.GetConsumingEnumerable()) item();
        }) { IsBackground = true };
        thread.Start();
        try
        {
            host.Dispatch = action =>
            {
                var done = new System.Threading.Tasks.TaskCompletionSource();
                work.Add(() =>
                {
                    try { action(); done.SetResult(); }
                    catch (Exception error) { done.SetException(error); }
                });
                done.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            };
            Assert(coordinator.TrySaveEdit("edit", "first", Record, Record).Succeeded, "owner must apply, save and publish");
            host.SaveResult = false;
            Assert(!coordinator.TrySaveEdit("edit", "second", Record, Record).Succeeded, "owner must roll back failure");
            Assert(owner != caller && calls.Count == 6 && calls.All(id => id == owner), "all callbacks run on the owner thread");
            host.Dispatch = _ => throw new InvalidOperationException("closed");
            Assert(!coordinator.TrySaveEdit("edit", "closed", Record, Record).Succeeded && calls.Count == 6,
                "a closed dispatcher must not execute the edit on the caller thread");
        }
        finally
        {
            work.CompleteAdding();
            Assert(thread.Join(TimeSpan.FromSeconds(5)), "owner test thread should stop");
        }
    }

    private static void DeferredEditSurvivesRejectedDispatchAndExit()
    {
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        var coordinator = new ConfigSaveCoordinator(host);
        state.DeferEdit();
        host.Dispatch = _ => throw new InvalidOperationException("closed");
        Assert(!coordinator.ApplyPending(flush: true) && host.SavedCount == 0,
            "a rejected dispatch must not write from a background thread");
        host.Dispatch = null;
        host.OnSave = () =>
        {
            if (host.SavedCount == 1) state.DeferEdit();
        };
        Assert(coordinator.ApplyPending(flush: true) && host.SavedCount == 2 && !state.HasPending,
            "exit consumes the queued edit and the edit received during the first save");
        Assert(!state.AcceptDeferredEdit() && coordinator.ApplyPending() && host.SavedCount == 2,
            "the dispatcher callback arriving after exit cannot create an extra write");
    }

    private static void AnnouncedEditPreservesRollbackAndStartupPolicy()
    {
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state };
        var coordinator = new ConfigSaveCoordinator(host);
        var changed = false;
        var result = coordinator.TrySaveAnnouncedEdit("fallback", "aa55", () => changed = true, () => changed = false);
        Assert(!result.Succeeded && !changed && !state.HasPending && host.Announce && host.SyncStartup,
            "capture fallback announces save failures and rolls back before switching connections");
        host.SaveResult = true;
        result = coordinator.TrySaveAnnouncedEdit("fallback", "aa56", () => changed = true, () => changed = false);
        Assert(result.Succeeded && changed && host.Announce && host.SyncStartup && host.SavedCount == 2,
            "capture fallback retains the original startup policy and saves only once per attempt");
    }

    private static void UpdateRestoresAfterThrowingSubscriber()
    {
        var channel = new RdpChannel { Id = "west" };
        var task = new TaskConfig { ChannelId = channel.Id, Name = "old", Enabled = true, ScriptPath = "old.cmd" };
        var next = task.Clone();
        next.Name = "new";
        next.Enabled = false;
        next.ScriptPath = "new.cmd";
        var notified = false;
        task.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(TaskConfig.Name) || task.Name != "old") return;
            notified = true;
            throw new InvalidOperationException("restore notification");
        };
        var host = new SaveHost { SaveResult = false };
        var writer = new ConfigSaveCoordinator(host);
        var edits = new TaskListEdits(new List<TaskConfig> { task }, [channel], (apply, rollback) =>
            writer.TrySaveEdit("edit", "fixture", apply, rollback).Succeeded);
        Assert(!edits.Update(channel, task, next) && notified && task.Name == "old" && task.Enabled &&
            task.ScriptPath == "old.cmd", "throwing rollback callback cannot leave a partially edited task");
    }

    private static void LockedFileAndLegacyConfigRoundTrip()
    {
        using var fixture = new RunnerFixture();
        var path = Path.Combine(fixture.Path, "config.json");
        const string legacy = """
            {
              "windows_startup": true,
              "rdp": { "channels": [{ "id": "west", "user": "fixture" }] },
              "tasks": [
                { "name": "first", "order": 2, "channel_id": "west", "script_path": "first.cmd",
                  "game_window_keywords": ["fixture-game"], "start_process": "fixture.exe" },
                { "name": "other", "order": 1, "channel_id": "west", "script_path": "second.cmd" }
              ]
            }
            """;
        File.WriteAllText(path, legacy);
        var manager = new ConfigManager(path);
        var config = manager.LoadExisting();
        var original = config.Tasks;
        var tasks = original.ToList();
        var first = tasks.Single(task => task.Name == "first");
        var children = tasks.Select(task => (Task: task, Before: task.Subtasks)).ToArray();
        first.Order = 90;
        tasks.Single(task => task.Name == "other").Order = 40;
        var orders = tasks.Select(task => task.Order).ToArray();
        var state = new ConfigAutoSaver();
        var host = new SaveHost { AutoSaver = state, SaveResult = true };
        var coordinator = new ConfigSaveCoordinator(host);
        var startupCalls = 0;
        var notifications = 0;
        host.OnSave = () => ConfigFileCommit.Write(config, tasks, manager, host.LastCorrelation!,
            host.SyncStartup ? () => startupCalls++ : null, out _);
        host.ConfigSavedHandlers = () => { notifications++; throw new InvalidOperationException("refresh"); };
        FailureLog.Configure(fixture.LogDir, fixture.LogDir);
        try
        {
            state.MarkDirty("abcd1234");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var result = coordinator.TrySaveEdit("edit", "bcde1234", () => first.Enabled = false,
                    () => first.Enabled = true, syncStartup: false);
                Assert(result.FailureStage == ConfigEditFailureStage.Save && first.Enabled && notifications == 0,
                    "an actual failed replacement rolls back the edit without publishing");
                Assert(ReferenceEquals(config.Tasks, original) && tasks.Select(task => task.Order).SequenceEqual(orders),
                    "failed normalization restores the exact original task list and all task orders");
                Assert(children.Any(item => item.Task.IsFinishTask) &&
                    children.All(item => ReferenceEquals(item.Before, item.Task.Subtasks)),
                    "failed saves cannot replace unrelated child collections");
                Assert(File.ReadAllText(path) == legacy && startupCalls == 0 && state.Correlation == "abcd1234",
                    "the original file and the earlier pending save survive a failed explicit edit");
            }
            Assert(coordinator.ApplyPending(flush: true) && startupCalls == 1 && notifications == 1 && !state.HasPending,
                "the pending version is written on exit despite the failed subscriber");
            var loaded = new ConfigManager(path).LoadExisting();
            var scripts = loaded.Tasks.Where(task => !task.IsFinishTask).ToArray();
            Assert(loaded.WindowsStartup && loaded.UpdateChannel == UpdateChannels.Stable
                && loaded.UpdateProxyMode == UpdateProxyModes.System && !loaded.Rdp.UuSessionFixEnabled,
                "explicit startup choice and defaults for missing fields survive restart");
            Assert(scripts.Select(task => task.Name).SequenceEqual(new[] { "other", "first" })
                && scripts.All(task => task.ChannelId == "west") && scripts[1].ScriptPath == "first.cmd"
                && scripts[1].LauncherProcess == "fixture.exe" && scripts[1].WindowKeywords.SequenceEqual(new[] { "fixture-game" }),
                "old task keys, references and normalized order survive an actual save and reload");
            Assert(coordinator.TrySaveEdit("edit", "cdef1234", () => config.UpdateChannel = UpdateChannels.Beta,
                () => config.UpdateChannel = UpdateChannels.Stable, syncStartup: false).Succeeded,
                "a subscriber exception cannot undo a successful explicit file replacement");
            Assert(config.UpdateChannel == UpdateChannels.Beta && manager.LoadExisting().UpdateChannel == UpdateChannels.Beta
                && startupCalls == 1 && notifications == 2 && !Directory.EnumerateFiles(fixture.Path, "*.tmp").Any(),
                "explicit values round-trip without additional startup calls or orphaned attempts");
        }
        finally { FailureLog.Configure(null); }
    }

    private sealed class SaveHost : IConfigSaveHost
    {
        public ConfigAutoSaver? AutoSaver { get; init; }
        public Action? ConfigSavedHandlers { get; set; }
        public Action? OnSave { get; set; }
        public Action<string>? OnPreference { get; set; }
        public void WritePreferences(string correlation) => OnPreference!(correlation);
        public Action<Action>? Dispatch { get; set; }
        public bool SyncStartup { get; private set; }
        public bool Announce { get; private set; }
        public string? LastCorrelation { get; private set; }
        public bool IsApplyingConfig { get; set; }
        public bool SaveResult { get; set; }
        public int SavedCount { get; private set; }
        public int ClearCount { get; private set; }
        public List<string> Events { get; } = new();
        public List<string> Failures { get; } = new();

        public void RunOnConfigThread(Action action, string? correlation)
        {
            if (Dispatch is null) action();
            else Dispatch(action);
        }

        public void SetApplyingConfig(bool applying)
        {
            IsApplyingConfig = applying;
            Events.Add("set:" + applying.ToString().ToLowerInvariant());
        }

        public bool SaveConfigNow(bool announce, string? correlation, bool syncStartup)
        {
            SavedCount++;
            Events.Add("save");
            Announce = announce;
            SyncStartup = syncStartup;
            LastCorrelation = correlation;
            OnSave?.Invoke();
            return SaveResult;
        }

        public void ClearAutoSave()
        {
            ClearCount++;
            Events.Add("clear");
        }

        public void WriteFailure(string operation, Exception? error, string? correlation, bool warning) =>
            Failures.Add(operation);
    }

    private sealed class ToggleHost : ITaskToggleHost
    {
        private readonly TaskConfig _task;

        public ToggleHost(TaskConfig task) => _task = task;

        public bool IsRunning { get; set; }
        public bool IsApplyingConfig { get; set; }
        public bool IsFinish { get; set; }

        public bool ContainsTask(TaskConfig task) => ReferenceEquals(task, _task);

        public bool IsFinishTask(TaskConfig task) => IsFinish;

        public void WriteValidationFailure(string operation, string correlation, int observations) { }

        public void WriteRestoreFailure(Exception error, string correlation) =>
            throw new InvalidOperationException("restore failure was not expected", error);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
