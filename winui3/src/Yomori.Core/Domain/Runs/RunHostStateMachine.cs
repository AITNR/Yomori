using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Yomori.Domain.Runs;

/// <summary>每个实例只保留最后一次有效变化和宿主结果，不保存整条轮询历史。</summary>
public sealed record RunSessionSnapshot(RunCommandRequest Command, RunFact? LastFact = null,
    long FactCount = 0, string? StopReason = null, RunOutcome? Outcome = null);

/// <summary>
/// 生产宿主状态机：宿主已登记、已接受的事实和结算结果依序进入唯一投影。
/// 严格指令状态机 RunStateMachine 不替代真实宿主闸门。这里不捏造远端终态、
/// 也不要求本机任务或宿主的送达未知结算制造远端事实。
/// </summary>
public sealed class RunHostStateMachine
{
    // 某个通道长时间未结束时，其他通道仍可连续追加。只保留最近的完成明细，累计数独立保存。
    public const int RetainedCompletions = 32;

    private sealed class BatchState(string id, string source)
    {
        internal readonly string Id = id;
        internal readonly Dictionary<string, RunSessionSnapshot> Sessions = new(StringComparer.Ordinal);
        public int CompletionCount;
        private readonly HashSet<string> _settledSessions = new(StringComparer.Ordinal);
        private readonly Queue<string> _completed = new();
        internal RunPlanSnapshot Plan => _plan ??= new(Id, source, Sessions.Values.Select(slot => slot.Command));
        private RunPlanSnapshot? _plan;

        internal void Register(RunCommandRequest command)
        {
            // 重登不是命令绑定。即使第二份计划携带不同命令号，也不能改写原实例或清空证据。
            if (_settledSessions.Contains(command.SessionId) || Sessions.ContainsKey(command.SessionId)) return;
            Sessions.Add(command.SessionId, new(command));
            _plan = null;
        }

        internal void Record(RunSessionSnapshot slot, RunFact fact)
        {
            var command = slot.Command;
            if (command.CommandId is null && fact.CommandId is { } boundId)
            {
                command = command.Bind(boundId);
                _plan = null;
            }
            Sessions[command.SessionId] = slot with { Command = command, LastFact = fact, FactCount = slot.FactCount + 1 };
        }

        internal void Finish(RunSessionSnapshot slot, RunOutcome result)
        {
            _settledSessions.Add(result.SessionId);
            Sessions[result.SessionId] = slot with { Outcome = result };
            CompletionCount++;
            _completed.Enqueue(result.SessionId);
            if (_completed.Count <= RetainedCompletions) return;
            Sessions.Remove(_completed.Dequeue());
            _plan = null;
        }
    }

    private readonly object _gate = new();
    private BatchState? _active;

    public RunPlanSnapshot Start(RunPlanSnapshot plan, string source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_active is null || _active.Id != plan.BatchId)
                _active = StartObservedBatch(plan, source);
            else
                RegisterPreparedCommands(_active, plan, RunStateMachine.PrepareHostRegistrations(plan));
            return _active.Plan;
        }
    }

    // 宿主登记成功后，首次计划从 Core 的 PrepareSession 指令建立观察槽位。
    // 不持有第二份会话状态，也不执行任何指令。宿主同批追加不等于再次 Start；
    // 它沿用已存在的身份和结算索引，不能覆盖已登记或已淘汰的实例。
    private static BatchState StartObservedBatch(RunPlanSnapshot plan, string source)
    {
        var start = RunStateMachine.Advance(RunMachineState.Empty, RunEvent.Start(plan));
        if (!start.Accepted || start.Directives.Count != plan.Commands.Count)
            throw new InvalidOperationException("Core 没有接受完整的首次运行计划。");

        var batch = new BatchState(plan.BatchId, string.IsNullOrWhiteSpace(source) ? plan.Source : source);
        RegisterPreparedCommands(batch, plan, start.Directives);
        return batch;
    }

    private static void RegisterPreparedCommands(BatchState batch, RunPlanSnapshot plan,
        IReadOnlyList<RunDirective> directives)
    {
        if (directives.Count != plan.Commands.Count || batch.Id != plan.BatchId)
            throw new InvalidOperationException("Core 运行指令数量或批次不一致。");
        // First validate the entire request, then apply. A same-batch append
        // does not reset existing evidence or re-open a completed slot.
        for (var index = 0; index < directives.Count; index++)
        {
            var prepare = directives[index];
            if (prepare.Kind != RunDirectiveKind.PrepareSession || prepare.Command is not { } command ||
                command != plan.Commands[index] || prepare.BatchId != plan.BatchId ||
                prepare.SessionId != command.SessionId || (prepare.ChannelId ?? string.Empty) != command.ChannelId ||
                prepare.CommandId != command.CommandId)
                throw new InvalidOperationException("Core 运行指令与登记的实例不一致。");
        }
        foreach (var prepare in directives) batch.Register(prepare.Command!);
    }

    public bool Stop(string scope, string reason)
    {
        lock (_gate)
        {
            if (_active is not { } batch) return false;
            var recorded = false;
            foreach (var (id, slot) in batch.Sessions.ToArray())
            {
                if (slot.Outcome is not null || (scope != batch.Id && scope != id)) continue;
                batch.Sessions[id] = slot with { StopReason = string.IsNullOrWhiteSpace(reason) ? "requested" : reason };
                recorded = true;
            }
            return recorded;
        }
    }

    public bool SubmitFact(string sessionId, RunFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        lock (_gate)
        {
            if (_active is not { } batch || fact.BatchId != batch.Id || sessionId != fact.SessionId ||
                !batch.Sessions.TryGetValue(sessionId, out var slot) || slot.Outcome is not null ||
                !slot.Command.IsRemote || slot.Command.ChannelId != fact.ChannelId) return false;

            // 第一条事实必须接在登记身份之后。此后只接续宿主上次接受的同一个不可变状态，
            // 不重新推演 ACK、进度或同序号完成，不允许重放早先接受过的变化。
            var previous = fact.Previous.Identity;
            if (slot.Command.CommandId != (previous.HasCommand ? previous.CommandId : null) ||
                (slot.LastFact is { } last && !ReferenceEquals(last.State, fact.Previous))) return false;
            batch.Record(slot, fact);
            return true;
        }
    }

    public RunPlanSnapshot? GetSnapshot(string batchId)
    {
        lock (_gate) return _active is { } batch && batch.Id == batchId ? batch.Plan : null;
    }

    public RunSessionSnapshot? GetSession(string batchId, string sessionId)
    {
        lock (_gate) return _active is { } batch && batch.Id == batchId ? batch.Sessions.GetValueOrDefault(sessionId) : null;
    }

    public int CompletionCount(string batchId)
    {
        lock (_gate) return _active is { } batch && batch.Id == batchId ? batch.CompletionCount : 0;
    }

    public bool Complete(string sessionId, RunOutcome actualResult)
    {
        ArgumentNullException.ThrowIfNull(actualResult);
        lock (_gate)
        {
            if (_active is not { } batch || batch.Id != actualResult.BatchId || !actualResult.Settled ||
                actualResult.Result is not (DispatchExecutionResult.Succeeded or DispatchExecutionResult.Failed or DispatchExecutionResult.Stopped) ||
                sessionId != actualResult.SessionId || !batch.Sessions.TryGetValue(sessionId, out var slot) ||
                slot.Outcome is not null || slot.Command.ChannelId != actualResult.ChannelId ||
                slot.Command.CommandId != actualResult.CommandId) return false;
            batch.Finish(slot, actualResult);
            return true;
        }
    }

    public void Release(string batchId)
    {
        lock (_gate)
        {
            if (_active?.Id == batchId) _active = null;
        }
    }
}
