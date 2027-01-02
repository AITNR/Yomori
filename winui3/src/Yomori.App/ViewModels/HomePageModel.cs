using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Yomori.ViewModels;

internal sealed class BooleanSettingsModel(Func<SettingsReadOnlySnapshot> read,
    Func<bool> calendar, Func<SetSettingsBooleanCommand, SetSettingsBooleanResult> submit)
{
    internal SettingsReadOnlySnapshot SettingsSnapshot => read();
    internal bool CalendarModeActive => calendar();
    internal SetSettingsBooleanResult SetSettingsBoolean(SetSettingsBooleanCommand command) => submit(command);
}

// Binding surface for HomePage. No live sessions, config collections or editable task references.
public sealed class HomePageModel : INotifyPropertyChanged
{
    private readonly IHomePageSource _host;
    private readonly BooleanSettingsModel? _preferences;
    internal bool IsWorkspace => _preferences == null;
    private BooleanSettingsModel Preferences => _preferences ?? throw new InvalidOperationException("请通过工作区设置修改选项。");

    internal HomePageModel(IHomePageSource host, BooleanSettingsModel? settings) => (_host, _preferences) = (host, settings);

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add => _host.PropertyChanged += value;
        remove => _host.PropertyChanged -= value;
    }
    internal event EventHandler? ChannelMenuChanged
    {
        add => _host.ChannelMenuChanged += value;
        remove => _host.ChannelMenuChanged -= value;
    }
    public bool CanStart => _host.CanStart;
    internal bool CanPause => _host.CanPause;
    internal bool IsRunning => _host.IsRunning;
    internal string StatsAverageText => _host.StatsAverageText;
    internal string PanelCurrentTask => _host.PanelCurrentTask;
    internal string PanelProgressText => _host.PanelProgressText;
    internal string WindowWallpaperPath => _host.WindowWallpaperPath;
    internal bool HasHomeChannels => _host.HasHomeChannels;
    internal double ProgressFraction
    {
        get
        {
            var (done, total) = _host.CaptureProgress();
            return total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : 0d;
        }
    }

    internal IDisposable WatchHomeChannels(Action changed) => _host.WatchHomeChannels(changed);
    internal IReadOnlyList<HomeChannelView> CaptureHomeChannels() => _host.CaptureHomeChannels();
    internal HomeCalendarView CaptureHomeCalendar() => _host.CaptureHomeCalendar();
    internal bool CalendarModeActive => IsWorkspace || Preferences.CalendarModeActive;
    internal SettingsReadOnlySnapshot SettingsSnapshot => Preferences.SettingsSnapshot;
    internal SetSettingsBooleanResult SetSettingsBoolean(SetSettingsBooleanCommand command) =>
        Preferences.SetSettingsBoolean(command);
    internal void Navigate(string target) => _host.Navigate(target);
    internal void Start() => _host.Start();
    internal void Pause() => _host.Pause();
    internal void Resume() => _host.Resume();
}
