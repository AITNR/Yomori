"""S7 source boundaries. Run with python -B -m unittest test_modular_workspace_frontend.

These checks inspect workspace-only sources, including new partials. They do not
launch Yomori or exercise Windows, the credential manager, a display or an agent.
"""
from pathlib import Path
import re
import unittest

from _csharp_checks import method, read_csharp


SRC = Path(__file__).resolve().parents[1] / "src"
APP = SRC / "Yomori.App"
VIEWS = APP / "Views"
HOST = SRC / "Yomori.Host"


def view(name):
    return read_csharp(VIEWS / (name + ".cs"))


class WorkspaceFrontend(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.window = view("WorkspaceWindow")
        cls.pages = view("WorkspaceWindow.Pages")
        cls.host = read_csharp(HOST / "HostState.cs")

    def ordered(self, code, *parts):
        offset = 0
        for part in parts:
            start = code.find(part, offset)
            self.assertGreaterEqual(start, 0, f"missing or out of order: {part}")
            offset = start + len(part)

    def test_workspace_does_not_fall_through_to_local_application(self):
        program = read_csharp(APP / "Program.cs")
        run = method(program, 'Run')
        self.ordered(run, 'if (args.Length == 0 || args is ["--host-workspace", ..])',
                     'stage = "app.workspace-launch";', 'if (args.Length == 0)',
                     'if (!StartupRouting.TryResolveDefault(WorkspaceLaunchStore.GetOrCreate, WorkspaceLaunchStore.List,',
                     'AskWorkspaceRecovery, out workspace)', 'Environment.ExitCode = 1; return;',
                     'else if (!StartupRouting.TryParseWorkspace(args, out workspace, out run))',
                     'Environment.ExitCode = 2; return;', 'HostWorkspace = workspace;', 'WorkspaceRun = run;',
                     'stage = "app.workspace-xaml";', 'Application.Start(', 'new App();', 'return; }',
                     'FailureLog.Configure(AppPaths.LogDir)', 'SingleInstance.TryClaim()', 'CrashLog.BeginPrimaryRun()')
        self.assertNotIn('SetDefault(', program)
        self.assertNotRegex(run.split('var worker =', 1)[0], r'\b(?:AppPaths|CrashLog|SingleInstance|ConfigManager|Process)\b')
        self.ordered(method(program, 'Main'), 'Run(args, ref stage)', '"app.workspace-launch" or "app.workspace-xaml"',
                     'Environment.ExitCode = 1;', 'MessageBoxW(', 'catch (Exception error)', 'CrashLog.MarkStartupFailure()')
        app = read_csharp(APP / 'App.xaml.cs')
        self.ordered(method(app, 'App'), 'InitializeComponent();', 'if (Program.HostWorkspace.HasValue) return;',
                     'UnhandledException +=', 'CrashLog.Install()')
        launch = app.split('protected override void OnLaunched', 1)[1]
        self.ordered(launch, 'if (Program.HostWorkspace is Guid workspace)',
                     'new WorkspaceWindow(workspace)', 'Home = _workspaceWindow.Home;', '_workspaceWindow.Activate();', 'return;',
                     'new InitWizardState(', 'new ViewModels.MainViewModel(')
        self.assertNotRegex(launch.split('return;', 1)[0], r'\b(?:MainViewModel|InitWizardState|ConfigSaveCoordinator)\b')
        self.assertIn('_selectedRun = Program.WorkspaceRun;', self.window)
        self.assertIn('if (_selectedRun != null) await ShowRunAsync(', method(self.window, 'RefreshAsync'))

    def test_legacy_ui_requires_confirmation_and_dedicated_modes_keep_their_handlers(self):
        run = method(read_csharp(APP / 'Program.cs'), 'Run')
        self.ordered(run, 'args is [TaskLogModelWire.WorkerArgument, ..]', 'args is ["--install-mcp-defaults"]',
                     'args.Length == 1 && AgentAutoDeploy.IsInvocation(args)',
                     'args.Length == 1 && RdpDiagnoseCli.IsInvocation(args)',
                     'StartupRouting.IsLegacyAgent(args)', 'StartupRouting.IsRdpHost(args)',
                     'if (args is ["--legacy-ui"])', 'MessageBoxW(', 'MB_DEFBUTTON2) != IDYES) return;',
                     'else if (!worker && !installMcp && !deploy && !diagnose && !agent && !host && !StartupRouting.IsGraphicsProbe(args))',
                     'Environment.ExitCode = 2; return;', 'FailureLog.Configure(AppPaths.LogDir)',
                     'if (worker)', 'TaskLogModelWorker.Run(args)', 'return;', 'if (agent)', 'return;',
                     'if (installMcp)', 'TryInstallMcpDefaults()', 'return;', 'CrashLog.Install()',
                     'if (!RdpSessionService.IsElevated)', 'if (deploy)', 'ExitWithDiagnostics(AgentAutoDeploy.Run(), stage)',
                     'ReportElevationRefused()', '"--embed-vm"', '"--embed-nokeys"',
                     'if (host)', 'ExitWithDiagnostics(RdpHostMain.Run(args), stage)',
                     'if (deploy)', 'ExitWithDiagnostics(AgentAutoDeploy.Run(), stage)',
                     'if (diagnose)', 'ExitWithDiagnostics(RdpDiagnoseCli.Run(), stage)',
                     'SingleInstance.TryClaim()', 'Application.Start(')

    def test_workspace_selection_requires_confirmation_and_only_sets_the_next_default(self):
        selector = view('WorkspaceWindow.Launch')
        self.assertIn('AddWorkspaceSelector(body);', method(self.window, 'WorkspaceWindow'))
        self.assertIn('ButtonFor("选择工作区",', method(selector, 'AddWorkspaceSelector'))
        self.ordered(method(selector, 'ChooseWorkspaceAsync'), 'WorkspaceLaunchStore.List', 'SelectedIndex = -1',
                     'PrimaryButtonText = "设为默认"', 'CloseButtonText = "取消"', 'DefaultButton = ContentDialogButton.Close',
                     'IsPrimaryButtonEnabled = false', 'await dialog.ShowAsync() != ContentDialogResult.Primary',
                     'return;', 'if (selected == Guid.Empty) return;', 'WorkspaceLaunchStore.SetDefault(selected)')
        self.assertNotRegex(selector, r'\b(?:LaunchAsync|SendAsync|RefreshAsync|StartAsync)\b|\b_id\s*=')

    def test_opening_a_workspace_neither_launches_the_host_nor_grants_permissions(self):
        constructor = method(self.window, 'WorkspaceWindow')
        self.ordered(constructor, '_id = id;', '_client = new(id, _server);',
                     'ButtonFor("启动独立后端", LaunchAsync)', '_ = GuardAsync(RefreshAsync);')
        self.assertNotRegex(method(self.window, 'RefreshAsync'), r'\b(?:Process|LaunchAsync|StartAsync)\b')
        launch = method(self.window, 'LaunchAsync')
        code = ' '.join((self.window, view('WorkspaceWindow.Policy'), view('WorkspaceWindow.Graphics')))
        for flag, switch in [('local', '_allow'), ('agent', '_agent'), ('agent-replay', '_agentReplay'),
                             ('shots', '_shots'), ('agent-repair', '_repairAccess'), ('session-finish', '_finishAccess'),
                             ('replay', '_replayAccess'), ('auto-connect', '_autoConnectAccess'),
                             ('graphics', '_graphics'), ('input', '_manualAccess'), ('desktop', '_desktop')]:
            with self.subTest(permission=flag):
                declaration, = re.findall(rf'ToggleSwitch {switch}\s*=\s*new\(\)\s*\{{([^}}]*)\}}', code)
                self.assertNotIn('IsOn', declaration)
                for assignment in re.findall(rf'\b{switch}\.IsOn\s*=\s*([^;]+);', code):
                    self.assertRegex(assignment, r'^(?:_\w+\.IsOn\s*=\s*)*false$')
                self.assertEqual(launch.count(f'"--allow-{flag}"'), 1)
                self.assertRegex(launch, rf'if \([^)]*\b{switch}\.IsOn\) start\.ArgumentList\.Add\("--allow-{flag}"\);')

    def test_all_workspace_partials_exclude_local_business_owners_and_writes(self):
        # Each domain lists examples of local execution or data ownership. Do not
        # scan mixed legacy pages as though their default constructors were active.
        owners = {
            "tasks": "TaskLibrarySession TaskEditorControl CalendarEditor TaskEditHistory",
            "schedule": "CalendarStore CalendarScheduler CalendarDispatch CalendarCoordinator",
            "scripts": "ScriptPackageService ScriptPackageInstall ScriptPackageTransfer MirrorChyanUpdate",
            "environment": "AgentPreflight AgentAutoStartTask ChannelAgentDeployment AgentSessionServer RdpCredentialStore",
            "execution": "RunSessionOwner RunBatch ScriptRunner RemoteDispatch AgentSessionGateway",
            "desktop": "RdpSessionService RdpEmbeddedClient RemoteMstscaxSurface RdpHostMain",
            "feedback": "RuntimeStatsManager NotificationService TaskLogModel RawLogArchive ExternalLogPipeline",
            "application": "ConfigManager ConfigSaveCoordinator MainViewModel AppPaths UpdateService TelemetryService InitWizardState",
            "control": "YomoriMcpServer CodexSessionCoordinator LocalMcpAccess AgentSessionManager",
        }
        forbidden = re.compile(r'\b(?:' + '|'.join(' '.join(owners.values()).split()) + r')\b|'
                               r'\bApp\s*\.\s*(?:ViewModel|MainWindow|Settings|Calendar|TaskPage|MirrorCredentials)\b|'
                               r'\b(?:File|Directory|Registry|FileInfo|DirectoryInfo)\s*\.\s*'
                               r'(?:Write\w*|Append\w*|Create\w*|Delete|Move|Replace|Copy|OpenWrite|Set\w*)\b|'
                               r'\b(?:FileStream|StreamWriter|HttpClient|ProcessHelper|CredWriteW|CredDeleteW|SendInput)\b')
        files = {p for folder in (VIEWS, APP / 'ViewModels', APP / 'Services')
                 for pattern in ('Workspace*.cs', '*.Workspace.cs') for p in folder.rglob(pattern)}
        for name in ('WorkspaceWindow', 'ChannelsPage.Workspace', 'TaskWorkspacePage.Workspace',
                     'SettingsPage.Workspace', 'WorkspaceTile', 'WorkspaceWindow.SkyAccount'):
            self.assertIn(VIEWS / (name + '.cs'), files)
        for path in sorted(files):
            with self.subTest(path=path.name):
                code = read_csharp(path, keep_literals=False)
                hits = sorted({m.group() for m in forbidden.finditer(code)})
                self.assertEqual(hits, [], f'{path.name}: {hits}')
                # Only the explicit paired Host launch and the confirmed login URI.
                starts = re.findall(r'\bProcess\s*\.\s*Start\s*\(', code)
                self.assertEqual(len(starts), int(path.name in ('WorkspaceWindow.cs', 'WorkspaceWindow.SkyAccount.cs')))
        launch = method(self.window, 'LaunchAsync')
        self.ordered(launch, 'Path.Combine(_server, "Yomori.Host.exe")', 'new ProcessStartInfo(file)',
                     'UseShellExecute = false', '"--workspace", _id.ToString("N")', 'Process.Start(start)')
        self.assertEqual(self.window.count('LaunchAsync'), 2)
        self.assertIn('ButtonFor("启动独立后端", LaunchAsync)', self.window)

    def test_nine_domain_routes_have_host_or_projection_entry_points(self):
        # Pin the actual delegation points, not only the existence of UI captions.
        routes = {
            "tasks": (self.window, ['await SendAsync(draft == null', 'new Command("save-task"', 'new Command("create-entry"']),
            "schedule": (self.pages, ['await SendAsync(command with', 'ExpectedDay = basis.TodayKey', 'Scope = basis.TodayScope']),
            "scripts": (view('WorkspaceWindow.Packages'), ['RequestPackageAsync("package-install"', 'SendAsync(new(method, Guid.NewGuid()']),
            "environment": (self.window, ['ReadAsync(new("inspect-agent"', 'SendAsync(new("repair-agent"']),
            "execution": (self.window, ['SendAsync(new("start"', 'SendAsync(new("stop"']),
            "desktop": (view('WorkspaceWindow.Graphics'), ['SendAsync(new("surface-connect"', 'SendAsync(new("surface-close"']),
            "feedback": (read_csharp(APP / 'ViewModels/WorkspacePageSource.cs'), ['client.SendAsync(command, epoch, ct)', 'QueryAsync(new("stats-page"', 'QueryAsync(new("script-lines"']),
            "application": (view('WorkspaceWindow.Profile'), ['new Views.SettingsPage(sections)', 'SendAsync(new("profile"']),
            "control": (view('WorkspaceTile'), ['Intent("sky-review")', '_client.SendAsync(command, Epoch)', 'new Command("manual-input"']),
        }
        for domain, (source, calls) in routes.items():
            with self.subTest(domain=domain):
                for call in calls:
                    self.assertIn(call, source, f'{domain}: {call}')
        self.ordered(method(self.window, 'StartAsync'), 'CheckQueuesAsync(', 'if (!check.Ready) throw', 'SendAsync(new("start"')
        self.ordered(method(view('WorkspaceWindow.SkyAccount'), 'SkyAccountAsync'),
                     'await CheckHost(token)', 'StartWorkspaceAsync(_id, token)', 'Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)')
        self.assertIn('SendAsync(new Command("complete-wizard"', view('WorkspaceWindow.Wizard'))
        self.assertIn('_editDay!(source.Basis, new("move-entry"', view('TaskWorkspacePage.Workspace'))

    def test_disconnect_disables_edits_without_replay_or_discarding_drafts(self):
        disconnect = method(self.window, 'DisconnectWorkspace')
        self.ordered(disconnect, '_connected = false;', '_commands.IsEnabled = false;',
                     'SetWorkspaceWritable(false)', 'CloseWorkspacePages();', 'ReleaseDisplays();')
        self.assertNotRegex(disconnect, r'ClearDrafts|_unconfirmed\s*=|LaunchAsync|SendAsync|RefreshAsync')
        guard = method(self.window, 'GuardAsync')
        self.ordered(guard, 'catch (Exception', 'IOException', 'DisconnectWorkspace();',
                     'finally', '_commands.IsEnabled = _connected && !_unconfirmed.HasValue;')
        self.ordered(method(self.window, 'PollAsync'), '_channelPage?.EditingChannel != true',
                     'if (r.Error?.Code == "auto-exit")', 'if (CanExit())', 'else { DisconnectWorkspace();')
        self.assertIn('DisconnectWorkspace();', method(self.window, 'CancelAutoExitAsync'))
        self.assertIn('_channelPage?.EditingChannel != true', method(self.window, 'ConfirmAsync'))
        self.ordered(method(self.window, 'RequireConnected'), '!_connected', '_closed.IsCancellationRequested', '_unconfirmed')
        write = method(self.window, 'SendAsync')
        self.ordered(write, 'RequireConnected();', '_unconfirmed = c.Operation;', '_client.SendAsync(c, View.Position.Epoch',
                     'if (!failure.MayHaveApplied)', 'await RefreshAsync();')
        self.assertEqual(write.count('_client.SendAsync('), 1)
        self.ordered(method(self.window, 'SendSessionCommandAsync'), 'RequireConnected();',
                     'epoch != View.Position.Epoch', 'ReadAsync(c, epoch)')
        self.assertNotIn('Guid epoch = default', self.window)
        for file, actions in [('Policy', ('limit-mcp', 'revoke-mcp')), ('Steps', ('grant-replay', 'grant-arguments'))]:
            source = view('WorkspaceWindow.' + file)
            for action in actions:
                self.assertRegex(source, rf'SendSessionCommandAsync\([^;]*"{action}"')

    def test_channel_draft_waits_for_ack_and_cannot_cross_host_epochs(self):
        close = method(self.pages, 'CloseWorkspacePages')
        self.ordered(close, 'key == "channels"', '!_closed.IsCancellationRequested', 'EditingChannel == true',
                     'SetWorkspaceWritable(false)', 'continue;', 'window.Close()')
        self.ordered(method(self.pages, 'OpenChannelsAsync'), '!_connected', 'basis.Position.Epoch != View.Position.Epoch',
                     'basis.Revision != View.Revision', 'basis.Profile?.Version != View.Profile?.Version',
                     'await SendAsync(command)', 'applied = true;')
        page = view('ChannelsPage.Workspace')
        self.assertEqual(page.count('await ShowDraftAsync('), 2)
        self.ordered(page, 'current.Position.Epoch != basis.Position.Epoch', 'current.Revision != basis.Revision',
                     'current.Profile?.Version != basis.Profile?.Version', 'IsPrimaryButtonEnabled = writable && !stale',
                     'args.GetDeferral()', 'args.Cancel = true;', 'await SaveAsync(basis, build())',
                     'args.Cancel = false;', 'deferral.Complete()')
        for callback in ('WorkspaceDayEditAsync', 'WorkspaceTaskActionAsync'):
            body = method(self.pages, callback)
            for check in ('!_connected', '_unconfirmed.HasValue', 'basis.Position.Epoch != View.Position.Epoch'):
                self.assertLess(body.index(check), body.index('await SendAsync('))

    def test_input_recovery_has_its_own_confirmation_and_never_replays(self):
        body = method(self.window, 'ResolveAsync')
        self.ordered(body, 'View.Unresolved is not Guid op', 'var epoch = View.Position.Epoch;',
                     'new("operation", op), epoch, _closed.Token', 'record.Error?.Code != "uncertain"',
                     'record.Error.Stage == "process-observation") throw', 'record.Error.Stage == "input-recovery"',
                     'if (input) {', '请勿重发', '断开原工作区画面', '远端所有按键和鼠标按钮均已释放',
                     '输入的实际效果', '原结果仍记为未知', 'else {', 'record.Run?.Channels', '确认原进程已退出',
                     'Title = input ? "核实远端键鼠输入"', 'PrimaryButtonText = input ? "已核实键鼠释放和输入效果"',
                     'DefaultButton = ContentDialogButton.Close', 'if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;',
                     '_closed.IsCancellationRequested || !_connected', 'View.Position.Epoch != epoch', 'View.Unresolved != op',
                     'new("acknowledge-interruption", op, Target: record.Run?.Batch, Enabled: true), epoch, _closed.Token',
                     'if (response.Error', 'if (_unconfirmed == op)', 'await RefreshAsync();', '_message.Text = input ?')
        prompt = body.split('if (input) {', 1)[1].split('} else {', 1)[0]
        self.assertNotRegex(prompt, '进程|脚本|批次|日历')
        self.assertEqual(re.findall(r'_client\.SendAsync\(new\("([^"]+)"', body), ['operation', 'acknowledge-interruption'])
        self.assertNotRegex(body, r'ClearDrafts|DiscardAsync|StartAsync|SendSessionCommandAsync|"resume"')

    def test_mirror_credential_only_uses_ephemeral_paired_host_path(self):
        edit = method(view('WorkspaceWindow.Packages'), 'EditMirrorAsync')
        self.ordered(edit, 'SendSessionCommandAsync(new("mirror-credential-prompt"', 'await dialog.ShowAsync()',
                     'SendSessionCommandAsync(new("mirror-credential"', 'Instance: ticket',
                     'MirrorCredential: save ? secret.Password : null', 'finally { secret.Password = ""; }')
        self.assertNotRegex(edit, r'FailureLog|\bSendAsync\(|\.SaveCdk|\.ClearCdk|Name:|Target:')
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
