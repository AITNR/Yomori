using System.Globalization;
using Yomori.Models;

namespace Yomori.Services;

internal static class TaskLogArchiveReplay
{
    internal sealed record Archive(string Path, string Channel, string Source, DateTime Day,
        long Creation, long Length, TaskLogFindings.Scan Scan, TaskLogFindings.LiveRow[] Live, string ReplayId)
    {
        internal bool Pending => Scan.Offset < Length;
    }

    internal sealed record Source(string Channel, string Label, string Shots, IReadOnlyDictionary<string, string> Scripts);

    private const int CheckpointRows = 128;
    private const int ContextRows = 16;

    internal static Archive[] Load(DateTime day, IReadOnlyList<Source> sources, CancellationToken cancellation, bool analyze)
    {
        var roots = ExternalLogStore.ViewRoots();
        var archives = new List<Archive>();
        var identity = analyze ? TaskLogModel.Identity : null;
        foreach (var source in sources)
        {
            var relative = Path.GetRelativePath(ExternalLogStore.RootDir, ExternalLogStore.TodayFilePath(source.Channel, day));
            foreach (var root in roots)
            {
                cancellation.ThrowIfCancellationRequested();
                string? replayId = null;
                try
                {
                    var path = Path.Combine(root.Path, relative);
                    var file = new FileInfo(path);
                    var length = file.Length;
                    var creation = file.CreationTimeUtc.Ticks;
                    replayId = Guid.NewGuid().ToString("N");
                    var scan = analyze ? TaskLogFindings.ReadScan(path, creation, length, replayId)
                        : new TaskLogFindings.Scan(creation, 0, Array.Empty<TaskLogFindings.ArchiveLine>(),
                            Array.Empty<TaskLogFindings.Finding>(), string.Empty);
                    var live = TaskLogFindings.ReadLive(path, creation, length,
                        scan.Errors.Select(finding => finding.Offset).ToHashSet(), cancellation, errorsOnly: !analyze,
                        model: identity, correlation: replayId).ToArray();
                    archives.Add(new Archive(path, source.Channel, source.Label, day, creation, length, scan, live, replayId));
                }
                catch (Exception error) when (replayId is null && error is (FileNotFoundException or DirectoryNotFoundException)) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.task-log-archive-repla.load.da34e973", handledRoute: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("task-log-replay.open-archive", error, replayId ?? source.Channel);
                }
            }
        }
        return archives.ToArray();
    }

    internal static RuntimeStatsRun? FindRun(IEnumerable<RuntimeStatsRun> runs, string channel,
        TaskLogFindings.Finding finding) => RuntimeRunIndex.FindUnique(runs, channel, finding);

    internal static async Task<bool> ReplayAsync(IReadOnlyList<Archive> archives, IReadOnlyList<Source> sources,
        IReadOnlyList<RuntimeStatsRun> runs, CancellationToken cancellation)
    {
        using var usage = TaskLogModel.Acquire();
        if (usage.ActiveSession is not { } session)
        {
            if (TaskLogModel.ErrorsEnabled)
                FailureLog.Write("task-log-replay.model-unavailable", level: FailureLog.Level.Warning);
            return false;
        }
        var complete = true;
        foreach (var archive in archives.Where(item => item.Pending))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!TaskLogModel.ErrorsEnabled) return false;
            var scripts = sources.First(source => source.Channel == archive.Channel).Scripts;
            try
            {
                complete &= await ReplayArchiveAsync(archive, scripts, runs, session, cancellation).ConfigureAwait(false);
                if (!ReferenceEquals(usage.ActiveSession, session)) return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("task-log-replay.read-archive", error, archive.ReplayId);
                complete = false;
            }
        }
        return complete;
    }

    private static async Task<bool> ReplayArchiveAsync(Archive archive, IReadOnlyDictionary<string, string> scripts,
        IReadOnlyList<RuntimeStatsRun> runs, TaskLogModel.Session session, CancellationToken cancellation)
    {
        var scan = archive.Scan;
        var expectedIdentity = TaskLogFindings.RulesFor(session.Identity);
        if (scan.Rules != expectedIdentity) return false;
        var offset = scan.Offset;
        var errors = scan.Errors.ToList();
        var live = archive.Live.GroupBy(entry => entry.Offset).ToDictionary(group => group.Key, group => group.Last());
        var channelRuns = runs.Where(run => run.Channel == archive.Channel && run.StartedAt.Date <= archive.Day &&
            run.CompletedAt.Date >= archive.Day).ToLookup(run => run.TaskName, StringComparer.OrdinalIgnoreCase);
        var context = new Queue<TaskLogFindings.ArchiveLine>(scan.Context);
        var projections = new List<ExternalLogLine>();
        var skipInference = false;
        bool? ready = null;
        var panel = new TaskLogPanel(async input =>
        {
            if (skipInference) return TaskLogModelJudgment.FromLabel(0);
            if (!TaskLogModel.ErrorsEnabled) return null;
            // Submit at most one history row at a time to the shared GPU queue.
            ready ??= await session.CheckReadyAsync(cancellation).ConfigureAwait(false);
            if (ready != true) return null;
            return await session.ClassifyAsync(input, cancellation).ConfigureAwait(false);
        }, archive.ReplayId);
        ExternalLogPipeline? pipeline = null;
        RuntimeStatsRun? currentRun = null;
        TaskLogFindings.ArchiveLine? previous = null;

        foreach (var entry in scan.Context)
            await AnalyzeAsync(entry, replayContext: true).ConfigureAwait(false);

        if (File.GetCreationTimeUtc(archive.Path).Ticks != archive.Creation)
        {
            FailureLog.Write("task-log-replay.archive-replaced", correlation: archive.ReplayId, level: FailureLog.Level.Warning);
            return false;
        }
        using var file = new FileStream(archive.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = offset;
        var reader = new ArchiveRowReader(file, offset, archive.Length);
        var count = 0;
        var invalidRows = 0;
        try
        {
            while (reader.Next(static () => TaskLogModel.ErrorsEnabled, cancellation, out var text))
            {
                var position = reader.Position;
                if (TaskLogFindings.TryParseRow(text, archive.Day, offset, position, out var entry))
                {
                    if (live.ContainsKey(offset)) entry = entry with { Signature = TaskLogFindings.RowSignature(text) };
                    var analyzed = await AnalyzeAsync(entry, replayContext: false).ConfigureAwait(false);
                    if (analyzed is null)
                    {
                        if (TaskLogModel.ErrorsEnabled)
                            FailureLog.Write("task-log-replay.analysis-incomplete", correlation: archive.ReplayId, level: FailureLog.Level.Warning);
                        return false;
                    }
                    errors.AddRange(analyzed);
                    if (context.Count == ContextRows) context.Dequeue();
                    context.Enqueue(entry);
                }
                else if (text.Length > 0) invalidRows++;
                offset = position;
                if (++count % CheckpointRows != 0) continue;
                Save();
                await Task.Yield();
            }
            if (reader.ShortRead)
                FailureLog.Write("task-log-replay.archive-short-read", correlation: archive.ReplayId, level: FailureLog.Level.Warning);
            return offset == archive.Length;
        }
        finally
        {
            if (invalidRows > 0)
                FailureLog.Write("task-log-replay.invalid-archive-rows", correlation: archive.ReplayId,
                    level: FailureLog.Level.Warning, observations: invalidRows);
            Save();
        }

        void Save()
        {
            if (TaskLogModel.Identity != session.Identity) return;
            TaskLogFindings.SaveScan(archive.Path, scan with
            {
                Offset = offset, Context = context.ToArray(), Errors = errors.ToArray(),
            }, archive.ReplayId);
        }

        async Task<TaskLogFindings.Finding[]?> AnalyzeAsync(TaskLogFindings.ArchiveLine entry, bool replayContext)
        {
            var run = FindRun(channelRuns[entry.Task], archive.Channel,
                new TaskLogFindings.Finding(entry.Offset, entry.Time, entry.Task, string.Empty));
            if (pipeline is null || previous is null || previous.Task != entry.Task || currentRun != run ||
                (entry.Time - previous.Time).Duration() > TimeSpan.FromMinutes(10))
            {
                panel.Reset();
                if (!replayContext) context.Clear();
                pipeline?.EndDiagnostics();
                pipeline = new ExternalLogPipeline(ExternalLogViews.Panel, null, null, correlation: archive.ReplayId);
                if (scripts.TryGetValue(entry.Task, out var path)) pipeline.SetLabels(LogLabelStore.Get(path));
                currentRun = run;
            }
            previous = entry;
            var parsed = TaskLogFindings.ParseMessage(entry.Message, out var message);
            if (parsed.Text.Length == 0 || message.StartsWith("[日志采集]", StringComparison.Ordinal))
                return Array.Empty<TaskLogFindings.Finding>();
            projections.Clear();
            pipeline.Append(parsed, message, null, projections);
            skipInference = replayContext || (live.TryGetValue(entry.Offset, out var recorded) && recorded.Complete &&
                recorded.Model == session.Identity && recorded.Identity == expectedIdentity &&
                recorded.End == entry.End && recorded.Signature == entry.Signature);
            var found = new List<AnalyzedTaskError>();
            foreach (var line in projections)
            {
                cancellation.ThrowIfCancellationRequested();
                var result = await panel.Prepare(line, entry.Task).ConfigureAwait(false);
                if (!result.AnalysisComplete) return null;
                if (!skipInference) found.AddRange(result.AnalysisErrors);
            }
            return TaskLogFindings.FromAnalysis(found, entry.Time, entry.Task)
                .Select(finding => finding with { Offset = entry.Offset }).ToArray();
        }
    }
}
