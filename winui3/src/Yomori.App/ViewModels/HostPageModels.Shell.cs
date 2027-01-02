using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using static Yomori.ViewModels.HostShellProjection;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : IWindowShell, IHomePageSource
{
    private event Action? ShellStartRequested, ShellChannelsChanged;
    private event EventHandler? ShellSessionsChanged, ShellMenuChanged;
    private event EventHandler<string>? ShellNavigation;
    private HomeChannelView[] _shellChannels = [];
    private HomeCalendarView _shellCalendar = new(0, []);
    private WindowSessionRow[] _shellRows = [];
    private string _shellTask = "", _shellAverage = "—";
    private ActivityInfo[] _shellActivity = [];
    private (Guid Epoch, string? Batch) _shellActivityKey;
    private (Guid Epoch, string? Batch, DateTimeOffset? Finished) _shellHistoryKey;
    private Cursor? _shellReadPosition;
    private Snapshot? _shellPublished;
    private bool _shellReading, _shellBusy;
    private readonly Dictionary<string, object?> _shellValues = [];
    private IWindowRunPanel ShellPanel => this;
    private RunInfo? ShellRun => Current?.Active ?? Current?.Latest;
    private ChannelRun[] ShellActiveLanes => Lanes(Current?.Active);
    internal bool ShellWritable => _session.Connected && !_session.HasPending &&
        Current is { Maintenance: false, Unresolved: null, Profile: not null };
    private bool ShellStopAvailable => !_detached && _session.Connected && SameRun(_shellPublished, Current);
    private bool ShellControllable => !_shellBusy && ShellStopAvailable;
    private bool ShellCanStart => ShellWritable && !_shellBusy && Current?.Active == null &&
        Current?.Profile?.Policy?.WizardPending != true && Current?.TodayKey != null && !((ISkydivePage)this).SkyBusy;

    event Action? IWindowRunPanel.CalendarStartRequested { add => ShellStartRequested += value; remove => ShellStartRequested -= value; }
    event EventHandler? IWindowRunPanel.SessionsChanged { add => ShellSessionsChanged += value; remove => ShellSessionsChanged -= value; }
    event EventHandler? IWindowShell.ChannelMenuChanged { add => ShellMenuChanged += value; remove => ShellMenuChanged -= value; }
    event EventHandler? IHomePageSource.ChannelMenuChanged { add => ShellMenuChanged += value; remove => ShellMenuChanged -= value; }
    event EventHandler<string>? IWindowShell.RequestNavigation { add => ShellNavigation += value; remove => ShellNavigation -= value; }
    internal void Navigate(string page) => ShellNavigation?.Invoke(this, page);
    void IHomePageSource.Navigate(string target) => Navigate(target);
    IDisposable IHomePageSource.WatchHomeChannels(Action changed) => WatchShellChannels(changed);
    IDisposable IWindowShell.WatchWindowChannels(Action changed) => WatchShellChannels(changed);
    private IDisposable WatchShellChannels(Action changed)
    {
        ShellChannelsChanged += changed;
        return new ShellSubscription(() => ShellChannelsChanged -= changed);
    }
    private sealed class ShellSubscription(Action remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }

    bool IHomePageSource.CanStart => ShellCanStart;
    bool IHomePageSource.CanPause => ShellPanel.CanPause;
    bool IHomePageSource.IsRunning => ShellPanel.IsRunning;
    bool IHomePageSource.HasHomeChannels => _shellChannels.Length > 0;
    string IHomePageSource.StatsAverageText => _shellAverage;
    string IHomePageSource.PanelCurrentTask => _shellTask;
    string IHomePageSource.PanelProgressText => ShellPanel.PanelProgressText;
    string IHomePageSource.WindowWallpaperPath => ((IWindowShell)this).WindowWallpaperPath;
    IReadOnlyList<HomeChannelView> IHomePageSource.CaptureHomeChannels() => _shellChannels;
    HomeCalendarView IHomePageSource.CaptureHomeCalendar() => _shellCalendar;
    (long Done, long Total) IHomePageSource.CaptureProgress() => (_shellRows.LongCount(s => s.CompletionReported), _shellRows.LongLength);
    void IHomePageSource.Start() => ShellPanel.Start();
    void IHomePageSource.Pause() => ShellPanel.Pause();
    void IHomePageSource.Resume() => ShellPanel.Resume();

    bool IWindowRunPanel.CanStart => ShellCanStart;
    bool IWindowRunPanel.CanPause => ShellControllable && ShellActiveLanes.Any(CanPause);
    bool IWindowRunPanel.CanResume => ShellControllable && ShellActiveLanes.Any(CanResume);
    bool IWindowRunPanel.CanStop => ShellStopAvailable && ShellActiveLanes.Any(c => c.Finished == null && c.State != "stopping");
    bool IWindowRunPanel.IsRunning => Current?.Active != null;
    bool IWindowRunPanel.IsRunFocus => ShellPanel.IsRunning;
    string IWindowRunPanel.CurrentTaskDisplay => _shellTask;
    string IWindowRunPanel.PanelCurrentTask => _shellTask;
    string IWindowRunPanel.PanelProgressText => _shellRows.Length == 0 ? "—" :
        $"通道 {_shellRows.Count(r => r.CompletionReported)} / {_shellRows.Length}";
    string IWindowRunPanel.PanelElapsedText => ShellRun is { } run ? FormatHelper.FormatSeconds(
        (long)Math.Max(0, ((run.Finished ?? DateTimeOffset.Now) - run.Started).TotalSeconds)) : "—";
    string IWindowRunPanel.PanelStatusText => !_session.Connected ? _session.Status :
        Current?.Maintenance == true ? "维护中" : Current?.Unresolved != null ? "结果待核对" :
        ShellActiveLanes.Any(CanResume) ? (ShellActiveLanes.Any(CanPause) ? "部分暂停" : "已暂停") : Label(ShellRun?.State);
    private string[] ShellProblems => Lanes(ShellRun).Where(c => Abnormal(c.State))
        .Select(c => $"{Name(Current, c.Channel)} · {c.Reason ?? Label(c.State)}").ToArray();
    bool IWindowRunPanel.PanelHasAbnormal => Current?.Unresolved != null || Abnormal(ShellRun?.State) || ShellProblems.Length != 0;
    string IWindowRunPanel.PanelAbnormalReason => Current?.Unresolved != null ? "存在待核对的执行结果" :
        ShellProblems.FirstOrDefault() ?? ShellRun?.Reason ?? (Abnormal(ShellRun?.State) ? Label(ShellRun?.State) : "");
    string IWindowRunPanel.PanelAbnormalMoreText => ShellProblems.Length > 1 ? $"另有 {ShellProblems.Length - 1} 路异常" : "";
    string IWindowRunPanel.PanelAbnormalDetail => ShellProblems.Length == 0 ? ShellPanel.PanelAbnormalReason : string.Join(Environment.NewLine, ShellProblems);
    IReadOnlyList<WindowSessionRow> IWindowRunPanel.CaptureSessions() => _shellRows;
    IReadOnlyList<ChannelScope> IWindowRunPanel.ChannelScopes => Current?.Profile is { } profile ?
        [new() { Id = "", IsLocal = true, Name = "本机", Enabled = profile.Local },
         .. profile.Channels.Select(c => new ChannelScope { Id = c.Id, Name = Name(Current, c.Id), Enabled = c.Enabled })] : [];
    List<(string Id, string Name, string Tooltip)> IWindowShell.CaptureChannelMenuEntries() =>
        _shellChannels.Select(c => (c.Id, c.DisplayName, c.DisplayName + (c.Connected ? " · 已连接" :
            c.Connecting ? " · 连接中" : c.LoginPending ? " · 等待登录" : c.Enabled ? " · 未连接" : " · 已停用"))).ToList();

    private void ShellChanged(string name, object? value)
    {
        if (_shellValues.TryGetValue(name, out var previous) && Equals(previous, value)) return;
        _shellValues[name] = value;
        Notify(name);
    }
    private void RefreshShellControls()
    {
        ShellChanged(nameof(ShellWritable), ShellWritable);
        ShellChanged(nameof(IWindowRunPanel.CanStart), ShellCanStart);
        ShellChanged(nameof(IWindowRunPanel.CanPause), ShellPanel.CanPause);
        ShellChanged(nameof(IWindowRunPanel.CanResume), ShellPanel.CanResume);
        ShellChanged(nameof(IWindowRunPanel.CanStop), ShellPanel.CanStop);
    }
    partial void RefreshShell()
    {
        var view = Current;
        _shellPublished = view;
        var channels = (view?.Profile?.Channels ?? []).Select(c =>
        {
            var surface = view?.Surfaces?.FirstOrDefault(s => s.Channel == c.Id);
            bool online = _session.Connected && surface?.State is "connected" or "presenting";
            bool ax = surface?.Mode is "mstscax" or "mstscax_capture";
            bool loggedIn = online && ax && surface!.LoggedIn;
            return new HomeChannelView(c.Id, Name(view, c.Id), c.Enabled, online && (!ax || loggedIn),
                online && ax && !loggedIn, _session.Connected && surface?.State is "starting" or "connecting" or "authorizing" or "waiting-frame", loggedIn);
        }).ToArray();
        if (!_shellChannels.SequenceEqual(channels))
        {
            _shellChannels = channels;
            ShellChannelsChanged?.Invoke();
        }
        var calendar = view == null ? (0, Array.Empty<string>()) : Calendar(view);
        if (_shellCalendar.Count != calendar.Item1 || !_shellCalendar.Rows.SequenceEqual(calendar.Item2))
        {
            _shellCalendar = new(calendar.Item1, calendar.Item2);
            ShellMenuChanged?.Invoke(this, EventArgs.Empty);
        }
        var key = (view?.Position.Epoch ?? Guid.Empty, ShellRun?.Batch);
        if (_shellActivityKey != key) { _shellActivity = []; _shellActivityKey = key; }
        RefreshShellRows();
        RefreshShellControls();
        ShellChanged(nameof(IWindowRunPanel.IsRunning), ShellPanel.IsRunning);
        ShellChanged(nameof(IWindowRunPanel.PanelStatusText), ShellPanel.PanelStatusText);
        ShellChanged(nameof(IWindowRunPanel.PanelHasAbnormal), ShellPanel.PanelHasAbnormal);
        ShellChanged(nameof(IWindowShell.WindowWallpaperPath), ((IWindowShell)this).WindowWallpaperPath);
        ShellChanged(nameof(IWindowShell.CaptureAppearance), ((IWindowShell)this).CaptureAppearance());
        ShellChanged(nameof(IWindowShell.SidebarCollapsed), ((IWindowShell)this).SidebarCollapsed);
        if (!_session.Connected) _shellReadPosition = null;
        else if (view != null && !_shellReading && _shellReadPosition != view.Position)
            _ = ReadShellDetailsAsync(view);
    }
    private void RefreshShellRows()
    {
        string TaskFor(string channel) => _shellActivity.FirstOrDefault(a => a.Channel == channel && a.Child == null)
            is { State: "started" or "running" } task ? task.Name : "";
        var rows = Lanes(ShellRun).Select(c => new WindowSessionRow(Name(Current, c.Channel), c.Finished.HasValue ? 1 : 0, 1,
            CanResume(c) ? "已暂停" : Label(c.State), ShellPanel.IsRunning && !c.Finished.HasValue, !_session.Connected,
            c.Finished.HasValue ? "" : TaskFor(c.Channel), c.State, c.Finished.HasValue)).ToArray();
        _shellTask = rows.FirstOrDefault(r => r.IsActive && r.TaskDisplay.Length > 0).TaskDisplay ?? "";
        if (!_shellRows.SequenceEqual(rows))
        {
            _shellRows = rows;
            ShellSessionsChanged?.Invoke(this, EventArgs.Empty);
        }
        ShellChanged(nameof(IWindowRunPanel.PanelCurrentTask), _shellTask);
        ShellChanged(nameof(IWindowRunPanel.PanelProgressText), ShellPanel.PanelProgressText);
    }

    // Read-only requests share the session. Never render an old reply into a new batch or Host.
    private async Task ReadShellDetailsAsync(Snapshot basis)
    {
        _shellReading = true;
        _shellReadPosition = basis.Position;
        bool CurrentEpoch() => !_detached && _session.Connected && Current?.Position.Epoch == basis.Position.Epoch;
        try
        {
            if (basis.Active is { } active)
            {
                var reply = await _session.QueryAsync(new("activity", Target: active.Batch));
                if (!CurrentEpoch() || Current?.Active?.Batch != active.Batch) return;
                if (reply.Error != null || reply.Run?.Batch != active.Batch || reply.Position.Epoch != basis.Position.Epoch)
                    throw new InvalidOperationException("读取批次进度失败。");
                _shellActivity = reply.Activity ?? [];
                RefreshShellRows();
            }
            var history = (basis.Position.Epoch, basis.Latest?.Batch, basis.Latest?.Finished);
            if (_shellHistoryKey == history) return;
            var result = await _session.QueryAsync(new("history"));
            if (!CurrentEpoch() || Current?.Latest?.Batch != basis.Latest?.Batch) return;
            if (result.Error != null || result.Position.Epoch != basis.Position.Epoch) throw new InvalidOperationException("读取耗时失败。");
            var done = (result.History ?? []).Where(r => r.State == "completed" && r.Finished >= r.Started).ToArray();
            _shellAverage = done.Length == 0 ? "—" : FormatHelper.FormatSeconds((long)done.Average(r => (r.Finished!.Value - r.Started).TotalSeconds));
            _shellHistoryKey = history;
            ShellChanged(nameof(IHomePageSource.StatsAverageText), _shellAverage);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (CurrentEpoch()) FailureLog.Write("window.read-activity", error, localOnly: true, coalesce: true);
        }
        finally
        {
            _shellReading = false;
            if (!_detached && _session.Connected && Current is { } latest && _shellReadPosition != latest.Position)
                _ = ReadShellDetailsAsync(latest);
        }
    }
}
