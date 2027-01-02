using Yomori.Backend;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private readonly record struct TrayTarget(Guid Operation, string Batch);

    // TrackPopupMenu pumps messages. Keep only the identity of this run across it,
    // never the gate, a mutable entry or a command that can start a new run.
    internal (string Status, Func<bool>? Stop) ReadTrayMenu()
    {
        if (!_gate.Wait(0)) return ("后台繁忙，请重新打开菜单", null);
        try
        {
            var (status, target) = TrayStateLocked();
            if (target is not { } expected) return (status, null);
            return (status, () => TryStopFromTray(expected));
        }
        finally { _gate.Release(); }
    }

    private (string Status, TrayTarget? Target) TrayStateLocked()
    {
        if (ShuttingDown || ShutdownPending || _autoExit.HasValue) return ("后台准备退出", null);
        if (_maintenance) return ("后台维护中", null);
        if (_blocked || _entries.Values.Any(Unresolved)) return ("有操作待核实，请打开主界面", null);
        if (_repairOperation.HasValue || _inputOperation.HasValue || _modelImport.HasValue || _packages.Busy || _readingReplay)
            return ("后台繁忙，请稍后重试", null);
        if (!_active.HasValue && _owner.ActiveBatch == null) return ("当前没有运行中的批次", null);
        if (_active is not Guid op || op == Guid.Empty || !_entries.TryGetValue(op, out var entry) ||
            entry.Intent.Operation != op || entry.State != "running" ||
            entry.Run is not { State: "running", Finished: null, Channels: { Length: > 0 } lanes } run ||
            run.Operation != op || run.Batch != _owner.ActiveBatch || string.IsNullOrWhiteSpace(run.Batch))
            return ("批次状态待核实，请打开主界面", null);

        int pending = 0, paused = 0, stopping = 0;
        foreach (var lane in lanes)
        {
            if (lane.State == "uncertain") return ("通道状态待核实，请打开主界面", null);
            if (lane.Finished != null) continue;
            if (lane.State != "running") return ("通道状态待核实，请打开主界面", null);
            pending++;
            // A queue waiting for an agent can be stopped before it supports pause.
            switch (ControlState(run.Batch, lane))
            {
                case PauseState.Unconfirmed: return ("暂停或继续待核实，请打开主界面", null);
                case PauseState.Paused: paused++; break;
                case PauseState.Stopping: stopping++; break;
            }
        }
        if (pending == 0 || stopping == pending) return ("当前批次正在收尾", null);
        var status = paused == pending ? "当前批次已暂停" : "当前批次运行中";
        return (status, new TrayTarget(op, run.Batch));
    }

    private bool TryStopFromTray(TrayTarget expected)
    {
        if (!_gate.Wait(0)) return false;
        try
        {
            if (TrayStateLocked().Target != expected || !_owner.Stop(expected.Batch, null)) return false;
            Changed("stop-requested", expected.Batch);
            return true;
        }
        finally { _gate.Release(); }
    }
}
