// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Yomori.Models;
using Yomori.Domain.Calendar;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly TimeSpan CalendarClockInterval = TimeSpan.FromSeconds(15);

    internal event Action? CalendarStartRequested;

    private DispatcherQueueTimer? _calendarClockTimer;
    private CalendarDocument? _calendarDocument;
    private volatile bool _calendarModeActive;
    private volatile bool _calendarStoreUnavailable;
    private bool _calendarClockInitialized;
    private bool _calendarTimerRunning;
    private bool _calendarSystemEventsHooked;
    private bool _calendarPowerSuspended;
    private bool _calendarReadFailureReported;
    private bool _calendarStartupMissedChecked;
    private readonly CalendarScheduler _scheduler = new();
    private long _calendarPlanRevision;
    private string _calendarSlotsDayKey = string.Empty;
    private IReadOnlyList<CalendarSlot> _calendarSlots = Array.Empty<CalendarSlot>();
    private readonly record struct MissedCalendarSlot(string Key, string Label);

    internal bool CalendarModeActive => _calendarModeActive;
    internal bool CalendarStoreUnavailable => _calendarStoreUnavailable;


    private void InitializeCalendarClockState()
    {
        ReloadCalendarClock(reportReadFailure: false);
    }

    private void InitializeCalendarClock()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(InitializeCalendarClock, operation: "initialize-calendar-clock");
            return;
        }

        _calendarClockInitialized = true;
        HookCalendarSystemEvents();
        ReloadCalendarClock(reportReadFailure: true);

        if (_calendarModeActive && !_calendarStartupMissedChecked)
        {
            _calendarStartupMissedChecked = true;
            AnnounceStartupMissedCalendarSlots();
        }

        UpdateCalendarClockTimer();
    }

    /// <summary>
    /// 在日历保存成功后重新读取计划、取消旧计划的待派发项，并从当前时间重新计时。
    /// 保存本身不会立即补跑刚过去的时段。
    /// </summary>
    internal void RefreshCalendarClock()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(RefreshCalendarClock, operation: "refresh-calendar-clock");
            return;
        }

        _calendarClockInitialized = true;
        ReloadCalendarClock(reportReadFailure: true);
        UpdateCalendarClockTimer();
    }

    private void ReloadCalendarClock(bool reportReadFailure)
    {
        CalendarDocument? document;
        try
        {
            document = CalendarPlans.Read();
            if (document is null) throw new InvalidDataException("日历计划文档为空。");
        }
        catch (Exception error)
        {
            _calendarStoreUnavailable = true;
            _calendarModeActive = false;
            _calendarDocument = null;
            _calendarPlanRevision = 0;
            _scheduler.AdvanceCalendarGeneration();
            _calendarSlotsDayKey = string.Empty;
            _calendarSlots = Array.Empty<CalendarSlot>();
            UpdateCalendarClockTimer();
            FailureLog.Write("calendar-clock.read", error, level: FailureLog.Level.Warning, coalesce: true);
            if (reportReadFailure && !_calendarReadFailureReported)
            {
                _calendarReadFailureReported = true;
                AppendLog("日历计划读取失败，已暂停日历自动调度，不会自动补跑或启动旧版任务。");
                Notifications.AddIfNew("日历计划无法读取",
                    "日历计划文件损坏或无法访问，已暂停自动调度。请修复后在今日安排重新保存；修复前不会自动执行旧版任务。",
                    AppNotificationKinds.Warning);
            }
            return;
        }

        var recovered = _calendarReadFailureReported;
        _calendarStoreUnavailable = false;
        _calendarReadFailureReported = false;
        _calendarDocument = document;
        _calendarPlanRevision = document.Revision;
        _calendarModeActive = document.CalendarMode;
        _scheduler.AdvanceCalendarGeneration(reload: true);
        _calendarSlotsDayKey = string.Empty;
        _calendarSlots = Array.Empty<CalendarSlot>();
        ResetCalendarBaseline(DateTimeOffset.Now);
        if (reportReadFailure && recovered)
            AppendLog("日历计划已恢复正常读取。");
    }

    private void ResetCalendarBaseline(DateTimeOffset now)
    {
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var wall = DateTime.SpecifyKind(localNow.DateTime, DateTimeKind.Unspecified);
        var day = DateOnly.FromDateTime(wall);

        _scheduler.Reset(new CalendarTimeSnapshot(now, wall, zone.Id, localNow.Offset));
        _calendarPowerSuspended = false;

        if (_calendarModeActive)
            EnsureCalendarSlots(day);
        else
        {
            _calendarSlotsDayKey = string.Empty;
            _calendarSlots = Array.Empty<CalendarSlot>();
        }
    }

    private void HookCalendarSystemEvents()
    {
        if (_calendarSystemEventsHooked) return;
        try
        {
            SystemEvents.PowerModeChanged += OnCalendarPowerModeChanged;
            SystemEvents.TimeChanged += OnCalendarSystemTimeChanged;
            _calendarSystemEventsHooked = true;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.system-events", error,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
    }

    private void OnCalendarPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (!_calendarModeActive) return;
        if (!_dispatcher.HasThreadAccess)
        {
            Post(() => OnCalendarPowerModeChanged(sender, e), operation: "calendar-power-mode");
            return;
        }

        try
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _calendarPowerSuspended = true;
                _scheduler.AdvanceCalendarGeneration();
                AppendLog("[日历定时] 系统即将睡眠或休眠；恢复后不会补跑睡眠期间的时段。");
            }
            else if (e.Mode == PowerModes.Resume)
            {
                _calendarPowerSuspended = false;
                if (_calendarModeActive)
                    HandleCalendarClockJump(DateTimeOffset.Now, "电脑从睡眠或休眠恢复");
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.power", error, level: FailureLog.Level.Warning);
        }
    }

    private void OnCalendarSystemTimeChanged(object? sender, EventArgs e)
    {
        if (!_calendarModeActive) return;
        Post(HandleCalendarSystemTimeChanged, operation: "calendar-system-time");
    }

    private void HandleCalendarSystemTimeChanged()
    {
        try
        {
            try { TimeZoneInfo.ClearCachedData(); }
            catch (Exception error)
            {
                FailureLog.Write("calendar-clock.timezone-cache", error,
                    level: FailureLog.Level.Warning, coalesce: true);
            }
            HandleCalendarClockJump(DateTimeOffset.Now, "检测到系统时间或时区变化");
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.time-change", error, level: FailureLog.Level.Warning);
        }
    }

    private void HandleCalendarClockJump(DateTimeOffset now, string reason)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(() => HandleCalendarClockJump(DateTimeOffset.Now, reason), operation: "calendar-clock-jump");
            return;
        }

        _calendarPowerSuspended = false;
        // 跳时、时区变化和睡眠恢复都使旧队列失效；旧派发循环只能看到新代次。
        _scheduler.AdvanceCalendarGeneration();
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var nowWall = DateTime.SpecifyKind(localNow.DateTime, DateTimeKind.Unspecified);
        var missed = new List<MissedCalendarSlot>();

        if (_calendarModeActive && _calendarDocument is not null && nowWall > _scheduler.BaselineWall)
        {
            CollectMissedCalendarSlots(_scheduler.BaselineWall, nowWall, missed);
        }

        ResetCalendarBaseline(now);
        foreach (var item in missed) _scheduler.MarkMissed(item.Key);
        AppendLog($"[日历定时] {reason}，已按当前本地时间重新计算下一次触发；不会补跑旧时段。");
        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, reason);
    }

    private void CollectMissedCalendarSlots(DateTime windowStart, DateTime windowEnd,
        List<MissedCalendarSlot> missed)
    {
        if (_calendarDocument is null || windowEnd <= windowStart) return;
        missed.AddRange(_scheduler.Missed(windowStart, windowEnd, EnsureCalendarSlots, CalendarSlotFullyRun)
            .Select(item => new MissedCalendarSlot(item.Key, item.MissedLabel)));
    }

    private void AnnounceStartupMissedCalendarSlots()
    {
        if (!_calendarModeActive || _calendarDocument is null) return;
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.Local);
        var nowWall = DateTime.SpecifyKind(now.DateTime, DateTimeKind.Unspecified);
        var missed = _scheduler.EarlierToday(nowWall, EnsureCalendarSlots, CalendarSlotFullyRun)
            .Select(item => new MissedCalendarSlot(item.Key, item.MissedLabel)).ToList();

        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, "程序启动时发现今天已有错过时段");
    }

    private void AnnounceMissedCalendarSlots(IReadOnlyList<MissedCalendarSlot> missed, string reason)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            var copy = missed.ToArray();
            var generation = _scheduler.Generation;
            Post(() =>
            {
                if (generation != _scheduler.Generation || !_calendarModeActive) return;
                AnnounceMissedCalendarSlots(copy, reason);
            }, operation: "calendar-announce-missed");
            return;
        }

        var newlyMissed = missed.Where(item => _scheduler.Announce(item.Key)).ToList();
        if (newlyMissed.Count == 0) return;

        var display = string.Join("、", newlyMissed.Take(6).Select(item => item.Label));
        var more = newlyMissed.Count > 6 ? $" 等共 {newlyMissed.Count} 个时段" : "";
        AppendLog($"[日历定时] {reason}，已错过：{display}{more}。不会自动补跑。");
        Notifications.Add("日历定时有错过时段",
            $"{reason}。错过的定时时段：{display}{more}。已标记为已错过，不会自动补跑；请到今日安排确认是否需要手动启动。",
            AppNotificationKinds.Warning);
    }

    private void UpdateCalendarClockTimer()
    {
        var shouldRun = _calendarClockInitialized && _calendarModeActive && !_calendarStoreUnavailable;
        if (!shouldRun)
        {
            if (_calendarClockTimer is not null && _calendarTimerRunning)
            {
                try { _calendarClockTimer.Stop(); }
                catch (Exception error)
                {
                    FailureLog.Write("calendar-clock.timer-stop", error,
                        level: FailureLog.Level.Warning, coalesce: true);
                }
                _calendarTimerRunning = false;
            }
            return;
        }

        if (_calendarClockTimer is null)
        {
            try
            {
                var timer = _dispatcher.CreateTimer();
                timer.Interval = CalendarClockInterval;
                timer.IsRepeating = true;
                timer.Tick += OnCalendarClockTick;
                _calendarClockTimer = timer;
            }
            catch (Exception error)
            {
                FailureLog.Write("calendar-clock.timer-create", error, level: FailureLog.Level.Warning);
                return;
            }
        }

        if (_calendarTimerRunning) return;
        try
        {
            _calendarClockTimer.Start();
            _calendarTimerRunning = true;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.timer-start", error, level: FailureLog.Level.Warning);
        }
    }

    private void OnCalendarClockTick(DispatcherQueueTimer sender, object args)
    {
        try { EvaluateCalendarClock(); }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.tick", error, level: FailureLog.Level.Warning);
        }
    }

    private void EvaluateCalendarClock()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(EvaluateCalendarClock, operation: "evaluate-calendar-clock");
            return;
        }

        var now = DateTimeOffset.Now;
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var nowWall = DateTime.SpecifyKind(localNow.DateTime, DateTimeKind.Unspecified);

        if (_calendarPowerSuspended) return;
        var current = new CalendarTimeSnapshot(now, nowWall, zone.Id, localNow.Offset);
        if (!_calendarModeActive || _calendarStoreUnavailable || _calendarDocument is null)
        {
            _scheduler.Reset(current);
            return;
        }

        var (tick, missedSlots) = _scheduler.Advance(current, EnsureCalendarSlots);
        if (tick != CalendarTickKind.Normal)
        {
            var reason = tick == CalendarTickKind.TimeZoneOrOffsetChanged
                ? "检测到时区或夏令时变化"
                : "检测到系统时间跳变或电脑从睡眠恢复";
            HandleCalendarClockJump(now, reason);
            return;
        }

        var missed = missedSlots.Select(item => new MissedCalendarSlot(item.Key, item.MissedLabel)).ToList();

        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, "定时时段已超时");

        _ = _scheduler.DrainAsync(action => RunOnUiThreadAsync(action), () => CalendarModeActive,
            (day, slotId, stillCurrent, token) => _calendar.StartCalendarSlotAsync(day, slotId, _calendarPlanRevision,
                channelId: null, automatic: true, stillCurrent: stillCurrent, cancellationToken: token), AppendLog);
    }

    private IReadOnlyList<CalendarSlot> EnsureCalendarSlots(DateOnly day)
    {
        var key = DailyCalendar.Key(day);
        if (string.Equals(_calendarSlotsDayKey, key, StringComparison.Ordinal))
            return _calendarSlots;

        _calendarSlotsDayKey = key;
        try
        {
            var resolved = _calendarDocument?.Resolve(day);
            _calendarSlots = resolved is null ? Array.Empty<CalendarSlot>() : resolved.ToArray();
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.resolve", error, correlation: null,
                level: FailureLog.Level.Warning, coalesce: true);
            _calendarSlots = Array.Empty<CalendarSlot>();
        }
        return _calendarSlots;
    }

    private bool CalendarSlotFullyRun(DateOnly day, CalendarSlot slot)
    {
        if (_calendarDocument?.Runs is not { } runs) return false;
        var dayKey = DailyCalendar.Key(day);
        var slotId = slot.Id.Trim();
        var dayRuns = runs.Where(run => run is not null &&
            string.Equals(run.Day, dayKey, StringComparison.Ordinal)).ToList();
        if (dayRuns.Any(run => run.SlotId == "*" || run.ChannelId == "*")) return true;

        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var queue in slot.Queues ?? new List<CalendarQueue>())
        {
            if (queue is not { Enabled: true }) continue;
            if (queue.Entries is not { } entries || !entries.Any(entry => entry is { Enabled: true })) continue;
            required.Add(TaskScopePlanner.NormalizeId(queue.ChannelId));
        }
        if (required.Count == 0) return false;

        var ran = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in dayRuns)
        {
            if (!string.Equals(run.SlotId, slotId, StringComparison.OrdinalIgnoreCase)) continue;
            ran.Add(TaskScopePlanner.NormalizeId(run.ChannelId));
        }
        return required.IsSubsetOf(ran);
    }

    private void RequestCalendarStart()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(RequestCalendarStart, operation: "calendar-start-request");
            return;
        }

        var handlers = CalendarStartRequested;
        if (handlers is null)
        {
            AppendLog("[日历定时] 已启用日历模式，但主窗口尚未连接今日安排导航。");
            return;
        }

        try { handlers(); }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.start-request", error);
        }
    }

    private bool TryScheduleLegacyAutoStart()
    {
        if (CalendarModeActive)
        {
            AppendLog("已启用主控日历定时，旧版“程序启动后自动开始执行任务”本次不会运行。");
            return false;
        }

        if (CalendarStoreUnavailable)
        {
            AppendLog("日历计划文件无法读取，已跳过旧版程序启动自动执行，避免错误补跑。");
            Notifications.AddIfNew("日历计划无法读取",
                "日历计划文件损坏或无法访问。已跳过旧版自动启动，也不会执行日历定时；请修复后重新保存。",
                AppNotificationKinds.Warning);
            return false;
        }

        return true;
    }
}
