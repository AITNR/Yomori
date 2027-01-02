namespace Yomori.Host;

internal sealed partial class HostState
{
    private Task<string?>? _observation;
    private Guid? _observing;
    private readonly Dictionary<Guid, string> _recoveryWarnings = new();
    private string? RecoveryWarning => FirstUnresolved is Guid first ? _recoveryWarnings.GetValueOrDefault(first) : null;

    // Rotate over unresolved runs, even when a non-run entry is first in the review UI.
    // Only one disk read at a time. A late result cannot restore an acknowledged hold.
    private void TickRecovery()
    {
        if (_observation is { IsCompleted: false }) return;
        if (_observation is { } completed)
        {
            _observation = null;
            if (completed.Exception is { } error)
                Yomori.Services.FailureLog.Write("workspace.recovery-sample", error, localOnly: true);
            if (_observing is Guid id && _entries.TryGetValue(id, out var entry) && Unresolved(entry))
            {
                var previous = _recoveryWarnings.GetValueOrDefault(id);
                var message = completed.IsCompletedSuccessfully ? completed.Result : "暂时无法核实原批次进程，请检查工作区记录。";
                if (message == null && previous != null) message = "未再观察到原进程，结果仍未知，请核实中断记录。";
                if (message != null && message != previous)
                {
                    _recoveryWarnings[id] = message;
                    Changed("process-observation", id.ToString("N"));
                }
            }
        }
        if (!_blocked) { _observing = null; return; }
        Guid? first = null, next = null;
        foreach (var (key, pending) in _entries)
        {
            if (pending.Run == null || !Unresolved(pending)) continue;
            if (!first.HasValue || key.CompareTo(first.Value) < 0) first = key;
            if (_observing.HasValue && key.CompareTo(_observing.Value) > 0 &&
                (!next.HasValue || key.CompareTo(next.Value) < 0)) next = key;
        }
        _observing = next ?? first;
        if (_observing is Guid selected && _entries[selected].Run is { } run)
            _observation = Task.Run(() => _activity.RecoveryHold(run.Batch));
    }
}
