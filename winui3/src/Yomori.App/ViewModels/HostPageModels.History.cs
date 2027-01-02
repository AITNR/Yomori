using System.Collections.ObjectModel;
using System.IO;
using Windows.Storage;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : ILogsPage, IStatsPage, INotificationDetails
{
    private Guid _historyEpoch, _historyDisplayedEpoch;
    private Cursor? _historyPosition;
    private long _historyLocation;
    private string? _historyPinned, _historyBatch;
    private CancellationTokenSource _historyLifetime = new();
    private readonly LogDisplayWindow<LogLineView> _historyLines = new(1000, _ => true, (text, level) => new(text, level));
    private ReadOnlyObservableCollection<LogLineView>? _historyProjection;
    private string _historyFilter = "all";
    private int _historyViews;
    private bool _historyReading, _historyNext;
    private ScriptLine[] _historyScripts = [];
    private ActivityInfo[] _historyEvents = [];
    private WeakReference<string[]>? _historyUndo;
    private string? _historyState;
    private CancellationTokenSource? _historyLogView;
    internal string? PinnedHistoryBatch => _historyPinned;

    partial void RefreshHistory()
    {
        var view = _session.Connected ? Current : null;
        var epoch = view?.Position.Epoch ?? Guid.Empty;
        if (epoch != _historyEpoch)
        {
            _historyLifetime.Cancel();
            _historyLifetime.Dispose();
            _historyLifetime = new();
            _historyEpoch = epoch;
            _historyPosition = null;
            _historyLocation++;
            _historyCompleted.Clear();
            _historyLegacy = null;
            HistoryLegacyText = "";
            _historyStatsReady = false;
            _historyStats = [];
            _historyNoticesCurrent = false;
            if (epoch != Guid.Empty)
            {
                if (epoch != _historyDisplayedEpoch)
                {
                    HistoryResetLog();
                    _historyDisplayedEpoch = epoch;
                    Notify(nameof(PinnedHistoryBatch));
                }
                _historyStatsUpdated?.Invoke();
            }
        }
        if (view == null)
        {
            if (_historyStatsAttached) _historyStatsFailed?.Invoke();
            return;
        }
        if (view.Position == _historyPosition && _historyDay == DateTime.Today)
        {
            if (!_historyNoticesCurrent && !_historyNoticesReading) HistoryRefreshNotices();
            return;
        }
        _historyPosition = view.Position;
        _historyDay = DateTime.Today;
        HistoryRefreshNotices();
        if (_historyViews > 0) HistoryRefreshLogs();
        if (_historyStatsAttached) HistoryRefreshStats();
    }

    private HistoryReader HistoryBackend()
    {
        var epoch = _historyEpoch;
        if (!HistoryCurrent(epoch)) throw new InvalidOperationException("请先重新接入后台。");
        return new(epoch, async (command, ct) =>
        {
            if (!HistoryCurrent(epoch)) throw new OperationCanceledException(ct);
            // Stop between exchanges. Cancelling a shared pipe read would also
            // disconnect other pages using this session.
            var reply = command.Method is "findings" or "release-findings"
                ? await _session.SendForEpochAsync(command, epoch)
                : await _session.QueryAsync(command);
            if (!HistoryCurrent(epoch)) throw new OperationCanceledException(ct);
            return reply;
        });
    }

    private bool HistoryCurrent(Guid epoch) => !_detached && epoch != Guid.Empty && _session.Connected &&
        epoch == _historyEpoch && epoch == Current?.Position.Epoch;

    public Task LocateRunAsync(Guid runId) => LocateRunAsync(runId, CancellationToken.None);

    internal async Task LocateRunAsync(Guid runId, CancellationToken ct)
    {
        var request = ++_historyLocation;
        var batch = runId.ToString("N");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _historyLifetime.Token);
        try
        {
            var reply = await HistoryBackend().ReadAsync(new("activity", Target: batch), lifetime.Token);
            if (request != _historyLocation || _detached || lifetime.IsCancellationRequested) return;
            if (reply.Run?.Batch != batch || runId == Guid.Empty) throw new InvalidOperationException();
            HistorySelect(batch);
            Navigate("logs");
        }
        catch (Exception)
        {
            if (request == _historyLocation && !lifetime.IsCancellationRequested && HistoryCurrent(_historyEpoch))
                FailureLog.Write("history.locate-run", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            if (request == _historyLocation && !ct.IsCancellationRequested) Report("未能定位此批次，请检查后台连接或通知是否已过期。");
        }
    }

    internal void FollowLatestHistory() { _historyLocation++; HistorySelect(null); }
    private void HistorySelect(string? batch)
    {
        if (_historyPinned != batch)
        {
            _historyPinned = batch;
            Notify(nameof(PinnedHistoryBatch));
            HistoryResetLog();
        }
        if (_historyViews > 0) HistoryRefreshLogs();
    }

    internal async Task<RunInfo[]> BrowseHistoryAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _historyLifetime.Token);
        return await HistoryBackend().HistoryAsync(null, lifetime.Token);
    }

    private void HistoryResetLog()
    {
        _historyLogView?.Cancel();
        _historyLines.ClearWithUndo();
        _historyScripts = [];
        _historyEvents = [];
        _historyBatch = _historyState = null;
        _historyUndo = null;
    }

    ReadOnlyObservableCollection<LogLineView> ILogsPage.FilteredLogLines => _historyProjection ??= new(_historyLines.Filtered);
    string ILogsPage.LogLevelFilter
    {
        get => _historyFilter;
        set { _historyFilter = value; _historyLines.Filter(value); }
    }
    void ILogsPage.AttachLogPage()
    {
        _historyLines.Attach();
        if (++_historyViews == 1) HistoryRefreshLogs();
    }
    void ILogsPage.DetachLogPage()
    {
        if (_historyViews == 0) return;
        _historyLines.Detach();
        if (--_historyViews == 0) { _historyLogView?.Cancel(); _historyUndo = null; }
    }
    string[] ILogsPage.ClearLogsWithUndo()
    {
        var saved = _historyLines.ClearWithUndo();
        if (saved.Length != 0) _historyUndo = new(saved);
        return saved;
    }
    void ILogsPage.RestoreClearedLogs(IEnumerable<string> lines)
    {
        if (_historyUndo == null || !_historyUndo.TryGetTarget(out var saved) || !ReferenceEquals(lines, saved)) return;
        _historyUndo = null;
        _historyLines.Restore(lines);
    }
    void ILogsPage.OpenDirectory(string path) => _ = HistoryOpenFolderAsync();
    void IStatsPage.OpenDirectory(string path) => _ = HistoryOpenFolderAsync();
    void IStatsPage.AppendLog(string message) => Report(message);
    void INotificationDetails.AppendLog(string message) => Report(message);

    private async Task HistoryOpenFolderAsync()
    {
        try
        {
            var epoch = _historyEpoch;
            var reply = await HistoryBackend().ReadAsync(new("history-folder"), _historyLifetime.Token);
            var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Yomori", "HostWorkspaces", _session.WorkspaceId.ToString("N"), "logs");
            if (!string.Equals(expected, reply.ObjectId, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            var folder = await StorageFolder.GetFolderFromPathAsync(expected);
            if (!HistoryCurrent(epoch)) return;
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder)) throw new InvalidOperationException();
        }
        catch (Exception)
        {
            if (HistoryCurrent(_historyEpoch))
                FailureLog.Write("history.open-folder", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("无法打开当前后台的归档目录，请核对连接与目录权限。");
        }
    }

    private async void HistoryRefreshLogs()
    {
        if (_historyReading) { _historyNext = true; return; }
        _historyReading = true;
        try
        {
            do
            {
                _historyNext = false;
                using var page = CancellationTokenSource.CreateLinkedTokenSource(_historyLifetime.Token);
                _historyLogView = page;
                try
                {
                    var batch = _historyPinned ?? (Current?.Active ?? Current?.Latest)?.Batch;
                    if (batch == null) continue;
                    var reader = HistoryBackend();
                    RunInfo? run = null;
                    var events = await reader.RowsAsync(new("activity", Target: batch), reply =>
                    {
                        run = reply.Run;
                        return reply.Activity;
                    }, page.Token);
                    var scripts = await reader.RowsAsync(new("script-lines", Target: batch), r => r.Lines, page.Token);
                    if (page.IsCancellationRequested || run == null || batch != (_historyPinned ?? (Current?.Active ?? Current?.Latest)?.Batch)) continue;
                    if (_historyBatch != batch)
                    {
                        _historyBatch = batch;
                        _historyState = null;
                        _historyScripts = [];
                        _historyEvents = [];
                        _historyLines.Append("[批次] " + HistoryReader.Describe(run));
                    }
                    foreach (var row in events.Skip(HistoryReader.NewStart(_historyEvents, events))) _historyLines.Append(HistoryReader.Format(row));
                    foreach (var row in scripts.Skip(HistoryReader.NewStart(_historyScripts, scripts))) _historyLines.Append(HistoryReader.Format(row));
                    if (_historyState != null && _historyState != run.State) _historyLines.Append("[批次] " + HistoryReader.State(run.State));
                    _historyState = run.State;
                    _historyScripts = scripts;
                    _historyEvents = events;
                }
                catch (Exception)
                {
                    if (!page.IsCancellationRequested && HistoryCurrent(_historyEpoch))
                        FailureLog.Write("history.read-lines", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    if (!page.IsCancellationRequested) Report("暂时无法读取批次日志和任务事件，请刷新后重试。");
                }
                finally { _historyLogView = null; }
            } while (_historyNext && _historyViews > 0 && !_detached);
        }
        finally { _historyReading = false; }
    }
}
