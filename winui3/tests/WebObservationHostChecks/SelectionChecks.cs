using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Yomori.Host;
using Yomori.Transport;
using Yomori.WebCapture;

internal static partial class Checks
{
    // Synthetic records only. This suite never queries a desktop window.
    private static async Task SelectionChecksAsync(CancellationToken ct)
    {
        var controller = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var selector = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        var other = new SecurityIdentifier("S-1-5-21-1-2-3-1003");
        Check(SelectionProcess.Paired(1, controller, 2, selector, 2, selector), "distinct paired account");
        Check(!SelectionProcess.Paired(1, controller, 1, selector, 1, selector), "controller session");
        Check(!SelectionProcess.Paired(1, controller, 2, controller, 2, controller), "controller account");
        Check(!SelectionProcess.Paired(1, controller, 2, selector, 2, other), "wrong account");
        Check(!SelectionProcess.Paired(1, controller, 2, selector, 3, selector), "wrong session");
        Check(!SelectionProcess.Paired(1, controller, 0, selector, 0, selector), "service session");
        var acl = SelectionProcess.Access(controller, selector);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();
        Check(acl.AreAccessRulesProtected && rules.Length == 3, "closed ACL");
        Check(rules.Single(r => r.IdentityReference == selector).PipeAccessRights == SelectionProcess.Rights &&
            (SelectionProcess.Rights & PipeAccessRights.CreateNewInstance) == 0, "minimum selector grant");
        Check(rules.Single(r => r.IdentityReference == controller).PipeAccessRights == PipeAccessRights.FullControl, "controller ACE");
        Check(rules.Single(r => r.AccessControlType == AccessControlType.Deny).IdentityReference ==
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), "reject network");
        try { SelectionProcess.Access(controller, controller); Check(false, "shared account ACL"); }
        catch (UnauthorizedAccessException) { Check(true, "shared account refused"); }
        using var self = new SelectionProcess(Environment.ProcessId);
        Check(self.Live && self.Created > 0, "pinned test process");
        try { self.VerifySuitePeer(self, self.Session, self.User); Check(false, "self accepted"); }
        catch (UnauthorizedAccessException) { Check(true, "same-session process rejected"); }
        try { using var bad = await SelectionProcess.ConnectAsync(@"remote\pipe", ct); Check(false, "nonlocal name"); }
        catch (UnauthorizedAccessException) { Check(true, "nonlocal name rejected"); }
        var id = Guid.NewGuid();
        Check(WebWindowSelector.FrameFactory() == null, "untrusted test directory must not load WGC");
        foreach (var hash in new[] { null, "", "bad", new string('a', 63), new string('x', 64), new string('b', 65) })
            Check(!WebWindowSelector.ValidDigest(hash), "invalid component digest");
        Check(WebWindowSelector.ValidDigest(new string('a', 64)), "valid digest syntax");
        foreach (string[] args in new string[][] { ["--select-web-window"], ["--select-web-window", "bad", "a", "5"],
            ["--select-web-window", id.ToString(), "a!", "5"], ["--select-web-window", id.ToString(), "a", "0"],
            ["--select-web-window", id.ToString(), "a", "5", "--hwnd", "1"],
            ["--select-web-window", id.ToString(), "a", Environment.ProcessId.ToString()] })
            Check(await WebWindowSelector.RunAsync(args) == 2, "unexpected selector argument");

        var hello = new SelectionHello(id, "a", 2, 123, 234, "fixture");
        var offer = new SelectionOffer(hello, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var app = new SelectedApplication(Guid.NewGuid(), 567, 456, 678, "fixture", -1200, 0, 640, 360, 678, "TestWindow");
        var selection = new SelectionConfirmation(offer, Guid.NewGuid(), app);
        Check(offer.Matches(hello) && selection.Matches(offer), "valid confirmation");
        foreach (var changed in new[] { hello with { Channel = "b" }, hello with { Workspace = Guid.NewGuid() },
            hello with { Session = 3 }, hello with { SelectorPid = 999 }, hello with { HostPid = 555 }, hello with { Build = "old" } })
            Check(!offer.Matches(changed), "foreign picker handshake");
        foreach (var changed in new[] { offer with { Epoch = Guid.NewGuid() }, offer with { GraphicsInstance = Guid.NewGuid() },
            offer with { TargetGeneration = Guid.NewGuid() }, offer with { Peer = hello with { Build = "old" } } })
            Check(!selection.Matches(changed), "replayed picker confirmation");
        Check(!(selection with { SelectionGeneration = Guid.Empty }).Matches(offer), "no explicit choice");
        foreach (var changed in new[] { app with { WindowGeneration = Guid.Empty }, app with { Hwnd = 0 },
            app with { ProcessId = hello.HostPid }, app with { ProcessId = hello.SelectorPid }, app with { ThreadId = 0 },
            app with { WindowClass = "" }, app with { CreatedUtcTicks = 0 }, app with { Title = "unsafe\u202e" },
            app with { Width = 641 }, app with { Height = 63 } })
            Check(!(selection with { Application = changed }).Matches(offer), "untrusted selection");
        Check(SelectedApplicationWindow.ApplicationOnly("fixture.exe", "AppWindow", 0, 0), "ordinary application");
        foreach (var name in new[] { "mstsc.exe", "Yomori.exe", "Yomori.Host.exe", "explorer.exe", "msrdc.exe", "DWM.exe" })
            Check(!SelectedApplicationWindow.ApplicationOnly(name, "AppWindow", 0, 0), "viewer rejected");
        foreach (var name in new[] { "WorkerW", "Progman", "TSSHELLCONTAINERCLASS", "Shell_TrayWnd", "#32770" })
            Check(!SelectedApplicationWindow.ApplicationOnly("fixture.exe", name, 0, 0), "shell rejected");
        Check(!SelectedApplicationWindow.ApplicationOnly("fixture.exe", "AppWindow", 0x40000000, 0), "child rejected");
        foreach (var flag in new[] { 0x80, 0x20, 0x8000000, 0x200000 })
            Check(!SelectedApplicationWindow.ApplicationOnly("fixture.exe", "AppWindow", 0, flag), "unsafe surface rejected");
        foreach (uint evt in new uint[] { 0x8000, 0x8001, 0x8002, 0x8003, 0x800B, 0x800C, 0x800F, 0x8017, 0x8018 })
            Check(TargetWindowPicker.Invalidates(evt, app.Hwnd, app.Hwnd, 0, 0), "window transition ignored");
        Check(!TargetWindowPicker.Invalidates(0x8001, 123, app.Hwnd, 0, 0), "unrelated window");
        Check(!TargetWindowPicker.Invalidates(0x800C, app.Hwnd, app.Hwnd, -4, 0), "unrelated control");
        Check(TargetWindowPicker.LocalMouse(2, 1), "physical mouse");
        foreach (uint origin in new uint[] { 0, 2, 4, 8 })
            Check(!TargetWindowPicker.LocalMouse(2, origin), "unattributed or injected input");
        Check(!TargetWindowPicker.LocalMouse(1, 1), "non-mouse confirmation");
        foreach (var reason in new[] { "release", "picker", "host", "disconnect", "display", "replacement", "no-factory", "timeout", "replay" })
            await SelectionLifetimeAsync(reason, ct);
        await RebindSelectionAsync(ct);
    }

    private static async Task RebindSelectionAsync(CancellationToken ct)
    {
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<string>();
        int stage = 0;
        (string Account, int Session, string Generation)? Read() => Volatile.Read(ref stage) switch
        {
            1 => ("fixture", 2, "first"),
            2 => ("fixture", 2, "second"),
            3 => ("fixture", 3, "third"),
            _ => null
        };
        var watcher = WebWindowSelections.FollowPeerAsync(Read, async (endpoint, stopped) =>
        {
            changes.Writer.TryWrite("start-" + endpoint.Generation);
            try { await Task.Delay(Timeout.Infinite, stopped); }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            await Task.Yield();
            changes.Writer.TryWrite("stop-" + endpoint.Generation);
        }, closing.Token);
        async Task Next(string expected) => Check(await changes.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct)
            == expected, "superseded listener not joined");
        Check(!watcher.IsCompleted && !changes.Reader.TryRead(out _), "started without a paired agent");
        Volatile.Write(ref stage, 1);
        await Next("start-first");
        Volatile.Write(ref stage, 2);
        await Next("stop-first");
        await Next("start-second");
        Volatile.Write(ref stage, 0);
        await Next("stop-second");
        Volatile.Write(ref stage, 3);
        await Next("start-third");
        closing.Cancel();
        await watcher.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await Next("stop-third");
        Check(!changes.Reader.TryRead(out _), "restarted after shutdown");
    }

    private static async Task SelectionLifetimeAsync(string reason, CancellationToken ct)
    {
        string name = "Yomori.Selection.Test." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var client = await SelectionProcess.ConnectAsync(name, ct);
        await server.WaitForConnectionAsync(ct);
        using var self = new SelectionProcess(Environment.ProcessId);
        Check(SelectionProcess.PeerPid(server, self.Session) == self.Pid &&
            SelectionProcess.PeerPid(client, self.Session) == self.Pid, "kernel peer identity");
        try { SelectionProcess.PeerPid(server, self.Session + 1); Check(false, "wrong session accepted"); }
        catch (UnauthorizedAccessException) { Check(true, "wrong session rejected"); }
        var provider = new WebWindowSelections();
        using var host = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var picker = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var closeServer = host.Token.Register(server.Dispose);
        using var closeClient = picker.Token.Register(client.Dispose);
        var display = Display(Guid.NewGuid(), Guid.NewGuid());
        var window = Window(display, host.Token) with { SelectorPid = 333 };
        Guid generation = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool valid = true, matching = true;
        var monitor = provider.MonitorAsync(server, window, generation, host, _ => new(Volatile.Read(ref valid)));
        Check(provider.ReadSelected().Count == 0 && provider.Claim(window) == null, "published before initial check");
        if (reason is "timeout" or "replay")
        {
            if (reason == "replay")
            {
                byte[] challenge = new byte[1];
                await client.ReadExactlyAsync(challenge, ct);
                Check(challenge[0] == 1, "first challenge");
                try { await client.WriteAsync(new byte[] { 2 }, ct); }
                catch (IOException) when (host.IsCancellationRequested) { /* Rejection may close before write completion. */ }
            }
            await FinishAsync(monitor);
            Check(host.IsCancellationRequested && provider.ReadSelected().Count == 0, "stale first confirmation");
            return;
        }
        var request = new DedicatedWindowCaptureRequest(display.Workspace, display.Epoch, display.GraphicsInstance,
            display.Channel, window.Title, window.Hwnd, window.ProcessId, display.SessionId, window.ProcessCreatedUtcTicks,
            generation, window.Width, window.Height, true, picker.Token);
        var target = new TargetWindowSelection(request, _ => new(Volatile.Read(ref matching)));
        var ping = new byte[1];
        int starts = 0;
        async Task ServeAsync(TargetWindowSelection received, CancellationToken token)
        {
            if (received != target || token != picker.Token) throw new InvalidOperationException();
            Interlocked.Increment(ref starts);
            gate.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
        }
        var follow = WebWindowSelector.FollowAsync(client, client.ReadAsync(ping, picker.Token).AsTask(), ping,
            target, () => true, picker, reason == "no-factory" ? null : ServeAsync);
        while (provider.ReadSelected().Count == 0 && !monitor.IsCompleted) await Task.Delay(5, ct);
        Check(provider.ReadSelected() is [var proof] && proof == window && starts == 0, "factory before claim");
        Check(provider.Claim(window with { SelectionGeneration = Guid.NewGuid() }) == null, "claim different selection");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => provider.Claim(window), ct)));
        using var claim = results.Single(c => c != null)!;
        Check(claim.Generation == generation && provider.Claim(window) == null, "duplicate claim");
        if (reason != "no-factory") await gate.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        switch (reason)
        {
            case "release": claim.Dispose(); claim.Dispose(); break;
            case "picker": picker.Cancel(); break;
            case "host": host.Cancel(); break;
            case "disconnect": client.Dispose(); break;
            case "display": Volatile.Write(ref valid, false); break;
            case "replacement": Volatile.Write(ref matching, false); break;
        }
        await FinishAsync(monitor);
        await FinishAsync(follow);
        Check(window.Invalidated.IsCancellationRequested && request.Invalidated.IsCancellationRequested &&
            provider.ReadSelected().Count == 0 && provider.Claim(window) == null, "revoked proof revived");
        Check(starts == (reason == "no-factory" ? 0 : 1), "unexpected frame listener count");

        async Task FinishAsync(Task task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(4), ct); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException) { }
        }
    }
}
