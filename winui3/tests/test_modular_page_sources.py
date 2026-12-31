"""P11 read-only page-source checks; no Windows, UI or product code is executed."""

from pathlib import Path
import re
import unittest

if __package__:
    from .verify_tasks_script_settings import mask_csharp, matching_delimiter
else:
    from verify_tasks_script_settings import mask_csharp, matching_delimiter

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
VM = "ViewModels/MainViewModel.ReadOnlyPageSources.cs"
HOME = "Views/HomePage.xaml.cs"
STATS_LOG = "Views/StatsPage.ErrorLog.cs"
STATS_ANALYSIS = "Views/StatsPage.LogAnalysis.cs"
STATS_PAGE = "Views/StatsPage.xaml.cs"
DAILY_CHANNELS = "Views/DailyOrchestrationPage.Channels.cs"
DAILY_PLAN = "Views/DailyOrchestrationPage.Plan.cs"
WORKSPACE_QUEUES = "Views/TaskWorkspacePage.Queues.cs"
WORKSPACE_CALENDAR = "Views/TaskWorkspacePage.Calendar.cs"
PAGES = (HOME, STATS_LOG, STATS_ANALYSIS, STATS_PAGE, DAILY_CHANNELS, DAILY_PLAN, WORKSPACE_QUEUES, WORKSPACE_CALENDAR)


def executable(text):
    return mask_csharp(text, keep_interpolations=True)


def compact(text):
    return "".join(text.split())


def body(text, marker):
    masked = executable(text)
    start = masked.index(marker)
    opening = masked.index("{", start + len(marker))
    closing = matching_delimiter(masked, opening, "{", "}")
    if closing < 0:
        raise AssertionError("Unbalanced source block: " + marker)
    return compact(masked[opening + 1:closing])


def ordered(text, *anchors):
    for anchor in anchors:
        _, found, text = text.partition(compact(anchor))
        if not found:
            raise AssertionError("Missing or out of order: " + anchor)


class ReadOnlyPageSources(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.files = {name: (APP / name).read_text(encoding="utf-8-sig") for name in (VM, *PAGES)}

    def check_no_live_sources(self, files):
        for page in PAGES:
            code = executable(files[page])
            self.assertNotRegex(code, r"\bVM\s*\.\s*(?:Config|Tasks|ScopeTasks|Channels|GetSurfaceClient|GetMstscaxSurface|MstscaxState)\b", page)
        self.assertNotRegex(executable(files[VM]), r"\b(?:SaveConfig|ProcessLauncher|RdpNative|Task\s*\.\s*Run|WriteConfig)\b")

    def test_selected_pages_never_receive_mutable_configuration_or_surface_handles(self):
        self.check_no_live_sources(self.files)
        # Actual executable uses in interpolated strings also fail, unlike comments.
        changed = dict(self.files)
        changed[DAILY_PLAN] = changed[DAILY_PLAN] + '\nstring Invalid = $"value {VM.Config.Rdp}";\n'
        with self.assertRaises(AssertionError):
            self.check_no_live_sources(changed)
        changed[DAILY_PLAN] = self.files[DAILY_PLAN] + "\n// VM.Config.Tasks is not executable.\n"
        self.check_no_live_sources(changed)

    def check_home(self, files):
        host = compact(executable(files[VM]))
        self.assertNotIn("WatchHomeScopeTasks", host)
        self.assertIn("WatchHomeChannels(Actionchanged)=>newPageCollectionSubscription(Channels,changed);", host)
        self.assertIn("HasHomeChannels=>Channels.Count!=0;", host)
        self.assertIn("privatevoidOnChanged(object?sender,NotifyCollectionChangedEventArgse)=>Volatile.Read(ref_changed)?.Invoke();", host)
        ordered(body(files[VM], "PageCollectionSubscription(INotifyCollectionChanged source, Action changed)"),
                "_source = source;", "_changed = changed;", "_source.CollectionChanged += OnChanged;")
        self.assertEqual(body(files[VM], "public void Dispose()"),
                         "if(Interlocked.Exchange(ref_changed,null)isnotnull)_source.CollectionChanged-=OnChanged;")
        enter = body(files[HOME], "OnNavigatedTo(NavigationEventArgs e)")
        ordered(enter, "if (_isPageActive) return;", "_isPageActive = true;",
                "_homeChannelsSubscription = VM.WatchHomeChannels(OnChannelsCollectionChanged);",
                "RefreshAllStageWidgets();")
        leave = body(files[HOME], "OnNavigatedFrom(NavigationEventArgs e)")
        ordered(leave, "DeactivateHome();", "base.OnNavigatedFrom(e);")
        self.assertIn("DeactivateHome();", body(files[HOME], "OnWorkspaceUnloaded(object sender, RoutedEventArgs e)"))
        cleanup = body(files[HOME], "private void DeactivateHome()")
        ordered(cleanup, "_isPageActive = false;", "VM.PropertyChanged -= OnVmPropertyChanged;",
                "VM.ChannelMenuChanged -= OnChannelsOrScopeChanged;", "_homeChannelsSubscription?.Dispose();",
                "_homeChannelsSubscription = null;")
        change = body(files[HOME], "OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)")
        ordered(change, "if (e.PropertyName is nameof(PageChange.Channels)) {", "_homeChannelsSubscription?.Dispose();",
                "_homeChannelsSubscription = VM.WatchHomeChannels(OnChannelsCollectionChanged);", "RefreshAllStageWidgets();", "return;")
        self.assertEqual(body(files[HOME], "OnChannelsCollectionChanged()"), "if(_isPageActive){RefreshAllStageWidgets();}")
        self.assertNotIn("WatchHomeScopeTasks", files[HOME])
        self.assertIn("VM.CaptureHomeCalendar()", files[HOME])
        projection = body(files[VM], "CaptureHomeChannels()")
        ordered(projection, "foreach (var channel in Channels)", "var embedClient = GetSurfaceClient(channel.Id);",
                "var mstscaxState = MstscaxState(channel.Id);", "var mstscaxLoggedIn = GetMstscaxSurface(channel.Id)?.IsLoginComplete == true;",
                "var connected = embedClient?.State == RdpClientState.Connected || mstscaxLoggedIn;",
                "var loginPending = mstscaxState == MstscaxSurfaceState.Connected && !mstscaxLoggedIn;",
                "var connecting = embedClient?.State == RdpClientState.Connecting || mstscaxState == MstscaxSurfaceState.Connecting;",
                "result.Add(new(channel.Id, channel.DisplayName, channel.Enabled, connected, loginPending, connecting, mstscaxLoggedIn));",
                "return result.AsReadOnly();")
        draw = body(files[HOME], "private void RefreshChannelsAndDock()")
        ordered(draw, "var channels = VM.CaptureHomeChannels();", "if (channels.Count == 0)", "foreach (var ch in channels)",
                "var mstscaxLoggedIn = ch.MstscaxLoggedIn;", "var connected = ch.Connected;", "var loginPending = ch.LoginPending;",
                "var connecting = ch.Connecting;", "var channelId = ch.Id;")
        self.assertIn("VM.HasHomeChannels", executable(files[HOME]))

    def test_home_keeps_original_collection_refresh_frequency_and_detaches(self):
        self.check_home(self.files)

    def check_stats(self, files):
        host = compact(executable(files[VM]))
        self.assertIn("CaptureStatsPageSourceLabels()=>Array.AsReadOnly(StatsSourcePlanner.Plan(Config.Rdp,null).Select(source=>source.Label).ToArray());", host)
        log = body(files[VM], "CaptureStatsTimelineLogSource(string source, string taskName,")
        ordered(log, "var rdp = Config.Rdp;", "var channel = ResolveStatsTimelineChannel(rdp, source, errorChannel, screenshotPath);",
                "if (channel is null) return new(null, null);", "ReadHistoricalScriptPaths().Where(item =>",
                "string.Equals(item.Channel, channel, StringComparison.OrdinalIgnoreCase)",
                "string.Equals(item.Name, taskName, StringComparison.OrdinalIgnoreCase)",
                ".Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();",
                "return new(channel, paths.Length == 1 ? paths[0] : null);")
        history = body(files[VM], "private IReadOnlyList<(string Channel, string Name, string Path)> ReadHistoricalScriptPaths()")
        ordered(history, "DispatchedScriptSources.Snapshot()", "doc = CalendarPlans.Read()",
                "doc.Daily.Concat(doc.Week.Values.SelectMany(s => s)).Concat(doc.Days.Values.SelectMany(s => s))",
                "allSlots.SelectMany(slot => slot.Queues)", "remote.Count != 1", "defs.Count != 1 || defs[0].Archived",
                "bindings.Count > 1", "bindings[0].TargetKey != _calendar.CalendarTargetKey(id)",
                "known.Contains", "group.Select(i => i.Scope +", "i.Definition).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1",
                "group.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1")
        channel = body(files[VM], "private static string? ResolveStatsTimelineChannel(")
        ordered(channel, "if (errorChannel.Length > 0) return errorChannel;", "if (source == StatsSourcePlanner.LocalLabel)",
                "return ExternalLogStore.LocalChannelTag;", "StatsSourcePlanner.Plan(rdp, null)",
                "candidate.Kind == StatsSourceKind.Bridge && candidate.Label == source", "candidate.TimelineBridgePath",
                ".Distinct(StringComparer.OrdinalIgnoreCase).ToArray();", "var screenshotDirectory = Path.GetDirectoryName(screenshotPath);",
                "var screenshotBridge = Path.GetDirectoryName(screenshotDirectory);", "string.Equals(path, screenshotBridge, StringComparison.OrdinalIgnoreCase)",
                "return Path.GetFileName(bridge ?? (bridgePaths.Length == 1 ? bridgePaths[0] : null));")
        archive = body(files[VM], "CaptureStatsTimelineArchiveSources()")
        ordered(archive, "var rdp = Config.Rdp;", "ReadHistoricalScriptPaths().ToLookup(item => item.Channel, StringComparer.OrdinalIgnoreCase)",
                "StatsSourcePlanner.Plan(rdp, null).Where(source => source.Kind == StatsSourceKind.Bridge)",
                "source.TimelineBridgePath ?? source.Path", ".Prepend((Channel: local, Label: StatsSourcePlanner.LocalLabel, Directory: AppPaths.LogDir))",
                "sources.DistinctBy(source => source.Channel, StringComparer.OrdinalIgnoreCase)",
                ".GroupBy(task => task.Name, StringComparer.OrdinalIgnoreCase)",
                ".Where(group => group.Select(task => task.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)",
                ".ToDictionary(group => group.Key, group => group.First().Path, StringComparer.OrdinalIgnoreCase)", ".ToArray();")
        page_log = body(files[STATS_LOG], "LoadTimelineErrorLogAsync(TimelineEvent item)")
        ordered(page_log, "VM.CaptureStatsTimelineLogSource(item.Source, item.Task, item.Error.Channel, item.Error.ScreenshotPath);",
                "var channel = source.Channel;", "if (channel is null)", "return Task.Run(() => ReadTimelineErrorLog(item, channel) with { ScriptPath = source.ScriptPath });")
        analysis = compact(executable(files[STATS_ANALYSIS]))
        self.assertIn("TimelineArchiveSources()=>VM.CaptureStatsTimelineArchiveSources();", analysis)
        ordered(analysis, "sources = TimelineArchiveSources();", "(archives, events) = await Task.Run(",
                "TaskLogArchiveReplay.Load(day, sources, cancellation, analyze)", "finally { if (!cancellation.IsCancellationRequested) _readingFindings = false; }",
                "if (cancellation.IsCancellationRequested) return;", "!ReferenceEquals(runs, VM.StatsRuns)", "_findings = events;",
                "TaskLogArchiveReplay.ReplayAsync(archives, sources, runs, cancellation)", "if (cancellation.IsCancellationRequested) return;")
        self.assertIn("VM.CaptureStatsPageSourceLabels()", executable(files[STATS_PAGE]))

    def test_stats_archive_and_log_sources_are_captured_before_async_work(self):
        self.check_stats(self.files)

    def check_calendar(self, files):
        vm = compact(executable(files[VM]))
        self.assertIn("CaptureCalendarPageChannels()=>Array.AsReadOnly(Config.Rdp.Channels.Where(channel=>channelisnotnull).Select(channel=>newCalendarPageChannel(channel.Id,channel.DisplayName)).ToArray());", vm)
        build = body(files[DAILY_CHANNELS], "BuildChannels()")
        ordered(build, "_channels.Clear();", "foreach (var channel in VM.CaptureCalendarPageChannels())",
                "!string.IsNullOrWhiteSpace(channel.Id)", "_channels.TryAdd(channel.Id.Trim(), channel.DisplayName);", "Distinct(Ids)")
        daily = compact(executable(files[DAILY_CHANNELS]))
        ordered(daily, "if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;",
                "IndexScripts();", "var allowed = CandidateDefinitions(id).Select(definition => definition.Id.Trim()).ToHashSet(Ids);",
                "if (chosen.Any(task => !allowed.Contains(task)) || id.Length != 0 && !VM.CaptureCalendarPageChannels().Any(c => Ids.Equals(id, c.Id)))",
                "return;", "var changed = Edit(id, queue =>")
        workspace = compact(executable(files[WORKSPACE_QUEUES]))
        self.assertIn("ChannelName(stringid)=>ChannelName(id,VM.CaptureCalendarPageChannels());", workspace)
        self.assertIn("channels.FirstOrDefault(c=>c.Id==id)?.DisplayName", workspace)
        picker = body(files[WORKSPACE_QUEUES], "ChannelPicker(IEnumerable<string>? excluded = null)")
        ordered(picker, "var channels = VM.CaptureCalendarPageChannels();", "excluded?.Contains(id, StringComparer.OrdinalIgnoreCase) != true",
                "Content = ChannelName(id, channels), Tag = id", "foreach (var channel in channels) Add(channel.Id);", "return combo;")
        self.assertEqual(picker.count("CaptureCalendarPageChannels("), 1)
        for page in (DAILY_PLAN, WORKSPACE_CALENDAR):
            self.assertNotIn("AutoStartTasks", executable(files[page]))

    def test_calendar_channel_choices_are_values_and_fresh_recheck_keeps_existing_matching(self):
        self.check_calendar(self.files)

    def test_lost_lease_stale_channel_and_ambiguous_stats_source_mutations_are_rejected(self):
        cases = (
            (HOME, "_homeChannelsSubscription = null;", "// _homeChannelsSubscription = null;", self.check_home),
            (VM, "_source.CollectionChanged -= OnChanged;", "_changed = null;", self.check_home),
            (VM, "|| mstscaxLoggedIn;", "|| mstscaxState == MstscaxSurfaceState.Connected;", self.check_home),
            (VM, "paths.Length == 1 ? paths[0] : null", "paths.Length > 0 ? paths[0] : null", self.check_stats),
            (STATS_LOG, "ScriptPath = source.ScriptPath", "ScriptPath = VM.Config.Tasks.First().ScriptPath", self.check_no_live_sources),
            (DAILY_CHANNELS, "!VM.CaptureCalendarPageChannels().Any(c => Ids.Equals(id, c.Id))", "!_channels.ContainsKey(id)", self.check_calendar),
            (WORKSPACE_QUEUES, "channels.FirstOrDefault(c => c.Id == id)", "channels.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))", self.check_calendar),
        )
        for file, before, after, check in cases:
            with self.subTest(mutation=before):
                changed = dict(self.files)
                self.assertEqual(changed[file].count(before), 1)
                changed[file] = changed[file].replace(before, after)
                with self.assertRaises(AssertionError):
                    check(changed)


if __name__ == "__main__":
    unittest.main()
