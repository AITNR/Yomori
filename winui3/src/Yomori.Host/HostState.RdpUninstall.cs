using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private static bool ValidRdpUninstall(ChannelAction action) =>
        action == new ChannelAction("rdp-uninstall", Generation: action.Generation) &&
        action.Generation is { Length: > 0 and <= 100 } generation && generation.Split(':') is [var version, var installation] &&
        Version.TryParse(version, out var parsed) && parsed.Revision >= 0 && parsed.ToString() == version &&
        RdpTransactionStore.IsValidId(installation);

    private bool RdpUninstallBusy => ExitBusy || _maintenance || ShutdownPending || _autoExit.HasValue ||
        _autoClosing.HasValue || _window != null || _surfaces.Count != 0 || _config.WizardPending;

    private Reply RefuseRdpUninstall(Guid id) => Failure(id, "denied", "rdp-uninstall",
        "未能核实随包安装记录、组件摘要或当前系统版本。", "请检查组件来源和未完成的事务，重新检测后再确认。不会下载或运行其他卸载器。");

    // ChannelRequestAsync owns the gate and has checked the peer, epoch and command shape.
    private async Task<Reply> PromptRdpUninstallAsync(Guid id, Command c, int peer, long started, CancellationToken wait)
    {
        if (RdpUninstallBusy) return Busy(id);
        _channelPrompt = null;
        RdpBundledUninstallTarget? target;
        _gate.Release();
        try
        {
            target = await Task.Run(() => RdpUninstallService.InspectBundledTarget(RdpReadOnlyDetector.Detect()), wait);
        }
        catch { target = null; }
        finally { await _gate.WaitAsync(); }
        if (RdpUninstallBusy) return Busy(id);
        if (wait.IsCancellationRequested || _channelPrompt != null || target == null ||
            target.Generation != c.ChannelAction!.Generation || ReadFrontend(peer) != started ||
            c.Version != _config.Version || c.Revision != _calendar.Revision) return RefuseRdpUninstall(id);
        _config.CheckCurrent();
        var ticket = Guid.NewGuid();
        _channelPrompt = new(ticket, peer, started, _clock.GetTimestamp(), c, null, target);
        return new(id, Position, ObjectId: ticket.ToString("N"));
    }

    private Reply BeginRdpUninstall(Guid id, Command c, ChannelPrompt approval)
    {
        if (RdpUninstallBusy) return Busy(id);
        if (approval.Uninstall is not { } target || target.Generation != c.ChannelAction!.Generation ||
            ReadFrontend(approval.Peer) != approval.Started) return RefuseRdpUninstall(id);
        var network = _config.WizardNetwork;
        var entry = new Entry(new Command("channel-apply", c.Operation, c.Revision,
            Target: "rdp-uninstall", Version: c.Version), "pending", Error: new Fault("pending", "rdp-uninstall",
            "后台正在核对并卸载本机组件。", "请等待原操作完成。", true));
        var pin = _config.PinCurrent();
        try { Save(entry); }
        catch { pin.Dispose(); throw; }
        _repairOperation = c.Operation;
        _wizardJob = null; // A previous setup receipt or INI request cannot outlive this change.
        Changed("rdp-uninstall", null);
        // A pending receipt keeps HostSession's durable lookup key until the terminal
        // operation query, even if the window disappears just after receiving this reply.
        _ = Task.Run(() => RunRdpUninstallAsync(entry, target, network, pin));
        return new(id, Position, entry.Error, ObjectId: c.Operation.ToString("N"), Revision: c.Revision);
    }

    private static string VerifyRdpUninstall(RdpOperationResult result, RdpBundledUninstallTarget target)
    {
        // With ExpectedBundledTarget a failed result without a transaction is a preflight refusal.
        // Once restoration starts, even a partly restored system needs operator review.
        if (!result.Success && string.IsNullOrEmpty(result.TransactionId)) return "rejected";
        var receipt = RdpTransactionStore.Load(result.TransactionId);
        if (receipt is not { Kind: RdpTransactionKind.Uninstall, FinishedAt: not null, LedgerIncomplete: false })
            return "uncertain";
        if (!result.Success && receipt.Status == RdpTransactionStatus.Failed) return "rejected";
        if (!result.Success || receipt.Status != RdpTransactionStatus.Completed || !receipt.BackupAclVerified ||
            !receipt.ServiceTouched || receipt.BundledInstallationId != target.InstallationId ||
            receipt.BundledDllSha256 != target.DllSha256 || receipt.BundledServiceDllBefore == null ||
            result.Final is not { WrapperState: RdpWrapperState.NotInstalled } final) return "uncertain";
        var actual = RdpReadOnlyDetector.Detect();
        if (actual.WrapperState != RdpWrapperState.NotInstalled || !actual.IsElevated ||
            actual.TermsrvVersion != final.TermsrvVersion || actual.TermsrvVersion + ":" + target.InstallationId != target.Generation ||
            actual.ImagePath != target.ImagePath || actual.ServiceState != (receipt.BundledServiceWasRunning ?
                RdpServiceState.Running : RdpServiceState.Stopped) ||
            !RdpRegistryService.Matches(RdpBundledWrapper.ReadNativeServiceDll(), receipt.BundledServiceDllBefore))
            return "uncertain";

        // Restore deliberately preserves externally changed values and may leave locked files.
        // Never retry restoration or delete residual files from here.
        if (receipt.Registry.Any(delta => !RdpRegistryService.Matches(delta.Before, delta.After) &&
            !RdpRegistryService.Matches(RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name), delta.Before)))
            return "partial";
        try { File.GetAttributes(target.InstallDirectory); return "partial"; }
        catch (FileNotFoundException) { return "completed"; }
        catch (DirectoryNotFoundException) { return "completed"; }
    }

    private async Task RunRdpUninstallAsync(Entry entry, RdpBundledUninstallTarget target,
        UpdateNetworkSettings network, FileStream pin)
    {
        using (pin)
        {
            string state;
            try
            {
                var result = await RdpUninstallService.UninstallAsync(new RdpUninstallRequest
                {
                    ExpectedBundledTarget = target, AllowDownload = false, AllowMismatchedUninstaller = false
                }, network);
                state = VerifyRdpUninstall(result, target);
            }
            catch { state = "uncertain"; }
            await _gate.WaitAsync();
            try
            {
                if (_repairOperation != entry.Intent.Operation || entry.Intent.Version != _config.Version ||
                    entry.Intent.Revision != _calendar.Revision || ShuttingDown) state = "uncertain";
                _config.CheckCurrent();
                if (state == "uncertain") Block();
                if (state == "partial") Warn("已解除远程桌面组件接管，部分设置有变化或目录仍有残留。请核对备份，勿重复卸载。");
                Save(entry with
                {
                    State = state == "partial" ? "completed" : state, Revision = entry.Intent.Revision,
                    ObjectId = state is "completed" or "partial" ? "rdp-uninstall-" + state : null,
                    Error = state switch
                    {
                        "completed" or "partial" => null,
                        "rejected" => new Fault("rejected", "rdp-uninstall", "卸载前核对未通过，未开始还原服务。",
                            "请检查安装记录、组件版本和系统占用情况，再重新检测。"),
                        _ => new Fault("uncertain", "rdp-uninstall", "未能确认组件和服务均已还原。",
                            "请核对原操作和系统事务记录，勿重复卸载。", true)
                    }
                });
            }
            catch { Block(); } // The durable pending entry remains unresolved.
            finally
            {
                _repairOperation = null;
                Changed("rdp-uninstall", null);
                _gate.Release();
            }
        }
    }
}
