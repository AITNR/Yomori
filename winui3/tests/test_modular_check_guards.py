"""Exercise the offline C# guards with in-memory changes to the real fixtures."""

from pathlib import Path
import unittest
from unittest.mock import patch

if __package__:
    from . import test_extension_manifest as manifest, test_modular_extension_lifecycle as lifecycle
    from . import test_modular_calendar_lifecycle as calendar
    from . import test_modular_run as run
else:
    import test_extension_manifest as manifest
    import test_modular_extension_lifecycle as lifecycle
    import test_modular_calendar_lifecycle as calendar
    import test_modular_run as run


RUN = run.RunCoordinatorChecks().test_runner_links_the_production_sources_once_and_exercises_both_paths
LINK = manifest.ExtensionBoundaryTests().test_logchecks_links_each_source_once
RECOVER = manifest.ExtensionBoundaryTests().test_updates_exercises_in_place_recovery_and_isolation
VALIDATE = lifecycle.ExtensionLifecycleTests().test_disk_manifest_keeps_only_supported_metadata_capabilities
PROGRAMS = ((run.RUNNER / "Program.cs", RUN, "RunCoordinatorChecks.Run();"),
            (manifest.CHECKS / "Program.cs", LINK, "ExtensionManifestChecks.CheckUpdates"))


class OfflineGuardTests(unittest.TestCase):
    def replace(self, path, check, old, new, *, valid=False):
        read = Path.read_text
        original = read(path, encoding="utf-8-sig")
        self.assertEqual(original.count(old), 1, old)
        changed = original.replace(old, new)
        self.assertNotEqual(original, changed)

        def read_changed(file, *args, **kwargs):
            return changed if file == path else read(file, *args, **kwargs)

        with patch.object(Path, "read_text", read_changed):
            if valid:
                check()
            else:
                with self.assertRaises(AssertionError):
                    check()

    def test_default_runs_only_skip_for_special_arguments(self):
        for path, check, _ in PROGRAMS:
            for condition, valid in (
                    ("args.Length == 0", False), ("args is []", False),
                    ("args.Length > 0 && false ? false : true", False),
                    ('args is ["--extra"]', True), ('args.Length > 0 && args[0] == "--extra"', True),
                    ('args.Length > 0 && (args[0] == "--a" || args[0] == "--b")', True)):
                with self.subTest(program=path.parent.name, condition=condition):
                    self.replace(path, check, "var tests = new",
                                 f"if ({condition}) return 0;\nvar tests = new", valid=valid)

    def test_default_propagates_failures_and_uses_active_registration(self):
        for path, check, callback in PROGRAMS:
            with self.subTest(program=path.parent.name, change="ignore-result"):
                self.replace(path, check, "return 1;\n}\n\nreturn 0;", "return 0;\n}\n\nreturn 0;")
            code = path.read_text(encoding="utf-8-sig")
            start = code.rindex('\n    ("', 0, code.index(callback)) + 1
            end = code.index("\n", code.index("),", code.index(callback)))
            entry = code[start:end]
            for flag in ("false", "true"):
                with self.subTest(program=path.parent.name, flag=flag):
                    self.replace(path, check, entry, f"#if {flag}\n{entry}\n#endif", valid=flag == "true")

    def test_runner_scenarios_and_replay_have_effective_checks(self):
        path = run.RUNNER / "RunCoordinatorChecks.cs"
        code = path.read_text(encoding="utf-8-sig")
        start = code.index("        var coordinator = new RunCoordinator();")
        body = code[start:code.index("\n    }", start)]
        with self.subTest(change="empty-case-smoke"):
            self.replace(path, RUN, body, '        Check(true, "smoke");')
        with self.subTest(change="unused-scenario"):
            self.replace(path, RUN, body, "        Action unused = () => {\n" + body + "\n        };")
        with self.subTest(change="ignore-replay-comparison"):
            self.replace(path, RUN, "baseline == observed &&", "baseline == observed || true ||")

    def coordinator_check(self, old, new, check, *, valid=False):
        core = (run.CORE / "RunHostStateMachine.cs").read_text(encoding="utf-8-sig")
        facade = (run.APP / "Services/RunCoordinator.cs").read_text(encoding="utf-8-sig")
        self.assertEqual(core.count(old) + facade.count(old), 1, old)
        coordinator = core.replace(old, new)
        _, adapter = facade.replace(old, new).split("internal sealed class RunCoordinatorObserver", 1)
        if not hasattr(run.RunCoordinatorChecks, "coordinator"):
            run.RunCoordinatorChecks.setUpClass()
        with patch.object(run.RunCoordinatorChecks, "coordinator", coordinator), \
             patch.object(run.RunCoordinatorChecks, "adapter", adapter):
            if valid:
                check()
            else:
                with self.assertRaises(AssertionError):
                    check()

    def test_coordinator_retirement_and_rejection_guards_are_effective(self):
        index = run.RunCoordinatorChecks().test_one_identity_index_and_bounded_observations
        guard = run.RunCoordinatorChecks().test_observation_failures_are_guarded_including_construction
        with self.subTest(change="allow-evicted-reregistration"):
            self.coordinator_check(
                "if (_settledSessions.Contains(command.SessionId) || Sessions.ContainsKey(command.SessionId)) return;",
                "if (Sessions.ContainsKey(command.SessionId)) return;", index)
        with self.subTest(change="forget-settled-session"):
            self.coordinator_check("_settledSessions.Add(result.SessionId);", "", index)
        with self.subTest(change="drop-fact-rejection-diagnostic"):
            self.coordinator_check(
                'if (!Coordinator.SubmitFact(sessionId, new RunFact(previous, input, decision)))\n'
                '                Reject("run.coordinator-fact-rejected", sessionId);',
                "Coordinator.SubmitFact(sessionId, new RunFact(previous, input, decision));", guard)
        with self.subTest(change="drop-first-result-diagnostic"):
            self.coordinator_check(
                "if (!Coordinator.Complete(session.InstanceId, outcome) &&\n"
                "                Coordinator.GetSession(batch.Id, session.InstanceId)?.Outcome is null)\n"
                '                Reject("run.coordinator-complete-rejected", batch.Id);',
                "Coordinator.Complete(session.InstanceId, outcome);", guard)
        with self.subTest(change="drop-rejection-count"):
            self.coordinator_check(
                "Interlocked.Increment(ref _failureCount);\n"
                "        FailureLog.Write(operation, correlation: correlation, code: 1, "
                "level: FailureLog.Level.Warning,",
                "FailureLog.Write(operation, correlation: correlation, code: 1, "
                "level: FailureLog.Level.Warning,", guard)
        with self.subTest(control="diagnostic-intact"):
            self.coordinator_check(
                'Reject("run.coordinator-fact-rejected", sessionId);',
                'Reject("run.coordinator-fact-rejected", sessionId);', guard, valid=True)

    def test_cross_id_recovery_needs_live_calls_and_assertions(self):
        path = manifest.FIXTURE
        success = 'ExpectSuccess(reader.Check(otherId, [folder], null), otherId, "另一别名", "另一状态");'
        template = 'var unused = """' + success + '""";'
        self.replace(path, RECOVER, success, template + "\n        " + success, valid=True)
        for replacement in ("", "// " + success, template,
                            "void Unused() { " + success + " }"):
            with self.subTest(replacement=replacement):
                self.replace(path, RECOVER, success, replacement)
        with self.subTest(change="no-id-check"):
            self.replace(path, RECOVER, "snapshot.Manifest.Id == id", "true")
        with self.subTest(change="fixture-local-not-run"):
            code = path.read_text(encoding="utf-8-sig")
            start = code.index("        File.WriteAllText(manifestPath, manifest);")
            body = code[start:code.index("\n    }", start)]
            self.replace(path, RECOVER, body, "        void Unused() {\n" + body + "\n        }")

    def test_validator_require_is_not_empty(self):
        path = lifecycle.MODULE / "ExtensionManifestValidator.cs"

        def validate():
            # This module caches its production sources at import time.
            with patch.object(lifecycle, "VALIDATOR", lifecycle.read_csharp(path)):
                VALIDATE()

        self.replace(path, validate, "if (!condition) throw new InvalidDataException(reason);", "")

    def calendar_check(self, attribute, method_name, old, new):
        path = {
            "store": calendar.cs.APP / "Services" / "CalendarStore.cs",
            "run_rules": Path(calendar.__file__).resolve().parents[1] / "src/Yomori.Core/Domain/Calendar/CalendarRunRules.cs",
            "bindings": calendar.cs.APP / "Services" / "CalendarDispatchBindings.cs",
            "clock": calendar.cs.APP / "ViewModels" / "MainViewModel.CalendarClock.cs",
            "dispatch": calendar.cs.APP / "ViewModels" / "MainViewModel.CalendarDispatch.cs",
            "preparation": calendar.cs.APP / "Services" / "CalendarChannelPreparation.cs",
            "connect": calendar.cs.APP / "ViewModels" / "MainViewModel.CalendarAutoConnect.cs",
            "daily": calendar.cs.APP / "ViewModels" / "MainViewModel.DailyOrchestration.cs",
            "host": calendar.cs.APP / "ViewModels" / "MainViewModel.cs",
        }[attribute]
        original = path.read_text(encoding="utf-8-sig")
        self.assertEqual(original.count(old), 1, old)
        changed = original.replace(old, new)
        self.assertNotEqual(original, changed)
        if not hasattr(calendar.CalendarLifecycleTests, attribute):
            calendar.CalendarLifecycleTests.setUpClass()

        def check():
            getattr(calendar.CalendarLifecycleTests(), method_name)()

        with patch.object(calendar.CalendarLifecycleTests, attribute, changed):
            with self.assertRaises(AssertionError):
                check()

    def test_calendar_store_mutations_are_detected(self):
        with self.subTest(change="duplicate-token-in-request"):
            self.calendar_check(
                "run_rules", "test_store_first_binding_noop_and_duplicate_token_contracts",
                "reserveAttemptedTokens: true,", "reserveAttemptedTokens: false,")
        with self.subTest(change="foreign-batch-overwrite"):
            self.calendar_check(
                "run_rules", "test_store_first_binding_noop_and_duplicate_token_contracts",
                "if (!string.Equals(current.BatchId, incomingBatch, StringComparison.Ordinal))", "if (false)")
        with self.subTest(change="noop-write"):
            self.calendar_check(
                "store", "test_store_first_binding_noop_and_duplicate_token_contracts",
                "        if (!decision.ShouldWrite) return true;\n        run.BatchId = decision.State.BatchId;",
                "        run.BatchId = decision.State.BatchId;")
        with self.subTest(change="unlocked-claim-read"):
            self.calendar_check(
                "store", "test_store_first_binding_noop_and_duplicate_token_contracts",
                "        using var held = AcquireLock();\n        var data = Read();\n        if (data.Revision != expectedRevision)",
                "        var data = Read();\n        if (data.Revision != expectedRevision)")

    def test_calendar_generation_and_session_binding_mutations_are_detected(self):
        with self.subTest(change="keep-stale-preflight-token"):
            self.calendar_check(
                "clock", "test_stale_generation_cancels_preflight_and_releases_the_start_gate",
                "        try { previous.Cancel(); }\n        catch (ObjectDisposedException error)",
                "        try { _ = previous; }\n        catch (ObjectDisposedException error)")
        with self.subTest(change="automatic-only-generation-token"):
            self.calendar_check(
                "dispatch", "test_stale_generation_cancels_preflight_and_releases_the_start_gate",
                "        var generationToken = cancellationToken.CanBeCanceled\n"
                "            ? cancellationToken\n"
                "            : CalendarPreflightToken();",
                "        var generationToken = automatic && !cancellationToken.CanBeCanceled\n"
                "            ? CalendarPreflightToken()\n"
                "            : cancellationToken;")
        with self.subTest(change="drop-generation-check"):
            self.calendar_check(
                "dispatch", "test_stale_generation_cancels_preflight_and_releases_the_start_gate",
                "        generation == Interlocked.Read(ref _calendarGeneration) &&\n"
                "        !cancellationToken.IsCancellationRequested &&",
                "        !cancellationToken.IsCancellationRequested &&")
        with self.subTest(change="drop-after-agent-preflight-check"):
            self.calendar_check(
                "preparation", "test_stale_generation_cancels_preflight_and_releases_the_start_gate",
                "        ensureCurrent();\n"
                "        if (!result.Ready)",
                "        if (!result.Ready)")
        with self.subTest(change="ignore-session-binding"):
            self.calendar_check(
                "connect", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                '        if (!context.MatchesSession(session.InstanceId)) return "会话归属已变化";\n',
                "")
        with self.subTest(change="drop-lazy-session-token-binding"):
            self.calendar_check(
                "connect", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        if (context.BatchId.Length > 0 && context.SessionId.Length == 0 &&\n"
                "            !BindCalendarSession(session, context, context.BatchId))\n"
                '            return "日历会话归属已变化";\n',
                "")
        with self.subTest(change="drop-launch-registry-check"):
            self.calendar_check(
                "connect", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        if (context.BatchId.Length > 0 && context.SessionId.Length > 0 &&\n"
                "            !CalendarSessionOwnedBy(session, context, context.BatchId))\n"
                '            return "日历会话归属已变化";\n',
                "")
        with self.subTest(change="drop-connect-registration"):
            self.calendar_check(
                "connect", "test_one_connection_context_binds_one_batch_and_one_command",
                "        if (!BindCalendarSession(session, context, context.BatchId))\n"
                '            return "日历会话绑定失败，未继续连接";\n',
                "")
        with self.subTest(change="drop-unsent-batch-check"):
            self.calendar_check(
                "connect", "test_one_connection_context_binds_one_batch_and_one_command",
                "        if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)\n"
                "        {",
                "        if (false)\n        {")
        with self.subTest(change="drop-unsent-session-registry-check"):
            self.calendar_check(
                "connect", "test_one_connection_context_binds_one_batch_and_one_command",
                "        if (!BindCalendarSession(session, context, context.BatchId))\n"
                "        {\n"
                "            FailureLog.Write(\"calendar.connect-stale-session\", correlation: commandId,\n"
                "                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);\n"
                "            return;\n"
                "        }\n"
                "        if (!context.TryBindCommand(commandId) ||",
                "        if (!context.TryBindCommand(commandId) ||")
        with self.subTest(change="drop-session-token-registry"):
            self.calendar_check(
                "dispatch", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        if (!_calendarBindings.TryBind(session, binding))\n        {\n"
                "            FailureLog.Write(\"calendar.token-binding-conflict\", correlation: token,",
                "        if (false)\n        {\n"
                "            FailureLog.Write(\"calendar.token-binding-conflict\", correlation: token,")
        with self.subTest(change="drop-session-binding-batch-check"):
            self.calendar_check(
                "dispatch", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        if (normalizedBatch.Length == 0 ||\n"
                "            (context.BatchId.Length > 0 &&\n"
                "             !string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal)))\n"
                "            return false;",
                "        if (normalizedBatch.Length == 0) return false;")
        with self.subTest(change="drop-session-token-ownership-check"):
            self.calendar_check(
                "dispatch", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        return string.Equals(binding.Token, context.Token, StringComparison.Ordinal) &&",
                "        return true &&")

    def test_calendar_dispatch_boundaries_reject_each_reverse_variant(self):
        with self.subTest(change="online-only-auto-connects"):
            self.calendar_check(
                "host", "test_only_calendar_connect_policy_may_start_automatic_connection",
                "            Func<Task<string?>> connect = policy == ChannelLaunchPolicy.CalendarConnect\n"
                "                ? () => BeginCalendarConnectionAsync(session, calendar, commandId)\n"
                "                : () => Task.FromResult<string?>(\"跳过：会话代理已离线\");",
                "            Func<Task<string?>> connect = "
                "() => BeginCalendarConnectionAsync(session, calendar, commandId);")
        with self.subTest(change="non-calendar-connect-skips-context-binding"):
            self.calendar_check(
                "host", "test_all_calendar_contexts_bind_and_verify_before_dispatch",
                "                        if (contexts is not null) "
                "contexts.TryGetValue(entry.Channel.Id, out calendar);",
                "                        if (contexts is not null && "
                "policy == ChannelLaunchPolicy.CalendarConnect) "
                "contexts.TryGetValue(entry.Channel.Id, out calendar);")
        with self.subTest(change="write-without-try-bind-command"):
            self.calendar_check(
                "host", "test_calendar_command_bind_precedes_any_write_and_fails_closed",
                "            if (dispatchIssue is null && calendar is not null && "
                "!calendar.TryBindCommand(commandId))\n"
                "                dispatchIssue = \"日历指令归属已变化\";",
                "            if (dispatchIssue is null && calendar is not null && false)\n"
                "                dispatchIssue = \"日历指令归属已变化\";")
        with self.subTest(change="stale-calendar-resets-new-session"):
            self.calendar_check(
                "host", "test_post_send_ack_and_calendar_updates_require_ownership",
                "                if (calendar is not null &&\n"
                "                    (!CalendarSessionOwnedBy(session, calendar, _runBatch.Id) ||\n"
                "                     !string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)))\n"
                "                {\n"
                "                    FailureLog.Write(\"dispatch.calendar-stale-owner\", correlation: commandId,\n"
                "                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);\n"
                "                    return;\n"
                "                }\n",
                "")
        with self.subTest(change="rejected-ack-skips-ownership"):
            self.calendar_check(
                "host", "test_post_send_ack_and_calendar_updates_require_ownership",
                "                    if (calendar is not null &&\n"
                "                        _runBatch.IsPending(session) &&\n"
                "                        CalendarSessionOwnedBy(session, calendar, _runBatch.Id) &&\n"
                "                        string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal))\n"
                "                    {\n"
                "                        calendar.Rejected = true;\n"
                "                        calendar.MayHaveSent = false;\n"
                "                    }",
                "                    if (calendar is not null)\n"
                "                    {\n"
                "                        calendar.Rejected = true;\n"
                "                        calendar.MayHaveSent = false;\n"
                "                    }")
        with self.subTest(change="daily-scope-bind-failure-still-dispatches"):
            self.calendar_check(
                "daily", "test_daily_scope_and_complete_start_bind_failures_are_not_dispatched",
                "                if (!BindCalendarSession(session, context, _runBatch.Id))\n"
                "                {\n"
                "                    FailureLog.Write(\"calendar.session-binding-rejected\", "
                "correlation: _runBatch.Id,\n"
                "                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);\n"
                "                    FinishScopeStartup(session, \"日历会话归属已变化\", "
                "_runBatch.Id, commandId: null);\n"
                "                    continue;\n"
                "                }\n"
                "                remote.Add(entry);",
                "                BindCalendarSession(session, context, _runBatch.Id);\n"
                "                remote.Add(entry);")
        with self.subTest(change="complete-start-swallows-bind-failure"):
            self.calendar_check(
                "dispatch", "test_daily_scope_and_complete_start_bind_failures_are_not_dispatched",
                "                handedOff = BindCalendarSession(attachedSession, bindingBatchId, run.Token, "
                "day, activeSlot.Id,\n"
                "                    expectedRevision, executionScope, recordAttempt: true);",
                "                _ = BindCalendarSession(attachedSession, bindingBatchId, run.Token, "
                "day, activeSlot.Id,\n"
                "                    expectedRevision, executionScope, recordAttempt: true);")
        with self.subTest(change="late-token-rebinds-another-batch"):
            self.calendar_check(
                "dispatch", "test_late_token_cannot_rebind_another_batch",
                "        return string.Equals(binding.Token, context.Token, StringComparison.Ordinal) &&",
                "        return true &&")
        with self.subTest(change="complete-start-swaps-started-and-failed"):
            self.calendar_check(
                "dispatch", "test_daily_scope_and_complete_start_bind_failures_are_not_dispatched",
                "            if (handedOff && noted)\n"
                "            {\n"
                "                started.Add(plan);",
                "            if (!handedOff || !noted)\n"
                "            {\n"
                "                started.Add(plan);")
        with self.subTest(change="complete-start-uses-prebind-attached-for-text"):
            self.calendar_check(
                "dispatch", "test_daily_scope_and_complete_start_bind_failures_are_not_dispatched",
                "            if (handedOff && noted)\n"
                "            {\n"
                "                started.Add(plan);",
                "            if (attached.ContainsKey(plan))\n"
                "            {\n"
                "                started.Add(plan);")
        with self.subTest(change="late-dispatched-overwrites-first-dispatch-failure"):
            self.calendar_check(
                "dispatch", "test_handoff_excludes_prior_session_and_marks_unattached_claims_failed",
                "                noted = CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,\n"
                "                    handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,\n"
                "                    preserveDispatchFailure: true);",
                "                noted = CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,\n"
                "                    handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,\n"
                "                    preserveDispatchFailure: policy == ChannelLaunchPolicy.CalendarConnect);")
        with self.subTest(change="delete-legacy-daily-orchestration-guard"):
            self.calendar_check(
                "dispatch", "test_automatic_start_keeps_legacy_daily_orchestration_duplicate_guard",
                "        if (automatic)\n"
                "        {\n"
                "            DailyPlanDocument legacy;\n"
                "            try\n"
                "            {\n"
                "                legacy = DailyPlans.Read();\n"
                "            }\n"
                "            catch (Exception error)\n"
                "            {\n"
                "                FailureLog.Write(\"calendar.legacy-check\", error);\n"
                "                return \"未启动：旧版每日编排记录（daily_orchestration.json）损坏或无法读取，"
                "无法确认今天是否已派发。请修复旧文件后重试。\";\n"
                "            }\n"
                "            if (legacy.Runs is not null && legacy.Runs.ContainsKey(DailyCalendar.Key(day)))\n"
                "                return \"未启动：今天已有旧版每日编排派发记录，禁止新旧日历重复启动。"
                "请先到「旧版任务」核对当天内容。\";\n"
                "        }\n",
                "")
        with self.subTest(change="online-only-normal-branch-auto-connects"):
            self.calendar_check(
                "host", "test_non_normal_policy_never_enters_normal_auto_connect",
                "            if (policy != ChannelLaunchPolicy.Normal)\n"
                "            {\n"
                "                await FinishStartupOnUiAsync(session, \"跳过：会话代理已离线\", "
                "commandId, commandId: commandId);\n"
                "                return;\n"
                "            }",
                "            if (false)\n"
                "            {\n"
                "                await FinishStartupOnUiAsync(session, \"跳过：会话代理已离线\", "
                "commandId, commandId: commandId);\n"
                "                return;\n"
                "            }")
        with self.subTest(change="non-normal-policy-falls-into-normal-connect"):
            self.calendar_check(
                "host", "test_non_normal_policy_never_enters_normal_auto_connect",
                "            if (policy != ChannelLaunchPolicy.Normal)\n"
                "            {\n"
                "                await FinishStartupOnUiAsync(session, \"跳过：会话代理已离线\", "
                "commandId, commandId: commandId);\n"
                "                return;\n"
                "            }",
                "            if (policy == ChannelLaunchPolicy.OnlineOnly)\n"
                "            {\n"
                "                await FinishStartupOnUiAsync(session, \"跳过：会话代理已离线\", "
                "commandId, commandId: commandId);\n"
                "                return;\n"
                "            }")
        with self.subTest(change="rejection-callback-after-startup-finish"):
            self.calendar_check(
                "host", "test_rejected_ack_marks_calendar_before_finishing_startup",
                "                await RunOnUiThreadAsync(() =>\n"
                "                {\n"
                "                    if (calendar is not null &&\n"
                "                        _runBatch.IsPending(session) &&\n"
                "                        CalendarSessionOwnedBy(session, calendar, _runBatch.Id) &&\n"
                "                        string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal))\n"
                "                    {\n"
                "                        calendar.Rejected = true;\n"
                "                        calendar.MayHaveSent = false;\n"
                "                    }\n"
                "                }, commandId, \"calendar-ack-rejected\");\n"
                "                await FinishStartupOnUiAsync(session, \"代理拒收本批指令\", "
                "commandId, commandId: commandId);",
                "                await FinishStartupOnUiAsync(session, \"代理拒收本批指令\", "
                "commandId, commandId: commandId);\n"
                "                await RunOnUiThreadAsync(() =>\n"
                "                {\n"
                "                    if (calendar is not null &&\n"
                "                        _runBatch.IsPending(session) &&\n"
                "                        CalendarSessionOwnedBy(session, calendar, _runBatch.Id) &&\n"
                "                        string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal))\n"
                "                    {\n"
                "                        calendar.Rejected = true;\n"
                "                        calendar.MayHaveSent = false;\n"
                "                    }\n"
                "                }, commandId, \"calendar-ack-rejected\");")
        with self.subTest(change="binding-failure-drops-session-proof"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "        if (!_calendarBindings.TryGetAttempt(session, normalizedBatch, session.ChannelId, context.Token,\n"
                "                out var attempt) || attempt is null ||\n"
                "            !CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt) ||\n"
                "            !CalendarDispatchSessionCurrent(session, attempt))\n"
                "            return false;",
                "        if (!_calendarBindings.TryGetAttempt(session, normalizedBatch, session.ChannelId, context.Token,\n"
                "                out var attempt) || attempt is null)\n"
                "            return false;")
        with self.subTest(change="binding-failure-skips-convergence"):
            self.calendar_check(
                "host", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "                                if (!ConvergeCalendarDispatchFailure(session, calendar, batch.Id) &&\n"
                "                                    HasCalendarConvergenceRetry(calendar))\n"
                "                                {\n"
                "                                    QueueCalendarDispatchConvergenceRetry(session, calendar, batch.Id, calendarIssue);\n"
                "                                    continue;\n"
                "                                }\n",
                "")
        with self.subTest(change="delete-converge-binding-query-keeps-session-id"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "            !CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt) ||\n"
                "            !CalendarDispatchSessionCurrent(session, attempt))\n",
                "")
        with self.subTest(change="binding-table-ignores-session-instance"):
            self.calendar_check(
                "bindings", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "            var matchesSession = string.IsNullOrWhiteSpace(sessionId) ||\n",
                "            var matchesSession = true ||\n")
        with self.subTest(change="converge-proof-drops-session-instance"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "        if (!_calendarBindings.TryGetAttempt(session, normalizedBatch, session.ChannelId, context.Token,\n"
                "                out var attempt) || attempt is null ||\n"
                "            !CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt) ||\n"
                "            !CalendarDispatchSessionCurrent(session, attempt))\n"
                "            return false;",
                "")
        with self.subTest(change="converge-proof-ignores-batch"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "        var binding = attempt.Binding;\n"
                "        return string.Equals(binding.BatchId, normalizedBatch, StringComparison.Ordinal) &&\n",
                "        var binding = attempt.Binding;\n"
                "        return true &&\n")
        with self.subTest(change="converge-proof-ignores-token"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n",
                "               true &&\n")
        with self.subTest(change="converge-proof-ignores-day"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               true &&\n")
        with self.subTest(change="converge-proof-ignores-slot"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "               string.Equals(binding.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&\n"
                "               (!attempt.IsFor(session) ||\n"
                "                string.Equals(binding.SessionId, session.InstanceId, StringComparison.Ordinal)) &&\n"
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.SlotId, context.SlotId.Trim(), "
                "StringComparison.OrdinalIgnoreCase) &&\n"
                "               binding.Revision == context.Revision &&\n",
                "               string.Equals(binding.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&\n"
                "               (!attempt.IsFor(session) ||\n"
                "                string.Equals(binding.SessionId, session.InstanceId, StringComparison.Ordinal)) &&\n"
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               true &&\n"
                "               binding.Revision == context.Revision &&\n")
        with self.subTest(change="converge-proof-ignores-revision"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.SlotId, context.SlotId.Trim(), "
                "StringComparison.OrdinalIgnoreCase) &&\n"
                "               binding.Revision == context.Revision &&\n"
                "               binding.ExecutionScope == context.ExecutionScope;\n",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.SlotId, context.SlotId.Trim(), "
                "StringComparison.OrdinalIgnoreCase) &&\n"
                "               true &&\n"
                "               binding.ExecutionScope == context.ExecutionScope;\n")
        with self.subTest(change="converge-proof-ignores-scope"):
            self.calendar_check(
                "dispatch", "test_converge_requires_bound_session_and_all_context_fields",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.SlotId, context.SlotId.Trim(), "
                "StringComparison.OrdinalIgnoreCase) &&\n"
                "               binding.Revision == context.Revision &&\n"
                "               binding.ExecutionScope == context.ExecutionScope;\n",
                "               string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.Day, DailyCalendar.Key(context.Day), "
                "StringComparison.Ordinal) &&\n"
                "               string.Equals(binding.SlotId, context.SlotId.Trim(), "
                "StringComparison.OrdinalIgnoreCase) &&\n"
                "               binding.Revision == context.Revision &&\n"
                "               true;\n")
        with self.subTest(change="startup-attempt-not-recorded"):
            self.calendar_check(
                "dispatch", "test_daily_scope_and_complete_start_bind_failures_are_not_dispatched",
                "                    expectedRevision, executionScope, recordAttempt: true);",
                "                    expectedRevision, executionScope);")
        with self.subTest(change="attempt-recorded-after-bind"):
            self.calendar_check(
                "dispatch", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "        if (recordAttempt && !_calendarBindings.TryRecordAttempt(session, binding))\n",
                "        if (false && !_calendarBindings.TryRecordAttempt(session, binding))\n")
        with self.subTest(change="attempt-proof-ignores-replacement-binding"):
            self.calendar_check(
                "bindings", "test_dispatch_binding_carries_token_by_batch_and_session_identity",
                "            if (_bySession.TryGetValue(session, out var bound) && bound != found.Binding)\n"
                "                return false;\n",
                "            if (false && _bySession.TryGetValue(session, out var bound))\n"
                "                return false;\n")
        with self.subTest(change="converge-run-day-not-checked"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "               string.Equals(run.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&\n",
                "               true &&\n")
        with self.subTest(change="converge-run-slot-not-checked"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "               string.Equals((run.SlotId ?? string.Empty).Trim(), context.SlotId.Trim(),\n"
                "                   StringComparison.OrdinalIgnoreCase);\n",
                "               true;\n")
        with self.subTest(change="retry-finishes-before-convergence"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "                    if (!ConvergeCalendarDispatchFailure(request.Session, request.Context, "
                "request.BatchId,\n"
                "                            cancellationToken))\n"
                "                        return;\n",
                "                    _ = ConvergeCalendarDispatchFailure(request.Session, request.Context, "
                "request.BatchId,\n"
                "                            cancellationToken);\n")
        with self.subTest(change="retry-evidence-not-retained"):
            self.calendar_check(
                "dispatch", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "        catch (Exception error)\n"
                "        {\n"
                "            FailureLog.Write(\"dispatch.calendar-dispatch-failure\", error, context.Token);\n"
                "            if (!cancellationToken.IsCancellationRequested && !_runAbortRequested && "
                "!session.StopBeforeCommand)\n"
                "                RememberCalendarConvergenceRetry(context);\n"
                "            return false;\n"
                "        }\n",
                "        catch (Exception error)\n"
                "        {\n"
                "            FailureLog.Write(\"dispatch.calendar-dispatch-failure\", error, context.Token);\n"
                "            return false;\n"
                "        }\n")
        with self.subTest(change="binding-failure-removes-pending-without-retry"):
            self.calendar_check(
                "host", "test_run_channels_binding_failure_converges_only_owned_dispatch",
                "                                    QueueCalendarDispatchConvergenceRetry(session, calendar, batch.Id, calendarIssue);\n"
                "                                    continue;\n",
                "                                    QueueCalendarDispatchConvergenceRetry(session, calendar, batch.Id, calendarIssue);\n")


if __name__ == "__main__":
    unittest.main()
