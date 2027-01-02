using System.ComponentModel;
using Yomori.Contracts;
using Yomori.Helpers;

namespace Yomori.ViewModels;

// Snapshot-only. Navigation returns to the matching workspace controls, never a local executor.
internal sealed class WorkspaceHomeSource(Action<string> navigate) : IHomePageSource
{
    private HomeChannelView[] _channels = [];
    private HomeCalendarView _calendar = new(0, Array.Empty<string>());
    private (long Done, long Total) _progress;
    private event Action? ChannelsChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ChannelMenuChanged;
    public bool CanStart { get; private set; }
    public bool CanPause => false;
    public bool IsRunning { get; private set; }
    public string StatsAverageText { get; private set; } = "—";
    public string PanelCurrentTask { get; private set; } = "";
    public string PanelProgressText => $"通道 {_progress.Done} / {_progress.Total}";
    public string WindowWallpaperPath => "";
    public bool HasHomeChannels => _channels.Length != 0;
    public (long Done, long Total) CaptureProgress() => _progress;
    public IReadOnlyList<HomeChannelView> CaptureHomeChannels() => _channels;
    public HomeCalendarView CaptureHomeCalendar() => _calendar;
    public IDisposable WatchHomeChannels(Action changed)
    {
        ChannelsChanged += changed;
        return new Subscription(() => ChannelsChanged -= changed);
    }
    private sealed class Subscription(Action remove) : IDisposable { public void Dispose() => remove(); }
    public void Navigate(string target) => navigate(target);
    public void Start() => navigate("date-orchestration");
    public void Pause() => navigate("running");
    public void Resume() => navigate("running");

    internal void Update(Snapshot view, string[] captions, RunInfo[] history, ActivityInfo[] activity)
    {
        var surfaces = view.Surfaces ?? [];
        var channels = (view.Profile?.Channels ?? []).Select(c =>
        {
            var surface = surfaces.FirstOrDefault(s => s.Channel == c.Id);
            bool connected = surface?.State is "connected" or "presenting";
            bool ax = surface?.Mode is "mstscax" or "mstscax_capture";
            bool loggedIn = ax && connected && surface!.LoggedIn;
            return new HomeChannelView(c.Id, string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name, c.Enabled,
                connected && (!ax || loggedIn), ax && connected && !loggedIn,
                surface?.State is "starting" or "authorizing" or "connecting" or "waiting-frame", loggedIn);
        }).ToArray();
        bool changed = !_channels.SequenceEqual(channels);
        _channels = channels;
        _calendar = new(captions.Length, captions);
        var finished = history.Where(r => r.Finished.HasValue && r.State == "completed").ToArray();
        StatsAverageText = finished.Length == 0 ? "—" : FormatHelper.FormatSeconds((long)Math.Max(0,
            finished.Average(r => (r.Finished!.Value - r.Started).TotalSeconds)));
        var running = view.Active;
        var lanes = running?.Channels ?? [];
        IsRunning = running != null;
        CanStart = !IsRunning && !view.Maintenance && !view.Unresolved.HasValue;
        _progress = (lanes.LongCount(c => c.Finished.HasValue), running == null ? 0 : Math.Max(1, lanes.Length));
        PanelCurrentTask = running == null ? "" : view.Latest?.Batch == running.Batch && activity.FirstOrDefault() is { State: "started" } last
            ? last.Name : "正在执行时段 " + (view.Today.FirstOrDefault(s => s.Id == running.Slot)?.Time ?? "手动安排");
        PropertyChanged?.Invoke(this, new(nameof(CanStart)));
        if (changed) ChannelsChanged?.Invoke();
        else ChannelMenuChanged?.Invoke(this, EventArgs.Empty);
    }
}
