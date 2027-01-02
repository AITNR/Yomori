using Yomori.Backend;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private ChannelRun[]? _lastRunControls;

    private PauseState ControlState(string batch, ChannelRun lane) => lane is { State: "running", Finished: null }
        ? _owner.PauseStatus(batch, lane.Channel, lane.Claim, lane.CommandId, lane.Generation)
        : PauseState.Unavailable;

    // The journal and history retain the original running/terminal states. Only the
    // active view has transient controls, including while awaiting an agent receipt.
    private RunInfo? ProjectActiveRun()
    {
        if (_active is not Guid op || _entries[op].Run is not { Channels: { } lanes } run)
        {
            _lastRunControls = null;
            return null;
        }
        var projected = lanes.Select(lane => ControlState(run.Batch, lane) switch
        {
            PauseState.Running => lane with { CanPause = true },
            PauseState.Paused => lane with { State = "paused", CanResume = true },
            PauseState.Stopping => lane with { State = "stopping" },
            PauseState.Unconfirmed => lane with { State = "uncertain", Reason = "暂停或继续的结果待核实，请勿重复发送。" },
            _ => lane
        }).ToArray();
        if (_lastRunControls == null || !projected.SequenceEqual(_lastRunControls))
        {
            _lastRunControls = projected;
            Changed("run-control", run.Batch);
        }
        return run with { Channels = projected };
    }

    private async Task<Reply> PauseRunAsync(Guid id, Command c, CancellationToken wait)
    {
        if (c.Target == null || c != new Command(c.Method, Target: c.Target, Channel: c.Channel))
            return Failure(id, "invalid", c.Method, "请指定批次和可选的通道。", "请重新读取当前批次。");
        if (_blocked || _maintenance || wait.IsCancellationRequested) return Busy(id);
        if (_active is not Guid op || _entries[op].Run is not { Channels: { } lanes } run ||
            run.Batch != c.Target || run.Batch != _owner.ActiveBatch || run.Finished != null ||
            c.Channel != null && !lanes.Any(lane => lane.Channel == c.Channel && lane.Finished == null))
            return Failure(id, "stale", c.Method, "该批次或通道已变化。", "请刷新后核对批次。");

        var paused = c.Method == "pause-run";
        var desired = paused ? PauseState.Paused : PauseState.Running;
        var pending = new List<(ChannelRun Lane, Task<bool> Receipt)>();
        var skipped = 0;
        foreach (var lane in lanes)
        {
            if (lane.Finished != null || lane.State != "running" || c.Channel != null && lane.Channel != c.Channel) continue;
            var receipt = _owner.SetPaused(run.Batch, lane.Channel, lane.Claim, lane.CommandId, lane.Generation, paused);
            if (receipt != null) pending.Add((lane, receipt));
            else if (ControlState(run.Batch, lane) != desired) skipped++;
        }
        if (pending.Count == 0)
            return Failure(id, "unavailable", c.Method, "当前没有可执行该操作的通道。", "请核对任务阶段、代理版本及回执。");

        // No pipe wait holds the ordered queue. Stop and settlement take priority,
        // and a disconnect cannot enqueue another write or undo a local change.
        var receipts = Task.WhenAll(pending.Select(p => p.Receipt));
        var release = !receipts.IsCompleted;
        if (release) _gate.Release();
        bool[] results;
        try { results = await receipts; }
        finally { if (release) await _gate.WaitAsync(CancellationToken.None); }
        var active = ProjectActiveRun();
        if (_active != op || active?.Batch != run.Batch || results.Any(ok => !ok) ||
            pending.Any(p => ControlState(run.Batch, p.Lane) != desired))
            return Failure(id, "uncertain", c.Method, "部分通道已停止、结束或未确认暂停状态。", "请刷新核对当前通道，勿重复发送。", true);
        if (skipped != 0)
            return Failure(id, "partial", c.Method, $"已确认 {pending.Count} 条通道，另有 {skipped} 条通道当前无法操作。", "请查看各通道的实际状态。");
        return new(id, Position, Run: active, ObjectId: run.Batch);
    }
}
