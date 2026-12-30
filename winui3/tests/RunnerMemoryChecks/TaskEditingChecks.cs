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
        PreferenceWritesPreservePendingTasks();
        ConfigReentryIsRejectedBeforeApply();
        LaterEditsAndRetriedVersionsSurviveStaleCompletions();
        CallbackFailureDoesNotRollBackOrReenter();
        SaveFailureKeepsOnlyRetryableChanges();
        ExitFlushIsBounded();
        CommitAndRollbackRunOnOwnerThread();
        DeferredEditSurvivesRejectedDispatchAndExit();
        AnnouncedEditPreservesRollbackAndStartupPolicy();
        NewChannelPortsFollowFileCommit();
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
        host.OnSave = () => ConfigFileCommit.Write(config, manager, host.LastCorrelation!, null, out _);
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

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
