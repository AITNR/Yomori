using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    // Page callers get values and notification-only leases, never the mutable collection or its event args.
    private sealed class PageCollectionSubscription : IDisposable
    {
        private readonly INotifyCollectionChanged _source;
        private Action? _changed;

        internal PageCollectionSubscription(INotifyCollectionChanged source, Action changed)
        {
            _source = source;
            _changed = changed;
            _source.CollectionChanged += OnChanged;
        }

        private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e) => Volatile.Read(ref _changed)?.Invoke();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _changed, null) is not null)
                _source.CollectionChanged -= OnChanged;
        }
    }

    internal IDisposable WatchHomeScopeTasks(Action changed) => new PageCollectionSubscription(ScopeTasks, changed);
    internal IDisposable WatchHomeChannels(Action changed) => new PageCollectionSubscription(Channels, changed);
    internal bool HasHomeChannels => Channels.Count != 0;

    internal sealed record HomeChannelView(string Id, string DisplayName, bool Enabled, bool Connected,
        bool LoginPending, bool Connecting, bool MstscaxLoggedIn);

    internal IReadOnlyList<HomeChannelView> CaptureHomeChannels()
    {
        var result = new List<HomeChannelView>(Channels.Count);
        foreach (var channel in Channels)
        {
            var embedClient = GetSurfaceClient(channel.Id);
            var mstscaxState = MstscaxState(channel.Id);
            var mstscaxLoggedIn = GetMstscaxSurface(channel.Id)?.IsLoginComplete == true;
            var connected = embedClient?.State == RdpClientState.Connected || mstscaxLoggedIn;
            var loginPending = mstscaxState == MstscaxSurfaceState.Connected && !mstscaxLoggedIn;
            var connecting = embedClient?.State == RdpClientState.Connecting
                             || mstscaxState == MstscaxSurfaceState.Connecting;
            result.Add(new(channel.Id, channel.DisplayName, channel.Enabled, connected, loginPending, connecting, mstscaxLoggedIn));
        }
        return result.AsReadOnly();
    }

    internal sealed record CalendarPageChannel(string Id, string DisplayName);

    // Preserve configured order and raw IDs; each calendar page retains its own existing matching rules.
    internal IReadOnlyList<CalendarPageChannel> CaptureCalendarPageChannels() =>
        Array.AsReadOnly(Config.Rdp.Channels.Where(channel => channel is not null)
            .Select(channel => new CalendarPageChannel(channel.Id, channel.DisplayName)).ToArray());

    internal IReadOnlyList<string> CaptureStatsPageSourceLabels() =>
        Array.AsReadOnly(StatsSourcePlanner.Plan(Config.Rdp, null).Select(source => source.Label).ToArray());

    internal readonly record struct StatsTimelineLogSource(string? Channel, string? ScriptPath);

    // This is resolved on the caller's original thread before the asynchronous log I/O starts.
    // No task, channel, or configuration object is retained by the page or its worker.
    internal StatsTimelineLogSource CaptureStatsTimelineLogSource(string source, string taskName,
        string errorChannel, string? screenshotPath)
    {
        var rdp = Config.Rdp;
        var channel = ResolveStatsTimelineChannel(rdp, source, errorChannel, screenshotPath);
        if (channel is null) return new(null, null);

        var paths = Config.Tasks.Where(task =>
                string.Equals(task.DisplayName, taskName, StringComparison.OrdinalIgnoreCase) &&
                (channel == ExternalLogStore.LocalChannelTag
                    ? !rdp.Enabled || string.IsNullOrEmpty(task.ChannelId)
                    : rdp.Channels.Any(configured => configured.Id == task.ChannelId &&
                        string.Equals(Path.GetFileName(RdpChannelPaths.AgentBridgeDir(configured.User)),
                            channel, StringComparison.OrdinalIgnoreCase))))
            .Select(task => task.ScriptPath).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(channel, paths.Length == 1 ? paths[0] : null);
    }

    private static string? ResolveStatsTimelineChannel(RdpConfig rdp, string source, string errorChannel,
        string? screenshotPath)
    {
        if (errorChannel.Length > 0) return errorChannel;
        if (source == StatsSourcePlanner.LocalLabel)
            return ExternalLogStore.LocalChannelTag;

        var bridgePaths = StatsSourcePlanner.Plan(rdp, null)
            .Where(candidate => candidate.Kind == StatsSourceKind.Bridge && candidate.Label == source)
            .Select(candidate => candidate.TimelineBridgePath)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var screenshotDirectory = Path.GetDirectoryName(screenshotPath);
        var screenshotBridge = Path.GetDirectoryName(screenshotDirectory);
        var bridge = bridgePaths.FirstOrDefault(path =>
            string.Equals(path, screenshotBridge, StringComparison.OrdinalIgnoreCase));
        return Path.GetFileName(bridge ?? (bridgePaths.Length == 1 ? bridgePaths[0] : null));
    }

    // Freeze the existing archive source and unambiguous script-path projection before background analysis.
    internal TaskLogArchiveReplay.Source[] CaptureStatsTimelineArchiveSources()
    {
        var local = ExternalLogStore.LocalChannelTag;
        var rdp = Config.Rdp;
        var channels = rdp.Channels;
        string TaskChannel(TaskConfig task) => !rdp.Enabled || string.IsNullOrEmpty(task.ChannelId)
            ? local : ExternalLogStore.SanitizeTag(RdpChannelPaths.Slug(channels.FirstOrDefault(channel => channel.Id == task.ChannelId)?.User));
        var scripts = Config.Tasks.Where(task => !string.IsNullOrWhiteSpace(task.ScriptPath))
            .ToLookup(TaskChannel, StringComparer.OrdinalIgnoreCase);
        var sources = StatsSourcePlanner.Plan(rdp, null).Where(source => source.Kind == StatsSourceKind.Bridge)
            .Select(source => (Channel: ExternalLogStore.SanitizeTag(Path.GetFileName(source.TimelineBridgePath)),
                Label: source.Label, Directory: source.TimelineBridgePath ?? source.Path))
            .Prepend((Channel: local, Label: StatsSourcePlanner.LocalLabel, Directory: AppPaths.LogDir));
        return sources.DistinctBy(source => source.Channel, StringComparer.OrdinalIgnoreCase)
            .Select(source => new TaskLogArchiveReplay.Source(source.Channel, source.Label,
                Path.Combine(source.Directory, AgentArtifactSink.ShotDirName), scripts[source.Channel]
                    .GroupBy(task => task.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Select(task => task.ScriptPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                    .ToDictionary(group => group.Key, group => group.First().ScriptPath, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }
}
