// -*- coding: utf-8 -*-
// TCP 会话版通道网关（P0.5d）：把 RdpChannelSession 的「读写一次任务」调用
// 翻译成 AgentSessionServer 的收发消息，行为语义与 RdpBridge 对齐。
//
// 与文件桥的三点差别：
//   1. 不再有字节偏移：实时日志按 Seq 游标消费，TryReadLiveLogs 的 byteOffset
//      参数被复用为「已消费的最大 Seq」，调用方不需要知道。
//   2. status 只保留最近一帧（代理侧 StatusFrame 自带完整事件表，会话层按 Seq 去重）。
//   3. stats / shot 由主控在收到消息时落盘，不再从共享目录扫文件。
//
// P7：`log` 帧到达时在主控侧**再投一次影**（协议缺口 #5 / #6）。Rust 代理只发原始行
// + 级别（它没有逐脚本适配器与中文任务名表），投影与心跳提示必须由主控补，
// 否则通道里看到的日志与本机执行完全是两种形态。投影逻辑与文件采集共用
// ExternalLogPipeline，不另写一份。

using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionGateway : IRdpChannelGateway, IConditionalCommandWriter, ITaskStallProbe, IDisposable
{
    private readonly AgentSessionServer _server;
    private readonly string _endpoint;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private string _currentId = string.Empty;
    private StatusFrame? _latestStatus;
    private readonly Queue<LogFrame> _logs = new();
    private readonly FailureLog.RepeatedStatus _unreadLogOverflow = new("agent-gateway.unread-log-overflow");
    private readonly FailureLog.RepeatedStatus _malformedStatusCollections = new("agent-gateway.null-status-collections");
    private readonly FailureLog.RepeatedFailure _tickFailure = new("agent-gateway.tick-log-projection");
    private readonly FailureLog.RepeatedFailure _modelAcquireFailure = new("agent-gateway.acquire-log-model");
    private readonly Queue<StatsFrame> _stats = new();
    private readonly Queue<ShotFrame> _shots = new();
    private long _lastLogSeq;

    /// <summary>主控投影序号独立递增，代理序号只用于接收去重。</summary>
    private long _maxLogSeq;
    private long _rawLogSeq;
    // 原始代理序号；只和同一个到达循环里的原始 LogFrame.Seq 比较，不能与投影序号混用。
    private long _lastRuleCaptureRawSeq;
    // 旧协议字段启用时，主控通过 CaptureTail 请求规则截图；模型结果不再参与请求。
    private bool _captureModelErrors;

    /// <summary>
    /// 主控侧日志投影器（P7）。<c>null</c> = 不投影（保持代理原样，用于排障对照）。
    ///
    /// <para>它是有状态的（适配器探测、断点续接、心跳计时），**必须整条通道一份**，
    /// 不能每帧新建 —— 新建的话适配器永远停在"前 32 行探针期"，也永远不会补心跳。</para>
    /// </summary>
    private readonly AgentLogProjector? _logProjector;
    private bool _analyzeLogs;
    // Only a fully configured, transport-confirmed command may reuse the stateful projector.
    // Until setup succeeds its log rows are retained for archive only; ACK/status remain live.
    private bool _logSetupDegraded;

    private readonly Task _pumpTask;
    private readonly Action<StatsFrame>? _statsSink;
    private readonly Action<ShotFrame>? _shotSink;
    private int _disposed;

    /// <param name="statsSink">收到统计帧时的落盘回调（主控负责，见决策 10）。</param>
    /// <param name="shotSink">收到超时截图的落盘回调。</param>
    /// <param name="logProjector">
    /// 主控侧日志投影器（P7）。为 <c>null</c> 时日志帧原样透传。
    /// </param>
    public AgentSessionGateway(
        AgentSessionServer server,
        string endpoint,
        int port,
        Action<StatsFrame>? statsSink = null,
        Action<ShotFrame>? shotSink = null,
        AgentLogProjector? logProjector = null)
    {
        _server = server;
        _endpoint = endpoint;
        _port = port;
        _statsSink = statsSink;
        _shotSink = shotSink;
        _logProjector = logProjector;
        var token = _cts.Token;
        _pumpTask = Task.Run(() => PumpAsync(token));
    }

    public AgentSessionServer Server => _server;
    internal string CaptureHost { get; init; } = string.Empty;

    public int Port => _port;

    internal UpdateNetworkSettings Network { get; init; } = new("system", "");

    /// <summary>会话是否建立且 20 秒内有消息（开跑闸门的唯一在线判据）。</summary>
    public bool IsOnline => Volatile.Read(ref _disposed) == 0 && _server.IsOnline;

    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// 本通道最后看到的 phase（会话断开也保留）。
    ///
    /// <para>给 R14 的残留提示用：代理进程一走，主控只剩这条线索能判断
    /// “它死的时候是不是正在跑任务”。没有收到过任何状态时返回空串。</para>
    /// </summary>
    public string LastStatusPhase
    {
        get
        {
            lock (_gate)
            {
                return _latestStatus?.Phase ?? string.Empty;
            }
        }
    }

    public string CommandPath => $"TCP 会话 {_endpoint}";

    public void EnsureDirectory()
    {
        // TCP 没有共享目录；保留方法只为与文件桥同接口。
    }

    public bool WriteCommand(RdpCommand command) => WriteCommandCore(command, null, null);
    public bool WriteCommand(RdpCommand command, Action onTransportWritten) => WriteCommandCore(command, null, onTransportWritten);
    string? IConditionalCommandWriter.CurrentGeneration => _server.CurrentGeneration;
    Task<bool> ITaskStallProbe.ProbeTaskStallAsync(string generation) => _server.ProbeTaskStallAsync(generation);
    bool IConditionalCommandWriter.TryWriteAtGeneration(RdpCommand command, string generation, Action onTransportWritten) =>
        WriteCommandCore(command, generation, onTransportWritten);

    private bool WriteCommandCore(RdpCommand command, string? generation, Action? onTransportWritten)
    {
        LastError = string.Empty;
        if (!IsOnline)
        {
            FailureLog.Write("agent-gateway.command-offline", correlation: command.Id, code: _port);
            LastError = $"目标会话的代理未连接（{_endpoint}）。请确认代理已启动并完成认证。";
            return false;
        }
        if (TaskCompatibilityGuard.FirstEnabledIssue(command.Tasks) is { } blocked)
        {
            FailureLog.Write("task-compat.gateway-rejected", correlation: command.Id, code: _port);
            LastError = blocked.Reason;
            return false;
        }

        var frame = new CommandFrame
        {
            Id = command.Id,
            CreatedAt = command.CreatedAt,
            ControllerUser = command.ControllerUser,
            Tasks = new List<TaskConfig>(),
            ShutdownAfterDone = command.ShutdownAfterDone,
            ShutdownDelaySeconds = command.ShutdownDelaySeconds,
            EnableTimeoutScreenshot = command.EnableTimeoutScreenshot,
            EnableLogErrorScreenshot = command.EnableLogErrorScreenshot,
            EnableModelLogErrorScreenshot = command.EnableModelLogErrorScreenshot,
            PreWaitDoneForOrder = command.PreWaitDoneForOrder,
            NotifyOnTaskDone = false,
            NotifyOnAllDone = false,
            IncludeStatsRuns = true,
            StallGuards = command.StallGuards,
        };
        foreach (var task in command.Tasks)
        {
            if (task is not null && !TaskCompatibilityGuard.IsEffectivelyEnabled(task) &&
                TaskCompatibilityGuard.IsLegacyMasTask(task)) continue;
            frame.Tasks.Add(task.Clone());
        }

        var sent = false;
        var error = string.Empty;
        try
        {
            lock (_gate)
            {
                sent = _server.SendCommand(frame, out error, generation);
                if (sent)
                {
                    _logSetupDegraded = true;
                    onTransportWritten?.Invoke();
                    ResetStatus(command.Id);
                    _captureModelErrors = command.EnableModelLogErrorScreenshot;
                    if (_logProjector is not null)
                    {
                        _logProjector.ConfigureTasks(command.Tasks, command.EnableModelLogErrorScreenshot, command.Id);
                        _logProjector.SetKeywords(command.Tasks.SelectMany(task => task.ExternalLogKeywords ?? new List<string>())
                            .Where(keyword => !string.IsNullOrWhiteSpace(keyword)).ToArray());
                        _analyzeLogs = command.Tasks.Any(task => task.Enabled && task.ExternalLogActive);
                    }
                    _logSetupDegraded = false;
                }
            }
        }
        catch (Exception sendError)
        {
            FailureLog.Write("agent-gateway.send-command", sendError, command.Id, _port);
            LastError = $"向代理 {_endpoint} 下发指令失败：{sendError.Message}";
            return false;
        }
        if (!sent)
        {
            LastError = $"向代理 {_endpoint} 下发指令失败：{error}";
            return false;
        }
        return true;
    }

    /// <summary>TCP 会话有 ack：代理收到指令立刻回一帧。</summary>
    public bool SupportsAck => true;

    /// <summary>
    /// 取指定指令的 ack 帧；还没到就返回 <c>null</c>。
    ///
    /// <para>为什么要等这一帧：代理收到指令立刻回 ack，<c>ok=false</c> 表示它正忙着上一轮、
    /// 这条指令被整条丢掉。不等的话主控照样把界面切到"运行中"，而真正在跑的是上一批 ——
    /// 之后所有事件都对不上，用户看到的是"点了没反应"或"卡在运行中"。</para>
    /// </summary>
    public AckFrame? TryReadAck(string commandId)
    {
        var ack = _server.LastAck;
        return ack is not null && string.Equals(ack.Id, commandId, System.StringComparison.Ordinal)
            ? ack
            : null;
    }

    public void ResetStatus(string commandId)
    {
        lock (_gate)
        {
            if (string.Equals(_currentId, commandId, StringComparison.Ordinal)) return;
            EndLogAnalysis(_currentId);
            _currentId = commandId ?? string.Empty;
            _latestStatus = null;
            _unreadLogOverflow.End();
            _malformedStatusCollections.End();
            _tickFailure.End(recovered: false);
            _logs.Clear();
            _lastLogSeq = 0;
            _maxLogSeq = 0;
            _rawLogSeq = 0;
            _lastRuleCaptureRawSeq = 0;
            _logProjector?.Reset();
        }
        LastError = string.Empty;
    }

    public void EndLogAnalysis(string commandId)
    {
        lock (_gate)
        {
            if (!string.Equals(commandId, _currentId, StringComparison.Ordinal)) return;
            _server.EndRawLogArchive(commandId);
            _captureModelErrors = false;
            if (_logProjector is null) return;
            _analyzeLogs = false;
            _modelAcquireFailure.End(recovered: false);
            ReleaseLogModel(_logProjector);
        }
    }

    private void ReleaseLogModel(AgentLogProjector projector)
    {
        var usage = projector.ModelUsage;
        projector.ModelUsage = null;
        try { usage?.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-gateway.release-log-model", error, _currentId, _port); }
    }

    public RdpStatus? TryReadStatus()
    {
        lock (_gate)
        {
            var frame = _latestStatus;
            if (frame is null || !string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal))
            {
                return null;
            }

            _malformedStatusCollections.Observe((frame.Events is null ? 1 : 0) + (frame.CandidateProcesses is null ? 2 : 0), frame.Id);
            return new RdpStatus
            {
                CommandId = frame.Id,
                AgentUser = frame.AgentUser,
                AgentVersion = frame.AgentVersion,
                Phase = frame.Phase,
                TerminalOutcome = frame.TerminalOutcome,
                SourceGeneration = frame.SourceGeneration,
                StatusText = frame.StatusText,
                CurrentTask = frame.CurrentTask,
                Progress = frame.Progress,
                Total = frame.Total,
                ElapsedSeconds = frame.ElapsedSeconds,
                UpdatedAt = frame.UpdatedAt,
                Machine = frame.Machine,
                Events = frame.Events is null ? [] : new List<RdpTaskEvent>(frame.Events),
                LiveLogProtocol = frame.LiveLogProtocol,
                LiveLogError = frame.LiveLogError,
                CandidateProcesses = frame.CandidateProcesses is null ? [] : new List<RdpCandidateProcess>(frame.CandidateProcesses),
            };
        }
    }

    public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
    {
        logs = new List<RdpLiveLog>();
        lock (_gate)
        {
            if (!string.Equals(commandId, _currentId, StringComparison.Ordinal)) return false;
            // 心跳 / 日志中断（缺口 #6）：这条 1 Hz 的读路径是唯一稳定的节拍源 ——
            // 代理侧不会知道主控面板上已经多久没刷新了，只有这里能补。
            // 必须在取快照**之前**入队，否则这一拍补出来的行要等下一拍才显示。
            if (!_logSetupDegraded && _logProjector is not null && Volatile.Read(ref _disposed) == 0)
            {
                LogFrame? template = null;
                foreach (var queued in _logs)
                {
                    if (string.Equals(queued.Id, _currentId, System.StringComparison.Ordinal))
                    {
                        template = queued;
                    }
                }

                try
                {
                    var source = template ?? new LogFrame { Id = _currentId };
                    foreach (var tick in _logProjector.Tick(source, _maxLogSeq + 1, CurrentRunIsTerminal)) EnqueueProjected(tick);
                    _tickFailure.End(recovered: true);
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.agent-session-gateway.try-read-live-logs.5a1223b1", handledRoute: true);
                    _tickFailure.Report(error, _currentId);
                }
            }
            // The remote run may continue during a disconnect. Release usage even if setup failed.
            if (_logProjector is not null && Volatile.Read(ref _disposed) == 0)
            {
                if (!_server.IsOnline) ReleaseLogModel(_logProjector);
            }

            var seq = byteOffset;
            foreach (var frame in _logs)
            {
                if (!string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal)) continue;
                if (frame.Seq <= seq) continue;
                seq = frame.Seq;
                logs.Add(new RdpLiveLog
                {
                    CommandId = frame.Id,
                    Seq = frame.Seq,
                    Time = frame.Time,
                    TaskName = frame.TaskName,
                    Message = frame.Message,
                    ArchiveMessage = frame.ArchiveMessage,
                    AnalysisErrors = frame.AnalysisErrors,
                    AnalysisComplete = frame.AnalysisComplete,
                    AnalysisModelIdentity = frame.AnalysisModelIdentity,
                    AnalysisModelGeneration = frame.AnalysisModelGeneration,
                    CaptureTail = frame.CaptureTail,
                    CaptureConnectionGeneration = frame.CaptureConnectionGeneration,
                    RawCaptureId = frame.RawCaptureId,
                    Level = frame.Level,
                    IsAbnormal = frame.IsAbnormal,
                    Compact = frame.Compact,
                    Kind = frame.Kind,
                });
            }

            _lastLogSeq = Math.Max(_lastLogSeq, seq);
            byteOffset = _lastLogSeq;
            if (_lastLogSeq >= _maxLogSeq) _unreadLogOverflow.Observe(0);
            return logs.Count > 0 || _latestStatus is not null;
        }
    }

    // Access under _gate. The latest status and projected log queue share the same command ID.
    private bool CurrentRunIsTerminal => _latestStatus is { } status &&
        (status.Phase is "done" or "stopped" or "error" ||
         status.Events?.Any(e => e?.Kind == RdpEventKinds.Finished) == true);

    private void TryRequestRuleErrorCaptureLocked(LogFrame log)
    {
        if (!_captureModelErrors || log.CaptureTail == 0 || !string.IsNullOrEmpty(log.RawCaptureId) ||
            log.Seq <= _lastRuleCaptureRawSeq || CurrentRunIsTerminal ||
            !ExternalLogFilter.IsScreenshotError(log.Message ?? string.Empty)) return;
        var captureId = Guid.NewGuid().ToString("N")[..12];
        if (!_server.SendLogErrorCapture(log.Id, log.TaskName, captureId, log.CaptureTail, log.CaptureConnectionGeneration))
            return;
        _lastRuleCaptureRawSeq = log.Seq;
        log.RawCaptureId = captureId;
    }

    internal string? TryCaptureModelLogError(string commandId, RdpLiveLog log)
    {
        // 兼容旧调用和旧测试的入口。截图只由 HandleIncomingFrame 的原始规则错误请求，
        // 模型摘要、模型失败或模型漏判都不能再生成抓图标识。
        _ = commandId;
        _ = log;
        return null;
    }

    public bool SupportsPause => _server.SupportsPause;

    public bool WritePause(string commandId, bool paused) => _server.WritePause(commandId, paused);

    public bool WriteStop(string commandId, bool emergency) => WriteStop(commandId, emergency, stopScriptOnly: false);

    public bool WriteStop(string commandId, bool emergency, bool stopScriptOnly)
    {
        LastError = string.Empty;
        if (!_server.SendStop(commandId, emergency, stopScriptOnly))
        {
            LastError = $"向代理 {_endpoint} 下发停止失败：会话已断开。";
            return false;
        }

        return true;
    }

    /// <summary>取出本轮到达的统计快照（由主控落盘）。</summary>
    public List<StatsFrame> DrainStats()
    {
        lock (_gate)
        {
            var result = new List<StatsFrame>(_stats);
            _stats.Clear();
            return result;
        }
    }

    /// <summary>取出本轮到达的超时截图（由主控落盘）。</summary>
    public List<ShotFrame> DrainShots()
    {
        lock (_gate)
        {
            var result = new List<ShotFrame>(_shots);
            _shots.Clear();
            return result;
        }
    }

    private Task PumpAsync(CancellationToken token) => Task.WhenAll(
        ReadAllAsync(_server.Statuses, "agent-gateway.read-status", token),
        ReadAllAsync(_server.Logs, "agent-gateway.read-logs", token),
        ReadAllAsync(_server.Stats, "agent-gateway.read-stats", token),
        ReadAllAsync(_server.Shots, "agent-gateway.read-shots", token));

    private async Task ReadAllAsync<T>(ChannelReader<T> reader, string stage, CancellationToken token)
    {
        try
        {
            await foreach (var frame in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (token.IsCancellationRequested) return;
                HandleIncomingFrame(frame);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-session-gateway.read-all-async.0fa202c9", handledRoute: true);
        }
        catch (Exception error) { FailureLog.Write(stage, error, _server.ChannelId, _port); }
    }

    private void HandleIncomingFrame<T>(T frame)
    {
        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                switch (frame)
                {
                    case StatusFrame status:
                        if (string.Equals(status.Id, _currentId, StringComparison.Ordinal))
                        {
                            _latestStatus = status;
                        }
                        break;
                    case LogFrame log:
                        if (!string.Equals(log.Id, _currentId, StringComparison.Ordinal) || log.Seq <= _rawLogSeq) break;
                        _rawLogSeq = log.Seq;
                        if (_logSetupDegraded)
                        {
                            EnqueueProjected(ArchiveOnlyAfterSetupFailure(log));
                            break;
                        }
                        TryRequestRuleErrorCaptureLocked(log);
                        if (_analyzeLogs && _logProjector is { ModelUsage: null } projector)
                        {
                            try
                            {
                                projector.ModelUsage = TaskLogModel.Acquire();
                                _modelAcquireFailure.End(recovered: true);
                            }
                            catch (Exception error) {
                                if (FailureLog.HandledRouteTraceEnabled)
                                    FailureLog.Write("catch-route.delegated.agent-session-gateway.handle-incoming-fra.9f6d20cf", handledRoute: true);
                                _modelAcquireFailure.Report(error, log.Id);
                            }
                        }
                        foreach (var projected in ProjectIncomingLog(log)) EnqueueProjected(projected);
                        break;
                    case StatsFrame stats:
                        _stats.Enqueue(stats);
                        while (_stats.Count > 16) _stats.Dequeue();
                        break;
                    case ShotFrame shot:
                        _shots.Enqueue(shot);
                        while (_shots.Count > 16) _shots.Dequeue();
                        break;
                }
            }

            // 落盘在锁外做，避免磁盘等待阻塞状态读取。
            if (frame is StatsFrame statsToSave) _statsSink?.Invoke(statsToSave);
            if (frame is ShotFrame shotToSave) _shotSink?.Invoke(shotToSave);
        }
        catch (Exception error)
        {
            var (operation, id) = frame switch
            {
                LogFrame log => ("agent-gateway.project-log", log.Id),
                StatsFrame stats => ("agent-gateway.save-stats", stats.Id),
                ShotFrame shot => ("agent-gateway.save-shot", shot.Id),
                StatusFrame status => ("agent-gateway.apply-status", status.Id),
                _ => ("agent-gateway.handle-frame", _server.ChannelId),
            };
            FailureLog.Write(operation, error, id, _port);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); }
        catch (Exception error) { FailureLog.Write("agent-gateway.cancel", error, _server.ChannelId, _port); }
        try
        {
            if (!_pumpTask.Wait(TimeSpan.FromSeconds(2)))
                FailureLog.Write("agent-gateway.stop-timeout", correlation: _server.ChannelId, code: _port, elapsedMs: 2_000);
        }
        catch (Exception error) { FailureLog.Write("agent-gateway.stop", error, _server.ChannelId, _port); }
        lock (_gate)
        {
            _analyzeLogs = false;
            if (_logProjector is not null) ReleaseLogModel(_logProjector);
            _unreadLogOverflow.End();
            _malformedStatusCollections.End();
            _tickFailure.End(recovered: false);
            _modelAcquireFailure.End(recovered: false);
            try { _logProjector?.EndDiagnostics(); }
            catch (Exception error) { FailureLog.Write("agent-gateway.end-log-diagnostics", error, _server.ChannelId, _port); }
        }
        _cts.Dispose();
    }

    private static LogFrame ArchiveOnlyAfterSetupFailure(LogFrame frame)
    {
        return new LogFrame
        {
            Id = frame.Id, Seq = frame.Seq, Time = frame.Time, TaskName = frame.TaskName,
            Level = frame.Level, ArchiveMessage = frame.Message, Message = string.Empty,
            Kind = string.Empty, Compact = false, IsAbnormal = false,
            AnalysisErrors = Array.Empty<AnalyzedTaskError>(), AnalysisComplete = false,
            AnalysisModelIdentity = string.Empty, AnalysisModelGeneration = 0,
            CaptureTail = 0, RawCaptureId = string.Empty, CaptureConnectionGeneration = null,
        };
    }

    private IReadOnlyList<LogFrame> ProjectIncomingLog(LogFrame frame)
    {
        if (_logProjector is not null)
        {
            try { return _logProjector.Project(frame); }
            catch (Exception error)
            {
                FailureLog.Write("agent-gateway.project-log-fallback", error, frame.Id);
                frame.ArchiveMessage ??= frame.Message;
                frame.Message = string.Empty;
            }
        }
        return new[] { frame };
    }

    private void EnqueueProjected(LogFrame frame)
    {
        if (_logProjector is not null) frame.CaptureTail = 0;
        frame.Seq = ++_maxLogSeq;
        _logs.Enqueue(frame);
        while (_logs.Count > 4000)
        {
            var removed = _logs.Dequeue();
            if (removed.Seq > _lastLogSeq) _unreadLogOverflow.Observe(4000, removed.Id);
        }
    }
}
