using System.Diagnostics;
using System.Text.Json;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.Transport;
using Yomori.WebBridge;
using HostState = Yomori.Host.HostState;
using WebTaskPipe = Yomori.Host.WebTaskPipe;

internal static class LocalWebTaskChecks
{
    private const string Fixture = "web-task-fixture.exe";
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    internal static async Task<int?> ChildAsync(string[] args)
    {
        if (Path.GetFileName(Environment.ProcessPath) == Fixture)
        {
            // The only script in the random workspace appends one byte and exits.
            using var marker = File.Open(Path.Combine(AppContext.BaseDirectory, "marker"), FileMode.Open, FileAccess.Write);
            marker.Seek(0, SeekOrigin.End);
            marker.WriteByte(1);
            return 0;
        }
        if (args is ["--test-fixture-frontend"])
        {
            // The test driver owns stdin. No application, settings UI or user workspace is opened.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            await Console.In.ReadLineAsync(timeout.Token);
            return 0;
        }
        if (args is ["--test-web-fixture", "preflight" or "local", var pid] && int.TryParse(pid, out var frontend))
        {
            int count = 0;
            void Report(bool ok, string message)
            {
                count++;
                Console.WriteLine((ok ? "ok " : "fail ") + message);
            }
            try
            {
                if (args[1] == "preflight") await HostWebPreflightChecks.RunPairedAsync(frontend, Report);
                else await RunLocalAsync(frontend, Report);
                Console.WriteLine($"done {count}");
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL {args[1]} {e.GetType().Name} at {new StackTrace(e, true).GetFrame(0)?.GetFileLineNumber()}");
                return 1;
            }
        }
        if (args is ["--test-task-bridge", var id, var epoch])
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await BridgeAsync(Guid.Parse(id), Guid.Parse(epoch), timeout.Token);
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL task bridge {e.GetType().Name} at {new StackTrace(e, true).GetFrame(0)?.GetFileLineNumber()}");
                return 1;
            }
        }
        if (args is ["--exit-task-peer"]) return 0;
        return null;
    }

    private static string Stage(string dir, string source, string image)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, image);
        File.Copy(Path.Combine(AppContext.BaseDirectory, source + ".exe"), path);
        foreach (var pattern in new[] { "*.dll", source + ".*.json" })
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, pattern))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        return path;
    }

    private static Process Launch(string image, params string[] args) => Launch(image, args, null);

    private static Process Launch(string image, string[] args, string? approval)
    {
        var start = new ProcessStartInfo(image) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardInput = args is ["--test-fixture-frontend"],
            WorkingDirectory = Path.GetDirectoryName(image)! };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        const string key = "YOMORI_PROGRAM_APPROVAL";
        start.Environment.Remove(key);
        if (approval != null) start.Environment[key] = approval;
        try { return Process.Start(start)!; }
        finally { start.Environment.Remove(key); }
    }

    private static WebTaskAccess Access(Guid id, Guid epoch) => new(WebTaskAccess.CurrentVersion, id, Guid.NewGuid(), epoch,
        Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(3), [new("slot", "", true, true, true)],
        [new("daily", "slot", "", ["demo", "other"], true, true, true)]);

    internal static Task RunAsync(Action<bool, string> check) => RunPairedAsync("local", check);

    // Host checks the frontend's actual path and process lifetime. Both images here are
    // WebBridgeChecks copies in a fresh suite. Only the fixture creates its workspace ID.
    internal static async Task RunPairedAsync(string kind, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var suite = Directory.CreateTempSubdirectory("Yomori-WebReview-");
        try
        {
            var frontend = Stage(suite.FullName, "WebBridgeChecks", "Yomori.exe");
            var server = Path.Combine(suite.FullName, "server");
            var runner = Stage(server, "WebBridgeChecks", "WebBridgeChecks.exe");
            if (kind == "local")
                foreach (var suffix in new[] { ".exe", ".deps.json", ".runtimeconfig.json" })
                    File.Copy(Path.Combine(AppContext.BaseDirectory, "Yomori.Host" + suffix), Path.Combine(server, "Yomori.Host" + suffix));
            using var peer = Launch(frontend, "--test-fixture-frontend");
            try
            {
                using var child = Launch(runner, "--test-web-fixture", kind, peer.Id.ToString());
                try
                {
                    int count = 0, reported = -1;
                    while (await child.StandardOutput.ReadLineAsync(ct) is { } line)
                    {
                        if (line.StartsWith("ok ", StringComparison.Ordinal) || line.StartsWith("fail ", StringComparison.Ordinal))
                        {
                            count++;
                            check(line.StartsWith("ok ", StringComparison.Ordinal), line[(line.IndexOf(' ') + 1)..]);
                        }
                        else if (line.StartsWith("done ", StringComparison.Ordinal)) reported = int.Parse(line[5..]);
                        else Console.WriteLine(line);
                    }
                    await child.WaitForExitAsync(ct);
                    Require(child.ExitCode == 0 && count > 0 && reported == count, "paired fixture failed: " + kind);
                }
                finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
            }
            finally
            {
                try { peer.StandardInput.Close(); await peer.WaitForExitAsync(ct); }
                finally { if (!peer.HasExited) { peer.Kill(); await peer.WaitForExitAsync(); } }
            }
        }
        finally { await CleanAsync(suite.FullName); }
    }

    internal static async Task<string> ReviewAsync(HostState host, int frontend, ProgramApproval expected,
        Snapshot snapshot, Action<bool, string> check, CancellationToken ct)
    {
        Task<Reply> Send(Command command) => host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, command), frontend, ct);
        var prompt = new Command("settings-credential-prompt", Revision: snapshot.Revision, Version: snapshot.Profile!.Version,
            Target: "programs", Enabled: true);
        check(await host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, prompt), frontend, ct, webReadOnly: true)
            is { Error: { Code: "denied", Stage: "web" }, ObjectId: null }, "Web role received a program offer");
        var reply = await Send(prompt);
        if (reply.Error != null || reply.ObjectId == null ||
            JsonSerializer.Deserialize<ProgramOffer>(reply.ObjectId) is not { Unavailable: 0, Programs: [var image] } offer ||
            offer.Ticket == Guid.Empty || image != expected)
            throw new InvalidOperationException("Unexpected fixture program offer.");
        var selection = new ProgramSelection(Local: true, Agent: false, Indices: [0]);
        var confirmed = await Send(prompt with { Method = "settings-credential", Instance = offer.Ticket,
            Name = JsonSerializer.Serialize(selection) });
        if (confirmed.Error != null || confirmed.ObjectId != offer.Ticket.ToString("N"))
            throw new InvalidOperationException("Fixture approval failed.");
        return confirmed.ObjectId;
    }

    private static async Task RunLocalAsync(int frontend, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        var id = Guid.NewGuid();
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        if (Directory.Exists(root)) throw new IOException("unexpected test workspace");
        var suite = Directory.CreateTempSubdirectory("Yomori-WebTasks-");
        try
        {
            var server = Path.Combine(suite.FullName, "server");
            var hostImage = Stage(server, "Yomori.Host", "Yomori.Host.exe");
            var bridgeImage = Stage(Path.Combine(suite.FullName, "webbridge"), "WebBridgeChecks", "Yomori.WebBridge.exe");
            using (var invalid = Launch(hostImage, "--workspace", id.ToString(), "--allow-web-tasks"))
            {
                await invalid.WaitForExitAsync(ct);
                check(invalid.ExitCode == 2 && !Directory.Exists(root), "task flag without Web accepted");
            }
            var probeId = Guid.NewGuid();
            var probeRoot = Path.Combine(Path.GetDirectoryName(root)!, probeId.ToString("N"));
            if (Directory.Exists(probeRoot)) throw new IOException("unexpected probe workspace");
            using (var readOnly = Launch(hostImage, "--workspace", probeId.ToString(), "--allow-web"))
            {
                try
                {
                    Require((await readOnly.StandardOutput.ReadLineAsync(ct))?.StartsWith("ready pid=") == true, "readonly Host startup");
                    using var probe = new System.IO.Pipes.NamedPipeClientStream(".", WebTaskWire.Name(probeId, server),
                        System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                    try { await probe.ConnectAsync(350, ct); check(false, "readonly Host exposed write pipe"); }
                    catch (TimeoutException) { check(true, "readonly Host"); }
                }
                finally
                {
                    if (!readOnly.HasExited) { readOnly.Kill(); await readOnly.WaitForExitAsync(); }
                    await CleanAsync(probeRoot);
                }
            }
            string serverApproval;
            using (var ws = new Workspace(id))
            {
                Require(root == ws.Root, "test workspace mismatch");
                var image = Stage(ws.Scripts, "WebBridgeChecks", Fixture);
                var expected = Workspace.InspectProgram(image);
                File.WriteAllBytes(Path.Combine(ws.Scripts, "marker"), []);
                Require(new InitWizardState(Path.Combine(root, "init-wizard.json")).MarkCompleted(DateTimeOffset.UtcNow), "wizard");
                var doc = new CalendarDocument
                {
                    Library = new[] { "demo", "other" }.Select(key => new TaskDefinition { Id = key,
                        Task = new() { Name = key, ScriptPath = image, CloseGameOnScriptExit = false, TimeoutMinutes = 0 } }).ToList(),
                    Daily = [new() { Id = "slot", Queues = [new() { Entries = [new() { TaskId = "demo" },
                        new() { TaskId = "other", Enabled = false }, new() { WaitSeconds = 15 }] }] }]
                };
                var store = new CalendarStore(Path.Combine(root, "daily_orchestration.v2.json"));
                Require(store.Save(doc, 0), "seed");
                string approval;
                using (var review = new HostState(ws, true, TimeProvider.System, null, false, false))
                {
                    var before = (await review.DispatchAsync(new(Guid.NewGuid(), review.Epoch, new("snapshot")),
                        Environment.ProcessId, ct, webReadOnly: true)).Snapshot!;
                    var launch = new TaskLaunch(before.TodayKey!, before.Revision, before.Profile!.Version, "slot", "");
                    var call = new TaskCall(Guid.NewGuid(), "preflight", Launch: launch,
                        Access: Access(id, review.Epoch).ToUtf8(), Watch: Guid.NewGuid());
                    check(await review.HandleWebTaskAsync(call, () => true, ct) is { Error: "denied", Digest: null },
                        "unapproved local fixture accepted");
                    approval = await ReviewAsync(review, frontend, expected, before, check, ct);
                }
                using var host = new HostState(ws, true, TimeProvider.System, null, false, false, launchApproval: approval);
                check(ws.ApprovedPath(ws.ProgramKey(image)) == image, "local fixture approval not restored");
                await GuardsAsync(id, host, ws, store, bridgeImage, check, ct);
                // Guards edit and undo the calendar. The separate Host needs its own one-shot approval at the new revision.
                var current = (await host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, new("snapshot")),
                    Environment.ProcessId, ct, webReadOnly: true)).Snapshot!;
                serverApproval = await ReviewAsync(host, frontend, expected, current, check, ct);
            }
            using var serverProcess = Launch(hostImage,
                ["--workspace", id.ToString(), "--allow-local", "--allow-web", "--allow-web-tasks"], serverApproval);
            try
            {
                var line = await serverProcess.StandardOutput.ReadLineAsync(ct);
                Require(line?.StartsWith("ready pid=") == true, "isolated Host startup");
                var epoch = Guid.ParseExact(line!.Split("epoch=")[1], "N");
                check(!await new LocalWebTaskHost(id, server).IsEnabledAsync(epoch, ct), "non-Bridge process accepted");
                using var bridge = Launch(bridgeImage, "--test-task-bridge", id.ToString(), epoch.ToString());
                try { await bridge.WaitForExitAsync(ct); check(bridge.ExitCode == 0, "same-suite task pipe"); }
                finally { if (!bridge.HasExited) { bridge.Kill(); await bridge.WaitForExitAsync(); } }
            }
            finally { if (!serverProcess.HasExited) { serverProcess.Kill(); await serverProcess.WaitForExitAsync(); } }
            check(new FileInfo(Path.Combine(root, "scripts", "marker")).Length == 1, "fixture did not start exactly once");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL task checks {e.GetType().Name} at {new StackTrace(e, true).GetFrame(0)?.GetFileLineNumber()}");
            throw;
        }
        finally
        {
            await CleanAsync(root);
            await CleanAsync(suite.FullName);
        }
    }

    private static async Task CleanAsync(string path)
    {
        for (int attempt = 0; Directory.Exists(path); attempt++)
        {
            try { Directory.Delete(path, true); return; }
            catch (IOException) when (attempt < 30) { await Task.Delay(100); }
        }
    }

    private static async Task GuardsAsync(Guid id, HostState host, Workspace ws, CalendarStore store, string bridge,
        Action<bool, string> check, CancellationToken ct)
    {
        var s = (await host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, new("snapshot")), Environment.ProcessId, ct)).Snapshot!;
        var access = Access(id, host.Epoch);
        var launch = new TaskLaunch(s.TodayKey!, s.Revision, s.Profile!.Version, "slot", "");
        var preview = new TaskCall(Guid.NewGuid(), "preflight", Launch: launch, Access: access.ToUtf8(), Watch: Guid.NewGuid());
        check((await host.HandleWebTaskAsync(preview, null, ct)).Error == "denied", "missing callback");
        check((await host.HandleWebTaskAsync(preview, () => throw new IOException(), ct)).Error == "denied", "broken callback");
        check(!(preview with { Action = "shutdown" }).Valid() && !(preview with { Operation = Guid.NewGuid() }).Valid() &&
            !(preview with { Action = "stop", Launch = null, Halt = new(NewId(), null!, "slot", Guid.NewGuid()) }).Valid(), "unsupported wire requests");
        foreach (var json in new[] { "{\"Action\":\"history\",\"Action\":\"operation\"}", "{\"Command\":{}}",
            "{\"Action\":\"start\",\"Launch\":{\"Revision\":1}}" })
        {
            using var wire = new MemoryStream();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            await LocalPipe.WriteAsync(wire, doc.RootElement, ct);
            wire.Position = 0;
            try { await WebTaskWire.ReadAsync<TaskCall>(wire, ct); check(false, "malformed task frame"); }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException) { check(true, "invalid frame"); }
        }
        var deadline = Environment.TickCount64 + 60000;
        using var peer = Process.GetCurrentProcess();
        using var revoked = new CancellationTokenSource();
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, WebTaskWire.Revocation(preview.Watch));
        using var monitor = EventWaitHandle.OpenExisting(WebTaskWire.Revocation(preview.Watch));
        using var registered = revoked.Token.Register(() => signal.Set());
        bool Live() => WebTaskPipe.Live(peer, monitor, deadline, ct);
        check(Live() && !WebTaskPipe.Live(peer, null, deadline, ct) && !WebTaskPipe.Live(peer, monitor, 0, ct) &&
            !WebTaskPipe.Live(peer, monitor, deadline, new(true)), "missing event, timeout or cancellation accepted");
        using (var gone = Launch(bridge, "--exit-task-peer"))
        {
            _ = gone.SafeHandle;
            await gone.WaitForExitAsync(ct);
            check(!WebTaskPipe.Live(gone, monitor, deadline, ct) && !monitor.WaitOne(0), "peer disappeared without signaling");
        }
        foreach (bool afterBind in new[] { false, true })
        {
            var digest = (await host.HandleWebTaskAsync(preview, Live, ct)).Digest;
            Require(digest != null, "preview");
            var request = preview with { Id = Guid.NewGuid(), Action = "start", Operation = Guid.NewGuid(), Launch = launch with { Digest = digest } };
            bool Recheck()
            {
                if (store.Read().Runs.Any(r => r.Status == (afterBind ? "dispatched" : "claimed")))
                {
                    if (afterBind) revoked.Cancel();
                    else return false;
                }
                return Live();
            }
            var answer = await host.HandleWebTaskAsync(request, Recheck, ct);
            check(answer.Error == "rejected" && answer.Run == null && store.Read().Runs.Count == 0 &&
                !File.Exists(Path.Combine(ws.Root, "recovery-hold.json")), "unlaunched claims not released");
            var result = await host.HandleWebTaskAsync(new(Guid.NewGuid(), "operation", request.Operation), null, ct);
            check(result.Error == "rejected" && result.Run == null, "rejected launch journal");
        }
        check(!Live() && new FileInfo(Path.Combine(ws.Scripts, "marker")).Length == 0, "revoked task launched");
        var edit = new TaskEdit("toggle-entry", launch.TodayKey, s.Revision, launch.ProfileVersion, "daily", "slot", "", "demo", 0, null, false, null);
        var change = preview with { Action = "edit", Launch = null, Edit = edit, Operation = Guid.NewGuid() };
        var path = Path.Combine(ws.Root, "daily_orchestration.v2.json");
        var original = File.ReadAllBytes(path);
        using var revokeEdit = new CancellationTokenSource();
        Task<TaskAnswer> pending;
        using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pending = Task.Run(() => host.HandleWebTaskAsync(change, () => !revokeEdit.IsCancellationRequested, ct), ct);
            var journal = Path.Combine(ws.Operations, change.Operation.ToString("N") + ".json");
            while (!File.Exists(journal) && !pending.IsCompleted) await Task.Delay(5, ct);
            Require(!pending.IsCompleted, "expected calendar lock wait");
            revokeEdit.Cancel();
        }
        check((await pending).Error != null && original.SequenceEqual(File.ReadAllBytes(path)) &&
            !File.Exists(Path.Combine(ws.Root, "calendar-undo.json")), "revoked edit persisted while waiting for lock");
        CheckRelease(id, host.Epoch, ws.Root, store, launch, check);
        await CheckReplaceAsync(host, change, path, check, ct);
    }

    private static async Task CheckReplaceAsync(HostState host, TaskCall change, string path,
        Action<bool, string> check, CancellationToken ct)
    {
        var toggle = change.Edit!;
        var move = toggle with { Action = "move-entry", Destination = 1, Enabled = null };
        async Task Reject(TaskEdit edit)
        {
            var original = File.ReadAllBytes(path);
            var dir = Path.GetDirectoryName(path)!;
            string pattern = Path.GetFileName(path) + ".*.tmp";
            var undo = Path.Combine(dir, "calendar-undo.json");
            var ledger = File.Exists(undo) ? File.ReadAllBytes(undo) : null;
            bool flushed = false;
            bool Live()
            {
                var temp = Directory.EnumerateFiles(dir, pattern).SingleOrDefault();
                if (temp == null) return true;
                // Closed and readable only after Serialize and Flush(true) have completed.
                flushed = File.ReadAllBytes(temp).Length > 0;
                return false;
            }
            var request = change with { Operation = Guid.NewGuid(), Edit = edit };
            var result = await host.HandleWebTaskAsync(request, Live, ct);
            check(flushed && result.Error == "rejected" && original.SequenceEqual(File.ReadAllBytes(path)) &&
                !Directory.EnumerateFiles(dir, pattern).Any() && (ledger == null ? !File.Exists(undo) : ledger.SequenceEqual(File.ReadAllBytes(undo))),
                "revoked after flush: " + edit.Action);
        }
        await Reject(toggle);
        await Reject(move);
        var apply = change with { Operation = Guid.NewGuid(), Edit = move };
        var applied = await host.HandleWebTaskAsync(apply, () => true, ct);
        Require(applied.Error == null && applied.Revision == move.Revision + 1, "move before undo");
        var undo = new TaskEdit("undo", move.TodayKey, applied.Revision!.Value, move.ProfileVersion,
            move.Scope, move.Slot, move.Channel, null, null, null, null, apply.Operation);
        await Reject(undo);
        var reply = await host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, new("undo", Guid.NewGuid(),
            undo.Revision, apply.Operation.ToString("N"))), Environment.ProcessId, ct);
        check(reply.Error == null && reply.Revision == undo.Revision + 1, "desktop undo regression");
    }

    private static void CheckRelease(Guid id, Guid epoch, string root, CalendarStore store, TaskLaunch launch, Action<bool, string> check)
    {
        var target = new Yomori.Host.WebStartTarget(id, epoch, launch.TodayKey, launch.Revision, launch.ProfileVersion, "slot", null);
        string batch = NewId();
        Work[] work = [new(batch, "slot", NewId(), [], "", null, null), new(batch, "slot", NewId(), [], "fixture", null, NewId())];
        var rows = work.Select(w => new CalendarRun { Token = w.Claim, SlotId = "slot", Day = launch.TodayKey,
            ChannelId = w.Channel, Status = "claimed", ClaimedAt = DateTimeOffset.Now }).ToArray();
        Require(store.TryClaimMany(rows, launch.Revision, requireAll: true).Count == 2, "multiple claim seed");
        bool Release(Work[] list, bool bound) => HostState.ReleaseWebClaims(root, target, batch, list, bound);
        check(!Release([work[0], work[1] with { Claim = NewId() }], false) && store.Read().Runs.Count == 2, "wrong token removed claim");
        Require(store.NoteBatch(work[0].Claim, batch, "dispatched"), "partial bind");
        check(!Release(work, false) && !Release(work, true) && store.Read().Runs.Count == 2, "partial batch removed");
        Require(store.NoteBatch(work[1].Claim, batch, "dispatched"), "full bind");
        check(!Release([work[0]], true) && Release(work, true) && !Release(work, true) && store.Read().Runs.Count == 0,
            "partial or duplicate release");
    }

    private static async Task BridgeAsync(Guid id, Guid epoch, CancellationToken ct)
    {
        string server = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server"));
        var local = new LocalWebTaskHost(id, server);
        Require(await local.IsEnabledAsync(epoch, ct) && !await local.IsEnabledAsync(Guid.NewGuid(), ct), "task handshake");
        var read = new HostClient(id, server, "web-readonly", WebReadCapabilities.Required);
        var s = await read.ReadSnapshotAsync(ct);
        Require((await read.SendAsync(new("start", Guid.NewGuid(), s.Revision, "slot"), epoch, ct)).Error?.Code == "denied", "read role");
        using var revoke = new CancellationTokenSource();
        var access = Access(id, epoch);
        var grant = new WebTaskGrant(id, access.DeviceId, epoch, access.GrantId, access.ExpiresAt,
            [new("slot", "", true, true, true)], revoke.Token);
        var change = new WebArrangementRequest("toggle-entry", Guid.NewGuid(), s.TodayKey!, s.Revision,
            s.Profile!.Version, "daily", "slot", "", "demo", 0, Enabled: false);
        Require((await local.ApplyArrangementAsync(access, change, default, ct)).Error != null, "non-revocable edit");
        // Hold the real calendar lock across a cross-process cancellation. The Bridge may
        // return early. The Host must still see the signaled event after the wait ends.
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        var canceled = change with { Operation = Guid.NewGuid() };
        using (var gone = new CancellationTokenSource())
        using (File.Open(Path.Combine(root, "daily_orchestration.v2.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var pending = local.ApplyArrangementAsync(access, canceled, gone.Token, ct);
            var journal = Path.Combine(root, "operations", canceled.Operation.ToString("N") + ".json");
            while (!File.Exists(journal) && !pending.IsCompleted) await Task.Delay(5, ct);
            Require(!pending.IsCompleted, "missing pipe lock wait");
            await gone.CancelAsync();
            try { Require((await pending).Error != null, "revoked pipe edit"); }
            catch (OperationCanceledException) { }
        }
        Require((await read.ReadSnapshotAsync(ct)).Revision == s.Revision, "revoked pipe edit persisted");
        var applied = await local.ApplyArrangementAsync(access, change, revoke.Token, ct);
        Require(applied.Error == null && applied.Revision == s.Revision + 1, "toggle");
        var undo = new WebArrangementRequest("undo", Guid.NewGuid(), s.TodayKey!, applied.Revision!.Value,
            s.Profile.Version, "daily", "slot", "", UndoOperation: change.Operation);
        Require((await local.ApplyArrangementAsync(access, undo, revoke.Token, ct)).Error == null, "undo");
        s = await read.ReadSnapshotAsync(ct);
        var target = new WebStartTarget(id, epoch, s.TodayKey!, s.Revision, s.Profile!.Version, "slot", "");
        var plan = await local.PreflightAsync(grant, target, ct) ?? throw new InvalidOperationException("preflight");
        Require((await local.StartCheckedAsync(grant, plan with { Digest = new string('0', 64) }, Guid.NewGuid(), ct)).Error != null,
            "stale digest");
        var operation = Guid.NewGuid();
        var sends = await Task.WhenAll(local.StartCheckedAsync(grant, plan, operation, ct), local.StartCheckedAsync(grant, plan, operation, ct));
        var run = sends[0].Run ?? throw new InvalidOperationException("missing run");
        Require(sends.All(a => a.Error == null && a.ObjectId == run.Batch && a.Revision == s.Revision && a.Run?.Operation == operation), "duplicate launch");
        Require(run.Channels is [{ Claim: null, Generation: null, CommandId: null }] && run.Claim == null, "run leaked identifiers");
        var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"), "scripts", "marker");
        while (new FileInfo(marker).Length == 0) await Task.Delay(20, ct);
        var stop = new WebStopTarget(id, epoch, run.Batch, "");
        Require(await local.CheckStopAsync(grant, stop with { Batch = NewId() }, ct) == null &&
            await local.CheckStopAsync(grant, stop with { Channel = null! }, ct) == null, "unbound stop");
        var halt = await local.CheckStopAsync(grant, stop, ct) ?? throw new InvalidOperationException("stop check");
        Require((await local.StopCheckedAsync(grant, halt with { RunOperation = Guid.NewGuid() }, ct)).Error != null, "wrong run stop");
        Require((await local.StopCheckedAsync(grant, halt, ct)).ObjectId == run.Batch, "stop receipt");
        Reply status;
        do { await Task.Delay(20, ct); status = await local.ReadChannelAsync(stop, ct); } while (status.Run?.State == "running");
        Require(status.Run is { State: "stopped", Channels: [{ Channel: "", State: "stopped" }] } &&
            (await local.ReadOperationAsync(epoch, operation, ct)).Run?.State == "stopped" &&
            (await local.ReadHistoryAsync(epoch, 0, ct)).History is [{ State: "stopped" }], "settlement");
        revoke.Cancel();
        Require(await local.PreflightAsync(grant, target, ct) == null, "already revoked grant");
    }
}
