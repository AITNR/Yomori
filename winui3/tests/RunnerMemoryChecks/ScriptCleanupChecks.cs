using Yomori.Services;
using Yomori.Models;
using Outcome = Yomori.Services.ScriptRunner.RunOutcome;
using ProcessIdentity = Yomori.Services.ScriptRunner.ProcessIdentity;
using SubtaskRun = Yomori.Services.Scripting.ScriptSubtaskService.SubtaskRun;

internal static class ScriptCleanupChecks
{
    public static Task Run()
    {
        using var fixture = new RunnerFixture();
        FailureLog.Configure(fixture.LogDir, fixture.LogDir);
        try
        {
            var exited = Stop("aa000001", () => 0, confirmed: true);
            var nonzero = Stop("aa000002", () => 17, confirmed: true);
            var running = Stop("aa000003", () => null, confirmed: false);
            var unreadable = Stop("aa000004", () => throw new InvalidOperationException("poll"), confirmed: false);
            var exitedAfterError = Stop("aa000005", () => 23, confirmed: true, throwOnTerminate: true);
            var stillRunning = Stop("aa000006", () => null, confirmed: false, throwOnTerminate: true);
            CheckVerification(exited, unreadable);
            CheckTaskOwnership();
            CheckFrozenTargets();
            CheckIncompleteEvidence();
            CheckCompleteEmptyAndManualScope();
            CheckWindowEvidenceAndSessionIsolation();
            CheckCleanupPlanAndExactNames();
            CheckFirstWindowRefreshEvidence();
            CheckTaskProcessScopeIntegration();
            CheckParentSubtaskRun();
            CheckOkWorkerSelection();
            CheckManualStopVerification();

            var cleanup = new ScriptRunner.TaskCleanup();
            cleanup.Record(exited);
            cleanup.Record(nonzero);
            cleanup.Record(exitedAfterError);
            Check(cleanup.Failure is null, "A final exit code confirms cleanup even if termination threw.");
            Expect(cleanup, Outcome.Continue, false, Outcome.Continue);
            Expect(cleanup, Outcome.StopAll, false, Outcome.StopAll);
            Expect(cleanup, Outcome.StopRequested, false, Outcome.StopRequested);
            Expect(cleanup, Outcome.Continue, true, Outcome.StopRequested);
            Expect(cleanup, Outcome.StopAll, true, Outcome.StopRequested);

            cleanup.Record(running);
            Check(cleanup.Failure == running, "Missing exit evidence must be recorded immediately.");
            cleanup.Record(unreadable);
            cleanup.Record(exited);
            cleanup.Record(stillRunning);
            foreach (var original in Enum.GetValues<Outcome>())
            {
                Expect(cleanup, original, false, Outcome.CleanupUnconfirmed);
                Expect(cleanup, original, true, Outcome.CleanupUnconfirmed);
            }

            var next = new ScriptRunner.TaskCleanup();
            Check(next.Failure is null, "A new task inherited a previous cleanup failure.");
            Expect(next, Outcome.Continue, false, Outcome.Continue);
            next.Check("verify", "aa000007", () => unreadable);
            Expect(next, Outcome.Continue, false, Outcome.CleanupUnconfirmed);
            Check(next.Failure == unreadable && cleanup.Failure == running,
                "Later results, resolution and other tasks must preserve each task's first failure.");
            return Task.CompletedTask;
        }
        finally { FailureLog.Configure(null); }
    }

    private static void CheckParentSubtaskRun()
    {
        var task = ScriptTask("parent", @"C:\scripts\fixture.cmd");
        task.Subtasks = [new SubtaskConfig { Enabled = true }];
        var messages = new List<string>();
        using var parentStop = new CancellationTokenSource();
        var cleanup = new ScriptRunner.TaskCleanup();
        var normalJoined = false;
        using (var run = new SubtaskRun(parentStop.Token))
        {
            run.StartWorker((clock, token) =>
            {
                Check(clock.IsRunning && !token.IsCancellationRequested,
                    "The child worker receives the parent's start-relative clock and local token.");
                normalJoined = true;
                return Task.CompletedTask;
            });
            run.JoinWorker(task, Outcome.Continue, cleanup, () => false, "ab000001", messages.Add);
            Check(normalJoined && cleanup.Failure is null && messages.Count == 0,
                "A normally completed parent joins its worker without cancellation or a skip message.");
        }

        var canceledJoined = false;
        using (var run = new SubtaskRun(parentStop.Token))
        {
            run.StartWorker(async (_, token) =>
            {
                var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => wake.TrySetResult(true));
                await wake.Task.WaitAsync(TimeSpan.FromSeconds(5));
                canceledJoined = token.IsCancellationRequested;
            });
            run.JoinWorker(task, Outcome.StopAll, cleanup, () => false, "ab000002", messages.Add);
            Check(canceledJoined && cleanup.Failure is null && !parentStop.IsCancellationRequested,
                "Parent outcome cancellation joins its own worker without canceling the whole runner.");
        }

        var failing = new ScriptRunner.TaskCleanup();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinedAfterCancelFailure = false;
        using (var run = new SubtaskRun(parentStop.Token))
        {
            run.StartWorker(async (_, token) =>
            {
                var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var fault = token.Register(() =>
                {
                    wake.TrySetResult(true);
                    throw new InvalidOperationException("cancel callback fixture");
                });
                ready.TrySetResult(true);
                await wake.Task.WaitAsync(TimeSpan.FromSeconds(5));
                joinedAfterCancelFailure = true;
                throw new InvalidOperationException("join fixture");
            });
            ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            run.JoinWorker(task, Outcome.StopAll, failing, () => false, "ab000003", messages.Add);
            Check(joinedAfterCancelFailure && failing.Failure == new ScriptRunner.CleanupResult(false, "取消子任务", "ab000003"),
                "A cancel failure must still join the faulted worker and keep the first failure.");
        }

        var sticky = new ScriptRunner.TaskCleanup();
        var first = new ScriptRunner.CleanupResult(false, "earlier cleanup", "ab000004");
        sticky.Record(first);
        var stickyCanceled = false;
        using (var run = new SubtaskRun(parentStop.Token))
        {
            run.StartWorker(async (_, token) =>
            {
                var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => wake.TrySetResult(true));
                await wake.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stickyCanceled = token.IsCancellationRequested;
                throw new InvalidOperationException("late worker fixture");
            });
            run.JoinWorker(task, Outcome.Continue, sticky, () => false, "ab000005", messages.Add);
            Check(stickyCanceled && sticky.Failure == first,
                "A prior cleanup failure cancels and joins even on Continue, without changing the failure.");
        }

        using (var run = new SubtaskRun(parentStop.Token))
        {
            run.JoinWorker(task, Outcome.Continue, cleanup, () => true, "ab000006", messages.Add);
            Check(messages.Count == 0, "An explicitly stopped parent does not emit a skipped-subtask message.");
            run.JoinWorker(task, Outcome.Continue, cleanup, () => false, "ab000006", messages.Add);
            Check(messages.Count == 1, "Enabled subtasks that never started retain the original skip message.");
        }
        using (var run = new SubtaskRun(parentStop.Token))
        {
            parentStop.Cancel();
            var linkedStop = false;
            run.StartWorker((_, token) => { linkedStop = token.IsCancellationRequested; return Task.CompletedTask; });
            run.JoinWorker(task, Outcome.Continue, cleanup, () => true, "ab000007", messages.Add);
            Check(linkedStop && cleanup.Failure is null,
                "The actual runner stop cancellation reaches a newly started child worker.");
        }
    }

    private static void CheckManualStopVerification()
    {
        var exited = new FakeProcess(() => 17, false);
        var unknown = new FakeProcess(() => null, false);
        var later = new FakeProcess(() => 0, false);
        var reports = new List<int>();
        var complete = Yomori.Services.Scripting.ScriptManualStopVerification.VerifyDirectExit(
            new[] { exited, unknown, later }, true, p => p.Poll(), reports.Add);
        Check(!complete && reports.SequenceEqual(new[] { unknown.Pid }) &&
              new[] { exited, unknown, later }.All(p => p.Calls.SequenceEqual(new[] { "Poll" })),
            "An unknown exit must prevent success, without skipping other tracked handles or terminating them.");
        Check(!Yomori.Services.Scripting.ScriptManualStopVerification.VerifyDirectExit(
            new[] { exited }, false, p => p.Poll(), reports.Add),
            "Later verified exit cannot clear prior incomplete ownership.");
        var messages = new List<string>();
        var described = 0;
        var failed = Yomori.Services.Scripting.ScriptManualStopVerification.ReportCleanupResult(
            "manual", true, false, 0, () => { described++; return "unknown"; }, "aa000010", messages.Add);
        Check(!failed.Confirmed && failed.Stage == "manual" && failed.Correlation == "aa000010" && described == 1,
            "An empty but incomplete final snapshot is not a successful cleanup.");
        var leftover = Yomori.Services.Scripting.ScriptManualStopVerification.ReportCleanupResult(
            "manual", true, true, 1, () => { described++; return "leftover"; }, "aa000011", messages.Add);
        Check(!leftover.Confirmed && described == 2, "A complete snapshot with survivors must fail.");
        var success = Yomori.Services.Scripting.ScriptManualStopVerification.ReportCleanupResult(
            "manual", true, true, 0, () => throw new InvalidOperationException("unexpected leftover formatting"),
            "aa000012", messages.Add);
        Check(success.Confirmed && messages.Count == 3, "Only fully verified empty scope succeeds, with one result message.");
    }

    private static void CheckOkWorkerSelection()
    {
        // Fixed clock and fake monitored handle, without system process access.
        var fake = new FakeProcess(() => throw new InvalidOperationException("unexpected poll"), false);
        var steps = new List<string>();
        var now = 0.0;
        var canceled = false;
        var probes = 0;
        var worker = Yomori.Services.Scripting.ScriptLaunchConfirmation.WaitForOkWorker(
            () => now, () => canceled, () =>
            {
                steps.Add("probe");
                if (++probes != 2) return null;
                canceled = true; // Preserve the existing handoff even if stop arrives during that successful probe.
                return fake;
            }, () => steps.Add("observed"), ms =>
            {
                Check(ms == 100, "OK relay polling interval must not change.");
                steps.Add("wait");
                now += 0.1;
            });
        Check(ReferenceEquals(fake, worker) && fake.Calls.Count == 0,
            "The probe returns the exact handle without polling, disposing or terminating it.");
        Check(steps.SequenceEqual(new[] { "probe", "observed", "wait", "probe", "observed" }),
            "Each probe ends its observation before wait or return.");

        var none = Yomori.Services.Scripting.ScriptLaunchConfirmation.WaitForOkWorker(
            () => now, () => true, () => throw new InvalidOperationException("probe after stop"),
            () => throw new InvalidOperationException("observation after stop"),
            _ => throw new InvalidOperationException("wait after stop"));
        Check(none is null, "An already interrupted wait must not probe.");

        now = 9.99;
        probes = 0;
        none = Yomori.Services.Scripting.ScriptLaunchConfirmation.WaitForOkWorker(
            () => now, () => false, () => { probes++; return null; }, () => { }, _ => now = 10.0);
        Check(none is null && probes == 1, "The 10-second boundary stops further probes.");

        now = 0;
        canceled = false;
        probes = 0;
        none = Yomori.Services.Scripting.ScriptLaunchConfirmation.WaitForOkWorker(
            () => now, () => canceled, () => { probes++; return null; }, () => { },
            _ => canceled = true);
        Check(none is null && probes == 1, "Cancellation is re-evaluated after an interrupted wait.");
    }

    // Fixed UTC FILETIME values keep identity and ancestry checks independent of the host clock.
    private const long LaunchedAt = 134_000_000_000_000_000L;
    private static readonly ProcessIdentity Root = new(101, LaunchedAt + 10, 7, "Launcher.exe");
    private static readonly ProcessIdentity Game = new(102, LaunchedAt + 20, 7, "GameClient.exe");

    private static void CheckTaskOwnership()
    {
        var previousRoot = Root with { Pid = 91, Created = LaunchedAt - 20 };
        var retained = Game with { Pid = 92, Created = LaunchedAt - 10 };
        var previous = new ScriptRunner.TaskProcessTracker([1], true, LaunchedAt - 30, Root.SessionId);
        Check(previous.Register(previousRoot) && previous.Observe(retained, previousRoot),
            "The previous task must own the game it will leave running.");

        var baseline = Game with { Pid = 93 };
        var tracker = new ScriptRunner.TaskProcessTracker([retained.Pid, baseline.Pid], true, LaunchedAt, Root.SessionId);
        Check(!tracker.Register(Root with { Created = LaunchedAt - 1 }), "A pre-launch root was registered.");
        Check(tracker.Register(Root) && tracker.Observe(Game, Root), "Current launcher and game were rejected.");
        Check(!tracker.Register(Root with { Pid = 201 }), "A second root extended this task.");
        Check(!tracker.Observe(retained, previousRoot), "The previous task leaked into this task.");
        Check(!tracker.Observe(baseline, Root), "A baseline PID was reclaimed after launch.");
        Check(!tracker.Observe(Game with { Pid = 103 }, Root with { Pid = 203 }),
            "A same-name game with an unrelated parent was claimed.");
        Check(!tracker.Observe(Game with { Pid = 104, SessionId = 8 }, Root), "A different session was claimed.");
        Check(!tracker.Observe(Game with { Pid = 105, Created = Root.Created - 1 }, Root),
            "A game older than its parent was claimed.");
        Check(!tracker.Observe(Game with { Pid = 106 }, Root with { Created = Root.Created + 1 }),
            "A reused parent PID extended the task tree.");
        Check(!tracker.Observe(Game with { Pid = 108 }, Root with { SessionId = 8 }),
            "A different parent session extended the task tree.");
        Check(!tracker.Observe(Game with { Pid = 109 }, Root with { ImageName = "Other.exe" }),
            "A different parent image extended the task tree.");
        Check(!tracker.Observe(Game with { Created = Game.Created + 1 }, Root),
            "A different process replaced the tracked game at its PID.");
        Check(tracker.Owns(Root) && tracker.Owns(Game) &&
              !tracker.Owns(Game with { SessionId = Root.SessionId + 1 }) &&
              tracker.SessionId == Root.SessionId,
            "Task identity ownership accepted a different session or lost its session.");

        var targets = tracker.Snapshot(_ => true, true, true);
        StopLive(targets, "ownership", "ab000010", _ => false, true, Root, Game);
        CheckIdentities(previous.Snapshot(_ => true, false, true), retained);
    }

    private static void CheckIdentities(ScriptRunner.CleanupTargets targets, params ProcessIdentity[] expected)
    {
        var actual = targets.Identities.OrderBy(id => id.Pid).ToArray();
        Check(actual.SequenceEqual(expected.OrderBy(id => id.Pid)),
            $"Expected [{string.Join(", ", expected.AsEnumerable())}], got [{string.Join(", ", actual.AsEnumerable())}].");
    }

    private static void CheckFrozenTargets()
    {
        var tracker = new ScriptRunner.TaskProcessTracker([1], true, LaunchedAt, Root.SessionId);
        Check(tracker.Register(Root) && tracker.Observe(Game, Root), "Missing live game for cleanup.");
        var helper = Game with { Pid = 110, ImageName = "Updater.exe" };
        Check(tracker.Observe(helper, Root), "Missing non-matching child for snapshot filtering.");
        int? windowOwner = Game.Pid;
        var matchCalls = 0;
        var window = tracker.Snapshot(id => { matchCalls++; return id.Pid == windowOwner; }, false, true);
        var fuzzy = tracker.Snapshot(id => id.ImageName.Contains("Game", StringComparison.OrdinalIgnoreCase), false, true);
        var before = matchCalls;
        windowOwner = null;
        var late = Game with { Pid = 107, Created = Game.Created + 1 };
        Check(tracker.Observe(late, Root), "Missing later same-name process.");
        Check(window.Complete && fuzzy.Complete, "Valid window and substring matches must have complete evidence.");

        var cleanup = new ScriptRunner.TaskCleanup();
        var first = StopLive(window, "window", "ab000001", _ => true, false, Game);
        cleanup.Record(first);
        cleanup.Record(StopLive(fuzzy, "substring", "ab000002", _ => true, false, Game));
        cleanup.Record(StopLive(fuzzy, "unknown", "ab000003", _ => null, false, Game));
        cleanup.Record(StopLive(fuzzy, "exited", "ab000004", _ => false, true, Game));
        Check(before > 0 && matchCalls == before, "A vanished window was queried again after the snapshot.");
        Check(cleanup.Failure == first, "Later cleanup evidence replaced the first failed window verification.");
        Expect(cleanup, Outcome.Continue, false, Outcome.CleanupUnconfirmed);
        Expect(cleanup, Outcome.StopAll, true, Outcome.CleanupUnconfirmed);

        var all = tracker.Snapshot(_ => true, true, true);
        StopLive(all, "multiple", "ab000005", id => id == Game, false, Root, Game, helper, late);
        CheckIdentities(window, Game);
        CheckIdentities(fuzzy, Game);
        CheckUnavailableTarget(fuzzy, Game with { Created = Game.Created + 1 }, "ab000006");
        CheckUnavailableTarget(fuzzy, null, "ab000007");

        var empty = tracker.Snapshot(_ => false, false, true);
        Check(empty.Complete, "A complete negative match was marked incomplete.");
        StopLive(empty, "no-match", "ab000012", _ => false, false);

        var duplicates = new List<ProcessIdentity> { Game, Game };
        var once = new ScriptRunner.CleanupTargets(duplicates, true);
        duplicates.Clear();
        StopLive(once, "duplicate", "ab000011", _ => false, true, Game);
    }

    private static ScriptRunner.CleanupResult StopLive(ScriptRunner.CleanupTargets targets, string stage,
        string correlation, Func<ProcessIdentity, bool?> after, bool confirmed, params ProcessIdentity[] expected)
    {
        CheckIdentities(targets, expected);
        var order = targets.Identities.ToArray();
        var calls = new List<(string Action, ProcessIdentity Target)>();
        var terminated = new HashSet<ProcessIdentity>();
        bool? Probe(ProcessIdentity id)
        {
            calls.Add(("probe", id));
            return terminated.Contains(id) ? after(id) : true;
        }
        void Terminate(ProcessIdentity id)
        {
            calls.Add(("terminate", id));
            terminated.Add(id);
        }

        var result = ScriptRunner.TaskCleanupService.Stop(targets, Probe, Terminate, stage, correlation);
        // The entire termination pass must finish before the same frozen identities are checked again.
        var expectedCalls = order.SelectMany(id => new[] { ("probe", id), ("terminate", id) })
            .Concat(order.Select(id => ("probe", id)));
        Check(calls.SequenceEqual(expectedCalls),
            $"{stage} changed the identity or call sequence: [{string.Join(", ", calls)}].");
        Check(result == new ScriptRunner.CleanupResult(confirmed, stage, correlation),
            $"{stage} expected confirmed={confirmed} with correlation {correlation}, got {result}.");
        return result;
    }

    private static void CheckUnavailableTarget(ScriptRunner.CleanupTargets targets, ProcessIdentity? current,
        string correlation)
    {
        var probes = new List<ProcessIdentity>();
        var stops = new List<ProcessIdentity>();
        bool? Probe(ProcessIdentity id)
        {
            probes.Add(id);
            // A later negative probe cannot make an unreadable initial identity safe to terminate.
            if (probes.Count == 1 && current is null) return null;
            return id == current;
        }

        var result = ScriptRunner.TaskCleanupService.Stop(targets, Probe, stops.Add, "precheck", correlation);
        Check(probes.SequenceEqual(new[] { Game, Game }) && stops.Count == 0,
            $"{correlation} targeted a reused or unverified PID: [{string.Join(", ", probes)}], stops [{string.Join(", ", stops)}].");
        Check(result == new ScriptRunner.CleanupResult(current.HasValue, "precheck", correlation),
            $"{correlation} must distinguish an exited identity from an unreadable one, got {result}.");
    }

    private static void CheckIncompleteEvidence()
    {
        var missingBaseline = new ScriptRunner.TaskProcessTracker([1], false, LaunchedAt, Root.SessionId);
        Check(!missingBaseline.Register(Root), "Incomplete baseline allowed registration.");
        CheckIncomplete(missingBaseline.Snapshot(_ => true, true, true), "baseline", "ab000008");
        var tracker = new ScriptRunner.TaskProcessTracker([1], true, LaunchedAt, Root.SessionId);
        Check(tracker.Register(Root) && tracker.Observe(Game, Root), "Missing game for incomplete observation.");
        var partial = tracker.Snapshot(_ => true, false, false);
        CheckIdentities(partial, Game);
        CheckIncomplete(partial, "observation", "ab000009");
    }

    private static void CheckCompleteEmptyAndManualScope()
    {
        var empty = new ScriptRunner.CleanupTargets([], true);
        Check(ScriptRunner.TaskCleanupService.IsCompleteEmpty(empty),
            "A complete negative scan must be distinguishable from missing evidence.");
        var calls = 0;
        var result = ScriptRunner.TaskCleanupService.Stop(empty, _ => { calls++; return false; },
            _ => calls++, "empty", "ab000020");
        Check(calls == 0 && result == new ScriptRunner.CleanupResult(false, "empty", "ab000020"),
            "The shared cleanup service must still reject an empty target list without probing.");

        var incompleteEmpty = new ScriptRunner.CleanupTargets([], false);
        Check(!ScriptRunner.TaskCleanupService.IsCompleteEmpty(incompleteEmpty),
            "A failed scan was treated as a complete empty target set.");
        Check(!ScriptRunner.TaskCleanupService.IsCompleteEmpty(new ScriptRunner.CleanupTargets([Game], true)),
            "A non-empty target set was treated as empty.");
    }

    private static void CheckCleanupPlanAndExactNames()
    {
        var wait = new TaskConfig
        {
            TaskKind = TaskKinds.Wait,
            Name = "Chrome.exe",
            ScriptPath = @"C:\scripts\Chrome.exe",
            WaitMode = WaitModes.WindowTitle,
            WaitProcessName = "GameHelper.exe",
            LauncherProcess = "Game.exe;GameHelper.exe",
            MainProcess = "GameHelper.exe",
            GameProcess = "Game.exe;GameHelper.exe",
            ProcessKeywords = new List<string> { "Game", "GameHelper" },
            WindowKeywords = new List<string> { "Game.exe", "GameHelper.exe" },
        };
        Check(ScriptRunner.BuildCleanupPlan(wait, wait.ScriptPath).Count == 0,
            "A wait task's display name or stale process fields entered cleanup.");

        var finish = new TaskConfig
        {
            TaskKind = TaskKinds.Finish,
            Name = "GameHelper",
            GameProcess = "Game.exe",
            WindowKeywords = new List<string> { "Game.exe" },
        };
        Check(ScriptRunner.BuildCleanupPlan(finish, null).Count == 0,
            "A finish task entered process cleanup.");

        var script = new TaskConfig
        {
            TaskKind = TaskKinds.Script,
            Name = "Chrome.exe",
            ScriptPath = @"C:\scripts\Runner.exe",
            GameProcess = "Game.exe;GameHelper.exe",
            ProcessKeywords = new List<string> { "Game" },
        };
        var plan = ScriptRunner.BuildCleanupPlan(script, script.ScriptPath);
        var exact = ScriptRunner.ExactCleanupImageNames(plan.SelectMany(item => item.Names));
        Check(exact.SetEquals(["runner", "game", "gamehelper"]),
            $"Unexpected exact cleanup names: [{string.Join(", ", exact)}].");

        var chromeTitle = new TaskConfig
        {
            TaskKind = TaskKinds.Script,
            Name = "Chrome",
            ScriptPath = @"C:\scripts\Chrome.py",
        };
        var chromeTitlePlan = ScriptRunner.BuildCleanupPlan(chromeTitle, chromeTitle.ScriptPath);
        Check(chromeTitlePlan.Count == 0 &&
              ScriptRunner.ExactCleanupImageNames(chromeTitlePlan.SelectMany(item => item.Names)).Count == 0,
            "An ordinary Chrome task title became a cleanup target.");

        var imageTitle = new TaskConfig
        {
            TaskKind = TaskKinds.Script,
            Name = "Chrome.exe",
            ScriptPath = @"C:\scripts\Chrome.py",
        };
        Check(ScriptRunner.BuildCleanupPlan(imageTitle, imageTitle.ScriptPath).Count == 0,
            "An image-like display name became a cleanup target without explicit process configuration.");

        var explicitNames = new TaskConfig
        {
            TaskKind = TaskKinds.Script,
            Name = "Chrome",
            ScriptPath = @"C:\scripts\Chrome.py",
            LauncherProcess = "Chrome.exe",
            MainProcess = "Game.exe",
            GameProcess = "GameHelper.exe",
            WindowKeywords = new List<string> { "Window.exe" },
        };
        var explicitExact = ScriptRunner.ExactCleanupImageNames(
            ScriptRunner.BuildCleanupPlan(explicitNames, explicitNames.ScriptPath).SelectMany(item => item.Names));
        Check(explicitExact.SetEquals(["chrome", "game", "gamehelper", "window"]),
            $"Explicit .exe and GameProcess configuration was lost: [{string.Join(", ", explicitExact)}].");

        var executableScript = new TaskConfig
        {
            TaskKind = TaskKinds.Script,
            Name = "Chrome",
            ScriptPath = @"C:\scripts\Chrome.exe",
        };
        Check(ScriptRunner.ExactCleanupImageNames(
                  ScriptRunner.BuildCleanupPlan(executableScript, executableScript.ScriptPath).SelectMany(item => item.Names))
              .SetEquals(["chrome"]),
            "A real executable script path was not retained as launcher evidence.");

        var chrome = new ProcessIdentity(701, LaunchedAt + 30, Root.SessionId, "chrome.exe");
        var chromeHelper = chrome with { Pid = 702, ImageName = "ChromeHelper.exe" };
        var game = chrome with { Pid = 703, ImageName = "Game.exe" };
        var gameHelper = chrome with { Pid = 704, ImageName = "GameHelper.exe" };
        var gameHelperExtra = chrome with { Pid = 705, ImageName = "GameHelperExtra.exe" };
        Check(!ScriptRunner.MatchesCleanupImageName(chrome.ImageName, exact) &&
              ScriptRunner.MatchesCleanupImageName(game.ImageName, exact) &&
              ScriptRunner.MatchesCleanupImageName(gameHelper.ImageName, exact),
            "The Chrome display name leaked into or disrupted the exact cleanup set.");
        Check(ScriptRunner.MatchesCleanupImageName(chrome.ImageName, explicitExact),
            "An explicitly configured launcher image name was rejected.");
        Check(!ScriptRunner.MatchesCleanupImageName(chromeHelper.ImageName, exact) &&
              !ScriptRunner.MatchesCleanupImageName(gameHelperExtra.ImageName, exact),
            "A substring neighbor was accepted as an exact cleanup target.");
    }

    private static void CheckFirstWindowRefreshEvidence()
    {
        var oldSnapshot = new List<ProcessSnapshotEntry> { new(801, 0, "Old.exe") };
        var excluded = new HashSet<int> { 803 };
        var candidates = new[] { 802 };
        Check(ScriptRunner.NeedsForcedWindowRefresh(candidates, oldSnapshot, excluded.Contains),
            "A window PID missing from the stale snapshot did not request a refresh.");
        Check(!ScriptRunner.NeedsForcedWindowRefresh([803], oldSnapshot, excluded.Contains),
            "A known baseline PID requested a window snapshot refresh.");

        var refreshed = new List<ProcessSnapshotEntry> { new(802, 0, "Game.exe") };
        Check(!ScriptRunner.NeedsForcedWindowRefresh(candidates, refreshed, excluded.Contains),
            "A refreshed window candidate requested another refresh.");
        Check(!ScriptRunner.NeedsForcedWindowRefresh([0, Environment.ProcessId], oldSnapshot, excluded.Contains),
            "Invalid or current-process PIDs requested a window refresh.");

        var candidate = new ProcessIdentity(802, LaunchedAt + 40, Root.SessionId, "Game.exe");
        var resolved = ScriptRunner.ResolveWindowTargetEvidence(802, refreshed, excluded.Contains,
            (_, _) => candidate, Root.SessionId, LaunchedAt + 41);
        Check(resolved.Target is { } resolvedId && resolvedId == candidate && !resolved.Incomplete,
            "A refreshed window candidate did not yield pinned task evidence.");
        var missing = ScriptRunner.ResolveWindowTargetEvidence(802, oldSnapshot, excluded.Contains,
            (_, _) => candidate, Root.SessionId, LaunchedAt + 41);
        Check(missing.Target is null && missing.Incomplete,
            "A short-lived window candidate missing after refresh was treated as confirmed.");
        var unpinned = ScriptRunner.ResolveWindowTargetEvidence(802, refreshed, excluded.Contains,
            (_, _) => null, Root.SessionId, LaunchedAt + 41);
        Check(unpinned.Target is null && unpinned.Incomplete,
            "A window candidate whose identity could not be pinned was treated as confirmed.");
        var otherSession = candidate with { SessionId = Root.SessionId + 1 };
        var foreign = ScriptRunner.ResolveWindowTargetEvidence(802, refreshed, excluded.Contains,
            (_, _) => otherSession, Root.SessionId, LaunchedAt + 41);
        Check(foreign.Target is null && !foreign.Incomplete,
            "A window hit from another session became task evidence.");

        var sharedSnapshot = new List<ProcessSnapshotEntry> { new(804, 0, "conhost.exe") };
        var shared = ScriptRunner.ResolveWindowTargetEvidence(804, sharedSnapshot, _ => false,
            (_, _) => { throw new InvalidOperationException("Shared hosts must not be identified as task targets."); },
            Root.SessionId, LaunchedAt + 41);
        Check(shared.Target is null && !shared.Incomplete,
            "A shared host became task window evidence.");

        var evidence = new[] { candidate };
        Check(!ScriptRunner.AreTaskEvidenceTargetsAccounted(evidence, _ => false, _ => true) &&
              !ScriptRunner.AreTaskEvidenceTargetsAccounted(evidence, _ => false, _ => null),
            "Live or unreadable window evidence was treated as accounted for.");
        Check(ScriptRunner.AreTaskEvidenceTargetsAccounted(evidence, _ => false, _ => false),
            "A pinned window identity with a confirmed exit did not satisfy cleanup.");
    }

    private static void CheckWindowEvidenceAndSessionIsolation()
    {
        var otherSession = Game with { SessionId = Root.SessionId + 1 };
        Check(ScriptRunner.IsSameTaskSessionCandidate(Game, Root.SessionId),
            "The task's own session was rejected.");
        Check(!ScriptRunner.IsSameTaskSessionCandidate(otherSession, Root.SessionId),
            "The same image in another session became a task candidate.");
        Check(ScriptRunner.IsManualStopTarget(Game, Root.SessionId, explicitDirect: false),
            "A same-session manual target was rejected.");
        Check(!ScriptRunner.IsManualStopTarget(otherSession, Root.SessionId, explicitDirect: false),
            "A configured name or window hit crossed sessions.");
        Check(ScriptRunner.IsManualStopTarget(otherSession, Root.SessionId, explicitDirect: true),
            "An explicitly tracked direct process lost its manual-stop scope.");
        Check(ScriptRunner.IsSharedHostProcess("conhost") &&
              ScriptRunner.IsSharedHostProcess("CONHOST.EXE") &&
              ScriptRunner.IsSharedHostProcess("conhost.exe"),
            "Shared hosts must be excluded with and without an .exe suffix.");
        var shared = Game with { ImageName = "conhost" };
        Check(!ScriptRunner.IsManualStopTarget(shared, Root.SessionId, explicitDirect: true) &&
              !ScriptRunner.IsSameTaskSessionCandidate(shared, Root.SessionId),
            "A shared host bypassed the unified exclusion.");

        var relay = Game with { Pid = 120, ImageName = "WindowRelay.exe" };
        var seen = new List<ProcessIdentity>();
        Check(!ScriptRunner.AreTaskEvidenceTargetsAccounted([relay], _ => false, id =>
        {
            seen.Add(id);
            return true;
        }), "A still-running first window hit was treated as accounted for.");
        Check(seen.SequenceEqual([relay]), "Window evidence was checked by a different identity.");
        Check(ScriptRunner.AreTaskEvidenceTargetsAccounted([relay], _ => false, _ => false),
            "An exited window evidence instance must not block cleanup.");
        Check(!ScriptRunner.AreTaskEvidenceTargetsAccounted([relay], _ => false, _ => null),
            "Unknown window evidence liveness must not become a confirmed exit.");
        Check(ScriptRunner.AreTaskEvidenceTargetsAccounted([relay], id => id == relay, _ => true),
            "An owned instance with the same identity must be accounted for by the tracker.");
    }

    private static void CheckTaskProcessScopeIntegration()
    {
        var stale = new List<ProcessSnapshotEntry> { new(Root.Pid, 0, Root.ImageName) };
        var window = new ProcessIdentity(802, LaunchedAt + 40, Root.SessionId, "Chrome.exe");
        var refreshed = new List<ProcessSnapshotEntry>
        {
            new(Root.Pid, 0, Root.ImageName),
            new(window.Pid, 0, window.ImageName),
        };
        var windowAlive = true;
        var windowAccess = new MemoryTaskProcessAccess
        {
            Capture = call => (call == 1 ? stale : refreshed, true),
            Identify = item => item.Pid == Root.Pid ? Root : item.Pid == window.Pid ? window : null,
            Liveness = id => id == window && windowAlive,
        };
        using (var scope = new ScriptRunner.TaskProcessScope(Baseline(), true, "scope-window", windowAccess))
        {
            var task = ScriptTask("Chrome", @"C:\scripts\Chrome.py");
            scope.Begin(Root.Pid, LaunchedAt);
            Check(windowAccess.Snapshots == 1, "Task scope did not take its initial snapshot.");
            scope.RecordWindowTargets([window.Pid], complete: true);
            Check(windowAccess.Snapshots == 2,
                "The first window PID missing from the snapshot did not trigger exactly one forced refresh.");
            Check(windowAccess.Tracked.Count(id => id == window) == 1,
                "The refreshed window identity was not pinned as task evidence.");

            var emptyGames = Games();
            var live = scope.Stop("window-live", "cc000001", task, emptyGames);
            Check(!live.Confirmed && ResolvesCleanupUnconfirmed(live),
                "Live pinned window evidence must leave cleanup unconfirmed.");
            windowAlive = false;
            var exited = scope.Stop("window-exited", "cc000002", task, emptyGames);
            Check(exited.Confirmed && windowAccess.Terminations.Count == 0,
                "An exited pinned window identity must resolve as a complete empty cleanup.");
        }

        var missingAccess = new MemoryTaskProcessAccess
        {
            Capture = _ => (stale, true),
            Identify = item => item.Pid == Root.Pid ? Root : item.Pid == window.Pid ? window : null,
            Liveness = _ => false,
        };
        using (var scope = new ScriptRunner.TaskProcessScope(Baseline(), true, "scope-missing", missingAccess))
        {
            var task = ScriptTask("Chrome", @"C:\scripts\Chrome.py");
            scope.Begin(Root.Pid, LaunchedAt);
            scope.RecordWindowTargets([window.Pid], complete: true);
            Check(missingAccess.Snapshots == 2,
                "A permanently missing window PID did not trigger its one allowed forced refresh.");
            scope.RecordWindowTargets([window.Pid], complete: true);
            Check(missingAccess.Snapshots == 2,
                "A second missing window observation triggered more than one forced refresh.");
            var missing = scope.Stop("window-missing", "cc000003", task, Games());
            Check(!missing.Confirmed && ResolvesCleanupUnconfirmed(missing),
                "A window identity still missing after the forced refresh became confirmed cleanup.");
        }

        var emptyAccess = new MemoryTaskProcessAccess
        {
            Capture = _ => (stale, true),
            Identify = item => item.Pid == Root.Pid ? Root : null,
        };
        using (var scope = new ScriptRunner.TaskProcessScope(Baseline(), true, "scope-empty", emptyAccess))
        {
            scope.Begin(Root.Pid, LaunchedAt);
            var result = scope.Stop("empty-complete", "cc000004",
                ScriptTask("Chrome", @"C:\scripts\Chrome.py"), Games());
            Check(result.Confirmed && emptyAccess.Probes.Count == 0 && emptyAccess.Terminations.Count == 0,
                "A complete empty TaskProcessScope cleanup did not succeed through Stop.");
        }

        var incompleteAccess = new MemoryTaskProcessAccess
        {
            Capture = _ => (stale, false),
            Identify = item => item.Pid == Root.Pid ? Root : null,
        };
        using (var scope = new ScriptRunner.TaskProcessScope(Baseline(), true, "scope-incomplete", incompleteAccess))
        {
            scope.Begin(Root.Pid, LaunchedAt);
            var result = scope.Stop("empty-incomplete", "cc000005",
                ScriptTask("Chrome", @"C:\scripts\Chrome.py"), Games());
            Check(!result.Confirmed && ResolvesCleanupUnconfirmed(result) &&
                  incompleteAccess.Probes.Count == 0 && incompleteAccess.Terminations.Count == 0,
                "Incomplete evidence for an empty target set must remain unconfirmed without probes.");
        }

        var childSnapshot = new List<ProcessSnapshotEntry>
        {
            new(Root.Pid, 0, Root.ImageName),
            new(Game.Pid, Root.Pid, Game.ImageName),
        };
        var nonemptyAccess = new MemoryTaskProcessAccess
        {
            Capture = _ => (childSnapshot, true),
            Identify = item => item.Pid == Root.Pid ? Root : item.Pid == Game.Pid ? Game : null,
            Liveness = _ => true,
        };
        using (var scope = new ScriptRunner.TaskProcessScope(Baseline(), true, "scope-nonempty", nonemptyAccess))
        {
            var task = ScriptTask("Chrome", @"C:\scripts\Chrome.py");
            task.GameProcess = "gameclient.exe";
            const string correlation = "cc000006";
            scope.Begin(Root.Pid, LaunchedAt);
            Check(scope.Descendants.SequenceEqual([Game]),
                "The non-empty fixture must establish exactly one owned child before cleanup.");
            // The real exit cleanup normalizes configured .exe names before calling the scope.
            // Do not construct a raw configuration-name set for the normalized internal API.
            var logs = new List<string>();
            var result = Yomori.Services.Scripting.ScriptTaskExitCleanup.CloseGamesAfterScriptExit(
                task, correlation, (stage, games) =>
                {
                    Check(games.SetEquals(["gameclient"]) && !games.Contains("gameclient.exe"),
                        "Configured .exe names must be normalized before the task scope is called.");
                    return scope.Stop(stage, correlation, task, games);
                }, logs.Add);
            Check(!result.Confirmed && ResolvesCleanupUnconfirmed(result),
                "Non-empty live target evidence must remain unconfirmed.");
            Check(nonemptyAccess.Terminations.SequenceEqual([Game]) &&
                  nonemptyAccess.Probes.SequenceEqual([Game, Game]) && logs.Count == 1,
                "Only the proven child must be terminated once, probed before/after, and reported once.");
        }
    }

    private static bool ResolvesCleanupUnconfirmed(ScriptRunner.CleanupResult result)
    {
        var cleanup = new ScriptRunner.TaskCleanup();
        cleanup.Record(result);
        return cleanup.Resolve(Outcome.Continue, false) == Outcome.CleanupUnconfirmed;
    }

    private static TaskConfig ScriptTask(string name, string scriptPath) => new()
    {
        TaskKind = TaskKinds.Script,
        Name = name,
        ScriptPath = scriptPath,
    };

    private static HashSet<int> Baseline() => new() { Environment.ProcessId, 900 };
    private static HashSet<string> Games(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    private static void CheckIncomplete(ScriptRunner.CleanupTargets targets, string stage, string correlation)
    {
        Check(!targets.Complete, $"An incomplete {stage} became complete.");
        var calls = new List<ProcessIdentity>();
        var result = ScriptRunner.TaskCleanupService.Stop(targets, id => { calls.Add(id); return true; },
            calls.Add, stage, correlation);
        Check(calls.Count == 0 && result == new ScriptRunner.CleanupResult(false, stage, correlation),
            $"Incomplete {stage} must stop before any target is touched, got {result} and {calls.Count} calls.");
    }

    private static void CheckVerification(ScriptRunner.CleanupResult exited, ScriptRunner.CleanupResult unreadable)
    {
        var cleanup = new ScriptRunner.TaskCleanup();
        var calls = new List<string>();
        cleanup.Check("initial", exited.Correlation, () => { calls.Add("initial"); return exited; });
        Check(cleanup.Failure is null, "A successful verification created a failure.");
        cleanup.Check("timeout", "aa000008", () =>
        {
            calls.Add("timeout");
            throw new InvalidOperationException("verify");
        });
        Expect(cleanup, Outcome.Continue, true, Outcome.CleanupUnconfirmed);
        cleanup.Check("later", unreadable.Correlation, () => { calls.Add("later"); return unreadable; });
        Check(calls is ["initial", "timeout", "later"], "Each verification must run exactly once, even after failure.");
        Check(cleanup.Failure == new ScriptRunner.CleanupResult(false, "timeout", "aa000008"),
            "A throwing verifier must retain its own stage and correlation through subsequent checks.");
    }

    private static ScriptRunner.CleanupResult Stop(string correlation, Func<int?> poll, bool confirmed,
        bool throwOnTerminate = false)
    {
        var process = new FakeProcess(poll, throwOnTerminate);
        ScriptRunner.CleanupResult result;
        // The caller owns disposal, including when termination or exit observation fails.
        using (process)
        {
            result = ScriptRunner.StopSubtaskProcess(process, correlation);
        }
        Check(process.Calls is ["Terminate", "Poll", "Dispose"] && process.Correlation == correlation,
            $"{correlation} observed [{string.Join(", ", process.Calls)}] with correlation {process.Correlation}.");
        Check(result == new ScriptRunner.CleanupResult(confirmed, "子任务退出复查", correlation),
            $"{correlation} expected confirmed={confirmed} and correlated stage evidence, got {result}.");
        return result;
    }

    private static void Expect(ScriptRunner.TaskCleanup cleanup, Outcome original, bool stopRequested, Outcome expected)
    {
        var actual = cleanup.Resolve(original, stopRequested);
        Check(actual == expected,
            $"{original}, stop={stopRequested}, failure={cleanup.Failure} resolved to {actual}, expected {expected}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MemoryTaskProcessAccess : ScriptRunner.ITaskProcessScopeAccess
    {
        public bool Complete { get; set; } = true;
        public uint? Session { get; set; } = Root.SessionId;
        public Func<int, (List<ProcessSnapshotEntry> Entries, bool Complete)> Capture { get; set; } =
            _ => (new List<ProcessSnapshotEntry>(), true);
        public Func<ProcessSnapshotEntry, ProcessIdentity?> Identify { get; set; } = _ => null;
        public Func<ProcessIdentity, bool?> Liveness { get; set; } = _ => false;
        public int Snapshots { get; private set; }
        public List<ProcessIdentity> Tracked { get; } = [];
        public List<ProcessIdentity> Probes { get; } = [];
        public List<ProcessIdentity> Terminations { get; } = [];

        public uint? CurrentSession() => Session;

        public List<ProcessSnapshotEntry> Snapshot(out bool complete)
        {
            Snapshots++;
            var next = Capture(Snapshots);
            complete = next.Complete;
            return next.Entries;
        }

        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt)
        {
            var identity = Identify(item);
            if (identity is null) Complete = false;
            else Tracked.Add(identity.Value);
            return identity;
        }

        public bool? IsAlive(ProcessIdentity id)
        {
            Probes.Add(id);
            return Liveness(id);
        }

        public void Terminate(ProcessIdentity id) => Terminations.Add(id);
        public void Dispose() { }
    }

    private sealed class FakeProcess(Func<int?> poll, bool throwOnTerminate) : IMonitoredProcess
    {
        public int Pid => 42;
        public List<string> Calls { get; } = [];
        public string? Correlation { get; private set; }

        public void Terminate() => Terminate(null);

        public void Terminate(string? correlation)
        {
            Calls.Add(nameof(Terminate));
            Correlation = correlation;
            if (throwOnTerminate) throw new InvalidOperationException("terminate");
        }

        public int? Poll()
        {
            Calls.Add(nameof(Poll));
            return poll();
        }

        public bool Wait(int milliseconds)
        {
            Calls.Add(nameof(Wait));
            throw new InvalidOperationException("Unexpected wait during cleanup.");
        }

        public void Dispose() => Calls.Add(nameof(Dispose));
    }
}
