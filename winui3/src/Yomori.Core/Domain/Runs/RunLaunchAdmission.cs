using System;

namespace Yomori.Domain.Runs;

/// <summary>宿主已登记的单个实例的真实启动授权。宿主拥有批次数量与结算，
/// 此对象仅将已确认的准备动作转换成一次 Core WriteCommand 指令；
/// 不保存 ACK/终态，也不伪造本机与远端的完成事实。</summary>
public sealed class RunLaunchAdmission
{
    private readonly object _gate = new();
    private readonly RunCommandRequest _registered;
    private RunMachineState _state;
    private bool _reserved;
    private string? _reservedCommandId;

    public RunLaunchAdmission(RunCommandRequest registered)
    {
        _registered = registered ?? throw new ArgumentNullException(nameof(registered));
        var start = RunStateMachine.Advance(RunMachineState.Empty,
            RunEvent.Start(new RunPlanSnapshot(registered.BatchId, "host", [registered])));
        if (!start.Accepted || start.Directives.Count != 1 ||
            start.Directives[0].Kind != RunDirectiveKind.PrepareSession)
            throw new InvalidOperationException("Core 没有接纳宿主的准备指令。");
        _state = start.State;
    }

    public bool Reserved { get { lock (_gate) return _reserved; } }

    /// <summary>宿主停止未发送实例时也向严格机提交真实停止意图。绝不生成虚构的远端停止回执；
    /// 已消费的写指令与实际运行后的 stop/retry 继续由真正会话持有。</summary>
    public void CancelBeforeWrite()
    {
        lock (_gate)
        {
            if (_state.ActiveBatch?.Find(_registered.SessionId) is not { WriteIssued: false }) return;
            var stopped = RunStateMachine.Advance(_state,
                RunEvent.Stop(_registered.BatchId, _registered.SessionId, "host-stop-before-write"));
            if (stopped.Accepted && !stopped.HasInstructions) _state = stopped.State;
        }
    }

    /// <summary>一个实际登记实例只允许一个准备工作者。远端预留号不能再换；本机无远端命令号。</summary>
    public bool TryReserve(string batchId, string channelId, string sessionId, string? commandId)
    {
        lock (_gate)
        {
            if (_reserved || !Matches(batchId, channelId, sessionId) ||
                (_registered.IsRemote ? string.IsNullOrWhiteSpace(commandId) : commandId is not null) ||
                (_registered.CommandId is { } bound && bound != commandId)) return false;
            _reserved = true;
            _reservedCommandId = commandId;
            return true;
        }
    }

    /// <summary>只在真实准备已成功且宿主仍持有该会话时被调用。先消费授权，再执行外部操作；
    /// false、异常和送达未知均不能取回指令或再次启动。</summary>
    public RunDirective? TakeWrite(string batchId, string channelId, string sessionId, string? commandId)
    {
        lock (_gate)
        {
            if (!_reserved || !Matches(batchId, channelId, sessionId) || _reservedCommandId != commandId ||
                _state.ActiveBatch?.Find(sessionId) is not { WriteIssued: false, Stage: RunSessionStage.Planned, HasStopIntent: false } slot)
                return null;

            var candidate = _state;
            if (_registered.IsRemote && slot.Command.CommandId is null)
            {
                var bind = RunStateMachine.Advance(candidate, RunEvent.BindCommand(batchId, sessionId, commandId));
                if (!bind.Accepted || bind.HasInstructions) return null;
                candidate = bind.State;
            }
            var prepared = RunStateMachine.Advance(candidate, RunEvent.SessionPrepared(batchId, sessionId));
            if (!prepared.Accepted || prepared.Directives.Count != 1 ||
                prepared.Directives[0] is not { Kind: RunDirectiveKind.WriteCommand } write ||
                write.BatchId != batchId || (write.ChannelId ?? string.Empty) != channelId ||
                write.SessionId != sessionId || write.CommandId != commandId) return null;
            _state = prepared.State;
            return write;
        }
    }

    private bool Matches(string batchId, string channelId, string sessionId) =>
        _registered.BatchId == batchId && _registered.ChannelId == channelId &&
        _registered.SessionId == sessionId;
}
