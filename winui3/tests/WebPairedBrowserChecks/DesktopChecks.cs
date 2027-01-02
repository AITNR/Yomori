using System.Diagnostics;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

internal static partial class PairedChecks
{
    private static async Task DriveAsync(Process web, Stream desktop, ObservationComposition owner, SyntheticHost host,
        CancellationToken ct)
    {
        async Task<PairingState> Device(string action, Guid id = default, string[]? channels = null)
        {
            await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request(action, id, channels), ct);
            var reply = await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct);
            Require(reply.Accepted);
            return reply.State;
        }
        async Task<LanObservationStatus> Observe(string action = "status", LanObservationReview? review = null)
        {
            await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("observation-" + action, Observation: review), ct);
            var reply = await LocalPipe.ReadAsync<LanControlPipe.ObservationResponse>(desktop, ct);
            Require(reply.Accepted && reply.Status.Enabled);
            return reply.Status;
        }
        async Task<LanObservationReview> Pending(Guid id)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(3))
            {
                if (await Observe() is { Phase: LanObservationPhase.Pending, Review: { } review })
                {
                    var w = host.Window;
                    Require(review.DeviceId == id && review.DeviceName == "Paired browser" && review.Workspace == w.Workspace &&
                        review.Epoch == w.Epoch && review.Channel == w.Channel && review.TargetGeneration == w.TargetGeneration &&
                        review.WindowTitle == w.Title && review.ConnectionId != Guid.Empty && host.Sources == 0 && host.Senders == 0);
                    return review;
                }
                await Task.Delay(10, ct);
            }
            throw new TimeoutException();
        }
        async Task Idle()
        {
            var timer = Stopwatch.StartNew();
            while ((await Observe()).Phase != LanObservationPhase.Idle)
            {
                Require(timer.Elapsed < TimeSpan.FromSeconds(4));
                await Task.Delay(10, ct);
            }
            Require(!owner.Session.NeedsVerification);
        }

        var device = Guid.Empty;
        LanObservationReview? denied = null;
        WebObservationTarget? target = null;
        long last = 0;
        int matched = 0, acknowledged = 0;
        int registrationObserved = 0, leaseFreshObserved = 0, wssFrameWrites = 0, pipeAcknowledgeCalls = 0;
        int earlyFrameCommands = 0;
        int pipeCompletedBeforeReturn = 0, ackWindowSpentWaiting = 0;
        var timing = new List<object>();
        int w5FreshAtQuery = 0;
        int hostReceiptCommands = 0, senderReturnedCommands = 0;
        int commandConnectionRegistered = 0, commandLeaseRegistered = 0;
        long maxSenderReturnAgeMs = 0;
        bool targetIdentityVerified = false;
        bool revoked = false;
        async Task<(int WssFrameWrites, int PipeAcknowledgeCalls, long ReceivedAt, long CompletedAt)> TraceAsync(uint stamp)
        {
            await web.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { op = "trace", path = "/api/v1/observation", stamp }));
            using var trace = JsonDocument.Parse(await web.StandardOutput.ReadLineAsync(ct) ?? throw new EndOfStreamException());
            var pipe = trace.RootElement.GetProperty("pipe");
            return (trace.RootElement.GetProperty("wssFrameWrites").GetInt32(),
                pipe.GetProperty("pipeAcknowledgeCalls").GetInt32(), pipe.GetProperty("receivedAt").GetInt64(),
                pipe.GetProperty("completedAt").GetInt64());
        }
        Require((await Observe("enable")).Phase == LanObservationPhase.Idle);
        if (host.Input != null) await host.Input.EnableAsync(desktop, ct);
        using var commands = new StreamReader(Console.OpenStandardInput());
        while (await commands.ReadLineAsync(ct) is { } command)
        {
            using var json = JsonDocument.Parse(command);
            var msg = json.RootElement;
            var action = msg.GetProperty("op").GetString();
            object result = new { };
            switch (action)
            {
                case "issue" when device == Guid.Empty:
                    result = new { code = (await Device("issue")).Code };
                    break;
                case "pair" when device == Guid.Empty:
                    var pending = (await Device("status")).Devices.Single();
                    Require(pending.Confirmation != null && pending.DeviceName == "Paired browser" &&
                        pending.Confirmation == msg.GetProperty("confirmation").GetString());
                    device = pending.DeviceId;
                    var paired = (await Device("approve", device, [host.Window.Channel])).Devices.Single();
                    Require(paired.Confirmation == null && paired.DeviceId == device && paired.Channels.SequenceEqual([host.Window.Channel]));
                    break;
                case "deny" when denied == null && device != Guid.Empty:
                    denied = await Pending(device);
                    await Observe("deny", denied);
                    await Idle();
                    Require(host.Watches == 1 && host.Sources == 0 && host.Senders == 0 && host.Receipts.IsEmpty);
                    break;
                case "approve" when denied != null && target == null:
                    var review = await Pending(device);
                    Require(review.ReviewId != denied.ReviewId && review.ConnectionId != denied.ConnectionId);
                    Require((await Observe("approve", review)).Phase == LanObservationPhase.Approved);
                    target = new(device, review.ConnectionId, review.Workspace, review.Epoch, review.Channel, review.TargetGeneration);
                    targetIdentityVerified = target == new WebObservationTarget(review.DeviceId, review.ConnectionId,
                        review.Workspace, review.Epoch, review.Channel, review.TargetGeneration);
                    Require(targetIdentityVerified);
                    if (host.Input != null) await host.Input.BindAsync(review, ct);
                    break;
                case "inputApprove" or "inputArmed" or "inputHeld" or "inputQuiet"
                    when target != null && host.Input != null && revoked == (action == "inputQuiet"):
                    result = await host.Input.InspectAsync(action, msg, desktop, owner, host, target, ct);
                    break;
                case "receipt" when target != null && !revoked:
                {
                    var stamp = msg.GetProperty("stamp").GetUInt32();
                    Require(host.Prepared && host.Confirmed);
                    var commandAt = Stopwatch.GetTimestamp();
                    var hostReceiptAtCommand = host.Receipts.ContainsKey(stamp);
                    var senderReturnedBeforeCommand = host.SenderReturnedBefore(stamp, commandAt);
                    var commandEvidence = PairedRegistrationEvidence.Read(owner.Session,
                        hostReceiptAtCommand ? host.Receipts[stamp].Sequence : 0, stamp);
                    var commandTrace = await TraceAsync(stamp);
                    if (!hostReceiptAtCommand && !senderReturnedBeforeCommand) earlyFrameCommands++;
                    if (hostReceiptAtCommand) hostReceiptCommands++;
                    if (senderReturnedBeforeCommand) senderReturnedCommands++;
                    if (commandEvidence.ConnectionHasTimestamp) commandConnectionRegistered++;
                    if (commandEvidence.LeaseHasSequence) commandLeaseRegistered++;
                    var timer = Stopwatch.StartNew();
                    // The wire can deliver the video before the sender's pipe returns.
                    // Never re-submit an early or discarded receipt, or invent its timestamp.
                    while (!host.Receipts.ContainsKey(stamp))
                    {
                        if (timer.Elapsed >= TimeSpan.FromMilliseconds(750)) throw new KeyNotFoundException();
                        await Task.Delay(4, ct);
                    }
                    var (sequence, black) = host.Receipts[stamp];
                    Require(sequence > last);
                    var evidence = PairedRegistrationEvidence.Read(owner.Session, sequence, stamp);
                    if (evidence.ConnectionHasTimestamp) registrationObserved++;
                    if (evidence.LeaseFrameFresh) leaseFreshObserved++;
                    maxSenderReturnAgeMs = Math.Max(maxSenderReturnAgeMs, host.SenderReturnAgeMilliseconds(stamp));
                    var afterTrace = await TraceAsync(stamp);
                    // The Web process gets "received" only after Bridge has awaited Lan.
                    // Compare same-machine Stopwatch ticks after both events, independently
                    // of the Python receipt command or when the Web process is polled.
                    if (afterTrace.CompletedAt > 0 && !host.SenderReturnedBefore(stamp, afterTrace.CompletedAt))
                        pipeCompletedBeforeReturn++;
                    wssFrameWrites = Math.Max(wssFrameWrites, Math.Max(commandTrace.WssFrameWrites, afterTrace.WssFrameWrites));
                    pipeAcknowledgeCalls = Math.Max(pipeAcknowledgeCalls,
                        Math.Max(commandTrace.PipeAcknowledgeCalls, afterTrace.PipeAcknowledgeCalls));
                    // Keep the original total query budget, including the wait for the sender.
                    // Always perform the original first query. Never replay a receipt.
                    if (timer.Elapsed >= TimeSpan.FromMilliseconds(75)) ackWindowSpentWaiting++;
                    bool accepted;
                    do
                    {
                        accepted = owner.Session.TryGetAcknowledgedFrame(target, out var frame) && frame?.Sequence == sequence;
                        if (accepted)
                        {
                            acknowledged++;
                            // Observe the W5 age limit without consuming this receipt.
                            var age = Stopwatch.GetElapsedTime(frame!.CapturedAt);
                            if (age < TimeSpan.FromMilliseconds(350)) w5FreshAtQuery++;
                            timing.Add(new
                            {
                                sequence = frame.Sequence,
                                captureToRegistrationMs = (int)Stopwatch.GetElapsedTime(frame.CapturedAt, frame.SentAt).TotalMilliseconds,
                                webReceiveToRegistrationMs = afterTrace.ReceivedAt > 0
                                    ? (int?)Stopwatch.GetElapsedTime(afterTrace.ReceivedAt, frame.SentAt).TotalMilliseconds : null,
                                captureToQueryMs = (int)age.TotalMilliseconds
                            });
                            break;
                        }
                        await Task.Delay(4, ct);
                    } while (timer.Elapsed < TimeSpan.FromMilliseconds(75));
                    matched++;
                    last = sequence;
                    result = new { sequence, black, accepted, registered = evidence.ConnectionHasTimestamp,
                        leaseFresh = evidence.LeaseFrameFresh, wssFrameWrites, pipeAcknowledgeCalls,
                        hostReceiptAtCommand, senderReturnedBeforeCommand,
                        commandConnectionHasTimestamp = commandEvidence.ConnectionHasTimestamp,
                        commandLeaseHasSequence = commandEvidence.LeaseHasSequence };
                    break;
                }
                case "revoke" when target != null && matched >= 4 && !revoked:
                    var revokeAt = Stopwatch.GetTimestamp();
                    Require((await Device("revoke", device)).Devices.Length == 0);
                    revoked = true;
                    await Idle();
                    Require(host is { Watches: 2, Releases: 2, Sources: 1, Senders: 1 } &&
                        !owner.Session.TryGetAcknowledgedFrame(target, out _));
                    if (host.Input != null) await host.Input.ReleasedAsync(desktop, owner, revokeAt, ct);
                    result = new { matched, acknowledged, sent = host.Receipts.Count, host.Releases, host.Watches,
                        targetIdentityVerified, registrationObserved, leaseFreshObserved, wssFrameWrites,
                        pipeAcknowledgeCalls, earlyFrameCommands, hostReceiptCommands, senderReturnedCommands,
                        commandConnectionRegistered, commandLeaseRegistered,
                        pipeCompletedBeforeReturn, ackWindowSpentWaiting, maxSenderReturnAgeMs, ackQueryWindowMs = 75,
                        timing, w5FreshAtQuery };
                    break;
                case "stop" when revoked && (host.Input == null || host.Input.Done):
                    await web.StandardInput.WriteLineAsync(command);
                    return;
                case "http" or "open" or "send" or "poll":
                    await web.StandardInput.WriteLineAsync(command);
                    Console.WriteLine(await web.StandardOutput.ReadLineAsync(ct) ?? throw new EndOfStreamException());
                    continue;
                default: throw new InvalidDataException();
            }
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        throw new EndOfStreamException();
    }
}
