using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

// The original pages bind to this instance before InitializeComponent. Its data source is
// pinned to one Host epoch. It owns neither a scheduler nor a production file reader.
internal sealed class WorkspacePageSource(HostClient client, Guid epoch, string? selectedBatch) : ILogsPage, IStatsPage, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly LogDisplayWindow<LogLineView> _lines = new(1000, _ => true, (text, level) => new LogLineView(text, level));
    private ReadOnlyObservableCollection<LogLineView>? _projection;
    private string _filter = "all";
    private bool _reading, _loading, _lost, _showing, _disposed;
    private ScriptLine[] _seen = [];
    private string? _batch;
    private readonly Dictionary<string, RuntimeStatsRun[]> _completed = [];
    private async Task<Reply> QueryAsync(Command command, CancellationToken ct)
    {
        var reply = await client.SendAsync(command, epoch, ct);
        if (reply.Error != null) throw new InvalidOperationException(reply.Error.Message);
        ct.ThrowIfCancellationRequested();
        return reply;
    }
    public ReadOnlyObservableCollection<LogLineView> FilteredLogLines => _projection ??= new(_lines.Filtered);
    public string LogLevelFilter { get => _filter; set { _filter = value; _lines.Filter(value); } }
    public void AttachLogPage()
    {
        _lines.Attach();
        _poll.Tick += Poll;
        _poll.Start();
        _ = ReadPanelAsync();
    }
    private void Poll(object? sender, object e) => _ = ReadPanelAsync();
    public void DetachLogPage()
    {
        _poll.Stop();
        _poll.Tick -= Poll;
        _lines.Detach();
    }
    public string[] ClearLogsWithUndo() => _lines.ClearWithUndo();
    public void RestoreClearedLogs(IEnumerable<string> lines) => _lines.Restore(lines);
    public void AppendLog(string message) => _lines.Append(message);
    private async Task ReadPanelAsync()
    {
        if (_reading || _disposed) return;
        _reading = true;
        try
        {
            var ct = _lifetime.Token;
            var response = await QueryAsync(new("script-lines", Target: selectedBatch), ct);
            if (response.ObjectId is not string batch) return;
            var rows = new List<ScriptLine>(response.Lines ?? []);
            while (response.More && rows.Count < 500)
            {
                var next = await QueryAsync(new("script-lines", Target: batch, Offset: rows.Count), ct);
                // Prefer a consistent newest page to starving the display under continuous writes.
                if (next.Position != response.Position || next.Lines is not { Length: > 0 }) break;
                rows.AddRange(next.Lines);
                response = next;
            }
            rows.Reverse();
            if (batch != _batch)
            {
                _batch = batch;
                _seen = [];
                _lines.Append($"[批次] {batch}");
            }
            if (_lost) { _lines.Append("[工作区] 已恢复读取"); _lost = false; }
            int overlap = Math.Min(_seen.Length, rows.Count);
            // If a previously truncated fetch now includes older lines, only append after the
            // last complete match. A partial overlap covers rolling retention at the head.
            if (_seen.Length > 0 && rows.Count > _seen.Length)
            {
                int start = rows.FindIndex(r => r == _seen[0]);
                if (start > 0 && rows.Skip(start).Take(_seen.Length).SequenceEqual(_seen)) rows.RemoveRange(0, start);
            }
            while (overlap > 0 && !_seen.TakeLast(overlap).SequenceEqual(rows.Take(overlap))) overlap--;
            foreach (var row in rows.Skip(overlap))
            {
                var tag = row.Kind.ToLowerInvariant() switch
                {
                    "taskfail" or "nodefail" or "error" or "fail" => "错误 · ", "warn" => "警告 · ", "taskdone" => "完成 · ", _ => ""
                };
                _lines.Append($"[{row.Time}] {tag}{Label(row.Channel)} · {row.Task} · {row.Text}");
            }
            _seen = rows.ToArray();
        }
        catch (Exception error)
        {
            if (!_disposed && !_lost)
            {
                _lost = true;
                _lines.Append("[工作区] 警告 · 暂时无法读取后台日志。后台已重启时请重新打开此页。");
                FailureLog.Write("workspace.logs-read", error, localOnly: true);
            }
        }
        finally { _reading = false; }
    }
    private static string Label(string channel) => channel.Length == 0 ? StatsSourcePlanner.LocalLabel : "通道 · " + channel;
    public event Action? StatsUpdated;
    public event Action? StatsRefreshFailed;
    public IReadOnlyList<RuntimeStatsRun> StatsRuns { get; private set; } = [];
    public DateTime StatsThrough { get; private set; } = DateTime.Today;
    public bool HasStatsTimeline { get; private set; }
    public void RefreshStats() => _ = ReadStatsAsync();
    private async Task ReadStatsAsync()
    {
        if (_loading || _disposed) return;
        _loading = true;
        try
        {
            var ct = _lifetime.Token;
            var through = DateTime.Today;
            var start = through.AddDays(1 - RuntimeStatsTimeline.TrendDays);
            var rows = new List<RuntimeStatsRun>();
            var batches = new HashSet<string>();
            for (int offset = 0; ; )
            {
                var page = await QueryAsync(new("history", Offset: offset), ct);
                if (page.History is not { Length: > 0 } runs) break;
                foreach (var run in runs)
                {
                    if (!batches.Add(run.Batch) || run.Finished?.LocalDateTime < start) continue;
                    if (!_completed.TryGetValue(run.Batch, out var data))
                    {
                        data = await ReadBatchAsync(run.Batch, ct);
                        if (run.Finished.HasValue) _completed[run.Batch] = data;
                    }
                    rows.AddRange(data.Where(row => row.CompletedAt >= start && row.CompletedAt.Date <= through));
                }
                if (!page.More || runs.All(run => run.Started.LocalDateTime < start)) break;
                offset += runs.Length;
            }
            StatsRuns = rows.OrderBy(r => r.CompletedAt).ToArray();
            StatsThrough = through;
            HasStatsTimeline = true;
            StatsUpdated?.Invoke();
        }
        catch (Exception error)
        {
            if (_disposed) return;
            FailureLog.Write("workspace.stats-read", error, localOnly: true);
            if (!_disposed) StatsRefreshFailed?.Invoke();
        }
        finally { _loading = false; }
    }
    private async Task<RuntimeStatsRun[]> ReadBatchAsync(string batch, CancellationToken ct)
    {
        var rows = new List<RuntimeStatsRun>();
        do
        {
            var result = await QueryAsync(new("stats-page", Target: batch, Offset: rows.Count), ct);
            if (result.Activity is not { Length: > 0 } activity) break;
            foreach (var item in activity)
            {
                string status = item.State switch { "completed" => "已完成", "failed" => "失败", "timeout" => "已超时", "stopped" => "已停止", _ => "待核实" };
                rows.Add(new RuntimeStatsRun(Label(item.Channel), item.At.LocalDateTime, new RuntimeRecord
                {
                    TaskName = item.Name, ElapsedSeconds = Math.Max(0, (item.DurationMs.GetValueOrDefault() + 500) / 1000),
                    TaskIndex = item.Index, SessionId = batch, Status = status
                }) { Channel = item.Channel });
            }
            if (!result.More) break;
        } while (true);
        return rows.ToArray();
    }
    internal async Task ShowErrorsAsync(XamlRoot root, RuntimeStatsRun run)
    {
        if (_showing || _disposed) return;
        _showing = true;
        var lease = Guid.NewGuid();
        var batch = run.Record.SessionId;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            var text = new TextBlock { Text = "正在查询此通道的批次异常…", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var dialog = new ContentDialog { XamlRoot = root, Title = run.Source + " · 批次异常与警告", CloseButtonText = "关闭",
                Content = new ScrollViewer { Content = text, MaxHeight = 460 } };
            var reading = ReadAsync();
            try { await dialog.ShowAsync(); }
            finally { wait.Cancel(); await reading; }
            async Task ReadAsync()
            {
                try
                {
                    var rows = new List<string>();
                    for (int offset = 0; ; )
                    {
                        var response = await QueryAsync(new("findings", Target: batch, Lease: lease, Offset: offset), wait.Token);
                        var view = response.Findings!;
                        if (view.Phase == "analyzing") { await Task.Delay(800, wait.Token); continue; }
                        rows.AddRange(view.Rows.Where(r => r.Channel == run.Channel).Select(r => $"{r.Time} · {r.Task} · {r.Text}"));
                        if (!response.More || view.Rows.Length == 0) break;
                        offset += view.Rows.Length;
                    }
                    text.Text = rows.Count == 0 ? "此通道暂无异常日志，执行状态以时间线记录为准。" : string.Join(Environment.NewLine, rows);
                }
                catch (Exception error)
                {
                    if (wait.IsCancellationRequested) return;
                    FailureLog.Write("workspace.stats-errors", error, batch, localOnly: true);
                    if (!wait.IsCancellationRequested) text.Text = "暂时无法读取批次异常，请检查工作区状态。";
                }
            }
        }
        catch (Exception error) { FailureLog.Write("workspace.stats-dialog", error, batch, localOnly: true); }
        finally
        {
            _showing = false;
            try { await client.SendAsync(new("release-findings", Target: batch, Lease: lease), epoch); }
            catch (Exception error) { FailureLog.Write("workspace.stats-release", error, batch, localOnly: true); }
        }
    }
    public void ReleaseUnusedTimeline() => _completed.Clear();
    public IReadOnlyList<string> CaptureStatsPageSourceLabels() => StatsRuns.Select(r => r.Source).Distinct().ToArray();
    public TaskLogArchiveReplay.Source[] CaptureStatsTimelineArchiveSources() => [];
    public StatsTimelineLogSource CaptureStatsTimelineLogSource(string source, string taskName, string errorChannel, string? screenshotPath) => default;
    public void OpenDirectory(string path) => AppendLog("[工作区] 不支持打开普通程序的数据目录。");
    public void Dispose()
    {
        _disposed = true;
        _poll.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
