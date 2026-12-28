"""Keep the migrated entry paths single-owner. Execution semantics run in RunnerMemoryChecks."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'src/Yomori.App'


def read(path):
    return path.read_text(encoding='utf-8-sig')


class EntryBoundaryChecks(unittest.TestCase):
    def test_authorized_mcp_start_is_not_a_runtime_or_calendar_lookup(self):
        server = read(APP / 'Services/YomoriMcpServer.cs')
        tasks = server.split('private Task<object> TasksAsync(', 1)[1].split('if (act == "stop")', 1)[0]
        start = tasks.split('if (act == "start")', 1)[1].split('string? filterId', 1)[0]
        self.assertEqual(start.count('_taskStart.Start(args.EffectiveChannel, args.Tasks)'), 1)
        self.assertNotIn('_vm.', start)
        self.assertNotIn('ListRuntimesUnsafe', start)
        self.assertIn('if (result.InvalidSelection) return Err(result.Message);', start)
        for field in ('started', 'isRunning', 'message', 'channels', 'statusText'):
            self.assertIn(field + ' = result.', start)
        case = read(APP / 'Application/Runs/McpTaskStart.cs')
        for forbidden in ('MainViewModel', 'Microsoft.UI', 'TryClaimMany', 'AddDailyScopes', 'App.ViewModel'):
            self.assertNotIn(forbidden, case)
        self.assertEqual(case.count('host.StartBatch(plan)'), 1)
        self.assertEqual(case.count('host.Append(target)'), 1)
        self.assertIn('McpChannelQuery.Match(', case)
        self.assertIn('McpChannelQuery.Match(', server)
        self.assertNotIn('StartFromMcp(', read(APP / 'ViewModels/MainViewModel.McpConfiguration.cs'))

    def test_behavior_checks_link_production_sources_once(self):
        runner = ROOT / 'tests/RunnerMemoryChecks'
        project = read(runner / 'RunnerMemoryChecks.csproj').replace('\\', '/')
        main = read(runner / 'Program.cs')
        for case in ('McpTaskStartChecks', 'SurfaceMountChecks', 'DispatchObservationChecks', 'TaskEditingChecks'):
            self.assertEqual(project.count(f'Include="{case}.cs"'), 1)
            self.assertEqual(main.count(case + '.Run'), 1)
        for name in ('Application/Runs/McpTaskStart', 'Services/SurfaceCoordinator', 'Services/SurfaceState',
                     'Services/SurfaceMountLease', 'Services/IRdpChannelGateway', 'Application/Editing/ApplyTaskToggles'):
            self.assertEqual(project.count(f'Include="../../src/Yomori.App/{name}.cs"'), 1, name)
