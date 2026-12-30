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
    private readonly BooleanSettingsModel _settings;

    internal HomePageModel(IHomePageSource host, BooleanSettingsModel settings) => (_host, _settings) = (host, settings);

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
    internal string ScopeOwnerText => _host.ScopeOwnerText;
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

    internal IDisposable WatchHomeScopeTasks(Action changed) => _host.WatchHomeScopeTasks(changed);
    internal IDisposable WatchHomeChannels(Action changed) => _host.WatchHomeChannels(changed);
    internal IReadOnlyList<HomeChannelView> CaptureHomeChannels() => _host.CaptureHomeChannels();
    internal IReadOnlyList<HomeQuickTaskView> CaptureHomeQuickTasks() => _host.CaptureHomeQuickTasks();
    internal void ReleaseHomeQuickTasks() => _host.ReleaseHomeQuickTasks();
    internal HomeCalendarView CaptureHomeCalendar() => _host.CaptureHomeCalendar();
    internal bool SetHomeQuickTaskEnabled(Guid token, bool expected, bool desired, string correlation) =>
        _host.SetHomeQuickTaskEnabled(token, expected, desired, correlation);
    internal bool CalendarModeActive => _settings.CalendarModeActive;
    internal SettingsReadOnlySnapshot SettingsSnapshot => _settings.SettingsSnapshot;
    internal SetSettingsBooleanResult SetSettingsBoolean(SetSettingsBooleanCommand command) =>
        _settings.SetSettingsBoolean(command);
    internal void Navigate(string target) => _host.Navigate(target);
    internal void Start() => _host.Start();
    internal void Pause() => _host.Pause();
    internal void Resume() => _host.Resume();
}
