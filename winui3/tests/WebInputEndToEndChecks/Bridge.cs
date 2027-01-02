using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

internal static partial class Checks
{
    private static async Task BridgeAsync(Run run, int parent, CancellationToken ct)
    {
        using var host = Connect(run.Control("host"));
        await host.ConnectAsync(ct);
        Check(LocalPipe.Verify(host, Path.Combine(Server, "Yomori.Host.exe")) == parent, "original Host");
        var scene = await LocalPipe.ReadAsync<Scene>(host, ct);
        var clock = new Clock();
        using var pairing = new PairingSessionStore(run.Workspace, clock);
        var paired = pairing.Exchange(pairing.IssueCode().Code!, "fixture-device")!;
        var device = pairing.State().Devices.Single().DeviceId;
        Check(pairing.Authorize(paired.Token) == null && pairing.Approve(device, [ChannelId]), "pair device and grant one channel");
        var observations = new LanObservationApproval(run.Options, pairing, clock);
        var inputs = new LanInputApproval(run.Options, pairing, clock);
        var pipe = await InputHostPipe.ConnectAsync(run.Workspace, run.Epoch, Server, ct) ?? throw new InvalidDataException();
        var media = new Media(run, scene.Window);
        await using var owner = await ObservationComposition.BindAsync(pairing, run.Options, observations, media,
            media.Components, true, true, clock, inputs, pipe, inputVerified: true) ?? throw new InvalidDataException();
        Check(owner.Input != null && inputs.SealRegistration() && observations.Handle(new("observation-enable")).Accepted &&
            inputs.Handle(new("input-enable")).Accepted, "separate observation and input registrations");
        LanObservationStatus Observation() => observations.Handle(new("observation-status")).Status;
        LanInputStatus Input() => inputs.Handle(new("input-status")).Status;
        async Task ProbeAsync(Step step, FrameReview? review = null, FrameHeader? frame = null)
        {
            await LocalPipe.WriteAsync(host, new Probe(step, review, frame), ct);
            Check(await LocalPipe.ReadAsync<Step>(host, ct) == step, "Host checkpoint " + step.Name);
        }

        using var control = LocalPipe.ListenForMediumClient(run.Control("web"));
        using var web = WebLauncher.Start(run.Start(WebImage, "--web"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = owner.RunAsync(web, stop.Token);
        try
        {
            await AcceptAsync(control, web, ct);
            LocalPipe.VerifyWebClient(control, web, WebImage);
            await ObservationWire.WriteAsync(control, new Session(paired.Token), ct);
            LanObservationReview? original = null;
            while (true)
            {
                var step = await ObservationWire.ReadAsync<Step>(control, ct);
                switch (step.Name)
                {
                    case "observe":
                        await UntilAsync(() => Observation().Phase == LanObservationPhase.Pending, ct);
                        original = Observation().Review!;
                        Check(media.Opened == 0 && original.DeviceId == device && original.Channel == ChannelId &&
                            original.TargetGeneration == scene.Window.TargetGeneration && original.ConnectionId != Guid.Empty &&
                            observations.Handle(new("observation-approve", Observation: original)).Accepted, "approve original W4");
                        await ProbeAsync(step, new(original.ReviewId, device, original.ConnectionId, original.ExpiresAt));
                        break;
                    case "frame":
                        clock.Advance(step.Advance);
                        var (frame, stamp) = await media.PublishAsync(ct);
                        step = step with { Stamp = stamp };
                        await ProbeAsync(step, frame: frame);
                        break;
                    case "approve": case "deny":
                        await UntilAsync(() => Input().Phase == LanInputPhase.Pending, ct);
                        var review = Input().Review!;
                        Check(review.DeviceId == device && review.ConnectionId == original!.ConnectionId &&
                            review.TargetGeneration == original.TargetGeneration && review.ReviewId != original.ReviewId &&
                            review.Channel == ChannelId && review.Instance == scene.Window.GraphicsInstance &&
                            review.Binding == scene.Binding && review.WindowTitle == scene.Window.Title &&
                            !inputs.Handle(new("input-approve", Input: review with { ReviewId = original.ReviewId })).Accepted,
                            "W5 requires its own review of the same device, connection and selection");
                        await ProbeAsync(step);
                        Check(inputs.Handle(new("input-" + step.Name, Input: review)).Accepted, "desktop " + step.Name);
                        break;
                    case "idle": case "click": case "replay": case "drag":
                        await UntilAsync(() => Input().Phase == LanInputPhase.Idle, ct);
                        Check(!owner.Input!.Lease.NeedsVerification && Observation().Phase == LanObservationPhase.Approved,
                            "W4 stays open after clean W5 release");
                        await ProbeAsync(step);
                        break;
                    case "approved": case "hold": case "pulse": case "chord":
                        Check(Input().Phase == LanInputPhase.Approved, "W5 still approved");
                        await ProbeAsync(step);
                        break;
                    case "reject": await ProbeAsync(step); break;
                    case "revoke":
                        Check(pairing.Revoke(device) && pairing.Authorize(paired.Token) == null, "pairing revoked");
                        break;
                    case "frozen":
                        var frozen = Input();
                        Check(frozen is { Phase: LanInputPhase.ReleaseUnknown, Enabled: false, CanVerify: true } &&
                            owner.Input!.Lease.NeedsVerification && !inputs.Handle(new("input-enable")).Accepted,
                            "release unknown blocks re-enabling");
                        Check(inputs.Handle(new("input-verify-release", Input: frozen.Review)).Accepted,
                            "request verification without retrying release");
                        await UntilAsync(() => Input().Phase == LanInputPhase.ReleaseUnknown, ct);
                        break;
                    case "done":
                        bool unknown = run.Scenario == "unknown";
                        Check(step.WebChecks > 0, "Web checkpoints complete");
                        Console.WriteLine($"Web: {step.WebChecks} checks before teardown");
                        await UntilAsync(() => media.Released == 3 && owner.Session.NeedsVerification == unknown &&
                            Observation().Phase == (unknown ? LanObservationPhase.ReleaseUnknown : LanObservationPhase.Idle) &&
                            Input().Phase == (unknown ? LanInputPhase.ReleaseUnknown : LanInputPhase.Idle), ct);
                        Check(media.Opened == 1 && owner.Input!.Lease.NeedsVerification == unknown, "final W4 and W5 disposition");
                        await ProbeAsync(step);
                        break;
                    default: throw new InvalidDataException();
                }
                await ObservationWire.WriteAsync(control, step, ct);
                if (step.Name == "done") break;
            }
            await web.WaitForExitAsync(ct);
            Check(web.ExitCode == 0, "Web completed");
        }
        finally
        {
            await stop.CancelAsync();
            await running.WaitAsync(Timeout);
        }
    }
}
