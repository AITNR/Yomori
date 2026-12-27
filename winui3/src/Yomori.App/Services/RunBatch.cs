using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Domain.Runs;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>主控在 UI 线程登记执行组，按会话实例结算，同一实例只能结算一次。</summary>
internal sealed class RunBatch
{
    private readonly HashSet<RdpChannelSession> _pending = new();
    private readonly List<RunPartResult> _results = new();
    private readonly Dictionary<string, DispatchAttemptState> _observedAttempts = new(StringComparer.Ordinal);
    private readonly Action<string, string> _reportDifference;
    private bool _finalized;

    internal RunBatch() : this(static (operation, correlation) =>
        FailureLog.Write(operation, correlation: correlation, level: FailureLog.Level.Warning, localOnly: true)) { }

    internal RunBatch(Action<string, string> reportDifference) => _reportDifference = reportDifference;

    internal string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    internal int PendingCount => _pending.Count;
    internal int ComparisonFailureCount { get; private set; }
    internal IReadOnlyList<RunPartResult> Results => _results;

    internal bool Register(RdpChannelSession session)
    {
        if (_finalized || session.CompletionReported || !_pending.Add(session)) return false;
        if (session.IsRemote) _observedAttempts[session.InstanceId] = DescribeAttempt(session);
        return true;
    }

    internal bool IsPending(RdpChannelSession session) => _pending.Contains(session);

    /// <summary>
    /// 以当前批次和会话快照构造一次只读领域推演状态。
    /// 会话对象自己提供实例身份，用来区分同一通道被替换前后的会话。
    /// 该适配不执行决定返回的动作，也不改变批次结算权。
    /// </summary>
    internal DispatchAttemptState DescribeAttempt(RdpChannelSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return DispatchAttemptAdapter.FromRunBatch(new RunBatchAttemptSnapshot(
            Id,
            session.ChannelId,
            session.InstanceId,
            session.CommandId,
            session.Phase,
            session.StopRequested,
            session.CompletionReported));
    }

    internal DispatchAttemptState? ObservedAttempt(RdpChannelSession session) =>
        _observedAttempts.TryGetValue(session.InstanceId, out var state) ? state : null;

    internal DispatchDecision Observe(RdpChannelSession session, DispatchAttemptFact fact)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(fact);

        var current = ObservedAttempt(session);
        if (current is null)
            return new(DescribeAttempt(session), DispatchIgnoreReason.UnownedEvent, [], "没有已登记的远程尝试。");
        if (!_pending.Contains(session) || session.CompletionReported)
            return new(current, DispatchIgnoreReason.DuplicateTerminal, [], "宿主已完成本次结算。");
        if (!current.Identity.HasOwner || current.Identity.ChannelId != session.ChannelId ||
            fact.Identity is not { HasOwner: true } identity)
            return new(current, DispatchIgnoreReason.UnownedEvent, [], "通道已变更或事实缺少归属。");

        // Begin 之前由主控绑定预留的命令。回执和轮询不能抢占空槽，Begin 之后还要匹配实时命令。
        // Decide 继续核对登记时的身份和已绑定命令，不能用新的会话快照重置证据或事件游标。
        if (session.HasCommand && session.CommandId != identity.CommandId)
            return new(current, DispatchIgnoreReason.StaleCommand, [], "事实不属于正在跟踪的命令。");
        if (!session.HasCommand && !current.Identity.HasCommand && identity.HasCommand &&
            fact.Kind is not (DispatchFactKind.Registered or DispatchFactKind.PreparationFailed or
                DispatchFactKind.WriteStarted or DispatchFactKind.WriteFailed or DispatchFactKind.StopRequested))
            return new(current, DispatchIgnoreReason.StaleCommand, [], "尚未绑定该命令。");

        var decision = DispatchAttempt.Decide(current, fact);
        if (!decision.Ignored) _observedAttempts[session.InstanceId] = decision.State;
        return decision;
    }

    internal bool TryComplete(RdpChannelSession session, RunPartResult result)
    {
        if (!_pending.Remove(session)) return false;
        _results.Add(result);
        session.MarkCompletionReported();
        if (session.IsRemote) CompareCompletion(session, result);
        return true;
    }

    // 宿主结算不补造终态。只比较原始观察值，诊断失败也必须放行后续通知和整轮收尾。
    private void CompareCompletion(RdpChannelSession session, RunPartResult result)
    {
        try
        {
            var observed = ObservedAttempt(session);
            if (CompletionDifference(observed, result) is not { } operation) return;

            // RunChannelAsync 预留 12 位十六进制命令号。无可靠命令号时只用本机生成的实例 ID。
            var command = observed?.Identity.CommandId;
            var correlation = command is { Length: 12 } && command.All(char.IsAsciiHexDigit)
                ? command : session.InstanceId;
            _reportDifference(operation, correlation);
        }
        catch (Exception)
        {
            // 写诊断本身可能失败，避免再次调用同一写入端。
            ComparisonFailureCount++;
        }
    }

    private static string? CompletionDifference(DispatchAttemptState? observed, RunPartResult actual)
    {
        if (observed is null) return "dispatch.readonly-missing";
        if (!observed.Settled)
            return !observed.HasExecutionEvidence && observed.Delivery is
                DispatchDeliveryEvidence.MayHaveBeenWritten or DispatchDeliveryEvidence.Unknown
                ? "dispatch.readonly-delivery-unknown" : "dispatch.readonly-unsettled";

        var execution = observed.Execution;
        if (execution is not (DispatchExecutionResult.Succeeded or DispatchExecutionResult.Failed or DispatchExecutionResult.Stopped))
            return "dispatch.readonly-result-unknown";
        if (actual.Stopped != (execution == DispatchExecutionResult.Stopped)) return "dispatch.readonly-stop-mismatch";
        if (actual.Abnormal != (execution == DispatchExecutionResult.Failed)) return "dispatch.readonly-abnormal-mismatch";
        return null;
    }

    internal bool TryFinalize()
    {
        if (_pending.Count != 0 || _results.Count == 0 || _finalized) return false;
        _finalized = true;
        return true;
    }
}
