using System.Diagnostics;
using System.Net;
using Yomori.Lan;
using Connection = Yomori.Lan.WebObservationSession.Connection;
using static SyntheticWindow;

int passed = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception(label);
    passed++;
}

async Task Ready(SyntheticWindow f, Connection c)
{
    Check(await c.RequestOfferAsync("visible", default) == "offer", "trusted offer");
    Check(await c.AcceptAnswerAsync("answer", default), "selected pair accepted");
    await f.ReadingAsync();
}

async Task Binding()
{
    var peer = IPAddress.Parse("192.168.20.6");
    await using (var off = new SyntheticWindow(enabled: false))
        Check(off.Owner.Bind(off.Cookie, off.ConnectionId, peer, off.Disconnect.Token) == null, "default closed");

    await using var f = new SyntheticWindow();
    Check(f.Owner.Bind("invalid", f.ConnectionId, peer, f.Disconnect.Token) == null, "no pairing");
    Check(f.Owner.Bind(f.Cookie, Guid.Empty, peer, f.Disconnect.Token) == null, "missing connection");
    Check(f.Owner.Bind(f.Cookie, f.ConnectionId, peer, default) == null, "unobservable connection");
    Check(f.Owner.Bind(f.Cookie, f.ConnectionId, IPAddress.Parse("192.168.21.6"), f.Disconnect.Token) == null, "wrong subnet");
    Check(f.Owner.Bind(f.Cookie, f.ConnectionId, IPAddress.Loopback, f.Disconnect.Token) == null, "no loopback exception");
    foreach (var denied in new[] { "", "hidden", "Visible" })
    {
        await using var c = f.Bind();
        c.Grant.Channels[0] = denied;
        Check(await c.RequestOfferAsync(denied, default) == null, "cannot expand paired scope");
        Check(await c.RequestOfferAsync("visible", default) == null, "one request per WSS");
    }
    var original = f.Window;
    foreach (var invalid in new[] { original with { DedicatedWindow = false }, original with { Epoch = Guid.NewGuid() },
        original with { TargetGeneration = Guid.Empty }, original with { Workspace = Guid.NewGuid() },
        original with { Invalidated = default }, original with { Channel = "another" }, original with { Title = "" } })
    {
        f.Window = invalid;
        await using var c = f.Bind();
        Check(await c.RequestOfferAsync("visible", default) == null, "no trusted window");
    }
    Check(f.Events.IsEmpty, "no prompt or acquisition for invalid bindings");
    f.Window = original;
    f.Approval = Task.FromResult(false);
    await using var rejected = f.Bind();
    Check(await rejected.RequestOfferAsync("visible", default) == null && await rejected.Released, "local denial");
    Check(f.Events.SequenceEqual(["prompt", "released"]), "no source on denial");
    var old = f.Prompt!.ObservationId;
    f.Approval = Task.FromResult(true);
    await using var accepted = f.Bind(connection: Guid.NewGuid());
    Check(await accepted.RequestOfferAsync("visible", default) == "offer", "new approval required");
    Check(f.Prompt.ObservationId != old && f.Prompt.DeviceId == f.DeviceId && f.Prompt.WindowTitle == "Synthetic" &&
        f.Prompt.TargetGeneration == original.TargetGeneration && f.Prompt.ExpiresAt == f.Clock.GetUtcNow().AddSeconds(30), "trusted prompt fields");
    Check(!await f.Owner.StopAsync(old) && !accepted.Stopped.IsCancellationRequested, "stale desktop stop");
    Check(await f.Owner.StopAsync(f.Prompt.ObservationId), "stop before answer");
    Check(!await accepted.AcceptAnswerAsync("answer", default), "late answer denied");
}

async Task Approvals()
{
    foreach (var action in new[] { "timeout", "logout", "switch", "disconnect", "throw", "lost" })
    {
        await using var f = new SyntheticWindow();
        var decision = Pending<bool>();
        f.Approval = decision.Task;
        await using var c = f.Bind();
        var request = c.RequestOfferAsync("visible", default);
        Check(f.Prompt != null && !request.IsCompleted, "pending local decision");
        await using var rival = f.Bind(f.Pair("rival"), Guid.NewGuid());
        Check(await rival.RequestOfferAsync("visible", default) == null, "second device excluded");
        switch (action)
        {
            case "timeout": f.Clock.Advance(30_000); break;
            case "logout": Check(f.Pairing.Logout(f.Cookie), "logout"); break;
            case "switch": f.Window = f.Window with { TargetGeneration = Guid.NewGuid() }; decision.SetResult(true); break;
            case "disconnect": f.Disconnect.Cancel(); break;
            case "throw": decision.SetException(new IOException()); break;
            case "lost": f.Changed.Cancel(); break;
        }
        Check(await request == null && await c.Released, "approval invalidated - " + action);
        decision.TrySetResult(true);
        Check(f.Events.SequenceEqual(["prompt", "released"]), "late decision cannot open");
    }
}

async Task LateOpen()
{
    foreach (var stage in new[] { "source", "offer", "answer" })
    {
        await using var f = new SyntheticWindow();
        var decision = Pending<bool>();
        var native = Pending<bool>();
        var offer = Pending<string?>();
        f.Approval = decision.Task;
        if (stage == "source") f.Open = native.Task;
        if (stage == "offer") f.Offer = offer.Task;
        if (stage == "answer") f.Answer = native.Task;
        await using var c = f.Bind();
        var request = c.RequestOfferAsync("visible", default);
        f.Clock.Advance(29_999);
        decision.SetResult(true);
        Task<bool>? answer = null;
        if (stage == "source") await f.OpenEntered.Task;
        if (stage == "offer") await f.OfferEntered.Task;
        if (stage == "answer")
        {
            Check(await request == "offer", "offer before deadline");
            f.Clock.Advance(9_999);
            answer = c.AcceptAnswerAsync("answer", default);
            await f.AnswerEntered.Task;
        }
        Check(!f.NativeStop.IsCancellationRequested, "budget still available");
        f.Clock.Advance(1);
        Check(f.NativeStop.IsCancellationRequested && c.Stopped.IsCancellationRequested, "budget cancels open - " + stage);
        var stopped = f.Owner.StopAsync(f.Prompt!.ObservationId);
        Check(!stopped.IsCompleted && !c.Released.IsCompleted, "do not claim release while opening");
        await using var retry = f.Bind(connection: Guid.NewGuid());
        Check(await retry.RequestOfferAsync("visible", default) == null, "no new subscription during cancellation");
        native.SetResult(true);
        offer.SetResult("offer");
        Check(await stopped, "late open drained");
        Check(answer != null ? !await answer : await request == null, "late open result ignored");
        Check(f.Events.TakeLast(stage == "source" ? 2 : 3).SequenceEqual(stage == "source"
            ? new[] { "source", "released" } : ["sender", "source", "released"]), "late release order");
        Check(!f.Events.Any(e => e.StartsWith("send-")), "never send after late open");
    }
}

async Task Evidence()
{
    await using var f = new SyntheticWindow();
    await using var c = f.Bind();
    await Ready(f, c);
    await c.AcknowledgeAsync(0, default);
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "no invented frames");
    await f.PublishAsync(7, uint.MaxValue);
    await f.PublishAsync(12, 0);
    await c.AcknowledgeAsync(12, default);
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "sequence cannot stand in for RTP");
    await c.AcknowledgeAsync(uint.MaxValue, default);
    Check(f.Owner.TryGetAcknowledgedFrame(f.Target, out var old) && old!.Sequence == 7, "earlier displayed frame");
    await c.AcknowledgeAsync(0, default);
    await c.AcknowledgeAsync(uint.MaxValue, default);
    Check(f.Owner.TryGetAcknowledgedFrame(f.Target, out var current) && current!.Sequence == 12 &&
        current.ObservationId == f.Prompt!.ObservationId, "wrap and ignore replay");
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target with { ConnectionId = Guid.NewGuid() }, out _), "no cross-connection proof");
    f.Clock.Advance(1000);
    await c.AcknowledgeAsync(0, default);
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "stale cannot renew proof");
    for (uint i = 1; i <= 65; i++) await f.PublishAsync(i + 12, i);
    await c.AcknowledgeAsync(1, default);
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "64-frame eviction");
    await c.AcknowledgeAsync(2, default);
    Check(f.Owner.TryGetAcknowledgedFrame(f.Target, out var last) && last!.Sequence == 14, "oldest retained frame");
    f.Frames.Writer.TryWrite(f.Frame(78)); // NextRtp is still 65.
    Check(await c.Released && last!.Revoked.IsCancellationRequested, "reused RTP closes stream");
    Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "no ambiguous proof");
}

async Task DispatchEvidence()
{
    // Keep the media return blocked. The local dispatch proof and Web receive times use
    // the same monotonic source, independent of the fake clock driving lease expiration.
    foreach (var scenario in new[] { "early", "queued", "guess", "guess-queued", "equal", "unknown", "stale-marker",
        "future-marker", "missing-receive", "future-receive", "different", "failed", "threw", "revoked", "lost",
        "changed", "expired", "reused", "reconnect" })
    {
        await using var f = new SyntheticWindow();
        await using var c = f.Bind();
        await Ready(f, c);
        await f.PublishAsync(1, uint.MaxValue);
        var before = Stopwatch.GetTimestamp();
        var pending = Pending<uint?>();
        f.Send = pending.Task;
        f.Frames.Writer.TryWrite(f.Frame(2));
        await f.SlowSend.Task;
        long guess = Stopwatch.GetTimestamp();
        long marker = Stopwatch.GetTimestamp();
        f.MarkerWrittenAt = scenario switch
        {
            "unknown" => 0, "stale-marker" => before, "future-marker" => long.MaxValue, _ => marker
        };
        long received = scenario switch
        {
            "guess" or "guess-queued" => guess, "equal" => marker,
            "missing-receive" => 0, "future-receive" => long.MaxValue, _ => Stopwatch.GetTimestamp()
        };
        bool queued = scenario is "queued" or "guess-queued";
        try
        {
            if (!queued)
            {
                var receipt = c.AcknowledgeAsync(scenario == "different" ? 1u : 0u, received, default);
                Check(receipt.IsCompletedSuccessfully, "receipt never blocks send - " + scenario);
                if (scenario == "different") await c.AcknowledgeAsync(0, default);
            }
            Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _) &&
                !f.Owner.TryConsumeAcknowledgedFrame(f.Target, 0, out _), "no evidence before success - " + scenario);
            switch (scenario)
            {
                case "revoked": Check(f.Pairing.Revoke(f.DeviceId), "revoked in flight"); break;
                case "lost": f.Disconnect.Cancel(); break;
                case "changed": f.Window = f.Window with { TargetGeneration = Guid.NewGuid() }; break;
                case "expired": f.Clock.Advance(1000); break;
                case "reconnect": c.Stop(); break;
            }
            if (scenario == "threw") pending.SetException(new IOException());
            else pending.SetResult(scenario switch { "failed" => null, "reused" => uint.MaxValue, _ => 0u });
        }
        finally { pending.TrySetResult(null); }

        if (scenario is "failed" or "threw" or "revoked" or "lost" or "changed" or "expired" or "reused" or "reconnect")
        {
            Check(await c.Released && !f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "discard on " + scenario);
            if (scenario != "reconnect") continue;
            f.Send = null;
            var next = f.Target with { ConnectionId = Guid.NewGuid() };
            await using var other = f.Bind(connection: next.ConnectionId);
            await Ready(f, other);
            await f.PublishAsync(1, 0);
            await c.AcknowledgeAsync(0, default);
            await other.AcknowledgeAsync(0, received, default);
            Check(!f.Owner.TryGetAcknowledgedFrame(next, out _), "no proof across reconnect");
            continue;
        }

        await f.ReadingAsync();
        if (queued) await c.AcknowledgeAsync(0, received, default);
        if (scenario is "early" or "queued")
        {
            Check(f.Owner.TryGetAcknowledgedFrame(f.Target, out var frame) && frame!.Sequence == 2,
                "actual marker then display across RTP wrap - " + scenario);
            Check(!f.Owner.TryConsumeAcknowledgedFrame(f.Target, uint.MaxValue, out _) &&
                f.Owner.TryConsumeAcknowledgedFrame(f.Target, 0, out var consumed) && consumed == frame, "exact W5 frame");
            await c.AcknowledgeAsync(0, received, default);
            await c.AcknowledgeAsync(uint.MaxValue, default);
            Check(!f.Owner.TryConsumeAcknowledgedFrame(f.Target, 0, out _), "W5 cannot consume twice");
        }
        else Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "reject invalid early proof - " + scenario);
    }
}

async Task InputDuringDispatch()
{
    foreach (bool action in new[] { false, true })
    {
        await using var f = new SyntheticWindow();
        await using var c = f.Bind();
        var approval = new InputApproval();
        using var input = new WebInputSession(f, approval, f.Clock, enabled: true);
        Check(input.Attach(f.Owner), "input uses the same W4 owner");
        await Ready(f, c);
        Task<Guid?> Request(uint stamp) => input.RequestAsync(c, c.ApprovedPrompt!, stamp, new(WebInputMode.Left));
        Guid? operation = null;
        if (action)
        {
            await f.PublishAsync(1, 10);
            await c.AcknowledgeAsync(10, default);
            operation = await Request(10);
            Check(operation.HasValue, "request on previously committed frame");
        }

        var pending = Pending<uint?>();
        f.Send = pending.Task;
        f.Frames.Writer.TryWrite(f.Frame(2));
        await f.SlowSend.Task;
        f.MarkerWrittenAt = Stopwatch.GetTimestamp();
        try
        {
            await c.AcknowledgeAsync(11, default);
            if (operation is { } id)
            {
                Check(!await input.SendAsync(c, id, 1, 11, WebInputAction.Tap, .5, .5), "no action before commit");
                Check(await input.StopAsync(c), "release after failed action");
            }
            else Check(await Request(11) == null && approval.Count == 0, "no prompt before commit");
        }
        finally { pending.TrySetResult(11); }
        await f.ReadingAsync();
        Check(!f.Events.Contains("Down") && approval.Count == (action ? 1 : 0), "no deferred input or prompt");
        f.Send = null;
        await f.PublishAsync(3, 12);
        await c.AcknowledgeAsync(12, default);
        var fresh = await Request(12);
        await f.PublishAsync(4, 13);
        await c.AcknowledgeAsync(13, default);
        Check(fresh is { } next && await input.SendAsync(c, next, 1, 13, WebInputAction.Tap, .5, .5) &&
            f.Events.Count(e => e == "Down") == 1 && f.Events.Count(e => e == "Up") == 1,
            "new request and action on fresh committed frames");
    }
}

async Task InFlightCancellation()
{
    foreach (var step in new[] { "source", "offer", "accept" })
    {
        await using var f = new SyntheticWindow();
        var opening = Pending<bool>();
        var offering = Pending<string?>();
        if (step == "source") f.Open = opening.Task;
        if (step == "offer") f.Offer = offering.Task;
        if (step == "accept") f.Answer = opening.Task;
        await using var c = f.Bind();
        using var requestToken = new CancellationTokenSource();
        var request = c.RequestOfferAsync("visible", requestToken.Token);
        if (step == "accept")
        {
            Check(await request == "offer", "pending accept");
            _ = c.AcceptAnswerAsync("answer", requestToken.Token);
            await f.AnswerEntered.Task;
        }
        if (step == "source") Check(f.Pairing.Revoke(f.DeviceId), "revoke during native open");
        else if (step == "offer") requestToken.Cancel();
        else f.Disconnect.Cancel();
        Check(f.NativeStop.IsCancellationRequested && !c.Released.IsCompleted, "native cancellation - " + step);
        if (step != "offer") opening.SetException(new IOException());
        if (step == "offer") offering.SetException(new IOException());
        Check(await c.Released && f.Events.Count(e => e == "source") == 1, "native failure drain - " + step);
        Check(f.Events.Count(e => e == "sender") == (step == "source" ? 0 : 1), "sender ownership - " + step);
    }

    // Hold back the normal linked cancellation callback. Authoritative loss must be visible
    // to the W5 reader and a concurrently returning frame before that callback is allowed to run.
    await using var delayed = new SyntheticWindow();
    await using var stream = delayed.Bind();
    await Ready(delayed, stream);
    await delayed.PublishAsync(1, 1);
    await stream.AcknowledgeAsync(1, default);
    var entered = Signal();
    using var resume = new ManualResetEventSlim(false);
    using var registration = delayed.PeerLost.Token.Register(() => { entered.SetResult(); resume.Wait(TimeSpan.FromSeconds(3)); });
    var cancel = delayed.PeerLost.CancelAsync();
    await entered.Task;
    try
    {
        Check(!delayed.Owner.TryGetAcknowledgedFrame(delayed.Target, out _), "delayed loss invalidates evidence");
        delayed.Frames.Writer.TryWrite(delayed.Frame(2));
        Check(await stream.Released && !delayed.Events.Contains("send-2"), "no send before delayed callback");
    }
    finally { resume.Set(); }
    await cancel;
}

async Task StreamingStops()
{
    foreach (var failure in new[] { "timeout", "device", "window", "generation", "inspect", "source", "peer", "transport", "disconnect", "exit" })
    {
        await using var f = new SyntheticWindow();
        await using var c = f.Bind();
        await Ready(f, c);
        switch (failure)
        {
            case "timeout":
                f.Clock.Advance(14_999);
                Check(await c.HeartbeatAsync(default), "renew before timeout");
                f.Clock.Advance(14_999);
                await f.PublishAsync(1, 42);
                await c.AcknowledgeAsync(42, default);
                Check(!c.Stopped.IsCancellationRequested, "heartbeat renews contact");
                f.Clock.Advance(1); // An acknowledgement is not a heartbeat.
                break;
            case "device": Check(f.Pairing.Revoke(f.DeviceId), "revoke paired device"); break;
            case "window": f.NoWindow = true; Check(!await c.HeartbeatAsync(default), "window disappeared"); break;
            case "generation": f.Window = f.Window with { TargetGeneration = Guid.NewGuid() }; await c.AcknowledgeAsync(0, default); break;
            case "inspect": f.ThrowInspect = true; f.Frames.Writer.TryWrite(f.Frame(1)); break;
            case "source": f.SourceLost.Cancel(); break;
            case "peer": f.PeerLost.Cancel(); break;
            case "transport": f.Send = Task.FromException<uint?>(new IOException()); f.Frames.Writer.TryWrite(f.Frame(1)); break;
            case "disconnect": f.Disconnect.Cancel(); break;
            case "exit": await f.Owner.DisposeAsync(); break;
        }
        Check(await c.Released && c.Stopped.IsCancellationRequested && f.NativeStop.IsCancellationRequested, "closed - " + failure);
        Check(f.Events.TakeLast(3).SequenceEqual(["sender", "source", "released"]), "release order - " + failure);
        Check(!await c.HeartbeatAsync(default), "late heartbeat");
    }
}

async Task Frames()
{
    foreach (var bad in new[] { "raw", "idr", "extra-nal", "missing-sps", "dimensions", "sequence", "overflow", "future", "generation" })
    {
        await using var f = new SyntheticWindow();
        await using var c = f.Bind();
        await Ready(f, c);
        f.Frames.Writer.TryWrite(f.Frame(1) with { CapturedAt = f.Clock.GetTimestamp() - 1000 });
        await f.ReadingAsync();
        var unit = f.Frame(1);
        f.Frames.Writer.TryWrite(bad switch
        {
            "raw" => unit with { AnnexB = new byte[20] },
            "idr" => unit with { KeyFrame = false },
            "extra-nal" => unit with { AnnexB = unit.AnnexB.ToArray().Concat(new byte[] { 0, 0, 1, 0xff, 1 }).ToArray() },
            "missing-sps" => unit with { KeyFrame = false, AnnexB = new byte[] { 0, 0, 1, 0x41, 1 } },
            "dimensions" => unit with { Width = 321 },
            "sequence" => unit with { Sequence = 0 },
            "overflow" => unit with { Sequence = ulong.MaxValue },
            "future" => unit with { CapturedAt = unit.CapturedAt + 1 },
            _ => unit with { TargetGeneration = Guid.NewGuid() }
        });
        Check(await c.Released && !f.SendEntered.Task.IsCompleted, "drop before send - " + bad);
    }

    await using var blocked = new SyntheticWindow();
    var pending = Pending<uint?>();
    blocked.Send = pending.Task;
    await using var waiting = blocked.Bind();
    await Ready(blocked, waiting);
    blocked.Frames.Writer.TryWrite(blocked.Frame(1));
    await blocked.SendEntered.Task;
    await waiting.AcknowledgeAsync(57, default);
    Check(!blocked.Owner.TryGetAcknowledgedFrame(blocked.Target, out _), "submission is not delivery");
    blocked.Frames.Writer.TryWrite(blocked.Frame(2));
    blocked.Frames.Writer.TryWrite(blocked.Frame(3));
    var stop = blocked.Owner.StopAsync(blocked.Prompt!.ObservationId);
    pending.SetResult(57);
    Check(await stop && !blocked.Events.Contains("send-2") && !blocked.Events.Contains("send-3"), "discard buffered after stop");
    await waiting.AcknowledgeAsync(57, default);
    Check(!blocked.Owner.TryGetAcknowledgedFrame(blocked.Target, out _), "late send is not evidence");
}

async Task Drain()
{
    await using (var blocked = new SyntheticWindow())
    {
        await using var c = blocked.Bind();
        await Ready(blocked, c);
        await blocked.PublishAsync(1, 53);
        await c.AcknowledgeAsync(53, default);
        var id = blocked.Input.Request(blocked.Target, new(WebInputMode.Left))!.Value;
        Check(blocked.Input.Confirm(id, true) &&
            await blocked.Input.SendAsync(blocked.Target, new(id, 1, 1, WebInputAction.Begin)), "held pointer");
        var pending = Pending<uint?>();
        blocked.Send = pending.Task;
        blocked.Frames.Writer.TryWrite(blocked.Frame(2));
        await blocked.SlowSend.Task;
        var stopping = blocked.Owner.StopAsync(blocked.Prompt!.ObservationId);
        try
        {
            await blocked.InputReleased.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!stopping.IsCompleted && !blocked.Closing.Task.IsCompleted, "key-up does not wait for a slow native send");
        }
        finally { pending.TrySetResult(54); }
        Check(await stopping, "sender must still drain after key-up");
    }

    foreach (var failure in new[] { "none", "input", "sender", "source" })
    {
        await using var f = new SyntheticWindow();
        await using var c = f.Bind();
        await using var next = f.Bind(f.Pair("second"), Guid.NewGuid());
        await Ready(f, c);
        await f.PublishAsync(1, 321);
        Check(f.Input.Request(f.Target, new(WebInputMode.Key, 65)) == null, "no input before browser proof");
        await c.AcknowledgeAsync(321, default);
        var op = f.Input.Request(f.Target, new(WebInputMode.Key, 65, true));
        Check(op != null && f.Input.Confirm(op.Value, true), "separate local W5 approval");
        Check(await f.Input.SendAsync(f.Target, new(op!.Value, 1, 1, WebInputAction.Begin)), "simulated held key");
        f.InputUnknown = failure == "input";
        var drain = Pending<bool>();
        f.CloseSender = drain.Task;
        if (failure == "source") f.CloseSource = Task.FromException<bool>(new IOException());
        var id = f.Prompt!.ObservationId;
        var stops = Enumerable.Range(0, 8).Select(_ => Task.Run(() => f.Owner.StopAsync(id))).ToArray();
        var revoke = Task.Run(() => f.Pairing.Revoke(f.DeviceId));
        await f.Closing.Task;
        Check(!c.Released.IsCompleted && !f.Events.Contains("source"), "release sender first");
        Check(!f.Owner.TryGetAcknowledgedFrame(f.Target, out _), "stop revokes frame before release");
        Check(f.Events.TakeLast(f.InputUnknown ? 3 : 4).SequenceEqual(f.InputUnknown
            ? new[] { "Up", "ShiftUp", "sender" } : ["Up", "ShiftUp", "vacate", "sender"]), "release input before media");
        drain.SetResult(failure != "sender");
        await Task.WhenAll(stops);
        Check(await revoke, "concurrent device revoke");
        var success = failure == "none";
        Check(await c.Released == success && f.Owner.NeedsVerification == !success, "release outcome - " + failure);
        Check(success || stops.All(s => !s.Result), "no early success");
        Check(f.Events.Count(s => s == "Up") == 1 && f.Events.Count(s => s == "sender") == 1 &&
            f.Events.Count(s => s == "source") == 1, "exactly once");
        Check(f.Events.Last() == (success ? "released" : "uncertain"), "desktop status");
        Check((await next.RequestOfferAsync("visible", default) != null) == success, "reopen only on confirmed release");
    }
}

async Task Run()
{
    await Binding();
    await Approvals();
    await LateOpen();
    await Evidence();
    await DispatchEvidence();
    await InputDuringDispatch();
    await InFlightCancellation();
    await StreamingStops();
    await Frames();
    await Drain();
}

await Run().WaitAsync(TimeSpan.FromSeconds(20));
Console.WriteLine($"WebObservationSessionChecks {passed}/{passed}");

internal sealed class InputApproval : IWebInputApproval
{
    internal int Count { get; private set; }
    public Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped)
    {
        Count++;
        return Task.FromResult(!stopped.IsCancellationRequested);
    }
    public void Complete(Guid operation, bool released) { }
}
