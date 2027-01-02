"""Offline production UI-boundary checks, no compile or C# execution."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
    from .verify_tasks_script_settings import method_code
else:
    from _csharp_checks import method, read_csharp
    from verify_tasks_script_settings import method_code

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VIEWS = APP / "Views"
MODELS = APP / "ViewModels"


class MainWindowBoundaryChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.window = "\n".join(read_csharp(path, keep_literals=False) for path in sorted(VIEWS.glob("MainWindow*.cs")))
        cls.shell = read_csharp(MODELS / "HostPageModels.Shell.cs")

    def test_only_view_model_projects_window_preferences_and_channel_menu_data(self):
        window = self.window
        for forbidden in ("VM.Config.", "App.ViewModel", "new MainViewModel(", "ScheduleScriptAdaptationChecks(",
                          "CheckScriptAdaptations(", "ScriptAdaptationUpdates.", "ShutdownPromptRequested"):
            self.assertNotIn(forbidden, window)
        self.assertIn("internal IWindowShell VM => App.Shell;", window)
        self.assertEqual(method_code(window, "EnumerateChannelMenuEntries"), "{ return VM.CaptureChannelMenuEntries(); }")
        shell = " ".join(self.shell.split())
        self.assertIn("IWindowShell.CaptureChannelMenuEntries() => _shellChannels.Select(c => (c.Id, c.DisplayName,", shell)
        self.assertIn("var channels = (view?.Profile?.Channels ?? []).Select(c =>", shell)
        self.assertIn("view?.Surfaces?.FirstOrDefault(s => s.Channel == c.Id)", shell)
        self.assertIn("new HomeChannelView(c.Id, Name(view, c.Id), c.Enabled, online && (!ax || loggedIn)", shell)
        self.assertIn("_shellChannels = channels; ShellChannelsChanged?.Invoke();", shell)
        self.assertIn("var saved = VM.CaptureWindowPlacement();", method(window, "RestoreWindowPlacement"))
        placement = " ".join(read_csharp(MODELS / "HostPageModels.ShellPreferences.cs").split())
        self.assertIn("ShellWindow => Current?.Profile?.Window;", placement)
        self.assertIn("IWindowShell.CaptureWindowPlacement() => ShellWindow is { } w ? new(w.X, w.Y, w.Width, w.Height, w.Maximized)", placement)
        toolbar = method(window, "SyncToolbarContextualButtons")
        self.assertIn("CancelShutdownButton.Visibility = App.Session.Current?.ShutdownBatch != null ? Visibility.Visible : Visibility.Collapsed;", toolbar)
        self.assertNotIn("ShutdownAfterDone", toolbar)
        settings = read_csharp(VIEWS / "MainWindow.ScriptSettings.cs")
        self.assertIn("internal bool CalendarRequestClean", settings)
        self.assertNotIn("StartLegacyFromTasksPageAsync", settings)
        self.assertNotIn("VM.SelectedScope", settings)
        self.assertNotIn("VM.ScopeTasks.Count", window)
        renderer = read_csharp(VIEWS / "RdpView.xaml.cs")
        self.assertEqual(renderer.count("App.Renderer.RdpSurfaceSoftwareOnly"), 2)
        self.assertNotIn("App.ViewModel.RdpSettings", renderer)
        self.assertIn("IRenderView.RdpSurfaceSoftwareOnly => RenderBackends.Normalize(GraphicsSnapshot?.Profile?.Preferences?.RenderBackend) == RenderBackends.Software",
                      read_csharp(MODELS / "HostPageModels.Graphics.cs"))

    def test_legacy_projection_still_returns_values_and_disposable_subscriptions(self):
        source = read_csharp(MODELS / "MainViewModel.UiProjection.cs")
        projection = method_code(source, "CaptureChannelMenuEntries")
        self.assertIn("channel.Id, channel.DisplayName, channel.Host, channel.User, channel.Enabled)).ToArray();", projection)
        self.assertIn("session.ChannelId, session.DisplayName, session.TargetHost, session.TargetUser, session.StatusText, session.IsRemote, session.CompletionReported)).ToArray();", projection)
        self.assertIn("return ChannelMenuPolicy.BuildEntries(configured, sessions);", projection)
        self.assertNotIn("LegacyScopeTaskCount", source)
        self.assertIn("RdpSurfaceSoftwareOnly => RenderBackends.Normalize(RdpSettings.RenderBackend) == RenderBackends.Software", source)
        self.assertNotIn("CheckScriptAdaptations(", source)
        self.assertNotIn("ScriptAdaptationUpdates.", source)
        self.assertIn("WatchWindowChannels(Action changed) => new PageCollectionSubscription(Channels, changed)", source)
        lease = read_csharp(MODELS / "MainViewModel.ReadOnlyPageSources.cs")
        self.assertIn("_source.CollectionChanged += OnChanged;", lease)
        self.assertIn("_source.CollectionChanged -= OnChanged;", lease)

    def test_script_adaptation_refresh_and_detach_follow_the_host_session(self):
        app = read_csharp(APP / "App.xaml.cs")
        self.assertIn("window.Closed += OnClosed;", app)
        closed = method(app, "OnClosed")
        self.assertIn("_closed.Cancel(); Session.Changed -= OnSessionChanged; UiHangWatchdog.Stop(); PageModels.DetachSession();", closed)
        self.assertLess(closed.index("PageModels.DetachSession();"), closed.index("await Session.DisposeAsync();"))
        models = read_csharp(MODELS / "HostPageModels.cs")
        refresh = method(models, "RefreshPages")
        self.assertTrue(refresh.startswith("if (_detached) return;"))
        self.assertEqual(refresh.count("RefreshAdaptations();"), 1)
        detach = method(models, "DetachSession")
        self.assertIn("_detached = true; _session.Changed -= RefreshPages; DetachAdaptations();", detach)
        projection = read_csharp(MODELS / "HostPageModels.ScriptAdaptations.cs")
        self.assertIn("partial void RefreshAdaptations() => Adaptations.Refresh();", projection)
        self.assertIn("partial void DetachAdaptations() => _adaptations?.Dispose();", projection)
        check = method(projection, "CheckAsync")
        self.assertIn('await session.SendForEpochAsync(new("adaptation-check", Version: profile.Version), epoch, _stop.Token)', check)
        self.assertIn('if (!_disposed && _epoch == epoch) Failed("request", error);', check)
        self.assertIn("finally { _admitting = false; if (!_disposed) Notify(Changed); }", check)
        dispose = method(projection, "Dispose")
        self.assertTrue(dispose.startswith("if (_disposed) return; _disposed = true;"))
        self.assertIn("_generation++; Changed = LibraryChanged = IconsChanged = null; _stop.Cancel(); _stop.Dispose();", dispose)
        for path in (VIEWS / "SettingsPage.xaml.cs", VIEWS / "TaskEditorControl.ScriptCatalog.cs"):
            page = read_csharp(path, keep_literals=False)
            self.assertNotIn("ScriptAdaptationUpdates.", page)
            self.assertEqual(page.count("await App.PageModels.Adaptations.CheckAsync();"), 1)

    def test_host_owns_periodic_script_checks_and_cancels_them_on_dispose(self):
        host = APP.parent / "Yomori.Host"
        updates = read_csharp(host / "HostState.ScriptAdaptations.cs", keep_literals=False)
        self.assertIn("TickScriptAdaptations();", read_csharp(host / "HostState.cs", keep_literals=False))
        tick = method(updates, "TickScriptAdaptations")
        self.assertIn("if (!CanStartAdaptations) return;", tick)
        self.assertIn("_clock.GetElapsedTime(_adaptationStarted) >= TimeSpan.FromDays(1)", tick)
        self.assertIn("if (!AdaptationDesktop(peer, out var created)) continue; StartAdaptations(created, automatic: true);", tick)
        start = method(updates, "StartAdaptations")
        self.assertIn("if (_adaptationTask != null) return;", start)
        self.assertIn("ScriptAdaptationUpdates.CheckAsync(_config.WizardNetwork, correlation, _adaptationStop.Token)", start)
        self.assertIn("catch (Exception error) { FailureLog.Write(", start)
        self.assertIn("_adaptations = _adaptations with { Checking = false,", start)
        self.assertIn("StopScriptAdaptations();", method(read_csharp(host / "HostState.Graphics.cs"), "Dispose"))
        self.assertIn("_adaptationStop.Cancel(); _adaptationStop.Dispose();", method(updates, "StopScriptAdaptations"))

    def test_interface_exit_shares_bounded_cleanup_with_unexpected_close(self):
        release = method(self.window, "ReleaseWindowCoreAsync")
        self.assertIn("ReleaseWindowAsync() => _releaseWindow ??= ReleaseWindowCoreAsync();", self.window)
        self.assertIn("await ReleaseWindowAsync(); if (!_windowSubscriptionsClosed) { try { Close(); }",
                      method(self.window, "ExitInterfaceAsync"))
        self.assertIn("() => _ = ReleaseWindowAsync(), correlation);", method(self.window, "MainWindow"))
        self.assertRegex(release, r"try \{ await App\.PageModels\.ReleaseGraphicsAsync\(\)\.WaitAsync\(TimeSpan\.FromSeconds\(\d+\)\); \} "
                                  r"catch \(Exception error\) \{ FailureLog\.Write\([^;]+; \} "
                                  r"try \{ await App\.Session\.DisposeAsync\(\)\.AsTask\(\)\.WaitAsync\(TimeSpan\.FromSeconds\(\d+\)\); \} "
                                  r"catch \(Exception error\) \{ FailureLog\.Write\(")
        session = read_csharp(MODELS / "HostSession.cs")
        self.assertIn("lock (_lifecycle) return new(_dispose ??= StopWatchingAsync());", method(session, "DisposeAsync"))
        self.assertIn("_lifetime.Cancel(); Changed = null; if (_watch != null) await _watch.ConfigureAwait(false);",
                      method(session, "StopWatchingAsync"))

    def test_vm_subscriptions_pair_named_handlers_and_reject_queued_work_after_close(self):
        window = self.window
        ctor = method(window, "MainWindow")
        closed = ctor.split("Closed += (_, _) => {", 1)[1].split("};", 1)[0]
        self.assertTrue(closed.strip().startswith("if (_windowSubscriptionsClosed) return; _windowSubscriptionsClosed = true;"))
        pairs = (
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
            self.assertIn(remove, closed)
        self.assertEqual(window.count("App.Session.Changed += OnHostChanged;"), 1)
        self.assertIn("App.Session.Changed -= OnHostChanged;", closed)
        self.assertIn("App.Session.Changed -= OnHostChanged;", method(window, "ReleaseWindowCoreAsync"))
        self.assertIn("home.DeactivateHome();", closed)
        self.assertIn("StopChannelMenuAnimations, correlation);", closed)
        self.assertIn("StopSideStatusAnimation, correlation);", closed)
        self.assertIn("ReleaseWindowAsync()", closed)
        self.assertEqual(window.count("_windowChannelsSubscription = VM.WatchWindowChannels(OnVmChannelsCollectionChanged);"), 1)
        self.assertIn("_windowChannelsSubscription?.Dispose(); _windowChannelsSubscription = null;", closed)
        self.assertNotIn("VM.Channels.CollectionChanged", window)
        self.assertIn("IWindowShell.WatchWindowChannels(Action changed) => WatchShellChannels(changed);", self.shell)
        self.assertIn("ShellChannelsChanged += changed; return new ShellSubscription(() => ShellChannelsChanged -= changed);",
                      method(self.shell, "WatchShellChannels"))
        self.assertIn("Interlocked.Exchange(ref _remove, null)?.Invoke();", self.shell)
        self.assertTrue(method(window, "OnHostChanged").startswith("if (_windowSubscriptionsClosed || _exiting || _closingHost) return;"))
        self.assertIn("_promptedShutdown != (view.Position.Epoch, batch)", method(window, "OnHostChanged"))
        self.assertIn("&& !_windowSubscriptionsClosed) await App.PageModels.ShellCancelShutdownAsync(basis);",
                      method(window, "ShowShutdownPromptAsync"))
        self.assertTrue(method(window, "UpdateNotifyChrome").startswith("if (_windowSubscriptionsClosed) return;"))

    def test_window_dispatch_rechecks_exit_and_never_runs_rejected_work_inline(self):
        for name in ("ReceiveWindowEvent", "QueueWindowEvent", "OnViewModelPropertyChanged",
                     "RebuildChannelMenuItems", "RefreshSideStatus", "Announce"):
            self.assertTrue(method(self.window, name).startswith("if (_windowSubscriptionsClosed || _exiting) return;"), name)
        self.assertIn("if (_windowQueue.HasThreadAccess) apply(); else QueueWindowEvent(apply);",
                      method(self.window, "ReceiveWindowEvent"))
        queued = method(self.window, "QueueWindowEvent")
        self.assertEqual(queued.count("apply();"), 1)
        self.assertIn("if (!_windowQueue.TryEnqueue(priority, () => { if (!_windowSubscriptionsClosed && !_exiting) apply(); "
                      "})) FailureLog.Write(", queued)
        self.assertIn("_menuRebuildQueued = false; if (!_windowSubscriptionsClosed && !_exiting) RebuildChannelMenuItemsCore();",
                      method(self.window, "RebuildChannelMenuItems"))
        self.assertIn("args.Cancel = true; QueueWindowEvent(() => _ = HandleCloseRequestAsync(ExitChoice.Policy));",
                      method(self.window, "OnAppWindowClosing"))
        self.assertIn("QueueWindowEvent(RefreshTitleBarPassthroughRegions, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low)",
                      method(self.window, "UpdateHeaderSpace"))
        self.assertIn("ReceiveWindowEvent(() => SyncSemanticThemePalette(", method(self.window, "OnGlassLevelChanged"))
        self.assertIn("QueueWindowEvent(() => OnViewModelPropertyChanged(sender, e));", method(self.window, "OnViewModelPropertyChanged"))
        self.assertIn("QueueWindowEvent(RefreshSideStatus);", method(self.window, "RefreshSideStatus"))
        self.assertIn("QueueWindowEvent(() => Announce(message, assertive));", method(self.window, "Announce"))
        status = method(self.window, "PlaySideStatusTransition")
        for board in ("board", "inBoard"):
            self.assertIn(f"if (_windowSubscriptionsClosed || _exiting || _sideStatusBoard != {board}) return; "
                          f"_sideStatusBoard = null; {board}.Stop();", status)
        self.assertIn("if (!_menuEntranceBoards.Remove(board) || _windowSubscriptionsClosed || _exiting) return;",
                      method(self.window, "PlayChannelMenuEntrance"))
