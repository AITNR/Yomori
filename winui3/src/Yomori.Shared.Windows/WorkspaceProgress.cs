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

// A display can report an observation, never an instruction to stop a task.
// The host independently requires continuity of both time and publication counters.
internal sealed class WorkspacePictureProgress
{
    private long _start, _last;
    private ulong _sequence;
    internal bool Quiet { get; private set; }
    internal bool Current(long now) => _last != 0 && now >= _last && now - _last <= 8000;
    internal void Observe(long now, ulong published, ulong sequence, long sample, long observed, int tiles)
    {
        var valid = sample > 0 && sample <= now && sequence > 0 && sequence <= published &&
            observed >= 0 && tiles is >= 0 and <= 16;
        if (!valid || !Current(now) || sample < _last || sequence < _sequence)
        {
            _last = _start = 0;
            _sequence = 0;
            Quiet = false;
            if (!valid || now - sample > 2000) return;
        }
        if (sample == _last && sequence == _sequence) return;
        if (_last == 0 || sample <= _last || sequence <= _sequence || sequence - _sequence < 4 ||
            tiles < 12 || observed < sample - _last) _start = sample;
        _last = sample;
        _sequence = sequence;
        Quiet = sample - _start >= 60000 && observed >= 60000 && tiles >= 12;
    }
}
