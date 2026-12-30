"""Offline wiring checks for the first P3 dispatch-observation handoff.

The checks inspect source only. They intentionally do not build or run the WinUI
application, so they can run with Python 3.11 on a machine without the Windows SDK.
"""

from pathlib import Path
import re
import unittest


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App/ViewModels/MainViewModel.cs"
AGENT_GATEWAY = WINUI / "src/Yomori.App/Services/AgentSessionGateway.cs"
CHANNEL_SESSION = WINUI / "src/Yomori.App/Services/RdpChannelSession.cs"


def source(path: Path) -> str:
    return " ".join(path.read_text(encoding="utf-8-sig").split())


def section(code: str, start: str, end: str) -> str:
    begin = code.index(start)
    finish = code.index(end, begin)
    return code[begin:finish]


class ModularObservationWiring(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.code = source(APP)
        cls.owner = source(WINUI / 'src/Yomori.App/Application/Runs/RunSessionOwner.cs')
        cls.failure_body = section(cls.owner, 'internal void Fail(', 'internal void Complete(')
        cls.gateway = source(AGENT_GATEWAY)
        cls.session = source(CHANNEL_SESSION)
        cls.launch = section(cls.code, "private async Task RunChannelAsync", "private async Task RunChannelCoreAsync")
        cls.core = section(cls.code, "private async Task RunChannelCoreAsync", "private async Task<bool> WaitForAgentOnlineAsync")

    def test_startup_calls_separate_batch_correlation_from_command_ownership(self):
        # Both scope entry points share the same preflight and failure paths now.
        calls = re.compile(r"(?<!\.)(?:FinishStartupOnUiAsync|FinishScopeStartup|Fail)\((?:run|session), [^();]+\)\)?;")
        before, reserved = self.code.split("private async Task RunChannelAsync(", 1)
        self.assertIn('appendOnly ? "mcp" : "scope"', self.owner)
        self.assertNotIn('Runs.StartScopeAsync(originalBatch, id, plan, appendOnly: false)', before)
        self.assertIn('AppendScheduled(', source(WINUI / 'src/Yomori.App/ViewModels/MainViewModel.DailyOrchestration.cs'))
        pending_record = section(self.owner, 'private bool RequestStop(', 'internal void Observe(')
        self.assertIn('effects.StopRejected(run))) return false;', pending_record)
        self.assertIn('run.AwaitingCalendarFailureRecord && !run.HasCommand && !batch.IsLaunchReserved(run)', pending_record)
        self.assertIn('ReferenceEquals(batch, _batch) && batch.IsPending(run)', pending_record)
        self.assertEqual(calls.findall(pending_record), ['Fail(run, StartupFailure.Cancelled, batch.Id, null);'])
        rejected = 'FinishStartupOnUiAsync(session, CodexObservationGuard.BusyReason, commandId, commandId: commandId);'
        admission, transport = reserved.split('private async Task RunChannelCoreAsync(', 1)
        for body, guard in ((admission, 'if (sharing?.Blocked == true)'),
                            (transport, 'if (controlRevoked.IsCancellationRequested || !owner.Allows(channel.Id) || !session.TryAttachInputOwner(owner))')):
            self.assertEqual(body.count(rejected), 1)
            self.assertIn(rejected, body.split(guard, 1)[1].split('return;', 1)[0])
        reserved = reserved.replace(rejected, '')
        for code, count, suffix in (
            (before, 6, r", (?:batchId|batch\.Id|_runBatch\.Id), commandId: null\);$"),
            (self.owner.replace(pending_record, '', 1), 5, r", batch\.Id, null\)\)?;$"),
            (reserved, 24, r", commandId, commandId: commandId\);$"),
        ):
            sites = calls.findall(code)
            self.assertEqual(len(sites), count)
            for site in sites:
                self.assertRegex(site, suffix)
        self.assertIn('if (!session.LocalRunnerStarted) FinishScopeStartup(session, StartupFailure.Cancelled, batchId, commandId: null);', before)

        finish = section(self.code, 'private async Task FinishStartupOnUiAsync', 'private int _pendingScriptStarts')
        self.assertIn("string correlation, string? commandId = null)", finish)
        self.assertIn("FinishScopeStartup(session, status, correlation, commandId), correlation)", finish)
        self.assertIn('Runs.Fail(session, status, correlation, commandId)', finish)
        self.assertNotIn('commandId: correlation', self.failure_body)
        self.assertIn('correlation, () => effects.Failed(session, status, stopped)', self.failure_body)
        self.assertIn('session.UpdateLocal(phase: stopped ?', source(APP.with_name('MainViewModel.RunEffects.cs')))

    def test_preparation_uses_actual_stop_result_and_skips_local_groups(self):
        finish = self.failure_body
        self.assertNotIn('status ==', finish)
        self.assertEqual(finish.count('var (status, stopped) = failure;'), 1)
        self.assertIn('StartupFailure failure', finish)
        self.assertNotIn('StatusText.Contains("停止")', self.code)
        self.assertIn('CompletionReason: ScriptRunner.EndReason.Stopped', self.code)
        self.assertIn('if (session.IsRemote) Step(', finish)
        self.assertIn("session.IsRemote, !stopped, status, [status], stopped)", finish)
        self.assertIn("result: stopped ? DispatchExecutionResult.Stopped : DispatchExecutionResult.Failed", finish)
        self.assertIn("failureStage: status, commandId: commandId ?? string.Empty", finish)
        self.assertNotRegex(finish, r"StopRequested|StopAcknowledged|StopBeforeCommand")
        self.assertEqual(finish.count('Complete('), 1)
        observer = section(self.code, "private void ObserveDispatchFact(", "private void ApplyChannelTick")
        self.assertLess(observer.index('if (!session.IsRemote) return;'), observer.index('Runs.Observe('))
        self.assertIn('if (session.IsRemote) RunLifecycle.Observe(', self.owner)
        observer = source(WINUI / 'src/Yomori.App/Application/Runs/RunLifecycle.cs')
        self.assertLess(observer.index('if (!batch.IsPending(session)) return;'), observer.index('new DispatchAttemptFact('))
        self.assertIn("var identity = commandId is null ||", observer)
        self.assertNotIn("string.IsNullOrWhiteSpace(commandId)", observer)

    def test_ack_has_explicit_accepted_rejected_unknown_paths(self):
        code = section(source(WINUI / 'src/Yomori.App/Application/Runs/RemoteDispatch.cs'),
                       'internal static async Task<CommandAcceptanceObservation>', 'internal static void ApplyRemoteStatus')
        self.assertIn('ConfirmCommandAcceptedAsync(gateway, command.Id)', self.core)
        self.assertIn('DateTime.UtcNow.AddMilliseconds(1500)', code)
        self.assertIn('await Task.Delay(100)', code)
        self.assertNotIn('DialogHelper', code)
        for name in ("Accepted", "Rejected", "Unknown"):
            self.assertIn(name, code)
        self.assertIn("!gateway.SupportsAck", code)
        self.assertIn("new(CommandAcceptance.Unknown, \"ack-unsupported\")", code)
        self.assertIn("new(CommandAcceptance.Unknown, \"ack-read-error\")", code)
        self.assertIn("new(CommandAcceptance.Unknown, \"ack-timeout\")", code)
        self.assertIn("new(CommandAcceptance.Accepted, string.Empty)", code)
        self.assertIn("new(CommandAcceptance.Rejected, \"ack-rejected\")", code)
        self.assertNotIn("return true", code)

    def test_write_facts_carry_the_real_command_id(self):
        self.assertIn('var commandId = Guid.NewGuid().ToString("N")[..12]', self.launch)
        self.assertIn("RunChannelCoreAsync(batch, session, tasks, commandId, policy, calendar, sharing!.Token)", self.launch)
        self.assertIn("var command = new RdpCommand { Id = commandId,", self.core)
        for fact in ("WriteStarted", "WriteFailed", "Rejected", "Acknowledged", "TimedOut"):
            self.assertRegex(self.core, rf"DispatchFactKind\.{fact}, [^;]*?commandId: command\.Id\){{1,2}};")

    def test_write_failure_observed_once_and_exception_reaches_outer_log(self):
        write = section(self.core, "DispatchFactKind.WriteStarted", "var acceptance = await ConfirmCommandAcceptedAsync")
        action = source(WINUI / "src/Yomori.App/Services/RunHostActions.cs")
        attempt = section(action, "internal static bool AttemptCommandWrite", "internal static async Task<bool> WaitForAgentOnlineAsync")
        self.assertIn("bool? sent = null; try { sent = write(); return sent.Value; } finally { if (sent is not true) reportFailure(sent); }", attempt)
        self.assertEqual(attempt.count("write();"), 1)
        self.assertEqual(attempt.count("reportFailure(sent);"), 1)
        dispatch = source(WINUI / 'src/Yomori.App/Application/Runs/RemoteDispatch.cs').split('internal static async Task<', 1)[0]
        self.assertEqual(write.count('WriteRemoteCommand(session, command, calendarGeneration ?? stallGeneration, TransportStillOwned,'), 1)
        self.assertNotIn('gateway.WriteCommand(', write)
        self.assertNotIn('gateway.WriteConditionalCommand(', write)
        self.assertEqual(dispatch.count('RunHostActions.AttemptCommandWrite('), 1)
        self.assertEqual(dispatch.count('.WriteConditionalCommand('), 1)
        self.assertEqual(dispatch.count('gateway.WriteCommand('), 1)
        self.assertNotRegex(dispatch, r'gateway\.WriteCommand\(command\)')
        self.assertIn('() => session.TryWriteCommand(command.Id, onTransportWritten => generation is { } dispatchGeneration', dispatch)
        self.assertIn('gateway.WriteConditionalCommand(command, dispatchGeneration, onTransportWritten, out conditionalFailure)', dispatch)
        self.assertNotIn('catch', dispatch)
        self.assertIn("conditionalFailure ?? gateway.LastError", write)
        self.assertNotIn("(AgentSessionGateway)gateway", write)
        capability = source(WINUI / "src/Yomori.App/Services/IRdpChannelGateway.cs").split("class ConditionalCommandWrite", 1)[1]
        self.assertIn("gateway is not IConditionalCommandWriter writer", capability)
        self.assertLess(capability.index("writer.TryWriteAtGeneration("), capability.index("gateway.LastError"))
        self.assertIn("string.Equals(writer.CurrentGeneration, generation, StringComparison.Ordinal)", capability)
        self.assertEqual(capability.count("writer.TryWriteAtGeneration(command, generation, onTransportWritten)"), 1)
        self.assertNotIn(".WriteCommand(", capability)
        adapter = source(WINUI / "src/Yomori.App/Services/AgentSessionGateway.cs")
        self.assertIn("WriteCommandCore(command, generation, onTransportWritten)", adapter)
        self.assertIn("_server.SendCommand(frame, out error, generation)", adapter)
        self.assertIn('gateway.WriteCommand(command, onTransportWritten), out transportWritten, stillOwned)', dispatch)
        self.assertEqual(write.count("DispatchFactKind.WriteFailed"), 1)
        self.assertIn('receipt => failed(transportWritten ? "gateway-post-transport-setup" : '
                      'receipt is null ? "gateway-write-exception" : "gateway-write"));', dispatch)
        self.assertIn("stage => ObserveDispatchFact(session, DispatchFactKind.WriteFailed, "
                      'mayHaveBeenWritten: true, failureStage: stage, '
                      "commandId: command.Id)); if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten))", write)
        self.assertNotIn("catch", write)
        self.assertEqual(write.count("FailureLog.Write("), 2)
        unsent = write[write.index("if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten))"):write.index("if (!sent)")]
        confirmed = write[write.index("if (!sent)"):]
        self.assertIn('FailureLog.Write("dispatch.gateway-write-failed", correlation: commandId)', unsent)
        self.assertIn("calendar.SendFailed = true; calendar.MayHaveSent = false;", unsent)
        self.assertIn('FailureLog.Write("dispatch.gateway-post-transport-setup-failed", correlation: commandId,', confirmed)
        self.assertNotIn("FinishStartupOnUiAsync", confirmed)
        self.assertNotIn("calendar.MayHaveSent = false", confirmed)
        self.assertNotIn("return;", confirmed)
        self.assertEqual(self.launch.count('"dispatch.channel-start-exception", error, commandId)'), 1)

    def test_command_is_not_bound_by_begin_before_write(self):
        self.assertNotIn("session.Begin(", self.launch)
        self.assertEqual(self.core.count("session.Begin("), 1)
        write = self.core.index('WriteRemoteCommand(session, command,')
        confirm = self.core.index("await ConfirmCommandAcceptedAsync")
        reset = self.core.index("session.ResetStatusIfOwned(command.Id)")
        begin = self.core.index("session.Begin(command.Id")
        self.assertLess(write, confirm)
        self.assertEqual(self.core.count('WriteRemoteCommand('), 1)
        self.assertLess(confirm, reset)
        self.assertLess(reset, begin)

    def test_gateway_invokes_transport_callback_before_post_write_configuration(self):
        write = section(self.gateway, "private bool WriteCommandCore", "public bool SupportsAck")
        send = write.index("sent = _server.SendCommand(frame, out error, generation);")
        callback = write.index("onTransportWritten?.Invoke();")
        reset = write.index("ResetStatus(command.Id);")
        configure = write.index("_logProjector.ConfigureTasks("
                                "command.Tasks, command.EnableModelLogErrorScreenshot, command.Id);")
        keywords = write.index("_logProjector.SetKeywords(")
        self.assertLess(send, callback)
        self.assertLess(callback, reset)
        self.assertLess(reset, configure)
        self.assertLess(configure, keywords)
        self.assertIn("if (sent) { _logSetupDegraded = true; onTransportWritten?.Invoke(); ResetStatus(command.Id);", write)
        self.assertIn("catch (Exception sendError)", write)
        self.assertIn('FailureLog.Write("agent-gateway.send-command", sendError, command.Id, _port);', write)
        self.assertIn("return false;", write)

    def test_transport_confirmation_registers_gateway_ownership(self):
        write = section(self.session, "internal bool TryWriteCommand(string commandId, Func<Action, bool> write, "
                                      "out bool transportWritten, Func<bool>? stillOwned = null)", "internal bool ResetStatusIfOwned")
        self.assertIn("var sent = write(() => { confirmed = true; });", write)
        self.assertLess(write.index("lock (ownership.SyncRoot)"), write.index("if (stillOwned is not null && !stillOwned()) return false;"))
        self.assertLess(write.index("if (stillOwned is not null && !stillOwned()) return false;"),
                        write.index("var sent = write(() => { confirmed = true; });"))
        self.assertIn("if (!sent && !confirmed) return false;", write)
        self.assertEqual(write.count("ownership.Session = this;"), 2)
        self.assertEqual(write.count("ownership.CommandId = commandId ?? string.Empty;"), 2)
        success = write.index("if (!sent && !confirmed) return false;")
        self.assertLess(success, write.index("ownership.Session = this;"))
        self.assertLess(write.index("ownership.CommandId = commandId ?? string.Empty;"),
                        write.index("transportWritten = true;"))
        self.assertIn("catch { if (FailureLog.HandledRouteTraceEnabled) "
                      'FailureLog.Write("catch-route.forwarded.rdp-channel-session.try-write-command.f91a8f80", handledRoute: true); '
                      "if (!confirmed) throw; ownership.Session = this; "
                      "ownership.CommandId = commandId ?? string.Empty; throw; }", write)

    def test_only_the_registered_owner_may_reset_gateway_status(self):
        reset = section(self.session, "internal bool ResetStatusIfOwned", "internal void ReleaseGatewayOwnership")
        self.assertIn("lock (ownership.SyncRoot)", reset)
        self.assertIn("ReferenceEquals(ownership.Session, this)", reset)
        self.assertIn("string.Equals(ownership.CommandId, commandId, StringComparison.Ordinal)", reset)
        ownership = reset.index("ReferenceEquals(ownership.Session, this)")
        command = reset.index("string.Equals(ownership.CommandId, commandId, StringComparison.Ordinal)")
        reset_call = reset.index("_gateway.ResetStatus(commandId);")
        self.assertLess(ownership, reset_call)
        self.assertLess(command, reset_call)

    def test_finished_is_observed_and_only_final_completion_settles(self):
        tick = section(self.code, "private void ApplyChannelTick", "private void ServiceStopRequest")
        self.assertIn('session.StopPending && !session.StopAcked && tick.AcknowledgesStop', tick)
        for marker in ('"stopping"', '"收到停止请求"', '"收到紧急停止请求"'):
            self.assertIn(marker, self.session)
        self.assertIn("DispatchFactKind.TaskEvent", tick)
        self.assertIn("DispatchExecutionResult.Unknown", tick)
        self.assertNotIn("DispatchFactKind.Completed", tick)
        self.assertEqual(self.code.count("DispatchFactKind.Completed"), 1)
        completion = section(self.code, "private void ReportSessionCompletion", "private void PublishSessionCompletion")
        self.assertIn('BuildSessionCompletion(session, tick, completion == DispatchExecutionResult.Stopped, correlation)', completion)
        self.assertIn("DispatchCompletion.Classify(session.StopRequested, tick.Status?.Phase, tick.Abnormal)", completion)
        self.assertIn("ObserveDispatchFact(session, DispatchFactKind.Completed, result: completion", completion)
        self.assertNotIn("tick.NewEvents.Max", completion)

    def test_stop_ack_and_timeout_edges_do_not_settle(self):
        self.assertIn("DispatchFactKind.StopAcknowledged", self.code)
        self.assertNotIn("DispatchFactKind.StopObserved", self.code)
        self.assertIn("failureStage: \"heartbeat-stale\"", self.code)
        self.assertIn("failureStage: observation.Operation", self.code)
        self.assertIn("failureStage: \"stop-ack-timeout\"", self.code)

    def test_preparation_failure_is_gated_after_write_evidence(self):
        gate = self.failure_body
        for evidence in ("MayHaveBeenWritten", "Unknown", "Accepted", "Rejected"):
            self.assertIn(f"DispatchDeliveryEvidence.{evidence}", gate)
        self.assertIn("observed.Settled", gate)
        self.assertIn('Observe(session, DispatchFactKind.PreparationFailed', gate)

    def test_only_diagnostic_count_narrows_the_event_sequence(self):
        domain = source(WINUI / "src/Yomori.Core/Domain/Runs/DispatchAttempt.cs")
        self.assertIn("long EventSequence", domain)
        self.assertIn("long LastEventSequence", domain)
        self.assertIn('Runs.Observe(session, kind, eventSequence,', self.code)
        self.assertIn('long sequence = 0', self.owner)
        self.assertIn('RunLifecycle.Observe(_batch, _observer, session, kind, sequence,', self.owner)
        observer = source(WINUI / 'src/Yomori.App/Application/Runs/RunLifecycle.cs')
        self.assertIn("long eventSequence,", observer)
        self.assertIn("new DispatchAttemptFact( kind, identity, eventSequence, result,", observer)
        self.assertIn("observations: eventSequence is >= int.MinValue and <= int.MaxValue "
                      "? (int)eventSequence : null,", observer)

    def test_observation_failures_are_isolated_and_batch_is_not_command(self):
        observer = section(self.code, "private void ObserveDispatchFact(", "private void ApplyChannelTick")
        self.assertIn("dispatch.readonly-observation-ui", observer)
        completion = section(self.code, "private void ReportSessionCompletion", "private void PublishSessionCompletion")
        self.assertIn("var commandId = session.CommandId;", completion)
        self.assertIn("var correlation = commandId ?? _runBatch.Id;", completion)
        self.assertNotIn("session.CommandId ?? _runBatch.Id", completion)


if __name__ == "__main__":
    unittest.main()
