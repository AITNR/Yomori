using Yomori.Lan;
using Yomori.Transport;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = timeout.Token;
int checks = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException(name);
    checks++;
}

async Task GatesAsync()
{
    foreach (var mode in new[] { "unavailable", "workspace", "epoch", "role", "pid", "build" })
    {
        await using var f = new Fixture(ct);
        try
        {
            await f.ConnectAsync(w => mode switch
            {
                "unavailable" => w with { Available = false },
                "workspace" => w with { Host = w.Host with { Workspace = Guid.NewGuid() } },
                "epoch" => w with { Host = w.Host with { Epoch = Guid.NewGuid() } },
                "role" => w with { Host = w.Host with { Role = WebObservationHostWire.Role } },
                "pid" => w with { Host = w.Host with { Pid = 0 } },
                _ => w with { Host = w.Host with { Build = "old" } }
            });
        }
        catch (InvalidDataException) { }
        Check(f.Pipe == null && f.Calls.IsEmpty, "handshake refusal " + mode);
    }
    foreach (var mode in new[] { "w4", "missing", "unverified", "wrong-epoch", "sealed", "lost" })
    {
        await using var f = new Fixture(ct);
        if (mode != "missing") await f.ConnectAsync(epoch: mode == "wrong-epoch" ? Guid.NewGuid() : null);
        if (mode == "sealed") f.Inputs.SealRegistration();
        if (mode == "lost") f.Pipe!.Dispose();
        await f.BindAsync(mode != "w4", mode != "unverified");
        Check(f.Observations.Available == (mode != "w4") && f.Owner?.Input == null, "W4 separate " + mode);
        Check(!f.Inputs.Available && !f.Local("input-enable").Accepted && f.Calls.IsEmpty &&
            f.Pipe?.Lost.IsCancellationRequested != false, "W5 fails closed " + mode);
    }
    await using var off = new Fixture(ct);
    await off.StartAsync(enable: false);
    await off.FrameAsync();
    Check(!off.Status.Enabled && await off.RequestAsync() == null && off.Calls.IsEmpty, "desktop switch defaults off");
    Check(off.Local("input-enable").Accepted, "independent opt-in");
    await off.FrameAsync(false);
    Check(await off.RequestAsync() == null && off.Calls.IsEmpty, "no unacknowledged frame");
    await off.FrameAsync();
    off.Clock.Advance(350);
    Check(await off.RequestAsync() == null && off.Calls.IsEmpty, "stale frame rejected before inspection");
}

async Task ReservationAsync()
{
    foreach (var mode in new[] { "process", "creation", "window", "session", "instance", "dimensions", "client", "proof" })
    {
        await using var f = new Fixture(ct);
        await f.StartAsync();
        f.Proof = mode switch
        {
            "process" => f.Proof with { Process = 77 },
            "creation" => f.Proof with { ProcessStarted = f.Proof.ProcessStarted + 1 },
            "window" => f.Proof with { Window = 404 },
            "session" => f.Proof with { Session = 23 },
            "instance" => f.Proof with { Instance = Guid.NewGuid() },
            "dimensions" => f.Proof with { Surface = f.Proof.Surface with { Width = 322 } },
            "client" => f.Proof with { Surface = f.Proof.Surface with { ClientWidth = 350 } },
            _ => f.Proof with { Proof = Guid.Empty }
        };
        await f.FrameAsync();
        Check(await f.RequestAsync().WaitAsync(ct) == null && f.Calls.ToArray() is [{ Action: "inspect" }] &&
            f.Status.Phase == LanInputPhase.Idle, "original window only " + mode);
    }
    await using var denied = new Fixture(ct);
    await denied.StartAsync();
    var occupied = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
    denied.Respond = call => call.Action == "occupy" ? occupied.Task : Task.FromResult(denied.Reply(call));
    await denied.FrameAsync();
    var request = denied.RequestAsync();
    await denied.WaitForAsync(() => denied.Calls.Count == 2);
    Check(!request.IsCompleted && denied.Status.Review == null && await denied.RequestAsync() == null,
        "no approval before Host reservation");
    occupied.SetResult(new(denied.Calls.Last().Id, false));
    Check(await request.WaitAsync(ct) == null && denied.Status.Review == null && denied.Calls.Count == 2,
        "refused reservation never vacates someone else");
}

async Task ReviewAsync()
{
    await using var f = new Fixture(ct);
    await f.StartAsync();
    await f.FrameAsync();
    var request = f.RequestAsync();
    await f.WaitForAsync(() => f.Status.Review != null);
    var review = f.Status.Review!;
    Check(review.DeviceId == f.DeviceId && review.ConnectionId == f.ConnectionId && review.Instance == f.Proof.Instance &&
        review.Binding == f.Proof.Binding && review.TargetGeneration == f.Window.TargetGeneration &&
        review.WindowTitle == f.Window.Title && review.ConfigVersion == f.Proof.ConfigVersion, "trusted review projection");
    Check(!f.Local("input-approve", review with { Binding = Guid.NewGuid() }).Accepted && !request.IsCompleted,
        "mutated review rejected");
    Check(f.Local("input-deny", review).Accepted && await request.WaitAsync(ct) == null, "desktop refusal");
    await f.WaitForAsync(() => f.Status.Phase == LanInputPhase.Idle);
    Check(f.Calls.Select(c => c.Action).SequenceEqual(["inspect", "occupy", "vacate"]), "no signal before approval");
    await f.FrameAsync();
    request = f.RequestAsync();
    await f.WaitForAsync(() => f.Status.Review != null);
    f.LostWindow.Cancel();
    Check(await request.WaitAsync(ct) == null && await f.Connection.Released.WaitAsync(ct) &&
        f.Calls.Count(c => c.Action == "vacate") == 2 && f.Calls.All(c => c.Signal == null), "loss during review");
}

async Task ReceiptsAsync()
{
    await using var f = new Fixture(ct);
    await f.StartAsync();
    var operation = await f.ApproveAsync();
    var up = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Respond = call => call.Signal?.Kind == InputHostSignal.Up ? up.Task : Task.FromResult(f.Reply(call));
    await f.FrameAsync();
    var action = f.SendAsync(operation, 1, WebInputAction.Tap);
    await f.WaitForAsync(() => f.Calls.Any(c => c.Action == "release"));
    Check(!action.IsCompleted && f.Status.Phase != LanInputPhase.Idle, "key-up receipt required");
    up.SetResult(f.Reply(f.Calls.Last()));
    Check(await action && f.Status.Phase == LanInputPhase.Idle, "completed only after release and vacate");
    var calls = f.Calls.ToArray();
    Check(calls.Select(c => c.Action).SequenceEqual(["inspect", "occupy", "approve", "submit", "submit", "release",
        "release", "vacate"]), "restricted wire flow");
    var source = new InputHostSource(f.DeviceId, f.ConnectionId, f.Options.Workspace, f.Options.Epoch,
        f.Window.Channel, f.Window.TargetGeneration);
    Check(calls.All(c => c.Source == source) && calls.Skip(1).All(c => c.Proof == f.Proof.Proof && c.Operation == operation),
        "one proof and one operation");
    Check(calls[1].Frame?.ObservationId == f.Connection.ObservationId && calls[1].Frame?.Sequence == 1 &&
        calls[3].Frame == calls[4].Frame && calls[3].Frame?.Sequence == 2 && calls.Skip(5).All(c => c.Frame == null),
        "consumed W4 frame, no frame on cleanup");
    Check(calls.Where(c => c.Signal != null).Select(c => c.Signal).SequenceEqual([
        new InputHostSignal(1, 0, 0, 0), new(2, 1, 0, 0), new(3, 4, 0, 0), new(4, 5, 0, 0)]),
        "modifier released last, one signal sequence");
}

async Task HeldAsync()
{
    await using var f = new Fixture(ct);
    await f.StartAsync();
    var operation = await f.ApproveAsync(new(WebInputMode.Left));
    await f.FrameAsync();
    Check(await f.SendAsync(operation, 1, WebInputAction.Begin, .5, .5) &&
        f.Calls.Last().Signal is { X: 160, Y: 120 }, "full frame physical pixels, no DPI multiplication");
    await f.FrameAsync();
    Check(await f.SendAsync(operation, 2, WebInputAction.Update, .5, .5) &&
        f.Calls.Last() is { Action: "pulse", Frame.Sequence: 3, Signal: null, Intent: null }, "stationary pulse");
    Check(!await f.SendAsync(operation, 3, WebInputAction.Update, .5, .5), "no replay");
    await f.FrameAsync();
    f.Clock.Advance(100);
    Check(f.Calls.Count(c => c.Action == "pulse") == 1, "W4 playback cannot renew a hold");
    f.Disconnected.Cancel();
    Check(await f.Connection.Released.WaitAsync(ct) && f.Events.TakeLast(5).SequenceEqual(
        ["release", "vacate", "media", "source", "watch"]), "shared lease released before W4 resources");
}

async Task RecoveryAsync()
{
    await using var f = new Fixture(ct);
    await f.StartAsync();
    var operation = await f.ApproveAsync(new(WebInputMode.Key, 65));
    f.Respond = call => Task.FromResult(call.Action == "release" ? new(call.Id, false) : f.Reply(call));
    await f.FrameAsync();
    Check(!await f.SendAsync(operation, 1, WebInputAction.Tap) && f.Input.Lease.NeedsVerification &&
        f.Status is { Phase: LanInputPhase.ReleaseUnknown, Enabled: false, CanVerify: true }, "unknown release freezes");
    Check(!f.Local("input-enable").Accepted && !f.Calls.Any(c => c.Action == "vacate"), "retain original occupancy");
    Check(f.Local("input-verify-release", f.Status.Review).Accepted, "authenticated local recovery bound");
    await f.WaitForAsync(() => f.Status.Phase == LanInputPhase.Idle);
    Check(!f.Input.Lease.NeedsVerification && !f.Status.Enabled && f.Calls.Count(c => c.Action == "release") == 1 &&
        f.Calls.TakeLast(2).Select(c => c.Action).SequenceEqual(["verify", "vacate"]) &&
        f.Calls.TakeLast(2).All(c => c.Operation == operation && c.Proof == f.Proof.Proof), "verify without repeating up");
}

async Task RacesAsync()
{
    foreach (var mode in new[] { "inspect", "occupy", "approve", "submit", "release", "vacate" })
    {
        await using var f = new Fixture(ct);
        await f.StartAsync();
        var delayed = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Respond = call => call.Action == mode ? delayed.Task : Task.FromResult(f.Reply(call));
        await f.FrameAsync();
        var request = f.RequestAsync(new(WebInputMode.Key, 65));
        if (mode is not ("inspect" or "occupy"))
        {
            await f.WaitForAsync(() => f.Status.Review != null);
            Check(f.Local("input-approve", f.Status.Review).Accepted, "review before delayed " + mode);
        }
        Task<bool>? result = null;
        if (mode is "submit" or "release" or "vacate")
        {
            var operation = await request.WaitAsync(ct) ?? throw new InvalidOperationException("approval");
            await f.FrameAsync();
            result = f.SendAsync(operation, 1, WebInputAction.Tap);
        }
        await f.WaitForAsync(() => f.Calls.Any(c => c.Action == mode));
        var pending = f.Calls.Last();
        var stop = f.Input.StopAsync(f.Connection);
        // Stop must take the local gate promptly while the peer withholds a receipt.
        Check(result == null ? !request.IsCompletedSuccessfully || request.Result == null : !result.IsCompleted,
            "wire send not success " + mode);
        delayed.SetResult(f.Reply(pending));
        if (result == null)
            Check(await request.WaitAsync(ct) == null && !f.Calls.Any(c => c.Signal != null), "no late grant " + mode);
        else if (mode == "submit")
            Check(!await result && f.Calls.Count(c => c.Action == "release") == 1 && !f.Calls.Any(c => c.Action == "vacate"),
                "unconfirmed press remains frozen");
        else Check(await result && f.Calls.Count(c => c.Action == "release") == 1, "same cleanup joined " + mode);
        Check(await stop.WaitAsync(ct) == (mode != "submit"), "stop result " + mode);
    }
}

async Task ObservationRecoveryAsync()
{
    foreach (var mode in new[] { "input-only", "media-also-unknown", "disposed" })
    {
        await using var f = new Fixture(ct);
        await f.StartAsync();
        var session = f.Owner!.Session;
        var op = await f.ApproveAsync(new(WebInputMode.Key, 65));
        await f.FrameAsync();
        Check(await f.SendAsync(op, 1, WebInputAction.Begin), "held before W4 stop " + mode);
        f.MediaUnknown = mode == "media-also-unknown";
        var verify = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Respond = call => call.Action == "verify" ? verify.Task :
            Task.FromResult(call.Action == "release" ? new(call.Id, false) : f.Reply(call));
        f.Connection.Stop();
        Check(!await f.Connection.Released.WaitAsync(ct) && session.NeedsVerification &&
            f.ObservationStatus is { Enabled: false, Phase: LanObservationPhase.ReleaseUnknown } &&
            f.Status is { Phase: LanInputPhase.ReleaseUnknown, CanVerify: true } && f.BindConnection(Guid.NewGuid()) == null,
            "both frozen until verified " + mode);
        var original = f.Status.Review!;
        Check(f.Local("input-verify-release", original).Accepted, "start local verification " + mode);
        await f.WaitForAsync(() => f.Calls.Last().Action == "verify");
        if (mode == "disposed") await session.DisposeAsync();
        Check(session.NeedsVerification && f.BindConnection(Guid.NewGuid()) == null, "pending verification " + mode);
        verify.SetResult(f.Reply(f.Calls.Last()));
        await f.WaitForAsync(() => f.Status.Phase == LanInputPhase.Idle);
        Check(!f.Input.Lease.NeedsVerification && !f.Status.Enabled && !await f.Connection.Released &&
            f.Events.Count(e => e == "media") == 1 && f.Events.Count(e => e == "source") == 1 &&
            f.Events.Count(e => e == "watch") == 1 && f.Calls.Count(c => c.Action == "release") == 1,
            "verification never changes original result or repeats release " + mode);
        if (mode != "input-only")
        {
            Check(session.NeedsVerification && f.BindConnection(Guid.NewGuid()) == null &&
                f.ObservationStatus.Phase == LanObservationPhase.ReleaseUnknown, "W4 must stay blocked " + mode);
            continue;
        }
        Check(!session.NeedsVerification && f.ObservationStatus is { Enabled: false, Phase: LanObservationPhase.Idle },
            "verified input alone unfreezes W4, without enabling it");
        await f.OpenObservationAsync();
        var replacement = await f.ApproveAsync(new(WebInputMode.Key, 66));
        await f.FrameAsync();
        Check(replacement != op && await f.SendAsync(replacement, 1, WebInputAction.Begin), "new independent operation");
        f.Connection.Stop();
        Check(!await f.Connection.Released.WaitAsync(ct) && session.NeedsVerification &&
            f.Status.Review?.ConnectionId == f.ConnectionId, "new connection independently frozen");
        Check(!f.Local("input-verify-release", original).Accepted && !await f.Input.VerifyReleasedLocallyAsync(op, ct) &&
            session.NeedsVerification && f.Input.Lease.NeedsVerification && f.BindConnection(Guid.NewGuid()) == null &&
            f.Calls.Count(c => c.Action == "verify") == 1, "stale local review and operation cannot recover a later owner");
    }
}

async Task HostLossAsync()
{
    foreach (var mode in new[] { "disconnect", "unrelated", "extra", "refused" })
    {
        await using var f = new Fixture(ct);
        await f.StartAsync();
        await f.FrameAsync();
        var request = f.RequestAsync();
        await f.WaitForAsync(() => f.Status.Review != null);
        if (mode == "disconnect") f.DisconnectHost();
        else
        {
            f.Respond = call => Task.FromResult(call.Action != "approve" ? f.Reply(call) : mode switch
            {
                "unrelated" => new InputHostReply(Guid.NewGuid(), true),
                "extra" => new InputHostReply(call.Id, true, f.Proof),
                _ => new InputHostReply(call.Id, false)
            });
            Check(f.Local("input-approve", f.Status.Review).Accepted, "desktop decision " + mode);
        }
        Check(await request.WaitAsync(ct) == null && !f.Calls.Any(c => c.Signal != null), "no Host permission " + mode);
        if (mode != "refused")
        {
            await f.WaitForAsync(() => !f.Inputs.Available);
            Check(f.Pipe!.Lost.IsCancellationRequested && !f.Local("input-enable").Accepted &&
                f.Observations.Available, "lost W5 cannot reconnect " + mode);
        }
        else Check(f.Calls.Last().Action == "vacate", "approval rejected, release occupancy");
    }
}

async Task FrameAndGeometryAsync()
{
    await using var f = new Fixture(ct);
    await f.StartAsync();
    await f.FrameAsync();
    var request = f.RequestAsync();
    await f.WaitForAsync(() => f.Status.Review != null);
    f.Clock.Advance(360);
    await f.FrameAsync();
    Check(f.Local("input-approve", f.Status.Review).Accepted && await request.WaitAsync(ct) != null &&
        f.Calls.Last() is { Action: "approve", Frame.Sequence: 2 }, "review uses fresh W4 evidence");
    var op = f.Calls.Last().Operation;
    var shift = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Respond = call => call.Signal?.Kind == InputHostSignal.ShiftDown ? shift.Task : Task.FromResult(f.Reply(call));
    await f.FrameAsync();
    var action = f.SendAsync(op, 1, WebInputAction.Tap);
    await f.WaitForAsync(() => f.Calls.Last().Action == "submit");
    var original = f.Calls.Last();
    await f.FrameAsync();
    shift.SetResult(f.Reply(original));
    Check(await action && f.Calls.Where(c => c.Action == "submit").Select(c => c.Frame!.Sequence).SequenceEqual([3L, 3L]),
        "new acknowledgement cannot replace the chord's frame");
    op = await f.ApproveAsync(new(WebInputMode.Left));
    await f.FrameAsync();
    Check(!await f.SendAsync(op, 1, WebInputAction.Tap, .5, 0) &&
        !f.Calls.Any(c => c.Operation == op && c.Signal != null), "no title bar dispatch or bogus release");
    Check(!f.Input.Lease.NeedsVerification && f.Status is { Enabled: true, Phase: LanInputPhase.Idle } &&
        f.Calls.Last() is { Action: "vacate" } clear && clear.Operation == op, "rejected before press, no freeze");

    var hold = await f.ApproveAsync(new(WebInputMode.Right));
    await f.FrameAsync();
    Check(await f.SendAsync(hold, 1, WebInputAction.Begin, .5, .5), "client area drag");
    await f.FrameAsync();
    Check(await f.SendAsync(hold, 2, WebInputAction.Update, .25, .25), "move within client");
    await f.FrameAsync();
    Check(!await f.SendAsync(hold, 3, WebInputAction.Update, .5, 0) &&
        f.Calls.Where(c => c.Operation == hold && c.Signal != null).Select(c => c.Signal).SequenceEqual([
            new InputHostSignal(1, InputHostSignal.Down, 160, 120), new(2, InputHostSignal.Move, 80, 60),
            new(3, InputHostSignal.Up, 80, 60)]), "invalid drag update releases at last successful client point");
    Check(!f.Input.Lease.NeedsVerification && f.Status is { Enabled: true, Phase: LanInputPhase.Idle } &&
        f.Calls.Last().Action == "vacate", "confirmed release ends rejected drag cleanly");
    var uncertain = await f.ApproveAsync(new(WebInputMode.Left));
    f.Respond = call => Task.FromResult(call.Action == "submit" ? new(call.Id, false) : f.Reply(call));
    await f.FrameAsync();
    Check(!await f.SendAsync(uncertain, 1, WebInputAction.Tap, .5, .5) && f.Input.Lease.NeedsVerification &&
        f.Status.Phase == LanInputPhase.ReleaseUnknown && f.Calls.Last().Action == "release",
        "real delivery uncertainty still freezes after a valid point");
}

await GatesAsync();
await ReservationAsync();
await ReviewAsync();
await ReceiptsAsync();
await HeldAsync();
await RecoveryAsync();
await ObservationRecoveryAsync();
await RacesAsync();
await HostLossAsync();
await FrameAndGeometryAsync();
Console.WriteLine($"PASS WebInputCompositionChecks ({checks} checks)");
