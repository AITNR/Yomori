using System.ComponentModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly record struct StartupPreference(bool Enabled, long Revision);
    internal readonly record struct StartupPreferenceCommand(bool Enabled, long ExpectedRevision, string RequestId);
    internal readonly record struct StartupPreferenceResult(StartupPreference Actual, bool Saved, bool RegistryRestored);
    private readonly object _startupPreferenceGate = new();
    private bool _startupPreferenceWatching;
    private long _startupPreferenceRevision;

    internal StartupPreference StartupSettings
    {
        get
        {
            lock (_startupPreferenceGate)
            {
                if (!_startupPreferenceWatching)
                {
                    _startupPreferenceWatching = true;
                    Config.PropertyChanged += OnStartupPreferenceChanged;
                }
                return new(Config.WindowsStartup, _startupPreferenceRevision);
            }
        }
    }

    private void OnStartupPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, Config) || args.PropertyName != nameof(AppConfig.WindowsStartup)) return;
        lock (_startupPreferenceGate) _startupPreferenceRevision++;
        Post(() => OnPropertyChanged(nameof(StartupSettings)));
    }

    internal StartupPreferenceResult SetStartupPreference(StartupPreferenceCommand command)
    {
        var current = StartupSettings;
        if (!_dispatcher.HasThreadAccess || string.IsNullOrWhiteSpace(command.RequestId) ||
            command.ExpectedRevision != current.Revision)
            return new(current, false, true);
        if (command.Enabled == current.Enabled) return new(current, true, true);

        WindowsStartupService.RegistrationEdit? registration = null;
        bool restored = true;
        var saved = TrySaveEdit("settings.windows-startup", command.RequestId, () =>
        {
            registration = new WindowsStartupService.RegistrationEdit();
            registration.ApplyChecked(command.Enabled);
            Config.WindowsStartup = command.Enabled;
        }, () =>
        {
            try { Config.WindowsStartup = current.Enabled; }
            finally
            {
                try { registration?.RestoreChecked(); }
                catch (Exception error)
                {
                    restored = false;
                    FailureLog.Write("settings.windows-startup-registry-rollback", error, command.RequestId,
                        level: FailureLog.Level.Warning);
                }
            }
        }, syncStartup: false); // The exact Windows registration was already handled above.
        OnPropertyChanged(nameof(StartupSettings));
        return new(StartupSettings, saved, restored);
    }
}
