"""Startup composition checks. Run with Python 3.11+ without loading Windows or user data."""

from pathlib import Path
import sys
import unittest

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

APP = TESTS.parent / "src" / "Yomori.App"


class FrontendWiring(unittest.TestCase):
    def setUp(self):
        self.program = read_csharp(APP / "Program.cs")
        self.app = read_csharp(APP / "App.xaml.cs")
        self.models = read_csharp(APP / "ViewModels" / "HostPageModels.cs")

    def ordered(self, body, *steps):
        start = 0
        for step in steps:
            found = body.find(step, start)
            self.assertNotEqual(found, -1, step)
            start = found + len(step)

    def test_one_desktop_owner(self):
        body = method(self.program, "Run")
        self.ordered(body, "StartupRouting.TryParseDesktop(", "Environment.ExitCode = 2;", "if (desktop || graphics)",
                     "RdpSessionService.IsElevated", "CheckEmbeddedFrame(", "new SingleInstance()", "!instance.TryClaim()",
                     "instance.SignalExistingAsync(activation)", "return;", "Application.Start(", "new App(instance, activation)",
                     "return;", "FailureLog.Configure(AppPaths.LogDir)")
        self.assertEqual(self.program.count("Application.Start("), 1)
        self.assertEqual(self.app.count("new MainWindow("), 1)
        for unwanted in ("WorkspaceWindow", "MainViewModel", "HostWorkspace", "WorkspaceLaunchStore.GetOrCreate",
                         "WorkspaceLaunchStore.SetDefault", "new YomoriMcpServer", "NotificationService.Initialize",
                         "MirrorChyanUpdate.", "RelativeMouseController.", "new InitWizardState"):
            self.assertNotIn(unwanted, self.program + self.app)

    def test_before_binding_and_after_close(self):
        self.ordered(method(self.app, "App"), "new HostSession(Guid.Empty, queue)", "new HostPageModels(Session)",
                     "new HomePageModel(PageModels, BooleanSettings)", "InitializeComponent()")
        # The shared method helper handles non-protected members.
        launch = self.app.partition("protected override void OnLaunched(")[2].partition("\n    }")[0]
        self.ordered(launch, "new MainWindow()", "_instance.StartListener(",
                     "root.Loaded += OnLoaded", "window.Activate()", "UiHangWatchdog.Install(")
        self.ordered(method(self.app, "OnClosed"), "_closed.Cancel()", "UiHangWatchdog.Stop()",
                     "PageModels.DetachSession()", "await Session.DisposeAsync()")
        self.assertNotIn("ShutdownAsync(", self.app)
        for name in ("TaskPage", "Settings", "Channels", "Calendar", "Logs", "Stats", "Wizard", "NotificationDetails",
                     "Shell", "Renderer", "Capture", "SurfaceCell", "RemoteChannel", "MultiView"):
            self.assertIn(f" {name} => PageModels;", self.app)
        self.ordered(method(self.models, "HostPageModels"), "_session = session", "RefreshPages();",
                     "_session.Changed += RefreshPages;")
        self.assertIn("_session.Changed -= RefreshPages;", method(self.models, "DetachSession"))

    def test_scoped_compatibility_activation(self):
        body = method(self.app, "ActivateAsync")
        self.ordered(body, "HostMigration.ResolveAsync(root, intent.Workspace, ct)", "id != intent.Workspace",
                     "Session.Bind(id.Value)", "requested != Session.WorkspaceId", "HostMigration.MatchesAsync(requested, ct)",
                     "Session.StartAsync(allowLaunch: intent.Workspace == null", 'Session.QueryAsync(new Command("activity", Target: run)',
                     "reply.Position.Epoch != epoch", "Session.Current?.Position.Epoch != epoch", "reply.Run?.Batch != run",
                     "MainWindow?.ActivateRun(run)")
        self.assertNotIn("SendAsync(", body)

    def test_link_never_offers_wizard_but_explicit_retry_can(self):
        body = method(self.app, "ActivateAsync")
        self.ordered(body, "var offerWizard = retry || (first && intent == default);",
                     "if (offerWizard) _allowWizard = true;", "Session.StartAsync(allowLaunch: intent.Workspace == null",
                     "if (offerWizard) _ = OfferWizardAsync(retry);")
        self.assertEqual(self.app.count("_allowWizard = true;"), 1)
        self.assertIn("ActivateAsync(default, retry: true)", self.app)
        self.assertIn("if (_allowWizard)", method(self.app, "OnSessionChanged"))

    def test_no_wizard_work_before_display(self):
        body = method(self.app, "OfferWizardAsync")
        self.ordered(body, "WizardPending: true", "_wizard.OfferAsync(", "new Views.InitWizardDialog()",
                     "dialog.Completed += complete", "dialog.Opened +=", "if (StillPending()) dialog.Start();",
                     "await DialogHelper.ShowAsync(dialog)", "result == false", "result == true")
        self.assertEqual(self.app.count("dialog.Start("), 1)


if __name__ == "__main__":
    unittest.main()
