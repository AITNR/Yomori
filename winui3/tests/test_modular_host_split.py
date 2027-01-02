"""Offline boundaries for the S1 fixture. Process behavior is checked only on Windows CI."""
from pathlib import Path
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

from _csharp_checks import method, read_csharp

TESTS = Path(__file__).resolve().parent
WINUI = TESTS.parent
ROOT = WINUI.parent
APP = WINUI / "src/Yomori.App"
VM = APP / "ViewModels"
VIEWS = APP / "Views"
sys.path.insert(0, str(WINUI / "tools"))
from host_split_inventory import inventory


class HostSplitChecks(unittest.TestCase):
    def test_direct_picture_alert_only_observes_fresh_presented_slots(self):
        tile = (WINUI / "src/Yomori.App/Views/WorkspaceTile.cs").read_text("utf8")
        probe = tile.split("internal void MonitorPicture", 1)[1].split("private readonly WorkspaceProgress", 1)[0]
        for guard in ('!_observer', '"direct_gpu"', 'published < _publishedSequence', 'tap.IsFreshDirect(_publishedSequence)',
                      'tap.CollectGpu(this)', 'tap.Take(this, now)', '!tap.HasDemand', '_visual.Interrupt()', '_visualTap?.Invalidate(this)'):
            self.assertIn(guard, probe)
        self.assertNotIn('SendAsync', probe)
        present = tile.split('private void PresentDirect()', 1)[1].split('private void DropCapture()', 1)[0]
        self.assertLess(present.index('TryPresentDirect('), present.index('NoteDirectPresent()'))
        self.assertIn('MonitorPicture(false)', tile.split('private void DropCapture()', 1)[1])

    def test_replacement_requires_distinct_complete_old_and_new_images(self):
        from check_workspace_rollback import replacement_state, digest
        from tempfile import TemporaryDirectory
        with TemporaryDirectory() as directory:
            root = Path(directory)
            app, client, host = map(Path, ('Yomori.exe', 'client/Yomori.Control.exe', 'server/Yomori.Host.exe'))
            (root / app).write_bytes(b'new')
            (root / client).parent.mkdir()
            (root / client).write_bytes(b'old')
            before = dict.fromkeys((app, client, host), digest(root / client))
            after = dict.fromkeys(before, digest(root / app))
            self.assertEqual(replacement_state(root, before, after), ([str(app)], [str(client)]))
            (root / client).write_bytes(b'partial')
            self.assertEqual(replacement_state(root, before, after), ([str(app)], []))
            self.assertEqual(replacement_state(root, after, after), ([], []))

    def test_interrupted_setup_rejects_local_runs_and_job_tokens(self):
        from unittest.mock import patch
        from check_workspace_rollback import interrupt_setup
        for env in ({}, {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "self-hosted"},
                    {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted", "GH_TOKEN": "fixture"}):
            with patch.dict("os.environ", env, clear=True), self.assertRaisesRegex(RuntimeError, "hosted rollback fixture"):
                interrupt_setup(None, None, None)

    def test_replay_review_releases_gate_and_rechecks_before_grant(self):
        src = WINUI / "src"
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8").split("async Task ReadReplayAsync", 1)[1]
        review = (src / "Yomori.Infrastructure.Windows/WorkspaceReplay.cs").read_text("utf8").split("Task<ArgumentView> ReplayAsync", 1)[1]
        for body, order in [(host, ["_gate.Release()", "Task.Run(read, wait)", "await _gate.WaitAsync()",
                                   "wait.ThrowIfCancellationRequested()", "_active.HasValue", "_config.CheckCurrent()"]),
                            (review, ["++_replayRequest", "_replays.RemoveWhere", "await outsideGate(",
                                      "request != _replayRequest", "Revision != doc.Revision", "return ConfirmReplay(",
                                      "files?.Dispose()", "offer.Peer != peer", "offer.Grant != grant", "_replays.Add(grant)"])]:
            offsets = [body.index(token) for token in order]
            self.assertEqual(offsets, sorted(offsets))

    def test_workspace_auto_exit_requires_a_settled_batch_and_respects_drafts(self):
        src = WINUI / "src"
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8")
        finish = host.split("private async Task FinishAsync", 1)[1].split("internal async Task TickAsync", 1)[0]
        self.assertLess(finish.index("if (!final)"), finish.index('_config.AutoExit && run.State == "completed"'))
        self.assertLess(finish.index("Save(entry with { Run = run, State = run.State })"), finish.index("_autoExit ="))
        check = host.split("private void CheckAutoExit()", 1)[1].split("_autoClosing =", 1)[0]
        for guard in ("_blocked", "_active.HasValue", "_packages.Busy", "_surfaces.Count", "_window != null",
                      "_inputOperation.HasValue", "_config.CheckCurrent()", "_clock.GetElapsedTime(pending.Started)"):
            self.assertIn(guard, check)
        self.assertIn("_entries[pendingExit.Operation].Run?.Batch != c.Target", host)
        session = read_csharp(VM / "HostSession.cs")
        accept = method(session, "AcceptAsync")
        self.assertIn("HasDrafts || _pending != null || view.Unresolved != null || policy.Pending > 0", accept)
        self.assertLess(accept.index("await ConfirmIdleAsync("), accept.index("if (MustProtect())"))
        self.assertIn("await _autoExit.ProtectAsync(Endpoint, power.View, token)", accept)
        self.assertIn('new("cancel-auto-exit",', session)
        self.assertIn("autoExit && !HasDrafts && !HasPending", method(session, "Offline"))

    def test_workspace_handshake_checks_paired_build_before_sending_commands(self):
        src = WINUI / "src"
        client = (src / "Yomori.Client/HostClient.cs").read_text("utf8")
        host = (src / "Yomori.Host/Program.cs").read_text("utf8")
        for text, boundary in ((client, "var request = new Request"), (host, "LocalPipe.ReadAsync<Request>")):
            self.assertLess(text.index("hello.Build != LocalPipe.Build"), text.index(boundary))
            self.assertLess(text.index("hello.Minor != Protocol.Minor"), text.index(boundary))
        self.assertIn("AssemblyInformationalVersionAttribute", (src / "Yomori.Transport/LocalPipe.cs").read_text("utf8"))
        self.assertLess(host.index("if (error != null) continue;"), host.index("LocalPipe.ReadAsync<Request>"))

    def test_channel_target_edits_stay_disabled_and_do_not_retain_old_grants(self):
        src = WINUI / "src"
        config = (src / "Yomori.Infrastructure.Windows/WorkspaceConfiguration.cs").read_text("utf8")
        target = config.split("public string SaveChannelTarget", 1)[1].split("public void ConfigureChannel", 1)[0]
        for guard in ("original.Enabled", "original.AllInputLocked", "_listeners?.All.Any", "ChannelRemovalFiles.LockSettings",
                      "source.Digest != Version", 'row["enabled"] = false', 'row["credential_saved"] = false', "row.Remove(field)"):
            self.assertLess(target.index(guard), target.index("LegacyQueueSource.AtomicWrite"))
        self.assertNotIn("RdpCredentialStore", target)
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8")
        self.assertIn("Endpoint = null, Target = Convert.ToHexString", host)
        self.assertIn("_calendar.RevokeChannelGrants(key)", host)
        self.assertIn('"channel-target" or "remove-channel" && _surfaces.Values.Any', host)

    def test_workspace_channel_management_is_scoped_to_the_configuration_copy(self):
        src = WINUI / "src"
        ui = read_csharp(VM / "HostPageModels.Channels.Commands.cs")
        for forbidden in ("CreateLocalUserDialog", "AgentAutoStartTask", "RdpCredentialStore", "ConfigManager"):
            self.assertNotIn(forbidden, ui)
        self.assertIn('new Command("channel-prompt", Revision: view.Revision', ui)
        self.assertIn('new("configure-channel", Guid.NewGuid(), view.Revision', ui)
        config = (src / "Yomori.Infrastructure.Windows/WorkspaceConfiguration.cs").read_text("utf8")
        edit = config.split("public void ConfigureChannel", 1)[1].split("public void CheckChannel", 1)[0]
        for check in ("CheckCurrent()", "ChannelRemovalFiles.LockSettings", "source.Digest != Version", "rows.Length != 1"):
            self.assertLess(edit.index(check), edit.index("LegacyQueueSource.AtomicWrite"))
        self.assertIn("source.IsCurrent", edit)
        self.assertNotIn('row["password"]', edit)
        self.assertIn('Version: view.Profile!.Version', ui)

    def test_observer_cannot_control_or_displace_the_primary_viewer(self):
        src = WINUI / "src"
        session = (src / "Yomori.Infrastructure.Windows/GraphicsSession.cs").read_text("utf8")
        self.assertIn("!viewer.Observer && Environment.TickCount64 - viewer.Renewed < 6000", session)
        self.assertIn('observer && Target.Mode is not ("mstscax_capture" or "embedded")', session)
        self.assertIn("_windows.Values.Any(v => v.Observer == observer)", session)
        self.assertIn("observer = viewer.Observer;", session)
        self.assertIn("if (_windows.Count == 1)", session)
        self.assertIn("if (_windows.Count > 0) return;", session)
        host = (src / "Yomori.Host/HostState.Graphics.cs").read_text("utf8")
        self.assertLess(host.index("session.View.Mounted && _viewers.GetValueOrDefault(c.Instance) != peer"),
                        host.index("session.Mount(c.Lease, false"))
        tile = (src / "Yomori.App/Views/WorkspaceTile.cs").read_text("utf8")
        self.assertIn("CanInput => !_observer", tile)

    def test_workspace_task_page_reuses_only_the_view_and_checks_current_identity(self):
        page = read_csharp(VIEWS / "TaskWorkspacePage.xaml.cs")
        self.assertIn("ICalendarPage VM => App.Calendar;", page)
        self.assertIn('VM.TrackTaskDraft("library",', page)
        self.assertNotIn("MainViewModel", page)
        calendar = read_csharp(VIEWS / "TaskWorkspacePage.Calendar.cs")
        self.assertLess(calendar.index("await VM.CheckCalendarSlotAsync("), calendar.index("await VM.StartCalendarSlotAsync("))
        source = read_csharp(VM / "HostPageModels.Tasks.Preview.cs")
        start = source.index('await _session.SendForEpochAsync(new("start"')
        for check in ('_session.QueryAsync(new("preflight"', 'reply.Position.Epoch != basis.Epoch',
                      'TaskCheck(doc.Revision) != basis', 'key != Current?.TodayKey',
                      '_taskPreview != new TaskPreview(basis, key, slotId, channelId)', '_session.HasDrafts'):
            self.assertLess(source.index(check), start)
        self.assertIn('basis.Epoch', source[start:])

    def test_prepared_graphics_worker_wakes_for_renewals_without_starving_the_pump(self):
        worker = (WINUI / "src/Yomori.Infrastructure.Windows/GraphicsWorker.cs").read_text("utf8")
        self.assertIn("i < 8 && next.IsCompleted", worker)
        self.assertLess(worker.index('if (command.Kind != "renew") break;'), worker.index('desktop.CheckHold()'))
        self.assertIn('if (desktop.Created) Thread.Sleep(16);', worker)
        self.assertIn('wake.WaitOne(50)', worker)
        self.assertIn('GetAwaiter().OnCompleted(Wake)', worker)
        self.assertIn('WaitForSingleObject(ownerHandle, 0) == 258', worker)
        self.assertNotIn('Task.WhenAny(next, Task.Delay(50))', worker)
        self.assertIn('message.Issued >= 6000', worker)

    def test_idle_poll_skips_busy_commands_and_refreshes_on_gaps(self):
        session = read_csharp(VM / "HostSession.cs")
        watch = method(session, "WatchAsync")
        self.assertLess(watch.index('if (!_gate.Wait(0)) continue;'), watch.index('await PollAsync(Current, token);'))
        self.assertIn('finally { _gate.Release(); }', watch)
        poll = method(session, "PollAsync")
        self.assertIn('new("changes", After: after), after.Epoch, token', poll)
        self.assertLess(poll.index('reply.Position.Epoch != after.Epoch'), poll.index('if (Closing(reply))'))
        self.assertIn('reply.Error != null || reply.Position != after || reply.Changes is not { Length: 0 }', poll)
        self.assertTrue(poll.endswith('await RefreshCoreAsync(token);'))

    def test_published_edits_and_package_updates_survive_projection_failures(self):
        src = WINUI / "src"
        send = method(read_csharp(VM / "HostSession.Commands.cs"), "SendForEpochAsync")
        self.assertLess(send.index('Endpoint.Journal.Save(_pending);'), send.index('await RefreshCoreAsync(token, epoch)'))
        accept = method(read_csharp(VM / "HostSession.cs"), "AcceptAsync")
        self.assertLess(accept.index('ValidateSnapshot(view, Current)'), accept.index('ClearPending();'))
        self.assertIn('accepted.Epoch == epoch && view.Unresolved != accepted.Operation', accept)
        packages = (src / "Yomori.Infrastructure.Windows/WorkspacePackages.cs").read_text("utf8")
        self.assertLess(packages.index('published = resultCode is "installed"'), packages.index('workspace.RefreshManaged()'))
        self.assertIn('if (published)', packages.split('catch (Exception error)', 1)[1])
        fixture = (TESTS / "PackageRecoveryChecks/Program.cs").read_text("utf8")
        for stage in ('"interrupted"', '"mismatch"', '"cancel"', '"locked"', '"retry"', 'FileShare.Read'):
            self.assertIn(stage, fixture)
        self.assertNotIn("Process.Start", fixture)

    def test_today_edits_pin_the_resolved_rule_and_reject_stale_drags(self):
        src = WINUI / "src"
        page = read_csharp(VIEWS / "TaskWorkspacePage.Queues.cs")
        for token in ("_drag = (Key, _slotIndex, c, n)", "from.Key != Key || from.Slot != _slotIndex",
                      "drag.DropCompleted += (_, _) => _drag = null", "Move(from.Queue, from.Row, c, n)"):
            self.assertIn(token, page)
        self.assertNotIn("GetTextAsync", page)
        validate = method(read_csharp(VM / "HostSession.Commands.cs"), "Validate")
        self.assertIn('c.ExpectedDay != view.TodayKey || c.Scope != view.TodayScope', validate)
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8").split("private Reply Write(", 1)[1]
        for guard in ("c.ExpectedDay != today", "c.Scope != _calendar.Read().EffectiveScope(today)"):
            self.assertLess(host.index(guard), host.index("Save(entry)"))
        # Conflict and restart journeys run in the original UI driver. The editor must
        # also reject a stale in-memory draft before it reaches the pipe.
        editor = read_csharp(VM / "HostPageModels.Tasks.cs")
        self.assertIn('new(v.Position.Epoch, v.Revision, p.Version)', editor)
        self.assertIn('_taskEditors.Add(editor, TaskCurrentBasis());', editor)
        self.assertIn('var basis = TaskCurrentBasis(); if (basis != _taskBasis || revision != basis.Revision || '
                      'editor != null && (!_taskEditors.TryGetValue(editor, out var original) || original != basis)) '
                      'throw TaskConflict();', method(editor, 'TaskCheck'))

    def test_workspace_joins_only_matching_calendar_pages_and_pins_the_edit_target(self):
        src = WINUI / "src"
        client = (src / "Yomori.Client/HostClient.cs").read_text("utf8")
        collector = client.split("Task<Snapshot> ReadSnapshotAsync", 1)[1].split("public async IAsyncEnumerable", 1)[0]
        self.assertIn("basis.Position.Epoch, ct", collector)
        self.assertIn("page.Revision != basis.Revision || page.TodayKey != basis.TodayKey", collector)
        self.assertLess(collector.index("page.Revision != basis.Revision"), collector.index("tasks.AddRange(page.Tasks)"))
        self.assertLess(collector.index("page.Revision != basis.Revision"), collector.index("archived.AddRange(page.Archived ?? [])"))
        self.assertIn("return (basis with { Tasks = tasks.ToArray(), Archived = archived.ToArray(), Today = slots.ToArray() }, observation)", collector)
        self.assertLess(collector.index('var observation = reply.Id;'), collector.index('for (int offset = Protocol.PageSize'))
        self.assertIn('if (!reply.More) return (basis, observation);', collector)
        self.assertIn('Client.ReadObservedSnapshotAsync(ct)', read_csharp(VM / 'HostSession.Windows.cs'))
        editor = read_csharp(VM / 'HostPageModels.Tasks.cs')
        read = method(editor, 'TaskReadAsync')
        for check in ('generation != _taskGeneration', 'basis != TaskCurrentBasis()', 'reply.Position.Epoch != basis.Epoch',
                      'reply.Revision != basis.Revision', 'part.Version != basis.Version', 'part.Offset != offset',
                      'TaskEditorWire.Digest(bytes) != first.Digest'):
            self.assertIn(check, read)
        self.assertIn('TaskWriteAsync(basis, new("task-edit", Guid.NewGuid(), basis.Revision, target, Enabled: true, '
                      'Version: basis.Version, TaskEdit: change), accept);', ' '.join(editor.split()))
        self.assert_task_write_guard(method(editor, 'TaskWriteAsync'))

    def assert_task_write_guard(self, write):
        self.assertTrue(write.startswith('if (TaskCheck(basis.Revision) != basis) throw TaskConflict();'))
        self.assertEqual(write.count('_session.SendForEpochAsync('), 1)
        self.assertEqual(write.count('accept?.Invoke('), 1)
        # The snapshot and the reply can go stale independently. Only a profile write
        # may change the configuration version before the refreshed draft is accepted.
        for step in ('var reply = CheckTaskReply(await _session.SendForEpochAsync(command, basis.Epoch));',
                     'var current = TaskCurrentBasis();',
                     'if (current.Epoch != basis.Epoch || reply.Position.Epoch != basis.Epoch || '
                     'reply.Revision != current.Revision || command.Method != "profile" && current.Version != basis.Version) '
                     'throw TaskConflict();',
                     'await TaskEnsureReadAsync(current);',
                     'if (!TaskReady || current != _taskBasis) throw TaskConflict();',
                     'accept?.Invoke(reply);'):
            _, found, write = write.partition(step)
            self.assertTrue(found, f'Missing or out of order: {step}')

    def test_task_write_rejects_stale_receipts_and_early_acceptance(self):
        write = method(read_csharp(VM / 'HostPageModels.Tasks.cs'), 'TaskWriteAsync')
        self.assert_task_write_guard(write)
        for guard in ('current.Epoch != basis.Epoch || ', 'reply.Position.Epoch != basis.Epoch || ',
                      'reply.Revision != current.Revision || ', ' && current.Version != basis.Version',
                      'if (!TaskReady || current != _taskBasis) throw TaskConflict(); '):
            with self.subTest(guard=guard), self.assertRaises(AssertionError):
                self.assert_task_write_guard(write.replace(guard, ''))
        with self.assertRaises(AssertionError):
            self.assert_task_write_guard(write.replace('var current =', 'accept?.Invoke(reply); var current ='))

    def test_soak_summary_requires_complete_matching_run(self):
        import json
        from summarize_host_soak import summarize
        host = dict(Id=12, Start=23, Threads=8, HandleCount=400, PrivateMemorySize64=1200, WorkingSet64=1500)
        rows = [dict(host=host, cycle=i, elapsed=576 * i, client_ns=(i + 1) * 1000000, retired=100 + i,
                     epoch="a" * 32, viewers=1 + i % 2) for i in range(51)]

        def lines(items):
            return ["SOAK_SAMPLE " + json.dumps(row) for row in items] + ["PASS isolated reopen duration_seconds 28800"]

        self.assertEqual(summarize(lines(rows), "8h")["client_ms"]["p95"], 49)
        for invalid in (lines(rows)[:-1], lines(rows[:-1]), lines(rows) * 2):
            with self.assertRaises(ValueError):
                summarize(invalid, "8h")
        for change in (dict(epoch="b" * 32), dict(host=dict(host, Start=24)), dict(viewers=1),
                       dict(elapsed=575), dict(cycle=2), dict(client_ns=-1)):
            with self.assertRaises(ValueError):
                summarize(lines([rows[0], dict(rows[1], **change), *rows[2:]]), "8h")
        with self.assertRaises(ValueError):
            summarize(lines(rows), "smoke")

    def assert_calendar_idle_guard(self, tick):
        self.assertEqual(tick.count('_calendar.AdvanceAsync('), 1)
        self.assertIn('if (!_config.WizardPending && !_inputOperation.HasValue && !WebInputFrozen && '
                      '!_repairOperation.HasValue && !_maintenance && !_blocked && !ShuttingDown && '
                      '(_approvedProgramCount > 0 && (_allowLocal || _agent != null) || HasActivePlanApproval)) '
                      'await _calendar.AdvanceAsync(', tick)

    def test_calendar_guard_rejects_missing_inverted_or_detached_checks(self):
        tick = method(read_csharp(WINUI / 'src/Yomori.Host/HostState.cs', keep_literals=False), 'TickAsync')
        self.assert_calendar_idle_guard(tick)
        approved = '_approvedProgramCount > 0 && (_allowLocal || _agent != null)'
        grouped = f'({approved} || HasActivePlanApproval)'
        # A bare OR at the end would bypass wizard, input, repair and shutdown guards.
        for changed in (approved, approved + ' || HasActivePlanApproval', 'HasActivePlanApproval',
                        grouped.replace('_approvedProgramCount > 0', '_verifiedPrograms != null'),
                        grouped.replace('_approvedProgramCount > 0', '_approvedProgramCount >= 0')):
            with self.subTest(changed=changed), self.assertRaises(AssertionError):
                self.assert_calendar_idle_guard(tick.replace(grouped, changed))
        for guard in ('!_config.WizardPending', '!_inputOperation.HasValue', '!WebInputFrozen', '!_repairOperation.HasValue',
                      '!_maintenance', '!_blocked', '!ShuttingDown'):
            for replacement in ('', guard[1:] + ' && ', guard + ' || '):
                with self.subTest(guard=guard, replacement=replacement), self.assertRaises(AssertionError):
                    self.assert_calendar_idle_guard(tick.replace(guard + ' && ', replacement))
        with self.assertRaises(AssertionError):
            self.assert_calendar_idle_guard(tick.replace('await _calendar.', 'return; await _calendar.'))

    def test_plan_approval_rechecks_current_data_before_claim(self):
        host = read_csharp(WINUI / 'src/Yomori.Host/HostState.cs')
        setup = method(host, 'HostState').partition('if (_activePlans is { } plans) ')[2]
        calendar, owner, _ = setup.partition('_owner = new(_calendar,')
        self.assertTrue(owner and calendar.startswith('_calendar = new('))
        self.assertEqual(calendar.count('_calendar ='), 1)
        for callback in ('ValidatePlanClaim', 'CheckPlanVersion'):
            self.assertIn(f'{callback} = {callback}', calendar)
        runtime = read_csharp(WINUI / 'src/Yomori.Host/HostState.PlanRuntime.cs')
        self.assertIn('ValidatePlanClaim(_calendar.Read(), Today, c.Target); return true;',
                      method(runtime, 'AllowsScheduledStart'))
        validate = method(runtime, 'ValidatePlanClaim')
        self.assertIn('grant.Version != _config.Version || doc.Revision != grant.Revision || '
                      'PlanDigest(doc) != grant.CalendarDigest) throw new InvalidDataException();', validate)
        self.assertIn('if (day != Today || !grant.Plans.Any(p => p.Scope == doc.EffectiveScope(day) && p.Slot == slot)) '
                      'throw new InvalidOperationException(', validate)
        local = read_csharp(WINUI / 'src/Yomori.Infrastructure.Windows/LocalCalendar.cs')
        self.assertIn('var doc = Read(); CheckPlanVersion?.Invoke(doc);', method(local, 'AdvanceAsync'))
        claim = method(local, 'Claim')
        self.assertIn('var guard = ValidatePlanClaim;', claim)
        self.assertIn('!automatic || channel != null || day != null || rule != null', claim)
        self.assertLess(claim.index('config.PinCurrent()'), claim.index('guard?.Invoke(doc, today, slot)'))
        self.assertLess(claim.index('guard?.Invoke(doc, today, slot)'), claim.index('_store.TryClaimMany('))
        self.assertIn('validateCurrent: guard == null ? null : current => guard(current, today, slot)', claim)
        store = method(read_csharp(APP / 'Services/CalendarStore.cs'), 'TryClaimMany')
        self.assertIn('using var held = AcquireLock(); var data = Read(); '
                      'if (data.Revision != expectedRevision) return new List<CalendarRun>(); '
                      'validateCurrent?.Invoke(data);', store)
        self.assertIn('ValidatePlanClaim?.Invoke(Read(), today, work.Slot);', method(local, 'CanResume'))

    def test_scheduler_counts_only_authorized_images_for_the_current_configuration(self):
        approvals = read_csharp(WINUI / "src/Yomori.Host/HostState.ProgramApprovals.cs")
        restore = method(approvals, "RestoreProgramApprovals")
        authorize = restore.index('_workspace.AuthorizeInstalledPrograms(manifest.Images);')
        for check in ('manifest.Root != _workspace.Root', 'manifest.Local != local', 'manifest.Agent != agent',
                      'manifest.Expires <= now', 'manifest.Revision != _calendar.Revision',
                      'manifest.Version != _config.Version', '!candidates.Contains(image.Path)'):
            self.assertLess(restore.index(check), authorize)
        self.assertLess(authorize, restore.index('_approvedProgramCount = manifest.Images.Length;'))

    def test_workspace_repair_requires_idle_peer_and_durable_confirmation(self):
        read = lambda path: read_csharp(WINUI / "src" / path)
        host = read("Yomori.Host/HostState.cs")
        self.assert_calendar_idle_guard(method(host, "TickAsync"))
        self.assertIn("private bool WebInputFrozen => _webInputHold.Frozen;", read("Yomori.Host/HostState.WebInput.cs"))
        write = method(host, "Write")
        self.assertLess(write.index('if (c.Method == "start" && WebInputFrozen) return Busy(id);'),
                        write.index("_owner.Start("))
        repair = read("Yomori.Host/HostState.AgentRepair.cs")
        for guard in ["prompt.Peer != peer", "prompt.Token != c.Instance", "prompt.Created >= 60000",
                      "_config.IsConfiguredChannel", "agent.SeparateSession", "!agent.Online", "_config.PinCurrent()"]:
            self.assertIn(guard, repair)
        self.assertLess(repair.index("Save(entry)"), repair.index(".RepairInstallation("))
        deployment = read("Yomori.Infrastructure.Windows/WorkspaceAgent.Repair.cs")
        self.assertLess(deployment.index("MatchesDeployment(xml, sid)"), deployment.index(".RegisterTask("))
        self.assertIn("prior != proposal.Prior", deployment)
        self.assertNotIn(".Run(", deployment)

    def test_incomplete_setup_blocks_dispatch_and_review_cannot_rewrite_the_marker(self):
        src = WINUI / "src"
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8")
        self.assertIn("if (!_config.WizardPending && !_inputOperation.HasValue", host)
        write = host.split("private Reply Write(", 1)[1]
        self.assertLess(write.index("_config.WizardPending"), write.index("_owner.Start("))
        self.assertIn('c.Method is "start" or "surface-prepare" or "surface-connect" or "open-desktop" or "package-install"', write)
        self.assertIn('c.Name != (_calendar.Read().CalendarMode ? "automatic" : "manual")', write)
        self.assertNotIn('"complete-wizard"', (src / "Yomori.Host/HostState.Mcp.cs").read_text("utf8"))
        wizard = read_csharp(VM / "HostPageModels.Wizard.cs")
        self.assertLess(wizard.index("basis.Profile?.Policy?.WizardPending != true"), wizard.index('new Command("complete-wizard"'))
        self.assertIn('now.Profile?.Policy?.WizardPending == false', wizard)
        for forbidden in ("MarkCompleted(", "AppPaths.", "TrySetTelemetryUpload", "Process.Start("):
            self.assertNotIn(forbidden, wizard)

    def test_portable_recovery_preserves_unknown_backup_and_interrupted_copy(self):
        from check_workspace_rollback import recover_portable_copy, portable_manifest
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            for name in ('active', 'ancestor', 'interrupted'):
                (root / name).mkdir()
                (root / name / 'config.json').write_text(name)
            before = portable_manifest(root)
            with self.assertRaises(ValueError):
                recover_portable_copy(root, portable_manifest(root / 'active'))
            with self.assertRaises(FileExistsError):
                recover_portable_copy(root, portable_manifest(root / 'ancestor'))
            self.assertEqual(before, portable_manifest(root))

    def test_portable_retirement_retries_only_transient_windows_failures(self):
        from unittest.mock import Mock, patch
        from check_workspace_rollback import retire_portable
        target, retired = Mock(), Mock()
        retired.exists.return_value = False
        locked = PermissionError("locked")
        locked.winerror = 5
        with patch("check_workspace_rollback.time.sleep") as wait:
            target.rename.side_effect = [locked, None]
            retire_portable(target, retired)
            self.assertEqual(target.rename.call_count, 2)
            wait.assert_called_once_with(.1)
            target.rename.reset_mock()
            target.rename.side_effect = locked
            with self.assertRaises(PermissionError):
                retire_portable(target, retired)
            self.assertEqual(target.rename.call_count, 9)
            target.rename.reset_mock()
            target.rename.side_effect = FileNotFoundError()
            with self.assertRaises(FileNotFoundError):
                retire_portable(target, retired)
            target.rename.assert_called_once_with(retired)
            retired.exists.return_value = True
            with self.assertRaises(FileExistsError):
                retire_portable(target, retired)
            target.rename.assert_called_once_with(retired)

    def test_original_settings_use_versioned_commands_and_keep_section_animations(self):
        settings = read_csharp(VIEWS / 'SettingsPage.xaml.cs')
        self.assertIn('ISettingsPage VM => App.Settings;', settings)
        self.assertIn('CancelSectionAnimation();', settings)
        self.assertIn('StartSectionEntranceAnimation(entering)', settings)
        self.assertIn('await Preferences.SetSettingsBooleanAsync(command)', settings)
        profile = read_csharp(VM / 'HostPageModels.Settings.cs')
        self.assertIn('SendSettingsAsync(basis, new("profile", Guid.NewGuid()', profile)
        self.assertIn('_session.SendForEpochAsync(command, basis.Position.Epoch)', profile)
        self.assertIn('_session.SetDraft("settings." + owner, dirty)', profile)

    def test_home_uses_host_snapshot_and_the_original_drawer(self):
        self.assertIn('Home = new HomePageModel(PageModels, BooleanSettings);', read_csharp(APP / 'App.xaml.cs'))
        source = read_csharp(VM / 'HostPageModels.Shell.cs')
        self.assertIn('view?.Profile?.Channels', source)
        self.assertIn('view?.Surfaces?.FirstOrDefault', source)
        for forbidden in ('Process.Start', 'AppPaths.', 'MainViewModel', 'File.Read', 'App.ViewModel'):
            self.assertNotIn(forbidden, source)
        page = read_csharp(VIEWS / 'HomePage.xaml.cs')
        self.assertIn('HomePageModel VM => App.Home;', page)
        self.assertIn('await VM.SetSettingsBooleanAsync(command)', page)
        self.assertNotIn('IsWorkspace', page)
        self.assertIn('home.DeactivateHome();', read_csharp(VIEWS / 'MainWindow.xaml.cs'))

    def test_history_keeps_original_pages_but_invalidates_reads_on_epoch_change(self):
        source = read_csharp(VM / 'HostPageModels.History.cs')
        stats = read_csharp(VM / 'HostPageModels.HistoryStats.cs')
        for api in ('"stats-page"', '"script-lines"', '"findings"', '"release-findings"',
                    '_session.SendForEpochAsync(command, epoch)'):
            self.assertIn(api, source + stats)
        for forbidden in ('AppPaths.', 'MainViewModel', 'File.Read', 'TaskLogModel.', 'App.ViewModel'):
            self.assertNotIn(forbidden, source + stats)
        self.assertLess(source.index('if (epoch != _historyEpoch)'), source.index('_historyLifetime.Cancel();'))
        self.assertIn('epoch == _historyEpoch && epoch == Current?.Position.Epoch', source)
        for name in ('Logs', 'Stats'):
            code = read_csharp(VIEWS / f'{name}Page.xaml.cs')
            self.assertIn(f'I{name}Page VM => App.{name};', code)
            self.assertNotIn('_workspaceSource', code)

    def test_manual_gestures_are_scoped_to_a_live_foreground_viewer(self):
        src = WINUI / "src"
        read = lambda path: (src / path).read_text(encoding="utf-8")
        host = read("Yomori.Host/HostState.Input.cs")
        for guard in ("request.Epoch != Epoch", "!AllowInput", "_viewers.GetValueOrDefault(c.Instance) != peer",
                      "!session.Owns(c.Lease)", "_active.HasValue", "_config.CheckCurrent()", "ManualInput.Current(gesture, peer)",
                      "!InputSurfaceReady(session, c.Lease, c.Binding)", "frame.Binding == binding", "_entries.ContainsKey(c.Operation)", "Block()"):
            self.assertIn(guard, host)
        self.assertLess(host.index("Save(entry);"), host.index("session.DispatchGesture("))
        self.assertNotIn("gesture", host.split("entry = new Entry(", 1)[1].split(";", 1)[0].lower())
        guard = read("Yomori.Infrastructure.Windows/ManualInput.cs")
        self.assertIn("GetForegroundWindow() == hwnd", guard)
        self.assertIn("pointer.Lease != c.Lease", host)
        self.assertIn("c.Index != pointer.Sequence + 1", host)
        self.assertIn("pointer.Window != gesture.Window", host)
        self.assertIn("pointer.Binding != c.Binding", host)
        self.assertIn("finally { up = send(false); }", guard)
        self.assertIn("ManualInput.Current(input, message.Peer)", read("Yomori.Infrastructure.Windows/GraphicsWorker.cs"))
        capture = read("Yomori.App/Views/MstscaxCaptureView.xaml.cs")
        model = read("Yomori.App/ViewModels/HostPageModels.Graphics.cs")
        self.assertIn("VM.CanClaim(this, tile) && Hwnd != 0 && GetForegroundWindow().ToInt64() == Hwnd", capture)
        self.assertIn("!owner.Observer && GraphicsOwns(owner, tile)", model)
        self.assertIn("!GraphicsLocked(tile.Target.Channel)", model)
        self.assertNotIn("manual-input", read("Yomori.Host/HostState.Mcp.cs"))

    def test_mcp_preview_version_and_conditional_result(self):
        src = WINUI / "src"
        api = (src / "Yomori.Host/HostState.Mcp.cs").read_text("utf8")
        self.assertIn("profile_version = write ? _config.Version : null", api)
        self.assertEqual(2, api.count("Version: profile"))
        self.assertLess(api.index('_owner.Stop('), api.index('Field("expected_profile")'))
        server = (src / "Yomori.App/Services/AgentSessionServer.cs").read_text("utf8")
        self.assertLess(server.index('session.ConditionalId = command.Id'), server.index('session.Send(command)'))
        self.assertIn('session.ConditionalId == ack.Id', server)
        self.assertIn('session.ConditionalId == status.Id', server)
        self.assertIn('session.Generation != generation || session.ConditionalId != id', server)

    def test_mcp_revocation_is_one_way_and_rechecked_after_admission(self):
        src = WINUI / "src/Yomori.Host"
        api = (src / "HostState.Mcp.cs").read_text("utf8")
        body = api.split("await _gate.WaitAsync(ct);", 1)[1]
        self.assertLess(body.index('if (McpMode == "off")'), body.index('if (tool == "yomori_status")'))
        # The two public verbs share a local function. Check both call sites under the gate.
        self.assertEqual(api.count('_owner.Stop('), 1)
        self.assertIn('_owner.Stop(batch, selected)', api.split('StopBatch(string batch, string? selected)', 1)[1])
        self.assertEqual(api.count('StopBatch('), 3)
        checked = body.split('write = write && McpMode == "write"', 1)[1]
        self.assertEqual(checked.count('return StopBatch('), 2)
        for guard in ('tool == "yomori_stop" && write', 'action == "stop" && write'):
            branch = checked.split('if (' + guard + ')', 1)[1].split('}', 1)[0]
            self.assertIn('return StopBatch(Id("batch_id").ToString("N"),', branch)
        sky = (src / "HostState.Sky.cs").read_text("utf8").split('await _gate.WaitAsync(ct);', 1)[1]
        self.assertLess(sky.index('writeOnly && (!write || McpMode != "write")'), sky.index('_navigationStop.Cancel()'))
        self.assertIn('writeOnly: route is "yomori_stop" or "yomori_input"', (src / "WorkspaceMcp.cs").read_text("utf8"))
        self.assertNotIn('"revoke-mcp"', api)
        host = (src / "HostState.cs").read_text("utf8")
        revocation = host.split('case "revoke-mcp":', 1)[1].split('case "cancel-auto-exit":', 1)[0]
        self.assertNotIn('McpMode = "write"', revocation)
        self.assertIn('StopMcp?.Invoke()', revocation)
        self.assertIn('else if (McpMode == "write")', revocation)

    def test_remote_script_stop_pins_the_command_and_requires_explicit_escalation(self):
        src = WINUI / "src"
        owner = (src / "Yomori.Application/RunOwner.cs").read_text("utf8")
        stop = owner.split("public bool StopScript(", 1)[1].split("public bool Stop(", 1)[0]
        for token in ("active.Id != batch", "TryGetValue(channel", "session.Work.Command != command", "!supports(generation)"):
            self.assertLess(stop.index(token), stop.index("session.Stop.Cancel()"))
        server = (src / "Yomori.App/Services/AgentSessionServer.cs").read_text("utf8")
        self.assertIn("scriptOnly && session.Generation != generation", server)
        self.assertIn("emergency: !scriptOnly, stopScriptOnly: scriptOnly", server)
        agent = (src / "Yomori.Infrastructure.Windows/WorkspaceAgent.cs").read_text("utf8")
        self.assertIn("sentScriptOnly && !scriptOnly()", agent)
        self.assertIn("version >= new Version(3, 2, 29)", agent)

    def test_preflight_uses_real_checks_without_claiming_or_dispatching(self):
        src = WINUI / "src"
        calendar = (src / "Yomori.Infrastructure.Windows/LocalCalendar.cs").read_text("utf8")
        preview, claim = calendar.split("public QueueCheck[] Preflight", 1)[1].split("public IReadOnlyList<Work> Claim", 1)
        for token in ("SelectQueues(", "Prepare(queue, doc,"):
            self.assertIn(token, preview)
            self.assertIn(token, claim)
        self.assertNotIn("TryClaimMany", preview)
        self.assertIn("TryClaimMany", claim)
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8")
        self.assertIn("return Preflight(id, c);", host)
        read = host.split("private Reply Preflight(", 1)[1].split("internal async Task<Reply> DispatchAsync", 1)[0]
        self.assertIn("_calendar.Preflight(", read)
        for forbidden in ("Save(", "Write(", "Start(", "Dispatch(", "Changed("):
            self.assertNotIn(forbidden, read)

    def test_update_download_binds_the_checked_release_without_launching_it(self):
        src = WINUI / "src"
        packages = (src / "Yomori.Infrastructure.Windows/WorkspacePackages.cs").read_text("utf8")
        self.assertIn("update.Id != command.Instance", packages)
        self.assertIn("update.Config != config.Version", packages)
        self.assertIn("MirrorChyanUpdate.MatchInstaller", packages)
        download = packages.split("private async Task DownloadUpdateAsync", 1)[1].split("private sealed class ProgressSink", 1)[0]
        self.assertLess(download.index("MirrorChyanUpdate.QueryAsync"), download.index("Fetch(preview.Url"))
        self.assertLess(download.index("config.CheckCurrent()"), download.index("File.Move(part, target"))
        for forbidden in ("Process.Start", "config.ScriptMirror", "command.Target", "command.Name"):
            self.assertNotIn(forbidden, download)

    def test_agent_screenshots_require_opt_in_and_match_the_original_command(self):
        src = WINUI / "src"
        read = lambda path: (src / path).read_text("utf8")
        self.assertIn('args.Contains("--allow-shots") && !args.Contains("--allow-agent")', read("Yomori.Host/Program.cs"))
        shots = read("Yomori.Infrastructure.Windows/WorkspaceShots.cs")
        for token in ("frame.Id != work.Command", "frame.WorkspaceSource != work.Generation", "frame.TaskName",
                      "work.ErrorShots : work.TimeoutShots", "Workspace.CheckPath(folder)", "Guid.TryParseExact(command",
                      "BinaryPrimitives.ReadInt32BigEndian", "FileMode.CreateNew"):
            self.assertIn(token, shots)
        self.assertNotIn("frame.CaptureId", shots)
        host = read("Yomori.Host/HostState.cs").split('case "shots":', 1)[1].split('case "script-lines":', 1)[0]
        self.assertLess(host.index("AllowShots"), host.index("WorkspaceShots.Read"))
        self.assertLess(host.index("shotRun?.Finished"), host.index("WorkspaceShots.List"))
        self.assertNotIn('"shot-part"', read("Yomori.Host/HostState.Mcp.cs"))

    def test_relative_motion_is_scoped_to_the_original_agent_and_never_sends_buttons(self):
        src = WINUI / "src"
        gate = (src / "Yomori.Host/HostState.Input.cs").read_text("utf8")
        self.assertLess(gate.index("grant.AcceptMotion"), gate.index("agent.MoveRelative"))
        self.assertLess(gate.index("_manualGrant?.Matches"), gate.index("agent.MoveRelative"))
        agent = (src / "Yomori.Infrastructure.Windows/WorkspaceAgent.cs").read_text("utf8")
        for check in ("RdpTargets.IsLocal(target.Host)", "MotionGeneration(target) == generation",
                      "_server.SendRelativeMouse(dx, dy, expectedGeneration: generation)"):
            self.assertIn(check, agent)
        server = (src / "Yomori.App/Services/AgentSessionServer.cs").read_text("utf8").split("public bool SendRelativeMouse", 1)[1]
        self.assertLess(server.index("session.Generation != expectedGeneration"), server.index("session.Send("))
        rollback = (TESTS / "check_workspace_rollback.py").read_text("utf8")
        self.assertLess(rollback.index("uninstall blocked with locked host"), rollback.index("restore-ancestor"))

    def test_agent_prewrite_refusal_is_not_an_unknown_delivery(self):
        src = WINUI / "src"
        server = (src / "Yomori.App/Services/AgentSessionServer.cs").read_text("utf8")
        command = server.split("public bool SendCommand(CommandFrame command, out string error", 1)[1]
        before, after = command.split("session.Send(command);", 1)
        self.assertIn("return false;", before)
        self.assertIn("throw;", after.split("return true;", 1)[0])
        self.assertNotIn("return false;", after.split("return true;", 1)[0])
        adapter = (src / "Yomori.Infrastructure.Windows/WorkspaceAgent.cs").read_text("utf8")
        dispatch = adapter.split("private async Task<Completion> DispatchAsync", 1)[1]
        self.assertEqual(dispatch.count("_server.SendCommand("), 1)
        refusal, exception = dispatch.split("if (!_server.SendCommand(", 1)[1].split("catch (Exception error)", 1)
        self.assertIn('return new("failed"', refusal)
        self.assertIn('return Unknown(', exception.split("var sent =", 1)[0])

    def test_picture_reminders_require_admission_and_matching_active_task(self):
        src = WINUI / "src"
        calendar = (src / "Yomori.Infrastructure.Windows/LocalCalendar.cs").read_text("utf8")
        self.assertIn("!pictureAvailable(channel)", calendar)
        self.assertIn("!pictureAvailable(work.Channel)", calendar.split("public bool CanResume", 1)[1])
        host = (src / "Yomori.Host/HostState.Graphics.cs").read_text("utf8")
        self.assertIn("session.TaskQuiet(task.Token) && _pictureNotices.Add((current.Channel, task.Index))", host)
        self.assertIn("_pictureBatch != _owner.ActiveBatch", host)
        self.assertNotIn("RequestTaskStallAsync", host)
        adapter = (src / "Yomori.Infrastructure.Windows/WorkspaceAgent.cs").read_text("utf8")
        self.assertIn('recorded.Contains((status.Progress, "task_started"))', adapter)
        self.assertIn('!recorded.Contains((status.Progress, "task_done"))', adapter)
        self.assertIn('status.Progress - 1 + (work.Before == null ? 0 : 1)', adapter)

    def test_background_picture_observation_never_grants_input_or_uses_the_direct_base(self):
        src = WINUI / "src"
        read = lambda path: (src / path).read_text("utf8")
        desktop = read("Yomori.Infrastructure.Windows/EmbeddedDesktop.cs")
        self.assertLess(desktop.index("if (_direct) return new"), desktop.index("_monitor.Advance"))
        self.assertLess(desktop.index("if (lease == Guid.Empty && !observing)"), desktop.index("_client.AddFrameConsumer"))
        self.assertIn("if (_lease != Guid.Empty)", desktop.split("private GraphicsStatus Present()", 1)[1].split("new CompositionWindow", 1)[0])
        host = read("Yomori.Host/HostState.Graphics.cs").split('if (c.Method == "surface-observe")', 1)[1].split('else if (c.Method', 1)[0]
        for guard in ('session.Target.Mode != "embedded"', '_config.CheckCurrent()', 'session.Target.Version != c.Version', 'session.Observe(c.Enabled.Value)'):
            self.assertIn(guard, host)
        for forbidden in (".Mount(", "_viewers[", "DispatchGesture", "StartSurface", "_owner."):
            self.assertNotIn(forbidden, host)
        session = read("Yomori.Infrastructure.Windows/GraphicsSession.cs")
        self.assertIn("status.DisplayLease == _lease && status.Observation == _observation", session)
        self.assertNotIn("surface-observe", read("Yomori.Host/HostState.Mcp.cs"))

    def test_workspace_grants_expire_on_surface_loss_or_agent_replacement(self):
        src = WINUI / "src"
        gate = (src / "Yomori.Host/HostState.Input.cs").read_text("utf8")
        sky = (src / "Yomori.Host/HostState.Sky.cs").read_text("utf8")
        motion = (src / "Yomori.Infrastructure.Windows/WorkspaceAgent.cs").read_text("utf8").split("public string? MotionGeneration", 1)[1].split("public bool MoveRelative", 1)[0]
        self.assertIn("SeparateSession", motion)
        self.assertIn("!InputSurfaceReady(surface, grant.Lease, grant.Binding)", gate)
        self.assertIn("MotionGeneration(surface.Target) != generation", gate)
        self.assertIn("frame.Binding == binding", gate)
        self.assertIn("gpu.Lease == lease && !gpu.Retiring", gate)
        self.assertIn("InspectionGeneration(session.Target) != review.Generation", sky)
        self.assertEqual(sky.count("!InputSurfaceReady(session, c.Lease, c.Binding)"), 2)

    def test_manual_grant_is_ephemeral_and_tasks_take_priority(self):
        src = WINUI / "src"
        host = (src / "Yomori.Host/HostState.cs").read_text("utf8")
        gate = (src / "Yomori.Host/HostState.Input.cs").read_text("utf8")
        self.assertLess(gate.index("_manualGrant?.Matches"), gate.index("session.DispatchGesture"))
        self.assertLess(gate.index("_manualGrant?.Matches"), gate.index("session.TrackGesture"))
        self.assertNotIn("c.Target", gate.split("// Never persist", 1)[1])
        self.assertIn("ManualInput.Focused(grant.Window, grant.Peer)", gate)
        self.assertLess(host.index("_manualGrant = null;", host.index('case "start":', host.index("private Reply Write"))), host.index("_owner.Start("))
        self.assertNotIn("release-manual", (src / "Yomori.Host/HostState.Mcp.cs").read_text("utf8"))

    def test_hold_and_shortcuts_share_the_scoped_keyboard_path(self):
        src = WINUI / "src"
        read = lambda path: (src / path).read_text(encoding="utf-8")
        ui = read("Yomori.App/Views/MstscaxCaptureView.xaml.cs")
        worker = read("Yomori.Infrastructure.Windows/GraphicsWorker.cs")
        gate = read("Yomori.Infrastructure.Windows/ManualInput.cs")
        for kind in ('"ctrl-key"', '"shift-key"', '"hold-key"'):
            for source in (ui, worker, gate):
                self.assertIn(kind, source)
        for check in ("PreviewKeyUp +=", "_heldKey == (int)e.Key", "e.KeyStatus.WasKeyDown", "Pressed(VirtualKey.Menu)",
                      "Pressed(VirtualKey.RightWindows)", "!Current(tile, generation)", "!Pressed((VirtualKey)key)"):
            self.assertIn(check, ui)
        self.assertIn("HeldGesture.Chord(Current", worker)
        self.assertIn("target.InputLocked || !Created", worker)
        self.assertIn("session.Target.InputLocked", read("Yomori.Host/HostState.Input.cs"))
        self.assertIn("Enabled: true, InputLocked: false", read("Yomori.App/ViewModels/HostPageModels.Graphics.cs"))
        self.assertIn('action != "move" && Key(action == "down")', worker)
        self.assertNotIn("SendInput(", worker)

    def test_workspace_gpu_requires_current_target_and_never_replaces_a_publisher(self):
        impl = WINUI / "src/Yomori.Infrastructure.Windows"
        gpu = (impl / "WorkspaceGpu.cs").read_text(encoding="utf-8")
        for guard in ('Op = "gpu_direct_acquire"', 'Op = "gpu_direct_stop", Text = _request',
                      'probe.TargetConfirmed', 'probe.AdapterLuid == _adapter', 'sequence > baseline',
                      'control.IsWgcActive', 'control.IsGpuSharedActive', 'result.Data is "worker_joined" or "no_publisher"'):
            self.assertIn(guard, gpu)
        self.assertNotIn('Op = "gpu_direct_start"', gpu)
        self.assertEqual(gpu.count('CallMcpAsync('), gpu.count('CallMcpAsync(_generation,'))
        worker = (impl / "EmbeddedDesktop.cs").read_text(encoding="utf-8")
        self.assertIn('DirectGpuGfx = _direct', worker)
        self.assertNotIn('TryGrabFrame', worker)
        rust = (WINUI / 'agent-rs/src/gpu_direct_capture.rs').read_text(encoding="utf-8")
        start = rust.split('pub fn start_publisher(', 1)[1].split('let worker = thread::Builder', 1)[0]
        self.assertIn('if replace {\n        stop_matching_publisher("",', start)
        self.assertIn('if publisher.is_some()', start)
        rpc = (WINUI / 'agent-rs/src/desktop.rs').read_text(encoding="utf-8")
        self.assertIn('"gpu_direct_start" | "gpu_direct_acquire"', rpc)
        self.assertIn('&call.id, op == "gpu_direct_start"', rpc)

    def test_product_sources_have_one_owner_and_backend_never_loads_the_app(self):
        from graphlib import TopologicalSorter
        src = WINUI / "src"
        projects = {p.stem: p for p in src.glob("Yomori.*/*.csproj")}
        graph, owners = {}, {}
        for name, project in projects.items():
            xml = ET.parse(project)
            graph[name] = {Path(n.attrib["Include"].replace("\\", "/")).stem for n in xml.iter("ProjectReference")}
            self.assertFalse(graph[name] - projects.keys(), name)
            if name != "Yomori.App":
                self.assertNotIn("Yomori.App", graph[name])
            sources = {p.resolve() for p in project.parent.rglob("*.cs") if not {"bin", "obj"}.intersection(p.parts)}
            for item in xml.iter("Compile"):
                for include in item.get("Include", "").split(";"):
                    if not include.strip():
                        continue
                    linked = (project.parent / include.strip().replace("\\", "/")).resolve()
                    self.assertTrue(linked.is_file(), linked)
                    self.assertNotIn(linked, sources)
                    sources.add(linked)
                for pattern in item.get("Remove", "").split(";"):
                    if pattern.strip():
                        sources.difference_update(p.resolve() for p in project.parent.glob(pattern.strip().replace("\\", "/")))
            for path in sources:
                # Standalone Watchdog embeds three existing diagnostic sources independently.
                if path in owners and "Yomori.Watchdog" in (owners[path], name):
                    self.assertIn(path.relative_to(src).as_posix(), {
                        "Yomori.Watchdog/HangProbe.cs", "Yomori.App/Services/FailureLog.cs",
                        "Yomori.App/Services/ArtifactFileWriter.cs"})
                    continue
                self.assertFalse(path in owners, f"{path} also belongs to {owners.get(path)}")
                owners[path] = name
        self.assertEqual(len(tuple(TopologicalSorter(graph).static_order())), len(projects))
        self.assertEqual(owners[(src / "Yomori.App/Services/CalendarStore.cs").resolve()], "Yomori.Shared.Windows")
        self.assertEqual(graph["Yomori.Shared.Windows"], {"Yomori.Core"})
        self.assertFalse(graph["Yomori.Contracts"])
        self.assertLessEqual(graph["Yomori.Client"], {"Yomori.Contracts", "Yomori.Transport"})
        self.assertNotIn("Yomori.Infrastructure.Windows", graph["Yomori.App"])
    def test_index_uses_relative_locations_and_ignores_outputs(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for folder in ("obj", "bin", "Services"):
                (root / folder).mkdir()
                (root / folder / "Fixture.cs").write_text(
                    '// File.Delete(secret);\nApp.MainWindow.DispatcherQueue;\n'
                    'using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);\n'
                    'Process.Start(info);\n', encoding="utf-8")
            self.assertCountEqual(list(inventory(root)), [
                (tag, "Services/Fixture.cs", line) for tag, line in
                [("window", 2), ("dispatch", 2), ("files", 3), ("locks", 3), ("processes", 4)]])

    def test_projects_do_not_load_the_frontend_or_an_execution_adapter(self):
        for name in ("HostSplitChecks", "HostSplitClient"):
            directory = TESTS / name
            project = ET.parse(directory / f"{name}.csproj")
            self.assertEqual(project.findtext(".//TargetFramework"), "net8.0-windows")
            for kind in ("Import", "PackageReference", "Reference", "UseWinUI", "UseWPF"):
                self.assertFalse(project.findall(f".//{kind}"), (name, kind))
            references = [(directory / ref.attrib["Include"]).resolve()
                          for ref in project.iter("ProjectReference")]
            links = [(directory / item.attrib["Include"]).resolve() for item in project.iter("Compile")]
            if name == "HostSplitClient":
                self.assertEqual((references, links), ([], []))
            else:
                self.assertEqual(references, [WINUI / "src/Yomori.Core/Yomori.Core.csproj"])
                self.assertEqual(len(links), len(set(links)))
                self.assertIn(TESTS / "HostSplitClient/ProbeWire.cs", links)
                app = WINUI / "src/Yomori.App"
                production = {p.relative_to(app).as_posix() for p in links if p.is_relative_to(app)}
                self.assertEqual({p for p in production if not p.startswith(("Models/", "Helpers/"))}, {
                    "Services/CalendarStore.cs", "Services/CalendarCoordinator.cs", "Services/FailureLog.cs",
                    "Services/NotificationCenter.cs", "Services/ArtifactFileWriter.cs",
                    "Services/TrayIcon.cs", "Services/TrayNative.cs", "Services/MstscaxInterop.cs",
                    "Application/Scheduling/CalendarSchedule.cs", "Application/Scheduling/CalendarScheduler.cs",
                    "Services/SurfaceState.cs", "Services/SurfaceMountLease.cs", "Services/SurfaceCoordinator.cs",
                    "Services/SurfaceCapabilities.cs"})
            for path in [*links, *directory.glob("*.cs")]:
                source = read_csharp(path, keep_literals=False)
                if path.name == "NoticeProbe.cs":
                    self.assertIn("string BaseDir => throw new InvalidOperationException", source)
                    self.assertEqual(source.count("AppPaths"), 1)
                elif path.name == "NotificationCenter.cs":
                    self.assertEqual(source.count("AppPaths"), 1)
                    self.assertIn("AppPaths.BaseDir", source)
                else:
                    self.assertNotRegex(source, r"\bAppPaths\b")
                self.assertNotRegex(source, r"\b(?:Microsoft\.UI|NotificationService|Registry|ConfigManager|AgentSessionServer|"
                                    r"ScriptRunner|RdpEmbeddedClient|YomoriMcpServer|TcpListener)\b", str(path))
                if name == "HostSplitClient":
                    self.assertNotRegex(source, r"\b(?:File|FileStream|Directory|CalendarStore|RunHostSettlementLedger)\b")

    def test_tray_and_notices_have_no_external_delivery_or_desktop_control(self):
        host = TESTS / "HostSplitChecks"
        tray = read_csharp(host / "TrayProbe.cs", keep_literals=False)
        self.assertIn("GetWindowThreadProcessId(_window", tray)
        self.assertIn("pid != Environment.ProcessId", tray)
        self.assertIn("StaPump.RunAsync", tray)
        self.assertIn("ApartmentState.STA", read_csharp(host / "StaPump.cs", keep_literals=False))
        self.assertIn("PostMessageW(_window", tray)
        self.assertNotRegex(tray, r"\b(?:HWND_BROADCAST|SendInput|Process|SetSkydive)\b")
        notice = read_csharp(host / "NoticeProbe.cs", keep_literals=False)
        self.assertIn("new NotificationCenter(Path.Combine(root, name))", notice)
        self.assertEqual(notice.count("ResetOnStartup("), 1)
        self.assertNotIn("new NotificationCenter()", notice)
        for name in ("Program.cs", "ProbeHost.cs"):
            self.assertNotIn("ResetOnStartup", read_csharp(host / name, keep_literals=False))

    def test_media_child_only_probes_a_disconnected_control_and_synthetic_texture(self):
        host = TESTS / "HostSplitChecks"
        child = read_csharp(host / "MediaProbe.cs", keep_literals=False)
        self.assertIn("ProbeWire.CheckPeer(pipe, owner", child)
        self.assertIn("ProbeWire.CheckPeer(_pipe, _child", child)
        self.assertIn("owner.Exited", child)
        self.assertIn("StaPump.RunAsync", child)
        self.assertIn("MstscaxInterop.CreateControl", child)
        for path in host.glob("*.cs"):
            source = read_csharp(path, keep_literals=False)
            self.assertNotRegex(source, r"MstscaxInterop\.(?!CreateControl|TryGet)|\b(?:SendInput|RdpHostMain)\b")
        native = (TESTS / "host_split_texture.cpp").read_text(encoding="utf-8-sig")
        self.assertIn("DXGI_SHARED_RESOURCE_READ, name", native)
        self.assertNotIn("DXGI_SHARED_RESOURCE_WRITE", native)
        self.assertIn("desc.Width = desc.Height = 1", native)
        self.assertIn("AcquireSync(2, 0) != WAIT_TIMEOUT", native)
        self.assertNotRegex(native, r"DuplicateOutput|BitBlt|SendInput|OpenProcess|GetDesktopWindow")

    def test_media_evidence_precedes_input_and_release_ack(self):
        visit = read_csharp(TESTS / "HostSplitChecks/ProbeHost.cs", keep_literals=True)
        order = [visit.index(step) for step in (
            "media.PublishAsync", "ReadAsync<SampleReceipt>", "sample != new SampleReceipt",
            "_display.ObserveSample", '"simulate-input"', "media.HoldSimulatedInputAsync", "_display.GrantSimulatedInput",
            "_display.Detach", "if (!detached) await client.WaitForExitAsync", "media.ReleaseSimulatedInputAsync",
            "_display.ConfirmInputRelease", "media.RetireAsync", "_display.CompleteRelease", '"released"')]
        self.assertEqual(order, sorted(order))

    def test_missing_receipts_and_repeated_calendar_claims_run_in_the_fixture(self):
        host = TESTS / "HostSplitChecks"
        main = read_csharp(host / "Program.cs", keep_literals=False)
        for check in ("DisplayProbe.CheckReleaseBarriers()",
                      "CalendarProbe.CheckRepeatedTicksAsync(root, ct)"):
            self.assertIn(check, main)
        child = read_csharp(host / "MediaProbe.cs", keep_literals=False)
        self.assertIn("message.Resource != offer.Resource", child)
        self.assertIn("message.Frame != frame", child)
        self.assertIn("receipt != (message with { Action = reply })", child)
        display = read_csharp(host / "DisplayProbe.cs", keep_literals=False)
        self.assertIn("!_pendingInputRelease.IsEmpty", display)
        self.assertIn("token != _pendingInputRelease", display)
        calendar = read_csharp(host / "CalendarProbe.cs", keep_literals=False)
        self.assertIn("i < 100", calendar)
        self.assertIn("await probe.TickAsync(replay: true, ct)", calendar)
        self.assertIn("history.Read(3) != first", calendar)

    def test_media_exit_blocks_a_new_process_before_any_offer(self):
        host = TESTS / "HostSplitChecks"
        main = read_csharp(host / "Program.cs", keep_literals=True)
        self.assertLess(main.index('failedHost.VisitAsync("media-exit"'), main.index('failedHost.VisitAsync("blocked"'))
        visit = read_csharp(host / "ProbeHost.cs", keep_literals=True)
        self.assertLess(visit.index('"release-pending"'), visit.index('_display.Attach'))
        self.assertIn('catch (EndOfStreamException) when (scenario == "media-exit")', visit)
        self.assertIn('await media.CheckEarlyExitAsync(token)', visit)
        self.assertIn('if (!lost)', visit)
        self.assertIn('_display.AssertFailedRelease()', visit)
        self.assertIn('await _child.WaitForExitAsync(ct)', read_csharp(host / "MediaProbe.cs", keep_literals=False))

    def test_response_loss_and_restart_share_the_verified_pipe_without_media(self):
        host = TESTS / "HostSplitChecks"
        session = read_csharp(host / "ClientSession.cs", keep_literals=True)
        self.assertIn('PipeOptions.CurrentUserOnly', session)
        self.assertLess(session.index('ProbeWire.CheckPeer(pipe, client'), session.index('await exercise('))
        self.assertIn('ControlProbe.CheckAsync(root, ct)', read_csharp(host / "Program.cs", keep_literals=False))
        probe = read_csharp(host / "ControlProbe.cs", keep_literals=True)
        self.assertLess(probe.index('await HandleAsync(request, ct)'), probe.index('pipe.Dispose()'))
        self.assertLess(probe.index('request.Epoch != _epoch'), probe.index('_accepted.Add(id, request)'))
        self.assertLess(probe.index('previous != request'), probe.index('calendar.TickAsync(replay: false, owner)'))
        self.assertEqual(probe.count('calendar.TickAsync('), 1)
        self.assertNotRegex(probe, r'\b(?:MediaProbe|DisplayProbe|FrameOffer|SurfaceMountToken)\b')
        client = read_csharp(TESTS / "HostSplitClient/ControlClient.cs", keep_literals=True)
        self.assertIn('await pipe.ReadAsync(first, ct) == 0', client)
        self.assertLess(client.index('await Exchange(query, "found")'), client.index('await Exchange(start, "duplicate")'))

    def test_control_timing_is_client_measured_and_excludes_warmup(self):
        probe = read_csharp(TESTS / "HostSplitChecks/ControlProbe.cs", keep_literals=True)
        client = read_csharp(TESTS / "HostSplitClient/ControlClient.cs", keep_literals=True)
        self.assertIn('attempt <= 50', probe)
        self.assertIn('attempt is 2 or 3 or 4', probe)
        self.assertIn('i = -10; i < 200;', client)
        self.assertIn('if (i >= 0)', client)
        self.assertIn('Stopwatch.GetElapsedTime(connected)', client)
        self.assertIn('p50 = Rank(.50), p95 = Rank(.95), max = sorted[^1], values', probe)

    def test_subscription_gap_invalidates_state_and_slow_ack_does_not_gate_settlement(self):
        host = TESTS / "HostSplitChecks"
        self.assertIn('new SubscriptionProbe(calendar, _epoch).CheckAsync',
                      read_csharp(host / "ControlProbe.cs", keep_literals=False))
        probe = read_csharp(host / "SubscriptionProbe.cs", keep_literals=True)
        order = [probe.index(step) for step in ('"slow"', '"waiting"', 'var pending =', '"fast"',
                 'calendar.CompleteExecutor()', 'await execution.WaitAsync', 'await other.WaitForExitAsync',
                 'pending.IsCompleted', '"resume"', 'await pending')]
        self.assertEqual(order, sorted(order))
        self.assertIn('if (_tail.Count == Capacity) _tail.Dequeue()', probe)
        client = read_csharp(TESTS / "HostSplitClient/SubscriptionClient.cs", keep_literals=True)
        for reason in ('range', 'epoch', 'gap'):
            self.assertIn(f'await RestoreAsync("{reason}")', client)
        self.assertLess(client.index('_current = null'), client.index('foreach (var update'))
        self.assertLess(client.index('candidate.Position != replay.Watermark'), client.index('_current = candidate'))
        self.assertNotRegex(client, r'\b(?:ControlRequest|FrameOffer|NoticeHistory|SampleReceipt)\b')

    def test_wgc_uses_only_the_owned_fixture_and_checks_new_pixels(self):
        native = (TESTS / "host_split_wgc.cpp").read_text(encoding="utf-8-sig")
        self.assertIn("if (argc != 1) return 1;", native)
        self.assertIn("hwnd = CreateWindowExW(0,", native)
        self.assertIn("ShowWindow(hwnd, SW_SHOWNOACTIVATE)", native)
        self.assertIn("GetWindowThreadProcessId(hwnd, &pid) != GetCurrentThreadId()", native)
        self.assertIn("pid != GetCurrentProcessId()", native)
        self.assertIn("verify();\n        check_hresult(interop->CreateForWindow(hwnd,", native)
        self.assertNotRegex(native, r"CreateForMonitor|GetDesktopWindow|GetForegroundWindow|FindWindow|"
                                    r"EnumWindows|PrintWindow|GetDC\(|BitBlt|DuplicateOutput|SendInput")
        self.assertIn("frame.Close();\n                pool.Recreate(", native)
        self.assertIn("stamp > lastTime", native)
        self.assertIn("d.Width == UINT(width) && d.Height == UINT(height)", native)
        self.assertIn("matches >= 2", native)
        self.assertIn("session.Close();\n        pool.Close();", native)
        self.assertLess(native.index("probe.attach(window, false)"), native.index("probe.attach(window, true)"))

    def test_occlusion_uses_a_separate_opaque_window_without_capturing_it(self):
        native = (TESTS / "host_split_wgc.cpp").read_text(encoding="utf-8-sig")
        self.assertEqual(native.count("interop->CreateForWindow("), 1)
        cover = native.split("struct Cover {", 1)[1].split("struct Probe {", 1)[0]
        for check in ("GetStockObject(BLACK_BRUSH)", "!EqualRect(&target, &mask)", "WindowFromPoint(point) != expected",
                      "checkPoints(target, hwnd)", "checkPoints(rect, window.hwnd)", "DwmFlush()"):
            self.assertIn(check, cover)
        self.assertNotRegex(cover, r"CreateForWindow|CreateForMonitor|GraphicsCaptureItem")
        order = [native.index(step) for step in ('"resized"', 'cover.show(window)', '"covered", &cover',
                                                'cover.remove(window)', '"uncovered"', '"reattached"')]
        self.assertEqual(order, sorted(order))

    def test_cloaked_capture_keeps_the_child_hidden_and_checks_ownership(self):
        native = (TESTS / "host_split_wgc.cpp").read_text(encoding="utf-8-sig")
        self.assertIn("exercise(false);", native)
        self.assertIn("exercise(true);", native)
        self.assertLess(native.index("DwmSetWindowAttribute(hwnd, DWMWA_CLOAK,"),
                        native.index("ShowWindow(hwnd, SW_SHOWNOACTIVATE)"))
        for evidence in ("WS_CHILD | WS_VISIBLE", "DWMWA_CLOAKED", "DWM_CLOAKED_APP",
                         "GetParent(child) != hwnd", "GetWindowThreadProcessId(child, &pid)",
                         "RedrawWindow(cloaked ? child : hwnd", "IsWindow(window.child)"):
            self.assertIn(evidence, native)

    def test_ci_executes_both_isolated_outputs_before_packaging(self):
        ci = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8-sig")
        job = ci.split("\n  calendar-v2:", 1)[1].split("\n  diagnostics:", 1)[0]
        action = ".github/actions/host-split-checks"
        self.assertIn(f"uses: ./{action}", job)
        probe = (ROOT / action / "action.yml").read_text(encoding="utf-8-sig")
        for name, folder in (("HostSplitClient", "client"), ("HostSplitChecks", "host")):
            self.assertIn(f'dotnet publish winui3/tests/{name}/{name}.csproj '
                          f'-c Release --no-self-contained -o "$probe/{folder}"', probe)
        self.assertIn('& "$probe/host/HostSplitChecks.exe" | Tee-Object', probe)
        self.assertEqual(probe.count('if ($LASTEXITCODE -ne 0)'), 5)
        self.assertIn('winui3/tests/host_split_wgc.cpp', probe)
        self.assertIn('& "$probe/HostSplitWgc.exe" | Tee-Object -FilePath "$probe/wgc.log"', probe)
        self.assertIn("$wgcExit -eq 2 -and $evidence -match", probe)
        self.assertIn("$wgcExit -ne 0 -or $evidence -notmatch", probe)
        self.assertIn('winui3/tests/host_split_texture.cpp', probe)
        self.assertIn('"$probe/client/HostSplitTexture.dll"', probe)
        branch = (ROOT / ".github/workflows/verify-host-split.yml").read_text(encoding="utf-8-sig")
        self.assertIn(f"uses: ./{action}", branch)
        self.assertIn("contents: read", branch)
        self.assertNotRegex(branch + probe, r"contents: write|gh release|workflows/(?:build|release)[.]yml")
        self.assertIn("needs: [adaptations, calendar-v2]", ci.split("\n  build:", 1)[1])
        for path in (WINUI / "Yomori.sln", WINUI / "tools/package_release.py",
                     WINUI / "src/Yomori.App/Yomori.App.csproj"):
            self.assertNotIn("HostSplit", path.read_text(encoding="utf-8-sig"))
