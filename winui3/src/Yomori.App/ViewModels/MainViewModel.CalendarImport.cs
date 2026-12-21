using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal (CalendarDocument Document, string Summary) PreviewCalendarImport(
        CalendarDocument current,
        bool includeQueues)
    {
        ArgumentNullException.ThrowIfNull(current);
        var scopes = new List<CalendarImportScope>
        {
            new(TaskScopePlanner.LocalScopeId, Config.LocalExecutionEnabled),
        };
        foreach (var channel in Config.Rdp.Channels)
        {
            if (channel is null || string.IsNullOrWhiteSpace(channel.Id)) continue;
            scopes.Add(new CalendarImportScope(channel.Id, channel.Enabled));
        }

        var legacy = DailyPlans.Read();
        var preview = CalendarImport.Preview(
            current,
            Tasks,
            legacy,
            scopes,
            includeQueues,
            DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local));
        return (preview.Document, preview.Summary);
    }

    internal bool HasLegacyImportData()
    {
        try
        {
            var legacy = DailyPlans.Read();
            static bool HasChannels(DailySchedule? schedule) =>
                schedule?.Channels?.Any(choice => choice is not null) == true;
            if (legacy.Week.Any(HasChannels) || (legacy.Days?.Count ?? 0) > 0 ||
                (legacy.Runs?.Count ?? 0) > 0)
                return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.legacy-check", error, level: FailureLog.Level.Warning);
            return true;
        }
        return Tasks.Any(task => task is not null && !task.IsFinishTask &&
            (task.IsScriptTask || task.IsWaitTask));
    }

    internal void BackupCalendarImport()
    {
        CalendarImport.Backup(
            _configManager.ConfigPath,
            Path.Combine(AppPaths.BaseDir, CalendarImport.LegacyCalendarFileName),
            Path.Combine(AppPaths.BaseDir, CalendarImport.CalendarFileName),
            Path.Combine(AppPaths.BaseDir, "backups", "calendar-import"),
            DateTimeOffset.Now);
    }
}
