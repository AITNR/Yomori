using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record PreviewStallTask(string DisplayName, bool Enabled, bool Auto, int Seconds);
    private static PreviewStallTask[] FreezeStallTasks(IReadOnlyList<TaskConfig> queue) => queue.Select(t =>
    {
        var enabled = t.PreviewStallEnabled && t.CanConfigurePreviewStall;
        var seconds = t.PreviewStallSeconds ?? 60;
        var valid = seconds is >= 60 and <= 3600;
        return new PreviewStallTask(t.DisplayName, enabled, enabled && t.PreviewStallForceStop && valid, valid ? seconds : 60);
    }).ToArray();

    private sealed class PreviewStallRun(string commandId, PreviewStallTask[] tasks, string? generation)
    {
        internal string CommandId { get; } = commandId;
        internal PreviewStallTask[] Tasks { get; } = tasks;
        internal readonly string? Generation = generation;
        internal readonly CancellationTokenSource Lifetime = new();
        internal string Attempt = "", Request = "", RequestState = "", Downgrade = "";
        internal long RetryQueryAt, WrittenAt;
        internal bool Querying;
        internal int Epoch;
        internal int ActiveIndex;
        internal long NextRequestMs;
        internal long? PendingSinceMs;
        internal object? Source;
        internal long ConnectionStartedAt;
        internal int Revision;
        internal bool? Available;
        internal PreviewStallDetector Detector = new();

        internal void ReportObservation(SurfaceStallState state)
        {
            if (Source is MstscaxCaptureSession mstsc) mstsc.ReportPreviewStallState(Revision, state);
            if (Source is RdpEmbeddedClient embedded) embedded.ReportPreviewStallState(Revision, state);
        }

        internal void Interrupt()
        {
            ReportObservation(SurfaceStallState.Unknown);
            if (Source is MstscaxCaptureSession mstsc) mstsc.CancelStallSample(this);
            if (Source is RdpEmbeddedClient embedded) embedded.CancelStallSample(this);
            Interlocked.Increment(ref Epoch);
            PendingSinceMs = null;
            Detector.Interrupt();
        }

        internal void ClearTask()
        {
            Interrupt();
            Source = null;
            Attempt = Request = RequestState = Downgrade = "";
            RetryQueryAt = WrittenAt = 0;
            ActiveIndex = 0;
            NextRequestMs = 0;
            Available = null;
            Detector = new();
        }
    }

    // Accessed on the same main UI dispatcher as the real preview.
    private readonly Dictionary<RdpChannelSession, PreviewStallRun> _previewStalls = new();

    private void TrackStallPreview(RdpChannelSession session, string commandId, PreviewStallTask[] tasks, string? generation)
    {
        EndStallPreview(session);
        if (tasks.Any(t => t.Enabled)) _previewStalls[session] = new(commandId, tasks, generation);
    }

    private void EndStallPreview(RdpChannelSession session)
    {
        if (_previewStalls.Remove(session, out var run))
        {
            run.Interrupt();
            run.Lifetime.Cancel();
            run.Lifetime.Dispose();
        }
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
            run.Detector = new(task.Seconds);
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
            run.Detector = new(task.Seconds);
        }

        var now = PreviewStallDetector.NowMs();
        var auto = task.Auto && run.Generation is not null && status.SourceGeneration == run.Generation &&
            session.Gateway is AgentSessionGateway active && active.Server.CurrentGeneration == run.Generation;
        if (!auto && run.Request.Length > 0)
        {
            // An uncertain delivery may only be reconciled after reconnect. Never grant this
            // old command fresh authority or generate another reminder for the same request.
            if (run.RequestState is "unknown" or "pending" && !run.Querying && now >= run.RetryQueryAt &&
                status.SourceGeneration is { } current && session.Gateway is AgentSessionGateway fresh &&
                fresh.Server.CurrentGeneration==current)
            {
                run.RetryQueryAt=now+5000;
                _ = ReadStallTargetAsync(session,run,task,current);
            }
            return;
        }
        if (auto && (run.Attempt.Length == 0 || run.RequestState is "unknown" or "pending") &&
            now >= run.RetryQueryAt && !run.Querying)
        {
            run.RetryQueryAt = now + 3000;
            _ = ReadStallTargetAsync(session, run, task);
        }
        // Before binding, observation is allowed solely for an explicit reminder-only response.
        if (auto && (run.Request.Length > 0 || (run.Attempt.Length == 0 && run.Downgrade.Length == 0))) return;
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
                    var alert = run.Detector.Observe(sample);
                    run.ReportObservation(!run.Detector.HasObservation ? SurfaceStallState.Unknown :
                        run.Detector.IsStalled ? SurfaceStallState.Stalled : SurfaceStallState.Healthy);
                    if (alert)
                        HandleStallAlert(session, run, task, sample, status.AgentUser, auto);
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

    // Presentation observation alone never stops a process. Only this task-policy
    // boundary may offer the existing generation/attempt/ticket-authorized stop.
    private void HandleStallAlert(RdpChannelSession session, PreviewStallRun run, PreviewStallTask task,
        PreviewStallSample sample, string agentUser, bool autoAuthorized)
    {
        if (autoAuthorized && task.Auto && run.Attempt.Length > 0)
        {
            _ = ConfirmStallAsync(session, run, task, sample, agentUser);
            return;
        }
        var message = $"任务「{task.DisplayName}」的通道预览连续 {task.Seconds} 秒变化很小，疑似卡死。";
        AppendChannelLog(session, message);
        if (!NotificationService.Show($"Yomori：{session.DisplayName} 疑似卡死", message, run.CommandId, run.ActiveIndex))
            WarnNotificationOnce();
    }

    private bool SameStallRun(RdpChannelSession session, PreviewStallRun run, int index) =>
        _previewStalls.TryGetValue(session, out var current) && ReferenceEquals(current, run) &&
        run.ActiveIndex == index && session.CommandId == run.CommandId && _runBatch.IsPending(session);
    private static string Value(JsonElement root, string key) =>
        root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private async Task ReadStallTargetAsync(RdpChannelSession session, PreviewStallRun run, PreviewStallTask task, string? reconcileGeneration=null)
    {
        if ((reconcileGeneration ?? run.Generation) is not { } gen || session.Gateway is not AgentSessionGateway gateway) return;
        run.Querying = true;
        int index = run.ActiveIndex, epoch = run.Epoch;
        try
        {
            if (reconcileGeneration is not null && !await gateway.Server.ProbeTaskStallAsync(gen)) return;
            var reply = await gateway.Server.CallMcpAsync(gen, new McpCallFrame { Op = "task_stall_target", Key = run.CommandId,
                Text = index.ToString(System.Globalization.CultureInfo.InvariantCulture) }, TimeSpan.FromSeconds(3), run.Lifetime.Token);
            await RunOnUiThreadAsync(() =>
            {
                if (!SameStallRun(session, run, index) || run.Epoch != epoch || gateway.Server.CurrentGeneration != gen || !reply.Ok) return;
                using var doc = JsonDocument.Parse(reply.Data);
                var v = doc.RootElement;
                if (Value(v,"id") != run.CommandId || v.GetProperty("index").GetInt32() != index ||
                    v.GetProperty("total").GetInt32() != run.Tasks.Length) return;
                var state = Value(v,"state"); var attempt = Value(v,"attemptId");
                if (run.Request.Length > 0)
                {
                    if (run.Attempt != attempt) return;
                    if (Value(v,"requestId") == run.Request) run.RequestState = state is "pending" or "accepted" ? state : "unknown";
                    else if (reconcileGeneration is null && state == "ready" && PreviewStallDetector.NowMs()-run.WrittenAt > 3500)
                    { run.Request = run.RequestState = ""; run.Interrupt(); run.Detector = new(task.Seconds); }
                    return;
                }
                if (state == "ready" && attempt.Length > 0)
                {
                    if (run.Attempt != attempt) { run.Interrupt(); run.Detector = new(task.Seconds); }
                    run.Attempt = attempt; run.Downgrade = "";
                }
                else if (state == "not_eligible")
                {
                    run.Attempt = "";
                    if (run.Downgrade.Length == 0)
                    {
                        run.Interrupt(); run.Detector=new(task.Seconds); run.Downgrade = state;
                        AppendChannelLog(session, "任务卡死检测：可能有其他脚本仍在操作，或无法确认本项进程归属。本项暂时仅提醒。");
                    }
                }
            });
        }
        catch (Exception error) { FailureLog.Write("preview-stall.target-query", error,run.CommandId); }
        finally { await RunOnUiThreadAsync(() => run.Querying = false); }
    }

    private async Task ConfirmStallAsync(RdpChannelSession session, PreviewStallRun run, PreviewStallTask task,
        PreviewStallSample sample, string agentUser)
    {
        if (!task.Auto || !run.Detector.IsStalled || run.Querying || run.Request.Length > 0 || run.Generation is not { } gen ||
            session.Gateway is not AgentSessionGateway gateway) return;
        int index = run.ActiveIndex, epoch = run.Epoch;
        var attempt = run.Attempt; var observed = run.Detector.ObservedMs; var stable = run.Detector.StableTiles;
        var request = Guid.NewGuid().ToString("N");
        run.Querying = true;
        try
        {
            var reply = await gateway.Server.CallMcpAsync(gen, new McpCallFrame { Op = "task_stall_confirm", Key = run.CommandId,
                Text = JsonSerializer.Serialize(new { index, attemptId = attempt }) }, TimeSpan.FromSeconds(3), run.Lifetime.Token);
            Task<string>? pending = null;
            await RunOnUiThreadAsync(() =>
            {
                if (!task.Auto || !run.Detector.IsStalled ||
                    !SameStallRun(session, run, index) || run.Epoch != epoch || !reply.Ok || session.StopRequested ||
                    session.PausedByController || session.IsStale || run.Attempt != attempt || gateway.Server.CurrentGeneration != gen ||
                    gateway.TryReadStatus() is not { IsRunning: true } current ||
                    current.CommandId != run.CommandId || current.SourceGeneration != gen || current.Progress != index ||
                    current.Total != run.Tasks.Length || current.AgentUser != agentUser || current.CurrentTask != task.DisplayName ||
                    !DateTimeOffset.TryParse(current.UpdatedAt,out var updated) || (DateTimeOffset.Now-updated).Duration() > TimeSpan.FromSeconds(5) ||
                    current.Events?.Any(e => e.Index == index && e.Kind == RdpEventKinds.TaskDone) == true ||
                    GetConnectedSurfaceTarget(session.ChannelId) is not { } target ||
                    !string.Equals(target.Host,RdpTargets.Normalize(session.TargetHost),StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(target.User,session.TargetUser.Trim(),StringComparison.OrdinalIgnoreCase) ||
                    target.ConnectStartedAt != run.ConnectionStartedAt ||
                    !ReferenceEquals(GetBoundStallPreview(session.ChannelId,target.Connection),run.Source) ||
                    (run.Source is MstscaxCaptureSession m ? m.StallPreviewRevision : ((RdpEmbeddedClient)run.Source!).StallPreviewRevision) != sample.Revision ||
                    PreviewStallDetector.NowMs()-sample.SourceMs is < 0 or > PreviewStallDetector.MaxSourceLagMs) return;
                using var doc = JsonDocument.Parse(reply.Data);
                var v = doc.RootElement; var ticket = Value(v,"ticket");
                if (ticket.Length == 0 || Value(v,"attemptId") != attempt || Value(v,"id") != run.CommandId ||
                    v.GetProperty("index").GetInt32()!=index || v.GetProperty("total").GetInt32()!=run.Tasks.Length) return;
                run.Request = request; run.RequestState = "unknown"; run.WrittenAt = PreviewStallDetector.NowMs();
                AppendChannelLog(session,$"第 {index} 项画面连续 {observed/1000} 秒变化很小（阈值 {task.Seconds} 秒，稳定块 {stable}/16），正在请求停止当前脚本。指令 {run.CommandId}，实例 {attempt}，请求 {request}。");
                pending = gateway.Server.RequestTaskStallAsync(gen,new TaskStallFailFrame { Id=run.CommandId, RequestId=request,
                    Index=index, AttemptId=attempt, Ticket=ticket, ObservedMs=observed, StableTiles=stable },run.Lifetime.Token,
                    () => Volatile.Read(ref run.Epoch)==epoch &&
                        PreviewStallDetector.NowMs()-sample.SourceMs is >=0 and <=PreviewStallDetector.MaxSourceLagMs);
            });
            var result = pending is null ? "not_sent" : await pending;
            await RunOnUiThreadAsync(() =>
            {
                if (!SameStallRun(session,run,index) || run.Attempt!=attempt) return;
                if (result is "pending" or "accepted")
                {
                    run.RequestState=result;
                    AppendChannelLog(session,$"卡死处理请求 {request} 回执 {result}（{PreviewStallDetector.NowMs()-run.WrittenAt} 毫秒），退出结果以任务结束事件为准。");
                    return;
                }
                if (result == "unknown") { AppendChannelLog(session,"正在核实停止结果，不重复发送。"); return; }
                run.Attempt = run.Request = run.RequestState = run.Downgrade = "";
                run.Interrupt(); run.Detector = new(task.Seconds);
            });
        }
        catch (Exception error)
        {
            FailureLog.Write("preview-stall.confirm", error,run.CommandId);
            await RunOnUiThreadAsync(() =>
            { if (SameStallRun(session,run,index) && run.Request.Length==0) { run.Interrupt(); run.Attempt="";run.Detector=new(task.Seconds); } });
        }
        finally { await RunOnUiThreadAsync(() => run.Querying = false); }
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
