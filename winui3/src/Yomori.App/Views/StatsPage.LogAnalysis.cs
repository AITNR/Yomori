using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private bool _modelFindingsEnabled;
    private string _analysisModel = string.Empty;
    private TimelineEvent[] _findings = Array.Empty<TimelineEvent>();
    private DateTime _analysisDay;
    private DateTime _analysisRetryAt;
    private CancellationTokenSource? _analysisCancellation;
    private DispatcherQueueTimer? _analysisTimer;
    private bool _readingFindings;
    private bool _replayingArchives;
    private readonly FailureLog.RepeatedFailure _findingsReadFailure = new("stats-page.read-findings");

    private void StartTimelineAnalysis()
    {
        TaskLogFindings.NewFinding += OnLiveFinding;
        _analysisTimer = DispatcherQueue.CreateTimer();
        _analysisTimer.Interval = TimeSpan.FromSeconds(5);
        _analysisTimer.Tick += (_, _) =>
        {
            if (TaskLogModel.ErrorsEnabled || _modelFindingsEnabled) RefreshTimelineFindings();
        };
        _analysisTimer.Start();
    }

    private void StopTimelineAnalysis()
    {
        TaskLogFindings.NewFinding -= OnLiveFinding;
        _analysisTimer?.Stop();
        _analysisTimer = null;
        _analysisCancellation?.Cancel();
        _analysisCancellation?.Dispose();
        _analysisCancellation = null;
        _findingsReadFailure.End(recovered: false);
    }

    private void OnLiveFinding(DateTime day)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_selectedDate == day) RefreshTimelineFindings();
        })) FailureLog.Write("stats-page.finding-dispatch-rejected", level: FailureLog.Level.Warning);
    }

    private void RefreshTimelineFindings()
    {
        if (!_active || !VM.HasStatsTimeline) return;
        var analyze = TaskLogModel.ErrorsEnabled;
        var model = analyze ? TaskLogModel.Identity : string.Empty;
        var modeChanged = _modelFindingsEnabled != analyze || _analysisModel != model;
        if (_analysisDay != _selectedDate || _analysisCancellation is null || modeChanged)
        {
            _analysisCancellation?.Cancel();
            _analysisCancellation?.Dispose();
            _findingsReadFailure.End(recovered: false);
            _analysisCancellation = new CancellationTokenSource();
            _analysisDay = _selectedDate;
            _modelFindingsEnabled = analyze;
            _analysisModel = model;
            _findings = Array.Empty<TimelineEvent>();
            _analysisRetryAt = default;
            _readingFindings = _replayingArchives = false;
            SetAnalysisStatus(analyze ? "正在读取日志分析结果…" : null);
            if (modeChanged && _panPointer is null && _timelineDay == _selectedDate) RenderTimeline(animateChange: false);
        }
        if (_readingFindings) return;

        var cancellation = _analysisCancellation.Token;
        var day = _analysisDay;
        var runs = VM.StatsRuns;
        _readingFindings = true;
        _ = ReadFindingsAsync();

        async Task ReadFindingsAsync()
        {
            TaskLogArchiveReplay.Archive[] archives;
            TaskLogArchiveReplay.Source[] sources;
            TimelineEvent[] events;
            try
            {
                sources = TimelineArchiveSources();
                (archives, events) = await Task.Run(() =>
                {
                    var snapshot = TaskLogArchiveReplay.Load(day, sources, cancellation, analyze);
                    var shots = sources.ToDictionary(source => source.Channel, source => ReadTimelineShots(source, snapshot),
                        StringComparer.OrdinalIgnoreCase);
                    var findings = analyze ? BuildAnalysisEvents(snapshot, runs, shots, cancellation)
                        : sources.SelectMany(source => RuntimeStatsScreenshots.LegacyPoints(shots[source.Channel], runs, source.Channel, day)
                            .Select(point => new TimelineEvent(source.Label, point.Task, point.Run, point.Error))).ToArray();
                    return (snapshot, AppendStallFindings(findings,runs,day));
                }, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.stats-page-log-analysi.read-findings-async.7d12a20b", handledRoute: true);
                return;
            }
            catch (Exception error)
            {
                if (cancellation.IsCancellationRequested)
                    FailureLog.Write("stats-page.read-obsolete-findings", error, level: FailureLog.Level.Warning);
                else
                {
                    _findingsReadFailure.Report(error);
                    SetAnalysisStatus("无法读取外部日志，显示已保存的卡死记录。");
                    _findings = AppendStallFindings(Array.Empty<TimelineEvent>(), runs, day);
                    if (_panPointer is null) RenderTimeline(animateChange:false);
                }
                return;
            }
            finally { if (!cancellation.IsCancellationRequested) _readingFindings = false; }
            if (cancellation.IsCancellationRequested) return;
            _findingsReadFailure.End(recovered: true);
            if (analyze != TaskLogModel.ErrorsEnabled || (analyze && model != TaskLogModel.Identity) || !ReferenceEquals(runs, VM.StatsRuns))
            {
                RefreshTimelineFindings();
                return;
            }

            if (!_findings.SequenceEqual(events))
            {
                _findings = events;
                if (_panPointer is null) RenderTimeline(animateChange: false);
                else _statsRefreshDeferred = true;
            }
            if (!analyze || !TaskLogModel.ErrorsEnabled) return;
            var pending = archives.Any(archive => archive.Pending);
            if (_replayingArchives) return;
            if (archives.Length == 0 || !pending)
            {
                SetAnalysisStatus(archives.Length == 0 ? "当天没有可分析的外部日志归档。" : null);
                return;
            }
            if (DateTime.UtcNow < _analysisRetryAt) return;

            _replayingArchives = true;
            SetAnalysisStatus("正在分析当天的日志…");
            var complete = false;
            try
            {
                complete = await Task.Run(() => TaskLogArchiveReplay.ReplayAsync(archives, sources, runs, cancellation), cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.stats-page-log-analysi.read-findings-async.b0e575e7", handledRoute: true);
            }
            catch (Exception error) { FailureLog.Write("stats-page.replay-archives", error); }
            finally { if (!cancellation.IsCancellationRequested) _replayingArchives = false; }
            if (cancellation.IsCancellationRequested) return;
            if (!complete)
            {
                _analysisRetryAt = DateTime.UtcNow.AddSeconds(30);
                SetAnalysisStatus("日志分析尚未完成。模型可用后会继续处理。");
            }
            RefreshTimelineFindings();
        }
    }

    private void SetAnalysisStatus(string? status)
    {
        TimelineAnalysisStatus.Text = status ?? string.Empty;
        TimelineAnalysisStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private TaskLogArchiveReplay.Source[] TimelineArchiveSources()
    {
        var local = ExternalLogStore.LocalChannelTag;
        var channels = VM.Config.Rdp.Channels;
        string TaskChannel(TaskConfig task) => !VM.Config.Rdp.Enabled || string.IsNullOrEmpty(task.ChannelId)
            ? local : ExternalLogStore.SanitizeTag(RdpChannelPaths.Slug(channels.FirstOrDefault(channel => channel.Id == task.ChannelId)?.User));
        var scripts = VM.Config.Tasks.Where(task => !string.IsNullOrWhiteSpace(task.ScriptPath))
            .ToLookup(TaskChannel, StringComparer.OrdinalIgnoreCase);
        var sources = StatsSourcePlanner.Plan(VM.Config.Rdp, null).Where(source => source.Kind == StatsSourceKind.Bridge)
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

    private static List<RuntimeStatsScreenshots.Shot> ReadTimelineShots(TaskLogArchiveReplay.Source source,
        IReadOnlyList<TaskLogArchiveReplay.Archive> archives)
    {
        var bridge = source.Channel != ExternalLogStore.LocalChannelTag;
        var shots = RuntimeStatsScreenshots.Read(source.Shots, bridge, source.Channel);
        if (bridge) return shots;

        // The first model-only build used the same local filename as the old raw trigger.
        var modelIds = archives.Where(archive => archive.Channel == source.Channel)
            .SelectMany(archive => archive.Live.SelectMany(row => row.Errors))
            .Select(finding => finding.CaptureId).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < shots.Count; index++)
            if (!shots[index].Raw && modelIds.Contains(shots[index].Id)) shots[index] = shots[index] with { Model = true };
        return shots;
    }

    private static TimelineEvent[] AppendStallFindings(TimelineEvent[] findings,IReadOnlyList<RuntimeStatsRun> runs, DateTime day)
    {
        var result = findings.ToList();
        foreach (var run in runs.Where(r => r.CompletedAt.Date == day.Date && r.Record.TaskIndex>0 &&
            r.Record.Status is "任务失败：画面卡死，已停止当前脚本" or "任务失败：画面卡死，未确认脚本退出"))
        {
            string id=$"stall:{run.Channel}:{run.ArchiveId}:{run.Record.TaskIndex}";
            var label=$"第 {run.Record.TaskIndex} 项「{run.TaskName}」{run.Status}。画面连续 {run.Record.StallObservedMs/1000} 秒变化很小，阈值 {run.Record.StallThresholdSeconds} 秒，稳定 {run.Record.StallStableTiles}/16 块。"+
                (run.Status.Contains("未确认",StringComparison.Ordinal) ? "后续任务未启动，请检查该通道的残留脚本。":"如属于正常等待，请调长检测时间或关闭自动处理。");
            if (!result.Any(e=>e.Error.AnalysisId==id)) result.Add(new TimelineEvent(run.Source,run.TaskName,run,
                new RuntimeStatsError(run.CompletedAt,label,null){ AnalysisId=id,Channel=run.Channel }));
        }
        return result.ToArray();
    }

    private static TimelineEvent[] BuildAnalysisEvents(TaskLogArchiveReplay.Archive[] archives,
        IReadOnlyList<RuntimeStatsRun> runs, IReadOnlyDictionary<string, List<RuntimeStatsScreenshots.Shot>> shots,
        CancellationToken cancellation)
    {
        RuntimeRunIndex? runIndex = null;
        var events = new List<TimelineEvent>();
        foreach (var channel in archives.GroupBy(archive => archive.Channel, StringComparer.OrdinalIgnoreCase))
        {
            var seen = new HashSet<(DateTime Time, string Task, string Error, int Occurrence)>();
            var points = new List<(TaskLogArchiveReplay.Archive Archive, RuntimeStatsScreenshots.Context Point)>();
            foreach (var archive in channel)
            {
                cancellation.ThrowIfCancellationRequested();
                var recorded = archive.Live.Where(row => row.Complete).Select(row => row.Offset).ToHashSet();
                var findings = archive.Live.SelectMany(row => row.Errors)
                    .Concat(archive.Scan.Errors.Where(finding => !recorded.Contains(finding.Offset)))
                    .DistinctBy(finding => (finding.Offset, finding.Index))
                    .Where(finding => finding.Time.Date == archive.Day && !string.IsNullOrWhiteSpace(finding.Error));
                // Multiple roots can contain the same archive. Count occurrences within each copy
                // so two identical error lines in one run still get two markers.
                foreach (var group in findings.GroupBy(finding => (finding.Time, finding.Task, finding.Error)))
                {
                    var occurrence = 0;
                    foreach (var finding in group.OrderBy(finding => finding.Offset).ThenBy(finding => finding.Index))
                    {
                        if (!seen.Add((finding.Time, finding.Task, finding.Error, occurrence++))) continue;
                        runIndex ??= new RuntimeRunIndex(runs, archive.Day, cancellation);
                        var run = runIndex.Find(archive.Channel, finding);
                        points.Add((archive, new RuntimeStatsScreenshots.Context(finding, run)));
                    }
                }
            }
            var primary = channel.First();
            var attachments = RuntimeStatsScreenshots.Attach(points.Select(item => item.Point).ToArray(), shots[primary.Channel],
                primary.Channel != ExternalLogStore.LocalChannelTag);
            for (var index = 0; index < points.Count; index++)
            {
                var (archive, point) = points[index];
                var finding = point.Finding;
                events.Add(new TimelineEvent(archive.Source, finding.Task, point.Run,
                    new RuntimeStatsError(finding.Time, finding.Error, attachments[index])
                    {
                        AnalysisId = $"{archive.Path}|{archive.Creation}|{finding.Offset:D20}|{finding.Index:D4}",
                        Channel = archive.Channel,
                        ArchivePath = archive.Path,
                    }));
            }
        }
        return events.ToArray();
    }
}
