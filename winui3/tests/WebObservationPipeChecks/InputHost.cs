using System.Threading.Channels;
using Yomori.Lan;
using static Yomori.Lan.WebInputSignal;

internal static partial class PipeChecks
{
    // Advance frame age independently of pipe, WSS and test deadlines.
    private sealed class FrameClock : TimeProvider
    {
        private long _now = 1000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        internal void Age() => Interlocked.Add(ref _now, 400);
    }

    private sealed class InputHost(Platform media, Guid device) : IAsyncWebInputHost, IWebInputApproval
    {
        internal readonly FrameClock Clock = new();
        private readonly Channel<WebInputPrompt> _prompts = Channel.CreateUnbounded<WebInputPrompt>();
        private readonly List<WebInputSignal> _signals = [];
        private TaskCompletionSource<bool>? _decision;
        private WebInputTarget? _target;
        private Guid _operation;
        private bool _reject, _failRelease;
        private int _prepareCount, _completeCount, _vacated;
        private long _sequence;
        public object Gate { get; } = new();

        public Task<bool> PrepareAsync(WebObservationTarget source, WebObservationFrame frame, CancellationToken stopped)
        {
            lock (Gate)
            {
                _prepareCount++;
                if (_reject) { _reject = false; return Task.FromResult(false); }
                if (source != frame.Target || media.Last is not { } prompt || frame.ObservationId != prompt.ObservationId ||
                    source != new WebObservationTarget(device, prompt.ConnectionId, prompt.Workspace, prompt.Epoch,
                        "live", media.Generation) || _operation != Guid.Empty || stopped.IsCancellationRequested)
                    return Task.FromResult(false);
                _target = new(source, "config", "machine", "fixture", 7, Guid.NewGuid(), 20, 111, 101, 21, 102,
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(1, 144, 0, 0, 320, 180, 0, 0, 320, 180));
                return Task.FromResult(true);
            }
        }

        public WebInputProof? Inspect(WebObservationTarget source) => _target?.Source == source
            ? new(_target, true, true, true, true, true) : null;
        public bool TryOccupy(WebInputTarget target, Guid operation)
        {
            if (!Monitor.IsEntered(Gate) || target != _target || _operation != Guid.Empty) return false;
            _operation = operation;
            _signals.Clear();
            return true;
        }
        public bool Owns(WebInputTarget target, Guid operation) => target == _target && operation != Guid.Empty && operation == _operation;
        public Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped)
        {
            _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _prompts.Writer.TryWrite(prompt);
            return _decision.Task; // Deliberately ignores cancellation to exercise late decisions.
        }
        public void Complete(Guid operation, bool released) => _completeCount++;
        public bool AcceptsPoint(WebInputTarget target, Guid operation, int x, int y) => Owns(target, operation);
        public Task<bool> SubmitAsync(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal,
            int x, int y, WebObservationFrame frame)
        {
            if (!Monitor.IsEntered(Gate) || !Owns(target, operation) || frame.Target != target.Source || frame.Sequence != _sequence)
                return Task.FromResult(false);
            _signals.Add(signal);
            return Task.FromResult(intent.Mode switch
            {
                WebInputMode.Left => x == 160 && y == 90,
                WebInputMode.Relative => x == -2048 && y == 1,
                WebInputMode.Key => intent.Key == 65 && intent.Shift && x == 0 && y == 0,
                _ => false
            });
        }
        public Task<bool> PulseAsync(WebInputTarget target, Guid operation, WebObservationFrame frame) =>
            Task.FromResult(Owns(target, operation) && frame.Sequence == _sequence);
        public Task<bool> ReleaseOriginalAsync(WebInputTarget target, Guid operation, WebInputIntent intent,
            WebInputSignal signal, int x, int y)
        {
            lock (Gate)
            {
                if (!Owns(target, operation)) return Task.FromResult(false);
                _signals.Add(signal);
                return Task.FromResult(!_failRelease);
            }
        }
        public Task<bool> VacateAsync(WebInputTarget target, Guid operation)
        {
            lock (Gate)
            {
                if (!Owns(target, operation)) return Task.FromResult(false);
                _operation = default;
                _vacated++;
                return Task.FromResult(true);
            }
        }
        public Task<bool> VerifiedReleasedLocallyAsync(WebInputTarget target, Guid operation, CancellationToken cancelled) =>
            Task.FromResult(false);
        public Task<bool> Submit(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y) =>
            throw new NotSupportedException();
        public void Vacate(WebInputTarget target, Guid operation) => throw new NotSupportedException();
        public bool VerifiedReleasedLocally(WebInputTarget target, Guid operation) => throw new NotSupportedException();
        public bool ReleaseOriginal(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y) =>
            throw new NotSupportedException();

        internal async Task StepAsync(string action, WebObservationSession owner, WebInputSession input, CancellationToken ct)
        {
            switch (action)
            {
                case "first":
                case "publish":
                    if (action == "first") _sequence = 6;
                    else media.Publish.Writer.TryWrite(true);
                    var stamp = await media.Published.Reader.ReadAsync(ct).AsTask().WaitAsync(PromptStop, ct);
                    Check(stamp == unchecked((uint)(++_sequence - 8)), "frame-sent");
                    return;
                case "review":
                    var prompt = await _prompts.Reader.ReadAsync(ct).AsTask().WaitAsync(PromptStop, ct);
                    Check(prompt.Operation == _operation && prompt.Target == _target!.Source && prompt.Binding == _target.Binding &&
                        prompt.WindowTitle == media.Last!.WindowTitle && prompt.Target.ConnectionId == media.Last.ConnectionId &&
                        _signals.Count == 0, "trusted-input-prompt-no-early-action");
                    return;
                case "ack-pending":
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeout.CancelAfter(PromptStop);
                        while (!owner.TryGetAcknowledgedFrame(_target!.Source, out var frame) || frame?.Sequence != _sequence)
                            await Task.Delay(1, timeout.Token);
                    }
                    Check(!_decision!.Task.IsCompleted && _signals.Count == 0, "ack-during-decision");
                    return;
                case "desktop-stop": Check(await input.StopAsync(_operation), "desktop-stop"); return;
                case "frozen-close":
                    Check(!await media.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(PromptStop, ct) &&
                        input.Lease.NeedsVerification && owner.NeedsVerification, "freeze-after-crossing-close");
                    return;
            }
            lock (Gate)
            {
                switch (action)
                {
                    case "age": Clock.Age(); break;
                    case "reject":
                        Check(_prepareCount == 0 && _completeCount == 0, "stale-before-prepare");
                        _reject = true;
                        break;
                    case "no-occupancy": Check(_prepareCount == 1 && _vacated == 0 && _operation == default, "no-occupancy"); break;
                    case "approve": Check(_decision!.TrySetResult(true), "approved"); break;
                    case "deny": Check(_decision!.TrySetResult(false), "denied"); break;
                    case "cancelled":
                        Check(_decision!.TrySetResult(true) && _operation == default && _vacated == _completeCount && _signals.Count == 0,
                            "late-decision-after-cancellation");
                        break;
                    case "click": Check(_signals.SequenceEqual([Down, Up]) && _operation == default, "tap-release-once"); break;
                    case "keys": Check(_signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]) && _operation == default, "reverse-release"); break;
                    case "relative": Check(_signals.SequenceEqual([Relative]) && _operation == default, "signed-relative"); break;
                    case "fail-release": _failRelease = true; break;
                    case "frozen": Check(_signals.SequenceEqual([Down, Up]) && _operation != default && input.Lease.NeedsVerification &&
                        _vacated == _completeCount - 1, "unknown-retained"); break;
                    default: throw new InvalidOperationException();
                }
            }
        }
    }
}
