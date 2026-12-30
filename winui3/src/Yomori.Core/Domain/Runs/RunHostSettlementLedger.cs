using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Yomori.Domain.Runs;

/// <summary>实际宿主提供已登记的会话对象和真实结算结果。账本只负责身份、入场许可、
/// 一次结果接纳及一次批次终结；不执行指令、不推断远端事实、不调用宿主或任何资源回调。</summary>
public sealed class RunHostSettlementLedger<TSession, TResult>
    where TSession : class where TResult : class
{
    private readonly object _gate = new();
    private readonly string _batchId;
    private readonly Dictionary<TSession, RunLaunchAdmission> _pending = new(ReferenceEqualityComparer.Instance);
    // 已结算的同一个对象不允许重新登记；弱墓碑避免长批次积攒已释放会话。
    private readonly ConditionalWeakTable<TSession, object> _retired = new();
    private static readonly object RetiredMarker = new();
    private readonly List<TResult> _results = new();
    private bool _finalized;

    public RunHostSettlementLedger(string batchId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        _batchId = batchId;
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }
    public bool IsFinalized { get { lock (_gate) return _finalized; } }
    // 返回本次读取的快照；保留宿主真实结果对象及其接受顺序，不给调用方写入内部清单。
    public IReadOnlyList<TResult> Results { get { lock (_gate) return _results.ToArray(); } }

    public bool CanRegister(TSession session)
    {
        lock (_gate) return CanRegisterLocked(session);
    }

    private bool CanRegisterLocked(TSession session) =>
        !_finalized && !_pending.ContainsKey(session) && !_retired.TryGetValue(session, out _);

    public bool TryRegister(TSession session, RunCommandRequest command)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(command);
        lock (_gate)
        {
            if (!CanRegisterLocked(session) || command.BatchId != _batchId) return false;
            _pending.Add(session, new RunLaunchAdmission(command));
            return true;
        }
    }

    public bool IsPending(TSession session)
    {
        lock (_gate) return _pending.ContainsKey(session);
    }

    public bool TryReserveLaunch(TSession session, string channelId, string sessionId, string? commandId)
    {
        lock (_gate) return _pending.TryGetValue(session, out var admission) &&
            admission.TryReserve(_batchId, channelId, sessionId, commandId);
    }

    public bool IsLaunchReserved(TSession session)
    {
        lock (_gate) return _pending.TryGetValue(session, out var admission) && admission.Reserved;
    }

    public RunDirective? TakeWriteDirective(TSession session, string channelId, string sessionId, string? commandId)
    {
        lock (_gate) return _pending.TryGetValue(session, out var admission)
            ? admission.TakeWrite(_batchId, channelId, sessionId, commandId) : null;
    }

    // 返回 true 仅表示仍拥有当前槽位：已经取过写命令的实例仍可由宿主发真实 Stop。
    public bool TryCancelPendingLaunch(TSession session)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(session, out var admission)) return false;
            admission.CancelBeforeWrite();
            return true;
        }
    }

    // 只在宿主交付真实结果时调用；本机结束及远端送达未知都不需要补造远端终态。
    public bool TryAcceptHostResult(TSession session, TResult actualResult)
    {
        ArgumentNullException.ThrowIfNull(actualResult);
        lock (_gate)
        {
            if (!_pending.Remove(session)) return false;
            _retired.Add(session, RetiredMarker);
            _results.Add(actualResult);
            return true;
        }
    }

    public bool TryFinalize()
    {
        lock (_gate)
        {
            if (_pending.Count != 0 || _results.Count == 0 || _finalized) return false;
            _finalized = true;
            return true;
        }
    }
}
