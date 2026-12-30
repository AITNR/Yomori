using System.Diagnostics;

namespace Yomori.Services;

// UI thread, one accumulator per presentation manager. A return is observed on
// a UI tick, not at the compositor's (unknown) exact retirement time.
internal sealed class DirectGpuCadence
{
    private readonly List<long> _ticks = new(1300), _presents = new(640), _returns = new(640);
    private long _since, _lastTick, _lastPresent, _generation;
    private int _requested, _effective, _submitted, _empty, _bothHeld;
    private Action<string>? _log;
    private static long Us(long from, long to) => Stopwatch.GetElapsedTime(from, to).Ticks / 10;

    internal void Tick(long now, long generation, int requested, int effective, Action<string>? log)
    {
        if (_since != 0 && (_generation != generation || requested != _requested || effective != _effective)) Pause();
        _log = log;
        _generation = generation;
        _requested = requested;
        _effective = effective;
        if (_since == 0) _since = now;
        if (_lastTick != 0) _ticks.Add(Us(_lastTick, now));
        _lastTick = now;
        if (Us(_since, now) >= 10_000_000) Flush(now);
    }
    internal void Empty(bool bothHeld) { _empty++; if (bothHeld) _bothHeld++; }
    internal long Submitted()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastPresent != 0) _presents.Add(Us(_lastPresent, now));
        _lastPresent = now;
        _submitted++;
        return now;
    }
    internal void Returned(long submitted)
    {
        if (submitted > 0) _returns.Add(Us(submitted, Stopwatch.GetTimestamp()));
    }
    internal void Pause()
    {
        if (_since != 0) Flush(Stopwatch.GetTimestamp());
        _lastTick = _lastPresent = _since = 0;
        _log = null;
    }
    internal static string Summary(List<long> values)
    {
        int n = values.Count;
        if (n == 0) return "0/0/0/0/0/0/0";
        values.Sort();
        long Rank(int p) => values[(n * p + 99) / 100 - 1];
        return $"{n}/{Rank(50)}/{Rank(95)}/{values[^1]}/{values.Count(x => x > 250000)}/{values.Count(x => x > 500000)}/{values.Count(x => x > 1000000)}";
    }
    private void Flush(long now)
    {
        var line = $"[direct-gpu] stage=ui_cadence generation={_generation} ms={Us(_since, now) / 1000} requested={_requested} cap={_effective} " +
            $"no_ready={_empty} both_held={_bothHeld} submitted={_submitted} tick_us={Summary(_ticks)} submit_us={Summary(_presents)} return_us={Summary(_returns)}";
        _since = now;
        _ticks.Clear(); _presents.Clear(); _returns.Clear();
        _submitted = _empty = _bothHeld = 0;
        try { _log?.Invoke(line); }
        catch (Exception error) { FailureLog.Write("direct-presentation.cadence", error, localOnly: true, coalesce: true); }
    }
}
