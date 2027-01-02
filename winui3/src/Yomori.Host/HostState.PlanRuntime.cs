using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private string? _planWarning;
    private string? PlanWarningText() => _warning == null || _warning == _planWarning ? _planWarning :
        _planWarning == null ? _warning : _warning + " " + _planWarning;

    private void CheckPlanVersion(CalendarDocument doc)
    {
        if (_activePlans is { } grant && (!doc.CalendarMode || grant.Revision != doc.Revision || grant.Version != _config.Version))
            PausePlans(PlanChanged);
    }

    private void PlanWarning(string? message)
    {
        if (_planWarning == message) return;
        _planWarning = message;
        Changed("plan-approval", null);
    }

    private void ReleasePlanResources()
    {
        if (!_planResources || _active.HasValue || HasActivePlanApproval) return;
        _planAgents?.Dispose();
        _planAgents = null;
        _workspace.ReleaseScheduledPrograms();
        _planResources = false;
    }

    private void PausePlans(string? message)
    {
        _activePlans = null;
        PlanWarning(message);
        ReleasePlanResources();
    }

    private void RestorePlans(bool normalLaunch, CalendarDocument doc)
    {
        try
        {
            var grant = MigrationStorage.Read<PlanManifest>(PlanFile);
            if (grant == null)
            {
                if (doc.CalendarMode && _approvedProgramCount == 0 && !_config.WizardPending) PlanWarning(PlanDisabled);
                return;
            }
            if (!normalLaunch || _allowLocal || _agent != null || _allowGraphics || DesktopAllowed ||
                _workspace.AllowReplay || _workspace.AllowAgentReplay || _maintenance || _blocked || WebInputFrozen || _config.WizardPending)
            {
                PlanWarning(PlanPending);
                return;
            }
            using var pin = _config.PinCurrent();
            VerifyPlans(grant, doc);
            _workspace.AuthorizeInstalledPrograms(grant.Programs);
            _planResources = true;
            var selected = grant.Targets.Where(p => p.Key.Length != 0).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            if (grant.CalendarDigest != PlanDigest(_calendar.Read())) throw new InvalidDataException();
            if (selected.Count > 0) _planAgents = new WorkspaceAgents(_workspace, selectedTargets: selected);
            _activePlans = grant;
        }
        catch (Exception) { PausePlans(PlanChanged); }
    }

    private void ValidatePlanClaim(CalendarDocument doc, DateOnly day, string slot)
    {
        var grant = _activePlans;
        if (grant == null) throw new InvalidOperationException(PlanDisabled);
        try
        {
            _config.CheckCurrent();
            var stored = MigrationStorage.Read<PlanManifest>(PlanFile);
            if (stored == null || MigrationStorage.Fingerprint(stored) != MigrationStorage.Fingerprint(grant) ||
                grant.Version != _config.Version || doc.Revision != grant.Revision || PlanDigest(doc) != grant.CalendarDigest)
                throw new InvalidDataException();
            // A held image cannot be overwritten. A moved ancestor can still redirect its path.
            // Reopen by the selected path and compare the pinned identity before any claim.
            CheckPlanImages(grant);
        }
        catch (Exception)
        {
            PausePlans(PlanChanged);
            throw new InvalidOperationException(PlanChanged);
        }
        if (day != Today || !grant.Plans.Any(p => p.Scope == doc.EffectiveScope(day) && p.Slot == slot))
            throw new InvalidOperationException("此时段不在长期授权内，未认领。请在设置中核对本次规则和全部通道。");
    }

    private void CheckPlanImages(PlanManifest grant)
    {
        foreach (var image in grant.Programs)
            if (_workspace.ApprovedPath(_workspace.ProgramKey(image.Path)) != image.Path) throw new InvalidDataException();
    }

    // The public CanRunLocal/AgentEnabled flags stay off. Neither manual commands nor
    // external callers can use the private scheduled executor or its selected listeners.
    private bool AllowsScheduledStart(Command c, bool automatic)
    {
        if (!automatic || !HasActivePlanApproval || c.Target == null || c.Channel != null || c.Scope != null || c.Name != null)
            return false;
        try { ValidatePlanClaim(_calendar.Read(), Today, c.Target); return true; }
        catch (InvalidOperationException error) { Warn(error.Message); return false; }
        catch (Exception) { PausePlans(PlanChanged); return false; }
    }

    private PlanApprovalStatus ReadPlanStatus()
    {
        try
        {
            var grant = MigrationStorage.Read<PlanManifest>(PlanFile);
            if (grant == null)
            {
                if (HasActivePlanApproval) PausePlans(PlanDisabled);
                return new(false, false, PlanDisabled, [], []);
            }
            using var pin = _config.PinCurrent();
            VerifyPlans(grant, _calendar.Read());
            if (HasActivePlanApproval && MigrationStorage.Fingerprint(grant) != MigrationStorage.Fingerprint(_activePlans))
                PausePlans(PlanChanged);
            if (HasActivePlanApproval) CheckPlanImages(grant);
            bool active = HasActivePlanApproval && !_maintenance && !_blocked && !WebInputFrozen && !ShuttingDown;
            return new(true, active, active ? "以下自动计划已获长期授权，实际运行仍需通过每次预检。" : PlanPending,
                grant.Plans, grant.Programs);
        }
        catch (Exception)
        {
            PausePlans(PlanChanged);
            return new(true, false, PlanChanged, [], []);
        }
    }

    private Reply PlanSettings(Guid id, Command c, Command expected, int peer, long started, CancellationToken wait, ref bool applying)
    {
        Reply Status()
        {
            var payload = PlanPayload(ReadPlanStatus());
            return new(id, Position, ObjectId: payload);
        }
        if (c.Method == "settings-usage" && c == expected) return Status();
        if (c.Method == "settings-credential" && c == (expected with { Enabled = false }))
        {
            // A damaged record must remain revocable. Never let an old dialog re-enable it.
            _pendingPlans = null;
            applying = true;
            PausePlans(PlanDisabled);
            if (MigrationStorage.Exists(PlanFile)) File.Delete(PlanFile);
            if (MigrationStorage.Exists(PlanFile)) throw new IOException();
            Changed("plan-approval", null);
            return Status();
        }
        if (_active.HasValue || _packages.Busy || _config.WizardPending || WebInputFrozen || ShutdownPending) return Busy(id);
        using var pin = _config.PinCurrent();
        if (c.Method == "settings-credential-prompt" && c == (expected with { Enabled = true }))
            return OfferPlans(id, peer, started, wait);
        if (c.Method != "settings-credential" || c.Name is not { Length: > 0 and <= 8192 } ||
            c != (expected with { Enabled = true, Instance = c.Instance, Name = c.Name })) throw new InvalidOperationException();
        var grant = SelectPlans(c, peer, started, wait);
        wait.ThrowIfCancellationRequested();
        applying = true;
        MigrationStorage.Seal(PlanFile, grant);
        PausePlans(PlanPending);
        if (MigrationStorage.Fingerprint(MigrationStorage.Read<PlanManifest>(PlanFile)) != MigrationStorage.Fingerprint(grant))
            throw new IOException();
        Changed("plan-approval", null);
        return Status();
    }
}
