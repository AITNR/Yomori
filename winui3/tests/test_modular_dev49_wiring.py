"""Production composition and default test entry points for R17–R22 (no build)."""
import glob
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parent
APP = TESTS.parent / 'src/Yomori.App'


def text(path):
    return path.read_text(encoding='utf-8-sig')


class Dev49Wiring(unittest.TestCase):
    def test_shared_owner_and_effects(self):
        vm = '\n'.join(text(p) for p in (APP / 'ViewModels').glob('MainViewModel*.cs'))
        app = text(APP / 'App.xaml.cs')
        self.assertEqual(app.count('new McpRunPort(owner.Runs,'), 1)
        self.assertNotIn('new MainViewModel.McpStartHost', app)
        for token in ('Runs = new RunSessionOwner(this);', '_calendar = new(_scheduler, CalendarPlans, Runs, this);',
                      '_agentPreflight = new(this);', '_logFeedback = RunLogFeedback.Create(',
                      '_scheduler.DrainAsync(', 'Runs.AuthorizeRemote(batch, session, command.Id)',
                      'runner.TaskExternalLogLineRead +=', '_logFeedback.OnExternalLogLine(session, item)',
                      '_logFeedback.ArchiveChannelLog(channel, commandId, log, captureModelErrors)'):
            self.assertEqual(vm.count(token), 1, token)
        for old in ('StartAdditionalScopeFromMcpAsync', 'DrainCalendarDispatchQueueAsync', '_channelAgentPreflight',
                    'BuildCaptureFindings(', 'SaveCalendarImport(', 'PreviewCalendarImport(', 'class McpStartHost'):
            self.assertNotIn(old, vm)
        self.assertFalse((APP / 'ViewModels/MainViewModel.CalendarDispatch.cs').exists())
        port = text(APP / 'Application/Runs/McpRunPort.cs')
        for call in ('runs.StartCheckedAsync(plan)', 'runs.StartScopeAsync(runs.Batch,', 'runs.Stop(channel, scriptOnly)'):
            self.assertEqual(port.count(call), 1)

    def test_stop_fences_cover_preflight_receipt_and_controller_return(self):
        vm = text(APP / 'ViewModels/MainViewModel.cs')
        owner = text(APP / 'Application/Runs/RunSessionOwner.cs')
        dispatch = text(APP / 'Application/Scheduling/CalendarDispatch.cs')
        daily = text(APP / 'ViewModels/MainViewModel.DailyOrchestration.cs')
        self.assertIn('host.IsRunning || host.StartPending', text(APP / 'Application/Runs/McpQueue.cs'))
        self.assertIn('stopGeneration == Runs.StopGeneration', dispatch)
        self.assertIn('stopGeneration == Runs.StopGeneration', daily)
        self.assertNotIn('static async Task<(string Id, AgentStartGate.Target Target, bool Ready)> ProbeAsync', daily)
        self.assertIn('(!clearsActiveEvidence || _runBatch.PendingCount == 0)', dispatch)
        self.assertIn('RequestStop(run, run.DeferredStopScriptOnly);', owner)
        self.assertIn('session.AwaitingCalendarFailureRecord = !context.MayHaveSent && !session.HasCommand', dispatch)
        self.assertIn('run.AwaitingCalendarFailureRecord && !run.HasCommand && !batch.IsLaunchReserved(run)', owner)
        self.assertLess(vm.index('session.Begin(command.Id,'), vm.index('Runs.ApplyDeferredStop(batch, session)'))
        self.assertIn('if (ReferenceEquals(batch, _runBatch) && !batch.AbortRequested)\n                returnTask = TriggerControllerSessionReturnAsync', vm)
        self.assertIn('if (!runs.CanAdmitRemote(target.Channel)) return false;', text(APP / 'Application/Runs/McpRunPort.cs'))
        self.assertIn('active.Length < RdpNativeLimits.MaxSessions', owner)
        self.assertIn('effects.StartRemote(plan.ToLaunch, validated: !appendOnly)', owner)


    def test_default_runner_links_real_sources(self):
        for project, required in {
            'RunnerMemoryChecks': ('Application/Runs/RunSessionOwner', 'Application/Runs/McpRunPort',
                'Application/Runs/AgentPreflight', 'Services/AgentStartGate.Contracts', 'Models/CalendarLaunchContext',
                'Application/Scheduling/CalendarDispatch', 'Application/Scheduling/CalendarScheduler',
                'Application/Scheduling/CalendarImportCommands', 'Services/CalendarImport', 'Services/CalendarStore',
                'Application/Configuration/MirrorCredentialCommands', 'Application/Feedback/RunLogFeedback'),
            'CalendarV2Checks': ('Application/Scheduling/CalendarScheduler', 'Application/Scheduling/CalendarSchedule'),
        }.items():
            folder = TESTS / project
            root = ET.parse(folder / (project + '.csproj'))
            paths = []
            for item in root.iter('Compile'):
                for part in item.get('Include', '').split(';'):
                    if not part:
                        continue
                    matches = glob.glob(str(folder / part.replace('\\', '/')), recursive=True)
                    self.assertTrue(matches, part)
                    paths.extend(Path(p).resolve() for p in matches)
            self.assertEqual(len(paths), len(set(paths)), project)
            for name in required:
                self.assertEqual(paths.count((APP / (name + '.cs')).resolve()), 1, name)
            main = text(folder / 'Program.cs')
            if project == 'RunnerMemoryChecks':
                for name in ('RunSessionOwnerChecks', 'RunLogFeedbackChecks', 'PageCommandChecks', 'AgentPreflightChecks'):
                    self.assertIn(folder / (name + '.cs'), paths)
                    caller = text(folder / 'RunSessionOwnerChecks.cs') if name == 'AgentPreflightChecks' else main
                    self.assertEqual(caller.count(name + '.Run'), 1)
                self.assertIn('await CheckCalendarAsync();', text(folder / 'RunSessionOwnerChecks.cs'))
            else:
                self.assertIn('CalendarClockCoordinatorChecks.Run(Check);', main)
                self.assertIn('CheckDrainAsync(check).GetAwaiter().GetResult()', text(folder / 'CalendarClockCoordinatorChecks.cs'))
