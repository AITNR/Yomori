using System;
using System.Threading.Tasks;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal enum RdpUninstallOutcome { Completed, Partial, Cancelled, Busy, Stale, Unverified, Rejected, Uncertain }

internal interface IRdpUninstallPage
{
    Task<RdpUninstallOutcome> UninstallRdpAsync(Snapshot basis, string target,
        Func<Task<bool>> confirm, Func<bool> isCurrent);
}

internal sealed partial class HostPageModels : IRdpUninstallPage
{
    async Task<RdpUninstallOutcome> IRdpUninstallPage.UninstallRdpAsync(Snapshot basis, string target,
        Func<Task<bool>> confirm, Func<bool> isCurrent)
    {
        bool Same() => !_detached && isCurrent() && SettingsSame(basis) &&
            Current?.Settings.Revision == basis.Settings.Revision && Current?.Profile?.Policy?.HostPid == basis.Profile?.Policy?.HostPid &&
            Current?.Profile?.Policy?.Started == basis.Profile?.Policy?.Started;
        bool Idle() => !_session.HasPending && Current is { Active: null, AutoExitBatch: null, ShutdownBatch: null,
            Profile.Policy.WizardPending: false, Surfaces: not { Length: > 0 }, Desktop: not { Pid: not null } };
        static RdpUninstallOutcome Denied(Fault error) => error.MayHaveApplied ? RdpUninstallOutcome.Uncertain : error.Code switch
        {
            "busy" => RdpUninstallOutcome.Busy,
            "stale" => RdpUninstallOutcome.Stale,
            "rejected" => RdpUninstallOutcome.Rejected,
            _ => RdpUninstallOutcome.Unverified
        };

        if (!Same() || basis.Profile == null) return RdpUninstallOutcome.Stale;
        if (!Idle()) return RdpUninstallOutcome.Busy;
        var epoch = basis.Position.Epoch;
        var action = new ChannelAction("rdp-uninstall", Generation: target);
        var request = new Command("channel-prompt", Revision: basis.Revision, Version: basis.Profile.Version,
            ChannelAction: action);
        var submitted = false;
        try
        {
            var prompt = await _session.SendForEpochAsync(request, epoch);
            if (prompt.Error != null) return Denied(prompt.Error);
            if (!Same() || !Idle() || prompt.Position.Epoch != epoch ||
                !Guid.TryParseExact(prompt.ObjectId, "N", out var ticket) || ticket == Guid.Empty)
                return RdpUninstallOutcome.Stale;
            if (!await confirm()) return RdpUninstallOutcome.Cancelled;
            if (!Same() || !Idle()) return RdpUninstallOutcome.Stale;

            var operation = Guid.NewGuid();
            submitted = true;
            var accepted = await _session.SendForEpochAsync(request with
            {
                Method = "channel-apply", Operation = operation, Instance = ticket
            }, epoch);
            if (accepted.Error is not { Code: "pending", Stage: "rdp-uninstall", MayHaveApplied: true })
                return accepted.Error == null ? RdpUninstallOutcome.Uncertain : Denied(accepted.Error);
            if (accepted.ObjectId != operation.ToString("N") || accepted.Revision != basis.Revision ||
                accepted.Position.Epoch != epoch) return RdpUninstallOutcome.Uncertain;

            // A lost reply or a timeout never authorizes another apply. The original operation
            // remains queryable even when the page is gone or the Host has blocked new writes.
            var query = new Command("operation", operation);
            for (var attempt = 0; attempt < 240 && Same(); attempt++)
            {
                var reply = await _session.SendForEpochAsync(query, epoch);
                if (!Same() || reply.Position.Epoch != epoch) return RdpUninstallOutcome.Uncertain;
                if (reply.Error is { Code: "pending", Stage: "rdp-uninstall" })
                {
                    await Task.Delay(500);
                    continue;
                }
                if (reply.Error is { Code: "rejected", Stage: "rdp-uninstall", MayHaveApplied: false })
                    return RdpUninstallOutcome.Rejected;
                if (reply.Error != null || reply.ObjectId is not ("rdp-uninstall-completed" or "rdp-uninstall-partial") ||
                    reply.Revision != basis.Revision)
                    return RdpUninstallOutcome.Uncertain;
                await _session.RefreshAsync();
                if (!Same() || _session.HasPending) return RdpUninstallOutcome.Uncertain;
                return reply.ObjectId == "rdp-uninstall-partial" ? RdpUninstallOutcome.Partial : RdpUninstallOutcome.Completed;
            }
        }
        catch
        {
            if (!_detached && SettingsSame(basis))
                FailureLog.Write("settings.rdp-uninstall", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return submitted ? RdpUninstallOutcome.Uncertain : RdpUninstallOutcome.Unverified;
        }
        return RdpUninstallOutcome.Uncertain;
    }
}
