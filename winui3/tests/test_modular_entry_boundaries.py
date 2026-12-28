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

    def test_mcp_start_and_toggles_resolve_global_indexes_before_scope_checks(self):
        server = read(APP / 'Services/YomoriMcpServer.cs')
        action = server.split('if (act is "enable" or "disable")', 1)[1].split('if (act != "list")', 1)[0]
        self.assertIn('_queue.Toggle(q, filterId, act == "enable")', action)
        self.assertIn('if (hit is null) return Err(error!);', action)
        tasks = server.split('private Task<object> TasksAsync(', 1)[1].split('private static object BrowseReply', 1)[0]
        for forbidden in ('_vm.', 'ListRuntimesUnsafe', 'hit.Enabled =', 'FlushAutoSave', 'TaskConfig'):
            self.assertNotIn(forbidden, tasks)
        for call in ('_queue.Resolve(', '_queue.Read(', '_queue.Stop(', 'BrowseTaskRows(summary)'):
            self.assertIn(call, tasks)
        queue = read(APP / 'Application/Runs/McpQueue.cs')
        self.assertIn('LegacyQueueQuery.Find(candidates, query, channel)', queue)
        self.assertLess(queue.index('if (previous != enabled)'), queue.index('editor.Apply('))
        self.assertIn('if (!result.Succeeded) return (null,', queue)
        self.assertIn('McpQueueUsesOwnerTransaction();', read(ROOT / 'tests/RunnerMemoryChecks/TaskEditingChecks.cs'))
        case = read(APP / 'Application/Runs/McpTaskStart.cs')
        self.assertIn('var candidates = LegacyQueueQuery.Ordinary(host.ConfiguredTasks).ToArray();', case)
        self.assertIn('LegacyQueueQuery.Find(candidates, q, channelId)', case)
        self.assertLess(case.index('if (hit is null) return Invalid('), case.index('host.SaveConfig();'))

    def test_behavior_checks_link_production_sources_once(self):
        runner = ROOT / 'tests/RunnerMemoryChecks'
        project = read(runner / 'RunnerMemoryChecks.csproj').replace('\\', '/')
        main = read(runner / 'Program.cs')
        for case in ('McpTaskStartChecks', 'SurfaceMountChecks', 'DispatchObservationChecks', 'TaskEditingChecks'):
            self.assertEqual(project.count(f'Include="{case}.cs"'), 1)
            self.assertEqual(main.count(case + '.Run'), 1)
        for name in ('Application/Runs/McpTaskStart', 'Services/SurfaceCoordinator', 'Services/SurfaceState',
                     'Application/Runs/McpQueue',
                     'Services/SurfaceMountLease', 'Services/IRdpChannelGateway', 'Application/Editing/ApplyTaskToggles'):
            self.assertEqual(project.count(f'Include="../../src/Yomori.App/{name}.cs"'), 1, name)
