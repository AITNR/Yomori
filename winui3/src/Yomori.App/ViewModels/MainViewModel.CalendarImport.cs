using System.IO;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    QueueUpgradeResult ILegacyCalendarPage.ImportHistoricalQueue(string path, long expectedRevision, QueueIdentityDecisions? choices)
    {
        if (IsRunning || IsRdpBusy || _applyingConfig || _savingChannelRemoval || _channelChangeBlocked ||
            _configManager.StartupQueueUpgrade?.Complete == false || StartPending || ScriptTransferGate.BlocksStart ||
            CalendarPlans.Read().Revision != expectedRevision)
            return new(false, false, null, new[] { "运行、草稿或编排修订已变化，未导入。" });
        var result = LegacyQueueRetirement.ImportSelected(path, _configManager.ConfigPath, CalendarPlans,
            CaptureImportScopes().ToList(), DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local), expectedRevision, choices);
        if (result.Complete) RefreshCalendarClock();
        return result;
    }

    QueueUpgradeResult? ILegacyCalendarPage.PendingQueueMigration => _configManager.StartupQueueUpgrade is { Complete: false } pending ? pending : null;
    QueueIdentityView? ILegacyCalendarPage.InspectQueueIdentities(string? selectedFile)
    {
        string? file = selectedFile;
        if (file is null && _configManager.StartupQueueUpgrade is { Complete: false, Backup: string backup })
            file = Path.Combine(backup, "config.v1.json");
        if (file is null) return null;
        return LegacyQueueIdentity.Inspect(LegacyQueueSource.Capture(file), CalendarPlans.Read());
    }

    QueueUpgradeResult ILegacyCalendarPage.ResolveInstalledQueue(QueueIdentityDecisions choices)
    {
        if (IsRunning || StartPending || IsRdpBusy || _applyingConfig || ScriptTransferGate.BlocksStart)
            return new(false, false, null, new[] { "当前正在执行或保存，未修改迁移决定。" });
        var result = _configManager.ResolveStartupQueue(choices);
        if (result.Complete)
        {
            // This process still carries its original channel/settings snapshot. Do not dispatch or write it back.
            _channelChangeBlocked = true;
            UpdateCalendarClockTimer();
        }
        return result;
    }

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
