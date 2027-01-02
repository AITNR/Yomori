"""Keep the migrated entry paths single-owner. Execution semantics run in RunnerMemoryChecks."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'src/Yomori.App'
HOST = ROOT / 'src/Yomori.Host'


def read(path):
    return path.read_text(encoding='utf-8-sig')


class EntryBoundaryChecks(unittest.TestCase):
    def test_authorized_mcp_start_is_not_a_runtime_or_calendar_lookup(self):
        # RunnerMemoryChecks still exercises the original calendar implementation.
        server = read_csharp(APP / 'Services/YomoriMcpServer.CalendarTasks.cs')
        self.assertIn("!_access.TokenRequired", server)
        self.assertIn("var doc = _calendar.Read();", server)
        self.assertIn("var slots = doc.ResolveForExecution(day, scope.Value);", server)
        self.assertIn("doc.Revision != revision", server)
        self.assertIn("CalendarStepSelection.Select(matches[0], args.ChannelId, args.StepIndices", server)
        self.assertIn("_calendar.Start(day, args.SlotId, revision, args.ChannelId, scope.Value, args.StepIndices, listener)", server)
        self.assertIn("admission.Accepted.Length == 0 && admission.Unconfirmed.Length == 0", server)
        self.assertNotIn("ListRuntimesUnsafe", server)
        self.assertNotIn("_vm.", server)

    def require_host_entry(self, app, program, endpoint, dispatch, write):
        constructor = method(app, 'App')
        self.assertIn('Session = new HostSession(Guid.Empty, queue); PageModels = new HostPageModels(Session);', constructor)
        for legacy in ('new MainViewModel(', 'YomoriMcpServer', 'StartMcpCalendarAsync', 'PreviewMcpCalendar', 'WorkspaceMcp'):
            self.assertNotIn(legacy, app)
        self.assertEqual(program.count('var access = WorkspaceMcp.Configure(args);'), 1)
        self.assertIn('state.McpMode = access == null ? "off" : args.Contains("--allow-mcp-write") ? "write" : "read";', program)
        self.assertEqual(program.count('await using var mcp = access?.Start(state);'), 1)
        configure = method(endpoint, 'Configure')
        self.assertIn('bool write = args.Contains("--allow-mcp-write");', configure)
        self.assertIn('if (!args.Contains("--allow-mcp")) return write ? throw', configure)
        serve = method(endpoint, 'ServeAsync')
        before_rpc, rpc, _ = serve.partition('result = await RpcAsync(doc.RootElement, sky, timeout.Token);')
        self.assertTrue(rpc)
        self.assertIn('!LocalMcpAccess.Accept(', before_rpc)
        self.assertIn('if (_state.McpMode == "off" || !_access.Authorized(request.Headers["Authorization"])) '
                      '{ response.StatusCode = 401; continue; }', before_rpc)
        self.assertIn('await _state.McpAsync(route, args, _write, ct, sky)', method(endpoint, 'RpcAsync'))

        # The tuple return type is outside the shared method() parser's grammar.
        _, signature, body = dispatch.partition(' McpAsync(')
        self.assertTrue(signature)
        body = ' '.join(body.partition('\n    }')[0].split())
        for token in ('await _gate.WaitAsync(ct);', 'if (McpMode == "off") return Fail("revoked");',
                      'write = write && McpMode == "write";', 'if (tool != "yomori_tasks") throw',
                      'if ((channel == null) != (all.ValueKind == JsonValueKind.True)) throw',
                      'if (action is "list" or "preview")', 'doc.ResolveForExecution(day, scope)',
                      'if (!write || action is not ("start" or "disable" or "enable") || string.IsNullOrWhiteSpace(slot)) throw',
                      'var profile = Field("expected_profile");', 'long revision = Number("expected_revision", -1);',
                      'var operation = Id("request_id");', 'q.Finish != SessionFinishModes.Keep',
                      'return Fail("session-finish-denied");',
                      'new Command("start", operation, revision, slot, Name: rule, Channel: channel, Scope: Field("day"), Version: profile)',
                      'var reply = Write(Guid.NewGuid(), command, false);'):
            _, found, body = body.partition(token)
            self.assertTrue(found, token)
        self.assertNotIn('_owner.Start(', dispatch)
        for token in ('if (c.Method == "start" && !_allowLocal && _agent == null && !AllowsScheduledStart(c, automatic))',
                      '(c.Method is "start" or "toggle-queue" or "move-entry") && c.Version != null) && c.Version != _config.Version)',
                      'if (c.Method != "read-notice" && c.Revision != revision)',
                      'case "start":', '_owner.Start(batch, c.Target ?? "", revision, automatic,'):
            _, found, write = write.partition(token)
            self.assertTrue(found, token)

    def test_only_host_admits_authorized_mcp_writes_and_rechecks_permissions(self):
        inputs = dict(app=read_csharp(APP / 'App.xaml.cs'), program=read_csharp(HOST / 'Program.cs'),
                      endpoint=read_csharp(HOST / 'WorkspaceMcp.cs'), dispatch=read_csharp(HOST / 'HostState.Mcp.cs'),
                      write=method(read_csharp(HOST / 'HostState.cs'), 'Write'))
        self.require_host_entry(**inputs)
        for key, old, new in (
            ('app', 'InitializeComponent();', 'new MainViewModel(); InitializeComponent();'),
            ('program', 'access == null ? "off"', 'access == null ? "write"'),
            ('endpoint', '!_access.Authorized(request.Headers["Authorization"])', 'false'),
            ('dispatch', 'write = write && McpMode == "write";', 'write = true;'),
            ('dispatch', 'return Fail("session-finish-denied");', ''),
            ('dispatch', 'Write(Guid.NewGuid(), command, false)', 'Write(Guid.NewGuid(), command, true)'),
            ('write', 'c.Revision != revision', 'false'),
        ):
            with self.subTest(change=old):
                mutated = inputs[key].replace(old, new, 1)
                self.assertNotEqual(mutated, inputs[key])
                with self.assertRaises(AssertionError):
                    self.require_host_entry(**{**inputs, key: mutated})

    def test_mcp_start_and_toggles_resolve_global_indexes_before_scope_checks(self):
        server = read_csharp(APP / 'Services/YomoriMcpServer.CalendarTasks.cs')
        self.assertIn("(args.ChannelId is not null) == (args.AllChannels == true)", server)
        self.assertIn("args.StepIndices is not { Length: 1 } indices", server)
        self.assertIn("if (actual is null)", server) # inherited rule is not editable
        self.assertIn("CalendarEntryRules.CanSetEnabled(queue.Entries, index, enabled)", server)
        self.assertIn("!_calendar.Editable || !SkyListenerCurrent(listener) || !_calendar.Save(doc, revision)", server)
        self.assertNotIn("LegacyQueueQuery", server)
        fixture = read(ROOT / 'tests/RunnerMemoryChecks/McpCalendarTaskRpcChecks.cs')
        for token in ("_calendarStarts == 0", "revision now stale", "remoteListener.Token"):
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
