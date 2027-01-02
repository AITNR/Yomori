"""Offline source checks for paired consent, restoration, revocation and claim order."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

SRC = Path(__file__).resolve().parents[2] / "src"


def read(project, file):
    return (SRC / ("Yomori." + project) / file).read_text(encoding="utf-8-sig")


HOST = read("Host", "HostState.cs")
APPROVE = read("Host", "HostState.PlanApprovals.cs")
LIVE = read("Host", "HostState.PlanRuntime.cs")
CAL = read("Infrastructure.Windows", "LocalCalendar.cs")
ROWS = read("Infrastructure.Windows", "LocalCalendar.PlanApprovals.cs")
CONFIG = read("Infrastructure.Windows", "WorkspaceConfiguration.cs")
SETTINGS = read("Infrastructure.Windows", "WorkspaceConfiguration.Settings.cs")
PLACEMENT = read("Infrastructure.Windows", "WorkspaceConfiguration.WindowPlacement.cs")


class PlanApprovalChecks(unittest.TestCase):
    def ordered(self, code, *terms):
        cursor = 0
        for term in terms:
            at = code.find(term, cursor)
            self.assertGreaterEqual(at, 0, term)
            cursor = at + len(term)

    def test_paired_ui_and_closed_selection(self):
        page = read("App", "Views/SettingsPage.xaml")
        ET.fromstring(page)
        self.assertIn('Click="OnPlanApprovals"', page)
        ui = read("App", "Views/SettingsPage.PlanApprovals.cs")
        for term in ('IsChecked = false', 'IsPrimaryButtonEnabled = false', 'Selection().Matches(offer)',
                     'status.Active', 'status.Programs', 'image.FileId', 'image.Sha256', '撤销长期授权'):
            self.assertIn(term, ui)
        settings = read("Host", "HostState.Settings.cs")
        self.ordered(settings, 'request.Epoch != Epoch', 'frontend.MainModule?.FileName', 'frontend.StartTime',
                     'c.Target == "scheduled-plans"', 'PlanSettings(')
        self.ordered(APPROVE, 'pending.Peer != peer', 'pending.Started != started', 'pending.Offer.Ticket != c.Instance',
                     '_pendingPlans = null', 'TimeSpan.FromMinutes(3)', 'pick.Matches', 'VerifyPlans(grant',
                     'Workspace.InspectProgram(image.Path) != image')
        rules = read('Contracts', 'PlanApprovals.cs')
        for term in ('SetEquals(Channels)', 'SetEquals(Programs)', 'Plans.Distinct()', 'Programs.Distinct()',
                     'Channels.Distinct(', 'i >= offer.Plans.Length', 'i >= offer.Programs.Length'):
            self.assertIn(term, rules)

    def test_launch_ticket_cannot_be_consumed_by_another_restart(self):
        launch = read('App', 'ViewModels/HostSession.Launch.cs')
        self.ordered(launch, 'start.Environment.Remove("YOMORI_PROGRAM_APPROVAL")', 'consent.Take()')
        self.assertNotIn('ArgumentList.Add(approval)', launch)
        self.assertNotIn('Environment.SetEnvironmentVariable', launch)
        main = read('Host', 'Program.cs')
        self.ordered(main, 'GetEnvironmentVariable("YOMORI_PROGRAM_APPROVAL")',
                     'SetEnvironmentVariable("YOMORI_PROGRAM_APPROVAL", null)', 'HostMigrationMode.Enter',
                     'restorePlans: launchApproval == null && args.Skip(2).All(a => a == "--tray")')
        once = read('Host', 'HostState.ProgramApprovals.cs').split('private void RestoreProgramApprovals', 1)[1]
        self.ordered(once, 'Guid.TryParseExact(launchApproval', 'manifest.Id != ticket', 'File.Delete(path)',
                     'manifest.Version != _config.Version', 'AuthorizeInstalledPrograms(')
        self.assertNotIn('ProgramManifestPath', LIVE + APPROVE)
        self.assertNotIn('PlanFile', once)

    def test_digest_excludes_only_execution_history(self):
        digest = APPROVE.split('private static string PlanDigest', 1)[1].split('});', 1)[0]
        for field in ('Revision', 'CalendarMode', 'Daily', 'Week', 'Days', 'Library', 'Bindings'):
            self.assertIn('doc.' + field, digest)
        self.assertNotIn('doc.Runs', digest)
        for guard in ('grant.Root != _workspace.Root', 'grant.Install != AppContext.BaseDirectory',
                      'grant.Version != _config.Version', 'grant.Revision != doc.Revision',
                      'grant.CalendarDigest != PlanDigest(doc)', 'grant.Targets[row.Channel] != row.TargetDigest',
                      'row.Paths.SequenceEqual', 'used.Count != grant.Programs.Length'):
            self.assertIn(guard, APPROVE)
        self.assertIn('p.Scope == doc.EffectiveScope(day) && p.Slot == slot', LIVE)
        self.assertIn('ResolvePaths(doc, ScriptDefinition', ROWS)
        self.assertIn('child.ScriptPath', ROWS)

    def test_only_selected_listeners_and_no_high_risk_grants(self):
        self.ordered(LIVE, 'if (!normalLaunch', '_maintenance || _blocked', 'VerifyPlans(grant, doc)',
                     'AuthorizeInstalledPrograms(grant.Programs)', 'selectedTargets: selected', '_activePlans = grant')
        agents = read('Infrastructure.Windows', 'WorkspaceAgents.cs')
        self.ordered(agents, 'targets.Where(t => selectedTargets.ContainsKey(t.Channel))',
                     'allowShots || allowFinish || allowAutoConnect || allowRepair',
                     'TargetDigest(t, multiple) != selectedTargets[t.Channel]', 'new WorkspaceAgent(')
        self.assertIn('CheckPlanImages(grant);', LIVE)
        self.assertIn('_workspace.ApprovedPath(_workspace.ProgramKey(image.Path)) != image.Path', LIVE)
        for term in ('queue.Finish != SessionFinishModes.Keep', 'task.UsesScriptExitCleanup',
                     'child.Kind != SubtaskConfig.ScriptKind', 'task.UseArgs', 'child.Args', 'task.PreviewStallEnabled'):
            self.assertIn(term, ROWS)
        self.assertNotRegex(LIVE, r'\b(?:_agent|_allowLocal|AllowInput|McpMode)\s*=(?!=)')
        self.assertIn('!web && _allowLocal', read('Host', 'HostState.Shutdown.cs'))
        self.assertIn('!_allowLocal && _agent == null && !_planResources', HOST)

    def test_revoke_invalidates_offers_and_waits(self):
        revoke = LIVE.split('expected with { Enabled = false }', 1)[1]
        self.ordered(revoke, '_pendingPlans = null', 'PausePlans(PlanDisabled)', 'File.Delete(PlanFile)', 'return Status()')
        self.assertIn('ValidatePlanClaim?.Invoke(Read(), today, work.Slot)', CAL)
        self.assertIn('_calendar.CanResume(work, Today)', read('Host', 'HostState.AgentAdmission.cs'))
        self.assertIn('if (!_planResources || _active.HasValue || HasActivePlanApproval) return;', LIVE)
        self.assertIn('if (grant == null) throw new InvalidOperationException(PlanDisabled)', LIVE)
        self.assertIn('PlanWarning(PlanDisabled)', LIVE)
        self.assertIn('PlanWarningText()', HOST)

    def test_gate_before_prepare_and_under_file_lock(self):
        self.ordered(HOST, '!AllowsScheduledStart(c, automatic)', '_owner.Start(')
        self.assertIn('if (!automatic || !HasActivePlanApproval', LIVE)
        self.ordered(HOST, '|| HasActivePlanApproval))', '_calendar.AdvanceAsync(', 'new Command("start"', 'if (reply.Error != null) Warn(')
        claim = CAL.split('public IReadOnlyList<Work> Claim(', 1)[1]
        self.ordered(claim, 'config.PinCurrent()', 'guard?.Invoke(doc, today, slot)', 'Prepare(queue',
                     '_store.TryClaimMany(', 'validateCurrent:', 'guard(current, today, slot)')
        store = read('App', 'Services/CalendarStore.cs').split('public List<CalendarRun> TryClaimMany', 1)[1]
        self.ordered(store, 'AcquireLock()', 'data = Read()', 'validateCurrent?.Invoke(data)', 'PlanStoredClaims(', 'data.Runs.Add(')

    def test_only_the_five_placement_values_can_bypass_the_profile_write(self):
        close = read('App', 'Views/MainWindow.Close.cs')
        shell = read('App', 'ViewModels/HostPageModels.ShellPreferences.cs')
        self.ordered(close, 'PersistWindowPlacement();', 'await VM.FlushWindowPreferencesAsync();', 'await ExitInterfaceAsync();')
        self.ordered(shell, 'SaveWindowPlacement(', 'ShellSaveAsync(', 'X = rect.X, Y = rect.Y',
                     'Width = rect.Width, Height = rect.Height, Maximized = maximized')
        self.ordered(SETTINGS.split('private void EditSettings(', 1)[1], 'HoldWindowLock()',
                     'source.Digest != Version', 'case "window-layout":', 'if (SaveWindowEdit(root, name)) return;',
                     'LegacyQueueSource.AtomicWrite(_manager.ConfigPath', 'Reload();')
        self.assertIn('record SavedPlacement(Guid Revision, int? X, int? Y, int Width, int Height, bool Maximized);', PLACEMENT)
        self.ordered(PLACEMENT, 'next.PlacementVersion != current.PlacementVersion', 'other != current',
                     'SurfaceSlotOrder.SequenceEqual', 'SurfaceLayoutRatios.Any', 'if (moved) throw',
                     'EditWindow(root, next);', 'return false;', 'if (!moved) return true;',
                     'current.PlacementVersion == UnreadablePlacement', 'using var pin = PinCurrent()',
                     'LegacyQueueSource.AtomicWrite(PlacementPath', 'Window.PlacementVersion == current.PlacementVersion')
        self.assertEqual(PLACEMENT.count('AtomicWrite('), 1)
        for forbidden in ('_activePlans', 'scheduled-plans', 'MigrationStorage', 'AuthorizeInstalledPrograms',
                          'RestorePlans(', 'PlanFile', 'Reload()', 'File.Delete(', 'File.Write'):
            self.assertNotIn(forbidden, PLACEMENT)
        for key in ('x', 'y', 'width', 'height', 'maximized'):
            self.assertNotIn(f'window["{key}"] =', SETTINGS)

    def test_unconfigured_cancelled_and_revoked_cannot_become_authorized_on_close(self):
        model = read('App', 'ViewModels/HostPageModels.PlanApprovals.cs')
        self.ordered(model, 'var selected = await choose(offer);', 'if (selected == null) throw new OperationCanceledException();',
                     '!selected.Matches(offer)', 'Instance = offer.Ticket', 'await SettingsRequestAsync(basis, command)')
        self.ordered(LIVE, 'private void RestorePlans(', 'if (grant == null)', 'return;', 'if (!normalLaunch',
                     'using var pin = _config.PinCurrent();', 'VerifyPlans(grant, doc);', '_activePlans = grant;')
        self.ordered(LIVE, 'expected with { Enabled = false }', '_pendingPlans = null;', 'PausePlans(PlanDisabled);',
                     'File.Delete(PlanFile);', 'return Status();', 'var grant = SelectPlans(', 'MigrationStorage.Seal(PlanFile, grant);')
        self.assertEqual((APPROVE + LIVE).count('MigrationStorage.Seal(PlanFile'), 1)
        self.assertNotIn('PlacementVersion', APPROVE + LIVE)
        self.assertNotIn('MigrationStorage.Seal', SETTINGS + PLACEMENT)

    def test_untrusted_changes_still_fail_on_reopen_tick_and_claim(self):
        self.assertIn('Version = source.Digest!;', CONFIG)
        self.assertIn('Capture().Digest != Version || ChannelRemovalFiles.Pending', CONFIG)
        self.assertIn('SHA256.HashData(Bytes)', read('App', 'Services/LegacyQueueSource.cs'))
        self.ordered(APPROVE, 'grant.Version != _config.Version', 'grant.Revision != doc.Revision',
                     'grant.CalendarDigest != PlanDigest(doc)', 'grant.Targets[row.Channel] != row.TargetDigest')
        self.ordered(LIVE, 'private void CheckPlanVersion(', 'grant.Revision != doc.Revision',
                     'grant.Version != _config.Version', 'PausePlans(PlanChanged);')
        self.ordered(LIVE, 'private void ValidatePlanClaim(', '_config.CheckCurrent();',
                     'stored == null || MigrationStorage.Fingerprint(stored) != MigrationStorage.Fingerprint(grant)',
                     'grant.Version != _config.Version', 'doc.Revision != grant.Revision', 'PlanDigest(doc) != grant.CalendarDigest',
                     'CheckPlanImages(grant);', 'PausePlans(PlanChanged);')
        images = read('Infrastructure.Windows', 'Workspace.cs')
        self.assertIn('ReadProgramIdentity(image) != approval', images)
        self.assertIn('Identity(image) != Identity(current)', images)
        self.assertNotIn('PlacementVersion', CONFIG + ROWS + images)

    def test_legacy_import_rollback_and_damaged_placement_are_display_only(self):
        self.ordered(SETTINGS, 'return WithWindowPlacement(new(', 'w.X, w.Y, w.Width, w.Height,', 'w.Maximized')
        self.ordered(PLACEMENT, 'Workspace.CheckPath(PlacementPath)', 'file.Length is < 1 or > 512',
                     'saved.Revision == Guid.Empty', '!ValidPlacement(', 'SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved))',
                     'catch (FileNotFoundException) { return legacy; }', 'return legacy with { PlacementVersion = UnreadablePlacement };')
        conversion = read('Host', 'HostMigrationConversion.cs')
        rollback = read('Host', 'HostMigrationRollback.cs')
        self.assertIn('CopyTree(origin.Path, candidate, Files(origin.Path))', conversion)
        self.assertIn('CopyChecked(Path.Combine(origin.Path, Config), config)', conversion)
        self.ordered(rollback, 'private static Export Reverse(', 'LegacyQueueSource.Capture(Path.Combine(path, Config))',
                     '"local_execution_enabled"', 'VerifyDisabled(config.Settings)', 'JsonSerializer.SerializeToUtf8Bytes(raw)')
        self.assertNotIn('window-placement.json', conversion + rollback)
        self.assertIn('await WindowPlacementChecks.RunAsync(Check);', Path(__file__).with_name('Program.cs').read_text(encoding='utf-8-sig'))

    def test_no_inconsistent_partial_declarations(self):
        for folder, names in [('Infrastructure.Windows', ['WorkspaceAgents', 'LocalCalendar', 'Workspace', 'WorkspaceConfiguration']),
                              ('Host', ['HostState']), ('App/ViewModels', ['HostPageModels', 'HostSession']),
                              ('App/Views', ['SettingsPage'])]:
            bodies = '\n'.join(p.read_text(encoding='utf-8-sig') for p in (SRC / ('Yomori.' + folder)).glob('*.cs'))
            for name in names:
                declarations = re.findall(r'(?m)^.*\bclass ' + name + r'\b.*$', bodies)
                self.assertGreaterEqual(len(declarations), 2)
                self.assertTrue(all('partial class' in line for line in declarations), name)


if __name__ == '__main__':
    unittest.main()
