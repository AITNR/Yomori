"""Offline contracts between the independently built desktop, Host, Bridge and Web entry points."""
import json
from pathlib import Path
import re
import shlex
import unittest

from _csharp_checks import method, read_csharp


TESTS = Path(__file__).resolve().parent
SRC = TESTS.parent / "src"


def source(project, filename="Program.cs", *, observation=False, web_input=False):
    symbols = None
    if project == "WebBridge" and filename == "Program.cs":
        symbols = {"YOMORI_WEB_OBSERVATION_VERIFIED": observation, "YOMORI_WEB_INPUT_VERIFIED": web_input}
    return read_csharp(SRC / ("Yomori." + project) / filename, symbols=symbols)


class RemoteWebStartup(unittest.TestCase):
    def test_media_projection_requires_the_trusted_composition(self):
        for observation, web_input in ((False, False), (True, False), (True, True)):
            with self.subTest(observation=observation, web_input=web_input):
                bridge = source("WebBridge", observation=observation, web_input=web_input)
                creation = bridge.split("ObservationComposition.TryCreateAsync(", 1)[1].split(");", 1)[0]
                self.assertEqual([part.strip() for part in creation.split(",")],
                                 ["control", "serverDirectory", "stop.Token", str(observation).lower(), str(web_input).lower()])
                bind = bridge.index("if (observation != null) bridge.BindMedia(observation);")
                self.assertLess(bridge.index("observation?.RunAsync("), bind)
                self.assertLess(bind, bridge.index("bridge.RunAsync("))

    def test_host_access_requires_explicit_desktop_choice_and_web_role(self):
        dialog = method(source("App", "Views/SettingsPage.Host.cs"), "RequestHostPermissionsAsync")
        choices = method(source("App", "Views/SettingsPage.Lan.cs"), "AddLanGrantOptions")
        self.assertIn("var boxes = new Dictionary<string, ToggleSwitch>()", dialog)
        self.assertIn("AddLanGrantOptions(panel, boxes)", dialog)
        self.assertEqual(choices.count('Add("web",'), 1)
        self.assertNotIn("IsOn = true", choices)
        self.assertLess(dialog.index("ContentDialogResult.Primary"), dialog.index("var grants = boxes.Where"))
        self.assertIn('boxes.Where(pair => pair.Value.IsOn).Select(pair => "--allow-" + pair.Key).ToArray()', dialog)
        self.assertIn("var consent = App.Session.PermissionReview;", dialog)
        self.assertIn('await vm.AuthorizeAsync(grants, vm.CaptureMcpUiSnapshot().Port, '
                      'On("mcp") ? secret.Password : null, consent);', dialog)
        settings = source("App", "ViewModels/HostPageModels.Settings.Network.cs")
        # Explicit interface implementations have no access modifier for method() to match.
        authorize = settings.partition(" ISettingsPage.AuthorizeAsync(")[2].partition("\n    }")[0]
        self.assertIn('bool mcp = grants.Contains("--allow-mcp");', authorize)
        self.assertEqual(authorize.count("_session.Start"), 2)
        self.assertIn("if (mcp) await _session.StartWithMcpAsync(grants, port, token!, consent); "
                      "else await _session.StartAsync(grants: grants, ct: consent);", " ".join(authorize.split()))
        session = source("App", "ViewModels/HostSession.cs")
        self.assertIn("StartCoreAsync(allowLaunch, grants, null, ct);", session)
        self.assertIn("StartApprovedMcpAsync(grants, new McpGrant(port, token), ct);", session)
        approved = method(source("App", "ViewModels/HostSession.Emergency.cs"), "StartApprovedMcpAsync")
        self.assertIn("CreateLinkedTokenSource(ct, PermissionReview)", approved)
        self.assertIn("await StartCoreAsync(true, grants, mcp, review.Token)", approved)
        start = method(session, "StartCoreAsync")
        self.assertIn("var options = grants?.ToArray() ?? []", start)
        self.assertIn("endpoint.AttachAsync(allowLaunch, options, mcp, token)", start)
        self.assertTrue(start.endswith("}, ct);"), "StartCoreAsync must forward cancellation to SerializedAsync")
        windows = source("App", "ViewModels/HostSession.Windows.cs")
        launch = method(source("App", "ViewModels/HostSession.Launch.cs"), "LaunchInfo")
        self.assertIn("LaunchInfo(_server, _id, grants, mcp)", windows)
        self.assertLess(windows.index("LaunchInfo(_server, _id, grants, mcp)"), windows.index("Process.Start(info)"))
        self.assertIn("ValidateGrants(grants, mcp)", launch)
        self.assertIn("foreach (var grant in grants) start.ArgumentList.Add(grant)", launch)
        self.assertNotIn('"--allow-web"', launch)
        self.assertIn('start.Environment["YOMORI_WORKSPACE_MCP_TOKEN"] = mcp.Token;', launch)
        # The fixed arguments and the grant loop are the only command-line writes.
        self.assertIn('ArgumentList = { "--workspace", id.ToString("N"), "--tray" }', launch)
        self.assertEqual(launch.count("ArgumentList"), 2)
        self.assertNotIn("Arguments", launch)
        host = source("Host")
        self.assertIn('"--allow-web"', host.split('Console.Error.WriteLine', 1)[0])
        self.assertIn('if (args.Contains("--allow-web")) peerImages.AddRange(webImages)', host)
        self.assertIn('"webbridge", "Yomori.WebBridge.exe"', host)
        self.assertIn('isWebBridge ? hello.Role != "web-readonly" : hello.Role != "control"', host)
        self.assertIn('state.DispatchAsync(request, peer, token, hello.Role == "web-readonly")', host)
        dispatch = method(source("Host", "HostState.cs"), "DispatchAsync")
        self.assertTrue(dispatch.startswith('if (webReadOnly '), "Read-only gate must precede shortcuts")
        denial = dispatch.index('return Failure(request.Id, "denied", "web"')
        for shortcut in ('ValidLiveEnvelope(', 'IsMirrorRequest(', 'ManualAsync('):
            self.assertLess(denial, dispatch.index(shortcut))

    def test_web_commands_have_only_their_method_specific_fields(self):
        host = source('Host', 'HostState.cs')
        dispatch = method(host, 'DispatchAsync')
        self.assertTrue(dispatch.startswith('if (webReadOnly && !IsWebReadCommand(request.Command)) return Failure('))
        validator = method(host, 'IsWebReadCommand')
        # Compare the whole Command against the permitted record for each method.
        # This also rejects additional protocol fields until deliberately admitted.
        fields = {
            'health': (), 'snapshot': ('Offset',), 'changes': ('After',),
            'history': ('Offset',), 'activity': ('Target', 'Offset'),
        }
        branches = dict(re.findall(r'"([\w.-]+)" => (.*?)(?=, (?:"|_ =>))', validator))
        self.assertEqual(set(branches), set(fields))
        self.assertEqual(validator.count('=>'), len(fields) + 1)
        self.assertTrue(validator.endswith('_ => false };'))
        for name, allowed in fields.items():
            with self.subTest(method=name):
                checks = branches[name].split(' && ')
                args = ''.join(f', {field}: command.{field}' for field in allowed)
                self.assertEqual(checks.pop(), f'command == new Command("{name}"{args})')
                required = ['command.Offset >= 0'] if 'Offset' in allowed else []
                if name == 'changes':
                    required.extend(['command.After is { Epoch: var epoch, Sequence: >= 0 }', 'epoch != Guid.Empty'])
                if name == 'activity':
                    required.extend(['!string.IsNullOrWhiteSpace(command.Target)', 'command.Target.Length <= 160'])
                self.assertCountEqual(checks, required)

    def test_bridge_uses_the_complete_snapshot_before_channel_projection(self):
        host = source("WebBridge", "HostReadBridge.cs")
        read = method(host, "ReadAsync")
        self.assertIn('request.Method == "snapshot"', read)
        self.assertIn('await ReadSnapshotAsync(grant, ct)', read)
        self.assertNotIn('new Command("snapshot"', read)
        self.assertLess(read.index('snapshot.Position.Epoch != request.Epoch'), read.index('Snapshot: snapshot'))
        projection = method(host, "ReadSnapshotAsync")
        self.assertLess(projection.index('await _client.ReadSnapshotAsync(ct)'), projection.index('WebProjection.Snapshot('))

    def test_bridge_accepts_the_desktop_control_arguments(self):
        # This method's tuple return type is outside _csharp_checks.method's grammar.
        desktop = source("Lan", "LanDesktop.cs").split(' BridgeLaunch(Guid workspace)', 1)[1].split('public static async', 1)[0]
        parser = source("WebBridge").split('static bool TryRead(', 1)[1]
        expected = {"--parent", "--lan-control"}
        self.assertEqual(set(re.findall(r'"(--[\w-]+)"', desktop)), expected)
        self.assertEqual(set(re.findall(r'TryGetValue\("(--[\w-]+)"', parser)), expected)
        self.assertIn('args.Length != 4', parser)
        self.assertIn('LanControl.ConnectAsync(lanPipe, parentPid)', source("WebBridge"))

    def test_web_arguments_match_producer_consumer_and_test_fixture(self):
        start = source("WebBridge").split('static Process StartWeb(', 1)[1]
        parser = source("Web").split('static bool TryRead(', 1)[1]
        produced = re.findall(r'ArgumentList.Add\("(--[\w-]+)"\)', start)
        consumed = set(re.findall(r'TryGetValue\("(--[\w-]+)"', parser))
        settings = json.loads((TESTS / "WebApiChecks/Properties/launchSettings.json").read_text('utf-8'))
        fixture = shlex.split(settings['profiles']['WebApiChecks']['commandLineArgs'])[::2]
        self.assertCountEqual(produced, fixture)
        self.assertEqual(set(produced), consumed)
        self.assertIn('options.Epoch', start)

    def test_web_starts_before_desktop_ready_and_after_host_epoch_check(self):
        bridge = source("WebBridge")
        host = source("WebBridge", "HostReadBridge.cs")
        self.assertIn('reply.Position.Epoch == expectedEpoch', host)
        self.assertLess(bridge.index('bridge.IsHostReadyAsync(control.Options.Epoch'), bridge.index('StartWeb('))
        self.assertLess(bridge.index('bridge.WebReady.WaitAsync('), bridge.index('control.ReadyAsync(null'))
        self.assertIn('web.WaitForExitAsync(', bridge)
        server = source("WebBridge", "BridgeServer.cs")
        self.assertIn('request.Method == "ready"', server)
        ready = server.split('request.Method == "ready"', 1)[1].split('_webReady.TrySetResult(true)', 1)
        self.assertEqual(len(ready), 2)
        self.assertIn('request.Epoch != _control.Options.Epoch', ready[0])
        self.assertIn('IsHostReadyAsync(request.Epoch', ready[0])
        web = source("Web")
        self.assertLess(web.index('await app.StartAsync('), web.index('"ready"', web.index('var readyResponse')))


if __name__ == "__main__":
    unittest.main()
