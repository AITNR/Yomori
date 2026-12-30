using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Runs;

namespace Yomori.UseCases.Scheduling;

internal interface ICalendarEffects
{
    bool OnOwnerThread { get; }
    bool ConfigurationTransitionPending => false;
    bool TransferBusy { get; }
    bool LocalEnabled { get; }
    RdpConfig Rdp { get; }
    DateTimeOffset Now { get; }
    void AppendLog(string message);
    Task OnOwner(Action action, string? correlation = null, string operation = "calendar-start");
    void Post(Action action, string? correlation = null, string operation = "calendar-post");
    bool IsOnline(RdpChannel channel);
    bool IsBusyForDailyPlan(RdpChannel channel);
    AgentStartGate.Target Target(RdpChannel channel);
    Task<AgentStartGate.Check> CheckAgent(AgentStartGate.Target target);
    Task<CalendarChannelPreparation.RdpObservation> CheckRdp(RdpChannel channel);
    void StartScheduledBatch(ExecutionPlan plan, ChannelLaunchPolicy policy, IReadOnlyDictionary<string, CalendarLaunchContext> contexts);
    void AddDailyScopes(ExecutionPlan plan, ChannelLaunchPolicy policy, IReadOnlyDictionary<string, CalendarLaunchContext> contexts);
}

internal sealed class CalendarDispatch(CalendarScheduler scheduler, CalendarStore store, RunSessionOwner runs, ICalendarEffects effects)
{
    private readonly CalendarScheduler _scheduler = scheduler;
    private readonly RunSessionOwner Runs = runs;
    private readonly CalendarStore CalendarPlans = store;
    private RunBatch _runBatch => Runs.Batch;
    private IReadOnlyList<RdpChannelSession> _sessions => Runs.Sessions;
    private bool _runAbortRequested => _runBatch.AbortRequested;
    private bool IsRunning => Runs.IsRunning;
    private RdpConfig RdpSettings => effects.Rdp;
    private AgentStartGate.Target GetAgentTarget(RdpChannel channel) => effects.Target(channel);
    private void AppendLog(string message) => effects.AppendLog(message);
    private const string CalendarRunDispatched = "dispatched";
    internal const string CalendarRunDispatchFailed = "dispatch_failed";
    private const string CalendarStartStaleMessage = "页面、日期或草稿已变化，未派发。请核对后重试。";

    private sealed class CalendarConvergenceLifetime
    {
        internal CalendarConvergenceLifetime(string batchId) => BatchId = batchId;

        internal string BatchId { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Dictionary<string, CalendarConvergenceRetryRequest> Pending { get; } =
            new(StringComparer.Ordinal);
        internal Dictionary<string, CalendarConvergenceRun> Running { get; } =
            new(StringComparer.Ordinal);

        internal void Cancel()
        {
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException error)
            {
                FailureLog.Write("dispatch.calendar-convergence-cancel-stale", error,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            }
        }
    }

    private sealed class CalendarConvergenceRun
    {
        internal CalendarConvergenceRun(CalendarConvergenceLifetime lifetime)
        {
            Lifetime = lifetime;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Cancellation.Token);
        }

        internal CalendarConvergenceLifetime Lifetime { get; }
        internal CancellationTokenSource Cancellation { get; }

        internal void Cancel()
        {
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException error)
            {
                FailureLog.Write("dispatch.calendar-convergence-run-cancel-stale", error,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            }
        }

        internal void Dispose()
        {
            try { Cancellation.Dispose(); }
            catch (ObjectDisposedException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.calendar-dispatch.convergence-run-dispose.abdfac8e", handledRoute: true);
            }
        }
    }

    private sealed record CalendarConvergenceRetryRequest(
        RdpChannelSession Session, CalendarLaunchContext Context, string BatchId, string Status, string Token);

    private int _calendarStartGate;
    private readonly object _calendarConvergenceSync = new();
    private readonly CalendarDispatchBindings _calendarBindings = new();
    private readonly HashSet<string> _calendarConvergenceRetryEvidence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CalendarConvergenceRun> _calendarConvergenceRetryRuns =
        new(StringComparer.Ordinal);
    private CalendarConvergenceLifetime? _calendarConvergenceLifetime;

    internal string CalendarTargetKey(string channelId)
    {
        var id = TaskScopePlanner.NormalizeId(channelId);
        if (id.Length == 0) return CalendarLocalTargetKey();
        var channel = RdpSettings.Channels.FirstOrDefault(candidate => candidate is not null &&
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
        return channel is null ? string.Empty : CalendarChannelTargetKey(channel);
    }

    internal string PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId = null)
    {
        if (doc is null || slot is null) return "无法读取日历安排。";

        var lines = new List<string>();
        if (!doc.CalendarMode) lines.Add("日历模式未启用：定时时段不会自动触发，可手动确认启动。");
        if (string.IsNullOrWhiteSpace(slot.Id)) lines.Add("时段缺少稳定 ID，无法登记派发。");
        if (slot.Time is not null && !CalendarCoordinator.TryCalendarTime(slot.Time, out _))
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
        if (slot.Time is not null && !CalendarCoordinator.TryCalendarTime(slot.Time, out _))
            lines.Add("时段启动时刻格式无效（应为 HH:mm）。");
        var plans = ResolveCalendarSlot(doc, slot, channelId, checkedTargets: null);
        if (plans.Count == 0) lines.Add(channelId is null ? "此时段没有安排任何通道。" : $"此时段没有安排通道「{CalendarChannelLabel(channelId)}」。");
        else lines.AddRange(FormatCalendarPlanLines(plans));
        foreach (var plan in plans)
            if (!plan.Ready && plan.Blocked is not null) blocked[plan.ChannelId] = plan.Blocked;
        return new CalendarSlotPreview(plans.Count(plan => plan.Ready), string.Join("\n", lines), blocked);
    }

    internal CalendarSlotPreview PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly, string? channelId = null)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc is null || slot is null)
            return new CalendarSlotPreview(0, "无法读取日历安排。", blocked);
        if (day != DailyCalendar.Today(effects.Now, TimeZoneInfo.Local))
            return new CalendarSlotPreview(0, "只可启动今天的安排。", blocked);

        var lines = new List<string>();
        if (!doc.CalendarMode)
            lines.Add("日历模式未启用：定时时段不会自动触发，可手动确认启动。");
        if (string.IsNullOrWhiteSpace(slot.Id)) lines.Add("时段缺少稳定 ID，无法登记派发。");
        if (slot.Time is not null && !CalendarCoordinator.TryCalendarTime(slot.Time, out _))
            lines.Add("时段启动时刻格式无效（应为 HH:mm）。");

        var plans = ResolveCalendarSlot(doc, slot, channelId, checkedTargets: null, policy: policy);
        var readyCount = 0;
        var needsConnectionCount = 0;
        foreach (var plan in plans)
        {
            if (!plan.Ready) continue;
            if (plan.NeedsConnection) needsConnectionCount++;
            else readyCount++;
        }
        if (plans.Count == 0)
            lines.Add(channelId is null
                ? "此时段没有安排任何通道。"
                : $"此时段没有安排通道「{CalendarChannelLabel(channelId)}」。");
        else
            lines.AddRange(FormatCalendarPlanLines(plans));
        foreach (var plan in plans)
            if (!plan.Ready && plan.Blocked is not null) blocked[plan.ChannelId] = plan.Blocked;
        return new CalendarSlotPreview(readyCount, string.Join("\n", lines), blocked, needsConnectionCount);
    }

    internal async Task<string> StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision,
        string? channelId = null, bool automatic = false, Func<bool>? stillCurrent = null,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly,
        CalendarExecutionScope executionScope = CalendarExecutionScope.Date,
        CancellationToken cancellationToken = default, IReadOnlyList<int>? stepOrdinals = null,
        Action<string[],string[]>? reportAdmission = null)
    {
        if (Interlocked.CompareExchange(ref _calendarStartGate, 1, 0) != 0)
            return "当前正在启动一个日历时段，请稍后再试。";

        var tracked = false;
        var generation = _scheduler.Generation;
        var stopGeneration = Runs.StopGeneration;
        var callerCurrent = stillCurrent;
        stillCurrent = () => stopGeneration == Runs.StopGeneration && (callerCurrent?.Invoke() ?? true);
        var generationToken = cancellationToken.CanBeCanceled
            ? cancellationToken
            : _scheduler.Token;
        try
        {
            if (!generationToken.IsCancellationRequested) RetryPendingCalendarDispatchConvergence();
            if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken))
                return CalendarStartStaleMessage;

            if (automatic || policy != ChannelLaunchPolicy.CalendarConnect)
            {
                policy = ChannelLaunchPolicy.OnlineOnly;
                executionScope = CalendarExecutionScope.Date;
            }
            var normalizedSlotId = (slotId ?? string.Empty).Trim();
            if (normalizedSlotId.Length == 0) return "缺少时段 ID，无法启动。";
            if (Runs.StartPending ||
                effects.TransferBusy || (IsRunning && _runAbortRequested))
                return "当前正在启动、停止或传输脚本，请稍后再试。";
            Runs.BeginPreparation();
            tracked = true;

            var doc = CalendarPlans.Read();
            var validation = CalendarCoordinator.ValidateCalendarStart(doc, day, normalizedSlotId, expectedRevision,
                automatic, effects.Now, executionScope, out var slot);
            if (validation is not null) return validation;

            var selectionError = CalendarStepSelection.Select(slot!, channelId, stepOrdinals, out var requestedSlot);
            if (selectionError is not null) return selectionError;
            var initial = ResolveCalendarSlot(doc, requestedSlot, channelId, checkedTargets: null, policy: policy);
            var targets = initial.Where(item => item.Ready && !item.Local && item.Channel is not null)
                .Select(item => new CalendarCheckedTarget(item.ChannelId, item.TargetKey,
                    GetAgentTarget(item.Channel!), false, item.Channel!.Clone(), item.Channel!))
                .GroupBy(item => item.ChannelId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
            if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken))
                return CalendarStartStaleMessage;
            using var sharing = Runs.BeforeChannelWork(targets.Select(target => target.Original));
            var checks = targets.Length == 0
                ? Array.Empty<CalendarCheckedTarget>()
                : await Task.WhenAll(targets.Select(target =>
                    sharing.Allows(target.ChannelId)
                        ? CheckCalendarTargetAsync(target, policy, generation, stillCurrent, generationToken)
                        : Task.FromResult(target with { Ready = false, Error = CodexObservationGuard.BusyReason })));
            if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken))
                return CalendarStartStaleMessage;
            var checkedTargets = checks.ToDictionary(item => item.ChannelId, StringComparer.OrdinalIgnoreCase);

            var result = "没有启动。";
            await effects.OnOwner(() =>
            {
                bool ControlCurrent() => !sharing.Token.IsCancellationRequested &&
                    checks.All(item => !item.Ready || sharing.Allows(item.ChannelId));
                if (generation != _scheduler.Generation ||
                    generationToken.IsCancellationRequested || !ControlCurrent() ||
                    (stillCurrent is not null && !stillCurrent()))
                {
                    result = CalendarStartStaleMessage;
                    return;
                }
                result = CompleteCalendarStart(day, normalizedSlotId, expectedRevision, channelId,
                    automatic, checkedTargets, policy, executionScope,
                    () => CalendarPreflightCurrent(generation, stillCurrent, generationToken) && ControlCurrent(), stepOrdinals, reportAdmission);
            });
            return result;
        }
        catch (OperationCanceledException) when (
            !CalendarPreflightCurrent(generation, stillCurrent, generationToken))
        {
            FailureLog.Write("calendar.preflight-cancelled", level: FailureLog.Level.Info,
                localOnly: true, coalesce: true);
            return CalendarStartStaleMessage;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.start", error);
            return "日历时段启动失败：" + error.Message;
        }
        finally
        {
            if (tracked) Runs.EndPreparation();
            Volatile.Write(ref _calendarStartGate, 0);
        }
    }

    private bool CalendarPreflightCurrent(long generation, Func<bool>? stillCurrent,
        CancellationToken cancellationToken) =>
        !effects.ConfigurationTransitionPending && generation == _scheduler.Generation &&
        !cancellationToken.IsCancellationRequested &&
        (stillCurrent is null || stillCurrent());

    private void EnsureCalendarPreflightCurrent(long generation, Func<bool>? stillCurrent,
        CancellationToken cancellationToken)
    {
        if (!CalendarPreflightCurrent(generation, stillCurrent, cancellationToken))
            throw new OperationCanceledException(cancellationToken);
    }

    private async Task<CalendarCheckedTarget> CheckCalendarTargetAsync(CalendarCheckedTarget check,
        ChannelLaunchPolicy policy, long generation, Func<bool>? stillCurrent,
        CancellationToken cancellationToken)
    {
        try
        {
            var error = await CalendarChannelPreparation.PreflightAsync(policy,
                () => EnsureCalendarPreflightCurrent(generation, stillCurrent, cancellationToken),
                async () =>
                {
                    var result = await effects.CheckAgent(check.Target);
                    return new CalendarChannelPreparation.AgentObservation(result.Ready,
                        result.DeploymentIssue, result.AutoStartIssue);
                },
                () => effects.CheckRdp(check.Channel),
                cancellationToken);
            return error is null ? check with { Ready = true } : check with { Error = error };
        }
        catch (OperationCanceledException) when (
            !CalendarPreflightCurrent(generation, stillCurrent, cancellationToken))
        {
            FailureLog.Write("calendar.preflight-cancelled", correlation: check.ChannelId,
                level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.agent-preflight", error, check.ChannelId, code: check.Target.AgentPort);
            return check with { Ready = false, Error = "代理预检失败或超时" };
        }
    }

    private string CompleteCalendarStart(DateOnly day, string slotId, long expectedRevision,
        string? channelId, bool automatic, IReadOnlyDictionary<string, CalendarCheckedTarget> checkedTargets,
        ChannelLaunchPolicy policy, CalendarExecutionScope executionScope, Func<bool> currentRequest, IReadOnlyList<int>? stepOrdinals, Action<string[],string[]>? reportAdmission)
    {
        if (Runs.Registering || Runs.PendingStarts > 1 ||
            effects.TransferBusy || (IsRunning && _runAbortRequested))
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

        var validation = CalendarCoordinator.ValidateCalendarStart(doc, day, slotId, expectedRevision, automatic,
            effects.Now, executionScope, out var slot);
        if (validation is not null) return validation;
        var selectionError = CalendarStepSelection.Select(slot!, channelId, stepOrdinals, out var activeSlot);
        if (selectionError is not null) return selectionError;

        if (automatic && doc.Runs.Any(run => run.Day == DailyCalendar.Key(day) && run.SlotId == "*" && run.ChannelId == "*"))
            return "未启动：今天已有迁移的每日派发记录，已阻止重复启动。";

        var plans = ResolveCalendarSlot(doc, activeSlot, channelId, checkedTargets, policy);
        var previewLines = FormatCalendarPlanLines(plans);
        var sourceLabel = executionScope switch
        {
            CalendarExecutionScope.Weekly => "每周循环",
            CalendarExecutionScope.Daily => "每日循环",
            _ => "指定日期（实际生效规则）",
        };
        AppendLog($"[日历编排] 执行来源：{sourceLabel}，时段：{activeSlot.Id}");
        foreach (var line in previewLines) AppendLog("[日历编排] " + line);
        foreach (var plan in plans)
        {
            if (plan.CompatibilityIssue is not { } issue) continue;
            var taskId = issue.TaskId.Length == 0 ? "未分配" : issue.TaskId;
            AppendLog($"[兼容检查] 任务 ID {taskId}，入口 calendar：{issue.Reason}");
        }

        var ready = plans.Where(item => item.Ready).ToList();
        if (ready.Count == 0)
        {
            if (plans.Count == 0 && channelId is not null)
                return $"没有启动：此时段没有安排通道「{CalendarChannelLabel(channelId)}」。";
            return previewLines.Count == 0
                ? "没有启动：此时段没有安排可启动的通道。"
                : "没有启动：\n" + string.Join("\n", previewLines);
        }

        // Publishing the preview may synchronously change the selection or invalidate the request.
        if (!currentRequest() || effects.TransferBusy || (IsRunning && _runAbortRequested) ||
            ready.Any(p => !p.Local && CalendarRemoteBlocked(p.Channel, p.ChannelId, p.TargetKey, checkedTargets, policy) is not null))
            return CalendarStartStaleMessage;
        List<(CalendarQueuePlan Plan, CalendarRun Run)> claims;
        List<string> occupied;
        try
        {
            // A manual subset is not a receipt for the entire scheduled queue.
            // Keep the real slot for target/owner checks; only the receipt has a separate identity.
            var receiptSlot = activeSlot;
            if (stepOrdinals is not null)
            {
                receiptSlot = activeSlot.Copy();
                receiptSlot.Id = "manual-subset:" + Guid.NewGuid().ToString("N");
            }
            (claims, occupied) = CalendarSchedule.Claim(ready, day, receiptSlot, effects.Now,
                plan => plan.ChannelId, plan => plan.TaskNames, plan => plan.ChannelName,
                candidates => CalendarCoordinator.TryClaimMany(CalendarPlans, candidates, expectedRevision, automatic));
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.claim", error);
            return "未启动：登记派发占用失败（" + error.Message + "）。";
        }

        if (claims.Count == 0)
        {
            return automatic
                ? "未启动：这些通道已有派发记录，或计划已经变化。"
                : "未启动：计划已经变化，或同一请求包含重复通道。请刷新后重试。";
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
            var contexts = claims.Where(item => !item.Plan.Local && item.Plan.Channel is not null).ToDictionary(
                item => item.Plan.ChannelId, item => new CalendarLaunchContext(day, item.Run.SlotId, expectedRevision,
                    item.Run.Token, GetAgentTarget(item.Plan.Channel!), RdpSettings.ClientMode, executionScope),
                StringComparer.OrdinalIgnoreCase);
            CalendarSchedule.Dispatch(IsRunning, () => effects.StartScheduledBatch(execution, policy, contexts),
                () => effects.AddDailyScopes(execution, policy, contexts));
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
        var bindingBatchId = batchId.Length > 0 ? batchId : _runBatch.Id;
        var linkFailed = false;
        var started = new List<CalendarQueuePlan>();
        var failed = new List<CalendarQueuePlan>();
        var unconfirmed = new List<CalendarQueuePlan>();
        foreach (var (plan, run) in claims)
        {
            var handedOff = attached.TryGetValue(plan, out var attachedSession) && attachedSession is not null;
            if (handedOff && attachedSession is not null)
                handedOff = BindCalendarSession(attachedSession, bindingBatchId, run.Token, day, run.SlotId,
                    expectedRevision, executionScope, recordAttempt: true);
            // A synchronous runner may have settled before the handoff was recorded.
            if (handedOff && attachedSession is { CompletionReported: true })
                ReleaseCalendarDispatchSession(attachedSession);
            var noted = false;
            try
            {
                noted = CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,
                    handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,
                    preserveDispatchFailure: true);
                if (!noted)
                    FailureLog.Write("calendar.link-batch-ignored", correlation: run.Token,
                        level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            }
            catch (Exception error)
            {
                linkFailed = true;
                FailureLog.Write("calendar.link-batch", error, run.Token);
            }
            if (handedOff && !noted)
            {
                unconfirmed.Add(plan);
                continue;
            }
            if (handedOff && noted)
            {
                started.Add(plan);
                AppendLog($"[日历编排] 批次 {batchId}，令牌 {run.Token}，通道 {plan.ChannelId}（{plan.ChannelName}）。");
            }
            else
            {
                failed.Add(plan);
            }
        }

        var notes = new List<string>();
        if (started.Count > 0)
            notes.Add($"已交给执行队列（批次 {batchId}）：{FormatCalendarQueueSummary(started)}。");
        if (unconfirmed.Count > 0)
            notes.Add($"已交给执行队列，但关联记录未确认：{FormatCalendarQueueSummary(unconfirmed)}。请先核对运行态势，不要重复启动。");
        if (failed.Count > 0)
        {
            var reason = dispatchError is null ? string.Empty : "：" + dispatchError.Message;
            notes.Add($"已登记但交给执行队列失败{reason}：{FormatCalendarQueueSummary(failed)}。" +
                      "这些项不会自动重试，请核对运行态势后人工处理。");
        }
        if (occupied.Count > 0)
            notes.Add(automatic
                ? $"未登记：{string.Join("、", occupied)} 已有派发记录或计划已变化。"
                : $"未登记：{string.Join("、", occupied)} 与同一请求重复或计划已变化。");
        var blocked = plans.Where(item => !item.Ready && item.Blocked is not null)
            .Select(item => $"{item.ChannelName}（{item.Blocked}）").ToList();
        if (blocked.Count > 0) notes.Add("未启动：" + string.Join("；", blocked) + "。");
        reportAdmission?.Invoke(started.Select(s => s.ChannelId).ToArray(), unconfirmed.Select(s => s.ChannelId).ToArray());
        if (linkFailed) notes.Add("批次关联写入失败，请按运行态势核对占用记录。");
        if (started.Any(item => !item.Local))
            notes.Add("等待启动回执：交给执行队列不等于代理已接收或任务已完成，请到「运行态势」核对回执和结果。");
        else if (started.Count > 0)
            notes.Add("本地执行已交给运行队列；实际结果以「运行态势」和真实任务事件为准。");

        return string.Join("\n", notes);
    }

    private bool BindCalendarSession(RdpChannelSession session, string batchId, string token,
        DateOnly day, string slotId, long revision, CalendarExecutionScope executionScope,
        bool recordAttempt = false)
    {
        if (!CalendarDispatchBinding.TryCreate(batchId, session.InstanceId, session.ChannelId, token,
                day, slotId, revision, executionScope, out var binding) || binding is null)
        {
            FailureLog.Write("calendar.token-binding-invalid", correlation: token,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
        if (recordAttempt && !_calendarBindings.TryRecordAttempt(session, binding))
        {
            FailureLog.Write("calendar.token-attempt-conflict", correlation: token,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
        if (!_calendarBindings.TryBind(session, binding))
        {
            FailureLog.Write("calendar.token-binding-conflict", correlation: token,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
        return true;
    }

    internal bool BindCalendarSession(RdpChannelSession session, CalendarLaunchContext context, string batchId)
    {
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        if (normalizedBatch.Length == 0 ||
            (context.BatchId.Length > 0 &&
             !string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal)))
            return false;
        var recordAttempt = context.SessionId.Length == 0;
        if (!context.TryBindSession(session.InstanceId)) return false;
        context.BatchId = normalizedBatch;
        return BindCalendarSession(session, normalizedBatch, context.Token, context.Day, context.SlotId,
            context.Revision, context.ExecutionScope, recordAttempt);
    }

    internal bool CalendarSessionOwnedBy(RdpChannelSession session, CalendarLaunchContext context, string batchId)
    {
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        if (normalizedBatch.Length == 0 ||
            !string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal) ||
            !string.Equals(context.SessionId, session.InstanceId, StringComparison.Ordinal))
            return false;
        if (!_calendarBindings.TryResolve(session, normalizedBatch, session.ChannelId,
                session.InstanceId, out var binding) || binding is null)
            return false;
        return string.Equals(binding.Token, context.Token, StringComparison.Ordinal) &&
               string.Equals(binding.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&
               string.Equals(binding.SlotId, context.SlotId.Trim(), StringComparison.OrdinalIgnoreCase) &&
               binding.Revision == context.Revision &&
               binding.ExecutionScope == context.ExecutionScope;
    }

    private static bool CalendarDispatchAttemptMatches(RdpChannelSession session, CalendarLaunchContext context,
        string normalizedBatch, CalendarDispatchAttempt attempt)
    {
        var binding = attempt.Binding;
        return string.Equals(binding.BatchId, normalizedBatch, StringComparison.Ordinal) &&
               string.Equals(binding.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&
               (!attempt.IsFor(session) ||
                string.Equals(binding.SessionId, session.InstanceId, StringComparison.Ordinal)) &&
               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&
               string.Equals(binding.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&
               string.Equals(binding.SlotId, context.SlotId.Trim(), StringComparison.OrdinalIgnoreCase) &&
               binding.Revision == context.Revision &&
               binding.ExecutionScope == context.ExecutionScope;
    }

    private bool CalendarDispatchSessionCurrent(RdpChannelSession session, CalendarDispatchAttempt attempt)
    {
        var current = _sessions.FirstOrDefault(candidate =>
            string.Equals(candidate.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(current, session)) return false;
        if (attempt.IsFor(session)) return true;
        return !_sessions.Any(candidate => attempt.IsFor(candidate));
    }

    private static bool CalendarRunMatchesDispatch(CalendarRun run, RdpChannelSession session,
        CalendarLaunchContext context, string normalizedBatch)
    {
        return string.Equals(run.Token, context.Token.Trim(), StringComparison.Ordinal) &&
               string.Equals(run.BatchId, normalizedBatch, StringComparison.Ordinal) &&
               string.Equals(run.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(run.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&
               string.Equals((run.SlotId ?? string.Empty).Trim(), context.SlotId.Trim(),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string CalendarConvergenceToken(CalendarLaunchContext context) =>
        (context.Token ?? string.Empty).Trim();

    private void RememberCalendarConvergenceRetry(CalendarLaunchContext context)
    {
        var token = CalendarConvergenceToken(context);
        var batchId = (context.BatchId ?? string.Empty).Trim();
        if (token.Length == 0 || batchId.Length == 0) return;
        lock (_calendarConvergenceSync)
        {
            if (_runAbortRequested ||
                !string.Equals(_runBatch.Id, batchId, StringComparison.Ordinal))
                return;
            _calendarConvergenceRetryEvidence.Add(token);
        }
    }

    private void ClearCalendarConvergenceRetry(CalendarLaunchContext context)
    {
        var token = CalendarConvergenceToken(context);
        if (token.Length == 0) return;
        lock (_calendarConvergenceSync)
        {
            _calendarConvergenceRetryEvidence.Remove(token);
            _calendarConvergenceLifetime?.Pending.Remove(token);
        }
    }

    internal bool HasCalendarConvergenceRetry(CalendarLaunchContext context)
    {
        var token = CalendarConvergenceToken(context);
        if (token.Length == 0) return false;
        lock (_calendarConvergenceSync) return _calendarConvergenceRetryEvidence.Contains(token);
    }

    private bool CalendarDispatchSettled(RdpChannelSession session, CalendarLaunchContext context,
        string normalizedBatch)
    {
        try
        {
            var matches = (CalendarPlans.Read().Runs ?? new List<CalendarRun>()).Where(candidate =>
                candidate is not null &&
                string.Equals(candidate.Token, context.Token.Trim(), StringComparison.Ordinal)).Take(2).ToList();
            return matches.Count == 1 &&
                   CalendarRunMatchesDispatch(matches[0], session, context, normalizedBatch) &&
                   string.Equals(matches[0].Status, CalendarRunDispatchFailed, StringComparison.Ordinal);
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.calendar-dispatch-confirm", error, context.Token);
            return false;
        }
    }

    internal bool ConvergeCalendarDispatchFailure(RdpChannelSession session, CalendarLaunchContext context,
        string batchId, CancellationToken cancellationToken = default)
    {
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        if (cancellationToken.IsCancellationRequested || _runAbortRequested || session.StopBeforeCommand)
            return false;
        if (normalizedBatch.Length == 0 ||
            !string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal) ||
            !string.Equals(_runBatch.Id, normalizedBatch, StringComparison.Ordinal) ||
            !_runBatch.IsPending(session))
            return false;
        if (!_calendarBindings.TryGetAttempt(session, normalizedBatch, session.ChannelId, context.Token,
                out var attempt) || attempt is null ||
            !CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt) ||
            !CalendarDispatchSessionCurrent(session, attempt))
            return false;
        try
        {
            if (cancellationToken.IsCancellationRequested || _runAbortRequested || session.StopBeforeCommand)
                return false;
            var runs = (CalendarPlans.Read().Runs ?? new List<CalendarRun>()).Where(candidate =>
                candidate is not null &&
                string.Equals(candidate.Token, context.Token.Trim(), StringComparison.Ordinal)).ToList();
            if (runs.Count != 1) return false;
            var run = runs[0];
            if (!CalendarRunMatchesDispatch(run, session, context, normalizedBatch)) return false;
            if (string.Equals(run.Status, CalendarRunDispatchFailed, StringComparison.Ordinal))
            {
                ClearCalendarConvergenceRetry(context);
                return true;
            }
            if (!string.Equals(run.Status, CalendarRunDispatched, StringComparison.Ordinal)) return false;
            if (cancellationToken.IsCancellationRequested || _runAbortRequested || session.StopBeforeCommand)
                return false;
            if (!CalendarPlans.NoteBatch(context.Token, normalizedBatch, CalendarRunDispatchFailed,
                    preserveDispatchFailure: true))
            {
                if (cancellationToken.IsCancellationRequested || _runAbortRequested || session.StopBeforeCommand)
                    return false;
                if (CalendarDispatchSettled(session, context, normalizedBatch))
                {
                    ClearCalendarConvergenceRetry(context);
                    return true;
                }
                FailureLog.Write("dispatch.calendar-dispatch-failure-ignored", correlation: context.Token,
                    level: FailureLog.Level.Info, localOnly: true, coalesce: true);
                RememberCalendarConvergenceRetry(context);
                return false;
            }
            ClearCalendarConvergenceRetry(context);
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.calendar-dispatch-failure", error, context.Token);
            if (!cancellationToken.IsCancellationRequested && !_runAbortRequested && !session.StopBeforeCommand)
                RememberCalendarConvergenceRetry(context);
            return false;
        }
    }

    private bool CalendarConvergenceRequestCurrent(CalendarConvergenceRun run,
        CalendarConvergenceRetryRequest request)
    {
        lock (_calendarConvergenceSync)
        {
            return !run.Cancellation.IsCancellationRequested &&
                   !run.Lifetime.Cancellation.IsCancellationRequested &&
                   !_runAbortRequested &&
                   ReferenceEquals(_calendarConvergenceLifetime, run.Lifetime) &&
                   string.Equals(_runBatch.Id, request.BatchId, StringComparison.Ordinal) &&
                   _runBatch.IsPending(request.Session) &&
                   !request.Session.StopBeforeCommand;
        }
    }

    private bool CalendarConvergenceLifetimeCurrent(CalendarConvergenceLifetime lifetime)
    {
        lock (_calendarConvergenceSync)
        {
            return !lifetime.Cancellation.IsCancellationRequested &&
                   ReferenceEquals(_calendarConvergenceLifetime, lifetime);
        }
    }

    private bool TryStartCalendarConvergenceRetryLocked(CalendarConvergenceLifetime lifetime,
        CalendarConvergenceRetryRequest request, out CalendarConvergenceRun? run)
    {
        run = null;
        if (lifetime.Cancellation.IsCancellationRequested ||
            lifetime.Running.ContainsKey(request.Token) ||
            _calendarConvergenceRetryRuns.ContainsKey(request.Token))
            return false;
        var created = new CalendarConvergenceRun(lifetime);
        lifetime.Running.Add(request.Token, created);
        _calendarConvergenceRetryRuns.Add(request.Token, created);
        run = created;
        return true;
    }

    internal void QueueCalendarDispatchConvergenceRetry(RdpChannelSession session, CalendarLaunchContext context,
        string batchId, string status)
    {
        var token = CalendarConvergenceToken(context);
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        if (token.Length == 0 || normalizedBatch.Length == 0) return;
        var request = new CalendarConvergenceRetryRequest(session, context, normalizedBatch, status, token);
        CalendarConvergenceRun? run = null;
        lock (_calendarConvergenceSync)
        {
            if (!_calendarConvergenceRetryEvidence.Contains(token) ||
                _runAbortRequested ||
                !string.Equals(_runBatch.Id, normalizedBatch, StringComparison.Ordinal) ||
                !string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal))
                return;
            if (_calendarConvergenceLifetime is null)
                _calendarConvergenceLifetime = new CalendarConvergenceLifetime(normalizedBatch);
            var lifetime = _calendarConvergenceLifetime;
            if (!string.Equals(lifetime.BatchId, normalizedBatch, StringComparison.Ordinal) ||
                lifetime.Cancellation.IsCancellationRequested)
                return;
            // 绑定失败后仅剩落盘重试，没有准备工作者会在停止时回报结果。
            session.AwaitingCalendarFailureRecord = !context.MayHaveSent && !session.HasCommand &&
                _runBatch.IsPending(session) && !_runBatch.IsLaunchReserved(session);
            lifetime.Pending[token] = request;
            _calendarConvergenceRetryEvidence.Remove(token);
            if (!TryStartCalendarConvergenceRetryLocked(lifetime, request, out run))
                return;
        }
        _ = RetryCalendarDispatchConvergenceAsync(run!, request);
    }

    internal void RetryPendingCalendarDispatchConvergence()
    {
        if (!effects.OnOwnerThread)
        {
            effects.Post(RetryPendingCalendarDispatchConvergence, operation: "calendar-convergence-rearm");
            return;
        }

        var starts = new List<(CalendarConvergenceRun Run, CalendarConvergenceRetryRequest Request)>();
        lock (_calendarConvergenceSync)
        {
            var lifetime = _calendarConvergenceLifetime;
            if (lifetime is null ||
                lifetime.Cancellation.IsCancellationRequested ||
                _runAbortRequested ||
                !string.Equals(_runBatch.Id, lifetime.BatchId, StringComparison.Ordinal))
                return;
            foreach (var request in lifetime.Pending.Values.ToArray())
            {
                if (!_runBatch.IsPending(request.Session) ||
                    request.Session.StopBeforeCommand)
                {
                    lifetime.Pending.Remove(request.Token);
                    _calendarConvergenceRetryEvidence.Remove(request.Token);
                    continue;
                }
                if (TryStartCalendarConvergenceRetryLocked(lifetime, request, out var run))
                    starts.Add((run!, request));
            }
        }
        foreach (var (run, request) in starts)
            _ = RetryCalendarDispatchConvergenceAsync(run, request);
    }

    private async Task RetryCalendarDispatchConvergenceAsync(CalendarConvergenceRun run,
        CalendarConvergenceRetryRequest request)
    {
        var lifetime = run.Lifetime;
        var cancellationToken = run.Cancellation.Token;
        var token = request.Token;
        var delays = new[] { 150, 500, 1500, 4000, 10000 };
        var attempted = 0;
        var confirmed = false;
        var converged = false;
        var cancelled = false;
        Exception? failure = null;
        try
        {
            foreach (var delay in delays)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(delay, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                attempted++;
                var attemptConverged = false;
                await effects.OnOwner(() =>
                {
                    if (!CalendarConvergenceRequestCurrent(run, request)) return;
                    if (!ConvergeCalendarDispatchFailure(request.Session, request.Context, request.BatchId,
                            cancellationToken))
                        return;
                    confirmed = true;
                    if (!CalendarConvergenceRequestCurrent(run, request)) return;
                    FailureLog.Write("dispatch.calendar-convergence-confirmed", correlation: token,
                        level: FailureLog.Level.Info, localOnly: true, observations: attempted);
                    Runs.Fail(request.Session, request.Status, request.BatchId, commandId: null);
                    converged = true;
                    attemptConverged = true;
                }, request.BatchId, "calendar-convergence-retry");
                if (converged || attemptConverged) return;
                if (cancellationToken.IsCancellationRequested ||
                    !CalendarConvergenceLifetimeCurrent(lifetime))
                    return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.calendar-dispatch.retry-convergence-cancel.8d0916ee", handledRoute: true);
            cancelled = true;
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.calendar-convergence-retry", error, token);
            failure = error;
        }
        finally
        {
            var deferred = false;
            lock (_calendarConvergenceSync)
            {
                if (_calendarConvergenceRetryRuns.TryGetValue(token, out var currentRun) &&
                    ReferenceEquals(currentRun, run))
                    _calendarConvergenceRetryRuns.Remove(token);
                if (lifetime.Running.TryGetValue(token, out var lifetimeRun) &&
                    ReferenceEquals(lifetimeRun, run))
                    lifetime.Running.Remove(token);
                var keepPending = !converged && !cancelled &&
                    !cancellationToken.IsCancellationRequested &&
                    !_runAbortRequested &&
                    ReferenceEquals(_calendarConvergenceLifetime, lifetime) &&
                    !lifetime.Cancellation.IsCancellationRequested &&
                    string.Equals(_runBatch.Id, request.BatchId, StringComparison.Ordinal) &&
                    _runBatch.IsPending(request.Session) &&
                    !request.Session.StopBeforeCommand;
                if (converged)
                {
                    lifetime.Pending.Remove(token);
                    if (ReferenceEquals(_calendarConvergenceLifetime, lifetime))
                        _calendarConvergenceRetryEvidence.Remove(token);
                }
                else if (keepPending)
                {
                    if (!lifetime.Pending.TryGetValue(token, out var existing) ||
                        ReferenceEquals(existing, request))
                        lifetime.Pending[token] = request;
                    _calendarConvergenceRetryEvidence.Remove(token);
                    deferred = true;
                }
                else
                {
                    if (lifetime.Pending.TryGetValue(token, out var existing) &&
                        ReferenceEquals(existing, request))
                        lifetime.Pending.Remove(token);
                    if (ReferenceEquals(_calendarConvergenceLifetime, lifetime) && !lifetime.Pending.ContainsKey(token))
                        _calendarConvergenceRetryEvidence.Remove(token);
                }
            }
            run.Dispose();
            if (deferred)
            {
                var detail = failure is not null
                    ? "界面回调异常 " + failure.GetType().Name
                    : confirmed ? "写盘已确认，界面收束未完成" : "尚未确认写盘";
                FailureLog.Write("dispatch.calendar-convergence-retry-deferred", correlation: token,
                    level: FailureLog.Level.Warning, localOnly: true, observations: attempted);
                effects.Post(() => AppendLog(
                        $"[日历编排] 批次 {request.BatchId} 的派发失败状态尚未收束，已保留待重试（{detail}）。"),
                    token, "calendar-convergence-retry-deferred");
            }
        }
    }

    internal void CancelCalendarDispatchConvergence(string operation, string? batchId = null,
        bool releaseAll = false)
    {
        CalendarConvergenceLifetime? lifetime = null;
        var runs = new List<CalendarConvergenceRun>();
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        var clearsActiveEvidence = normalizedBatch.Length > 0 &&
            string.Equals(_runBatch.Id, normalizedBatch, StringComparison.Ordinal);
        lock (_calendarConvergenceSync)
        {
            if (releaseAll)
            {
                lifetime = _calendarConvergenceLifetime;
                _calendarConvergenceLifetime = null;
                _calendarConvergenceRetryEvidence.Clear();
                runs.AddRange(_calendarConvergenceRetryRuns.Values);
                _calendarConvergenceRetryRuns.Clear();
                if (lifetime is not null)
                {
                    runs.AddRange(lifetime.Running.Values);
                    lifetime.Running.Clear();
                    lifetime.Pending.Clear();
                }
            }
            else if (normalizedBatch.Length > 0)
            {
                // A late cancellation for an old batch must never cancel the active lifetime.
                if (_calendarConvergenceLifetime is { } currentLifetime &&
                    string.Equals(currentLifetime.BatchId, normalizedBatch, StringComparison.Ordinal))
                {
                    lifetime = currentLifetime;
                    _calendarConvergenceLifetime = null;
                    _calendarConvergenceRetryEvidence.Clear();
                    runs.AddRange(lifetime.Running.Values);
                    lifetime.Running.Clear();
                    lifetime.Pending.Clear();
                }
                else if (clearsActiveEvidence)
                {
                    _calendarConvergenceRetryEvidence.Clear();
                }
                foreach (var (token, run) in _calendarConvergenceRetryRuns.ToArray())
                {
                    if (!string.Equals(run.Lifetime.BatchId, normalizedBatch, StringComparison.Ordinal))
                        continue;
                    runs.Add(run);
                    _calendarConvergenceRetryRuns.Remove(token);
                }
            }
        }

        var cancelled = runs.Distinct().ToArray();
        lifetime?.Cancel();
        foreach (var run in cancelled) run.Cancel();
        if (releaseAll) _calendarBindings.Clear();
        // 整轮停止取消记录重试，但已写出且等待回执的通道仍须验证绑定、接管轮询并补发停止。
        // 待结算的绑定由 ReleaseCalendarDispatchSession 逐一释放，最后再清除批次残留。
        else if (normalizedBatch.Length > 0 && (!clearsActiveEvidence || _runBatch.PendingCount == 0))
            _calendarBindings.ReleaseBatch(normalizedBatch);
        if (lifetime is not null || cancelled.Length > 0)
        {
            FailureLog.Write(operation, level: FailureLog.Level.Info, localOnly: true, coalesce: true,
                observations: cancelled.Length);
        }
    }

    internal void ReleaseCalendarDispatchSession(RdpChannelSession session)
    {
        CalendarDispatchBinding? binding = null;
        _calendarBindings.TryResolve(session, out binding);
        _calendarBindings.Release(session);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (binding is not null) tokens.Add(binding.Token);
        var runs = new List<CalendarConvergenceRun>();
        lock (_calendarConvergenceSync)
        {
            if (_calendarConvergenceLifetime is { } lifetime)
            {
                foreach (var pair in lifetime.Pending.ToArray())
                {
                    if (!ReferenceEquals(pair.Value.Session, session)) continue;
                    tokens.Add(pair.Key);
                    lifetime.Pending.Remove(pair.Key);
                    _calendarConvergenceRetryEvidence.Remove(pair.Key);
                }
            }
            foreach (var token in tokens)
            {
                _calendarConvergenceRetryEvidence.Remove(token);
                _calendarConvergenceLifetime?.Pending.Remove(token);
                if (!_calendarConvergenceRetryRuns.TryGetValue(token, out var found)) continue;
                _calendarConvergenceRetryRuns.Remove(token);
                if (found.Lifetime.Running.TryGetValue(token, out var lifetimeRun) &&
                    ReferenceEquals(lifetimeRun, found))
                    found.Lifetime.Running.Remove(token);
                runs.Add(found);
            }
        }
        foreach (var run in runs) run.Cancel();
    }

    private List<CalendarQueuePlan> ResolveCalendarSlot(CalendarDocument doc, CalendarSlot slot,
        string? channelId, IReadOnlyDictionary<string, CalendarCheckedTarget>? checkedTargets,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly)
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
            var channel = local ? null : RdpSettings.Channels.FirstOrDefault(candidate => candidate is not null &&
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
                : CalendarRemoteBlocked(channel, id, targetKey, checkedTargets, policy);
            if (blocked is not null)
            {
                plan.Blocked = blocked;
                continue;
            }

            plan.NeedsConnection = !local && channel is not null && !effects.IsOnline(channel);
            PopulateCalendarQueue(plan, queue, library, duplicateIds, bindings);
            if (plan.Tasks.Count == 0 && plan.CompatibilityIssue is null)
                plan.Blocked = plan.Skipped.Count > 0 ? "没有可执行的启用项" : "通道队列为空";
        }

        ApplyCalendarSlotConflicts(plans);
        return plans;
    }

    private string? CalendarLocalBlocked(string targetKey)
    {
        if (!effects.LocalEnabled) return "本地执行未启用";
        if (Runs.Active(TaskScopePlanner.LocalScopeId) is not null) return "本地通道忙碌";
        if (_sessions.Any(session => !session.CompletionReported && session.Channel is { } active &&
                string.Equals(CalendarChannelTargetKey(active), targetKey, StringComparison.OrdinalIgnoreCase)))
            return "目标会话忙碌";
        return null;
    }

    private string? CalendarRemoteBlocked(RdpChannel? channel, string channelId, string targetKey,
        IReadOnlyDictionary<string, CalendarCheckedTarget>? checkedTargets, ChannelLaunchPolicy policy)
    {
        if (channel is null) return "通道已删除";
        if (!RdpSettings.Enabled) return "远程执行未开启";
        if (!channel.Enabled) return "通道已停用";
        if (!channel.IsConfigured) return "目标账户未配置";
        if (!channel.CredentialSaved) return "登录凭据未保存";
        if (Runs.Active(channelId) is not null) return "通道忙碌";
        if (_sessions.Any(session => !session.CompletionReported && session.Channel is { } active &&
                CalendarSameTarget(active, channel, targetKey)))
            return "目标会话忙碌";
        if (!CalendarChannelPreparation.CanPrepare(policy, effects.IsOnline(channel))) return "会话代理离线";
        if (effects.IsBusyForDailyPlan(channel)) return "代理还有任务在执行";

        if (checkedTargets is not null)
        {
            if (!checkedTargets.TryGetValue(channelId, out var check)) return "代理预检未通过";
            if (!check.Ready) return check.Error is { Length: > 0 } reason ? reason : "代理预检未通过";
            if (!ReferenceEquals(check.Original, channel) || !RdpSettings.Channels.Contains(channel) ||
                check.Target != GetAgentTarget(channel) ||
                !string.Equals(check.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                return "目标已变化，请重新确认";
        }
        return null;
    }

    internal static bool CalendarSameTarget(RdpChannel active, RdpChannel channel, string targetKey)
    {
        if (channel.AgentPort > 0 && active.AgentPort == channel.AgentPort) return true;
        var expected = targetKey.Length > 0 ? targetKey : CalendarChannelTargetKey(channel);
        return expected.Length > 0 &&
               string.Equals(CalendarChannelTargetKey(active), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyCalendarSlotConflicts(List<CalendarQueuePlan> plans)
    {
        var activeRemote = _sessions.Count(session => session.IsRemote && !session.CompletionReported);
        var candidates = plans.Select(plan => new CalendarCoordinator.SlotConflictCandidate(
            plan.Ready, plan.Local, plan.TargetKey, plan.Channel?.AgentPort ?? 0, plan.ChannelName)).ToArray();
        var blocked = CalendarCoordinator.EvaluateSlotConflicts(candidates, activeRemote, RdpNativeLimits.MaxSessions);
        for (var index = 0; index < plans.Count; index++)
        {
            if (blocked[index] is { } reason) plans[index].Blocked = reason;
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
            var task = configured.Clone();
            // Only the execution copy carries the library identity. Never mutate the definition.
            task.McpTaskId = definition.Id;
            if (TaskCompatibilityGuard.IsLegacyMasTask(task))
            {
                var issue = new TaskCompatibilityIssue(task, taskId, TaskCompatibilityGuard.ReasonFor(task));
                plan.CompatibilityIssue = issue;
                plan.Blocked = issue.Reason;
                plan.Tasks.Clear();
                plan.TaskNames.Clear();
                return;
            }
            if (configured.IsFinishTask)
            {
                plan.Skipped.Add($"{label}：收尾任务不能加入排期");
                continue;
            }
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
        if (scriptPath.Length > 0)
        {
            task.ScriptPath = ResolveCalendarPath(workingDirectory, scriptPath);
        }
        else if (workingDirectory.Length > 0 && !string.IsNullOrWhiteSpace(task.ScriptPath) &&
                 !CalendarPathIsAbsolute(task.ScriptPath.Trim()))
        {
            task.ScriptPath = ResolveCalendarPath(workingDirectory, task.ScriptPath.Trim());
        }

        if (logPath.Length > 0) task.ExternalLogPath = ResolveCalendarPath(workingDirectory, logPath);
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
        if (TaskCompatibilityGuard.IsLegacyMasTask(task)) return TaskCompatibilityGuard.ReasonFor(task);
        if (task.IsFinishTask) return "收尾任务不能加入排期";
        var normalizedChannel = TaskScopePlanner.NormalizeId(channelId);
        var checkedTask = task.Clone();
        if (!task.IsScriptTask)
            return null;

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
        return script;
    }

    private static string? CalendarScriptBlocked(TaskConfig task, bool local)
    {
        var path = (task.ScriptPath ?? string.Empty).Trim();
        if (path.Length == 0) return "脚本入口未配置";
        if (!local) return null;

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path);
            return File.Exists(expanded) ? null : "本地入口文件不存在";
        }
        catch (Exception error) when (error is ArgumentException or IOException or
                                       UnauthorizedAccessException or NotSupportedException)
        {
            FailureLog.Write("calendar.local-path", error);
            return "本地入口路径无法读取";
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
        return CalendarCoordinator.WasHandedOff(remote, previous, current,
            session => session.HasCommand, session => session.CompletionReported,
            session => session.LocalRunnerStarted, session => _runBatch.IsPending(session));
    }

    private static List<string> FormatCalendarPlanLines(IReadOnlyList<CalendarQueuePlan> plans)
    {
        var lines = new List<string>();
        foreach (var plan in plans)
        {
            if (plan.Ready)
            {
                var status = plan.NeedsConnection ? "启动时自动连接" : plan.Local ? "本地可启动" : plan.Skipped.Count > 0 ? "部分可启动" : "已在线，可启动";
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
        var channel = RdpSettings.Channels.FirstOrDefault(candidate => candidate is not null &&
            string.Equals(TaskScopePlanner.NormalizeId(candidate.Id), id, StringComparison.OrdinalIgnoreCase));
        return channel?.DisplayName ?? $"已移除通道（{id}）";
    }

    private static string CalendarChannelName(string channelId, RdpChannel? channel) =>
        channelId.Length == 0 ? "本地执行" : channel?.DisplayName ?? $"已移除通道（{channelId}）";

    internal static string CalendarChannelTargetKey(RdpChannel channel)
    {
        var host = RdpTargets.Normalize(channel.Host);
        return (RdpTargets.IsLocal(host) ? "本机" : host) + "/" + RdpChannelPaths.Slug(channel.User);
    }

    private static string CalendarLocalTargetKey() =>
        "本机/" + RdpChannelPaths.Slug(Environment.UserName);

    private sealed class CalendarQueuePlan
    {
        public string ChannelId { get; init; } = string.Empty;
        public string ChannelName { get; init; } = string.Empty;
        public RdpChannel? Channel { get; init; }
        public string TargetKey { get; init; } = string.Empty;
        public List<TaskConfig> Tasks { get; } = new();
        public List<string> TaskNames { get; } = new();
        public List<string> Skipped { get; } = new();
        public TaskCompatibilityIssue? CompatibilityIssue { get; set; }
        public string? Blocked { get; set; }
        public bool NeedsConnection { get; set; }
        public bool Local => ChannelId.Length == 0;
        public bool Ready => Blocked is null && Tasks.Count > 0;
    }

    private sealed record CalendarCheckedTarget(string ChannelId, string TargetKey,
        AgentStartGate.Target Target, bool Ready, RdpChannel Channel, RdpChannel Original, string? Error = null);
}
