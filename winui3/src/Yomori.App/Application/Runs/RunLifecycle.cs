using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

internal enum StartRoute { Legacy, Calendar, Unavailable }

// UI-owner only. ResetSessions and IsRunning notify synchronously before dispatch is safe.
internal sealed class RunStartGate
{
    private Lease? _active;
    internal bool Busy => _active is not null;
    internal IDisposable? TryEnter() => Busy ? null : _active = new Lease(this);

    private sealed class Lease(RunStartGate owner) : IDisposable
    {
        public void Dispose()
        {
            if (ReferenceEquals(owner._active, this)) owner._active = null;
        }
    }
}

// Synchronous owner-thread operations. The host retains the one batch, its leases and all I/O.
internal static class RunLifecycle
{
    internal static bool CanLaunchLocal(RunBatch batch, RdpChannelSession session) =>
        !session.IsRemote && batch.IsPending(session) && !session.CompletionReported &&
        !batch.AbortRequested && !session.StopBeforeCommand && !session.LocalRunnerStarted;

    internal static bool StopScope(RunBatch batch, RunCoordinatorObserver observer, RdpChannelSession run,
        bool scriptOnly, Func<bool> current, Func<RdpChannelSession, bool, bool> request)
    {
        if (!current() || !batch.IsPending(run)) return false;
        observer.Stop(run.InstanceId, scriptOnly);
        return current() && batch.IsPending(run) && request(run, scriptOnly);
    }

    internal static IReadOnlyList<SkippedChannelPlan> Overflow(ExecutionPlan plan) =>
        plan.Skipped.Where(s => s.ExceedsParallelLimit).ToList();

    internal static StartRoute Route(bool calendar, bool unavailable) =>
        calendar ? StartRoute.Calendar : unavailable ? StartRoute.Unavailable : StartRoute.Legacy;

    internal static void StartLegacy(Func<bool> busy, Action save, Func<ExecutionPlan> prepare,
        Func<bool> usable, Action<ExecutionPlan> start, Action<string> reject)
    {
        if (busy()) return;
        save();
        // The save publishes synchronous callbacks; a different request may already have started.
        if (busy()) return;
        var plan = prepare();
        if (plan.IsEmpty) reject("当前没有启用的任务。");
        else if (!usable()) reject("还没有设置可执行的脚本配置。");
        else if (!busy()) start(plan);
    }

    internal static void Dispatch(RunBatch batch, Func<bool> current, RdpChannelSession? local,
        ExecutionPlan plan, Action<RdpChannelSession, IReadOnlyList<TaskConfig>> startLocal,
        Action startRemote)
    {
        if (!current()) return;
        if (local is not null && batch.IsPending(local)) startLocal(local, plan.LocalTasks);
        // Local startup may synchronously complete or trigger a new batch.
        if (plan.ToLaunch.Count != 0 && current()) startRemote();
    }

    internal static void StopAll(RunBatch batch, RunCoordinatorObserver observer,
        IEnumerable<RdpChannelSession> sessions, bool scriptOnly, Func<bool> current,
        Action cancelCalendar, Action cancelReturn, Action<RdpChannelSession, bool> stop)
    {
        batch.RequestAbort();
        var owned = sessions.ToArray();
        cancelCalendar();
        observer.Stop(batch.Id, scriptOnly);
        if (!current()) return;
        cancelReturn();
        foreach (var run in owned)
        {
            if (!current()) return;
            if (batch.IsPending(run)) stop(run, scriptOnly);
        }
    }

    internal static bool CompletePart(RunBatch batch, RunCoordinatorObserver observer,
        RdpChannelSession session, RunPartResult result, string correlation, Func<bool> current,
        Action releaseCalendar, Action endStall, Action? publish, Action refresh, Action? selectNext,
        Action cancelCalendar)
    {
        if (!current() || !batch.TryCompleteAndRetire(session, result, releaseCalendar,
            () => observer.Complete(batch, session, result), endStall, session.ReleaseEndpointLease)) return false;
        if (!current() || !PublishAccepted(batch, result, correlation, current, publish, refresh, selectNext)) return false;
        if (!batch.TryFinalizeAndRetire(cancelCalendar, () => observer.Release(batch.Id))) return false;
        batch.MarkEnded(DateTimeOffset.Now);
        return current();
    }

    internal static void RegisterLegacy(RunBatch batch, RunCoordinatorObserver observer,
        IEnumerable<RdpChannelSession> sessions)
    {
        foreach (var session in sessions) observer.Register(batch, session, "legacy");
    }

    internal static void Observe(RunBatch batch, RunCoordinatorObserver observer, RdpChannelSession session,
        DispatchFactKind kind, long eventSequence, DispatchExecutionResult result, bool mayHaveBeenWritten,
        string? failureStage, string? commandId)
    {
        try
        {
            if (!batch.IsPending(session)) return;
            var described = batch.DescribeAttempt(session).Identity;
            // An explicitly empty command belongs to pre-dispatch; only null inherits the session ID.
            var identity = commandId is null || string.Equals(described.CommandId, commandId, StringComparison.Ordinal)
                ? described : described with { CommandId = commandId };
            var previous = batch.ObservedAttempt(session);
            var fact = new DispatchAttemptFact(
                kind, identity, eventSequence, result, mayHaveBeenWritten, failureStage);
            var decision = batch.Observe(session, fact);
            observer.Observe(session.InstanceId, previous, fact, decision);
            if (decision.Ignored && decision.IgnoreReason is not DispatchIgnoreReason.DuplicateEvent
                and not DispatchIgnoreReason.OutOfOrderEvent)
                FailureLog.Write("dispatch.readonly-observation", correlation: identity.CommandId,
                    code: (int)decision.IgnoreReason,
                    observations: eventSequence is >= int.MinValue and <= int.MaxValue ? (int)eventSequence : null,
                    level: FailureLog.Level.Warning, coalesce: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.readonly-observation-failed", error, session.CommandId,
                level: FailureLog.Level.Warning, coalesce: true);
        }
    }

    // Called only after TryCompleteAndRetire. Never finalize a replacement batch after a UI callback.
    internal static bool PublishAccepted(RunBatch batch, RunPartResult result, string correlation,
        Func<bool> current, Action? publish, Action refresh, Action? selectNext)
    {
        FailureLog.Write(result.Stopped ? "run.part-stopped" : result.Abnormal ? "run.part-failed" : "run.part-completed",
            correlation: correlation, level: result.Abnormal ? FailureLog.Level.Error : FailureLog.Level.Info,
            observations: batch.PendingCount);
        if (publish is not null) Step("run.publish-part-result", publish);
        if (!current()) return false;
        if (batch.PendingCount == 0) return true;
        Step("run.publish-part-panel", refresh);
        if (selectNext is not null && current()) Step("run.select-next-channel", selectNext);
        return false;

        void Step(string operation, Action action)
        {
            try { action(); }
            catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        }
    }
}
