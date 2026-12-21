using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed record CalendarSlotPreview(int ReadyChannels, string Message,
    IReadOnlyDictionary<string, string> Blocked);

public sealed partial class MainViewModel
{
    private const string CalendarRunClaimed = "claimed";
    private const string CalendarRunDispatched = "dispatched";
    private const string CalendarRunDispatchFailed = "dispatch_failed";

    private int _calendarStartGate;
    private readonly object _calendarMasGate = new();
    private readonly List<CalendarMasLease> _calendarMasLeases = new();

    internal CalendarStore CalendarPlans { get; } = new(Path.Combine(AppPaths.BaseDir, "daily_orchestration.v2.json"));

    internal string CalendarTargetKey(string channelId)
    {
        var id = TaskScopePlanner.NormalizeId(channelId);
        if (id.Length == 0) return CalendarLocalTargetKey();
        var channel = Config.Rdp.Channels.FirstOrDefault(candidate => candidate is not null &&
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        return channel is null ? string.Empty : CalendarChannelTargetKey(channel);
    }

    internal string PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId = null)
    {
        if (doc is null || slot is null) return "无法读取日历安排。";

        var lines = new List<string>();
        if (!doc.CalendarMode) lines.Add("日历模式未启用：定时时段不会自动触发，可手动确认启动。");
        if (string.IsNullOrWhiteSpace(slot.Id)) lines.Add("时段缺少稳定 ID，无法登记派发。");
        if (slot.Time is not null && !TryCalendarTime(slot.Time, out _))
            lines.Add("时段启动时刻格式无效（应为 HH:mm）。");

        var plans = ResolveCalendarSlot(doc, slot, channelId, checkedTargets: null);
        if (plans.Count == 0)
        {
            lines.Add(channelId is null
                ? "此时段没有安排任何通道。"
                : $"此时段没有安排通道「{CalendarChannelLabel(channelId)}」。");
        }
        else
        {
            lines.AddRange(FormatCalendarPlanLines(plans));
        }

        return string.Join("\n", lines);
    }

    internal CalendarSlotPreview PreviewCalendarSlotDetail(CalendarDocument doc, CalendarSlot slot, string? channelId = null)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc is null || slot is null)
            return new CalendarSlotPreview(0, "无法读取日历安排。", blocked);

        var lines = new List<string>();
        if (!doc.CalendarMode)
            lines.Add("日历模式未启用：定时时段不会自动触发，可手动确认启动。");
        if (string.IsNullOrWhiteSpace(slot.Id)) lines.Add("时段缺少稳定 ID，无法登记派发。");
        if (slot.Time is not null && !TryCalendarTime(slot.Time, out _))
            lines.Add("时段启动时刻格式无效（应为 HH:mm）。");
        var plans = ResolveCalendarSlot(doc, slot, channelId, checkedTargets: null);
        if (plans.Count == 0) lines.Add(channelId is null ? "此时段没有安排任何通道。" : $"此时段没有安排通道「{CalendarChannelLabel(channelId)}」。");
        else lines.AddRange(FormatCalendarPlanLines(plans));
        foreach (var plan in plans)
            if (!plan.Ready && plan.Blocked is not null) blocked[plan.ChannelId] = plan.Blocked;
        return new CalendarSlotPreview(plans.Count(plan => plan.Ready), string.Join("\n", lines), blocked);
    }

    internal CalendarSlotPreview PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc is null || slot is null)
            return new CalendarSlotPreview(0, "无法读取日历安排。", blocked);

        var lines = new List<string>();
        if (!doc.CalendarMode)
            lines.Add("日历模式未启用：定时时段不会自动触发，可手动确认启动。");
        if (string.IsNullOrWhiteSpace(slot.Id)) lines.Add("时段缺少稳定 ID，无法登记派发。");
        if (slot.Time is not null && !TryCalendarTime(slot.Time, out _))
            lines.Add("时段启动时刻格式无效（应为 HH:mm）。");

        DailyPlanDocument legacy;
        try
        {
            legacy = DailyPlans.Read();
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.legacy-check", error);
            lines.Add("未启动：旧版每日编排记录（daily_orchestration.json）损坏或无法读取，无法确认今天是否已派发。请修复旧文件后重试。");
            return new CalendarSlotPreview(0, string.Join("\n", lines), blocked);
        }
        if (legacy.Runs is not null && legacy.Runs.ContainsKey(DailyCalendar.Key(day)))
        {
            lines.Add("未启动：今天已有旧版每日编排派发记录，禁止新旧日历重复启动。请先到「旧版任务」核对当天内容。");
            return new CalendarSlotPreview(0, string.Join("\n", lines), blocked);
        }

        var plans = ResolveCalendarSlot(doc, slot, channelId: null, checkedTargets: null);
        var runs = doc.Runs ?? new List<CalendarRun>();
        var dayKey = DailyCalendar.Key(day);
        var readyCount = 0;
        foreach (var plan in plans)
        {
            if (!plan.Ready) continue;
            if (CalendarStore.IsOccupied(runs, new CalendarRun
                {
                    Day = dayKey,
                    SlotId = slot.Id,
                    ChannelId = plan.ChannelId,
                }))
            {
                plan.Blocked = "今天已派发，将跳过";
                continue;
            }
            readyCount++;
        }
        if (plans.Count == 0)
            lines.Add("此时段没有安排任何通道。");
        else
            lines.AddRange(FormatCalendarPlanLines(plans));
        foreach (var plan in plans)
            if (!plan.Ready && plan.Blocked is not null) blocked[plan.ChannelId] = plan.Blocked;
        return new CalendarSlotPreview(readyCount, string.Join("\n", lines), blocked);
    }

    internal async Task<string> StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision,
        string? channelId = null, bool automatic = false)
    {
        if (Interlocked.CompareExchange(ref _calendarStartGate, 1, 0) != 0)
            return "当前正在启动一个日历时段，请稍后再试。";

        var tracked = false;
        try
        {
            var normalizedSlotId = (slotId ?? string.Empty).Trim();
            if (normalizedSlotId.Length == 0) return "缺少时段 ID，无法启动。";
            if (_dailyStarting || Volatile.Read(ref _pendingScriptStarts) > 0 ||
                ScriptTransferGate.BlocksStart || (IsRunning && _runAbortRequested))
                return "当前正在启动、停止或传输脚本，请稍后再试。";
            Interlocked.Increment(ref _pendingScriptStarts);
            tracked = true;

            var doc = CalendarPlans.Read();
            var validation = ValidateCalendarStart(doc, day, normalizedSlotId, expectedRevision,
                automatic, DateTimeOffset.Now, out var slot);
            if (validation is not null) return validation;

            var initial = ResolveCalendarSlot(doc, slot!, channelId, checkedTargets: null);
            var targets = initial.Where(item => item.Ready && !item.Local && item.Channel is not null)
                .Select(item => new CalendarCheckedTarget(item.ChannelId, item.TargetKey,
                    GetAgentTarget(item.Channel!), Ready: false))
                .GroupBy(item => item.ChannelId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
            var checks = targets.Length == 0
                ? Array.Empty<CalendarCheckedTarget>()
                : await Task.WhenAll(targets.Select(CheckCalendarTargetAsync));
            var checkedTargets = checks.ToDictionary(item => item.ChannelId, StringComparer.OrdinalIgnoreCase);

            var result = "没有启动。";
            await RunOnUiThreadAsync(() =>
            {
                result = CompleteCalendarStart(day, normalizedSlotId, expectedRevision, channelId,
                    automatic, checkedTargets);
            });
            return result;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.start", error);
            return "日历时段启动失败：" + error.Message;
        }
        finally
        {
            if (tracked) Interlocked.Decrement(ref _pendingScriptStarts);
            Volatile.Write(ref _calendarStartGate, 0);
        }
    }

    private async Task<CalendarCheckedTarget> CheckCalendarTargetAsync(CalendarCheckedTarget check)
    {
        try
        {
            var result = await CheckChannelAgentAsync(check.Target);
            return check with { Ready = result.Ready };
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.agent-preflight", error, check.ChannelId, code: check.Target.AgentPort);
            return check with { Ready = false };
        }
    }

    private string CompleteCalendarStart(DateOnly day, string slotId, long expectedRevision,
        string? channelId, bool automatic, IReadOnlyDictionary<string, CalendarCheckedTarget> checkedTargets)
    {
        if (_dailyStarting || Volatile.Read(ref _pendingScriptStarts) > 1 ||
            ScriptTransferGate.BlocksStart || (IsRunning && _runAbortRequested))
            return "状态已变化，未启动。";

        CalendarDocument doc;
        try
        {
            doc = CalendarPlans.Read();
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.reload", error);
            return "日历计划无法读取，未启动。";
        }

        var validation = ValidateCalendarStart(doc, day, slotId, expectedRevision, automatic,
            DateTimeOffset.Now, out var slot);
        if (validation is not null) return validation;
        var activeSlot = slot!;

        DailyPlanDocument legacy;
        try
        {
            legacy = DailyPlans.Read();
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.legacy-check", error);
            return "未启动：旧版每日编排记录（daily_orchestration.json）损坏或无法读取，无法确认今天是否已派发。请修复旧文件后重试。";
        }
        if (legacy.Runs is not null && legacy.Runs.ContainsKey(DailyCalendar.Key(day)))
            return "未启动：今天已有旧版每日编排派发记录，禁止新旧日历重复启动。请先到「旧版任务」核对当天内容。";

        var plans = ResolveCalendarSlot(doc, activeSlot, channelId, checkedTargets);
        var previewLines = FormatCalendarPlanLines(plans);
        foreach (var line in previewLines) AppendLog("[日历编排] " + line);

        var ready = plans.Where(item => item.Ready).ToList();
        if (ready.Count == 0)
        {
            if (plans.Count == 0 && channelId is not null)
                return $"没有启动：此时段没有安排通道「{CalendarChannelLabel(channelId)}」。";
            return previewLines.Count == 0
                ? "没有启动：此时段没有安排可启动的通道。"
                : "没有启动：\n" + string.Join("\n", previewLines);
        }

        var claimedAt = DateTimeOffset.Now;
        var candidates = new List<(CalendarQueuePlan Plan, CalendarRun Run)>();
        foreach (var plan in ready)
        {
            candidates.Add((plan, new CalendarRun
            {
                Day = DailyCalendar.Key(day),
                SlotId = activeSlot.Id.Trim(),
                ChannelId = plan.ChannelId,
                Token = Guid.NewGuid().ToString("N"),
                BatchId = null,
                Status = CalendarRunClaimed,
                Time = activeSlot.Time,
                TaskNames = new List<string>(plan.TaskNames),
                ClaimedAt = claimedAt,
            }));
        }

        List<CalendarRun> accepted;
        try
        {
            accepted = CalendarPlans.TryClaimMany(candidates.Select(item => item.Run).ToList(), expectedRevision);
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.claim", error);
            return "未启动：登记派发占用失败（" + error.Message + "）。";
        }

        var acceptedByToken = new Dictionary<string, CalendarRun>(StringComparer.Ordinal);
        foreach (var run in accepted)
        {
            if (run is null || string.IsNullOrWhiteSpace(run.Token)) continue;
            acceptedByToken.TryAdd(run.Token, run);
        }
        var claims = new List<(CalendarQueuePlan Plan, CalendarRun Run)>();
        var occupied = new List<string>();
        foreach (var candidate in candidates)
        {
            if (acceptedByToken.TryGetValue(candidate.Run.Token, out var acceptedRun))
                claims.Add((candidate.Plan, acceptedRun));
            else
                occupied.Add(candidate.Plan.ChannelName);
        }

        if (claims.Count == 0)
        {
            return "未启动：这些通道已有派发记录，或计划已经变化。";
        }

        var claimedPlans = claims.Select(item => item.Plan).ToList();
        var beforeSessions = claimedPlans.ToDictionary(item => item.ChannelId,
            item => _sessions.FirstOrDefault(session =>
                string.Equals(session.ChannelId, item.ChannelId, StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);

        var batchId = string.Empty;
        Exception? dispatchError = null;
        try
        {
            var execution = MaterializeCalendarPlan(claimedPlans);
            if (!IsRunning) StartCore(execution, dailyOnlineOnly: true);
            else AddDailyScopes(execution);
            batchId = _runBatch.Id;
        }
        catch (Exception error)
        {
            dispatchError = error;
            FailureLog.Write("calendar.dispatch", error);
        }

        var attached = new Dictionary<CalendarQueuePlan, RdpChannelSession>();
        foreach (var plan in claimedPlans)
        {
            var previous = beforeSessions.TryGetValue(plan.ChannelId, out var old) ? old : null;
            var current = _sessions.FirstOrDefault(session =>
                string.Equals(session.ChannelId, plan.ChannelId, StringComparison.OrdinalIgnoreCase));
            if (current is not null && CalendarSessionHandedOff(!plan.Local, previous, current))
                attached[plan] = current;
        }
        if (attached.Count > 0 && batchId.Length == 0) batchId = _runBatch.Id;
        RememberCalendarMasLeases(attached.Select(pair =>
            new CalendarMasLease(pair.Value, pair.Key.MasAccounts.ToArray())));

        var linkFailed = false;
        foreach (var (plan, run) in claims)
        {
            var handedOff = attached.ContainsKey(plan);
            try
            {
                CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,
                    handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed);
            }
            catch (Exception error)
            {
                linkFailed = true;
                FailureLog.Write("calendar.link-batch", error, run.Token);
            }
        }

        var started = claims.Where(item => attached.ContainsKey(item.Plan))
            .Select(item => item.Plan).ToList();
        var failed = claims.Where(item => !attached.ContainsKey(item.Plan))
            .Select(item => item.Plan).ToList();
        var notes = new List<string>();
        if (started.Count > 0)
            notes.Add($"已交给执行队列（批次 {batchId}）：{FormatCalendarQueueSummary(started)}。");
        if (failed.Count > 0)
        {
            var reason = dispatchError is null ? string.Empty : "：" + dispatchError.Message;
            notes.Add($"已登记但交给执行队列失败{reason}：{FormatCalendarQueueSummary(failed)}。" +
                      "这些项不会自动重试，请核对运行态势后人工处理。");
        }
        if (occupied.Count > 0)
            notes.Add($"未登记：{string.Join("、", occupied)} 已有派发记录或计划已变化。");
        var blocked = plans.Where(item => !item.Ready && item.Blocked is not null)
            .Select(item => $"{item.ChannelName}（{item.Blocked}）").ToList();
        if (blocked.Count > 0) notes.Add("未启动：" + string.Join("；", blocked) + "。");
        if (linkFailed) notes.Add("批次关联写入失败，请按运行态势核对占用记录。");
        if (started.Any(item => !item.Local))
            notes.Add("等待启动回执：交给执行队列不等于代理已接收或任务已完成，请到「运行态势」核对回执和结果。");
        else if (started.Count > 0)
            notes.Add("本地执行已交给运行队列；实际结果以「运行态势」和真实任务事件为准。");

        return string.Join("\n", notes);
    }

    private static string? ValidateCalendarStart(CalendarDocument doc, DateOnly day, string slotId,
        long expectedRevision, bool automatic, DateTimeOffset now, out CalendarSlot? slot)
    {
        slot = null;
        if (!doc.CalendarMode && automatic) return "日历模式未启用，未自动启动。";
        if (day != DailyCalendar.Today(now, TimeZoneInfo.Local)) return "只可启动今天的安排。";
        if (doc.Revision != expectedRevision) return "计划已经变化，请刷新后重新确认。";

        var slots = doc.Resolve(day) ?? new List<CalendarSlot>();
        var matches = slots.Where(candidate => candidate is not null &&
            string.Equals((candidate.Id ?? string.Empty).Trim(), slotId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return "此时段已变化或不存在，请刷新后重试。";
        if (matches.Count > 1) return "时段 ID 不唯一，未启动。";

        slot = matches[0];
        if (slot.Time is null)
        {
            if (automatic) return "手动时段不能自动启动。";
            return null;
        }

        if (!TryCalendarTime(slot.Time, out var minuteOfDay))
            return "时段启动时刻格式无效（应为 HH:mm），未启动。";
        if (automatic)
        {
            var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
            if (localNow.Hour * 60 + localNow.Minute != minuteOfDay)
                return "当前时刻与计划不一致，未自动启动。";
        }
        return null;
    }

    private List<CalendarQueuePlan> ResolveCalendarSlot(CalendarDocument doc, CalendarSlot slot,
        string? channelId, IReadOnlyDictionary<string, CalendarCheckedTarget>? checkedTargets)
    {
        var filter = channelId is null ? null : TaskScopePlanner.NormalizeId(channelId);
        var queues = (slot.Queues ?? new List<CalendarQueue>())
            .Where(queue => queue is not null)
            .Where(queue =>
            {
                var id = TaskScopePlanner.NormalizeId(queue.ChannelId);
                return filter is null || string.Equals(id, filter, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        var library = new Dictionary<string, TaskDefinition>(StringComparer.OrdinalIgnoreCase);
        var duplicateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in doc.Library ?? new List<TaskDefinition>())
        {
            if (definition is null || string.IsNullOrWhiteSpace(definition.Id)) continue;
            var id = definition.Id.Trim();
            if (!library.TryAdd(id, definition)) duplicateIds.Add(id);
        }
        var bindings = doc.Bindings ?? new List<CalendarBinding>();

        var plans = new List<CalendarQueuePlan>();
        var ids = queues.Select(queue => TaskScopePlanner.NormalizeId(queue.ChannelId))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in ids)
        {
            var matches = queues.Where(queue =>
                    string.Equals(TaskScopePlanner.NormalizeId(queue.ChannelId), id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var local = id.Length == 0;
            var channel = local ? null : Config.Rdp.Channels.FirstOrDefault(candidate => candidate is not null &&
                string.Equals(TaskScopePlanner.NormalizeId(candidate.Id), id, StringComparison.OrdinalIgnoreCase));
            var targetKey = local ? CalendarLocalTargetKey()
                : channel is null ? string.Empty : CalendarChannelTargetKey(channel);
            var plan = new CalendarQueuePlan
            {
                ChannelId = id,
                ChannelName = CalendarChannelName(id, channel),
                Channel = channel,
                TargetKey = targetKey,
            };
            plans.Add(plan);

            if (matches.Count > 1)
            {
                plan.Blocked = "同一时段存在重复的通道队列";
                continue;
            }

            var queue = matches[0];
            if (!queue.Enabled)
            {
                plan.Blocked = "该通道队列已停用";
                continue;
            }

            var blocked = local
                ? CalendarLocalBlocked(targetKey)
                : CalendarRemoteBlocked(channel, id, targetKey, checkedTargets);
            if (blocked is not null)
            {
                plan.Blocked = blocked;
                continue;
            }

            PopulateCalendarQueue(plan, queue, library, duplicateIds, bindings);
            if (plan.Tasks.Count == 0)
                plan.Blocked = plan.Skipped.Count > 0 ? "没有可执行的启用项" : "通道队列为空";
        }

        ApplyCalendarSlotConflicts(plans);
        return plans;
    }

    private string? CalendarLocalBlocked(string targetKey)
    {
        if (!Config.LocalExecutionEnabled) return "本地执行未启用";
        if (ActiveRunForScope(TaskScopePlanner.LocalScopeId) is not null) return "本地通道忙碌";
        if (_sessions.Any(session => !session.CompletionReported && session.Channel is { } active &&
                string.Equals(CalendarChannelTargetKey(active), targetKey, StringComparison.OrdinalIgnoreCase)))
            return "目标会话忙碌";
        return null;
    }

    private string? CalendarRemoteBlocked(RdpChannel? channel, string channelId, string targetKey,
        IReadOnlyDictionary<string, CalendarCheckedTarget>? checkedTargets)
    {
        if (channel is null) return "通道已删除";
        if (!RdpSettings.Enabled) return "远程执行未开启";
        if (!channel.Enabled) return "通道已停用";
        if (!channel.IsConfigured) return "目标账户未配置";
        if (!channel.CredentialSaved) return "登录凭据未保存";
        if (ActiveRunForScope(channelId) is not null) return "通道忙碌";
        if (_sessions.Any(session => !session.CompletionReported && session.Channel is { } active &&
                CalendarSameTarget(active, channel, targetKey)))
            return "目标会话忙碌";
        if (!_agentSessions.IsOnline(channel)) return "会话代理离线";
        if (_agentSessions.IsBusyForDailyPlan(channel)) return "代理还有任务在执行";

        if (checkedTargets is not null)
        {
            if (!checkedTargets.TryGetValue(channelId, out var check) || !check.Ready)
                return "代理预检未通过";
            if (check.Target != GetAgentTarget(channel) ||
                !string.Equals(check.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                return "目标已变化，请重新确认";
        }
        return null;
    }

    private static bool CalendarSameTarget(RdpChannel active, RdpChannel channel, string targetKey)
    {
        if (channel.AgentPort > 0 && active.AgentPort == channel.AgentPort) return true;
        var expected = targetKey.Length > 0 ? targetKey : CalendarChannelTargetKey(channel);
        return expected.Length > 0 &&
               string.Equals(CalendarChannelTargetKey(active), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyCalendarSlotConflicts(List<CalendarQueuePlan> plans)
    {
        var usedTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedAgents = new Dictionary<int, string>();
        var usedMas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var activeMas = CalendarActiveMasAccounts();
        var activeRemote = _sessions.Count(session => session.IsRemote && !session.CompletionReported);
        var remoteRemaining = Math.Max(0, RdpNativeLimits.MaxSessions - activeRemote);

        foreach (var plan in plans)
        {
            if (!plan.Ready) continue;

            if (plan.TargetKey.Length > 0 &&
                usedTargets.TryGetValue(plan.TargetKey, out var targetOwner))
            {
                plan.Blocked = $"与通道「{targetOwner}」使用同一目标会话";
                continue;
            }

            if (!plan.Local && plan.Channel is { AgentPort: > 0 } agentChannel &&
                usedAgents.TryGetValue(agentChannel.AgentPort, out var portOwner))
            {
                plan.Blocked = $"与通道「{portOwner}」的代理端口冲突";
                continue;
            }

            if (!plan.Local && remoteRemaining <= 0)
            {
                plan.Blocked = "已达远程并发上限";
                continue;
            }

            if (plan.MasAccounts.Any(activeMas.Contains))
            {
                plan.Blocked = "MAS 账号正在其他通道运行";
                continue;
            }

            string? masOwner = null;
            foreach (var key in plan.MasAccounts)
            {
                if (!usedMas.TryGetValue(key, out var owner)) continue;
                masOwner = owner;
                break;
            }
            if (masOwner is not null)
            {
                plan.Blocked = $"MAS 账号与通道「{masOwner}」冲突";
                continue;
            }

            if (plan.TargetKey.Length > 0) usedTargets[plan.TargetKey] = plan.ChannelName;
            if (!plan.Local && plan.Channel is { AgentPort: > 0 } portChannel)
                usedAgents[portChannel.AgentPort] = plan.ChannelName;
            foreach (var key in plan.MasAccounts) usedMas[key] = plan.ChannelName;
            if (!plan.Local) remoteRemaining--;
        }
    }

    private static void PopulateCalendarQueue(CalendarQueuePlan plan, CalendarQueue queue,
        IReadOnlyDictionary<string, TaskDefinition> library, ISet<string> duplicateIds,
        IReadOnlyList<CalendarBinding> bindings)
    {
        var order = 1;
        var disabled = 0;
        foreach (var entry in queue.Entries ?? new List<CalendarEntry>())
        {
            if (entry is null) continue;
            if (!entry.Enabled)
            {
                disabled++;
                continue;
            }

            var taskId = (entry.TaskId ?? string.Empty).Trim();
            if (taskId.Length == 0)
            {
                var seconds = Math.Clamp(entry.WaitSeconds, 0, 3600);
                var wait = TaskConfig.CreateWait(plan.ChannelId, order++);
                wait.ChannelDisplay = plan.ChannelName;
                wait.WaitSeconds = seconds;
                wait.WaitTiming = entry.WaitTiming;
                plan.Tasks.Add(wait);
                plan.TaskNames.Add(seconds > 0 ? $"等待 {seconds} 秒" : "等待");
                continue;
            }

            if (duplicateIds.Contains(taskId))
            {
                plan.Skipped.Add($"任务 {taskId}：任务库 ID 重复");
                continue;
            }
            if (!library.TryGetValue(taskId, out var definition))
            {
                plan.Skipped.Add($"任务 {taskId}：已缺失");
                continue;
            }

            if (definition.Archived)
            {
                var archivedName = definition.Task?.DisplayName;
                plan.Skipped.Add($"{(string.IsNullOrWhiteSpace(archivedName) ? taskId : archivedName)}：已归档");
                continue;
            }
            if (definition.Task is not { } configured)
            {
                plan.Skipped.Add($"{taskId}：配置缺失");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(configured.DisplayName) ? taskId : configured.DisplayName;
            if (configured.IsFinishTask)
            {
                plan.Skipped.Add($"{label}：收尾任务不能加入排期");
                continue;
            }

            var task = configured.Clone();
            if (task.IsScriptTask)
            {
                var bindingError = ApplyCalendarBinding(task, taskId, plan.ChannelId, plan.TargetKey, bindings);
                if (bindingError is not null)
                {
                    plan.Skipped.Add($"{label}：{bindingError}");
                    continue;
                }

                var scriptError = CalendarScriptBlocked(task, plan.Local);
                if (scriptError is not null)
                {
                    plan.Skipped.Add($"{label}：{scriptError}");
                    continue;
                }

                var masError = ReadCalendarMasAccount(task, out var masKey);
                if (masError is not null)
                {
                    plan.Skipped.Add($"{label}：{masError}");
                    continue;
                }
                if (masKey is not null) plan.MasAccounts.Add(masKey);
            }

            task.Enabled = true;
            task.ChannelId = plan.ChannelId;
            task.ChannelDisplay = plan.ChannelName;
            task.ConcurrentGroup = string.Empty;
            task.Order = order++;
            plan.Tasks.Add(task);
            plan.TaskNames.Add(string.IsNullOrWhiteSpace(task.Name) ? label : task.Name.Trim());
        }

        if (disabled > 0) plan.Skipped.Add($"已停用 {disabled} 项");
        if (plan.Tasks.Count == 0) return;

        var finish = TaskConfig.CreateFinish(plan.ChannelId, order);
        finish.ChannelDisplay = plan.ChannelName;
        finish.PostTaskAction = SessionFinishModes.Normalize(queue.Finish);
        plan.Tasks.Add(finish);
    }

    private static string? ApplyCalendarBinding(TaskConfig task, string taskId, string channelId,
        string targetKey, IReadOnlyList<CalendarBinding> bindings)
    {
        var matches = bindings.Where(binding => binding is not null &&
                string.Equals((binding.TaskId ?? string.Empty).Trim(), taskId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(TaskScopePlanner.NormalizeId(binding.ChannelId), channelId,
                    StringComparison.OrdinalIgnoreCase) &&
                CalendarBindingHasOverride(binding))
            .ToList();
        if (matches.Count == 0) return null;

        var selected = matches.FirstOrDefault(binding =>
            !string.IsNullOrWhiteSpace(binding.TargetKey) &&
            string.Equals(binding.TargetKey!.Trim(), targetKey, StringComparison.OrdinalIgnoreCase));
        if (selected is null) return "通道路径绑定目标已变化，请重新确认";

        var workingDirectory = (selected.WorkingDirectory ?? string.Empty).Trim();
        var scriptPath = (selected.ScriptPath ?? string.Empty).Trim();
        var logPath = (selected.LogPath ?? string.Empty).Trim();
        var scriptChanged = false;
        if (scriptPath.Length > 0)
        {
            task.ScriptPath = ResolveCalendarPath(workingDirectory, scriptPath);
            scriptChanged = true;
        }
        else if (workingDirectory.Length > 0 && !string.IsNullOrWhiteSpace(task.ScriptPath) &&
                 !CalendarPathIsAbsolute(task.ScriptPath.Trim()))
        {
            task.ScriptPath = ResolveCalendarPath(workingDirectory, task.ScriptPath.Trim());
            scriptChanged = true;
        }

        if (logPath.Length > 0) task.ExternalLogPath = ResolveCalendarPath(workingDirectory, logPath);
        if (scriptChanged && task.MasPlugin is not null) task.SynchronizeMasScriptRoot();
        return null;
    }

    private static bool CalendarBindingHasOverride(CalendarBinding binding) =>
        !string.IsNullOrWhiteSpace(binding.ScriptPath) ||
        !string.IsNullOrWhiteSpace(binding.WorkingDirectory) ||
        !string.IsNullOrWhiteSpace(binding.LogPath);

    private static string ResolveCalendarPath(string workingDirectory, string path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0 || workingDirectory.Length == 0 || CalendarPathIsAbsolute(trimmed)) return trimmed;
        try
        {
            return Path.Combine(workingDirectory, trimmed);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            FailureLog.Write("calendar-path.combine", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return trimmed;
        }
    }

    private static bool CalendarPathIsAbsolute(string path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;
        if (trimmed.StartsWith('%') || trimmed.StartsWith('\\') || trimmed.StartsWith('/')) return true;
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':') return true;
        try
        {
            return Path.IsPathRooted(trimmed);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            FailureLog.Write("calendar-path.rooted", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
    }

    internal string? CalendarTaskBlockedReason(CalendarDocument doc, string taskId, string channelId, TaskConfig task)
    {
        if (task is null) return "配置缺失";
        if (task.IsFinishTask) return "收尾任务不能加入排期";
        var normalizedChannel = TaskScopePlanner.NormalizeId(channelId);
        var checkedTask = task.Clone();
        if (!task.IsScriptTask)
            return doc is null ? null : ReadCalendarMasAccount(checkedTask, out _, logErrors: false);

        if (doc is not null)
        {
            var targetKey = normalizedChannel.Length == 0
                ? CalendarLocalTargetKey()
                : CalendarTargetKey(normalizedChannel);
            var bindingError = ApplyCalendarBinding(checkedTask, taskId, normalizedChannel, targetKey,
                doc.Bindings ?? new List<CalendarBinding>());
            if (bindingError is not null) return bindingError;
        }
        var script = CalendarScriptBlocked(checkedTask, normalizedChannel.Length == 0);
        if (script is not null) return script;
        return ReadCalendarMasAccount(checkedTask, out _, logErrors: false);
    }

    private static string? CalendarScriptBlocked(TaskConfig task, bool local)
    {
        var path = (task.ScriptPath ?? string.Empty).Trim();
        if (path.Length == 0) return "脚本入口未配置";
        if (!local) return null;

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path);
            if (task.MasPlugin is not null)
                return File.Exists(expanded) || Directory.Exists(expanded) ? null : "本地入口路径不存在";
            return File.Exists(expanded) ? null : "本地入口文件不存在";
        }
        catch (Exception error) when (error is ArgumentException or IOException or
                                       UnauthorizedAccessException or NotSupportedException)
        {
            FailureLog.Write("calendar.local-path", error);
            return "本地入口路径无法读取";
        }
    }

    private static string? ReadCalendarMasAccount(TaskConfig task, out string? masKey, bool logErrors = true)
    {
        masKey = null;
        var plugin = (task.MasPlugin ?? string.Empty).Trim();
        if (plugin.Length == 0) return null;

        string? json;
        try
        {
            json = task.ReadMasProfileJson();
        }
        catch (Exception error)
        {
            if (logErrors) FailureLog.Write("calendar.mas-profile-read", error);
            return "MAS 配置无法读取";
        }
        if (string.IsNullOrWhiteSpace(json)) return "MAS 配置未完成";

        try
        {
            MasComponents.Package? package = null;
            try
            {
                package = MasPluginResolver.Resolve(task, remote: false) ?? MasComponents.FindTarget(plugin);
            }
            catch (Exception error)
            {
                if (logErrors) FailureLog.Write("calendar.mas-package", error);
            }

            var profile = MasProfile.Parse(json, package?.ScriptType ?? string.Empty, package?.Editor);
            if (profile.AccountCount == 0 || string.IsNullOrEmpty(profile.SelectedAccountId))
                return "MAS 账号未配置";
            if (!profile.AccountEnabled) return "MAS 当前账号已停用";

            var accountId = (profile.AccountId ?? string.Empty).Trim();
            var accountName = (profile.AccountName ?? string.Empty).Trim();
            var identity = accountId.Length > 0 ? "id:" + accountId
                : accountName.Length > 0 ? "name:" + accountName
                : "uid:" + profile.SelectedAccountId;
            masKey = plugin.ToLowerInvariant() + "|" + identity.ToLowerInvariant();
            return null;
        }
        catch (Exception error)
        {
            if (logErrors) FailureLog.Write("calendar.mas-profile-invalid", error);
            return "MAS 配置无法读取";
        }
    }

    private HashSet<string> CalendarActiveMasAccounts()
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var leasedSessions = new HashSet<RdpChannelSession>();
        lock (_calendarMasGate)
        {
            _calendarMasLeases.RemoveAll(lease => lease.Session.CompletionReported ||
                !_sessions.Any(session => ReferenceEquals(session, lease.Session)));
            foreach (var lease in _calendarMasLeases)
            {
                leasedSessions.Add(lease.Session);
                foreach (var key in lease.Keys) active.Add(key);
            }
        }

        foreach (var session in _sessions)
        {
            if (session.CompletionReported || leasedSessions.Contains(session)) continue;
            foreach (var task in Tasks)
            {
                if (task is null || !task.Enabled || !task.IsScriptTask) continue;
                if (!string.Equals(TaskScopePlanner.NormalizeId(task.ChannelId), session.ChannelId,
                        StringComparison.OrdinalIgnoreCase)) continue;
                if (ReadCalendarMasAccount(task, out var key, logErrors: false) is null &&
                    key is not null)
                    active.Add(key);
            }
        }
        return active;
    }

    private void RememberCalendarMasLeases(IEnumerable<CalendarMasLease> leases)
    {
        lock (_calendarMasGate)
        {
            foreach (var lease in leases) _calendarMasLeases.Add(lease);
        }
    }

    private static ExecutionPlan MaterializeCalendarPlan(IReadOnlyList<CalendarQueuePlan> plans)
    {
        IReadOnlyList<TaskConfig> local = Array.Empty<TaskConfig>();
        var remote = new List<ChannelPlan>();
        foreach (var plan in plans)
        {
            if (plan.Local)
            {
                local = plan.Tasks;
                continue;
            }
            if (plan.Channel is null) continue;
            remote.Add(new ChannelPlan(plan.Channel.Clone(), plan.Tasks));
        }
        return new ExecutionPlan(local, remote, Array.Empty<SkippedChannelPlan>());
    }

    private bool CalendarSessionHandedOff(bool remote, RdpChannelSession? previous, RdpChannelSession? current)
    {
        if (current is null || ReferenceEquals(previous, current)) return false;
        if (remote)
        {
            if (current.HasCommand) return true;
            if (current.CompletionReported) return false;
            return _runBatch.IsPending(current);
        }
        if (current.CompletionReported && string.Equals(current.StatusText, "本地执行启动失败",
                StringComparison.Ordinal))
            return false;
        return _runBatch.IsPending(current) || current.CompletionReported;
    }

    private static List<string> FormatCalendarPlanLines(IReadOnlyList<CalendarQueuePlan> plans)
    {
        var lines = new List<string>();
        foreach (var plan in plans)
        {
            if (plan.Ready)
            {
                var status = plan.Skipped.Count > 0 ? "部分可启动" : "可启动";
                lines.Add($"{plan.ChannelName}：{status}（{string.Join("、", plan.TaskNames)}）");
            }
            else
            {
                var reason = plan.Blocked ?? "没有可执行项";
                var names = plan.TaskNames.Count > 0
                    ? $"（{string.Join("、", plan.TaskNames)}）"
                    : string.Empty;
                lines.Add($"{plan.ChannelName}：跳过：{reason}{names}");
            }
            if (plan.Skipped.Count > 0)
            {
                lines.Add($"{plan.ChannelName}：已跳过：" +
                          string.Join("；", plan.Skipped.Distinct(StringComparer.Ordinal)));
            }
        }
        return lines;
    }

    private static string FormatCalendarQueueSummary(IEnumerable<CalendarQueuePlan> plans) =>
        string.Join("、", plans.Select(plan => $"{plan.ChannelName}（{plan.TaskNames.Count} 项）"));

    private string CalendarChannelLabel(string channelId)
    {
        var id = TaskScopePlanner.NormalizeId(channelId);
        if (id.Length == 0) return "本地执行";
        var channel = Config.Rdp.Channels.FirstOrDefault(candidate => candidate is not null &&
            string.Equals(TaskScopePlanner.NormalizeId(candidate.Id), id, StringComparison.OrdinalIgnoreCase));
        return channel?.DisplayName ?? $"已移除通道（{id}）";
    }

    private static string CalendarChannelName(string channelId, RdpChannel? channel) =>
        channelId.Length == 0 ? "本地执行" : channel?.DisplayName ?? $"已移除通道（{channelId}）";

    private static string CalendarChannelTargetKey(RdpChannel channel)
    {
        var host = RdpTargets.Normalize(channel.Host);
        return (RdpTargets.IsLocal(host) ? "本机" : host) + "/" + RdpChannelPaths.Slug(channel.User);
    }

    private static string CalendarLocalTargetKey() =>
        "本机/" + RdpChannelPaths.Slug(Environment.UserName);

    private static bool TryCalendarTime(string? value, out int minuteOfDay)
    {
        minuteOfDay = -1;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)) return false;
        minuteOfDay = parsed.Hour * 60 + parsed.Minute;
        return true;
    }

    private sealed class CalendarQueuePlan
    {
        public string ChannelId { get; init; } = string.Empty;
        public string ChannelName { get; init; } = string.Empty;
        public RdpChannel? Channel { get; init; }
        public string TargetKey { get; init; } = string.Empty;
        public List<TaskConfig> Tasks { get; } = new();
        public List<string> TaskNames { get; } = new();
        public List<string> Skipped { get; } = new();
        public HashSet<string> MasAccounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Blocked { get; set; }
        public bool Local => ChannelId.Length == 0;
        public bool Ready => Blocked is null && Tasks.Count > 0;
    }

    private sealed record CalendarCheckedTarget(string ChannelId, string TargetKey,
        AgentStartGate.Target Target, bool Ready);

    private sealed record CalendarMasLease(RdpChannelSession Session, IReadOnlyList<string> Keys);
}
