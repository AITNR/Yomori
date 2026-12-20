// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly TimeSpan CalendarClockInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CalendarMaxTickGap = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CalendarMaxStartDelay = TimeSpan.FromSeconds(20);
    private const int CalendarMissedScanMaxDays = 31;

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
    private bool _calendarDispatching;
    private long _calendarPlanRevision;
    private long _calendarGeneration;
    private DateOnly _calendarBaselineDay;
    private DateOnly _calendarHandledDay;
    private DateTimeOffset _calendarBaselineInstant;
    private DateTime _calendarBaselineWall;
    private string _calendarTimeZoneId = string.Empty;
    private TimeSpan _calendarUtcOffset;
    private string _calendarSlotsDayKey = string.Empty;
    private IReadOnlyList<CalendarSlot> _calendarSlots = Array.Empty<CalendarSlot>();
    private readonly HashSet<string> _calendarHandledSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _calendarMissedAnnounced = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PendingCalendarSlot> _calendarPending = new();

    private readonly record struct PendingCalendarSlot(
        DateOnly Day, string SlotId, string DisplayTime, long Generation);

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
            _calendarGeneration++;
            _calendarPending.Clear();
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
        _calendarGeneration++;
        _calendarPending.Clear();
        _calendarHandledSlots.Clear();
        _calendarMissedAnnounced.Clear();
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

        if (day != _calendarHandledDay)
        {
            _calendarHandledDay = day;
            _calendarHandledSlots.Clear();
            _calendarMissedAnnounced.Clear();
        }

        _calendarBaselineInstant = now;
        _calendarBaselineWall = wall;
        _calendarBaselineDay = day;
        _calendarTimeZoneId = zone.Id;
        _calendarUtcOffset = localNow.Offset;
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
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var nowWall = DateTime.SpecifyKind(localNow.DateTime, DateTimeKind.Unspecified);
        var missed = new List<MissedCalendarSlot>();

        if (_calendarModeActive && _calendarDocument is not null && nowWall > _calendarBaselineWall)
        {
            CollectMissedCalendarSlots(_calendarBaselineWall, nowWall, missed);
        }

        ResetCalendarBaseline(now);
        foreach (var item in missed) _calendarHandledSlots.Add(item.Key);
        AppendLog($"[日历定时] {reason}，已按当前本地时间重新计算下一次触发；不会补跑旧时段。");
        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, reason);
    }

    private void CollectMissedCalendarSlots(DateTime windowStart, DateTime windowEnd,
        List<MissedCalendarSlot> missed)
    {
        if (_calendarDocument is null || windowEnd <= windowStart) return;
        var startDay = DateOnly.FromDateTime(windowStart);
        var endDay = DateOnly.FromDateTime(windowEnd);
        if (endDay < startDay) return;

        var dayCount = endDay.DayNumber - startDay.DayNumber + 1;
        var firstDay = dayCount > CalendarMissedScanMaxDays
            ? endDay.AddDays(-(CalendarMissedScanMaxDays - 1))
            : startDay;

        for (var day = firstDay; day <= endDay; day = day.AddDays(1))
        {
            foreach (var slot in EnsureCalendarSlots(day))
            {
                if (string.IsNullOrWhiteSpace(slot.Id)) continue;
                if (!HasCalendarWork(slot)) continue;
                if (!TryParseCalendarSlotTime(slot.Time, out var time)) continue;
                var slotWall = day.ToDateTime(time, DateTimeKind.Unspecified);
                if (slotWall <= windowStart || slotWall > windowEnd) continue;
                if (CalendarSlotFullyRun(day, slot)) continue;
                var key = CalendarSlotKey(day, slot.Id);
                if (!_calendarHandledSlots.Add(key)) continue;
                missed.Add(new MissedCalendarSlot(key, CalendarMissedLabel(day, time)));
            }
        }
    }

    private void AnnounceStartupMissedCalendarSlots()
    {
        if (!_calendarModeActive || _calendarDocument is null) return;
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.Local);
        var nowWall = DateTime.SpecifyKind(now.DateTime, DateTimeKind.Unspecified);
        var day = DateOnly.FromDateTime(nowWall);
        var missed = new List<MissedCalendarSlot>();

        foreach (var slot in EnsureCalendarSlots(day))
        {
            if (string.IsNullOrWhiteSpace(slot.Id)) continue;
            if (!HasCalendarWork(slot)) continue;
            if (!TryParseCalendarSlotTime(slot.Time, out var time)) continue;
            var slotWall = day.ToDateTime(time, DateTimeKind.Unspecified);
            if (slotWall >= nowWall) continue;
            if (CalendarSlotFullyRun(day, slot)) continue;
            var key = CalendarSlotKey(day, slot.Id);
            if (!_calendarHandledSlots.Add(key)) continue;
            missed.Add(new MissedCalendarSlot(key, CalendarMissedLabel(day, time)));
        }

        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, "程序启动时发现今天已有错过时段");
    }

    private void AnnounceMissedCalendarSlots(IReadOnlyList<MissedCalendarSlot> missed, string reason)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            var copy = missed.ToArray();
            Post(() => AnnounceMissedCalendarSlots(copy, reason), operation: "calendar-announce-missed");
            return;
        }

        var newlyMissed = missed.Where(item => _calendarMissedAnnounced.Add(item.Key)).ToList();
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

        if (!_calendarModeActive || _calendarStoreUnavailable || _calendarDocument is null)
        {
            _calendarBaselineInstant = now;
            _calendarBaselineWall = nowWall;
            _calendarBaselineDay = DateOnly.FromDateTime(nowWall);
            _calendarTimeZoneId = zone.Id;
            _calendarUtcOffset = localNow.Offset;
            return;
        }

        var gap = now - _calendarBaselineInstant;
        var wallDelta = nowWall - _calendarBaselineWall;
        var wallClockJump = Math.Abs((wallDelta - gap).TotalSeconds) > 5;
        var zoneChanged = !string.Equals(_calendarTimeZoneId, zone.Id, StringComparison.Ordinal)
            || _calendarUtcOffset != localNow.Offset;
        if (gap < TimeSpan.Zero || wallDelta < TimeSpan.Zero || zoneChanged || wallClockJump
            || gap > CalendarMaxTickGap)
        {
            var reason = zoneChanged
                ? "检测到时区或夏令时变化"
                : "检测到系统时间跳变或电脑从睡眠恢复";
            HandleCalendarClockJump(now, reason);
            return;
        }

        if (gap <= TimeSpan.Zero)
        {
            _calendarBaselineInstant = now;
            _calendarBaselineWall = nowWall;
            return;
        }

        var endDay = DateOnly.FromDateTime(nowWall);
        if (endDay != _calendarHandledDay)
        {
            _calendarHandledDay = endDay;
            _calendarHandledSlots.Clear();
            _calendarMissedAnnounced.Clear();
        }

        var due = new List<PendingCalendarSlot>();
        var missed = new List<MissedCalendarSlot>();
        for (var day = _calendarBaselineDay; day <= endDay; day = day.AddDays(1))
        {
            foreach (var slot in EnsureCalendarSlots(day))
            {
                if (string.IsNullOrWhiteSpace(slot.Id)) continue;
                if (!HasCalendarWork(slot)) continue;
                if (!TryParseCalendarSlotTime(slot.Time, out var time)) continue;
                var slotWall = day.ToDateTime(time, DateTimeKind.Unspecified);
                if (slotWall <= _calendarBaselineWall || slotWall > nowWall) continue;
                var key = CalendarSlotKey(day, slot.Id);
                if (!_calendarHandledSlots.Add(key)) continue;

                var sameMinute = slotWall.Date == nowWall.Date &&
                    slotWall.Hour == nowWall.Hour && slotWall.Minute == nowWall.Minute;
                if (sameMinute && nowWall - slotWall <= CalendarMaxStartDelay)
                {
                    due.Add(new PendingCalendarSlot(day, slot.Id.Trim(),
                        time.ToString("HH:mm", CultureInfo.InvariantCulture), _calendarGeneration));
                }
                else
                {
                    missed.Add(new MissedCalendarSlot(key, CalendarMissedLabel(day, time)));
                }
            }
        }

        _calendarBaselineInstant = now;
        _calendarBaselineWall = nowWall;
        _calendarBaselineDay = endDay;
        _calendarTimeZoneId = zone.Id;
        _calendarUtcOffset = localNow.Offset;

        if (missed.Count > 0)
            AnnounceMissedCalendarSlots(missed, "定时时段已超时");

        if (due.Count > 0)
        {
            foreach (var item in due) _calendarPending.Enqueue(item);
        }
        if (_calendarPending.Count > 0)
            StartCalendarDispatch();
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

    private static bool TryParseCalendarSlotTime(string? value, out TimeOnly time)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            time = default;
            return false;
        }
        return TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out time);
    }

    private static bool HasCalendarWork(CalendarSlot slot) =>
        slot.Queues is { } queues && queues.Any(queue => queue is { Enabled: true } &&
            queue.Entries is { } entries && entries.Any(entry => entry is { Enabled: true }));

    private static string CalendarSlotKey(DateOnly day, string slotId) =>
        DailyCalendar.Key(day) + "|" + slotId.Trim();

    private static string CalendarMissedLabel(DateOnly day, TimeOnly time) =>
        DailyCalendar.Key(day) + " " + time.ToString("HH:mm", CultureInfo.InvariantCulture);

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

    private void StartCalendarDispatch()
    {
        if (_calendarDispatching) return;
        _calendarDispatching = true;
        _ = DrainCalendarDispatchQueueAsync();
    }

    private async Task DrainCalendarDispatchQueueAsync()
    {
        try
        {
            while (true)
            {
                PendingCalendarSlot? pending = null;
                var queueEmpty = false;
                await RunOnUiThreadAsync(() =>
                {
                    while (_calendarPending.Count > 0)
                    {
                        var candidate = _calendarPending.Dequeue();
                        if (candidate.Generation != _calendarGeneration || !CalendarModeActive) continue;
                        pending = candidate;
                        return;
                    }
                    queueEmpty = true;
                }, operation: "calendar-dispatch-dequeue");

                if (queueEmpty) break;
                if (pending is not { } item) continue;

                Task<string>? dispatch = null;
                await RunOnUiThreadAsync(() =>
                {
                    if (item.Generation != _calendarGeneration || !CalendarModeActive) return;
                    dispatch = StartCalendarSlotAsync(item.Day, item.SlotId, _calendarPlanRevision,
                        channelId: null, automatic: true);
                }, operation: "calendar-dispatch-start");
                if (dispatch is null) continue;
                var dispatchTask = dispatch;

                string? result = null;
                Exception? failure = null;
                try { result = await dispatchTask; }
                catch (Exception error)
                {
                    failure = error;
                    FailureLog.Write("calendar-clock.dispatch", error, item.SlotId, level: FailureLog.Level.Warning);
                }

                await RunOnUiThreadAsync(() =>
                {
                    if (failure is not null)
                    {
                        AppendLog($"[日历定时] {item.DisplayTime} 自动启动失败，详情已写入诊断日志。");
                    }
                    else if (!string.IsNullOrWhiteSpace(result))
                    {
                        AppendLog($"[日历定时] {item.DisplayTime} {result}");
                    }
                }, operation: "calendar-dispatch-result");
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.dispatch-loop", error, level: FailureLog.Level.Warning);
        }
        finally
        {
            try
            {
                if (_dispatcher.HasThreadAccess) FinishCalendarDispatch();
                else await RunOnUiThreadAsync(FinishCalendarDispatch, operation: "calendar-dispatch-finish");
            }
            catch (Exception error)
            {
                _calendarDispatching = false;
                FailureLog.Write("calendar-clock.dispatch-finish", error, level: FailureLog.Level.Warning);
            }
        }
    }

    private void FinishCalendarDispatch()
    {
        _calendarDispatching = false;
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
