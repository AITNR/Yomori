"""Offline production UI-boundary checks, no compile or C# execution."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"


class MainWindowBoundaryChecks(unittest.TestCase):
    def test_only_view_model_projects_window_preferences_and_channel_menu_data(self):
        window = read_csharp(VIEWS / "MainWindow.xaml.cs")
        source = read_csharp(APP / "ViewModels/MainViewModel.UiProjection.cs")
        for file in ("MainWindow.xaml.cs", "MainWindow.ScriptSettings.cs", "MainWindow.ScriptAdaptations.cs"):
            self.assertNotIn("VM.Config.", read_csharp(VIEWS / file))
        self.assertIn("EnumerateChannelMenuEntries() { return VM.CaptureChannelMenuEntries(); }", " ".join(window.split()))
        projection = " ".join(source.split("CaptureChannelMenuEntries()", 1)[1].split("internal (Task<string>", 1)[0].split())
        self.assertIn("channel.Id, channel.DisplayName, channel.Host, channel.User, channel.Enabled)).ToArray();", projection)
        self.assertIn("session.ChannelId, session.DisplayName, session.TargetHost, session.TargetUser, session.StatusText, session.IsRemote, session.CompletionReported)).ToArray();", projection)
        self.assertIn("return ChannelMenuPolicy.BuildEntries(configured, sessions);", projection)
        self.assertIn("var saved = VM.CaptureWindowPlacement();", method(window, "RestoreWindowPlacement"))
        self.assertIn("VM.SettingsSnapshot.ShutdownAfterDone", method(window, "SyncToolbarContextualButtons"))
        self.assertIn("VM.HasLegacyLocalTasks", read_csharp(VIEWS / "MainWindow.ScriptSettings.cs"))
        self.assertIn("VM.CheckScriptAdaptations(correlation)", read_csharp(VIEWS / "MainWindow.ScriptAdaptations.cs"))

    def test_vm_subscriptions_pair_named_handlers_and_reject_queued_work_after_close(self):
        window = read_csharp(VIEWS / "MainWindow.xaml.cs")
        compact = " ".join(window.split())
        pairs = (
            ("ShutdownPromptRequested", "OnShutdownPromptRequested"),
            ("RequestNavigation", "OnVmNavigationRequested"),
            ("CalendarStartRequested", "OnVmCalendarStartRequested"),
            ("SessionsChanged", "OnVmChannelMenuChanged"),
            ("ChannelMenuChanged", "OnVmChannelMenuChanged"),
            ("PropertyChanged", "OnViewModelPropertyChanged"),
            ("Channels.CollectionChanged", "OnVmChannelsCollectionChanged"),
            ("Notifications.Changed", "OnVmNotificationsChanged"))
        for event, name in pairs:
            add = "VM." + event + " += " + name + ";"
            remove = "VM." + event + " -= " + name + ";"
            self.assertEqual(window.count(add), 1)
            self.assertEqual(window.count(remove), 1)
            self.assertGreater(window.index(remove), window.index("_windowSubscriptionsClosed = true;"))
            self.assertIn(remove, compact.split("Closed += (_, _) =>", 1)[1].split("Interlocked.Increment", 1)[0])
        event = method(window, "ReceiveWindowEvent")
        self.assertTrue(event.startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertIn("if (!_windowSubscriptionsClosed) apply();", event)
        self.assertTrue(method(window, "OnViewModelPropertyChanged").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertTrue(method(window, "RebuildChannelMenuItems").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertIn("_menuRebuildQueued = false; if (!_windowSubscriptionsClosed) RebuildChannelMenuItemsCore();", method(window, "RebuildChannelMenuItems"))
        self.assertTrue(method(window, "OnShutdownPromptRequested").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertTrue(method(window, "UpdateNotifyChrome").startswith("if (_windowSubscriptionsClosed) return;"))
