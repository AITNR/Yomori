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
    // Recovery evidence is read-only. A PID by itself never confers control of a process.
    private sealed record ProcessStamp(string Batch, int Pid, long StartedUtc, int Session);
    private readonly object _processGate = new();
    private string ProcessPath(string batch) => Path.ChangeExtension(PathFor(batch), "processes.json");
    public void Remember(string batch, System.Diagnostics.Process process)
    {
        if (process.HasExited) return;
        using var controller = System.Diagnostics.Process.GetCurrentProcess();
        var stamp = new ProcessStamp(batch, process.Id, process.StartTime.ToUniversalTime().Ticks, controller.SessionId);
        lock (_processGate)
        {
            var file = ProcessPath(batch);
            var records = File.Exists(file) ? Workspace.Load<List<ProcessStamp>>(file) : new List<ProcessStamp>();
            records.Add(stamp);
            Workspace.Save(file, records);
        }
    }
    // Retain every verified live identity for the lifetime of this host. Replacing or
    // removing the on-disk evidence while the worker is running cannot clear a hold.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ProcessStamp, byte> _observed = new();
    public string? RecoveryHold(string batch)
    {
        var path = ProcessPath(batch);
        try
        {
            ProcessStamp[] records;
            try
            {
                records = Workspace.Load<ProcessStamp[]>(path);
                if (records.Length == 0) return "原进程记录为空，请检查工作区记录。";
            }
            catch (FileNotFoundException) { records = []; }
            int? live = null;
            foreach (var stamp in records.Concat(_observed.Keys.Where(s => s.Batch == batch)).Distinct())
            {
                if (stamp == null || stamp.Batch != batch || stamp.Pid <= 0 || stamp.StartedUtc <= 0 || stamp.Session < 0)
                    return "原进程记录不完整，请检查工作区记录。";
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(stamp.Pid);
                    if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == stamp.StartedUtc &&
                        process.SessionId == stamp.Session && !process.HasExited)
                    {
                        _observed.TryAdd(stamp, 0);
                        live ??= stamp.Pid;
                        continue;
                    }
                }
                catch (ArgumentException) { /* PID no longer present */ }
                _observed.TryRemove(stamp, out _);
            }
            return live.HasValue ? $"原批次的本机进程 {live} 仍在运行，请等待它退出后再次核实。" : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or
            System.ComponentModel.Win32Exception or InvalidOperationException or InvalidDataException)
        {
            FailureLog.Write("workspace.recovery-observe", error, batch, localOnly: true);
            return "暂时无法核对原批次进程，请检查读取权限和记录后重试。";
        }
    }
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
