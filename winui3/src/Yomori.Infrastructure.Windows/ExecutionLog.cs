using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed record ActivityRow(string Channel, int Index, string Name, string State, DateTimeOffset At,
    long? DurationMs, int? ExitCode, string? Child);

// The bounded activity projection is diagnostic only. A log write cannot initiate or settle a run.
public sealed class ExecutionLog(Workspace workspace, TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Queue<ActivityRow> _tail = new();
    private string? _batch;
    private long _sequence;
    public long Sequence => Interlocked.Read(ref _sequence);
    private string PathFor(string batch) => Path.Combine(workspace.Root, "logs", Guid.ParseExact(batch, "N").ToString("N") + ".steps.json");
    public ActivityRow[] Read(string batch)
    {
        lock (_gate)
        {
            if (batch == _batch) return _tail.ToArray();
            var file = PathFor(batch);
            return File.Exists(file) ? Workspace.Load<ActivityRow[]>(file) : [];
        }
    }
    public void Record(Work work, int index, string state, long? ms = null, int? exit = null, Child? child = null)
    {
        lock (_gate)
        {
            if (_batch != work.Batch) { _tail.Clear(); _batch = work.Batch; }
            if (_tail.Count == 500) _tail.Dequeue();
            _tail.Enqueue(new(work.Channel, index, child?.Name ?? work.Steps[index - 1].Name, state,
                clock.GetUtcNow(), ms, exit, child?.Id));
            Interlocked.Increment(ref _sequence);
            try { Workspace.Save(PathFor(work.Batch), _tail.ToArray()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { FailureLog.Write("workspace.activity", error, localOnly: true); }
        }
    }
}
