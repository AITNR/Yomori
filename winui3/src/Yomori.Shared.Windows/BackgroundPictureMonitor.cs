namespace Yomori.Services;

// One instance per graphics worker. Only the summary leaves this process.
internal sealed class BackgroundPictureMonitor
{
    internal const int LeaseMs = 6000;
    private PreviewStallDetector _detector = new();
    private long _renewed, _next, _counter;
    private int _revision;
    internal Guid Token { get; private set; }
    internal long Ticket { get; private set; }
    internal long Requested { get; private set; }
    internal long Sampled { get; private set; }
    internal bool Quiet => _detector.IsStalled;

    internal void Apply(Guid token, long issued, long now)
    {
        if (token == Guid.Empty || now - issued is < 0 or >= LeaseMs) return;
        if (token != Token || now - _renewed >= LeaseMs) Reset();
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
            return;
        }
        _detector.Observe(new(_revision, width, height, source, (byte[])luma.Clone()));
        Sampled = _detector.HasObservation ? source : 0;
    }
}
