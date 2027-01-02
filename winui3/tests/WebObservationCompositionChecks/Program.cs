using Yomori.Lan;
using Yomori.Web;
using Yomori.WebBridge;
using Yomori.WebCapture;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = deadline.Token;
int count = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException(name);
    count++;
}

async Task Offer(SyntheticObservation f, WebObservationSession.Connection c)
{
    var request = c.RequestOfferAsync(f.Window.Channel, ct);
    Check(!request.IsCompleted && f.Capture == null && f.MediaId == Guid.Empty, "no media before approval");
    Check(f.Status is { Enabled: true, Phase: LanObservationPhase.Pending, Review: { } review } &&
        review.ConnectionId == f.ConnectionId && review.TargetGeneration == f.Window.TargetGeneration,
        "review tied to original connection and generation");
    Check(f.Decide("observation-approve"), "single desktop approval");
    Check(await request.WaitAsync(ct) == "test-offer" && f.MediaId == c.ObservationId, "media identity");
    var w = f.Window;
    Check(f.Capture == new DedicatedWindowCaptureRequest(w.Workspace, w.Epoch, w.GraphicsInstance,
        w.Channel, w.Title, w.Hwnd, w.ProcessId, w.SessionId, w.ProcessCreatedUtcTicks, w.TargetGeneration,
        w.Width, w.Height, true, w.Invalidated), "full target projection");
}

async Task Ready(SyntheticObservation f, WebObservationSession.Connection c)
{
    await Offer(f, c);
    f.Time.Advance();
    Check(await c.AcceptAnswerAsync("test-answer", ct), "selected peer");
    await f.Reads.Reader.ReadAsync(ct);
}

async Task Startup()
{
    string[] normal = ["--workspace", "fixture"];
    string[] hint = [.. normal, ObservationComposition.StartupHint];
    string[] repeated = [.. hint, ObservationComposition.StartupHint];
    Check(!ObservationStartup.TakeHint(ref normal) && normal.Length == 2, "legacy arguments unchanged");
    Check(ObservationStartup.TakeHint(ref hint) && hint.SequenceEqual(normal), "strip exactly one final hint");
    Check(!ObservationStartup.TakeHint(ref repeated) && repeated.Length == 4, "duplicate rejected by strict parser");
    await using var f = new SyntheticObservation(ct);
    Check(await ObservationStartup.ConnectAsync(false, f.Options, Environment.ProcessId) == null, "no hint");
    Check(await ObservationStartup.ConnectAsync(true, f.Options, Environment.ProcessId) == null, "wrong process and hint only");
    Check(ObservationComponents.ForTargetSession(null) == null, "no implicit capture provider");
    foreach (var mode in new[] { "host", "frames", "component", "media", "unverified" })
    {
        await using var missing = new SyntheticObservation(ct);
        var components = mode switch
        {
            "component" => null,
            "frames" => missing.Components with { Frames = null! },
            "media" => missing.Components with { Media = null! },
            _ => missing.Components
        };
        await using var owner = await ObservationComposition.BindAsync(missing.Pairing, missing.Options,
            missing.Approval, missing, components, mode != "host", mode != "unverified", missing.Time);
        Check(owner == null && missing.Disposals == 1 && !missing.Approval.Available &&
            !missing.Approval.Handle(new("observation-enable")).Accepted, "closed gate " + mode);
        Check(missing.Pairing.Authorize(missing.Cookie) != null && missing.Probes == 0, "pairing independent " + mode);
    }
    await f.InitializeAsync(enable: false);
    await using var c = f.Bind();
    Check(f.Approval.Available && !f.Status.Enabled && await c.RequestOfferAsync(f.Window.Channel, ct) == null,
        "availability does not switch on observation");
    Check(await c.Released && f.Capture == null && f.MediaId == Guid.Empty, "disabled never opens");
}

async Task RejectAndRelease()
{
    foreach (var mode in new[] { "missing", "epoch", "workspace", "hd", "axis", "denied", "encoder", "pair" })
    {
        await using var f = new SyntheticObservation(ct);
        f.MissingWindow = mode == "missing";
        f.Window = mode switch
        {
            "epoch" => f.Window with { Epoch = Guid.NewGuid() },
            "workspace" => f.Window with { Workspace = Guid.NewGuid() },
            "hd" => f.Window with { Width = 1920, Height = 1080 },
            "axis" => f.Window with { Width = 2720, Height = 64 },
            _ => f.Window
        };
        await f.InitializeAsync();
        await using var c = f.Bind();
        if (mode == "pair")
        {
            f.RejectPair = true;
            await Offer(f, c);
            Check(!await c.AcceptAnswerAsync("test-answer", ct), "unconfirmed pair");
        }
        else
        {
            var pending = c.RequestOfferAsync(f.Window.Channel, ct);
            if (mode == "denied") Check(f.Decide("observation-deny"), "denial");
            if (mode == "encoder")
            {
                f.FailEncoder = true;
                Check(f.Decide("observation-approve"), "approve before failed encoder");
            }
            Check(await pending.WaitAsync(ct) == null, "no offer " + mode);
        }
        Check(await c.Released.WaitAsync(ct) && f.Sent.Count == 0 && f.Status.Phase == LanObservationPhase.Idle,
            "no transmission " + mode);
        if (mode == "encoder") Check(f.Events.SequenceEqual(["textures", "watch"]), "failed encoder drained once");
        else if (mode != "pair") Check(f.Capture == null, "no unauthorized source " + mode);
    }
}

async Task Receipts()
{
    await using var f = new SyntheticObservation(ct);
    await f.InitializeAsync();
    await using var c = f.Bind();
    await Ready(f, c);
    var owner = f.Owner.Session;
    var target = f.Target;
    Check(await f.PublishAsync(stamp: new(f.CaptureClock.OriginTicks, 0, f.Time.TimestampFrequency)) == 0,
        "pre-answer IDR dropped");
    Check(await f.PublishAsync() == 0, "P picture cannot start video");
    Check(await f.PublishAsync(idr: true) == 1 && f.Sent.Single() == (160_000L, true), "first fresh IDR and original us");
    Check(!owner.TryConsumeAcknowledgedFrame(target, uint.MaxValue, out _), "send alone is not an acknowledgement");
    await c.AcknowledgeAsync(uint.MaxValue, ct);
    Check(!owner.TryConsumeAcknowledgedFrame(target, 3, out _), "sequence is not a browser frame reference");
    Check(!owner.TryConsumeAcknowledgedFrame(target with { ConnectionId = Guid.NewGuid() }, uint.MaxValue, out _), "cross connection");
    Check(!owner.TryConsumeAcknowledgedFrame(target with { TargetGeneration = Guid.NewGuid() }, uint.MaxValue, out _), "cross generation");
    Check(await f.PublishAsync() == 2 && !f.Sent.Last().Idr, "P picture after fresh IDR");
    await c.AcknowledgeAsync(0, ct);
    Check(!owner.TryConsumeAcknowledgedFrame(target, uint.MaxValue, out _), "older acknowledgement retired");
    Check(owner.TryConsumeAcknowledgedFrame(target, 0, out var frame) && frame?.Sequence == 4 &&
        frame.CapturedAt == f.Time.GetTimestamp() && frame.ObservationId == c.ObservationId, "zero after wrap and original ticks");
    await c.AcknowledgeAsync(0, ct);
    Check(!owner.TryConsumeAcknowledgedFrame(target, 0, out _), "replayed receipt cannot rearm");
    await f.PublishAsync();
    await c.AcknowledgeAsync(1, ct);
    f.Time.Advance(1_000_000);
    Check(!owner.TryConsumeAcknowledgedFrame(target, 1, out _), "expired at one second");
    await f.PublishAsync(idr: true);
    await c.AcknowledgeAsync(2, ct);
    var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        owner.TryConsumeAcknowledgedFrame(target, 2, out _), ct)));
    Check(attempts.Count(ok => ok) == 1, "atomic receipt consumption");
    await f.PublishAsync();
    await c.AcknowledgeAsync(3, ct);
    Check(f.Pairing.Revoke(f.Device) && !owner.TryConsumeAcknowledgedFrame(target, 3, out _), "revocation wins");
    Check(await c.Released.WaitAsync(ct) && f.Events.SequenceEqual(["media", "encoder", "textures", "watch"]), "release order");
}

async Task Invalidation()
{
    foreach (var mode in new[] { "graphics", "reselect", "hwnd", "creation", "lost", "stop", "network", "uncertain",
        "frequency", "relative", "receipt" })
    {
        await using var f = new SyntheticObservation(ct);
        await f.InitializeAsync();
        await using var c = f.Bind();
        await Ready(f, c);
        var sample = f.CaptureClock.Sample();
        switch (mode)
        {
            case "graphics": f.Window = f.Window with { GraphicsInstance = Guid.NewGuid() }; break;
            case "reselect": f.Window = f.Window with { TargetGeneration = Guid.NewGuid() }; break;
            case "hwnd": f.Window = f.Window with { Hwnd = f.Window.Hwnd + 1 }; break;
            case "creation": f.Window = f.Window with { ProcessCreatedUtcTicks = f.Window.ProcessCreatedUtcTicks + 1 }; break;
            case "lost": f.WindowLost.Cancel(); break;
            case "stop": Check(f.Decide("observation-stop"), "desktop stop"); break;
            case "network": f.SenderLost.Cancel(); break;
            case "uncertain": f.FailRelease = true; f.Disconnected.Cancel(); break;
            case "frequency": sample = sample with { Frequency = sample.Frequency + 1 }; break;
            case "relative": sample = sample with { Microseconds = sample.Microseconds + 1 }; break;
            case "receipt": f.SuppressReceipt = true; break;
        }
        f.Samples.Writer.TryWrite(sample);
        Check(await c.Released.WaitAsync(ct) == (mode != "uncertain"), "release result " + mode);
        Check(f.Sent.Count == (mode == "receipt" ? 1 : 0) && f.Releases == 1 && !f.Owner.Session.TryGetAcknowledgedFrame(f.Target, out _),
            "no stale delivery or evidence " + mode);
        if (mode == "uncertain") Check(f.Owner.Session.NeedsVerification && f.Status.Phase == LanObservationPhase.ReleaseUnknown &&
            f.Owner.Session.Bind(f.Cookie, Guid.NewGuid(), SyntheticObservation.Peer, ct) == null, "unknown release blocks reuse");
    }
}

await Startup();
await RejectAndRelease();
await Receipts();
await Invalidation();
await LifecycleChecks.RunAsync(ct, Check);
Console.WriteLine($"PASS WebObservationCompositionChecks ({count} checks)");
