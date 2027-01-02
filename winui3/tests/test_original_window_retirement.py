"""Offline checks for retiring the standalone desktop without removing Host clients."""
from pathlib import Path
import re
import unittest

from _csharp_checks import method, read_csharp


SRC = Path(__file__).resolve().parents[1] / 'src'
APP = SRC / 'Yomori.App'
VIEWS = APP / 'Views'
VM = APP / 'ViewModels'
RETIRED = re.compile(
    r'\b(?:WorkspaceWindow|WorkspaceDisplay|WorkspacePreviewWindow|WorkspaceHomeSource|'
    r'WorkspacePageSource|_workspaceWindow|_workspaceSource|IsWorkspace|AddWorkspaceSelector|'
    r'ChooseWorkspaceAsync|OpenWorkspacePageAsync|SelectWorkspaceSection|SetWorkspaceWritable|'
    r'ShowWorkspaceTab)\b|(?:ChannelsPage|TaskWorkspacePage|SettingsPage)\.Workspace\b|'
    r'启动独立后端|选择工作区|打开工作区|工作区编号|工作区\s*\{\w+:N\}', re.I)
# Also catch the simplified constructors when their partial file has been renamed.
SHORTCUT = re.compile(
    r'\b(?:ChannelsPage|TaskWorkspacePage)\s*\(\s*(?:[\w.]+\.)?(?:Host)?Snapshot\b|'
    r'\bSettingsPage\s*\(\s*IReadOnlyList\s*<\s*\(|'
    r'\b(?:LogsPage|StatsPage)\s*\(\s*I(?:Logs|Stats)Page\b')


def retired_reference(name, source):
    # Deliberately inspect every #if branch, reflection string, linked file and XAML resource.
    return RETIRED.search(name) or RETIRED.search(source) or SHORTCUT.search(source)


class OriginalWindowRetirement(unittest.TestCase):
    def test_no_retired_ui_in_sources_or_resources(self):
        hits = []
        for path in APP.rglob('*'):
            if not path.is_file() or {'bin', 'obj'}.intersection(path.relative_to(APP).parts):
                continue
            code = (path.read_text(encoding='utf-8-sig') if path.suffix.lower() in
                    {'.cs', '.xaml', '.csproj', '.resw', '.props', '.targets', '.xml'} else '')
            hit = retired_reference(path.name, code)
            if hit:
                hits.append((str(path.relative_to(APP)), hit.group()))
        self.assertEqual([], hits)

    def test_renamed_partials_hidden_branches_and_assets_are_detected(self):
        for name, code in (
                ('Hidden.cs', '#if OLD_UI\nnew WorkspaceWindow();\n#endif'),
                ('Hidden.cs', 'Type.GetType("Yomori.WorkspaceDisplay")'),
                ('Desktop.csproj', '<Compile Include="../Views/SettingsPage.Workspace.cs"/>'),
                ('Old.cs', 'internal TaskWorkspacePage(HostSnapshot basis, bool today)'),
                ('Old.cs', 'internal ChannelsPage(Yomori.Contracts.Snapshot basis)'),
                ('Old.cs', 'internal LogsPage(ILogsPage? input)'),
                ('Other.xaml', '<Window x:Class="Yomori.WorkspacePreviewWindow"/>'),
                ('Other.resw', '<value>选择工作区</value>'), ('WorkspaceWindow.xbf', '')):
            with self.subTest(name=name, code=code):
                self.assertIsNotNone(retired_reference(name, code))
        for name in ('TaskWorkspacePage.xaml.cs', 'WorkspaceTile.cs', 'WorkspaceLayout.cs',
                     'WorkspaceLiveControl.cs', 'WorkspaceLaunchStore.cs', 'MstscPreviewWindow.cs'):
            self.assertIsNone(retired_reference(name, ''))

    def test_original_pages_still_bind_to_host(self):
        for part, interfaces in {
                'Shell': ('IHomePageSource', 'IWindowShell'), 'Channels': ('IChannelsPage', 'IWizardPage'),
                'Tasks': ('ITaskPage', 'ICalendarPage'), 'Settings': ('ISettingsPage',),
                'History': ('ILogsPage', 'IStatsPage', 'INotificationDetails'),
                'Graphics': ('ICaptureView', 'ISurfaceCell', 'IRdpChannelPage', 'IMultiViewPage'),
                'Sky': ('ISkydivePage',)}.items():
            code = read_csharp(VM / f'HostPageModels.{part}.cs')
            for interface in interfaces:
                self.assertRegex(code, rf'class HostPageModels\s*:[^{{]*\b{interface}\b')
        self.assertIn('ContentFrame.Navigate(typeof(Views.TaskWorkspacePage)', read_csharp(VIEWS / 'MainWindow.xaml.cs'))
        self.assertIn('WorkspaceLayout.Fit(', read_csharp(VIEWS / 'WorkspaceTile.cs'))
        graphics = read_csharp(VM / 'HostPageModels.Graphics.cs')
        self.assertIn('new WorkspaceTile(_session.GraphicsClient', graphics)
        self.assertIn('WorkspaceTile.SurfaceLabel(', graphics)
        self.assertIn('InitializeLanSettings(LanSection)', read_csharp(VIEWS / 'SettingsPage.xaml.cs'))
        self.assertIn('RememberLanGrants(now, grants)', read_csharp(VM / 'HostPageModels.Settings.Network.cs'))
        self.assertIn('AddLanGrantOptions(panel, boxes)', read_csharp(VIEWS / 'SettingsPage.Host.cs'))

    def test_tray_keeps_the_bound_activation_not_the_old_selector(self):
        tray = read_csharp(SRC / 'Yomori.Infrastructure.Windows' / 'WorkspaceTray.cs')
        self.assertIsNone(retired_reference('', tray))
        self.assertIn('"--host-workspace", id.ToString("N")', tray)
        self.assertIn('info.ArgumentList.Add("--show-run")', tray)
        self.assertIn('info.ArgumentList.Add(batch)', tray)
        self.assertIn('if (clicked && batch != null) Open(batch)', tray)
        self.assertIn('CommandShow, "显示主界面"', read_csharp(APP / 'Services' / 'TrayIcon.cs'))

    def test_preview_is_bound_to_the_current_authorized_client(self):
        commands = read_csharp(VM / 'HostPageModels.Graphics.Commands.cs')
        connect = method(commands, 'ConnectGraphicsCoreAsync')
        self.assertIn('系统远程桌面（只读预览）', connect)
        self.assertRegex(connect, r'CheckTarget\(\); var desktop = mode == "mstsc"; '
                         r'if \(desktop && snapshot.Desktop\?\.Pid != null && current == null\) '
                         r'\{ PreviewDesktop\(id, snapshot\); return; \}')
        self.assertLess(connect.index('PreviewDesktop('), connect.index('"desktop-prompt"'))
        preview = method(commands, 'PreviewDesktop')
        for pin in ('DesktopEnabled: true, HostPid: > 0', 'Pid: int pid, Created: long created',
                    '!_detached && !_graphicsClosing && !_graphicsHidden', '_session.WorkspaceId == workspace',
                    'now.Position.Epoch == epoch', 'DesktopEnabled: true } active', 'active.HostPid == policy.HostPid',
                    'now.Profile.Version == version', 'now.Desktop == desktop', 'GraphicsDesktopMatches(id)',
                    'GraphicsChannel(id) is { Enabled: true }', 'GraphicsSurface(id) == null'):
            self.assertIn(pin, preview)
        self.assertLess(preview.index('if (!IsCurrent())'), preview.index('new MstscPreviewWindow('))
        self.assertIn('new(pid, created), IsCurrent', preview)
        self.assertIn('previous.Channel == id', preview)
        self.assertIn('preview.Reconcile()', preview)
        graphics = read_csharp(VM / 'HostPageModels.Graphics.cs')
        self.assertIn('GraphicsSnapshot => _session.Connected ? Current : null', graphics)
        self.assertIn('_desktopPreview?.Reconcile();', graphics)
        window = read_csharp(VIEWS / 'MstscPreviewWindow.cs')
        self.assertIn('if (_isCurrent()) return true; Close(); return false;', method(window, 'Reconcile'))
        refresh = method(window, 'Refresh')
        self.assertLess(refresh.index('!Reconcile()'), refresh.index('MstscWindowPreview.FindWindow(_identity, Channel)'))
        self.assertIn('_timer.Stop(); _thumbnail.Dispose()', window)
        self.assertNotRegex(window + preview, r'Process\.Start|SendInput|SendAsync|GraphicsSendAsync|'
                            r'MstscWindowPreview\.(?:Activate|EnterFullScreen)|surface-close|manual-input')


if __name__ == '__main__':
    unittest.main()
