using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Yomori.Domain.Runs;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>应用层运行模块，仅将已接纳的宿主事件传入 Core；不持有第二份状态。</summary>
internal sealed class RunCoordinator
{
    internal const int RetainedCompletions = RunHostStateMachine.RetainedCompletions;
    private readonly RunHostStateMachine _state = new();

    internal RunPlanSnapshot Start(RunPlanSnapshot plan, string source, CancellationToken cancellationToken) =>
        _state.Start(plan, source, cancellationToken);
    internal bool Stop(string scope, string reason) => _state.Stop(scope, reason);
    internal bool SubmitFact(string sessionId, RunFact fact) => _state.SubmitFact(sessionId, fact);
    internal RunPlanSnapshot? GetSnapshot(string batchId) => _state.GetSnapshot(batchId);
    internal RunSessionSnapshot? GetSession(string batchId, string sessionId) => _state.GetSession(batchId, sessionId);
    internal int CompletionCount(string batchId) => _state.CompletionCount(batchId);
    internal bool Complete(string sessionId, RunOutcome actualResult) => _state.Complete(sessionId, actualResult);
    internal void Release(string batchId) => _state.Release(batchId);
}

/// <summary>宿主的单一观察入口。实际登记仍由 RunBatch 执行，观察失败不能改变原调用结果。</summary>
internal sealed class RunCoordinatorObserver
{
    internal RunCoordinator Coordinator { get; } = new();
    private int _failureCount;
    internal int FailureCount => Volatile.Read(ref _failureCount);

    internal bool Register(RunBatch batch, RdpChannelSession session, string source)
    {
        if (!batch.Register(session)) return false;
        Record("run.coordinator-register", batch.Id, () =>
        {
            var command = new RunCommandRequest(batch.Id, session.ChannelId, session.InstanceId,
                session.CommandId, session.IsRemote, session.Total);
            Coordinator.Start(new RunPlanSnapshot(batch.Id, source, [command]), source, CancellationToken.None);
        });
        return true;
    }

    internal void Stop(string scope, bool scriptOnly) =>
        Record("run.coordinator-stop", scope, () => Coordinator.Stop(scope, scriptOnly ? "script-only" : "user-request"));

    internal void Observe(string sessionId, DispatchAttemptState? previous, DispatchAttemptFact input, DispatchDecision decision)
    {
        if (decision.Ignored || previous is null) return;
        Record("run.coordinator-fact", sessionId, () =>
        {
            if (!Coordinator.SubmitFact(sessionId, new RunFact(previous, input, decision)))
                Reject("run.coordinator-fact-rejected", sessionId);
        });
    }

    internal void Complete(RunBatch batch, RdpChannelSession session, RunPartResult result) =>
        Record("run.coordinator-complete", batch.Id, () =>
        {
            // 宿主已清除会话的实时命令号。预留后、Begin 前的失败同样以批次保留的证据为准。
            var identity = batch.ObservedAttempt(session)?.Identity;
            var outcome = new RunOutcome(batch.Id, identity?.ChannelId ?? session.ChannelId,
                session.InstanceId, result.Stopped ? DispatchExecutionResult.Stopped :
                result.Abnormal ? DispatchExecutionResult.Failed : DispatchExecutionResult.Succeeded,
                failureStage: result.Abnormal ? "host-abnormal" : null, commandId: identity?.CommandId);
            if (!Coordinator.Complete(session.InstanceId, outcome) &&
                Coordinator.GetSession(batch.Id, session.InstanceId)?.Outcome is null)
                Reject("run.coordinator-complete-rejected", batch.Id);
        });

    internal void Release(string batchId) => Record("run.coordinator-release", batchId, () => Coordinator.Release(batchId));

    private void Reject(string operation, string correlation)
    {
        Interlocked.Increment(ref _failureCount);
        FailureLog.Write(operation, correlation: correlation, code: 1, level: FailureLog.Level.Warning,
            localOnly: true, coalesce: true);
    }

    internal void Record(string operation, string correlation, Action observation)
    {
        try { observation(); }
        catch (Exception error)
        {
            // 使用日志端的本地保护路径，避免回调统计观察者或记录原始异常文本。
            Interlocked.Increment(ref _failureCount);
            FailureLog.Write(operation, correlation: correlation, code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
    }
}
