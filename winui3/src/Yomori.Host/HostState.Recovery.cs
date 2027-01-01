namespace Yomori.Host;

internal sealed partial class HostState
{
    private Task<string?>? _observation;
    private Guid? _observing;
    private string? _recoveryWarning;
    private string? RecoveryWarning => _observing.HasValue && _observing == FirstUnresolved ? _recoveryWarning : null;

    // One read-only observation at a time. A slow disk must not delay cancellation or
    // pipe requests. This projection never settles, reclaims, restarts or kills a run.
    private void TickRecovery()
    {
        if (_observation is { IsCompleted: false }) return;
        var current = _blocked ? FirstUnresolved : null;
        if (_observation is { } completed)
        {
            _observation = null;
            if (completed.Exception is { } error)
                Yomori.Services.FailureLog.Write("workspace.recovery-sample", error, localOnly: true);
            if (current.HasValue && current == _observing)
            {
                var message = completed.IsCompletedSuccessfully ? completed.Result : "暂时无法核实原批次进程，请检查工作区记录。";
                if (message == null && _recoveryWarning != null) message = "未再观察到原进程，结果仍未知，请核实中断记录。";
                if (message != _recoveryWarning)
                {
                    _recoveryWarning = message;
                    Changed("process-observation", current.Value.ToString("N"));
                }
            }
        }
        if (current != _observing) _recoveryWarning = null;
        _observing = current;
        if (current is Guid id && _entries[id].Run is { } run)
            _observation = Task.Run(() => _activity.RecoveryHold(run.Batch));
    }
}
