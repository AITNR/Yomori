using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed record ActivityRow(string Channel, int Index, string Name, string State, DateTimeOffset At,
    long? DurationMs, int? ExitCode, string? Child);

// The bounded activity projection is diagnostic only. A log write cannot initiate or settle a run.
public sealed class ExecutionLog(Workspace workspace, TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Queue<ActivityRow> _tail = new();
    private readonly Queue<(string Batch, ActivityRow Row)> _terminal = new();
    public (string Batch, ActivityRow Row)[] TakeTaskResults()
    {
        lock (_gate)
        {
            var tasks = _terminal.ToArray();
            _terminal.Clear();
            return tasks;
        }
    }
    private readonly List<ActivityRow> _stats = [];
    private string? _batch;
    private long _sequence;
    public WorkspaceLogs Panel { get; } = new(workspace);
    public long Sequence => Interlocked.Read(ref _sequence) + Panel.Sequence;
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
    // Keep the existing steps schema readable by the previous package. Old activities
    // do not distinguish waits, so only confirmed task results enter this separate file.
    private string StatsPath(string batch) => Path.ChangeExtension(PathFor(batch), "stats.json");
    public ActivityRow[] ReadStats(string batch)
    {
        lock (_gate)
        {
            if (batch == _batch) return _stats.ToArray();
            var file = StatsPath(batch);
            return File.Exists(file) ? Workspace.Load<ActivityRow[]>(file) : [];
        }
    }
    public void Record(Work work, int index, string state, long? ms = null, int? exit = null, Child? child = null)
    {
        lock (_gate)
        {
            if (_batch != work.Batch) { _tail.Clear(); _stats.Clear(); _batch = work.Batch; }
            if (_tail.Count == 500) _tail.Dequeue();
            var step = work.Steps[index - 1];
            if (state == "completed" && child == null && step.WaitMode == "fire_and_continue") state = "launched";
            var row = new ActivityRow(work.Channel, index, child?.Name ?? step.Name, state, clock.GetUtcNow(), ms, exit, child?.Id);
            _tail.Enqueue(row);
            if (child == null && step.File != null && state is "completed" or "launched" or "failed" or "timeout" or "stopped")
                _terminal.Enqueue((work.Batch, row));
            if (child == null && step.File != null && ms.HasValue && state is "completed" or "launched" or "failed" or "timeout" or "stopped" or "uncertain")
            {
                _stats.Add(row);
                try { Workspace.Save(StatsPath(work.Batch), _stats.ToArray()); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { FailureLog.Write("workspace.stats", error, localOnly: true); }
            }
            Interlocked.Increment(ref _sequence);
            try { Workspace.Save(PathFor(work.Batch), _tail.ToArray()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { FailureLog.Write("workspace.activity", error, localOnly: true); }
        }
    }
}
