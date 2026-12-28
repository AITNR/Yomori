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
        legacy = read_csharp(VIEWS / "MainWindow.ScriptSettings.cs")
        self.assertIn("VM.EnsureInitialLegacyRemoteScope();", method(legacy, "EnsureInitialLegacyScopeSelection"))
        self.assertIn("if (HasLegacyLocalTasks) return;", method(source, "EnsureInitialLegacyRemoteScope"))
        self.assertIn("SelectedScope = firstRemote;", method(source, "EnsureInitialLegacyRemoteScope"))
        self.assertIn("VM.CanStartCurrentLegacyScope(scopeId)", method(legacy, "StartLegacyFromTasksPageAsync"))
        self.assertIn("SelectedScope is { Enabled: true, CanAddTask: true } current", source)
        self.assertIn("ChannelScopes.Contains(current)", source)
        self.assertIn("GetChannelRunControls(scopeId) is { Action: ChannelRunAction.Start, CanAct: true }", source)
        self.assertNotIn("VM.SelectedScope", legacy)
        self.assertNotIn("VM.ChannelScopes", method(legacy, "StartLegacyFromTasksPageAsync"))
        self.assertIn("{VM.LegacyScopeTaskCount}", window)
        self.assertNotIn("VM.ScopeTasks.Count", window)
        self.assertIn("LegacyScopeTaskCount => ScopeTasks.Count", source)
        renderer = read_csharp(VIEWS / "RdpView.xaml.cs")
        self.assertEqual(renderer.count("App.ViewModel.RdpSurfaceSoftwareOnly"), 2)
        self.assertNotIn("App.ViewModel.RdpSettings", renderer)
        self.assertIn("RdpSurfaceSoftwareOnly => RenderBackends.Normalize(RdpSettings.RenderBackend) == RenderBackends.Software", source)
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
            ("Notifications.Changed", "OnVmNotificationsChanged"))
        for event, name in pairs:
            add = "VM." + event + " += " + name + ";"
            remove = "VM." + event + " -= " + name + ";"
            self.assertEqual(window.count(add), 1)
            self.assertEqual(window.count(remove), 1)
            self.assertGreater(window.index(remove), window.index("_windowSubscriptionsClosed = true;"))
            self.assertIn(remove, compact.split("Closed += (_, _) =>", 1)[1].split("Interlocked.Increment", 1)[0])
        self.assertEqual(window.count("_windowChannelsSubscription = VM.WatchWindowChannels(OnVmChannelsCollectionChanged);"), 1)
        self.assertIn("_windowChannelsSubscription?.Dispose(); _windowChannelsSubscription = null;",
                      compact.split("Closed += (_, _) =>", 1)[1].split("Interlocked.Increment", 1)[0])
        self.assertNotIn("VM.Channels.CollectionChanged", window)
        source = read_csharp(APP / "ViewModels/MainViewModel.UiProjection.cs")
        self.assertIn("WatchWindowChannels(Action changed) => new PageCollectionSubscription(Channels, changed)", source)
        lease = read_csharp(APP / "ViewModels/MainViewModel.ReadOnlyPageSources.cs")
        self.assertIn("_source.CollectionChanged += OnChanged;", lease)
        self.assertIn("_source.CollectionChanged -= OnChanged;", lease)
        event = method(window, "ReceiveWindowEvent")
        self.assertTrue(event.startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertIn("if (!_windowSubscriptionsClosed) apply();", event)
        self.assertTrue(method(window, "OnViewModelPropertyChanged").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertTrue(method(window, "RebuildChannelMenuItems").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertIn("_menuRebuildQueued = false; if (!_windowSubscriptionsClosed) RebuildChannelMenuItemsCore();", method(window, "RebuildChannelMenuItems"))
        self.assertTrue(method(window, "OnShutdownPromptRequested").startswith("if (_windowSubscriptionsClosed) return;"))
        self.assertTrue(method(window, "UpdateNotifyChrome").startswith("if (_windowSubscriptionsClosed) return;"))
