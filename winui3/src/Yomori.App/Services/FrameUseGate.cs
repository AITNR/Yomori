using System.Threading;

namespace Yomori.Services;

// Stop never waits for the worker (which may itself be waiting on the UI).
// Exactly one caller wins disposal: stop when idle, or the last active user.
internal sealed class FrameUseGate
{
    private const int Busy = 1, Retiring = 2;
    private int _state;

    internal bool TryEnter() => Interlocked.CompareExchange(ref _state, Busy, 0) == 0;

    internal bool RequestRetirement() => Interlocked.Or(ref _state, Retiring) == 0;

    internal bool Exit(bool retire)
    {
        if (!retire && Interlocked.CompareExchange(ref _state, 0, Busy) == Busy)
            return false;
        return (Interlocked.Exchange(ref _state, Retiring) & Busy) != 0;
    }
}
