"""Offline source and truth-table checks only. This does not execute or compile C#."""

from itertools import product
from pathlib import Path
import re
import unittest


WINUI = Path(__file__).resolve().parents[1]
RUNS = WINUI / "src/Yomori.Core/Domain/Runs"
SERVICES = WINUI / "src/Yomori.App/Services"
PHASES = (None, "", "idle", "running", "stopping", "done", "stopped", "error",
          "DONE", "Stopped", "ERROR", " stopped ", "error ", "unknown")


def source(path):
    return " ".join(path.read_text(encoding="utf-8-sig").split())


def fact_cases(code):
    return dict(re.findall(r"case DispatchFactKind\.(\w+): (.*?)(?=case DispatchFactKind\.|default:)", code))


class DispatchChecks(unittest.TestCase):
    def test_completion_truth_table(self):
        # Extract the literals and outcomes from the three known C# expression
        # shapes. Fail on any other syntax instead of guessing its semantics.
        code = source(RUNS / "DispatchCompletion.cs")

        def expression(signature, pattern):
            match = re.search(re.escape(signature + " => ") + pattern + ";", code)
            self.assertIsNotNone(match, signature)
            return match.groups()

        terminal = expression(
            "bool CompletionSignaled(bool awaitingAgent, bool sawFinished, string? phase)",
            r'!awaitingAgent && \(sawFinished \|\| phase is "(\w+)" or "(\w+)" or "(\w+)"\)')
        error, = expression(
            "bool Abnormal(bool awaitingAgent, bool finishedAbnormal, string? phase)",
            r'!awaitingAgent && \(finishedAbnormal \|\| phase == "(\w+)"\)')
        stop, stopped, failed, succeeded = expression(
            "DispatchExecutionResult Classify(bool stopRequested, string? phase, bool abnormal)",
            r'stopRequested \|\| phase == "(\w+)" \? DispatchExecutionResult\.(\w+) : '
            r'abnormal \? DispatchExecutionResult\.(\w+) : DispatchExecutionResult\.(\w+)')

        for phase, flags in product(PHASES, product((False, True), repeat=4)):
            awaiting, finished, abnormal, requested = flags
            with self.subTest(phase=phase, flags=flags):
                # Frozen RdpChannelTick and ReportSessionCompletion predicates.
                expected_signal = not awaiting and (finished or phase in ("done", "stopped", "error"))
                expected_abnormal = not awaiting and (abnormal or phase == "error")
                expected_stop = requested or phase == "stopped"
                expected_failure = expected_abnormal and not expected_stop

                signal = not awaiting and (finished or phase in terminal)
                issue = not awaiting and (abnormal or phase == error)
                result = stopped if requested or phase == stop else failed if issue else succeeded
                self.assertEqual((signal, issue), (expected_signal, expected_abnormal))
                self.assertEqual(result == "Stopped", expected_stop)
                self.assertEqual(result == "Failed", expected_failure)
                self.assertEqual(result == "Succeeded", not (expected_stop or expected_failure))

    def test_tick_only_delegates(self):
        tick = source(SERVICES / "RdpChannelSession.cs").split("public sealed class RdpChannelSession")[0]
        self.assertIn("public bool CompletionSignaled => DispatchCompletion.CompletionSignaled("
                      "AwaitingAgent, SawFinished, Status?.Phase);", tick)
        self.assertIn("public bool Abnormal => DispatchCompletion.Abnormal("
                      "AwaitingAgent, FinishedAbnormal, Status?.Phase);", tick)
        self.assertNotIn("DispatchNextAction", tick)

    def test_preparation_requires_explicit_stopped_result(self):
        cases = fact_cases(source(RUNS / "DispatchAttempt.cs"))
        preparation = cases["PreparationFailed"]
        self.assertIn("Execution = fact.Result == DispatchExecutionResult.Stopped "
                      "? DispatchExecutionResult.Stopped : DispatchExecutionResult.Failed,", preparation)
        self.assertIn("Delivery = DispatchDeliveryEvidence.None,", preparation)
        self.assertIn("DispatchIgnoreReason.ConflictingDeliveryEvidence", preparation)
        self.assertIn("Settled = true,", preparation)
        self.assertIn("actions = [DispatchNextAction.Settle];", preparation)
        self.assertNotRegex(preparation, r"StopRequested|StopAcknowledged|WithExecutionEvidence\(|HasExecutionEvidence =")

    def test_evidence_and_settlement_boundaries(self):
        code = source(RUNS / "DispatchAttempt.cs")
        cases = fact_cases(code)
        accepted = "Delivery = DispatchDeliveryEvidence.Accepted"
        self.assertEqual(code.count(accepted), 1)
        self.assertIn(accepted, cases["Acknowledged"])
        self.assertNotIn("DispatchDeliveryEvidence.Accepted", code.split("FromRunBatch(", 1)[1])
        self.assertEqual({kind for kind, body in cases.items() if "WithCompletion(" in body},
                         {"Completed", "StopObserved"})
        self.assertEqual(cases["StopRequested"], "")  # Shares the StopAcknowledged branch.
        self.assertNotRegex(cases["StopAcknowledged"], r"Settled =|Execution =")
        for kind in ("TaskEvent", "StopAcknowledged"):
            self.assertIn("DispatchNextAction.AwaitCompletion", cases[kind])
            self.assertNotIn("DispatchNextAction.Settle", cases[kind])
        self.assertNotIn("DispatchNextAction", source(SERVICES / "RunBatch.cs"))

    def test_replacement_fixture_checks_independent_event_and_log_sequences(self):
        fixture = source(WINUI / "tests/RunnerMemoryChecks/DispatchObservationChecks.cs")
        replacement = fixture.split("private static void CheckSharedGatewayReplacement()", 1)[1].split(
            "private static void CheckPostTransportWriteFailure()", 1)[0]
        self.assertIn("Kind = RdpEventKinds.Finished, Seq = 90, IsAbnormal = true", replacement)
        self.assertIn('var oldLine = new RdpLiveLog { CommandId = old.CommandId, Seq = long.MaxValue, Message = "old tail" };', replacement)
        self.assertIn("current.ApplyLiveLogs(next.CommandId, mixed.Offset, mixed.Logs);", replacement)
        self.assertIn("current.ExternalLogs.SequenceEqual([first, second, tail])", replacement)
        self.assertIn("retired.ExternalLogs.SequenceEqual([oldLine])", replacement)
        self.assertIn("retired.ExternalLogs is [{ Seq: long.MaxValue,", replacement)
        self.assertIn("retired.Events is [{ Seq: 90 }]", replacement)
        session = source(SERVICES / "RdpChannelSession.cs")
        append = session.split("private bool AddLiveLog(RdpLiveLog log)", 1)[1].split(
            "private void ResetLiveLogCursor", 1)[0]
        self.assertLess(append.index("!string.Equals(log.CommandId, _liveLogCommandId, StringComparison.Ordinal)"),
                        append.index("_lastLiveLogSeq = log.Seq;"))
        self.assertIn("ExternalLogs.Add(log);", append)
        self.assertNotIn("log.Seq =", append)

        release = fixture.split("private static void CheckReleaseFailure()", 1)[1].split(
            "private static void CheckInterleavedChannels()", 1)[0]
        self.assertLess(release.index("batch.Observe(session, new(DispatchFactKind.Completed, id, Result: DispatchExecutionResult.Failed))"),
                        release.index("batch.TryComplete(session, Failure)"))
        self.assertIn("observed.State.Settled", release)
        self.assertIn("batch.IsPending(session) && batch.Results.Count == 0 && gateway.Releases.Count == 0", release)

    def test_runner_registration(self):
        runner = source(WINUI / "tests/RunnerMemoryChecks/Program.cs")
        tests = runner.split("var tests = ", 1)[1].split("var failures = ", 1)[0]
        for check in ("TestDispatchAttemptFactMatrix", "TestDispatchCompletion",
                      "DispatchObservationChecks.Run()", "TaskMoveChecks.Run()"):
            self.assertEqual(tests.count(check), 1, check)


if __name__ == "__main__":
    unittest.main()
