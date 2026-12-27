using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Yomori.Models;
using Yomori.Services;
using Yomori.Views;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _headerStarting;
    private const string HeaderStartCaption = "今日安排";

    private void UpdateHeaderSpace()
    {
        // DIP units throughout. Centre the capsule where possible; on narrow windows
        // give the channel label less space before clipping any of the commands.
        var width = HeaderBarHost.ActualWidth;
        if (width <= 0) return;
        var right = HeaderRightCluster.ActualWidth + HeaderRightCluster.Margin.Right + 6;
        var left = HeaderBrand.ActualWidth + HeaderBrand.Margin.Left + 6;
        if (_headerDrive)
        {
            var room = Math.Clamp(width - left - right - 116, 206, 560);
            HeaderDriveGroup.Width = room;
            DriveProgress.MaxWidth = room < 275 ? 24 : room < 370 ? 48 : 74;
            DriveTargetLabel.Visibility = room < 390 ? Visibility.Collapsed : Visibility.Visible;
        }
        var commands = _headerDrive ? HeaderDriveGroup.Width : HeaderSubpageRunGroup.ActualWidth;
        left = Math.Max(left, Math.Min(right, width - right - commands - 200));
        var margin = new Thickness(left, 0, right, 0);
        if (!HeaderCenterCapsule.Margin.Equals(margin)) HeaderCenterCapsule.Margin = margin;
        // A change of position alone does not raise Capsule.SizeChanged.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => RefreshTitleBarPassthroughRegions());
    }

    private void ReportHeaderStart(CalendarExecutionScope scope, string message)
    {
        var title = PlanScopeLabel(scope);
        VM.AppendLog($"[今日安排][{title}] " + message);
        VM.Notifications.Add($"今日安排 · {title}", message, AppNotificationKinds.Info);
    }

    private async Task StartTodayFromHeaderAsync()
    {
        if (LegacyStartBlocked || !VM.CanStart) return;
        _headerStarting = true;
        var executionScope = _headerExecutionScope;
        try
        {
            SyncHeaderRunVisibility();
            var today = DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
            var page = ContentFrame.Content;
            var tag = _currentTag;
            var planner = page as DailyOrchestrationPage;
            var workspace = page as TaskWorkspacePage;
            var legacy = page as TasksPage;
            var selection = planner?.HeaderSelection(today);
            bool SameContext() => !_exiting && !_stopPending && !_scriptSettingsTransitionActive && !_legacyPageStarting &&
                _headerExecutionScope == executionScope && tag == _currentTag && ReferenceEquals(page, ContentFrame.Content) &&
                page is FrameworkElement { IsLoaded: true } &&
                (legacy is null || IsIndependentLegacyPage(legacy) && legacy.HeaderStartAvailable) &&
                today == DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local) &&
                (workspace is null || workspace.HeaderStartAvailable) &&
                (planner is null || (planner.HeaderStartAvailable && selection == planner.HeaderSelection(today)));

            if (!SameContext()) { ReportHeaderStart(executionScope, "页面尚未就绪或已变化，未启动。"); return; }
            var draft = TryGetScriptSettingsDraftTasksPage(out var pendingDraft) ? pendingDraft : null;
            // The legacy editor can have uncommitted quick-form edits even when its settings overlay is closed.
            draft = legacy ?? draft;
            if (draft is not null && (!await GuardScriptSettingsSaveAsync(draft) ||
                legacy is not null && (!legacy.HeaderDraftSaved || !VM.SaveConfig())))
            {
                ReportHeaderStart(executionScope, "草稿尚未保存，未启动。请先处理页面上的提示。");
                return;
            }
            var doc = VM.CalendarPlans.Read();
            bool StillCurrent() => SameContext() &&
                (legacy is not null ? legacy.HeaderDraftSaved :
                    workspace is not null ? workspace.HeaderDraftSaved : !TryGetScriptSettingsDraftTasksPage(out _)) &&
                (planner is null || planner.HeaderRevision == doc.Revision);
            if (!StillCurrent()) { ReportHeaderStart(executionScope, "日期、时段或计划已变化，未启动。请核对后重试。"); return; }
            var selectedSlot = executionScope == CalendarExecutionScope.Date ? selection?.Slot : null;
            var target = CalendarHeaderTarget.Choose(doc, today, selectedSlot, slot =>
            {
                var preview = VM.PreviewCalendarSlotStart(doc, slot, today, ChannelLaunchPolicy.CalendarConnect);
                return (preview.CandidateChannels, preview.Message);
            }, executionScope: executionScope);
            if (target.Slot is null) { ReportHeaderStart(executionScope, target.Message); return; }
            var result = await VM.StartCalendarSlotAsync(today, target.Slot.Id, doc.Revision,
                channelId: null, automatic: false, stillCurrent: StillCurrent, policy: ChannelLaunchPolicy.CalendarConnect,
                executionScope: executionScope);
            ReportHeaderStart(executionScope, result);
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.header-start", error);
            ReportHeaderStart(executionScope, "处理今日安排时出错，请查看运行记录：" + error.Message);
        }
        finally
        {
            _headerStarting = false;
            SyncHeaderRunVisibility();
        }
    }
}
