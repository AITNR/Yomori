using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Models;
using Yomori.Services;

internal static class HostWebPreflightChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new DateTimeOffset(DateTime.Today.AddHours(12)).ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static Task RunAsync(Action<bool, string> report) => LocalWebTaskChecks.RunPairedAsync("preflight", report);

    internal static async Task RunPairedAsync(int frontend, Action<bool, string> report)
    {
        var checks = 0;
        void check(bool condition, string name) { checks++; report(condition, name); }
        var id = Guid.NewGuid();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        if (Directory.Exists(root)) throw new IOException("Fixture workspace already exists.");
        using var revoked = new CancellationTokenSource();
        var clock = new Clock();
        try
        {
            using var workspace = new Workspace(id);
            if (workspace.Root != root) throw new IOException("Unexpected fixture workspace.");
            // Inert bytes exercise real image pinning. No script, agent or listener is started.
            var image = Path.Combine(workspace.Scripts, "fixture.exe");
            File.WriteAllBytes(image, []);
            var wizard = new InitWizardState(Path.Combine(root, "init-wizard.json"));
            if (!wizard.MarkCompleted(clock.Now)) throw new IOException("Fixture wizard setup failed.");
            var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            var key = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var task = new TaskDefinition { Id = "demo", Task = new() { Name = "fixture", ScriptPath = image,
                CloseGameOnScriptExit = false, TimeoutMinutes = 0 } };
            var queue = new CalendarQueue { Entries = [new() { WaitSeconds = 1, WaitTiming = WaitTimings.BeforeConnect },
                new() { TaskId = task.Id }, new() { WaitSeconds = 3 }] };
            var slot = new CalendarSlot { Id = "slot", Queues = [queue] };
            var doc = new CalendarDocument { Library = [task], Days = { [key] = [slot] }, Daily = [new() { Id = "fallback" }] };
            var path = Path.Combine(root, "daily_orchestration.v2.json");
            var store = new CalendarStore(path);
            if (!store.Save(doc, 0)) throw new IOException("Fixture calendar setup failed.");
            var original = File.ReadAllBytes(path);
            var local = new WebQueueGrant(slot.Id, "", true, true, true);
            string approval;
            using (var review = new HostState(workspace, true, clock, null, false, false))
            {
                var before = (await review.DispatchAsync(new(Guid.NewGuid(), review.Epoch, new("snapshot")),
                    Environment.ProcessId, default, webReadOnly: true)).Snapshot!;
                var request = new WebStartTarget(id, review.Epoch, key, doc.Revision, before.Profile!.Version, slot.Id, null);
                var access = new WebTaskGrant(id, Guid.NewGuid(), review.Epoch, Guid.NewGuid(), clock.Now.AddDays(2), [local], revoked.Token);
                check(await review.WebPreflightAsync(request, access) == null, "unapproved Host fixture accepted");
                approval = await LocalWebTaskChecks.ReviewAsync(review, frontend, Workspace.InspectProgram(image), before, check, default);
            }
            using var host = new HostState(workspace, true, clock, null, false, false, launchApproval: approval);
            check(workspace.ApprovedPath(workspace.ProgramKey(image)) == image, "Host fixture approval not restored");
            Task<Reply> Send(Command command, bool web = true) => host.DispatchAsync(
                new Request(Guid.NewGuid(), host.Epoch, command), web ? Environment.ProcessId : frontend, default, web);
            // Register the paired test frontend before exercising maintenance and resume.
            check((await Send(new("snapshot"), false)).Snapshot != null, "paired frontend snapshot rejected");
            var snapshot = (await Send(new("snapshot"))).Snapshot!;
            var target = new WebStartTarget(id, host.Epoch, key, doc.Revision, snapshot.Profile!.Version, slot.Id, null);
            var grant = new WebTaskGrant(id, Guid.NewGuid(), host.Epoch, Guid.NewGuid(), clock.Now.AddDays(2), [local], revoked.Token);
            Task<WebStartPlan?> Preview(WebStartTarget? t, WebTaskGrant? g) => host.WebPreflightAsync(t, g);
            var plan = await Preview(target, grant) ?? throw new InvalidOperationException("Safe Host preview rejected.");
            check(plan.Queues is [{ Channel: "", Steps: [{ TaskId: "", WaitSeconds: 1, BeforeConnect: true },
                { TaskId: "demo", WaitSeconds: 0 }, { TaskId: "", WaitSeconds: 3, BeforeConnect: false }] }] &&
                plan.Digest.Length == 64 && plan.Digest.All(char.IsAsciiHexDigitUpper), "preview omitted or reordered steps");
            var approved = await host.RevalidateWebStartAsync(target, grant, plan.Digest);
            check(approved?.Digest == plan.Digest && approved.CheckedWork != null, "same plan not revalidated");
            check((await Preview(target with { Channel = "" }, grant))?.Digest is { } only && only != plan.Digest,
                "explicit local request confused with whole slot");
            check(await Preview(null, grant) == null && await Preview(target, null) == null, "missing Web intent or permission accepted");
            foreach (var bad in new[] { target with { Workspace = Guid.NewGuid() }, target with { Epoch = Guid.NewGuid() },
                target with { TodayKey = "" }, target with { Revision = target.Revision + 1 }, target with { ProfileVersion = "stale" },
                target with { Slot = "fallback" }, target with { Slot = "SLOT" }, target with { Slot = "*" },
                target with { Channel = " " }, target with { Channel = "local" }, target with { Channel = "missing" } })
                check(await Preview(bad, grant) == null, "stale or ambiguous start accepted");
            foreach (var bad in new[] { grant with { DeviceId = Guid.Empty }, grant with { GrantId = Guid.Empty },
                grant with { Workspace = Guid.NewGuid() }, grant with { Epoch = Guid.NewGuid() }, grant with { Revoked = default },
                grant with { ExpiresAt = clock.Now }, grant with { Queues = [] }, grant with { Queues = default },
                grant with { Queues = [new(slot.Id, "")] }, grant with { Queues = [local, local] },
                grant with { Queues = [local, local with { Slot = "SLOT" }] }, grant with { Queues = [local with { Channel = "other" }] } })
                check(await Preview(target, bad) == null, "invalid or expired queue grant accepted");
            var read = grant with { Queues = [local with { Start = false }] };
            check(await Preview(target, read) != null && await host.RevalidateWebStartAsync(target, read, plan.Digest) == null,
                "preflight implicitly granted start");
            foreach (var changed in new[] { grant with { DeviceId = Guid.NewGuid() }, grant with { GrantId = Guid.NewGuid() } })
                check(await host.RevalidateWebStartAsync(target, changed, plan.Digest) == null, "confirmation crossed device or grant");
            foreach (var digest in new string?[] { null, "", new('0', 64) })
                check(await host.RevalidateWebStartAsync(target, grant, digest) == null, "missing or mismatched confirmation accepted");
            foreach (var method in new[] { "preflight", "start", "stop", "web-preflight", "web-start", "web-stop" })
                check((await Send(new(method, Target: slot.Id, Channel: ""))).Error is { Code: "denied", Stage: "web" },
                    "web-readonly reached task control");
            check(await host.WebStopPreflightAsync(new(id, host.Epoch, Guid.NewGuid().ToString("N"), ""), grant, null) == false,
                "stopped an inactive batch");
            check(File.ReadAllBytes(path).SequenceEqual(original) && !Directory.EnumerateFiles(workspace.Operations).Any(),
                "preflight wrote a claim or operation");

            // External replacement at the same revision must still invalidate the prior digest.
            var altered = doc.Copy();
            altered.Days[key][0].Queues[0].Entries[2].WaitSeconds++;
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(altered));
            check(await Preview(target, grant) != null && await host.RevalidateWebStartAsync(target, grant, plan.Digest) == null,
                "same-length queue substitution retained confirmation");
            File.WriteAllText(path, "{");
            check(await Preview(target, grant) == null, "unreadable calendar accepted");
            File.WriteAllBytes(path, original);
            clock.Now = clock.Now.AddDays(1);
            check(await host.RevalidateWebStartAsync(target, grant, plan.Digest) == null, "confirmation survived midnight");
            clock.Now = clock.Now.AddDays(-1);
            check((await Send(new("prepare-shutdown"), false)).Error == null && await Preview(target, grant) == null,
                "maintenance accepted a new start");
            check((await Send(new("resume"), false)).Error == null && await Preview(target, grant) != null, "fixture did not resume");
            var profile = Path.Combine(root, "config.json");
            var settings = File.ReadAllBytes(profile);
            File.AppendAllText(profile, " ");
            check(await Preview(target, grant) == null, "out-of-process profile replacement accepted");
            File.WriteAllBytes(profile, settings);

            CheckQueuePolicy(doc, slot, day, grant, target, check);
            var config = new WorkspaceConfiguration(workspace, null);
            var calendar = new LocalCalendar(workspace, true, null, config, _ => false, _ => null);
            using var revokedDuringClaim = new CancellationTokenSource();
            var revocable = grant with { Revoked = revokedDuringClaim.Token };
            check((await Preview(target, revocable))?.Digest == plan.Digest, "live grant refused after profile restore");
            var pending = await host.RevalidateWebStartAsync(target, revocable, plan.Digest);
            check(pending?.StillCurrent?.Invoke() == true && pending.CheckedWork == approved?.CheckedWork,
                "live grant failed confirmation before claim");
            var shortGrant = grant with { ExpiresAt = clock.Now.AddSeconds(10) };
            var shortPlan = await host.RevalidateWebStartAsync(target, shortGrant, plan.Digest);
            check(shortPlan != null, "short grant refused before expiration");
            // Hold the fixture's write lock until revocation. Reads see the same calendar and profile throughout.
            var batch = Guid.NewGuid().ToString("N");
            var operation = Guid.NewGuid();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IReadOnlyList<Work>> claim;
            using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                claim = Task.Run(() =>
                {
                    started.SetResult();
                    return calendar.Claim(batch, slot.Id, doc.Revision, false, clock.GetLocalNow(), null, key, null);
                });
                await started.Task;
                check(!claim.IsCompleted && store.Read().Runs.Count == 0, "claim completed before revocation");
                revokedDuringClaim.Cancel();
                check(await Preview(target, revocable) == null, "revoked grant accepted for preview");
                check(await host.RevalidateWebStartAsync(target, revocable, plan.Digest) == null,
                    "revoked grant accepted for confirmation");
                check((await host.RevalidateWebStartAsync(target, grant, plan.Digest))?.StillCurrent?.Invoke() == true,
                    "unchanged live grant refused while claim was pending");
            }
            // Only compare the returned Work. No executor or durable dispatch binding is involved.
            var works = await claim;
            check(HostState.BindWebRun(plan, operation, batch, works) == null, "unconfirmed preview reached beforeLaunch");
            var bound = HostState.BindWebRun(approved, operation, batch, works);
            check(bound != null, "real LocalCalendar Work did not match the inspected plan");
            check(HostState.BindWebRun(pending, operation, batch, works) == null, "revocation during claim missed");
            check(HostState.BindWebRun(shortPlan, operation, batch, works) != null, "live short grant refused before expiry");
            clock.Now = clock.Now.AddSeconds(10);
            check(HostState.BindWebRun(shortPlan, operation, batch, works) == null, "expiry during claim missed");
            clock.Now = clock.Now.AddDays(1);
            check(HostState.BindWebRun(approved, operation, batch, works) == null, "midnight during claim missed");
            clock.Now = clock.Now.AddDays(-1);
            CheckBinding(approved!, works.Single(), operation, grant, check);
            check(await host.RevalidateWebStartAsync(target, grant, plan.Digest) == null, "confirmation survived a new calendar claim");
            config.Edit(Guid.NewGuid(), "auto-exit", null, true);
            using var exiting = new HostState(workspace, true, clock, null, false, false);
            check(config.AutoExit && await exiting.WebPreflightAsync(target with { Epoch = exiting.Epoch, ProfileVersion = config.Version },
                grant with { Epoch = exiting.Epoch }) == null, "automatic Host exit accepted");
            Console.WriteLine($"HostWebPreflightChecks ({checks} checks)");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckQueuePolicy(CalendarDocument doc, CalendarSlot slot, DateOnly day, WebTaskGrant grant,
        WebStartTarget target, Action<bool, string> check)
    {
        bool Allowed(CalendarDocument data, CalendarSlot candidate) =>
            HostState.InspectWebQueues(target, grant, true, data, candidate, day, false, _ => "ready") != null;
        foreach (var change in new Action<TaskConfig>[] { t => t.Enabled = false, t => t.CloseGameOnScriptExit = true,
            t => t.EnableWatchdog = true, t => t.PreviewStallEnabled = true, t => t.PreviewStallForceStop = true,
            t => t.PostTaskAction = SessionFinishModes.Logoff, t => t.ExternalLogEnabled = true, t => t.UseArgs = true,
            t => t.TimeoutMinutes = 1, t => t.TimeoutAction = TimeoutActions.StopAll, t => t.WaitMode = WaitModes.FireAndContinue,
            t => t.TaskKind = TaskKinds.Finish, t => t.Subtasks = [new() { Kind = SubtaskConfig.GuiClickKind }],
            t => t.Subtasks = [new() { Kind = SubtaskConfig.ScriptKind }], t => t.ScriptPath = "" })
        {
            var data = doc.Copy();
            change(data.Library[0].Task);
            check(!Allowed(data, slot), "script with an extra side effect accepted");
        }
        foreach (var change in new Action<CalendarQueue>[] { q => q.Enabled = false, q => q.Finish = "disconnect",
            q => q.Finish = "logoff", q => q.Finish = "unknown", q => q.Entries = [], q => q.Entries[0].WaitSeconds = 0,
            q => q.Entries[1].Enabled = false, q => q.Entries[1].TaskId = "missing", q => q.Entries[2].WaitTiming = WaitTimings.BeforeConnect })
        {
            var candidate = slot.Copy();
            change(candidate.Queues[0]);
            check(!Allowed(doc, candidate), "invalid queue or finish action accepted");
        }
        var dataCopy = doc.Copy();
        dataCopy.Library[0].Archived = true;
        check(!Allowed(dataCopy, slot), "archived script accepted");
        dataCopy = doc.Copy();
        dataCopy.Library.Add(dataCopy.Library[0].Copy());
        check(!Allowed(dataCopy, slot), "ambiguous script identity accepted");
        dataCopy = doc.Copy();
        dataCopy.Bindings.Add(new() { TaskId = "demo", ChannelId = "", ScriptPath = "other.exe" });
        check(!Allowed(dataCopy, slot), "path override accepted");
        var combined = slot.Copy();
        combined.Queues.Add(slot.Queues[0].Copy());
        check(!Allowed(doc, combined), "duplicate local queue accepted");
        combined.Queues[1].ChannelId = "second";
        check(!Allowed(doc, combined), "partial grant started an entire slot");
        check(HostState.InspectWebQueues(target with { Channel = "" }, grant, true, doc, combined, day, false, _ => null)
            is { Queues: [{ Channel: "" }] }, "local selection broadened to the other queue");
        var both = grant with { Queues = [.. grant.Queues, new(slot.Id, "second", true, true, true)] };
        check(HostState.InspectWebQueues(target, both, true, doc, combined, day, true, _ => "ready") == null,
            "agent screenshots accepted");
        check(HostState.InspectWebQueues(target, both, true, doc, combined, day, false, _ => null) == null,
            "unbound agent generation accepted");
        var preview = HostState.InspectWebQueues(target, both, true, doc, combined, day, false, _ => "ready")!.Value;
        QueueCheck first = new("", 3, null), second = new("second", 3, null);
        check(HostState.WebChecksMatch(preview.Queues, [first, second]), "complete multi-queue Host checks rejected");
        foreach (var checks in new QueueCheck[][] { [], [first], [second, first], [first, first], [first, second with { Steps = 2 }],
            [first, second with { Problem = "failed" }], [first, second with { AgentWaitSeconds = 1 }] })
            check(!HostState.WebChecksMatch(preview.Queues, checks), "partial or failed Host checks accepted");
        var start = new WebStartPlan(target, "synthetic", preview.Queues)
            { CheckedWork = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(preview.Expected))),
                StillCurrent = () => true };
        var operation = Guid.NewGuid();
        var batch = Guid.NewGuid().ToString("N");
        var works = preview.Expected.Select(w => w with { Batch = batch, Claim = Guid.NewGuid().ToString("N"),
            Command = w.Channel == "" ? null : Guid.NewGuid().ToString("N") }).ToArray();
        check(HostState.BindWebRun(start, operation, batch, [works[0]]) == null &&
            HostState.BindWebRun(start, operation, batch, [works[0], works[1] with { Generation = "new" }]) == null,
            "partial queue or changed agent generation reached dispatch");
        CheckStop(start, works, operation, both, check);
    }

    private static void CheckBinding(WebStartPlan plan, Work work, Guid operation, WebTaskGrant grant, Action<bool, string> check)
    {
        var script = work.Steps[1];
        foreach (var change in new[] { work with { Finish = "logoff" }, work with { TimeoutShots = true },
            work with { ErrorShots = true }, work with { AutoConnect = true }, work with { Before = null },
            work with { Command = Guid.NewGuid().ToString("N") }, work with { Batch = Guid.NewGuid().ToString("N") },
            work with { AgentWaitSeconds = 5 }, work with { Claim = "" }, work with { Channel = "other" } })
            check(HostState.BindWebRun(plan, operation, work.Batch, [change]) == null, "changed Work accepted");
        foreach (var change in new[] { script with { File = "other.exe" }, script with { Args = "extra" },
            script with { CleanupTarget = "extra" }, script with { PictureSeconds = 120 }, script with { StallLive = () => true },
            script with { Children = [new("child", "extra", "fixture.exe", 0, Locator: "replay")] } })
            check(HostState.BindWebRun(plan, operation, work.Batch,
                [work with { Steps = [work.Steps[0], change, work.Steps[2]] }]) == null, "changed launch accepted");
        CheckStop(plan, [work], operation, grant, check);
    }

    private static void CheckStop(WebStartPlan plan, Work[] works, Guid operation, WebTaskGrant grant, Action<bool, string> check)
    {
        var basis = plan.Target;
        var batch = works[0].Batch;
        var binding = HostState.BindWebRun(plan, operation, batch, works)!;
        var command = new Command("start", operation, basis.Revision, basis.Slot, Channel: basis.Channel, Scope: basis.TodayKey,
            Version: basis.ProfileVersion);
        var rows = works.Select(w => new ChannelRun(w.Channel, w.Claim, w.Command, w.Generation, "running")).ToArray();
        var run = new RunInfo(operation, batch, basis.Slot, "running", DateTimeOffset.UtcNow, Channels: rows);
        var entry = new Entry(command, "running", run, batch, basis.Revision);
        var stop = new WebStopTarget(basis.Workspace, basis.Epoch, batch, "");
        bool Can(WebStopTarget request, Entry state) => HostState.WebStopMatches(request, grant, binding, operation, batch, state);
        check(Can(stop, entry), "explicit local stop denied");
        foreach (var changed in new[] { stop with { Channel = null! }, stop with { Channel = " " }, stop with { Channel = "local" },
            stop with { Channel = "other" }, stop with { Batch = Guid.NewGuid().ToString("N") },
            stop with { Epoch = Guid.NewGuid() }, stop with { Workspace = Guid.NewGuid() } })
            check(!Can(changed, entry), "stop expanded scope or targeted another batch");
        check(!HostState.WebStopMatches(stop, grant, binding, operation, "replacement", entry) &&
            !HostState.WebStopMatches(stop, grant, binding, Guid.NewGuid(), batch, entry), "stale active operation accepted");
        check(!HostState.WebStopMatches(stop, grant with { Queues = [grant.Queues[0] with { Stop = false }] }, binding,
            operation, batch, entry), "start permission implicitly allowed stop");
        foreach (var changed in new[] { run with { Batch = "replacement" }, run with { Slot = "other" }, run with { State = "stopped" },
            run with { Channels = null }, run with { Channels = [rows[0], rows[0]] }, run with { Channels = [rows[0] with { Claim = "other" }] } })
            check(!Can(stop, entry with { Run = changed }), "stop accepted stale or ambiguous runtime data");
        rows[0] = rows[0] with { State = "completed", Finished = DateTimeOffset.UtcNow };
        check(!Can(stop, entry), "settled channel could still be stopped");
        if (rows.Length == 2)
        {
            check(Can(stop with { Channel = "second" }, entry), "settled sibling disabled valid single-channel stop");
            rows[1] = rows[1] with { CommandId = "replacement" };
            check(!Can(stop with { Channel = "second" }, entry), "agent command changed after binding");
        }
    }
}
