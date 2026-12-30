using System.IO;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private CalendarImportCommands? _imports;
    CalendarImportCommands ICalendarPage.Imports => _imports ??= new(
        CalendarPlans.Read, DailyPlans.Read, () => Tasks, CaptureImportScopes,
        () => DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local),
        () => !IsRunning && !StartPending && !_dailyStarting && !ScriptTransferGate.BlocksStart,
        BackupCalendarImport, CalendarPlans.SaveImport,
        () => { RefreshCalendarClock(); return !CalendarStoreUnavailable; });

    private IEnumerable<CalendarImportScope> CaptureImportScopes()
    {
        yield return new(TaskScopePlanner.LocalScopeId, Config.LocalExecutionEnabled);
        foreach (var channel in Config.Rdp.Channels)
        {
            if (channel is null || string.IsNullOrWhiteSpace(channel.Id)) continue;
            yield return new(channel.Id, channel.Enabled);
        }
    }

    private void BackupCalendarImport()
    {
        CalendarImport.Backup(
            _configManager.ConfigPath,
            Path.Combine(AppPaths.BaseDir, CalendarImport.LegacyCalendarFileName),
            Path.Combine(AppPaths.BaseDir, CalendarImport.CalendarFileName),
            Path.Combine(AppPaths.BaseDir, "backups", "calendar-import"),
            DateTimeOffset.Now);
    }
}
