"""Offline contracts for the original XAML shell. The companion C# fixture runs in Actions."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


APP = Path(__file__).resolve().parents[2] / "src/Yomori.App"
VIEWS = APP / "Views"
MODELS = APP / "ViewModels"


def read(path):
    return path.read_text(encoding="utf-8-sig")


def collect(root, pattern):
    return "\n".join(read(path) for path in sorted(root.glob(pattern)))


class OriginalWindow(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.window = collect(VIEWS, "MainWindow*.cs")
        cls.home = read(VIEWS / "HomePage.xaml.cs")
        cls.shell = collect(MODELS, "HostPageModels.Shell*.cs")
        cls.projection = read(MODELS / "HostPageModels.ShellProjection.cs")
        cls.commands = read(MODELS / "HostPageModels.ShellCommands.cs")
        cls.close = read(VIEWS / "MainWindow.Close.cs")
        cls.host = read(VIEWS / "MainWindow.Host.cs")

    def ordered(self, text, *parts):
        index = 0
        for part in parts:
            self.assertIn(part, text[index:], part)
            index = text.index(part, index) + len(part)

    def test_original_xaml_handlers_and_controls(self):
        for page, code in (("MainWindow", self.window), ("HomePage", self.home)):
            root = ET.parse(VIEWS / (page + ".xaml"))
            names = set()
            for element in root.iter():
                name = element.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name")
                if name:
                    self.assertNotIn(name, names)
                    names.add(name)
                for attr, value in element.attrib.items():
                    if attr in {"Click", "Toggled", "ItemClick", "Opened", "Opening", "Closed", "Tapped", "SelectionChanged"}:
                        self.assertIn(" " + value + "(", code, (page, attr, value))
            expected = {"HeroPauseResumeBtn", "HeroStopButton", "HomeQuickDrawer", "HeroLaunchButton"} if page == "HomePage" else {
                "ContentFrame", "HeaderDriveGroup", "NavView", "HostCheckButton", "HostRetryButton", "HostMenuButton",
                "HostCancelWaitButton", "HostReviewRollbackButton", "SideStatusPanel", "NotifyButton"}
            self.assertFalse(expected - names)

    def test_all_shell_and_home_contracts_are_explicit(self):
        for interface in ("IHomePageSource", "IWindowRunPanel", "IWindowShell"):
            source = read(MODELS / ("PageContracts.cs" if interface == "IHomePageSource" else "WindowContracts.cs"))
            body = source.split("interface " + interface, 1)[1].split("{", 1)[1].split("\n}", 1)[0]
            members = re.findall(r"[ ]([A-Za-z0-9_]+)[ ]*(?:[{]|[(]|;)", body)
            self.assertTrue(members)
            for member in set(members) - {"get", "set", "false", "null"}:
                self.assertIn(interface + "." + member, self.shell)

    def test_no_second_owner_or_simplified_route(self):
        source = self.window + self.shell + self.home + read(MODELS / "HomePageModel.cs")
        for forbidden in ("Program.HostWorkspace", "VM.IsWorkspace", "WorkspaceWindow", "new MainViewModel(",
                          "new TrayIcon(", "DisposeAgentSessions(", "DisposeEmbedClient(", "TryFlushAutoSave(",
                          "VM.CodexSessions", "RelativeMouseController.Instance", "BeginStartupUpdateCheck(",
                          "App.McpServer", "TelemetryService.", "Environment.Exit(", "GetAwaiter().GetResult()"):
            self.assertNotIn(forbidden, source)
        self.assertIn("App.Session.Current == null", self.home)
        self.assertIn("await VM.SetSettingsBooleanAsync(command)", self.home)
        self.assertIn("App.PageModels.FrontendMessage", self.host)
        self.assertIn("!connected || wizard", self.host)
        self.assertIn("await App.RetryConnectionAsync()", self.host)
        self.assertIn("App.PageModels.LocateRunAsync(batch)", self.host)

    def test_start_is_previewed_and_bound_to_the_original_plan(self):
        self.ordered(self.commands, 'new Command("preflight"', "_session.QueryAsync(check)", "reply.Checks",
                     "DialogHelper.ShowAsync(confirm)", "if (!Valid())", "SendForEpochAsync(check with",
                     'Method = "start"', "Operation = Guid.NewGuid()", "basis.Position.Epoch")
        for guard in ("basis.Position.Epoch == next.Position.Epoch", "basis.Revision == next.Revision",
                      "basis.Profile?.Version == next.Profile?.Version", "basis.TodayKey == next.TodayKey"):
            self.assertIn(guard, self.projection)
        self.assertIn("App.Calendar.CalendarReady", self.window)
        self.assertIn("channelId: scopeId", self.window)
        self.assertIn("_session.HasDrafts", self.commands)

    def test_per_lane_actions_are_distinct_from_maintenance(self):
        self.assertIn("lane.CanPause && !lane.CanResume", self.projection)
        self.assertIn("lane.CanResume && !lane.CanPause", self.projection)
        self.assertIn('"pause-run"', self.commands)
        self.assertIn('"resume-run"', self.commands)
        self.assertNotIn('"resume"', self.commands)
        self.assertIn('State: "running" or "paused" or "uncertain"', self.projection)
        self.assertIn("Channel: channel, Name: command, Enabled: true", self.projection)
        self.assertIn("!SameRun(basis, Current)", self.commands)
        self.assertIn("!await VM.StopAsync(basis)", self.close)
        self.assertIn("current.Active?.Batch == menuBasis.Active?.Batch", self.window)
        self.assertEqual(self.window.count("&& SameMenuTarget() &&"), 3)

    def test_shutdown_prompt_never_targets_active_or_latest(self):
        cancel = self.projection.split("static Command CancelShutdown(", 1)[1].split("static bool CanPause", 1)[0]
        for part in ("expected?.ShutdownBatch", "current.ShutdownBatch != batch", "current?.Position.Epoch",
                     'new("cancel-shutdown", Target: batch)'):
            self.assertIn(part, cancel)
        for wrong in (".Active", ".Latest", "AutoExitBatch", '"shutdown"', '"stop"'):
            self.assertNotIn(wrong, cancel)
        self.assertIn("_promptedShutdown != (view.Position.Epoch, batch)", self.host)
        self.assertIn("ShellCancelShutdownAsync(basis)", self.host)

    def test_pending_resolution_requires_user_confirmation_and_separate_resume(self):
        check, resume = self.host.split("private async Task LeaveMaintenanceAsync(", 1)
        self.ordered(check, "QueryPendingAsync()", 'Code: "uncertain"', 'fault.Stage == "process-observation"',
                     "DialogHelper.ShowAsync(confirm)", "Current?.Unresolved != op", 'new("acknowledge-interruption", op,',
                     "Target: record.Run?.Batch, Enabled: true")
        self.assertNotIn('new("resume")', check)
        self.ordered(resume, "DialogHelper.ShowAsync(confirm)", "App.Session.HasPending", "current.Position != basis.Position", 'new("resume")')

    def test_interface_exit_only_releases_frontend_resources(self):
        exit_body = self.close.split("private async Task ExitInterfaceAsync()", 1)[1]
        self.ordered(exit_body, "await ReleaseWindowAsync()", "Close()", "_releaseWindow ??=", "VM.StopSky",
                     "SuspendGraphics", "ReleaseGraphicsAsync().WaitAsync", "App.Session.DisposeAsync()")
        for forbidden in ("VM.StopAsync", "ShutdownAsync(", "Kill(", "Disconnect("):
            self.assertNotIn(forbidden, exit_body)
        self.assertIn("App.Session.Changed -= OnHostChanged", self.window)
        self.assertIn("VM.PropertyChanged -= OnViewModelPropertyChanged", self.window)
        self.assertIn("home.DeactivateHome()", self.window)
        self.ordered(self.window, "if (_windowDeactivated)", "VM.StopSky();", "SetGraphicsSuspended(true)")

    def test_rollback_requires_same_epoch_confirmed_offline(self):
        self.ordered(self.close, "_rollbackEpoch = null", "await session.ShutdownAsync();",
                     "stopped.Position.Epoch != basis.Position.Epoch", "_rollbackEpoch = basis.Position.Epoch")
        self.ordered(self.close, "private bool CanReviewRollback", "!App.Session.Connected", "!App.Session.HasPending",
                     "!App.Session.HasDrafts", "Maintenance: true", "stopped.Position.Epoch == epoch", "if (!CanReviewRollback",
                     "await HostMigration.ReviewRollbackAsync(RootGrid.XamlRoot)")
        self.ordered(self.host, "private async void OnHostRetryClicked", "_rollbackEpoch = null", "await App.RetryConnectionAsync()")

    def test_delayed_exit_uses_actual_settlement(self):
        self.assertIn("HostShellProjection.Settled(view, waiting.Epoch, waiting.Batch)", self.host)
        self.assertIn("Finished: not null", self.projection)
        self.assertIn("App.Session.Current?.Latest?.Batch != basis.Latest?.Batch", self.close)
        self.assertIn("VM.IsRunning", self.close)
        self.assertIn("_autoExitTimer != timer", self.close)
        self.assertIn("HandleCloseRequestAsync(ExitChoice.All, settled: basis)", self.close)
        self.assertIn("SameShutdownTarget(settled, basis)", self.close)
        self.assertIn("settled.Latest?.Batch != basis.Latest?.Batch", self.close)
        self.assertIn("App.Session.HasDrafts", self.close)
        self.assertIn("App.Session.HasPending", self.close)
        self.assertIn("App.Session.Current?.TrayInstalled != true", self.window)
        self.assertIn("TryMinimizeToTaskbar()", self.window)


if __name__ == "__main__":
    unittest.main()
