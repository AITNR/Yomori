"""Keep the migrated entry paths single-owner. Execution semantics run in RunnerMemoryChecks."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'src/Yomori.App'


def read(path):
    return path.read_text(encoding='utf-8-sig')


class EntryBoundaryChecks(unittest.TestCase):
    def test_authorized_mcp_start_is_not_a_runtime_or_calendar_lookup(self):
        server = read(APP / 'Services/YomoriMcpServer.CalendarTasks.cs')
        self.assertIn("!_access.TokenRequired", server)
        self.assertIn("var doc = _calendar.Read();", server)
        self.assertIn("var slots = doc.ResolveForExecution(day, scope.Value);", server)
        self.assertIn("doc.Revision != revision", server)
        self.assertIn("CalendarStepSelection.Select(matches[0], args.ChannelId, args.StepIndices", server)
        self.assertIn("_calendar.Start(day, args.SlotId, revision, args.ChannelId, scope.Value, args.StepIndices, listener)", server)
        self.assertIn("admission.Accepted.Length == 0 && admission.Unconfirmed.Length == 0", server)
        self.assertNotIn("ListRuntimesUnsafe", server)
        self.assertNotIn("_vm.", server)
        app = read(APP / 'App.xaml.cs')
        self.assertIn("owner.StartMcpCalendarAsync, owner.PreviewMcpCalendar", app)

    def test_mcp_start_and_toggles_resolve_global_indexes_before_scope_checks(self):
        server = read(APP / 'Services/YomoriMcpServer.CalendarTasks.cs')
        self.assertIn("(args.ChannelId is not null) == (args.AllChannels == true)", server)
        self.assertIn("args.StepIndices is not { Length: 1 } indices", server)
        self.assertIn("if (actual is null)", server) # inherited rule is not editable
        self.assertIn("CalendarEntryRules.CanSetEnabled(queue.Entries, index, enabled)", server)
        self.assertIn("!_calendar.Editable || !SkyListenerCurrent(listener) || !_calendar.Save(doc, revision)", server)
        self.assertNotIn("LegacyQueueQuery", server)
        fixture = read(ROOT / 'tests/RunnerMemoryChecks/McpCalendarTaskRpcChecks.cs')
        for token in ("_calendarStarts == 0", "后" if False else "revision now stale", "another" if False else "remoteListener.Token"):
            self.assertIn(token, fixture)

    def test_behavior_checks_link_production_sources_once(self):
        runner = ROOT / 'tests/RunnerMemoryChecks'
        project = read(runner / 'RunnerMemoryChecks.csproj').replace('\\', '/')
        main = read(runner / 'Program.cs')
        for case in ('McpTaskStartChecks', 'SurfaceMountChecks', 'DispatchObservationChecks', 'TaskEditingChecks'):
            self.assertEqual(project.count(f'Include="{case}.cs"'), 1)
            self.assertEqual(main.count(case + '.Run'), 1)
        for name in ('Models/CalendarStepSelection', 'Services/SurfaceCoordinator', 'Services/SurfaceState',
                     'Application/Runs/McpLiveRuns',
                     'Services/SurfaceMountLease', 'Services/IRdpChannelGateway', 'Models/CalendarEntryRules'):
            self.assertEqual(project.count(f'Include="../../src/Yomori.App/{name}.cs"'), 1, name)
