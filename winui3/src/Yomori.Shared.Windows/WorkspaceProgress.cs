namespace Yomori.Services;

// Single observer, monotonic samples. Silence is diagnostic only. Missing observations
// (a sleeping machine, detached display or paused source) break the sample interval.
internal sealed class WorkspaceProgress(long thresholdMs)
{
    private long _last = -1, _since;
    private ulong _sequence;
    internal bool Quiet { get; private set; }
    internal bool? Observe(long now, ulong? sequence)
    {
        if (sequence == null || _last < 0 || now < _last || now - _last > 5000)
        {
            _last = sequence == null ? -1 : now;
            _sequence = sequence ?? 0;
            _since = now;
            Quiet = false;
            return null;
        }
        _last = now;
        if (_sequence != sequence.Value)
        {
            _sequence = sequence.Value;
            _since = now;
        }
        var quiet = now - _since >= thresholdMs;
        if (quiet == Quiet) return null;
        Quiet = quiet;
        return quiet;
    }
    internal void Sample(string component, string id, ulong? sequence)
    {
        if (Observe(Environment.TickCount64, sequence) is not bool quiet) return;
        FailureLog.Write("workspace.progress." + component + (quiet ? ".quiet" : ".resumed"), correlation: id,
            level: quiet ? FailureLog.Level.Warning : FailureLog.Level.Info, localOnly: true);
    }
}
