"""Keep shared decisions on the production path, not in a second UI implementation."""
from pathlib import Path
import unittest

TESTS = Path(__file__).resolve().parent
APP = TESTS.parent / 'src/Yomori.App'


def app(path):
    return (APP / path).read_text(encoding='utf-8-sig')


class ReductionWiring(unittest.TestCase):
    def test_task_creation_and_script_intent(self):
        vm = app('ViewModels/MainViewModel.cs')
        create = vm.split('public void AddTaskToScope()', 1)[1].split('public SubtaskConfig? AddSubtaskToSelectedParent()', 1)[0]
        self.assertEqual(create.count('TaskListEdits.InsertDraft('), 1)
        self.assertNotIn('new TaskConfig', create)
        self.assertEqual(create.count('RefreshChannelScopes();'), 1)
        self.assertIn('!CanEdit', create)
        catalog = app('Views/TasksPage.ScriptCatalog.cs')
        tasks = catalog + app('Views/TasksPage.xaml.cs')
        self.assertEqual(tasks.count('TryCaptureScriptIntent(task, out var intent)'), 3)
        self.assertEqual(tasks.count('LegacyTasks.CaptureDraftIntent(task)'), 1)
        self.assertEqual(tasks.count('LegacyTasks.IsDraftIntentCurrent(task, intent)'), 3)
        self.assertNotIn('CanSetScriptPath(TaskConfig task, string channelId)', catalog)
        checks = (TESTS / 'RunnerMemoryChecks/TaskEditingChecks.cs').read_text(encoding='utf-8-sig')
        self.assertIn('DraftInsertionAndAccess();', checks)

    def test_edit_policy_preserves_entry_contracts(self):
        for path in ('Application/Editing/ApplyTaskToggles.cs', 'Application/Editing/TaskMoves.cs',
                     'ViewModels/MainViewModel.LegacyTasks.cs'):
            self.assertIn('TaskEditPolicy.Live(', app(path))
        self.assertIn('TaskEditPolicy.CanPatch(', app('ViewModels/MainViewModel.McpConfiguration.cs'))
        self.assertIn('Set(() => task.Enabled = from.Enabled)', app('Application/Editing/TaskListEdits.cs'))

    def test_control_port_preserves_underlying_owner(self):
        for path in ('Application/Runs/RunSessionOwner.cs', 'Application/Runs/McpRunPort.cs',
                     'ViewModels/MainViewModel.RunEffects.cs', 'ViewModels/MainViewModel.Codex.cs'):
            self.assertNotIn('CodexObservationGuard.Writer', app(path))
            self.assertIn('IChannelControlLease', app(path))
        self.assertIn('owner) : IChannelControlLease', app('Services/CodexObservationGuard.cs'))
        self.assertIn('run.DispatchOwner is not CodexObservationGuard.Writer parent', app('Services/YomoriMcpServer.Handoff.cs'))
        mouse = app('Services/RelativeMouseController.cs')
        self.assertNotIn('App.ViewModel', mouse)
        for token in ('port.Locked(channelId)', 'port.Server(channelId)', 'port.Target(channelId, server)',
                      'port.Locked(_channelId)', 'port.Server(_channelId)', '!ReferenceEquals(server, _activeServer)'):
            self.assertIn(token, mouse)
        startup = app('App.xaml.cs')
        self.assertLess(startup.index('RelativeMouseController.Instance.Attach('), startup.index('MainWindow = new MainWindow('))

    def test_production_decisions_are_exercised_without_the_window(self):
        runner = TESTS / 'RunnerMemoryChecks'
        project = (runner / 'RunnerMemoryChecks.csproj').read_text(encoding='utf-8-sig').replace('\\', '/')
        for path in ('Application/Skydive/SkyWindowChoices', 'Application/Skydive/SkyTargetSelection',
                     'Application/Configuration/SettingsNetworkCommands', 'Application/Configuration/SettingsMaintenanceCommands',
                     'Application/Runs/RemoteDispatch', 'Services/CodexWindow', 'Services/SurfaceWindowLease', 'Services/FreezeBlur'):
            self.assertEqual(project.count('src/Yomori.App/' + path + '.cs'), 1, path)
        for file, markers in {'RunSessionOwnerChecks': ('await CheckRemoteDispatchAsync();', 'CheckRemoteMonitor();'),
                              'SurfaceMountChecks': ('FreezeBlur.Apply(', 'new SurfaceWindowLease()'),
                              'PageCommandChecks': ('CheckNetworkPlan();', 'CheckMaintenance();'),
                              'SkyAgentLoopbackChecks': ('SkyTargetSelection.Resolve(', 'SkyWindowChoices.MayStart(')}.items():
            checks = (runner / (file + '.cs')).read_text(encoding='utf-8-sig')
            for marker in markers:
                self.assertIn(marker, checks)
        self.assertNotIn('record CodexWindow(', (runner / 'SkyAgentLoopbackChecks.cs').read_text(encoding='utf-8-sig'))
        for page in ('RdpChannelPage', 'RdpMultiViewPage'):
            code = app('Views/' + page + '.xaml.cs')
            self.assertEqual(code.count('FreezeFrameEncoder.Encode('), 1)
            self.assertNotIn('BoxBlur(', code)
        self.assertIn('FreezeBlur.Apply(buffer, width, height, data.Stride)', app('Services/FreezeFrameEncoder.cs'))
