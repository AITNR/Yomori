namespace Yomori.Host;

internal sealed partial class HostState
{
    // ExitBusy includes active work, the run owner, pending operations and input holds.
    // Scheduled grants do not authorize manual runs. Never read the calendar on the tray STA.
    private bool CanReviewTodayLocked() => !ExitBusy && !_maintenance && !ShutdownPending &&
        !_autoExit.HasValue && !_autoClosing.HasValue && !_config.WizardPending && (_allowLocal || _agent != null);

    internal Func<Guid?>? ReadTrayStartReview()
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            if (!CanReviewTodayLocked()) return null;
            var position = Position;
            var version = _config.Version;
            var day = Today;
            int used = 0;
            // The click yields only a window location. Release the gate before opening WinUI.
            return () =>
            {
                if (Interlocked.Exchange(ref used, 1) != 0 || !_gate.Wait(0)) return null;
                try
                {
                    if (!CanReviewTodayLocked() || Position != position || _config.Version != version || Today != day)
                        return null;
                    return position.Epoch;
                }
                finally { _gate.Release(); }
            };
        }
        finally { _gate.Release(); }
    }
}
