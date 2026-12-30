using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed record HomeChannelView(string Id, string DisplayName, bool Enabled, bool Connected,
    bool LoginPending, bool Connecting, bool MstscaxLoggedIn);

internal sealed record CalendarPageChannel(string Id, string DisplayName);

internal readonly record struct StatsTimelineLogSource(string? Channel, string? ScriptPath);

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

    internal IDisposable WatchHomeChannels(Action changed) => new PageCollectionSubscription(Channels, changed);
    internal bool HasHomeChannels => Channels.Count != 0;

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

    // Preserve configured order and raw IDs; each calendar page retains its own existing matching rules.
    internal IReadOnlyList<CalendarPageChannel> CaptureCalendarPageChannels() =>
        Array.AsReadOnly(Config.Rdp.Channels.Where(channel => channel is not null)
            .Select(channel => new CalendarPageChannel(channel.Id, channel.DisplayName)).ToArray());

    internal IReadOnlyList<string> CaptureStatsPageSourceLabels() =>
        Array.AsReadOnly(StatsSourcePlanner.Plan(Config.Rdp, null).Select(source => source.Label).ToArray());

    // This is resolved on the caller's original thread before the asynchronous log I/O starts.
    // No task, channel, or configuration object is retained by the page or its worker.
    internal StatsTimelineLogSource CaptureStatsTimelineLogSource(string source, string taskName,
        string errorChannel, string? screenshotPath)
    {
        var rdp = Config.Rdp;
        var channel = ResolveStatsTimelineChannel(rdp, source, errorChannel, screenshotPath);
        if (channel is null) return new(null, null);

        var paths = ReadHistoricalScriptPaths().Where(item =>
                string.Equals(item.Channel, channel, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Name, taskName, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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

    private IReadOnlyList<(string Channel, string Name, string Path)> ReadHistoricalScriptPaths()
    {
        var actual = DispatchedScriptSources.Snapshot().Where(i => !string.IsNullOrWhiteSpace(i.Path))
            .Select(i => (i.Channel, i.Name, i.Path)).Distinct().ToList();
        var known = actual.Select(i => i.Channel + "\u001f" + i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CalendarDocument doc;
        try { doc = CalendarPlans.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { FailureLog.Write("stats.calendar-source-unavailable", error, localOnly: true); return actual; }
        var allSlots = doc.Daily.Concat(doc.Week.Values.SelectMany(s => s)).Concat(doc.Days.Values.SelectMany(s => s));
        var candidates = new List<(string Channel, string Name, string Path, string Scope, string Definition)>();
        foreach (var queue in allSlots.SelectMany(slot => slot.Queues))
        {
            var id = queue.ChannelId;
            var remote = Config.Rdp.Channels.Where(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (id.Length != 0 && remote.Count != 1) continue;
            var channel = id.Length == 0 ? ExternalLogStore.LocalChannelTag : ExternalLogStore.SanitizeTag(RdpChannelPaths.Slug(remote[0].User));
            foreach (var entry in queue.Entries.Where(e => !string.IsNullOrWhiteSpace(e.TaskId)))
            {
                var defs = doc.Library.Where(d => string.Equals(d.Id, entry.TaskId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (defs.Count != 1 || defs[0].Archived) continue;
                var task = defs[0].Task;
                var bindings = doc.Bindings.Where(b => string.Equals(b.TaskId, entry.TaskId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.ChannelId, id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (bindings.Count > 1 || (bindings.Count == 1 && bindings[0].TargetKey != _calendar.CalendarTargetKey(id))) continue;
                var path = bindings.FirstOrDefault()?.ScriptPath ?? task.ScriptPath;
                if (!string.IsNullOrWhiteSpace(path) && !known.Contains(channel + "\u001f" + task.DisplayName))
                    candidates.Add((channel, task.DisplayName, path, id, defs[0].Id));
            }
        }
        foreach (var group in candidates.GroupBy(i => i.Channel + "\u001f" + i.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Multiple source definitions or accounts with the same displayed name are not a historical identity.
            if (group.Select(i => i.Scope + "\u001f" + i.Definition).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                group.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) continue;
            var one = group.First();
            actual.Add((one.Channel, one.Name, one.Path));
        }
        return actual;
    }

    // Freeze the existing archive source and unambiguous script-path projection before background analysis.
    internal TaskLogArchiveReplay.Source[] CaptureStatsTimelineArchiveSources()
    {
        var local = ExternalLogStore.LocalChannelTag;
        var rdp = Config.Rdp;
        var scripts = ReadHistoricalScriptPaths().ToLookup(item => item.Channel, StringComparer.OrdinalIgnoreCase);
        var sources = StatsSourcePlanner.Plan(rdp, null).Where(source => source.Kind == StatsSourceKind.Bridge)
            .Select(source => (Channel: ExternalLogStore.SanitizeTag(Path.GetFileName(source.TimelineBridgePath)),
                Label: source.Label, Directory: source.TimelineBridgePath ?? source.Path))
            .Prepend((Channel: local, Label: StatsSourcePlanner.LocalLabel, Directory: AppPaths.LogDir));
        return sources.DistinctBy(source => source.Channel, StringComparer.OrdinalIgnoreCase)
            .Select(source => new TaskLogArchiveReplay.Source(source.Channel, source.Label,
                Path.Combine(source.Directory, AgentArtifactSink.ShotDirName), scripts[source.Channel]
                    .GroupBy(task => task.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Select(task => task.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                    .ToDictionary(group => group.Key, group => group.First().Path, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }
}
