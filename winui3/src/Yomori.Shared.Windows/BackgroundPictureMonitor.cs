namespace Yomori.Services;

// A live task must still match the accepted command when the host consumes a delayed observation.
internal static class PictureTaskStatus
{
    internal static bool Matches(StatusFrame? status, string command, string generation, int count, int index,
        string task, string account, string machine) =>
        status is { Phase: "running", TerminalOutcome: "" } && status.SourceGeneration == generation && status.Id == command &&
        index > 0 && index <= count && status.Total == count && status.Progress == index && status.CurrentTask == task &&
        string.Equals(status.AgentUser, account, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(status.Machine, machine, StringComparison.OrdinalIgnoreCase) &&
        status.Events?.Any(e => e?.Index == index && e.Kind == "task_done") != true;
}

// One instance per graphics worker. Only the summary leaves this process.
internal sealed class BackgroundPictureMonitor
{
    internal const int LeaseMs = 6000;
    private PreviewStallDetector _detector = new();
    private PreviewStallDetector? _task;
    private long _taskAfter;
    internal Guid TaskToken { get; private set; }
    internal bool TaskQuiet => _task?.IsStalled == true;
    internal WorkspaceStallEvidence? Evidence => _task is { IsStalled: true } detector && Sampled > 0
        ? new(Token, TaskToken, Sampled, detector.ObservedMs, detector.StableTiles) : null;
    private long _renewed, _next, _counter;
    private int _revision;
    internal Guid Token { get; private set; }
    internal long Ticket { get; private set; }
    internal long Requested { get; private set; }
    internal long Sampled { get; private set; }
    internal bool Quiet => _detector.IsStalled;

    internal void Apply(Guid token, long issued, long now, Guid task = default, int seconds = 0)
    {
        if (token == Guid.Empty || now - issued is < 0 or >= LeaseMs) return;
        if (token != Token || now - _renewed >= LeaseMs) Reset();
        if (task != TaskToken)
        {
            TaskToken = task;
            _taskAfter = now;
            _task = task != Guid.Empty && seconds is >= 60 and <= 3600 ? new(seconds) : null;
        }
        Token = token;
        _renewed = issued;
    }
    internal void Stop(Guid token)
    {
        if (token != Token) return;
        Token = Guid.Empty;
        Reset();
    }
    internal void Reset()
    {
        _detector = new();
        TaskToken = Guid.Empty;
        _task = null;
        _revision++;
        Ticket = Requested = Sampled = _next = 0;
    }
    internal bool Advance(long now)
    {
        if (Token == Guid.Empty) return false;
        if (now - _renewed is < 0 or >= LeaseMs) { Stop(Token); return false; }
        if (Ticket != 0 && now - Requested >= PreviewStallDetector.RequestTimeoutMs ||
            Sampled != 0 && now - Sampled > 8000)
        {
            Ticket = Sampled = 0;
            _detector.Interrupt();
            _task?.Interrupt();
        }
        if (now >= _next && Ticket == 0)
        {
            Ticket = ++_counter;
            Requested = now;
            _next = now + PreviewStallDetector.IntervalMs;
        }
        return true;
    }
    internal void Accept(long ticket, long source, long now, int width, int height, byte[] luma)
    {
        if (ticket == 0 || ticket != Ticket || Token == Guid.Empty) return;
        Ticket = 0;
        if (now - _renewed is < 0 or >= LeaseMs || source <= Requested || width <= 0 || height <= 0 ||
            !PreviewStallDetector.IsFresh(source, Requested, now))
        {
            Sampled = 0;
            _detector.Interrupt();
            _task?.Interrupt();
            return;
        }
        var sample = new PreviewStallSample(_revision, width, height, source, (byte[])luma.Clone());
        _detector.Observe(sample);
        if (source > _taskAfter) _task?.Observe(sample);
        Sampled = _detector.HasObservation ? source : 0;
    }
}
