using System.Diagnostics;

namespace Yomori.Services;

// One instance per live segment. No command text, pixels, account or remote wall clock.
internal sealed class SkyStageTimings(string id) : IDisposable
{
    private readonly Dictionary<string, List<int>> _samples = new();
    internal static long Start() => Stopwatch.GetTimestamp();
    internal void End(string stage, long start) => Add(stage, Stopwatch.GetElapsedTime(start).Ticks / 10);
    internal void Add(string stage, long us)
    {
        if (us < 0) return;
        List<int> full;
        lock (_samples)
        {
            if (!_samples.TryGetValue(stage, out var values)) _samples[stage] = values = new();
            values.Add((int)Math.Min(us, int.MaxValue));
            if (values.Count < 512) return;
            _samples.Remove(stage);
            full = values;
        }
        Report(stage, full);
    }
    private void Report(string stage, List<int> values)
    {
        values.Sort();
        int n = values.Count;
        int Rank(int p) => values[(n * p + 99) / 100 - 1];
        void Log(string suffix, int code, int count, long ms) => FailureLog.Write("sky." + stage + suffix,
            correlation: id, code: code, observations: count, elapsedMs: ms, localOnly: true, level: FailureLog.Level.Info);
        // code = microseconds; count = samples; elapsed = maximum ms. Separate tail counts.
        Log("-p50us", Rank(50), n, values[^1] / 1000);
        Log("-p95us", Rank(95), n, values[^1] / 1000);
        if (values[^1] > 250000)
            foreach (int threshold in new[] { 250, 500, 1000 })
                Log("-over", threshold, values.Count(x => x > threshold * 1000), values[^1] / 1000);
    }
    private readonly Dictionary<string, int> _blocked = new();
    internal void Blocked(string reason)
    {
        lock (_samples) _blocked[reason] = _blocked.GetValueOrDefault(reason) + 1;
    }
    internal void Batch(long number, long start)
    {
        long us = Stopwatch.GetElapsedTime(start).Ticks / 10;
        Add("batch", us);
        if (us > 250000) FailureLog.Write("sky.slow-batch", correlation: id, code: (int)Math.Clamp(number, 0, int.MaxValue),
            elapsedMs: us / 1000, localOnly: true, level: FailureLog.Level.Info);
    }
    public void Dispose()
    {
        KeyValuePair<string, List<int>>[] remaining;
        KeyValuePair<string, int>[] blocked;
        lock (_samples)
        {
            remaining = _samples.ToArray(); _samples.Clear();
            blocked = _blocked.ToArray(); _blocked.Clear();
        }
        foreach (var (reason, n) in blocked) FailureLog.Write("sky.sample-block-" + reason, correlation: id,
            observations: n, localOnly: true, level: FailureLog.Level.Info);
        foreach (var (stage, values) in remaining) Report(stage, values);
    }
}
