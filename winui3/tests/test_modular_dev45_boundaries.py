"""Dependency checks for migrated paths, not a substitute for running the Windows host."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

from _csharp_checks import method, read_csharp

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'src/Yomori.App'


def read(path):
    return (APP / path).read_text(encoding='utf-8-sig')


class Dev45Boundaries(unittest.TestCase):
    def test_application_has_no_page_or_dispatcher_dependency(self):
        for path in (APP / 'Application').rglob('*.cs'):
            with self.subTest(path=path.name):
                self.assertNotRegex(read(path), r'\b(?:Microsoft\.UI|Yomori\.ViewModels|Yomori\.Views|MainViewModel|App\.ViewModel)\b')
        lifecycle = read('Application/Runs/RunLifecycle.cs')
        for forbidden in ('new RunBatch(', 'TakeWriteDirective(', 'WriteCommand(', 'TryClaimMany(', 'lock ('):
            self.assertNotIn(forbidden, lifecycle)
        vm = read('ViewModels/MainViewModel.cs')
        self.assertNotIn('ObserveDispatchFactCore(', vm)
        owner = read('Application/Runs/RunSessionOwner.cs')
        self.assertEqual(vm.count('Runs.Observe('), 1)
        self.assertEqual((owner + vm).count('RunLifecycle.Observe('), 1)
        app = read('App.xaml.cs')
        self.assertNotRegex(app, r'\b(?:McpLiveRuns|McpStartHost|MainViewModel|RunSessionOwner)\b')
        self.assertIn('PageModels = new HostPageModels(Session);', app)
        commands = read('ViewModels/HostPageModels.ShellCommands.cs')
        self.assertIn('await _session.QueryAsync(check)', commands)
        self.assertIn('await _session.SendForEpochAsync(check with { Method = "start"', commands)
        self.assertIn('ShellControlAsync("stop", null, expected)', commands)
        self.assertIn('RunOnUiThreadSync(Observe,', vm)

    def test_pages_use_composed_commands_and_detached_home_data(self):
        app = read('App.xaml.cs')
        home = read('Views/HomePage.xaml.cs')
        self.assertLess(app.index('PageModels = new HostPageModels(Session);'), app.index('Home = new HomePageModel('))
        self.assertLess(app.index('Home = new HomePageModel(PageModels, BooleanSettings);'), app.index('new MainWindow('))
        self.assertIn('BooleanSettings => PageModels.BooleanSettings;', app)
        self.assertIn('new(ReadBooleanSettings, () => true, SaveBooleanSettingsAsync)',
                      read('ViewModels/HostPageModels.Settings.cs'))
        self.assertIn('HomePageModel VM => App.Home;', home)
        self.assertNotRegex(home, r'App\.ViewModel|VM\.(?:Sessions|Tasks|Config)\b')
        self.assertIn('VM.ProgressFraction', home)
        self.assertIn('VM.CanStart, Mode=OneWay', read('Views/HomePage.xaml'))
        self.assertIn('public bool CanStart', read('ViewModels/HomePageModel.cs'))
        settings = read('Views/SettingsPage.xaml.cs')
        self.assertNotRegex(settings, r'VM\.(?:SettingsSnapshot|SetSettingsBoolean|CalendarModeActive)\b')
        self.assertIn('await Preferences.SetSettingsBooleanAsync(command)', settings)
        self.assertIn('_form.AttachLibrary(this)', read('Views/TaskWorkspacePage.xaml.cs'))
        self.assertFalse((APP / 'ViewModels/MainViewModel.LegacyTasks.cs').exists())

    def test_views_depend_on_their_own_contracts(self):
        for path in (APP / 'Views').rglob('*'):
            if path.suffix in ('.cs', '.xaml'):
                with self.subTest(path=path.name):
                    self.assertNotRegex(read(path), r'\b(?:MainViewModel|App\.ViewModel|VM\.(?:Config|RdpSettings|CalendarPlans|Sessions|Tasks))\b')
        self.assertNotIn('MainViewModel', read('ViewModels/HomePageModel.cs'))
        self.assertIn('EditorTask => LibraryOwner?.Draft', read('Views/TaskEditorControl.LibraryEditor.cs'))
        bindings = read('ViewModels/HostPageModels.History.cs')
        self.assertIn('ILogsPage.FilteredLogLines => _historyProjection', bindings)
        self.assertIn('IStatsPage.StatsRuns => _historyStats;', read('ViewModels/HostPageModels.HistoryStats.cs'))
        self.assertIn('var sessions = vm.CaptureSessions();', read('Views/MainWindow.xaml.cs'))
        surface = read('ViewModels/SurfacePageContracts.cs')
        render = surface.split('interface IRenderView', 1)[1].split('interface ICaptureView', 1)[0]
        self.assertNotRegex(render, r'DisposeSurface|Start\(|Stop\(|GetAgentServer|ConnectChannel')

    def test_import_keeps_the_editor_confirmed_by_the_user(self):
        page = method(read_csharp(APP / 'Views/TaskWorkspacePage.Library.cs'), 'ImportAsync')
        self.assertLess(page.index('var editor = _calendar;'), page.index('await DialogHelper.PickOpenFileAsync('))
        self.assertIn('ReferenceEquals(editor, _calendar) && VM.IsCurrentEditor(editor)', page)
        self.assertIn('var decisions = await ChooseMappings(selected); if (decisions is null || !Clean()) return; '
                      'await VM.ImportHistoricalQueueAsync(editor, picker, decisions);', page)
        contracts = read_csharp(APP / 'ViewModels/PageContracts.cs')
        model = read_csharp(APP / 'ViewModels/HostPageModels.Tasks.cs')
        signature = 'ImportHistoricalQueueAsync(CalendarEditor editor, string path, QueueIdentityDecisions decisions)'
        self.assertIn(f'Task {signature};', contracts)
        self.assertIn(f'Task ICalendarPage.{signature} => TaskEditAsync(TaskCheck(decisions.Revision, editor), '
                      'new("import", TaskEditorWire.Pack(decisions), path));', ' '.join(model.split()))
        self.assertNotIn('LegacyQueueRetirement.ImportSelected(', page + model)
        self.assertNotIn('SaveCalendarImport(', page + model + contracts)

    def test_settings_credentials_expose_presence_only(self):
        page = read('Views/SettingsPage.xaml.cs') + read('Views/SettingsPage.Host.cs')
        app = read('App.xaml.cs')
        commands = read('Application/Configuration/MirrorCredentialCommands.cs')
        network = read('ViewModels/HostPageModels.Settings.Network.cs')
        self.assertNotRegex(app + page + network, r'MirrorChyanUpdate\.(?:Read|Save|Clear)Cdk|RdpCredentialStore\.')
        self.assertIn('HostMirrorCredentials MirrorCredentials => PageModels.MirrorCredentials;', app)
        self.assertIn('internal Task<bool?> ConfiguredAsync() => page.CredentialStatusAsync("mirror");', network)
        for action in ('Configured', 'Save', 'Clear'):
            self.assertIn(f'await App.MirrorCredentials.{action}Async(', page)
        for action in ('Save', 'Clear'):
            before = page.split(f'await App.MirrorCredentials.{action}Async(', 1)[0]
            self.assertIn('.Password = "";', before.rsplit('\n    {', 1)[-1])
        self.assertIn('internal bool? Configured()', commands)
        self.assertNotRegex(commands, r'Func<string\??>|internal string|\.Message|\.ToString\(')
        self.assertEqual(re.findall(r'FailureLog.Write\((.*?)\);', commands, re.S),
                         [f'"mirror-credential.{op}", level: FailureLog.Level.Warning' for op in ('read', 'save', 'clear')])

    def test_mcp_gets_composed_ports_and_never_the_main_view_model(self):
        files = list((APP / 'Services').glob('YomoriMcpServer*.cs'))
        self.assertGreaterEqual(len(files), 13)
        for path in files + list((APP / 'Services').glob('Mcp*Port.cs')):
            self.assertNotRegex(read(path), r'\b(?:MainViewModel|App\.ViewModel|_vm)\b', path.name)
        app = read('App.xaml.cs')
        self.assertNotIn('new YomoriMcpServer(', app)
        host = (ROOT / 'src/Yomori.Host/Program.cs').read_text(encoding='utf-8-sig')
        self.assertLess(host.index('var access = WorkspaceMcp.Configure(args);'), host.index('await using var mcp = access?.Start(state);'))
        self.assertIn('if (mcp != null) state.StopMcp = mcp.Stop;', host)
        server = read('Services/YomoriMcpServer.cs')
        self.assertIn('var srv = _desktop.FindExistingAgentServer(c);', server)
        self.assertNotIn('GetAgentServer', read('Services/McpDesktopPort.cs'))
        self.assertNotIn('createAgent', server)
        publisher = read('Services/YomoriMcpServer.WindowPublisher.cs')
        self.assertEqual(publisher.count('.Subscribe(SurfaceChanged);'), 1)
        self.assertEqual(publisher.count('.Unsubscribe(SurfaceChanged);'), 1)
        self.assertIn('ReferenceEquals(desktop.FindExistingAgentServer(channel), stream.Server)', publisher)

    def test_capability_ownership(self):
        surface = read('Services/SurfaceCapabilities.cs')
        self.assertNotRegex(surface, r'\b(?:Disconnect|Stop|DisposeSurface|Texture2D|RunBatch|IMstscaxSurface)\b')
        self.assertIn('SurfaceInputPolicy.Embedded(', read('Views/RdpView.xaml.cs'))
        capture = read('Views/MstscaxCaptureView.xaml.cs')
        self.assertIn('ICaptureView VM => App.Capture;', capture)
        self.assertIn('await tile.ClaimAsync(Hwnd, relative)', capture)
        self.assertIn('if (generation != _generation || !CanSend(tile)) { await ReleaseAsync(tile, token); return; }', capture)
        self.assertIn('!Current(tile, _generation)', capture)
        self.assertNotRegex(capture, r'\b(?:SendInput|RdpEmbeddedClient|RemoteMstscaxSurface)\b')
        runner = read('Services/ScriptRunner.cs')
        for name, default in [('PrepareScript', 'ScriptLaunchService.Prepare'), ('StartScript', 'ProcessLauncher.Start'),
                              ('FindWorker', 'ProcessLauncher.FindStartedChild'), ('ReadScriptAttributes', 'File.GetAttributes')]:
            self.assertIn(name + ' { get; init; } = ' + default + ';', runner)
            self.assertEqual(len(re.findall(r'\b' + name + r'\s*\(', runner)), 1)
            self.assertNotIn(default + '(', runner)

    def test_runner_uses_production_sources(self):
        runner = ROOT / 'tests/RunnerMemoryChecks'
        project = ET.parse(runner / 'RunnerMemoryChecks.csproj')
        paths = [(runner / part.replace('\\', '/')).resolve() for item in project.iter('Compile')
                 for part in item.attrib['Include'].split(';') if '*' not in part]
        for name in ('Application/Runs/RunLifecycle', 'Application/Runs/McpLiveRuns', 'Services/SurfaceCapabilities',
                     'Services/ScriptRunner', 'Application/Editing/ChannelRemovalPlan', 'Application/Editing/TaskEditHistory',
                     'Services/McpEditPort', 'Application/Editing/ScriptPackageWorkspace', 'Services/ScriptWorkspaceFiles'):
            self.assertEqual(paths.count((APP / (name + '.cs')).resolve()), 1, name)
