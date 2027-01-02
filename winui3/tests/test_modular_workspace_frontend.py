"""S7 source boundaries. Run with python -B -m unittest test_modular_workspace_frontend.

These checks inspect the original pages and their Host bindings. They do not
launch Yomori or exercise Windows, the credential manager, a display or an agent.
"""
from pathlib import Path
import re
import unittest

from _csharp_checks import _active, method, read_csharp
from test_modular_host_delivery import check_workspace_entry


SRC = Path(__file__).resolve().parents[1] / "src"
APP = SRC / "Yomori.App"
VIEWS = APP / "Views"
HOST = SRC / "Yomori.Host"
VM = APP / "ViewModels"
WEB_BUILDS = (
    ("normal", False, False, "default"),
    ("observation", True, False, "new(true, false)"),
    ("input", True, True, "new(true, true)"),
)


def web_symbols(observation, web_input):
    return {"YOMORI_WEB_OBSERVATION_VERIFIED": observation, "YOMORI_WEB_INPUT_VERIFIED": web_input}


def model(name):
    return read_csharp(VM / ("HostPageModels." + name + ".cs"))


def view(name):
    return read_csharp(VIEWS / (name + ".cs"))


class WorkspaceFrontend(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = read_csharp(APP / "App.xaml.cs")
        cls.session = read_csharp(VM / "HostSession.cs")
        cls.commands = read_csharp(VM / "HostSession.Commands.cs")
        cls.host = read_csharp(HOST / "HostState.cs")

    def ordered(self, code, *parts):
        offset = 0
        for part in parts:
            start = code.find(part, offset)
            self.assertGreaterEqual(start, 0, f"missing or out of order: {part}")
            offset = start + len(part)

    def test_only_original_main_window_and_one_session_are_composed(self):
        check_workspace_entry(method(read_csharp(APP / 'Program.cs'), 'Run'))
        self.ordered(method(self.app, 'App'), 'UnhandledException +=', 'Session = new HostSession(Guid.Empty, queue)',
                     'new HostPageModels(Session)', 'new HomePageModel(PageModels, BooleanSettings)', 'InitializeComponent()')
        self.ordered(self.app, 'protected override void OnLaunched(', 'var window = new MainWindow();',
                     'MainWindow = window;', '_instance.StartListener(', 'window.Activate();')
        for prop in ('Shell', 'TaskPage', 'Settings', 'Channels', 'Calendar', 'Logs', 'Stats', 'Wizard',
                     'NotificationDetails', 'Renderer', 'Capture', 'SurfaceCell', 'RemoteChannel', 'MultiView'):
            self.assertIn(f' {prop} => PageModels;', self.app)
        self.assertNotRegex(self.app, r'\b(?:MainViewModel|ConfigSaveCoordinator|RunSessionOwner|StartListeners)\b')
        self.ordered(method(self.app, 'OnClosed'), 'Session.Changed -=', 'PageModels.DetachSession()',
                     'await Session.DisposeAsync()')
        windows = []
        for path in APP.rglob('*.cs'):
            if {'obj', 'bin'}.intersection(path.relative_to(APP).parts):
                continue
            code = path.read_text('utf-8-sig')
            if not re.search(r'WorkspaceWindow|\bnew\s+(?:[\w.]+\.)?(?:MainWindow|MainViewModel)\s*\(', code):
                continue
            code = read_csharp(path, keep_literals=False)
            self.assertIsNone(re.search(r'\bWorkspaceWindow\b|\bnew\s+(?:[\w.]+\.)?MainViewModel\s*\(', code), path.name)
            windows.extend([path] * len(re.findall(r'\bnew\s+(?:[\w.]+\.)?MainWindow\s*\(', code)))
        self.assertEqual(windows, [APP / 'App.xaml.cs'])

    def test_dedicated_modes_and_graphics_probe_do_not_open_a_desktop(self):
        run = method(read_csharp(APP / 'Program.cs'), 'Run')
        self.ordered(run, 'StartupRouting.IsModelWorker(', 'args is ["--install-mcp-defaults"]',
                     'AgentAutoDeploy.IsInvocation(args)', 'RdpDiagnoseCli.IsInvocation(args)',
                     'StartupRouting.IsLegacyAgent(args)', 'StartupRouting.IsRdpHost(args)',
                     'StartupRouting.IsGraphicsProbe(args)', 'StartupRouting.TryParseDesktop(',
                     'Environment.ExitCode = 2; return;', 'if (desktop || graphics)',
                     'if (!RdpSessionService.IsElevated)', 'Environment.ExitCode = 3;', 'return;',
                     'if (graphics && probe >= 0)', 'CheckEmbeddedFrame(EmbedVmArgs)', 'return;',
                     'new SingleInstance()', 'Application.Start(', 'return;', 'FailureLog.Configure(',
                     'TaskLogModelWorker.Run(args)', 'if (agent)', 'return;', 'if (installMcp)',
                     'TryInstallMcpDefaults()', 'return;', 'RdpHostMain.Run(args)',
                     'AgentAutoDeploy.Run()', 'RdpDiagnoseCli.Run()')
        self.assertNotRegex(run, r'WorkspaceLaunchStore|MainViewModel|--legacy-ui')

    def test_old_links_must_match_binding_epoch_and_batch_before_navigation(self):
        body = method(self.app, 'ActivateAsync')
        self.ordered(body, 'if (intent.Legacy) PageModels.ShowMessage(',
                     'await HostMigration.ResolveAsync(root, intent.Workspace, ct)', 'id != intent.Workspace', 'return;',
                     'Session.Bind(id.Value)', 'requested != Session.WorkspaceId',
                     '!await HostMigration.MatchesAsync(requested, ct)', 'return;',
                     'Session.StartAsync(allowLaunch: intent.Workspace == null, ct: ct)',
                     'new Command("activity", Target: run)', 'reply.Position.Epoch != epoch',
                     'Session.Current?.Position.Epoch != epoch', 'reply.Run?.Batch != run', 'return;',
                     'MainWindow?.ActivateRun(run)')
        self.assertNotRegex(body, r'SetDefault\(|GetOrCreate\(|SendAsync\(|--allow-|StartWithMcpAsync')

    def test_host_launch_is_paired_and_permissions_are_explicit(self):
        endpoint = read_csharp(VM / 'HostSession.Windows.cs')
        self.ordered(endpoint, 'if (PipeExists() || !allowLaunch) return await AttachExistingAsync(',
                     'await AcquireAsync(ct)', 'if (PipeExists() || !LockAvailable(false))',
                     'if (!WorkspaceLaunchStore.Matches(_id))', 'ProductVersion != LocalPipe.Build',
                     'LaunchInfo(_server, _id, grants, mcp)', 'Process.Start(info)')
        self.ordered(method(self.session, 'StartCoreAsync'), 'var options = grants?.ToArray() ?? [];',
                     'ValidateGrants(options, mcp)', 'await endpoint.AttachAsync(allowLaunch, options, mcp, token)')
        source = read_csharp(VM / 'HostSession.Launch.cs')
        launch = method(source, 'LaunchInfo')
        self.ordered(launch, 'ValidateGrants(grants, mcp)', 'Path.Combine(server, "Yomori.Host.exe")',
                     'UseShellExecute = false', 'ArgumentList = { "--workspace", id.ToString("N"), "--tray" }',
                     'foreach (var grant in grants) start.ArgumentList.Add(grant);',
                     'start.Environment.Remove("YOMORI_WORKSPACE_MCP_PORT")',
                     'start.Environment.Remove("YOMORI_WORKSPACE_MCP_TOKEN")', 'if (mcp != null)')
        self.assertNotIn('--allow-', launch)
        grants = method(source, 'ValidateGrants')
        for flag in ('local', 'agent', 'agent-replay', 'shots', 'agent-repair', 'session-finish', 'replay',
                     'auto-connect', 'graphics', 'input', 'desktop', 'mcp', 'mcp-write', 'web', 'web-tasks',
                     'web-observation', 'web-input'):
            self.assertIn(f'"--allow-{flag}"', grants)
        for condition in ('!Has("--allow-web") && (Has("--allow-web-tasks") || Has("--allow-web-observation"))',
                          'Has("--allow-web-input") && !Has("--allow-web-observation")'):
            self.assertIn(condition, grants)

    def assert_workspace_partial(self, path, code):
        owners = {
            "tasks": "TaskEditorControl TaskEditHistory",
            "schedule": "CalendarStore CalendarScheduler CalendarDispatch CalendarCoordinator",
            "scripts": "ScriptPackageService ScriptPackageInstall ScriptPackageTransfer MirrorChyanUpdate",
            "environment": "AgentPreflight AgentAutoStartTask ChannelAgentDeployment AgentSessionServer RdpCredentialStore",
            "execution": "RunSessionOwner RunBatch ScriptRunner RemoteDispatch AgentSessionGateway",
            "desktop": "RdpSessionService RdpEmbeddedClient RemoteMstscaxSurface RdpHostMain",
            "feedback": "RuntimeStatsManager NotificationService TaskLogModel RawLogArchive ExternalLogPipeline",
            "application": "ConfigManager ConfigSaveCoordinator MainViewModel AppPaths UpdateService TelemetryService InitWizardState",
            "control": "YomoriMcpServer CodexSessionCoordinator LocalMcpAccess AgentSessionManager",
        }
        # The task model edits detached drafts. Only the session journal and launch
        # lock write to disk. The original pages may open folders or the login URI.
        if path.name != 'HostPageModels.Tasks.cs':
            owners['tasks'] += ' TaskLibrarySession CalendarEditor'
        if path.name == 'SettingsPage.Host.cs':
            code = code.replace('UpdateService.OpenUrl(UpdateService.RepoUrl + "")', '')
        if path.name == 'HostPageModels.Tasks.Scripts.cs':
            code = code.replace('ProcessHelper.SnapshotProcesses()', '')
        if path.name == 'HostSession.Pending.cs':
            code = code.replace('File.Move(temp, path, overwrite: pending.Accepted)', '')
            code = code.replace('File.Delete(temp)', '').replace('File.Delete(IndexPath)', '')
        if path.name == 'HostSession.Launch.cs':
            code = code.replace('Directory.CreateDirectory(path)', '')
        if path.name not in ('HostSession.Windows.cs', 'HostSession.Pending.cs'):
            owners['application'] += ' FileStream'
        forbidden = re.compile(r'\b(?:' + '|'.join(' '.join(owners.values()).split()) + r')\b|'
                               r'\bApp\s*\.\s*ViewModel\b|'
                               r'\b(?:File|Directory|Registry|FileInfo|DirectoryInfo)\s*\.\s*'
                               r'(?:Write\w*|Append\w*|Create\w*|Delete|Move|Replace|Copy|OpenWrite|Set\w*)\b|'
                               r'\b(?:StreamWriter|HttpClient|ProcessHelper|CredWriteW|CredDeleteW|SendInput)\b')
        hits = sorted({m.group() for m in forbidden.finditer(code)})
        self.assertEqual(hits, [], f'{path.name}: {hits}')
        starts = re.findall(r'\bProcess\s*\.\s*Start\s*\(([^;]+)\)', code)
        if path.name == 'HostSession.Windows.cs':
            self.assertEqual(len(starts), 1)
            self.assertIn('Process.Start(info)', code)
        elif path.name in ('HostPageModels.ShellPreferences.cs', 'HostPageModels.Settings.Network.cs',
                           'HostPageModels.Tasks.Scripts.cs', 'HostPageModels.Channels.Commands.cs', 'HostPageModels.Sky.cs'):
            self.assertEqual(len(starts), 1)
            self.assertRegex(starts[0], r'^new (?:System\.Diagnostics\.)?ProcessStartInfo\((?:path|folder|uri\.AbsoluteUri)\) '
                                       r'\{ UseShellExecute = true \}$')
        else:
            self.assertFalse(starts, path.name)

    def test_all_frontend_partials_exclude_local_business_owners_and_writes(self):
        files = {path for folder, pattern in ((VM, 'Host*.cs'), (VIEWS, '*.Host.cs'), (VIEWS, 'Workspace*.cs'),
                                               (VIEWS, 'SettingsPage.Lan*.cs'), (APP / 'Services', 'LanMediaHost.cs'))
                 for path in folder.glob(pattern) if not path.name.startswith('WorkspaceWindow')}
        for path in (VM / 'HostSession.cs', VM / 'HostPageModels.cs', VIEWS / 'WorkspaceTile.cs',
                     VIEWS / 'MainWindow.Host.cs', VIEWS / 'SettingsPage.Host.cs', APP / 'Services/LanMediaHost.cs'):
            self.assertIn(path, files)
        for path in sorted(files):
            modes = WEB_BUILDS if '#if' in path.read_text('utf-8-sig') else WEB_BUILDS[:1]
            for mode, observation, web_input, _ in modes:
                with self.subTest(path=path.name, mode=mode):
                    code = read_csharp(path, keep_literals=False, symbols=web_symbols(observation, web_input))
                    self.assert_workspace_partial(path, code)

    def test_lan_media_package_requires_observation_before_input(self):
        path = APP / 'Services/LanMediaHost.cs'
        # The project rejects input alone. The source must also stay closed if given only that symbol.
        for mode, observation, web_input, expected in (*WEB_BUILDS, ("input-only", False, True, "default")):
            with self.subTest(mode=mode):
                code = read_csharp(path, keep_literals=False, symbols=web_symbols(observation, web_input))
                packages = re.findall(r'\bLanMediaAccess\s+Package\s*=>\s*([^;]+);', code)
                self.assertEqual(packages, [expected])

    def test_workspace_rejects_local_actions_in_each_conditional_branch(self):
        fixture = """#if YOMORI_WEB_OBSERVATION_VERIFIED && YOMORI_WEB_INPUT_VERIFIED
SendInput();
#elif YOMORI_WEB_OBSERVATION_VERIFIED
File.Delete(path);
#else
CalendarStore.Read();
#endif"""
        actions = ('CalendarStore', 'File.Delete', 'SendInput')
        for (mode, observation, web_input, _), action in zip(WEB_BUILDS, actions, strict=True):
            with self.subTest(mode=mode):
                code = _active(fixture, web_symbols(observation, web_input))
                with self.assertRaisesRegex(AssertionError, re.escape(action)):
                    self.assert_workspace_partial(Path('WorkspaceProbe.cs'), code)

    def test_unknown_fixture_conditions_fail_even_in_inactive_branches(self):
        for condition, symbols in (("A && B", None), ("A && B", {"A": False}), ("A && B", {"A && B": True}),
                                   ("A && B", {"A": True, "B": 1}), ("A || B", {"A": True, "B": False}),
                                   ("false &&", {})):
            with self.subTest(condition=condition, symbols=symbols), self.assertRaisesRegex(AssertionError, "Unknown C#"):
                _active(f"#if true\nfirst\n#elif {condition}\nsecond\n#endif", symbols)

    def test_nine_domain_routes_have_host_or_projection_entry_points(self):
        routes = {
            'tasks': (model('Tasks'), ['_session.QueryAsync(new("task-editor"', 'TaskWriteAsync(basis, new("task-edit"',
                                       '_session.SendForEpochAsync(command, basis.Epoch)']),
            'schedule': (model('Tasks.Preview'), ['_session.QueryAsync(new("preflight"', '_session.SendForEpochAsync(new("start"']),
            'scripts': (model('Tasks.Packages'), ['"package-check" : "package-install"', 'SendForEpochAsync(command, basis.Epoch)']),
            'environment': (model('Channels.Commands'), ['new Command("inspect-agent"', 'ChannelSendAsync(view, new("repair-agent"']),
            'execution': (model('ShellCommands'), ['_session.SendForEpochAsync(check with { Method = "start"', 'ShellControlAsync("stop"']),
            'desktop': (model('Graphics.Commands'), ['GraphicsSendAsync(new("surface-connect"', 'GraphicsSendAsync(new("surface-close"']),
            'feedback': (model('History') + model('HistoryStats'), ['reader.RowsAsync(new("stats-page"', 'reader.RowsAsync(new("script-lines"']),
            'application': (model('Settings'), ['SendSettingsAsync(basis, new("profile"', '_session.SendForEpochAsync(command, basis.Position.Epoch)']),
            'control': (view('WorkspaceTile'), ['Intent("sky-review")', '_client.SendAsync(request, Epoch, ct)', 'new Command("manual-input"']),
        }
        for domain, (source, calls) in routes.items():
            with self.subTest(domain=domain):
                for call in calls:
                    self.assertIn(call, source, f'{domain}: {call}')
        self.ordered(model('ShellCommands'), 'await _session.QueryAsync(check)', 'if (!Valid()',
                     'reply.Position.Epoch != basis.Position.Epoch', 'Method = "start"')
        self.ordered(model('Sky'), 'await VerifyAsync(token)', 'StartWorkspaceAsync(basis.Workspace, token)',
                     'Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)')
        self.assertIn('_session.SendForEpochAsync(new Command("complete-wizard"', model('Wizard'))

    def test_disconnect_preserves_drafts_and_uncertain_operations_without_replay(self):
        offline = method(self.session, 'Offline')
        self.assertIn('Publish(new(Current, false, message, autoExit && !HasDrafts && !HasPending))', offline)
        self.assertNotRegex(offline, r'ClearPending|_drafts|_pending\s*=|LaunchAsync|SendAsync|RefreshAsync')
        self.assertIn('!state.Online || state.View == null || _lifetime.IsCancellationRequested',
                      method(self.commands, 'RequireOnline'))
        send = method(self.commands, 'SendForEpochAsync')
        self.ordered(send, 'RequireOnline().Position.Epoch != epoch', 'SerializedAsync(', 'var view = RequireOnline();',
                     'view.Position.Epoch != epoch', 'Validate(command, view)', 'if (durable)',
                     'Endpoint.Journal.Save(pending);', '_pending = pending;', 'var reply = await ExchangeAsync(',
                     'Endpoint.Journal.Save(_pending);', 'reply.Error?.MayHaveApplied == false',
                     'await RefreshCoreAsync(token, epoch)', 'Offline(Explain(error))')
        self.assertEqual(send.count('var reply = await ExchangeAsync('), 1)
        self.assertIn('HasPending && !ReadOnly(c.Method) && !DuringRecovery(c)', method(self.commands, 'Validate'))
        for action in ('limit-mcp', 'revoke-mcp'):
            self.assertIn(f'"{action}"', model('Settings.Network'))
        self.assertNotIn('SendForEpochAsync', method(self.session, 'PollAsync'))

    def test_channel_draft_waits_for_ack_and_cannot_cross_host_epochs(self):
        page = model('Channels')
        self.ordered(page, 'private bool ChannelSame(', '_session.Connected', 'basis.Position.Epoch == now.Position.Epoch',
                     'basis.Revision == now.Revision', 'basis.Profile?.Version == now.Profile?.Version')
        self.assertIn('if (_channelDrafts.ContainsKey(row)) continue;', page)
        self.assertIn('_session.SetDraft("channels.editor", _channelDrafts.Count != 0)', page)
        commands = model('Channels.Commands')
        self.ordered(method(commands, 'ChannelSendAsync'), 'if (!ChannelSame(view))',
                     'await _session.SendForEpochAsync(command, view.Position.Epoch)', 'reply.Error != null',
                     '!_session.Connected', 'reply.Position.Epoch != view.Position.Epoch', 'return reply;')
        self.ordered(method(commands, 'ChannelSaveCoreAsync'), '_channelDrafts.TryGetValue(row, out var basis)',
                     '!ChannelSame(basis)', 'await ChannelSendAsync(', '_channelDrafts.Remove(row)')

    def test_input_recovery_has_its_own_confirmation_and_never_replays(self):
        body = method(view('MainWindow.Host'), 'CheckInterruptedOperationAsync')
        self.ordered(body, 'var epoch = basis.Position.Epoch;', 'await App.Session.QueryPendingAsync()',
                     'record.Position.Epoch != epoch', 'Code: "uncertain"', 'fault.Stage == "process-observation"',
                     'App.Session.Current.Unresolved != op', 'fault.Stage == "input-recovery"',
                     '远端所有按键和鼠标按钮均已释放', '请勿重发输入', 'Title = input ?', 'PrimaryButtonText = input ?',
                     'DefaultButton = ContentDialogButton.Close', 'await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary',
                     'App.Session.Current?.Unresolved != op', 'App.Session.Current.Position.Epoch != epoch',
                     'new("acknowledge-interruption", op, Target: record.Run?.Batch, Enabled: true), epoch',
                     'result.Error?.Message', '原操作结果仍未知')
        self.assertEqual(body.count('SendForEpochAsync('), 1)
        self.assertNotRegex(body, r'ClearDrafts|DiscardAsync|StartAsync|"resume"|"manual-input"')

    def test_mirror_credential_only_uses_ephemeral_paired_host_path(self):
        source = model('Settings.Network')
        edit = method(source, 'ConfirmSettingsRequestAsync')
        self.ordered(edit, 'new("mirror-credential-prompt")', 'ticket == Guid.Empty',
                     '!SettingsSame(now) || !await confirm() || !SettingsSame(now)',
                     'new("mirror-credential", Instance: ticket, Enabled: save, MirrorCredential: value)')
        self.assertNotRegex(edit, r'FailureLog|\.SaveCdk|\.ClearCdk|Journal\.Save')
        self.ordered(method(source, 'SettingsRequestAsync'), '!SettingsSame(basis)', '_session.HasPending',
                     '_session.SendForEpochAsync(', 'Revision = basis.Revision', 'Version = basis.Profile!.Version',
                     'basis.Position.Epoch', 'reply.Error == null', '_session.Connected')
        dispatch = method(self.host, 'DispatchAsync')
        self.ordered(dispatch, 'if (IsMirrorRequest(request.Command)) return await MirrorCredentialAsync(',
                     'ManualAsync(', '_gate.WaitAsync(', 'switch (c.Method)', 'Write(id, c, false')
        before_mirror = dispatch.split('if (IsMirrorRequest(request.Command))', 1)[0]
        self.assertNotRegex(before_mirror, r'\b(?:ManualAsync|Write|Save|Entry|WaitAsync)\s*\(')
        self.ordered(method(self.host, 'Save'), 'RejectMirrorIntent(entry.Intent)', 'Workspace.Save(', '_entries[id]')
        self.ordered(self.host, 'Workspace.Load<Entry>(path)', 'RejectMirrorIntent(entry.Intent)', '_entries.TryAdd(')
        source = read_csharp(HOST / 'HostState.MirrorCredential.cs')
        self.assertIn('MirrorCredential: not null', source)
        self.assertNotRegex(source, r'\b(?:Entry|Save|Changed|Console|FailureLog|JsonSerializer)\b')
        self.ordered(method(source, 'MirrorCredentialAsync'), '_gate.WaitAsync(wait)', 'request.Epoch != Epoch',
                     'AppContext.BaseDirectory, "..", "Yomori.exe"', 'frontend.StartTime.ToFileTimeUtc()',
                     'c.Version != _config.Version', '_config.PinCurrent()', 'approval.Peer != peer',
                     'approval.Created != created', '_mirrorPrompt = null;', 'TimeSpan.FromSeconds(60)',
                     'RdpCredentialStore.WriteSecret(', 'RdpCredentialStore.DeleteSecret(', 'finally { _gate.Release(); }')


if __name__ == '__main__':
    unittest.main()
