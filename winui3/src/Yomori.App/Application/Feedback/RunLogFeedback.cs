using System.Collections.Concurrent;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Feedback;

internal sealed class RunLogFeedback(
    Func<Action, string?, bool, bool> post,
    Action<RdpChannelSession, TaskExternalLogLine, string> display,
    Action<string, DateTime, string, bool, IReadOnlyList<TaskLogFindings.Finding>, string?> archive,
    Action<string> summary, Func<string, long, bool> current, Func<ExternalLogLevel, bool> shouldArchive)
{
    private readonly ConcurrentQueue<(RdpChannelSession Session, TaskExternalLogLine Item)> _localLiveLogs = new();
    private readonly FailureLog.RepeatedStatus _overflow = new("ui.local-live-log-overflow");
    private int _pending, _omitted;

    internal static RunLogFeedback Create(Func<Action, string?, bool, bool> post,
        Action<RdpChannelSession, TaskExternalLogLine, string> display) => new(post, display,
        (channel, time, row, analyzed, findings, model) => TaskLogFindings.Append(
            ExternalLogStore.TodayFilePath(channel, time), row, analyzed, findings, model),
        row => ExternalLogStore.Append(ExternalLogStore.TodayFilePath(ExternalLogStore.LocalChannelTag, DateTime.Now), row),
        TaskLogModel.IsCurrentAnalysis, ExternalLogFilter.ShouldArchive);

    internal void ArchiveChannelLog(string channel, string commandId, RdpLiveLog log, bool captureModelErrors)
    {
        var level = (log.Level ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "trc" or "trace" => ExternalLogLevel.Trace,
            "dbg" or "debug" => ExternalLogLevel.Debug,
            "wrn" or "warn" => ExternalLogLevel.Warn,
            "err" or "error" => ExternalLogLevel.Error,
            _ => ExternalLogLevel.Unknown,
        };
        if (!shouldArchive(level)) return;
        var text = log.ArchiveMessage ?? log.Message ?? string.Empty;
        if (text.Length == 0 && log.AnalysisErrors.Count == 0 && string.IsNullOrEmpty(log.RawCaptureId)) return;
        var modelErrors = (captureModelErrors || TaskLogModel.ErrorsEnabled) &&
            CurrentAnalysis(log.AnalysisModelIdentity, log.AnalysisModelGeneration);
        IReadOnlyList<AnalyzedTaskError> analysisErrors = modelErrors || string.IsNullOrEmpty(log.AnalysisModelIdentity)
            ? log.AnalysisErrors : Array.Empty<AnalyzedTaskError>();
        if (text.Length == 0 && analysisErrors.Count == 0 && string.IsNullOrEmpty(log.RawCaptureId)) return;
        var time = TaskLogFindings.LogTime(DateTime.Now,
            analysisErrors.FirstOrDefault()?.SourceTime is { Length: > 0 } errorTime ? errorTime : log.Time);
        var findings = BuildCaptureFindings(analysisErrors, time, log.TaskName, log.RawCaptureId ?? string.Empty,
            commandId, modelErrors, text);
        archive(channel, time, $"[{time:HH:mm:ss}] [{log.TaskName}] {text}", modelErrors && log.AnalysisComplete,
            findings, log.AnalysisModelIdentity);
    }

    private static IReadOnlyList<TaskLogFindings.Finding> BuildCaptureFindings(
        IReadOnlyList<AnalyzedTaskError> analysisErrors, DateTime time, string taskName,
        string captureId, string runId, bool includeAnalysis, string fallbackText)
    {
        if (analysisErrors.Count > 0 && (includeAnalysis || captureId.Length > 0))
            return TaskLogFindings.FromAnalysis(analysisErrors, time, taskName, captureId, runId);
        if (captureId.Length == 0) return Array.Empty<TaskLogFindings.Finding>();
        var ruleText = string.IsNullOrWhiteSpace(fallbackText) ? "日志报错" : fallbackText.Trim();
        return new[] { new TaskLogFindings.Finding(0, time, taskName, ruleText, captureId, runId) };
    }

    private bool CurrentAnalysis(string identity, long generation)
    {
        try { return current(identity, generation); }
        catch (Exception error)
        {
            FailureLog.Write("log.analysis-current", error, level: FailureLog.Level.Warning, coalesce: true);
            return false;
        }
    }

    internal void OnExternalLogLine(RdpChannelSession? session, TaskExternalLogLine item)
    {
        if (session is null || (item.Line.ArchiveText.Length == 0 && item.Line.AnalysisErrors.Count == 0 &&
            item.Line.ErrorCaptureId.Length == 0)) return;
        var visible = false;
        try
        {
            if (!shouldArchive(item.Line.Level))
            {
                var omitted = Interlocked.Increment(ref _omitted);
                if (omitted % 500 == 0)
                    summary($"[{DateTime.Now:HH:mm:ss}] [已省略累计 {omitted} 行 TRACE/DEBUG 日志" +
                        "（外部日志只保留 INFO 及以上；需要明细请设 " + ExternalLogFilter.VerboseEnvironmentVariable + "=1 后重启）]");
                return;
            }
            var text = ExternalLogText(item.Line.ArchiveText, item.Line.Level);
            var modelErrors = (item.CaptureModelErrors || TaskLogModel.ErrorsEnabled) &&
                CurrentAnalysis(item.Line.AnalysisModelIdentity, item.Line.AnalysisModelGeneration);
            IReadOnlyList<AnalyzedTaskError> analysisErrors = modelErrors || string.IsNullOrEmpty(item.Line.AnalysisModelIdentity)
                ? item.Line.AnalysisErrors : Array.Empty<AnalyzedTaskError>();
            if (item.Line.ArchiveText.Length == 0 && analysisErrors.Count == 0 && item.Line.ErrorCaptureId.Length == 0) return;
            visible = true;
            var sourceTime = analysisErrors.FirstOrDefault()?.SourceTime;
            var time = TaskLogFindings.LogTime(DateTime.Now, string.IsNullOrEmpty(sourceTime) ? item.Line.SourceTime : sourceTime);
            var findings = BuildCaptureFindings(analysisErrors, time, item.TaskName, item.Line.ErrorCaptureId, item.RunId,
                modelErrors, item.Line.ArchiveText);
            archive(ExternalLogStore.LocalChannelTag, time, $"[{time:HH:mm:ss}] [{item.TaskName}] {text}",
                modelErrors && item.Line.AnalysisComplete, findings, item.Line.AnalysisModelIdentity);
        }
        catch (Exception error) { FailureLog.Write("log.archive-local", error, item.RunId); }
        if (!visible) return;
        if (item.Line.PanelText.Length == 0) return;
        _localLiveLogs.Enqueue((session, item));
        while (_localLiveLogs.Count > 4000 && _localLiveLogs.TryDequeue(out var dropped))
            _overflow.Observe(4000, dropped.Item.RunId);
        Schedule(item.RunId, false);
    }

    private void Schedule(string correlation, bool defer)
    {
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return;
        var posted = false;
        try { posted = post(Drain, correlation, defer); }
        catch (Exception error) { FailureLog.Write("ui.post-local-live-log", error, correlation); }
        finally { if (!posted) Volatile.Write(ref _pending, 0); }
    }

    private void Drain()
    {
        try
        {
            for (var i = 0; i < 500 && _localLiveLogs.TryDequeue(out var entry); i++)
            {
                try
                {
                    var line = entry.Item.Line;
                    var text = line.PanelCompact ? line.PanelText : ExternalLogText(line.PanelText, line.Level);
                    display(entry.Session, entry.Item, text);
                }
                catch (Exception error) { FailureLog.Write("ui.display-local-live-log", error, entry.Item.RunId); }
            }
        }
        finally
        {
            Volatile.Write(ref _pending, 0);
            if (_localLiveLogs.TryPeek(out var next)) Schedule(next.Item.RunId, true);
            else _overflow.Observe(0);
        }
    }

    private static string ExternalLogText(string text, ExternalLogLevel level) => level switch
    {
        ExternalLogLevel.Error => $"[错误] {text}",
        ExternalLogLevel.Warn => $"[警告] {text}",
        _ => text,
    };
}
