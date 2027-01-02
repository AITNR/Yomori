using System.Diagnostics;
using System.Net;
using System.Text;
using Yomori.Transport;

namespace Yomori.Lan;

// Optional evidence from the trusted local sender, read only after a successful send.
// Stopwatch ticks immediately after the marker packet was written. Zero means unknown.
internal interface IWebObservationDispatchEvidence
{
    long LastMarkerWrittenAt { get; }
}

internal sealed partial class WebObservationSession
{
    // A single WSS connection can request exactly once. RunAsync is the sole owner of all
    // resources, including late opens. Stop only invalidates the attempt and joins its cleanup.
    internal sealed class Connection : IAsyncDisposable
    {
        private readonly WebObservationSession _owner;
        private readonly DeviceGrant _grant;
        private readonly Guid _connectionId;
        private readonly IPAddress _local, _peer;
        private readonly CancellationToken _disconnected;
        private readonly CancellationTokenSource _stop;
        private CancellationToken _sourceLost, _senderLost;
        private readonly TaskCompletionSource<string?> _offer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<(string Sdp, bool Masked)> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<(uint Timestamp, long Sequence, long After)> _sent = new();
        private uint? _firstTimestamp;
        private uint _elapsed;
        private long _dispatchStarted;
        private (uint Timestamp, long ReceivedAt)? _earlyReceipt;
        private (uint Timestamp, long Sequence)? _acknowledged;
        private WebObservationWindow? _window;
        private WebObservationTarget? _target;
        private WebObservationPrompt? _approvedPrompt;
        private int _started;

        internal Connection(WebObservationSession owner, DeviceGrant grant, Guid connectionId,
            IPAddress local, IPAddress peer, CancellationToken disconnected)
        {
            _owner = owner;
            _grant = grant;
            _connectionId = connectionId;
            _local = local;
            _peer = peer;
            _disconnected = disconnected;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(grant.Revoked, disconnected, owner._shutdown.Token);
            Stopped = _stop.Token;
        }

        internal DeviceGrant Grant => _grant with { Channels = [.. _grant.Channels] };
        internal Guid ObservationId { get; set; }
        internal CancellationToken Stopped { get; }
        internal Task<bool> Released => _released.Task;
        // CancelAsync marks the original token before running any linked callbacks. Check the
        // originals too so a delayed callback cannot grant another send, input read or receipt.
        internal bool Invalidated => Stopped.IsCancellationRequested || _disconnected.IsCancellationRequested ||
            _grant.Revoked.IsCancellationRequested || _owner._shutdown.IsCancellationRequested ||
            _window?.Invalidated.IsCancellationRequested == true || _sourceLost.IsCancellationRequested ||
            _senderLost.IsCancellationRequested;
        private WebObservationLease Lease => _owner._lease;
        private TimeProvider Clock => _owner._clock;

        internal void Stop()
        {
            if (!Stopped.IsCancellationRequested) _ = _stop.CancelAsync();
            // Grant and connection callbacks may run asynchronously. Mark the exact native
            // open/send token cancelled before a synchronous local stop returns to its caller.
            lock (_owner._gate)
                if (_owner._active == this) Lease.Revoke(ObservationId);
        }

        private CancellationTokenRegistration StopWhen(CancellationToken token) =>
            token.UnsafeRegister(static state => ((Connection)state!).Stop(), this);

        internal async Task<string?> RequestOfferAsync(string channelId, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return null;
            using var cancel = StopWhen(ct);
            _ = RunAsync(channelId);
            var offer = await _offer.Task.ConfigureAwait(false);
            return Invalidated ? null : offer;
        }

        private static bool ValidSdp(string? sdp) => !string.IsNullOrWhiteSpace(sdp) &&
            Encoding.UTF8.GetByteCount(sdp) <= 32 * 1024;

        internal Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken ct) =>
            AnswerAsync(answerSdp, false, ct);

        internal Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken ct) =>
            AnswerAsync(answerSdp, true, ct);

        private async Task<bool> AnswerAsync(string answerSdp, bool masked, CancellationToken ct)
        {
            using var cancel = StopWhen(ct);
            if (!_offer.Task.IsCompletedSuccessfully || _offer.Task.Result is not { } offer || Invalidated ||
                !ValidSdp(answerSdp) || masked && !ObservationSdp.MaskedAnswer(answerSdp, offer, _local.ToString()) ||
                !_answer.TrySetResult((answerSdp, masked)))
            {
                Stop();
                return false;
            }
            return await (masked ? _prepared : _ready).Task.ConfigureAwait(false) && !Invalidated;
        }

        internal async Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken ct)
        {
            using var cancel = StopWhen(ct);
            if (!_prepared.Task.IsCompletedSuccessfully || !_prepared.Task.Result || Invalidated ||
                port is < 1 or > 65535 || !_confirmation.TrySetResult(port))
            {
                Stop();
                return false;
            }
            return await _ready.Task.ConfigureAwait(false) && !Invalidated;
        }

        private bool Current()
        {
            try
            {
                if (!Invalidated && _window is { } window &&
                    _owner._platform.Inspect(window.Channel) == window &&
                    Lease.State is WebObservationState.Pending or WebObservationState.Opening or WebObservationState.Streaming)
                    return !Invalidated;
            }
            catch (Exception) { /* Losing the trusted snapshot is terminal. */ }
            Stop();
            return false;
        }

        private bool Streaming => _ready.Task.IsCompletedSuccessfully && _ready.Task.Result && Current();

        // Trusted Bridge only. Publish the original local snapshot through the ready barrier.
        internal WebObservationPrompt? ApprovedPrompt => !Invalidated && Streaming ? _approvedPrompt : null;

        internal Task<bool> HeartbeatAsync(CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !Streaming || !Lease.TryRenew(ObservationId, _target))
            {
                Stop();
                return Task.FromResult(false);
            }
            return Task.FromResult(true);
        }

        // Direct callers have no intermediate queue. Across processes the trusted Web reader
        // supplies the original receive tick, never the time a queued message was dispatched.
        internal Task AcknowledgeAsync(uint rtpTimestamp, CancellationToken ct) =>
            AcknowledgeAsync(rtpTimestamp, Stopwatch.GetTimestamp(), ct);

        internal Task AcknowledgeAsync(uint rtpTimestamp, long receivedAt, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) Stop();
            if (receivedAt > 0 && receivedAt <= Stopwatch.GetTimestamp() && Streaming)
            {
                lock (_sent)
                {
                    var frame = _sent.FirstOrDefault(f => f.Timestamp == rtpTimestamp);
                    if (frame.Sequence > 0)
                    {
                        if (receivedAt > frame.After) AcknowledgeLocked(rtpTimestamp, frame.Sequence);
                    }
                    else if (_dispatchStarted > 0 && receivedAt > _dispatchStarted && !Invalidated &&
                        CanFollowLocked(rtpTimestamp, out _))
                        // One candidate for this send only. Never wait on the sender here,
                        // or allow a second guess to replace an earlier one.
                        _earlyReceipt ??= (rtpTimestamp, receivedAt);
                }
            }
            return Task.CompletedTask;
        }

        private void AcknowledgeLocked(uint timestamp, long sequence)
        {
            if (Invalidated || !Lease.TryAcknowledge(ObservationId, _target, sequence)) return;
            _acknowledged = (timestamp, sequence);
            while (_sent.TryPeek(out var sent) && sent.Sequence <= sequence) _sent.Dequeue();
        }

        // Five minutes at 90 kHz fits within one uint32 cycle. Increasing distance from
        // the first actual timestamp permits natural wrap but excludes retired timestamps.
        private bool CanFollowLocked(uint timestamp, out uint distance)
        {
            distance = unchecked(timestamp - (_firstTimestamp ?? timestamp));
            return !_firstTimestamp.HasValue || distance > _elapsed && distance <= int.MaxValue;
        }

        // Only the raw uint32 timestamp reported for this connection's displayed frame may be
        // used once. A newer receipt retires the old reference, even if it was never consumed.
        internal bool TryConsumeAcknowledgedFrame(WebObservationTarget target, uint rtpTimestamp,
            out WebObservationFrame? frame)
        {
            lock (_sent)
            {
                frame = null;
                if (Invalidated || _target != target || _acknowledged is not { } ack || ack.Timestamp != rtpTimestamp ||
                    !Lease.TryGetAcknowledgedFrame(target, out var evidence) || evidence.ObservationId != ObservationId ||
                    evidence.Sequence != ack.Sequence || Invalidated) return false;
                _acknowledged = null;
                frame = evidence;
                return true;
            }
        }

        private bool Request(string channel)
        {
            if (Invalidated || _grant.ExpiresAt <= Clock.GetUtcNow() ||
                string.IsNullOrWhiteSpace(channel) || !_grant.Channels.Contains(channel, StringComparer.Ordinal) ||
                _owner._platform.Inspect(channel) is not { DedicatedWindow: true, Width: > 0, Height: > 0 } window ||
                window.Channel != channel || string.IsNullOrWhiteSpace(window.Title) ||
                !window.Invalidated.CanBeCanceled || window.Invalidated.IsCancellationRequested) return false;

            _window = window;
            _target = new(_grant.DeviceId, _connectionId, window.Workspace, window.Epoch, channel, window.TargetGeneration);
            var identity = new WebObservationConnection(_grant.DeviceId, _connectionId, _grant.Workspace,
                _grant.Channels, _grant.ExpiresAt, _grant.Revoked, Stopped);
            return _owner.Claim(this, identity, _target);
        }

        private async Task RunAsync(string channel)
        {
            IWebObservationSource? source = null;
            IWebObservationSender? sender = null;
            Task<bool>? inputStopped = null;
            bool opening = false, completed = false;
            using var stopped = Stopped.UnsafeRegister(_ => CancelWaiters(), null);
            try
            {
                // The WSS request budget includes the prompt, opening the source and producing
                // the complete offer. Cancellation does not abandon a pending resource acquisition.
                using var requesting = new CancellationTokenSource(TimeSpan.FromSeconds(30), Clock);
                using var requestLimit = StopWhen(requesting.Token);
                if (!Request(channel)) return;
                var target = _target!;
                var window = _window!;
                using var changed = StopWhen(window.Invalidated);
                if (!Current()) return;
                var deadline = Clock.GetUtcNow().AddSeconds(30);
                var prompt = new WebObservationPrompt(ObservationId, target.DeviceId, _grant.DeviceName,
                    _connectionId, target.Workspace, target.Epoch, channel, target.TargetGeneration, window.Title,
                    deadline < _grant.ExpiresAt ? deadline : _grant.ExpiresAt);
                var approved = await _owner._approval.ApproveAsync(prompt, Stopped).WaitAsync(Stopped).ConfigureAwait(false);
                if (!Current() || !Lease.ApproveLocally(ObservationId, target, approved, out var revoked)) return;
                opening = true;
                using var expired = StopWhen(revoked);
                if (!Current()) return;
                source = _owner._platform.CreateSource(window, Clock);
                _sourceLost = source.Lost;
                using var sourceLost = StopWhen(_sourceLost);
                if (!_sourceLost.CanBeCanceled || !Current() || !await source.OpenAsync(revoked).ConfigureAwait(false) || !Current()) return;
                sender = _owner._platform.CreateSender(ObservationId, _local, _peer);
                _senderLost = sender.Lost;
                using var senderLost = StopWhen(_senderLost);
                if (!_senderLost.CanBeCanceled || !Current()) return;
                var offer = await sender.CreateOfferAsync(revoked).ConfigureAwait(false);
                if (!ValidSdp(offer) || !Current()) return;
                requesting.CancelAfter(Timeout.InfiniteTimeSpan);
                var started = Clock.GetTimestamp();
                using var answering = new CancellationTokenSource(TimeSpan.FromSeconds(10), Clock);
                using var answerLimit = StopWhen(answering.Token);
                bool Negotiating() => !answering.IsCancellationRequested && !revoked.IsCancellationRequested &&
                    Current() && Clock.GetElapsedTime(started) < TimeSpan.FromSeconds(10);
                _offer.TrySetResult(offer);
                var (answer, masked) = await _answer.Task.WaitAsync(Stopped).ConfigureAwait(false);
                if (!Negotiating()) return;
                if (masked)
                {
                    if (!await sender.PrepareMaskedAnswerAsync(answer, revoked).ConfigureAwait(false) || !Negotiating()) return;
                    _prepared.TrySetResult(true);
                    var port = await _confirmation.Task.WaitAsync(Stopped).ConfigureAwait(false);
                    if (!Negotiating() || !await sender.ConfirmMaskedPortAsync(port, revoked).ConfigureAwait(false)) return;
                }
                else if (!await sender.AcceptAnswerAsync(answer, revoked).ConfigureAwait(false)) return;
                if (!Negotiating()) return;
                answering.CancelAfter(Timeout.InfiniteTimeSpan);
                completed = Lease.CompleteOpen(ObservationId, target, true);
                // A verified answer is the first peer contact. Start the 15 s heartbeat window
                // here, without extending the lease's absolute five-minute limit.
                if (!completed || !Current() || !Lease.TryRenew(ObservationId, target)) return;
                if (_owner._input != null) inputStopped = StopInputAsync(_owner._input, revoked);
                _approvedPrompt = prompt;
                _ready.TrySetResult(true);
                await PumpAsync(source, sender, window, revoked).ConfigureAwait(false);
            }
            catch (Exception) { /* Fail closed. Never log an SDP, access unit or platform exception. */ }
            finally
            {
                Stop();
                CancelWaiters();
                bool released = true;
                if (ObservationId != Guid.Empty)
                {
                    Lease.Revoke(ObservationId);
                    if (opening && !completed) Lease.CompleteOpen(ObservationId, null, false);
                    lock (_sent)
                    {
                        _dispatchStarted = 0;
                        _earlyReceipt = null;
                        _sent.Clear();
                        _acknowledged = null;
                    }
                    bool inputReleased = inputStopped == null || await inputStopped.ConfigureAwait(false);
                    bool mediaReleased = await ReleaseAsync(sender).ConfigureAwait(false);
                    mediaReleased &= await ReleaseAsync(source).ConfigureAwait(false);
                    released = _owner.Finish(ObservationId, opening, inputReleased, mediaReleased);
                }
                _released.TrySetResult(released);
            }
        }

        // A blocked native send must not delay key-up. W4 invalidates frame evidence first,
        // then its cancellation wakes this one waiter outside all W4 locks. Join it before
        // releasing either resource, even when another caller has already stopped the connection.
        private async Task<bool> StopInputAsync(WebInputLease input, CancellationToken revoked)
        {
            try { await Task.Delay(Timeout.Infinite, revoked).ConfigureAwait(false); }
            catch (OperationCanceledException) when (revoked.IsCancellationRequested) { }
            try { return await input.StopForObservationAsync(ObservationId).ConfigureAwait(false); }
            catch (Exception) { return false; }
        }

        private async Task PumpAsync(IWebObservationSource source, IWebObservationSender sender,
            WebObservationWindow window, CancellationToken revoked)
        {
            long lastSequence = 0, lastCapture = Clock.GetTimestamp();
            bool needIdr = true;
            var evidence = sender as IWebObservationDispatchEvidence;
            while (Current() && !revoked.IsCancellationRequested)
            {
                var frame = await source.ReadLatestAsync(revoked).ConfigureAwait(false);
                if (frame == null || !Current() || frame.TargetGeneration != window.TargetGeneration ||
                    frame.Width != window.Width || frame.Height != window.Height || frame.CaptureTimestampUs < 0 ||
                    frame.Sequence > long.MaxValue || (long)frame.Sequence <= lastSequence ||
                    !HasVideoSlice(frame)) return;

                long now = Clock.GetTimestamp();
                if (frame.CapturedAt > now) return;
                // A pre-answer IDR, or a discarded reference picture after startup, cannot
                // bootstrap decoding. Wait for fresh SPS/PPS + IDR before sending any P slice.
                if (frame.CapturedAt < lastCapture || Clock.GetElapsedTime(frame.CapturedAt, now) >= TimeSpan.FromSeconds(1))
                {
                    needIdr = true;
                    continue;
                }
                if (needIdr && !frame.KeyFrame) continue;
                if (!Current() || revoked.IsCancellationRequested) return;
                if (evidence != null)
                    lock (_sent) _dispatchStarted = Stopwatch.GetTimestamp();
                var sent = await sender.SendH264Async(frame, revoked).ConfigureAwait(false);
                var returnedAt = Stopwatch.GetTimestamp();
                if (sent is not { } timestamp || !Current() || revoked.IsCancellationRequested) return;
                var marker = evidence?.LastMarkerWrittenAt ?? 0;

                needIdr = false;
                lastSequence = (long)frame.Sequence;
                lastCapture = frame.CapturedAt;
                lock (_sent)
                {
                    var early = _earlyReceipt;
                    bool trusted = _dispatchStarted > 0 && marker > _dispatchStarted && marker < returnedAt;
                    _dispatchStarted = 0;
                    _earlyReceipt = null;
                    if (Invalidated || !CanFollowLocked(timestamp, out var distance) ||
                        !Lease.TryRecordSentFrame(ObservationId, _target, lastSequence, lastCapture)) return;
                    _firstTimestamp ??= timestamp;
                    _elapsed = distance;
                    if (_sent.Count == 64) _sent.Dequeue();
                    // Without a trustworthy marker, accept only reports received after
                    // registration. The same lower bound applies to queued Web messages.
                    _sent.Enqueue((timestamp, lastSequence, trusted ? marker : Stopwatch.GetTimestamp()));
                    if (trusted && early is { } receipt && receipt.Timestamp == timestamp && receipt.ReceivedAt > marker)
                        AcknowledgeLocked(timestamp, lastSequence);
                }
            }
        }

        // Cheap Annex-B framing guard. The capture and transport adapters remain responsible for
        // codec/profile validation. A raw buffer or a mislabeled IDR must never enter the sender.
        private static bool HasVideoSlice(WebObservationH264 frame)
        {
            var data = frame.AnnexB.Span;
            if (data.Length > 4 * 1024 * 1024) return false;
            ReadOnlySpan<byte> start = [0, 0, 1];
            bool sps = false, pps = false, video = false;
            while (data.Length >= 5)
            {
                if (data[0] == 0 && data[1..].StartsWith(start)) data = data[1..];
                if (!data.StartsWith(start) || data.Length < 5 || (data[3] & 0x80) != 0) return false;
                switch (data[3] & 31)
                {
                    case 7: sps = true; break;
                    case 8: pps = true; break;
                    case 5 when frame.KeyFrame && sps && pps:
                    case 1 when !frame.KeyFrame && sps && pps: video = true; break;
                    case 6 or 9: break;
                    default: return false;
                }
                int next = data[4..].IndexOf(start);
                if (next < 0) return video;
                if (next == 0) return false;
                data = data[(4 + next)..];
            }
            return false;
        }

        private void CancelWaiters()
        {
            _offer.TrySetResult(null);
            _prepared.TrySetResult(false);
            _ready.TrySetResult(false);
        }

        private static async Task<bool> ReleaseAsync(IWebObservationResource? resource)
        {
            try { return resource == null || await resource.ReleaseAsync().ConfigureAwait(false); }
            catch (Exception) { return false; }
        }

        public async ValueTask DisposeAsync()
        {
            Stop();
            if (Interlocked.Exchange(ref _started, 1) == 0) _released.TrySetResult(true);
            await Released.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
