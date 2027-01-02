namespace Yomori.Backend.Windows;

// One graphics process owns exactly one connection. A new connection gets a new worker.
// Drive this from the existing STA pump. A view/lease change is not a connection event.
internal sealed class GraphicsTrimDeadline
{
    private const int DelayMs = 18_000;
    private long _connectedAt;
    private int? _session;
    internal bool Finished { get; private set; }

    internal bool Due(long now, int? session)
    {
        if (Finished) return false;
        if (!_session.HasValue)
        {
            if (session.HasValue) (_session, _connectedAt) = (session, now);
            return false;
        }
        if (session != _session || now < _connectedAt)
        {
            Finished = true;
            return false;
        }
        if (now - _connectedAt < DelayMs) return false;
        Finished = true;
        return true;
    }
}
