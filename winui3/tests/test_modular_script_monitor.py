"""Offline wiring checks only. RunnerMemoryChecks executes in authorized CI."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

if __package__:
    from .verify_tasks_script_settings import mask_csharp
else:
    from verify_tasks_script_settings import mask_csharp

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / "src/Yomori.App"


class ScriptMonitorPolicyChecks(unittest.TestCase):
    def test_only_policy_and_no_process_io(self):
        runner = mask_csharp((APP / "Services/ScriptRunner.cs").read_text("utf-8-sig"))
        policy = mask_csharp((APP / "Services/Scripting/ScriptMonitorPolicy.cs").read_text("utf-8-sig"))
        for s in ("BuildMonitorSpec(task)", "ConfirmedMonitorAbsence(ref since, present, complete, now)"):
            self.assertEqual(runner.count("ScriptMonitorPolicy." + s + ";"), 1)
        self.assertRegex(runner, r"private const double MonitorAbsentGraceSeconds = ScriptMonitorPolicy\.MonitorAbsentGraceSeconds;")
        self.assertNotRegex(policy.replace("MonitorKinds.Process", ""), r"\b(Process|ProcessHelper|File|TaskCleanupService|FailureLog|ScriptRunner)\b")
        self.assertIn("if (present || !complete)", policy)
        self.assertIn("return now - (since ??= now) >= MonitorAbsentGraceSeconds;", policy)
        project = ROOT / "tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj"
        links = [x.attrib.get("Include", "").replace(chr(92), "/") for x in ET.parse(project).iter("Compile")]
        self.assertEqual(sum((project.parent / link).resolve() == (APP / "Services/Scripting/ScriptMonitorPolicy.cs").resolve()
                             for link in links), 1)

    def test_sampling_and_launch_confirmation_are_real_dependencies(self):
        services = APP / "Services"
        runner = mask_csharp((services / "ScriptRunner.cs").read_text("utf-8-sig"))
        probe = mask_csharp((services / "Scripting/ScriptMonitorProbe.cs").read_text("utf-8-sig"))
        confirmation = mask_csharp((services / "Scripting/ScriptLaunchConfirmation.cs").read_text("utf-8-sig"),
                                   keep_interpolations=True)
        self.assertEqual(runner.count("=> ScriptMonitorProbe.IsMonitorPresent(spec, diagnostics);"), 1)
        self.assertEqual(runner.count("return ScriptLaunchConfirmation.ConfirmLaunchSuccess(task, process, name, stopwatch, monitorSpec,"), 1)
        self.assertIn("internal const double LaunchRelayGraceSeconds = 10.0;", confirmation)
        self.assertIn("private const double LaunchConfirmSeconds = 2.0;", confirmation)
        self.assertIn("if (hit is null) complete = false;", probe)
        self.assertIn("return (matchedKeyword.Length != 0, matchedKeyword, complete);", probe)
        self.assertIn("diagnostics.EndObservation();", probe)
        self.assertIn("FinishProbeFailure(recovered: false);", probe)
        for text in (probe, confirmation):
            self.assertNotRegex(text, r"\b(?:Kill|TerminateProcessName|TerminateProcessTree|ProcessLauncher|CleanupForStop|_tasks|_currentProcesses)\b")
        project = ROOT / "tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj"
        links = [x.attrib.get("Include", "").replace(chr(92), "/") for x in ET.parse(project).iter("Compile")]
        for name in ("ScriptMonitorProbe", "ScriptLaunchConfirmation"):
            self.assertEqual(sum((project.parent / link).resolve() == (services / "Scripting" / (name + ".cs")).resolve()
                                 for link in links), 1)

    def test_main_loop_consumes_evidence_only_progress_and_retains_host_effects(self):
        services = APP / "Services"
        runner = mask_csharp((services / "ScriptRunner.cs").read_text("utf-8-sig"), keep_interpolations=True)
        policy = mask_csharp((services / "Scripting/ScriptMonitorPolicy.cs").read_text("utf-8-sig"))
        self.assertEqual(runner.count("new ScriptMonitorPolicy.Progress()"), 1)
        self.assertEqual(runner.count("progress.Observe(present, complete, exitCode is not null, monitorOkWindow, now, timeoutSeconds)"), 1)
        self.assertIn("var absenceConfirmed = _monitorSeen &&", policy)
        self.assertIn("ConfirmedMonitorAbsence(ref _monitorAbsentSince, present, complete, now)", policy)
        self.assertIn("if (present)", policy)
        self.assertIn("if (!previouslyAbsent && _monitorAbsentSince.HasValue) return new(AbsenceStarted: true);", policy)
        self.assertIn("var detectionElapsed = monitorOkWindow ? now - _launcherExitedAt.Value : now;", policy)
        self.assertIn("(!monitorOkWindow || timeoutSeconds <= 0 || now < timeoutSeconds)", policy)
        self.assertIn("internal const double MonitorDetectDeadlineSeconds = 180.0;", policy)
        self.assertIn("if (observation.FirstPresent)", runner)
        self.assertIn("else if (observation.AbsenceConfirmed)", runner)
        self.assertIn("if (observation.AppearanceDeadline)", runner)
        for field in ("_monitorSeen", "_monitorAbsentSince", "_launcherExitedAt"):
            self.assertNotIn(field, runner)
        self.assertNotRegex(policy.replace("MonitorKinds.Process", ""), r"\b(?:ProcessHelper|ProcessLauncher|File|Log|FailureLog|InvokeSafely|TaskCleanupService|CleanupResult)\b")
        program = (ROOT / "tests/RunnerMemoryChecks/Program.cs").read_text("utf-8-sig")
        self.assertIn("var progress = new Yomori.Services.Scripting.ScriptMonitorPolicy.Progress();", program)
        self.assertIn("34, 0).AbsenceConfirmed", program)
        self.assertIn("280, 280).AppearanceDeadline", program)
        self.assertIn("280, 281).AppearanceDeadline", program)

    def test_ok_worker_confirmation_is_probe_only_and_returns_one_handle(self):
        services = APP / "Services"
        confirmation = mask_csharp((services / "Scripting/ScriptLaunchConfirmation.cs").read_text("utf-8-sig"),
                                  keep_interpolations=True)
        runner = mask_csharp((services / "ScriptRunner.cs").read_text("utf-8-sig"), keep_interpolations=True)
        self.assertEqual(runner.count("ScriptLaunchConfirmation.WaitForOkWorker("), 1)
        self.assertEqual(runner.count("FindWorker("), 1)
        self.assertEqual(runner.count("= ProcessLauncher.FindStartedChild;"), 1)
        self.assertIn("() => _stopRequested || step.Cleanup.Failure is not null,", runner)
        self.assertIn("windowDiagnostics.EndObservation, milliseconds => WaitPoll(milliseconds));", runner)
        start = confirmation.index("internal static IMonitoredProcess? WaitForOkWorker(")
        end = confirmation.index("internal static bool ConfirmLaunchSuccess(", start)
        wait = confirmation[start:end]
        self.assertEqual(wait.count("var worker = probe();"), 1)
        self.assertEqual(wait.count("if (worker is not null) return worker;"), 1)
        self.assertIn("while (elapsedSeconds() < LaunchRelayGraceSeconds)", wait)
        self.assertIn("waitPoll(100);", wait)
        self.assertNotRegex(wait, r"\b(?:Dispose|Terminate|TrackProcess|UntrackProcess|Follow|Poll|CleanupForStop|ProcessLauncher)\b")
