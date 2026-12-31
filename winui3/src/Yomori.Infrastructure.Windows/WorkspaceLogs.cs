using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Only the projected, bounded tail crosses the control pipe. Raw archive journals stay on disk.
public sealed class WorkspaceLogs(Workspace workspace)
{
    private readonly object _gate = new();
    private readonly Queue<ScriptLine> _tail = new();
    private string? _batch;
    private long _sequence;
    public long Sequence => Interlocked.Read(ref _sequence);
    public static int RunModelWorker(string[] args) => TaskLogModelWorker.Run(args);
    private string FileFor(string id) => Path.Combine(workspace.Root, "logs", Guid.ParseExact(id, "N").ToString("N") + ".panel.json");
    public ScriptLine[] Read(string batch)
    {
        lock (_gate)
        {
            if (batch == _batch) return _tail.ToArray();
            var path = FileFor(batch);
            return File.Exists(path) ? Workspace.Load<ScriptLine[]>(path) : [];
        }
    }
    private static string Limit(string? text, int max) => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max];
    private void Append(Work work, IEnumerable<ScriptLine> lines)
    {
        lock (_gate)
        {
            bool changed = false;
            foreach (var row in lines)
            {
                if (string.IsNullOrWhiteSpace(row.Text)) continue;
                if (_batch != work.Batch) { _tail.Clear(); _batch = work.Batch; }
                if (_tail.Count >= 500) _tail.Dequeue();
                _tail.Enqueue(row with { Task = Limit(row.Task, 120), Text = Limit(row.Text, 1200), Kind = Limit(row.Kind, 48), Time = Limit(row.Time, 40) });
                changed = true;
            }
            if (!changed) return;
            Interlocked.Increment(ref _sequence);
            Workspace.Save(FileFor(work.Batch), _tail.ToArray());
        }
    }
    internal async Task<Completion> FollowAsync(Work work, int index, Launch step, Func<Task<Completion>> launch)
    {
        if (step.Log == null) return await launch();
        var path = workspace.LogPath(workspace.LogKey(step.Log));
        if (path != step.Log) return new("failed", null, "脚本日志位置已改变。");
        ExternalLogTail? tail = null;
        try
        {
            var source = step.Source;
            tail = new ExternalLogTail(path, source?.Pattern, source?.Encoding, source?.FollowTail ?? true, workspace.Scripts,
                view: source?.View ?? ExternalLogViews.Panel,
                adapterHint: new ExternalLogAdapterHint { LogPath = path, EntryName = Path.GetFileName(step.File) ?? "",
                    PresetId = source?.Preset ?? "", LogPattern = source?.Pattern ?? "" }, analyzePanel: TaskLogModel.Enabled,
                rawArchiveRoot: Path.Combine(workspace.Root, "logs"), rawArchiveTag: "local", rawCommand: work.Batch + "-" + index)
                { ModelTaskName = step.Name };
        }
        catch (Exception error) { FailureLog.Write("workspace.tail-init", error, work.Batch, localOnly: true); }
        try
        {
            var process = launch();
            if (tail != null)
            {
                try
                {
                    while (true)
                    {
                        var done = process.IsCompleted;
                        if (workspace.LogPath(workspace.LogKey(path)) != path) break;
                        var lines = done ? tail.Drain(step.Source?.Keywords) : tail.Poll(step.Source?.Keywords);
                        Append(work, lines.Select(line => new ScriptLine(work.Channel, step.Name, line.PanelText, line.PanelKind.ToString(), line.SourceTime)));
                        if (done) break;
                        await Task.WhenAny(process, Task.Delay(300));
                    }
                }
                catch (Exception error) { FailureLog.Write("workspace.tail-read", error, work.Batch, localOnly: true); }
            }
            return await process;
        }
        finally
        {
            try { tail?.Dispose(); }
            catch (Exception error) { FailureLog.Write("workspace.tail-close", error, work.Batch, localOnly: true); }
        }
    }
    internal sealed class Remote(WorkspaceLogs owner, Work work, CommandFrame command) : IDisposable
    {
        private AgentLogProjector? _projector;
        private LogFrame? _last;
        private long _tick;
        public void Offer(LogFrame frame)
        {
            if (frame.Id != work.Command || frame.WorkspaceSource != work.Generation || frame.Seq <= (_last?.Seq ?? 0) ||
                string.IsNullOrWhiteSpace(frame.Message) || !command.Tasks.Any(t => t.ExternalLogActive && t.DisplayName == frame.TaskName)) return;
            _last = frame;
            if (_projector == null)
            {
                var projector = new AgentLogProjector(correlation: work.Command);
                projector.ConfigureTasks(command.Tasks, false, work.Command!);
                if (TaskLogModel.Enabled) projector.ModelUsage = TaskLogModel.Acquire();
                _projector = projector;
            }
            Publish(_projector.Project(frame));
        }
        private void Publish(IEnumerable<LogFrame> rows) => owner.Append(work,
            rows.Select(r => new ScriptLine(work.Channel, r.TaskName, r.Message, r.Kind, r.Time)));
        public void Tick(bool final)
        {
            if (_projector == null || (!final && Environment.TickCount64 - _tick < 1000)) return;
            _tick = Environment.TickCount64;
            Publish(_projector.Tick(_last, (_last?.Seq ?? 0) + 1, final));
        }
        public void Dispose()
        {
            try { _projector?.EndDiagnostics(); }
            finally { _projector?.ModelUsage?.Dispose(); }
        }
    }
}
