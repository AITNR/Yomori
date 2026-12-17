using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record PreviewStallTask(string DisplayName, bool Enabled);

    private sealed class PreviewStallRun(string commandId, PreviewStallTask[] tasks)
    {
        internal string CommandId { get; } = commandId;
        internal PreviewStallTask[] Tasks { get; } = tasks;
        internal int ActiveIndex;
        internal long NextRequestMs;
        internal long? PendingSinceMs;
        internal object? Source;
        internal long ConnectionStartedAt;
        internal int Revision;
        internal bool? Available;
        internal PreviewStallDetector Detector = new();

        internal void Interrupt()
        {
            if (Source is MstscaxCaptureSession mstsc) mstsc.CancelStallSample(this);
            if (Source is RdpEmbeddedClient embedded) embedded.CancelStallSample(this);
            PendingSinceMs = null;
            Detector.Interrupt();
        }

        internal void ClearTask()
        {
            Interrupt();
            Source = null;
            ActiveIndex = 0;
            NextRequestMs = 0;
            Available = null;
            Detector = new();
        }
    }

    // Accessed on the same main UI dispatcher as the real preview.
    private readonly Dictionary<RdpChannelSession, PreviewStallRun> _previewStalls = new();

    private void TrackStallPreview(RdpChannelSession session, string commandId, IReadOnlyList<TaskConfig> orderedEnabled)
    {
        EndStallPreview(session);
        var tasks = orderedEnabled.Select(task => new PreviewStallTask(task.DisplayName,
            task.PreviewStallEnabled && task.CanConfigurePreviewStall)).ToArray();
        if (tasks.Any(task => task.Enabled)) _previewStalls[session] = new(commandId, tasks);
    }

    private void EndStallPreview(RdpChannelSession session)
    {
        if (_previewStalls.Remove(session, out var run)) run.Interrupt();
    }

    private void InterruptStallPreview(RdpChannelSession session)
    {
        if (_previewStalls.TryGetValue(session, out var run))
        {
            run.Interrupt();
            run.NextRequestMs = 0;
        }
    }

    private void UpdateStallPreview(RdpChannelSession session, RdpChannelTick? tick)
    {
        if (!_previewStalls.TryGetValue(session, out var run)) return;
        if (session.CommandId != run.CommandId || !_runBatch.IsPending(session) ||
            session.StopRequested || tick?.CompletionSignaled == true)
        {
            EndStallPreview(session);
            return;
        }
        if (tick is null || tick.AwaitingAgent || session.PausedByController || session.IsStale ||
            tick.Status is not { IsRunning: true } status || status.CommandId != run.CommandId)
        {
            InterruptStallPreview(session);
            return;
        }

        var index = status.Progress;
        if (status.Total != run.Tasks.Length || index <= 0 || index > run.Tasks.Length ||
            run.Tasks[index - 1] is not { Enabled: true } task ||
            !string.Equals(task.DisplayName, status.CurrentTask, StringComparison.Ordinal) ||
            status.Events?.Any(ev => ev is not null && ev.Index == index && ev.Kind == RdpEventKinds.TaskDone) == true)
        {
            run.ClearTask();
            return;
        }

        if (run.ActiveIndex != index)
        {
            run.ClearTask();
            run.ActiveIndex = index;
        }

        // Only continue through a fresh status for a script that actually started.
        if (status.ElapsedSeconds <= 0 || string.IsNullOrWhiteSpace(status.AgentUser) ||
            !DateTimeOffset.TryParse(status.UpdatedAt, out var statusTime) ||
            (DateTimeOffset.Now - statusTime).Duration() > TimeSpan.FromSeconds(5))
        {
            InterruptStallPreview(session);
            return;
        }

        var channelId = session.ChannelId;
        if (GetConnectedSurfaceTarget(channelId) is not { } target ||
            !string.Equals(target.Host, RdpTargets.Normalize(session.TargetHost), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target.User, session.TargetUser.Trim(), StringComparison.OrdinalIgnoreCase) ||
            GetBoundStallPreview(channelId, target.Connection) is not { } source)
        {
            MarkStallPreviewUnavailable(session, run);
            return;
        }

        var revision = source is MstscaxCaptureSession mstsc ? mstsc.StallPreviewRevision :
            ((RdpEmbeddedClient)source).StallPreviewRevision;
        if (!ReferenceEquals(run.Source, source) || run.ConnectionStartedAt != target.ConnectStartedAt ||
            run.Revision != revision)
        {
            run.Interrupt();
            run.Source = source;
            run.ConnectionStartedAt = target.ConnectStartedAt;
            run.Revision = revision;
            run.NextRequestMs = 0;
            run.Detector = new();
        }

        var now = PreviewStallDetector.NowMs();
        if (run.PendingSinceMs is { } started)
        {
            var fresh = source is MstscaxCaptureSession capture ? capture.TakeStallSample(run, now) :
                ((RdpEmbeddedClient)source).TakeStallSample(run, now);
            if (fresh is { } sample)
            {
                run.PendingSinceMs = null;
                if (PreviewStallDetector.IsBlack(sample.Luma))
                    MarkStallPreviewUnavailable(session, run);
                else
                {
                    if (run.Available != true)
                        AppendChannelLog(session, "卡关提醒：正在使用此通道的新预览帧。");
                    run.Available = true;
                    if (run.Detector.Observe(sample))
                    {
                        var message = $"任务「{task.DisplayName}」的通道预览连续 60 秒变化很小，疑似卡关。";
                        AppendChannelLog(session, message);
                        if (!NotificationService.Show($"Yomori：{session.DisplayName} 疑似卡关", message, run.CommandId, index))
                            WarnNotificationOnce();
                    }
                }
            }
            else if (now - started >= PreviewStallDetector.RequestTimeoutMs)
                MarkStallPreviewUnavailable(session, run);
        }

        if (run.PendingSinceMs is null && now >= run.NextRequestMs)
        {
            run.NextRequestMs = now + PreviewStallDetector.IntervalMs;
            var requested = source is MstscaxCaptureSession capture ? capture.RequestStallSample(run, now) :
                ((RdpEmbeddedClient)source).RequestStallSample(run, now);
            if (requested) run.PendingSinceMs = now;
            else MarkStallPreviewUnavailable(session, run);
        }
    }

    private object? GetBoundStallPreview(string channelId, object connection)
    {
        if (IsMstscaxCaptureMode && connection is IMstscaxSurface surface &&
            _channelCapture.TryGetValue(channelId, out var capture) && capture.IsForSurface(surface) &&
            capture.IsRunning && capture.BoundPanel is { IsLoaded: true }) return capture;
        if (IsEmbeddedMode && connection is RdpEmbeddedClient embedded &&
            ReferenceEquals(GetSurfaceClient(channelId), embedded) && !embedded.DecodePaused) return embedded;
        return null;
    }

    private void MarkStallPreviewUnavailable(RdpChannelSession session, PreviewStallRun run)
    {
        run.Interrupt();
        if (run.Available != false)
            AppendChannelLog(session, "卡关提醒：此通道没有可用的新预览帧，暂不计时。");
        run.Available = false;
    }
}
