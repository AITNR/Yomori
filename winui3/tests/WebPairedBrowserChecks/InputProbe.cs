using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebCapture;

// Private fixture protocol on the inherited Host streams. Only the production
// Web -> Bridge -> Lan -> Host -> selector pipes can deliver a gesture.
internal sealed class InputProbe(Process child, Guid binding)
{
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private LanObservationReview? _observation;
    private WebObservationFrame? _request;
    private long _approvedAt;
    private Guid _operation;
    private sealed record Counts(string Step, long DownAt, long UpAt, int Downs, int Ups);
    private Counts? _released;
    private long _actionCapturedAt, _revokedAt;
    private bool _quiet;
    internal bool Done => _quiet;

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    // An opaque per-run correlation tag. No device ID, address, cookie or raw review is logged.
    private static string BindingTag(WebObservationTarget target, Guid instance, Guid display) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { target, instance, display })))[..16];

    private async Task<Counts> ProbeAsync(string step, CancellationToken ct, object? review = null,
        object? header = null, Guid operation = default)
    {
        await _exchange.WaitAsync(ct);
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { step, review, header, operation }));
            var response = JsonSerializer.Deserialize<Counts>(await child.StandardOutput.ReadLineAsync(ct)
                ?? throw new EndOfStreamException()) ?? throw new InvalidDataException();
            Check(response.Step == step);
            return response;
        }
        finally { _exchange.Release(); }
    }

    internal async Task BindAsync(LanObservationReview review, CancellationToken ct)
    {
        Check(_observation == null && binding != Guid.Empty);
        _observation = review;
        await ProbeAsync("bind", ct, review: new { review.ReviewId, review.DeviceId, review.ConnectionId, review.ExpiresAt });
    }

    internal Task PublishAsync(EncodedVideoFrame frame, CancellationToken ct) => ProbeAsync("publish", ct,
        header: new { Generation = frame.TargetGeneration, Sequence = frame.FrameSequence, Ticks = frame.CaptureTimestampTicks,
            Frequency = frame.CaptureTimestampFrequency, frame.Width, frame.Height, frame.KeyFrame, frame.AnnexB.Length });

    private static async Task<LanInputStatus> InputAsync(Stream desktop, CancellationToken ct,
        string action = "status", LanInputReview? review = null, bool accepted = true)
    {
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("input-" + action, Input: review), ct);
        var reply = await LocalPipe.ReadAsync<LanControlPipe.InputResponse>(desktop, ct);
        Check(reply.Accepted == accepted);
        return reply.Status;
    }

    internal async Task EnableAsync(Stream desktop, CancellationToken ct)
    {
        Check(await InputAsync(desktop, ct) is { Enabled: false, Phase: LanInputPhase.Idle });
        Check(await InputAsync(desktop, ct, "enable") is { Enabled: true, Phase: LanInputPhase.Idle });
        await ProbeAsync("idle", ct);
    }

    private static WebObservationFrame Current(ObservationComposition owner, SyntheticHost host,
        WebObservationTarget target, JsonElement msg)
    {
        var stamp = msg.GetProperty("stamp").GetUInt32();
        if (!host.Receipts.TryGetValue(stamp, out var sent) ||
            !owner.Session.TryGetAcknowledgedFrame(target, out var frame) || frame == null ||
            frame.Target != target || frame.Sequence != sent.Sequence || frame.Revoked.IsCancellationRequested ||
            !owner.Input!.Lease.Fresh(frame)) throw new InvalidDataException();
        return frame;
    }

    internal async Task<object> InspectAsync(string action, JsonElement msg, Stream desktop, ObservationComposition owner,
        SyntheticHost host, WebObservationTarget target, CancellationToken ct)
    {
        var w4 = _observation ?? throw new InvalidDataException();
        switch (action)
        {
            case "inputApprove" when _request == null:
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(2));
                LanInputStatus status;
                while ((status = await InputAsync(desktop, limit.Token)).Phase == LanInputPhase.Idle)
                    await Task.Delay(3, limit.Token);
                if (status is not { Enabled: true, Phase: LanInputPhase.Pending, Review: { } review })
                    throw new InvalidDataException();
                Check(review.DeviceId == w4.DeviceId && review.DeviceName == w4.DeviceName && review.Channel == w4.Channel &&
                    review.ConnectionId == w4.ConnectionId && review.Workspace == w4.Workspace && review.Epoch == w4.Epoch &&
                    review.TargetGeneration == w4.TargetGeneration && review.WindowTitle == w4.WindowTitle &&
                    review.Instance == host.Window.GraphicsInstance && review.Binding == binding && review.ConfigVersion == "version" &&
                    review.ReviewId != Guid.Empty && review.ReviewId != w4.ReviewId && review.Gesture.StartsWith("鼠标左键", StringComparison.Ordinal));
                Check((await InputAsync(desktop, ct, "approve", review with { ReviewId = w4.ReviewId }, false)).Phase == LanInputPhase.Pending);
                var pending = await ProbeAsync("pending", ct);
                Check(pending is { Downs: 0, Ups: 0 });
                var frame = Current(owner, host, target, msg);
                _request = frame;
                Check((await InputAsync(desktop, ct, "approve", review)).Phase == LanInputPhase.Approved);
                _approvedAt = Stopwatch.GetTimestamp();
                Check((await InputAsync(desktop, ct, "approve", review, false)).Phase == LanInputPhase.Approved);
                var age = Stopwatch.GetElapsedTime(frame.CapturedAt, _approvedAt).TotalMilliseconds;
                Check(age is >= 0 and < 350);
                var observationBinding = BindingTag(frame.Target, host.Window.GraphicsInstance, binding);
                var inputBinding = BindingTag(new(review.DeviceId, review.ConnectionId, review.Workspace, review.Epoch,
                    review.Channel, review.TargetGeneration), review.Instance, review.Binding);
                Check(observationBinding == inputBinding);
                return new { requestSequence = frame.Sequence, captureToApprovalMs = age, observationBinding, inputBinding,
                    preApprovalDeliveries = pending.Downs + pending.Ups, distinctReview = true, duplicateApprovalRejected = true };
            }
            case "inputArmed" when _request != null && _operation == Guid.Empty:
                _operation = msg.GetProperty("operation").GetGuid();
                var armed = await ProbeAsync("armed", ct, operation: _operation);
                Check(_operation != Guid.Empty && armed is { Downs: 0, Ups: 0 });
                return new { armedDeliveries = armed.Downs + armed.Ups };
            case "inputHeld" when _request != null && _operation != Guid.Empty && _actionCapturedAt == 0:
            {
                Check(_operation == msg.GetProperty("operation").GetGuid());
                var frame = Current(owner, host, target, msg);
                Check(frame.Sequence > _request.Sequence && frame.CapturedAt > _approvedAt &&
                    frame.ObservationId == _request.ObservationId && frame.Revoked == _request.Revoked);
                var held = await ProbeAsync("held", ct);
                Check(held is { Downs: 1, Ups: 0 });
                var age = Stopwatch.GetElapsedTime(frame.CapturedAt, held.DownAt).TotalMilliseconds;
                Check(age is >= 0 and < 350 && (await InputAsync(desktop, ct)).Phase == LanInputPhase.Approved);
                _actionCapturedAt = frame.CapturedAt;
                return new { actionSequence = frame.Sequence, captureToDownMs = age, virtualDown = held.Downs, clientX = 632, clientY = 329 };
            }
            case "inputQuiet" when _released != null && !_quiet:
                Check(_request!.Revoked.IsCancellationRequested && !owner.Session.TryGetAcknowledgedFrame(target, out _));
                var quiet = await ProbeAsync("quiet", ct);
                Check(quiet == (_released with { Step = "quiet" }));
                _quiet = true;
                return new { virtualUp = quiet.Ups, revokeToUpMs = Stopwatch.GetElapsedTime(_revokedAt, quiet.UpAt).TotalMilliseconds,
                    replayed = quiet.Downs + quiet.Ups - _released.Downs - _released.Ups };
            default: throw new InvalidDataException();
        }
    }

    internal async Task ReleasedAsync(Stream desktop, ObservationComposition owner, long revokeAt, CancellationToken ct)
    {
        Check(_actionCapturedAt > 0 && _released == null && _request!.Revoked.IsCancellationRequested &&
            !owner.Input!.Lease.NeedsVerification && (await InputAsync(desktop, ct)).Phase == LanInputPhase.Idle);
        _revokedAt = revokeAt;
        _released = await ProbeAsync("released", ct);
        // A prior watchdog timeout must never masquerade as successful revocation.
        Check(_released is { Downs: 1, Ups: 1 } && _released.DownAt < revokeAt && _released.UpAt >= revokeAt &&
            Stopwatch.GetElapsedTime(_actionCapturedAt, _released.UpAt) < TimeSpan.FromMilliseconds(350));
    }
}
