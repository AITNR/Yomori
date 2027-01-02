using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private Snapshot? WizardView => !_detached && _session.Connected && !_session.HasPending &&
        Current is { Maintenance: false, Profile.Policy: not null } view ? view : null;
    Snapshot? IWizardPage.WizardSnapshot => WizardView;

    private bool WizardCurrent(Snapshot basis) => WizardView is { } now && now.Position.Epoch == basis.Position.Epoch &&
        now.Revision == basis.Revision && now.Profile?.Version == basis.Profile?.Version && now.Automatic == basis.Automatic;

    async Task<bool> IWizardPage.SaveWizardChoiceAsync(Snapshot basis, bool upload)
    {
        if (!WizardCurrent(basis) || basis.Profile?.Policy == null) return false;
        if (basis.Profile.Policy.UploadChoice == upload) return true;
        var reply = await _session.SendForEpochAsync(new Command("profile", Guid.NewGuid(), basis.Revision,
            Target: "telemetry", Enabled: upload, Version: basis.Profile.Version), basis.Position.Epoch);
        return reply.Error == null && WizardView is { } now && now.Position.Epoch == basis.Position.Epoch &&
            now.Revision == basis.Revision && now.Automatic == basis.Automatic && now.Profile?.Policy?.UploadChoice == upload;
    }

    async Task<WizardProgress> IWizardPage.ConfirmWizardSetupAsync(Snapshot basis, WizardSupplement? supplement,
        IProgress<WizardProgress> progress, CancellationToken cancellationToken)
    {
        if (!WizardCurrent(basis) || basis.Profile?.Policy?.UploadChoice == null)
            throw new InvalidOperationException("请重新核对隐私选择和配置版本。");
        var epoch = basis.Position.Epoch;
        var operation = Guid.NewGuid();
        var action = new ChannelAction("wizard-setup", Supplement: supplement);
        cancellationToken.ThrowIfCancellationRequested();
        var prompt = await _session.SendForEpochAsync(new Command("channel-prompt", Revision: basis.Revision,
            Version: basis.Profile.Version, ChannelAction: action with
            { Supplement = supplement == null ? null : supplement with { Ini = null } }), epoch);
        cancellationToken.ThrowIfCancellationRequested();
        if (prompt.Error != null || !Guid.TryParseExact(prompt.ObjectId, "N", out var ticket) || ticket == Guid.Empty ||
            !WizardCurrent(basis)) throw new InvalidOperationException("后台未确认本次初始化。");
        var terminal = false;
        try
        {
            // Keep the apply response even if the dialog closes. Cancel by the same operation
            // afterwards. A transport failure must never replay the setup request.
            var reply = await _session.SendForEpochAsync(new Command("channel-apply", operation, basis.Revision,
                Version: basis.Profile.Version, Instance: ticket, ChannelAction: action), epoch);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reply.Error != null || reply.Position.Epoch != epoch || reply.ChannelDetails?.Wizard is not { } status ||
                    status.Operation != operation || !WizardCurrent(basis)) throw new InvalidOperationException("无法核实本次初始化状态。");
                if (status.State is "ready" or "ini-required" or "failed" or "cancelled" or "uncertain")
                {
                    terminal = true;
                    return status;
                }
                if (status.State is not ("checking" or "configuring")) throw new InvalidDataException();
                progress.Report(status);
                await Task.Delay(500, cancellationToken);
                reply = await _session.SendForEpochAsync(new Command("wizard-status", Instance: operation), epoch);
            }
        }
        finally
        {
            if (!terminal)
            {
                try
                {
                    var reply = await _session.SendForEpochAsync(new Command("wizard-cancel", Instance: operation), epoch);
                    Report(reply.ChannelDetails?.Wizard is { State: "cancelled" } ? "初始化已取消。" :
                        "初始化停止结果尚待核实。已执行的更改可能保留，请重新检测。");
                }
                catch
                {
                    if (!cancellationToken.IsCancellationRequested && WizardCurrent(basis))
                        FailureLog.Write("wizard.cancel-setup", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    Report("无法确认初始化是否已停止，请核对后台状态后再试。");
                }
            }
        }
    }

    async Task<bool> IWizardPage.CompleteWizardAsync(Snapshot basis, Guid setup)
    {
        if (!WizardCurrent(basis) || basis.Profile?.Policy?.WizardPending != true || setup == Guid.Empty) return false;
        var reply = await _session.SendForEpochAsync(new Command("complete-wizard", Guid.NewGuid(), basis.Revision,
            Name: basis.Automatic ? "automatic" : "manual", Enabled: true, Version: basis.Profile.Version,
            Instance: setup), basis.Position.Epoch);
        return reply.Error == null && WizardView is { } now && now.Position.Epoch == basis.Position.Epoch &&
            now.Profile?.Policy?.WizardPending == false;
    }
}
