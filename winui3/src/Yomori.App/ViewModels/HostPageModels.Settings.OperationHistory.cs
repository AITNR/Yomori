namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    OperationHistoryReader ISettingsPage.OpenOperationHistory()
    {
        // Maintenance and pending operations must not block inspection of this ledger.
        var generation = _session.InteractionGeneration;
        var epoch = Current?.Position.Epoch ?? Guid.Empty;
        return new(epoch,
            () => !_detached && _session.Connected && generation == _session.InteractionGeneration
                ? Current?.Position : null,
            offset => _session.SendForEpochAsync(new("diagnostics", Offset: offset), epoch));
    }
}
