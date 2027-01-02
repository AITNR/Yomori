using System.IO.Pipes;
using Yomori.Host;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

internal static partial class Checks
{
    private sealed class FakeSelection(Fixture f) : IWebObservationSelectionSource
    {
        public IReadOnlyList<SelectedObservationWindow> ReadSelected() => [f.Window];
        public ObservationClaim Claim(SelectedObservationWindow w) => new(f.Selection.Target.TargetGeneration, null);
    }

    private static async Task PipeChecks()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        using (var f = new Fixture())
        {
            var open = f.Open;
            var request = new TargetInputOpen(TargetInputOpen.Protocol, open, f.Window.SelectionGeneration,
                f.Window.WindowGeneration, f.Agent);
            foreach (var invalid in new[] { request with { Role = FrameOpen.Protocol },
                request with { SelectionGeneration = Guid.NewGuid() }, request with { WindowGeneration = Guid.NewGuid() },
                request with { AgentGeneration = Guid.Empty }, request with { Frame = open with { BridgePid = open.BridgePid + 8 } },
                request with { Frame = open with { Review = open.Review with { DeviceId = Guid.NewGuid() } } },
                request with { Frame = open with { Review = open.Review with { ReviewId = Guid.NewGuid() } } },
                request with { Frame = open with { Review = open.Review with { ConnectionId = Guid.NewGuid() } } } })
            {
                using var pipe = new MemoryStream();
                await LocalPipe.WriteAsync(pipe, invalid, ct);
                long length = pipe.Length;
                pipe.Position = 0;
                await TargetInputPipe.ServeAsync(pipe, f.Selection, open, f.Window.SelectorPid, f.Frames, f, f.Clock, ct);
                Check(pipe.Length == length && f.Delivered.Count == 0, "invalid binding receives no readiness");
            }
        }
        var endpoint = new ControllerInputEndpoint();
        WebInputVerification? abandoned = null;
        foreach (var scenario in new[] { "coordinator", "coordinator-eof", "eof", "replacement", "lost-release", "stale-frame", "review-lost" })
        {
            using var f = new Fixture(2, true);
            string name = "Yomori.Checks." + Guid.NewGuid().ToString("N");
            using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var local = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(host.WaitForConnectionAsync(ct), local.ConnectAsync(ct));
            using var closed = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task Observe(Task work, Stream stream)
            {
                try { await work; }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                finally { stream.Dispose(); }
            }
            var controller = Observe(endpoint.BindAsync(host, f.Window, f.Open, closed.Token), host);
            var selector = Observe(TargetInputPipe.ServeAsync(local, f.Selection, f.Open, f.Window.SelectorPid,
                f.Frames, f, f.Clock, f.StreamLost.Token), local);
            var generation = f.Selection.Target.TargetGeneration;
            WebInputEvidence? e;
            while ((e = endpoint.Inspect(f.Window, generation)) == null && !controller.IsCompleted && !selector.IsCompleted)
                await Task.Delay(1, ct);
            Check(e != null && e.ReviewId == f.Open.Review.ReviewId && e.Surface == f.Original &&
                endpoint.Inspect(f.Window, Guid.NewGuid()) == null && endpoint.Inspect(f.Window with { Hwnd = 999 }, generation) == null,
                "bound exact live evidence");
            var original = f.Verification(e!);
            Task<bool> Send(int kind, int sequence, WebInputVerification? proof = null) => endpoint.SendAsync(
                new(proof ?? original, new(sequence, kind, 13, 14), f.Frame), ct);
            if (scenario is "coordinator" or "coordinator-eof")
                await ApprovedPath(f, endpoint, ct, scenario == "coordinator-eof" ? host : null);
            else
            {
                if (scenario == "replacement")
                    Check(!await endpoint.VerifyReleasedAsync(abandoned!, ct) && !await Send(Up, 3, abandoned!), "cannot replace original verifier");
                Check(!await Send(ShiftDown, 1, original with { Target = original.Target with { AgentGeneration = Guid.NewGuid() } }) &&
                    !await Send(ShiftDown, 1, original with { Evidence = e! with { ReviewId = Guid.NewGuid() } }) &&
                    !await Send(ShiftDown, 1, original with { Target = original.Target with { Surface = f.Surface with { Dpi = 96 } } }) &&
                    !await Send(ShiftDown, 1, original with { Target = original.Target with { Proof = Guid.Empty } }) &&
                    f.Delivered.Count == 0, "mismatched target rejected before submit");
                Check(await Send(ShiftDown, 1) && await Send(Down, 2), "correlated down receipts");
                f.Publish(100);
                Check(await endpoint.PulseAsync(original, f.Frame, ct) && f.Order(ShiftDown, Down), "pulse produces no input");
                switch (scenario)
                {
                    case "eof": abandoned = original; host.Dispose(); break;
                    case "lost-release":
                        f.OnSignal = s => s.Kind != Up;
                        Check(!await Send(Up, 3), "unknown release refused");
                        break;
                    case "replacement":
                        Check(await Send(Up, 3) && await Send(ShiftUp, 4) && await endpoint.VerifyReleasedAsync(original, ct),
                            "exact original release receipt");
                        break;
                    case "stale-frame":
                        f.Clock.Advance(350);
                        Check(f.Order(ShiftDown, Down, Up, ShiftUp) && await Send(Up, 3) && await Send(ShiftUp, 4) &&
                            await endpoint.VerifyReleasedAsync(original, ct), "same live pipe joins timed release");
                        break;
                    case "review-lost": await f.StreamLost.CancelAsync(); break;
                }
            }
            if (scenario is "coordinator" or "replacement" or "stale-frame") await closed.CancelAsync();
            await Task.WhenAll(controller, selector).WaitAsync(ct);
            Check(f.Order(ShiftDown, Down, Up, ShiftUp), "one reverse cleanup " + scenario);
            Check(e!.Invalidated.IsCancellationRequested && endpoint.Inspect(f.Window, generation) == null &&
                !await endpoint.VerifyReleasedAsync(original, ct), "disconnected is not released " + scenario);
        }
    }

    private static async Task ApprovedPath(Fixture f, ControllerInputEndpoint endpoint, CancellationToken ct,
        Stream? disconnect)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var selections = new WebInputSelections(new FakeSelection(f));
        using var claim = selections.Claim(f.Window);
        var peer = new WebInputPeer(f.Open.BridgePid, ct);
        bool marked = false, finished = false;
        Guid lease = Guid.NewGuid();
        var coordinator = new WebInputCoordinator(gate, f.Clock, endpoint, selections,
            (_, _) => new("LOCAL", "TEST", f.Agent, 42, lease), _ => true, _ => marked = true, (_, ok) => finished = ok);
        var d = f.Window.Display;
        var source = new InputHostSource(f.Open.Review.DeviceId, f.Open.Review.ConnectionId, d.Workspace,
            d.Epoch, d.Channel, f.Selection.Target.TargetGeneration);
        var inspect = await coordinator.CallAsync(peer, new(Guid.NewGuid(), "inspect", source));
        Check(inspect.Ok && inspect.Target != null && !marked && f.Delivered.Count == 0, "W4-only is read-only");
        var operation = f.Grant.Operation;
        var proof = inspect.Target!.Proof;
        Task<InputHostReply> Call(string action, InputHostSignal? signal = null) => coordinator.CallAsync(peer,
            new(Guid.NewGuid(), action, source, operation, proof, action is "approve" or "submit" ? f.Grant.Intent : null,
                signal, f.Frame));
        Check((await Call("occupy")).Ok, "reserve original");
        Check(!(await Call("submit", new(1, ShiftDown, 8, 31))).Ok && !marked && f.Delivered.Count == 0,
            "no explicit approval, no input");
        Check((await Call("approve")).Ok && !marked && f.Delivered.Count == 0, "approval never queues");
        Check(!(await Call("submit", new(1, ShiftDown, 7, 31))).Ok && f.Delivered.Count == 0, "reject non-client");
        Check((await Call("submit", new(1, ShiftDown, 8, 31))).Ok && (await Call("submit", new(2, Down, 8, 31))).Ok &&
            marked && f.Delivered.All(s => s.X == 0 && s.Y == 0), "physical client conversion exactly once");
        async Task<bool> LocalTakeover()
        {
            await gate.WaitAsync(ct);
            try { return await coordinator.TakeOverLockedAsync(); }
            finally { gate.Release(); }
        }
        if (disconnect != null)
        {
            var evidence = endpoint.Inspect(f.Window, source.TargetGeneration)!;
            disconnect.Dispose();
            while (!evidence.Invalidated.IsCancellationRequested) await Task.Delay(1, ct);
            await coordinator.CheckAsync();
            Check(coordinator.Occupied && !finished && !await LocalTakeover(), "lost receipt freezes Host and local takeover");
            var verify = new InputHostCall(Guid.NewGuid(), "verify", source, operation, proof);
            Check(!(await coordinator.CallAsync(peer, verify)).Ok && coordinator.Occupied,
                "Host cannot certify a disconnected selector even if it did drain");
            return;
        }
        await Task.WhenAll(coordinator.DisconnectAsync(peer), LocalTakeover(), coordinator.DisconnectAsync(peer));
        Check(!coordinator.Occupied && finished && f.Order(ShiftDown, Down, Up, ShiftUp), "takeover and disconnect join original cleanup");
    }
}
