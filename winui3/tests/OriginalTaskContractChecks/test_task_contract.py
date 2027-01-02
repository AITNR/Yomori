"""Mutate the actual task verifier's production inputs in memory, without starting Host."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import verify_tasks_script_settings as checks


class TaskContractTests(unittest.TestCase):
    def reject(self, check, path, needle, replacement, failure):
        # Require a passing unmodified control and exactly one concrete mutation.
        # A pre-existing failure or a fixture that no longer matches must fail this test.
        read = checks.read_text
        source = read(path)
        self.assertTrue(needle.strip())
        self.assertEqual(source.count(needle), 1, f"{path.name}: non-unique mutation {needle}")
        changed = source.replace(needle, replacement)
        self.assertNotEqual(source, changed)
        check()
        with patch.object(checks, "read_text", lambda p: changed if p == path else read(p)):
            with self.assertRaisesRegex(AssertionError, failure):
                check()

    def test_header_preserves_lane_and_original_revision(self):
        header = checks.VIEWS / "MainWindow.CalendarHeader.cs"
        self.reject(checks.test_header_calendar_start, header, "channelId: scopeId, automatic: false",
                    "channelId: null, automatic: false", "guarded header dispatch")
        self.reject(checks._check_header_review, checks._MODELS / "HostPageModels.ShellCommands.cs",
                    'check with { Method = "start", Operation = Guid.NewGuid() }',
                    'check with { Method = "start", Revision = Current.Revision, Operation = Guid.NewGuid() }',
                    "IWindowRunPanel.StartCalendarSlotAsync")

    def test_no_dispatch_before_confirmation_or_after_changed_review(self):
        path = checks._MODELS / "HostPageModels.ShellCommands.cs"
        self.reject(checks._check_header_review, path,
                    "if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !ready)",
                    "if (!ready)", "IWindowRunPanel.StartCalendarSlotAsync")
        self.reject(checks._check_header_review, path, "var result = await _session.SendForEpochAsync(check with",
                    "await _session.SendForEpochAsync(check, basis.Position.Epoch); var result = await _session.SendForEpochAsync(check with",
                    "only the reviewed preflight")
        self.reject(checks._check_header_review, path, "if (!Valid()) return stale;\n            var result =",
                    "var result =", "IWindowRunPanel.StartCalendarSlotAsync")

    def test_host_manual_repeat_does_not_weaken_automatic_claims(self):
        path = checks._WINDOWS / "LocalCalendar.cs"
        for mutant in ("true", "false"):
            with self.subTest(mutant=mutant):
                self.reject(checks._check_host_dispatch, path, "allowHistoricalRepeat: !automatic",
                            f"allowHistoricalRepeat: {mutant}", "LocalCalendar.cs Claim")
        self.reject(checks._check_host_dispatch, path, "connect = automatic && _agents.AllowAutoConnect",
                    "connect = _agents.AllowAutoConnect", "LocalCalendar.cs Prepare")
        self.reject(checks._check_host_dispatch, path, "item = ResolvePaths(doc, item, channel);",
                    "// item = ResolvePaths(doc, item, channel);", "LocalCalendar.cs Prepare")

    def test_board_whole_slot_and_workspace_lane_are_distinct(self):
        self.reject(checks._check_board_run, checks._BOARD, "VM.CheckCalendarSlotAsync(saved, slot, _day)",
                    'VM.CheckCalendarSlotAsync(saved, slot, _day, "")', "OnPreview")
        self.reject(checks._check_workspace_run, checks.VIEWS / "TaskWorkspacePage.Calendar.cs",
                    "VM.StartCalendarSlotAsync(_date, slot.Id, revision, channel)",
                    "VM.StartCalendarSlotAsync(_date, slot.Id, revision, null)", "StartAsync")
        self.reject(checks._check_workspace_run, checks.VIEWS / "TaskWorkspacePage.Queues.cs",
                    "() => StartAsync(q.ChannelId)", "() => StartAsync(null)", "QueueCard")

    def test_no_preflight_replay_or_stale_receipt(self):
        self.reject(checks._check_preflight_and_start, checks._PREVIEW,
                    "new TaskPreview(basis, key, slotId, channelId)", "new TaskPreview(basis, key, slotId, null)",
                    "ICalendarPage.StartCalendarSlotAsync")
        self.reject(checks._check_preflight_and_start, checks._PREVIEW,
                    "_taskPreview = null;\n        var reply", "var reply", "ICalendarPage.StartCalendarSlotAsync")
        self.reject(checks._check_preflight_and_start, checks._PREVIEW, "reply.Position.Epoch != basis.Epoch ||",
                    "", "ICalendarPage.CheckCalendarSlotAsync")

    def test_restore_and_mode_require_original_editor(self):
        check = checks.test_task_workspace_navigation_and_events
        self.reject(check, checks._BOARD, "var restore = VM.CreateCalendarEditor();", "var restore = _editor;", "OnRestore")
        self.reject(check, checks._PLAN, "await VM.SetCalendarModeAsync(editor, active);",
                    "await VM.SetCalendarModeAsync(_editor, active);", "restored page V2 plan editor missing")
        self.reject(check, checks.APP / "Services/CalendarStore.cs", "if (beforeReplace?.Invoke() == false) return false;",
                    "", "CalendarStore.cs Write")

    def test_close_discard_and_late_draft_changes(self):
        self.reject(checks._check_orchestration_drafts, checks.VIEWS / "MainWindow.Close.cs",
                    "if (!await TryLeaveScriptSettingsBeforeCloseAsync() || _windowSubscriptionsClosed) return;",
                    "if (_windowSubscriptionsClosed) return;", "HandleCloseRequestAsync")
        self.reject(checks._check_orchestration_drafts, checks._PLAN, "_editor = VM.CreateCalendarEditor();",
                    "_editor = null;", "restored page leave guard")
        self.reject(checks._check_library_save, checks._LIBRARY,
                    "if (!committed || _library.IsDirty || _form.PendingLibraryInput)",
                    "if (!committed)", "PersistDraftAsync")
        self.reject(checks.test_draft_leave_save_and_navigation_guards, checks._LIBRARY,
                    "if (choice == ContentDialogResult.Primary) return await PersistDraftAsync();",
                    "if (choice == ContentDialogResult.Primary) return true;", "LeaveLibraryAsync")

    def test_task_policy_cannot_be_replaced_with_decoy_text(self):
        call = "await VM.SaveTaskAsync(_library);"
        for decoy in ("// " + call, 'var log = "' + call + '";', 'var log = """' + call + '""";',
                      "if (false) { " + call + " }", "\n#if false\n" + call + "\n#endif\n"):
            with self.subTest(decoy=decoy):
                self.reject(checks._check_library_save, checks._LIBRARY, call, decoy,
                            "PersistDraftAsync|conditional or inactive code")
        self.reject(checks._check_library_save, checks._LIBRARY, "!await ConfirmDraftPolicyAsync(Draft, Selected?.Task)",
                    "false", "PersistDraftAsync|conditional or inactive code")

    def test_rules_use_verified_write_and_receipt(self):
        self.reject(checks._check_calendar_save, checks._TASKS, "await TaskEnsureReadAsync(current);\n            if (!TaskReady",
                    "if (!TaskReady", "TaskWriteAsync")
        self.reject(checks._check_calendar_save, checks._TASKS, "editor.AcceptSaved(rules, reply.Revision.Value)",
                    "editor.Reload()", "TaskAdopt")
        self.reject(checks.test_calendar_editor_and_start_are_separate, checks.VIEWS / "TaskWorkspacePage.Calendar.cs",
                    "await VM.SaveCalendarAsync(_calendar);", "await VM.SaveCalendarAsync(_calendar); await StartAsync(null);",
                    "saving must never dispatch")

    def test_selected_import_preserves_explicit_choices_backup_and_readback(self):
        self.reject(checks._check_selected_import, checks._LIBRARY,
                    "if (decisions is null || !Clean()) return;", "if (decisions is null) return;", "ImportAsync")
        self.reject(checks._check_selected_import, checks._WINDOWS / "CalendarTaskEditor.cs",
                    "choices.SourceHash != LegacyQueueSource.Capture(path).Digest", "false", "ApplyTaskEdit")
        retirement = checks.APP / "Services/LegacyQueueRetirement.cs"
        self.reject(checks._check_selected_import, retirement, "LegacyQueueSource.AtomicWrite(selected,",
                    "LegacyQueueSource.AtomicWrite(sourcePath,", "ImportSelected")
        self.reject(checks._check_selected_import, retirement, "Equivalent(preview.Document, store.Read())", "true", "ImportSelected")

    def test_installed_conflict_cannot_auto_merge(self):
        self.reject(checks._check_migration_conflicts, checks._HOST / "HostMigrationDiscovery.cs",
                    "invalid || !preview.CanRetire || preview.RuleDifferences", "invalid || preview.RuleDifferences", "Inspect")
        self.reject(checks._check_migration_conflicts, checks._HOST / "HostMigrationConversion.cs",
                    "if (!result.Complete) throw new MigrationConflict(", "if (result.Complete) throw new MigrationConflict(", "Prepare")

    def test_mapping_is_bound_to_every_original_row(self):
        queue = checks._HOST / "HostMigrationQueue.cs"
        for guard in ("plan.SourceHash != ids.SourceHash || ", "plan.Revision != ids.Revision || ",
                      "choice.Row != ids.Rows[i].Row || ", "!targets.TryGetValue(choice.Target, out existing)"):
            with self.subTest(guard=guard):
                self.reject(checks._check_migration_conflicts, queue, guard, "false" if guard.startswith("!") else "", "ProjectQueue")
        self.reject(checks._check_migration_conflicts, queue, "if (request.QueueProof != proof) throw Changed();", "", "ConfirmQueue")

    def test_mapping_requires_recorded_rows_and_final_local_confirmation(self):
        self.reject(checks._check_installed_import, checks.APP / "HostMigrationDialog.Queue.cs",
                    "choices.Count == view.Rows.Length && choices.Count > 0", "choices.Count > 0", "EditQueueAsync")
        self.reject(checks._check_installed_import, checks.APP / "HostMigration.cs",
                    "if (cancellationToken.IsCancellationRequested || edit.Cancel) return null;", "", "ResolveAsync")
        self.reject(checks._check_installed_import, checks.APP / "HostMigration.cs",
                    "if (confirmation == ContentDialogResult.Primary)", "if (confirmation != ContentDialogResult.None)", "ResolveAsync")

    def test_mapping_requires_locked_review_staging_and_readback(self):
        check = checks._check_migration_conflicts
        self.reject(check, checks._HOST / "HostMigrationTransaction.cs", "var approved = ConfirmQueue(request, current, selected);",
                    "var approved = ConfirmQueue(request, scan, selected);", "Handle")
        path = checks._HOST / "HostMigrationConversion.cs"
        self.reject(check, path, "ReadQueue(candidate, job.Day)", "ReadQueue(origin.Path, job.Day)", "Prepare")
        self.reject(check, path, "choices: projection.Decisions", "choices: null", "Prepare")
        self.reject(check, path, "if (projection != null && Fingerprint(after) != projection.Digest) throw Changed();", "", "Prepare")

    def test_selection_stays_with_one_source_from_dialog_to_recovery(self):
        check = checks._check_installed_import
        for path, old, new, error in (
            (checks.APP / "HostMigrationDialog.cs", 'return ("select", sources[selected].Choice);',
             'return ("select", sources[0].Choice);', "ChooseAsync"),
            (checks._HOST / "HostMigrationQueue.cs", "QueueView(input, inventory.Day, origin.View.Choice)",
             "QueueView(input, inventory.Day, origin.Digest)", "ReviewQueue"),
            (checks.APP / "HostMigration.cs", "if (mapping?.Source != request.Choice) return null;", "", "ResolveAsync"),
            (checks.APP / "HostMigrationDialog.Queue.cs", "new MigrationQueuePlan(view.Source,",
             "new MigrationQueuePlan(view.SourceHash,", "EditQueueAsync"),
            (checks._HOST / "HostMigrationTransaction.cs", "request.Queue.Source != request.Choice || ", "", "Handle"),
            (checks._HOST / "HostMigrationQueue.cs", "origin.View.Choice, origin.Digest, inventory.Day, plan,",
             "origin.View.Choice, origin.Digest, inventory.Day,", "QueueProof"),
            (checks._HOST / "HostMigrationConversion.cs", "job.Queue.Plan.Source != origin.View.Choice", "false", "Prepare"),
            (checks.APP / "App.xaml.cs", "Session.Bind(id.Value);", "Session.Bind(Guid.NewGuid());", "ActivateAsync"),
        ):
            with self.subTest(file=path.name, removal=old):
                self.reject(check, path, old, new, error)

    def test_mapping_must_include_receipts_in_both_preview_and_staging(self):
        queue = checks._HOST / "HostMigrationQueue.cs"
        option = "includeReceipts: true"
        for replacement in ("includeReceipts: false", "includeReceipts: false /* includeReceipts: true */"):
            with self.subTest(replacement=replacement):
                self.reject(checks._check_migration_conflicts, queue, option, replacement, "ProjectQueue")
        self.reject(checks._check_migration_conflicts, queue, "input.ConversionDay, retireLegacyQueues: true",
                    "day, retireLegacyQueues: true", "ProjectQueue")
        self.reject(checks._check_migration_conflicts, checks._HOST / "HostMigrationConversion.cs",
                    "choices: projection.Decisions, startupMapping: true", "choices: projection.Decisions", "Prepare")
        retirement = checks.APP / "Services/LegacyQueueRetirement.cs"
        for original in ("choices, startupMapping);", "savedMap, startupMapping);"):
            with self.subTest(stage=original):
                self.reject(checks._check_staged_mapping, retirement, original,
                            original.replace("startupMapping", "false"), "Upgrade")
        self.reject(checks._check_staged_mapping, retirement, "|| startupMapping && map.Bytes != null", "", "Upgrade")
        self.reject(checks._check_staged_mapping, retirement, "if (startupMapping && preview.RuleDifferences)",
                    "if (!startupMapping && preview.RuleDifferences)", "Upgrade")

    def test_repeated_id_in_snapshot_cannot_guess_a_definition(self):
        check = checks._check_migration_receipts
        queue = checks._HOST / "HostMigrationQueue.cs"
        self.reject(check, queue, ".Concat(daily.Runs.Values.Select(r => r.Snapshot))", "", "CanMapQueue")
        self.reject(check, queue, "duplicates.Contains(id.Trim())", "false", "CanMapQueue")
        identity = checks.APP / "Services/LegacyQueueIdentity.cs"
        for old, new in (("if (includeReceipts)", "if (!includeReceipts)"),
                         ("schedules.Any(c => c.TaskIds.Any(id =>", "schedules.All(c => c.TaskIds.Any(id =>"),
                         ("byOldId[row.LegacyId].Count() != 1", "byOldId[row.LegacyId].Count() == 0"),
                         ("channel.TaskIds[i] = stable;", "channel.TaskIds[i] = row.LegacyId;")):
            with self.subTest(guard=old):
                self.reject(check, identity, old, new, "LegacyQueueIdentity.cs Apply")

    def test_day_claim_conflicts_and_existing_receipts_survive_readback(self):
        calendar = checks.APP / "Services/CalendarImport.cs"
        for old, new, error in (
            ('run.SlotId == "*" && run.ChannelId == "*"', 'run.SlotId == "*"', "ConvertLegacyRuns"),
            ('SlotId = "*",', 'SlotId = "one-slot",', "ConvertLegacyRuns"),
            ('ChannelId = "*",', 'ChannelId = "",', "ConvertLegacyRuns"),
            ("report.RunDiffs.Add(day);", "report.ExistingRuns++;", "ConvertLegacyRuns"),
            ("TaskNames = names,", "TaskNames = [],", "ConvertLegacyRuns"),
            ('Flag("派发历史冲突", report.RunDiffs);', '', "CalendarImport.cs Preview"),
            ("report.RunDiffs.Count > 0 ||", "", "CalendarImport.cs Preview"),
        ):
            with self.subTest(guard=old):
                self.reject(checks._check_migration_receipts, calendar, old, new, error)
        self.reject(checks._check_migration_conflicts, checks._HOST / "HostMigrationConversion.cs",
                    "Fingerprint(saved) == Fingerprint(r)", "saved.Token == r.Token", "Prepare")
        self.reject(checks._check_staged_mapping, checks.APP / "Services/LegacyQueueRetirement.cs",
                    "if (a.Runs.Any(run => !actualRuns.Contains(JsonSerializer.Serialize(run)))) return false;",
                    "", "Equivalent")

    def test_manual_repeat_keeps_token_checks_and_automatic_wildcard_occupancy(self):
        rules = checks.APP.parent / "Yomori.Core/Domain/Calendar/CalendarRunRules.cs"
        check = checks._check_stored_claims
        self.reject(check, checks.APP / "Services/CalendarStore.cs", ".ToArray(), allowHistoricalRepeat);",
                    ".ToArray(), true);", "TryClaimMany")
        for old, new, error in (
            ("tokens.Add(token(existing));", "", "PlanClaimsCore"),
            ("if (requestKeys.Contains(key(candidate)))", "if (requestKeys.Count > 1000)", "PlanClaimsCore"),
            ("history.Any(existing => overlaps(existing, candidate)) ||", "", "PlanClaimsCore"),
            ('const string Wildcard = "*";', 'const string Wildcard = "";', "legacy claim wildcard"),
            ("existingSlot == Wildcard || existingChannel == Wildcard ||", "", "ClaimsOverlap"),
        ):
            with self.subTest(guard=old):
                self.reject(check, rules, old, new, error)

    def test_pending_runs_block_selection_and_acceptance(self):
        for part, old, error in (("Discovery", ' or "uncertain");', "Inspect"),
                                 ("Queue", "origin.View.Pending != 0 ||", "ConfirmQueue"),
                                 ("Transaction", " || verified.View.Pending != 0", "Accept"),
                                 ("Conversion", " || check.View.Pending != 0", "Prepare")):
            with self.subTest(stage=part):
                self.reject(checks._check_migration_conflicts, checks._HOST / f"HostMigration{part}.cs", old,
                            ');' if part == "Discovery" else "", error)

    def test_tray_cannot_retarget_a_stop(self):
        self.reject(checks._check_tray_stop, checks._HOST / "HostState.Tray.cs", "TrayStateLocked().Target != expected ||",
                    "", "TryStopFromTray")
        self.reject(checks._check_tray_stop, checks._HOST / "HostState.Tray.cs", "_owner.Stop(expected.Batch, null)",
                    "_owner.Stop(_owner.ActiveBatch, null)", "TryStopFromTray")

    def test_tray_requires_foreground_epoch_and_no_draft_save(self):
        self.reject(checks._check_tray_review, checks._HOST / "HostState.TrayStart.cs",
                    "Position != position ||", "", "ReadTrayStartReview")
        self.reject(checks._check_tray_review, checks.VIEWS / "MainWindow.TrayStart.cs",
                    "MstscaxCaptureView.IsForeground(this) &&", "", "TrayReviewCurrent")
        self.reject(checks._check_tray_review, checks.VIEWS / "MainWindow.CalendarHeader.cs",
                    "reviewCurrent != null || !await GuardScriptSettingsSaveAsync(draft)",
                    "!await GuardScriptSettingsSaveAsync(draft)", "StartTodayFromHeaderAsync")
        self.reject(checks._check_tray_review, checks.APP / "App.xaml.cs", "await window.ReviewTodayFromTrayAsync(reviewEpoch, ct);",
                    "VM.Start(); await window.ReviewTodayFromTrayAsync(reviewEpoch, ct);", "tray activation only requests review")

    def test_drive_selection_cannot_authorize_or_reuse_stale_target(self):
        header = checks.VIEWS / "MainWindow.SkydiveHeader.cs"
        self.reject(checks._check_drive_header, header, "VM.SkyBasis != basis ||", "", "InitializeDriveHeader")
        self.reject(checks._check_drive_header, header, "DriveTargetFlyout.Hide();", "DriveTargetFlyout.Hide(); _ = VM.StartSkyAsync(id);",
                    "choosing a target cannot grant control")
        self.reject(checks._check_drive_header, checks.VIEWS / "RdpSurfaceCell.Toolbar.cs",
                    "version == _menuVersion && key == VM.Identity(channel)) await action();",
                    "version == _menuVersion) await action();", "OnToolbarMenuOpening")

    def test_console_requires_matching_target_and_keeps_changed_text(self):
        self.reject(checks._check_live_console, checks._MODELS / "HostPageModels.SkyLive.cs",
                    "if (!WorkspaceLiveApproval.MatchesScope(desktop, view))", "if (desktop)", "SkyLiveAsync")
        self.reject(checks._check_live_console, checks.VIEWS / "WorkspaceSkyConsole.Session.cs",
                    '_submitted == _revision && !Composing', '!Composing', "Receipt")
        self.reject(checks._check_live_console, checks.VIEWS / "WorkspaceSkyConsole.cs",
                    "input.TextCompositionEnded += EndComposition;", "", "Bind")
        self.reject(checks._check_live_console, checks._MODELS / "HostPageModels.SkyLive.cs",
                    "new(external ? null : device?.Id)", "new(device?.Id)", "SkyLiveAsync")

    def test_viewer_does_not_survive_unload_or_follow_a_replacement(self):
        viewer = checks._MODELS / "HostPageModels.SkyViewer.cs"
        for removed in ("overlay.Unloaded += Detached;", "overlay.Unloaded -= Detached;", "window.Closed += Closed;",
                        "if (ReferenceEquals(_skyRun, stop)) ", "&& owner.Overlay == overlay", "tile.Epoch == basis.Epoch && ",
                        "sequence.ResumeRequested = false;", "if (!sequence.ResumeRequested) break;"):
            with self.subTest(removed=removed):
                self.reject(checks._check_live_console, viewer, removed, "", "SkyViewAsync")
        self.reject(checks._check_live_console, viewer, "RoutedEventArgs args) => StopIfCurrent();",
                    "RoutedEventArgs args) => _skyRun?.Cancel();", "SkyViewAsync")
        self.reject(checks._check_live_console, viewer, "if (!ReferenceEquals(_skyRun, stop)) return;\n            if (args.WindowActivationState",
                    "if (args.WindowActivationState", "SkyViewAsync")

    def test_pause_is_a_current_local_gesture_and_discards_audio_and_text(self):
        check = checks._check_pause_controls
        console = checks.VIEWS / "WorkspaceSkyConsole.cs"
        session = checks.VIEWS / "WorkspaceSkyConsole.Session.cs"
        voice = checks.APP / "Services/SkydiveVoice.cs"
        self.reject(check, console, "session.Pause();", "session.Stop(); // session.Pause();", "Bind")
        self.reject(check, console, "_detach?.Invoke();", "", "Unbind")
        self.reject(check, session, "WaitingAfterRelease: false", "WaitingAfterRelease: true", "CanPause")
        self.reject(check, session, "if (!Check() || !CanPause)", "if (!CanPause)", "Pause")
        self.reject(check, session, "_control.Pause();", "_stop();", "Pause")
        self.reject(check, session, 'Draft = "";\n        Composing = false;', 'Draft = "";', "Dispose")
        self.reject(check, voice, "_connection?.Cancel();", "", "Pause")
        self.reject(check, voice, "_sending = null;\n        Voice.Disconnect();", "_sending = null;", "pause Disconnect")
        self.reject(check, voice, 'if (item.HasValue) InstructionStatus?.Invoke(item.Value.Id, "discarded");', "", "DiscardQueued")
        self.reject(check, voice, "_enabled = _suspended = false;", "_suspended = false;", "Mute")

    def test_continue_rejects_stale_buttons_stalled_video_and_cancelled_waits(self):
        check = checks._check_local_resume
        wait = checks.VIEWS / "WorkspaceSkyConsole.Pause.cs"
        for removed in ("_root.Child == resume && ", "!wait.IsCancellationRequested && ", "resume.Click -= Continue;",
                        "if (!gate.Resume(Environment.TickCount64)) return;", "if (_root.Child == resume) Unbind();"):
            with self.subTest(removed=removed):
                self.reject(check, wait, removed, "", "WaitForResumeAsync")
        # Refresh and Continue have separate guards. Removing either must fail independently.
        owner = "if (_root.Child != resume) return;\n            "
        valid = "if (!Bound()) { wait.Cancel(); return; }\n            "
        for following in ("resume.IsEnabled = gate.CanResume", "if (!gate.Resume"):
            for remaining in (owner, valid):
                with self.subTest(following=following, remaining=remaining):
                    self.reject(check, wait, owner + valid + following, remaining + following, "WaitForResumeAsync")
        self.reject(check, wait, "return requested && Bound();", "return requested;", "WaitForResumeAsync")
        self.reject(check, wait, "timer.Start();", "control.Resume(); timer.Start();", "one local resume gesture")
        session = checks.VIEWS / "WorkspaceSkyConsole.Session.cs"
        self.reject(check, session, "next > _frames", "next >= _frames", "CanResume")
        self.reject(check, session, "now - previous is < 0 or >= 1500 || ", "", "CanResume")
        self.reject(check, session, "if (!CanResume(now)) return false;", "", "Resume")
        self.reject(check, checks.APP / "Services/SkydiveVoice.cs", "TimeSpan.FromSeconds(15), token", "token", "WaitForResumeAsync")

    def test_pause_is_not_stop_and_failed_revoke_cannot_continue(self):
        live = checks._MODELS / "HostPageModels.SkyLive.cs"
        check = checks._check_segment_retirement
        for removed in ("&& ct.IsCancellationRequested && Valid()", "segment.Cancel();", "await revoke;", "!revoked || ",
                        "executor?.Unconfirmed == true || ", " || executor?.AwaitingReleasedFrame == true",
                        "if (ack != null) await ack;", "if (heartbeat != null) await heartbeat;", "if (control?.Paused == true || !Current()) return;"):
            with self.subTest(removed=removed):
                self.reject(check, live, removed, "", "SkyLiveAsync")
        self.reject(check, live, "control.Attach(segment);", "control.Attach(stop);", "SkyLiveAsync")
        self.reject(check, live, 'Status("未确认后台停止，请检查连接。");', 'revoked = true;', "no alternate continuation")
        self.reject(check, live, 'Status("等待继续已超时，旧委派已撤回。请重新申请。");', 'sequence.ResumeRequested = true;',
                    "no alternate continuation")
        tile = checks.VIEWS / "WorkspaceTile.cs"
        self.reject(check, tile, "Binding = originalBinding", "Binding = LiveBinding", "RevokeLiveAsync")
        self.reject(check, tile, 'throw new InvalidOperationException("停止请求未获确认。");', "return;", "RevokeLiveAsync")

    def test_segment_cancellation_reaches_the_peer_without_rearming_mic_or_text(self):
        check = checks._check_segment_media
        media = checks.APP / "Services/SkydiveLive.cs"
        voice = checks.APP / "Services/SkydiveVoice.cs"
        self.reject(check, media, "using var kill = deadline.Token.Register(job.Dispose);", "", "RunAsync")
        self.reject(check, media, "if (releaseOwner != null) await releaseOwner;", "", "RunAsync")
        self.reject(check, media, "drive.Control.Ready();", "drive.Control.Attach(deadline); drive.Control.Ready();", "cancellation owner")
        self.reject(check, voice, "_initialConsidered || ", "", "BeginInitial")
        self.reject(check, voice, "_audibleSince = long.MaxValue; _ready = true;", "_ready = true; _enabled = true;", "SetReady")

    def test_unconfirmed_input_and_missing_post_release_frame_remain_latched(self):
        check = checks._check_live_release
        control = checks.APP / "Services/WorkspaceLiveControl.cs"
        self.reject(check, control, "_pending = true;", "", "DispatchAsync")
        self.reject(check, control, "if (!reply.Released)", "if (reply.Released)", "DispatchAsync")
        self.reject(check, control, "reply.FrameTicks <= reply.ReleaseTicks", "reply.FrameTicks < reply.ReleaseTicks", "DispatchAsync")
        self.reject(check, control, "_publication?.TrySetCanceled();", "_publication?.TrySetCanceled(); _publication = null;",
                    "closing a peer")
        self.reject(check, control, "next.Sequence <= _releaseTicks || ", "", "Sent")
        self.reject(check, checks._HOST / "HostState.LiveControl.cs", "if (uncertain) Block();", "", "ControlLiveAsync")

    def test_resume_does_not_replay_a_template_or_authorization(self):
        live = checks._MODELS / "HostPageModels.SkyLive.cs"
        check = checks._check_live_console
        self.reject(check, live, "profiles = external || continuing ? null", "profiles = external ? null", "SkyLiveAsync")
        for removed in ("!continuing && ", "account != sequence.Account || ", " || desktop != sequence.Desktop",
                        "!sequence.Reviews.Add(review.Value) || ", "await client.RequireAccountAsync(account, ct);",
                        "sequence.Program = view.Program;", " && canControl", "mode = selected.Value;"):
            with self.subTest(removed=removed):
                self.reject(check, live, removed, "", "SkyLiveAsync")
        self.reject(check, live, "mode = WorkspaceLiveMode.Observe;", "mode = WorkspaceLiveMode.Absolute;", "SkyLiveAsync")
        self.reject(check, live, "control.Attach(segment);", "local ??= candidates.FirstOrDefault(); control.Attach(segment);",
                    "unexpected assignment to local")
        self.reject(check, live, "var pipe = await tile.OpenLiveAsync", "mode = WorkspaceLiveMode.Relative; var pipe = await tile.OpenLiveAsync",
                    "unexpected assignment to mode")
        self.reject(check, live, "await confirm(dialog) == ContentDialogResult.Primary && ", "", "ApproveLiveControlAsync")
        self.reject(check, live, "control.Attach(segment);", "control.Attach(segment); control.ToggleMic(Environment.TickCount64);",
                    "no implicit microphone")

    def test_delegation_needs_new_requests_and_matching_preview(self):
        live = checks._MODELS / "HostPageModels.SkyLive.cs"
        for removed in ("!sequence.Operations.Add(original.Operation) || ", " || !sequence.Requests.Add(original.Request)",
                        "original.Request == Guid.Empty ||"):
            with self.subTest(removed=removed):
                self.reject(checks._check_live_console, live, removed, "", "SkyLiveAsync")
        self.reject(checks._check_live_console, live, "if (next != original)", "if (next == null)", "SkyLiveAsync")
        self.reject(checks._check_live_console, live, "var started = Environment.TickCount64;",
                    "sequence.Requests.Clear(); var started = Environment.TickCount64;", "retain used review")
        for removed in ("!sequence.Requests.Add(next.Request) || ", "next.Operation != original.Operation || ",
                        "next.Strategy != original.Strategy || ", " && outstanding == request"):
            with self.subTest(removed=removed):
                self.reject(checks._check_segment_retirement, live, removed, "", "SkyLiveAsync")

    def test_host_cannot_transfer_review_or_omit_live_stop(self):
        check = checks._check_live_review
        host = checks._HOST
        self.reject(check, host / "HostState.cs", 'else EndSkyReview(review.Approved ? "handed_off" : "declined");', "", "DispatchAsync")
        self.reject(check, host / "HostState.Sky.cs", "EndLiveReview(active, phase);", "", "EndSkyReview")
        self.reject(check, host / "HostState.Sky.cs", "!agent.SeparateSession || agent.InspectionGeneration(session.Target) != generation",
                    "!agent.SeparateSession", "InspectSkyAsync")
        self.reject(check, host / "HostState.LiveControl.cs", "_delegation.ActiveOperation, active.Code,",
                    "_delegation.ActiveOperation, Guid.Empty,", "EndLiveReview")
        for removed in ("_liveStop?.Cancel();", "StopVideoPipe();"):
            with self.subTest(removed=removed):
                self.reject(check, host / "HostState.LiveControl.cs", removed, "", "EndLiveReview")
        video = host / "HostState.VideoPipe.cs"
        self.reject(check, video, "_videoDrain.IsCompletedSuccessfully", "_videoDrain.IsCompleted", "VideoAvailable")
        self.reject(check, video, "!_delegation.Approve(op, review.Code, mode)", "!MayDelegate", "OpenLocalLiveAsync")

    def test_terminal_delegation_rejects_external_resume_and_instruct(self):
        check = checks._check_delegation_retirement
        host = checks._HOST
        delegation = host / "WorkspaceDelegation.cs"
        for action in ('"resume"', '"instruct"'):
            with self.subTest(action=action):
                self.reject(check, delegation, 'if (run.Terminal) return request.Action is ',
                            f'if (run.Terminal) return request.Action is {action} or ', "Execute")
        self.reject(check, delegation, "run.Resume(local: false)", "run.Resume(local: true)", "Execute")
        self.reject(check, delegation, "run.Finish(phase, now);", "", "End")
        self.reject(check, host / "WorkspaceDelegation.Local.cs", " && run.Target?.Binding == binding", "", "Bound")
        run = host / "WorkspaceDelegation.Run.cs"
        self.reject(check, run, "Terminal = true;", "", "Run.Finish")
        self.reject(check, run, " || _localPause && !local", "", "Run.Resume")
        self.reject(check, run, "request.Key == StartRequest ||", "", "Run.Queue")
        self.reject(check, host / "HostState.Delegation.cs", " || !_delegation.Running(live.Code)", "", "LocalInstruction")


if __name__ == "__main__":
    unittest.main()
