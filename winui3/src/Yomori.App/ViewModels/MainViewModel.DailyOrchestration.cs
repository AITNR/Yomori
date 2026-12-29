using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal DailyPlanStore DailyPlans { get; } = new(Path.Combine(AppPaths.BaseDir, "daily_orchestration.json"));
    private bool _dailyStarting;

    internal bool EnsureDailyTaskIds()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<(TaskConfig Task, string? Previous, string Next)>();
        foreach (var task in Tasks)
        {
            if (!task.IsScriptTask) continue;
            var old = task.DailyPlanId;
            if (old is not null && Guid.TryParseExact(old, "N", out _) && known.Add(old)) continue;
            var id = Guid.NewGuid().ToString("N");
            known.Add(id);
            changes.Add((task, old, id));
        }
        return changes.Count == 0 || TrySaveEdit("daily-plan.task-ids", Guid.NewGuid().ToString("N"),
            () => { foreach (var row in changes) row.Task.DailyPlanId = row.Next; },
            () => { foreach (var row in changes) row.Task.DailyPlanId = row.Previous; });
    }

    private static string DailyTargetKey(RdpChannel channel)
    {
        var host = RdpTargets.Normalize(channel.Host);
        return (RdpTargets.IsLocal(host) ? "本机" : host) + "/" + RdpChannelPaths.Slug(channel.User);
    }

    private string? DailyChannelBlocked(RdpChannel channel)
    {
        if (!RdpSettings.Enabled || !channel.Enabled) return "跳过：远程执行或该通道未启用";
        if (!channel.IsConfigured || !channel.CredentialSaved) return "跳过：账户或凭据未配置";
        if (ActiveRunForScope(channel.Id) is not null
            || _sessions.Any(s => !s.CompletionReported && s.Channel is { } active &&
                (active.AgentPort == channel.AgentPort ||
                 string.Equals(DailyTargetKey(active), DailyTargetKey(channel), StringComparison.OrdinalIgnoreCase))))
            return "跳过：通道或目标会话忙碌";
        if (!_agentSessions.IsOnline(channel)) return "跳过：会话代理离线";
        if (_agentSessions.IsBusyForDailyPlan(channel)) return "跳过：代理还有任务在执行";
        return null;
    }

    internal static string? DailyTaskBlocked(TaskConfig task)
    {
        if (!TaskCompatibilityGuard.IsEffectivelyEnabled(task)) return "任务已在原队列停用";
        if (TaskCompatibilityGuard.IsLegacyMasTask(task)) return TaskCompatibilityGuard.ReasonFor(task);
        if (!task.HasScriptPath) return "脚本入口未配置";
        if (TaskScopePlanner.NormalizeId(task.ChannelId).Length == 0 &&
            !File.Exists(Environment.ExpandEnvironmentVariables(task.ScriptPath.Trim())))
            return "本地入口文件不存在";
        return null;
    }

    internal DailyPlanResolution PreviewDailyPlan(DailySchedule plan,
        IReadOnlyDictionary<string, (AgentStartGate.Target Target, bool Ready)>? checkedTargets = null)
    {
        var channels = new List<DailyInventoryChannel> { new("", "本地执行",
            !Config.LocalExecutionEnabled ? "跳过：本地执行未启用"
            : ActiveRunForScope("") is not null ? "跳过：本地通道忙碌" : null) };
        foreach (var channel in Config.Rdp.Channels)
        {
            var blocked = DailyChannelBlocked(channel);
            if (blocked is null && checkedTargets is not null &&
                (!checkedTargets.TryGetValue(channel.Id, out var result) || !result.Ready
                    || result.Target != GetAgentTarget(channel)))
                blocked = "跳过：代理预检未通过或目标已变化";
            channels.Add(new(channel.Id, channel.DisplayName, blocked, DailyTargetKey(channel),
                channel.AgentPort > 0 ? channel.AgentPort.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
        }

        var tasks = DailyScripts().Select(t => new DailyInventoryTask(t.DailyPlanId!,
            TaskScopePlanner.NormalizeId(t.ChannelId), t.DisplayName, DailyTaskBlocked(t))).ToArray();
        var activeRemotes = _sessions.Count(s => s.IsRemote && !s.CompletionReported);
        return DailyPlanResolver.Resolve(plan, channels, tasks, RdpNativeLimits.MaxSessions - activeRemotes);
    }

    internal IEnumerable<TaskConfig> DailyScripts() =>
        Tasks.Where(t => t.IsScriptTask && !string.IsNullOrWhiteSpace(t.DailyPlanId))
            .GroupBy(t => t.DailyPlanId!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .Select(g => g.Single());

    internal async Task<string> StartDailyPlanAsync(DateOnly day, long expectedRevision)
    {
        if (_dailyStarting || StartPending || ScriptTransferGate.BlocksStart
            || (IsRunning && _runAbortRequested))
            return "当前正在启动、停止或传输脚本，请稍后再试。";
        if (day != DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local)) return "只可手动启动今天的安排。";
        var calendarBlocked = CalendarV2DailyStartBlocked(day);
        if (calendarBlocked is not null) return calendarBlocked;
        _dailyStarting = true;
        _pendingScriptStarts++;
        try
        {
            var doc = DailyPlans.Read();
            if (doc.Revision != expectedRevision) return "计划已经变化，请刷新后重新确认。";
            if (doc.Runs.ContainsKey(DailyCalendar.Key(day))) return "今天已有派发记录，不重复启动。";

            var saved = doc.Resolve(day);
            var preliminary = PreviewDailyPlan(saved);
            if (preliminary.Ready.Channels.Count == 0) return "今天没有可启动的通道；请先查看预检。";
            var targetIds = preliminary.Ready.Channels.Where(c => c.ChannelId.Length != 0)
                .Select(c => c.ChannelId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = Config.Rdp.Channels.Where(c => targetIds.Contains(c.Id))
                .Select(c => (c.Id, Target: GetAgentTarget(c))).ToArray();
            var checkedTargets = (await Task.WhenAll(targets.Select(ProbeAsync)))
                .ToDictionary(x => x.Id, x => (x.Target, x.Ready), StringComparer.OrdinalIgnoreCase);
            var result = "没有启动。";
            await RunOnUiThreadAsync(() =>
            {
                // Recheck after the async probe and before claiming the day or attaching work.
                if (ScriptTransferGate.BlocksStart || (IsRunning && _runAbortRequested))
                {
                    result = "状态已变化，未启动。";
                    return;
                }

                var blockedAfterProbe = CalendarV2DailyStartBlocked(day);
                if (blockedAfterProbe is not null)
                {
                    result = blockedAfterProbe;
                    return;
                }

                var resolved = PreviewDailyPlan(saved, checkedTargets);
                foreach (var line in resolved.Lines) AppendLog("[每日编排] " + line.Describe());
                if (resolved.Ready.Channels.Count == 0)
                {
                    result = "通道状态已变化，没有可启动项；今天未占用。";
                    return;
                }
                var plan = MaterializeDailyPlan(resolved.Ready);
                if (TaskCompatibilityGuard.FirstEnabledIssue(
                    plan.LocalTasks.Concat(plan.ToLaunch.SelectMany(entry => entry.Tasks))) is { } blocked)
                {
                    LogCompatibilityRejection("daily-plan", blocked);
                    result = blocked.Reason;
                    return;
                }
                var claim = DailyPlans.TryClaim(day, expectedRevision, resolved.Ready, DateTimeOffset.Now, TimeZoneInfo.Local);
                if (claim is null)
                {
                    result = "日期、计划或派发状态已变化，未重复启动。";
                    return;
                }

                CalendarSchedule.Dispatch(IsRunning, () => StartCore(plan, ChannelLaunchPolicy.OnlineOnly),
                    () => AddDailyScopes(plan));
                var batchId = _runBatch.Id;
                try { DailyPlans.NoteBatch(day, claim.Token, batchId); }
                catch (Exception error) { FailureLog.Write("daily-plan.link-batch", error, batchId); }
                result = $"已交给现有执行队列（批次 {batchId}）。启动回执和结果请看「运行态势」；保存不会再启动一次。";
            });
            return result;
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                _pendingScriptStarts--;
                _dailyStarting = false;
            });
        }

        static async Task<(string Id, AgentStartGate.Target Target, bool Ready)> ProbeAsync(
            (string Id, AgentStartGate.Target Target) entry)
        {
            try { return (entry.Id, entry.Target, (await CheckChannelAgentAsync(entry.Target)).Ready); }
            catch (Exception error)
            {
                FailureLog.Write("daily-plan.agent-preflight", error, entry.Id);
                return (entry.Id, entry.Target, false);
            }
        }
    }

    private string? CalendarV2DailyStartBlocked(DateOnly day)
    {
        CalendarDocument calendar;
        try
        {
            calendar = CalendarPlans.Read();
            if (calendar is null) throw new InvalidDataException("新版日历计划为空。");
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.calendar-v2-check", error);
            return "无法读取新版日历计划，未启动旧版每日编排。请检查日历文件后再试。";
        }

        if (calendar.CalendarMode)
            return "已启用新版日历模式，旧版每日编排不会自动或手动启动；请在「编排」中查看并手动执行。";

        var today = DailyCalendar.Key(day);
        if ((calendar.Runs ?? new List<CalendarRun>()).Any(run => run is not null &&
                string.Equals(run.Day, today, StringComparison.Ordinal)))
            return "新版日历今天已有派发记录，旧版每日编排不会重复执行整日安排。";

        return null;
    }

    private ExecutionPlan MaterializeDailyPlan(DailySchedule snapshot)
    {
        IReadOnlyList<TaskConfig> local = Array.Empty<TaskConfig>();
        var remote = new List<ChannelPlan>();
        var scripts = Tasks.Where(t => t.IsScriptTask && t.DailyPlanId is not null)
            .GroupBy(t => t.DailyPlanId!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
        foreach (var selection in snapshot.Channels)
        {
            var ordered = selection.TaskIds.Select(id => scripts[id].Clone()).ToList();
            // 每日编排是单通道顺序队列，不改写普通任务入口的并发配置。
            for (var i = 0; i < ordered.Count; i++)
            {
                ordered[i].Order = i + 1;
                ordered[i].ConcurrentGroup = "";
            }
            var finish = TaskScopePlanner.TasksForScope(Tasks, selection.ChannelId).FirstOrDefault(t => t.IsFinishTask);
            if (finish is not null)
            {
                var tail = finish.Clone();
                tail.Order = ordered.Count + 1;
                ordered.Add(tail);
            }
            if (selection.ChannelId.Length == 0) local = ordered;
            else remote.Add(new(Config.Rdp.Channels.First(c => string.Equals(c.Id, selection.ChannelId,
                StringComparison.OrdinalIgnoreCase)).Clone(), ordered));
        }
        return new(local, remote, Array.Empty<SkippedChannelPlan>());
    }

    private void AddDailyScopes(ExecutionPlan plan, ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly,
        IReadOnlyDictionary<string, CalendarLaunchContext>? contexts = null)
    {
        RdpChannelSession? local = null;
        if (plan.LocalTasks.Count > 0) local = RegisterDailyScope(null, plan.LocalTasks.Count);
        var remote = new List<ChannelPlan>();
        var registered = new List<(ChannelPlan Plan, RdpChannelSession Session)>();
        foreach (var entry in plan.ToLaunch)
        {
            var session = RegisterDailyScope(entry.Channel, entry.Tasks.Count);
            if (session is null) continue;
            registered.Add((entry, session));
        }
        if (contexts is not null)
        {
            foreach (var (entry, session) in registered)
            {
                if (!contexts.TryGetValue(entry.Channel.Id, out var context))
                {
                    FailureLog.Write("calendar.context-missing", correlation: _runBatch.Id,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    FinishScopeStartup(session, "缺少日历派发占用", _runBatch.Id, commandId: null);
                    continue;
                }
                if (!BindCalendarSession(session, context, _runBatch.Id))
                {
                    FailureLog.Write("calendar.session-binding-rejected", correlation: _runBatch.Id,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    FinishScopeStartup(session, "日历会话归属已变化", _runBatch.Id, commandId: null);
                    continue;
                }
                remote.Add(entry);
            }
        }
        else
        {
            foreach (var (entry, _) in registered) remote.Add(entry);
        }
        RaiseSessionsChanged();
        if (local is not null) StartLocalRun(local, plan.LocalTasks);
        if (remote.Count > 0) _ = RunChannelsAsync(remote, policy: policy, contexts: contexts);
        RaisePanelChanged();
    }

    private RdpChannelSession? RegisterDailyScope(RdpChannel? channel, int count)
    {
        var id = channel?.Id ?? "";
        if (ActiveRunForScope(id) is not null) return null;
        var run = CreateRunSession(channel, count);
        if (!_runObserver.Register(_runBatch, run, "daily"))
        {
            FailureLog.Write("daily-plan.scope-registration-rejected", correlation: _runBatch.Id);
            return null;
        }
        var index = _sessions.FindIndex(s => string.Equals(s.ChannelId, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) _sessions.Add(run);
        else
        {
            if (ReferenceEquals(_activeSession, _sessions[index])) ActiveSession = run;
            _sessions[index] = run;
        }
        if (_activeSession is null) ActiveSession = run;
        return run;
    }
}
