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
    private bool HeaderStartsCalendar => _currentTag != "tasks" && (IsPlanPage || VM.CalendarModeActive);

    private string HeaderStartCaption => _currentTag == "tasks" ? "运行旧队列" : HeaderStartsCalendar ? "今日安排" : "开始";

    private void UpdateHeaderSpace()
    {
        // DIP units throughout. Centre the capsule where possible; on narrow windows
        // give the channel label less space before clipping any of the commands.
        var width = HeaderBarHost.ActualWidth;
        if (width <= 0) return;
        var right = HeaderRightCluster.ActualWidth + HeaderRightCluster.Margin.Right + 6;
        var left = HeaderBrand.ActualWidth + HeaderBrand.Margin.Left + 6;
        var commands = HeaderSubpageRunGroup.Visibility == Visibility.Visible ? HeaderSubpageRunGroup.ActualWidth : 0;
        left = Math.Max(left, Math.Min(right, width - right - commands - 200));
        var margin = new Thickness(left, 0, right, 0);
        if (!HeaderCenterCapsule.Margin.Equals(margin)) HeaderCenterCapsule.Margin = margin;
        // A change of position alone does not raise Capsule.SizeChanged.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => RefreshTitleBarPassthroughRegions());
    }

    private void ReportHeaderStart(string message)
    {
        VM.AppendLog("[今日安排] " + message);
        VM.Notifications.Add("今日安排", message, AppNotificationKinds.Info);
    }

    private async Task StartTodayFromHeaderAsync()
    {
        if (_headerStarting) return;
        _headerStarting = true;
        try
        {
            SyncHeaderRunVisibility();
            var today = DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
            var page = ContentFrame.Content;
            var tag = _currentTag;
            var planner = page as DailyOrchestrationPage;
            var workspace = page as TaskWorkspacePage;
            var selection = planner?.HeaderSelection(today);
            bool SameContext() => !_exiting && !_stopPending && !_scriptSettingsTransitionActive &&
                HeaderStartsCalendar && tag == _currentTag && ReferenceEquals(page, ContentFrame.Content) &&
                today == DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local) &&
                (workspace is null || workspace.HeaderStartAvailable) &&
                (planner is null || (planner.HeaderStartAvailable && selection == planner.HeaderSelection(today)));

            if (!SameContext()) { ReportHeaderStart("页面尚未就绪或已变化，未启动。"); return; }
            if (TryGetScriptSettingsDraftTasksPage(out var draft) && !await GuardScriptSettingsSaveAsync(draft!))
            {
                ReportHeaderStart("草稿尚未保存，未启动。请先处理页面上的提示。");
                return;
            }
            var doc = VM.CalendarPlans.Read();
            bool StillCurrent() => SameContext() &&
                (workspace is not null ? workspace.HeaderDraftSaved : !TryGetScriptSettingsDraftTasksPage(out _)) &&
                (planner is null || planner.HeaderRevision == doc.Revision);
            if (!StillCurrent()) { ReportHeaderStart("日期、时段或计划已变化，未启动。请核对后重试。"); return; }
            var target = CalendarHeaderTarget.Choose(doc, today, selection?.Slot, slot =>
            {
                var preview = VM.PreviewCalendarSlotStart(doc, slot, today, ChannelLaunchPolicy.CalendarConnect);
                return (preview.CandidateChannels, preview.Message);
            });
            if (target.Slot is null) { ReportHeaderStart(target.Message); return; }
            var result = await VM.StartCalendarSlotAsync(today, target.Slot.Id, doc.Revision,
                channelId: null, automatic: false, stillCurrent: StillCurrent, policy: ChannelLaunchPolicy.CalendarConnect);
            ReportHeaderStart(result);
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.header-start", error);
            ReportHeaderStart("处理今日安排时出错，请查看运行记录：" + error.Message);
        }
        finally
        {
            _headerStarting = false;
            SyncHeaderRunVisibility();
        }
    }
}
