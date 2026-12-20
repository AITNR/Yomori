using System;
using System.Collections.Generic;
using System.IO;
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
