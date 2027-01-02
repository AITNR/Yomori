using System.Text.Json;
using Yomori.Contracts;

namespace Yomori.ViewModels;

internal interface IPlanApprovalSettings
{
    Task<PlanApprovalStatus?> PlanStatusAsync(Snapshot basis);
    Task<PlanApprovalStatus?> SetPlanApprovalAsync(Snapshot basis, bool enable,
        Func<PlanApprovalOffer, Task<PlanApprovalSelection?>> choose);
}

internal sealed partial class HostPageModels : IPlanApprovalSettings
{
    private const string PlanTarget = "scheduled-plans";

    async Task<PlanApprovalStatus?> IPlanApprovalSettings.PlanStatusAsync(Snapshot basis)
    {
        var result = await SettingsRequestAsync(basis, new("settings-usage", Target: PlanTarget));
        return result?.ObjectId is { } body && SettingsSame(basis) ? JsonSerializer.Deserialize<PlanApprovalStatus>(body) : null;
    }

    async Task<PlanApprovalStatus?> IPlanApprovalSettings.SetPlanApprovalAsync(Snapshot basis, bool enable,
        Func<PlanApprovalOffer, Task<PlanApprovalSelection?>> choose)
    {
        if (!SettingsSame(basis)) return null;
        var command = new Command("settings-credential", Target: PlanTarget, Enabled: enable);
        if (enable)
        {
            if (!basis.Automatic || basis.Active != null || _session.HasDrafts) return null;
            var reply = await SettingsRequestAsync(basis, new("settings-credential-prompt", Target: PlanTarget, Enabled: true));
            if (reply?.ObjectId == null || JsonSerializer.Deserialize<PlanApprovalOffer>(reply.ObjectId) is not { } offer ||
                offer.Ticket == Guid.Empty || !SettingsSame(basis)) return null;
            var selected = await choose(offer);
            if (selected == null) throw new OperationCanceledException();
            if (!SettingsSame(basis) || _session.HasDrafts || Current?.Active != null || !selected.Matches(offer)) return null;
            command = command with { Instance = offer.Ticket, Name = JsonSerializer.Serialize(selected) };
        }
        // Never retry a write after losing the reply. Re-open the status view to inspect it.
        var changed = await SettingsRequestAsync(basis, command);
        if (changed?.ObjectId == null || !SettingsSame(basis)) return null;
        var status = JsonSerializer.Deserialize<PlanApprovalStatus>(changed.ObjectId);
        return status?.Saved == enable && (!enable || status.Plans.Length != 0) ? status : null;
    }
}
