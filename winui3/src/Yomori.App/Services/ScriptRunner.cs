// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Helpers;
using Yomori.Models;
using ScriptLaunchService = Yomori.Services.Scripting.ScriptLaunchService;
using ScriptMonitorPolicy = Yomori.Services.Scripting.ScriptMonitorPolicy;
using ScriptMonitorProbe = Yomori.Services.Scripting.ScriptMonitorProbe;
using MonitorDiagnostics = Yomori.Services.Scripting.ScriptMonitorProbe.MonitorDiagnostics;
using ScriptLaunchConfirmation = Yomori.Services.Scripting.ScriptLaunchConfirmation;
using ScriptSubtaskService = Yomori.Services.Scripting.ScriptSubtaskService;
using ScriptTaskStepService = Yomori.Services.Scripting.ScriptTaskStepService;
using ScriptTaskTimeout = Yomori.Services.Scripting.ScriptTaskTimeout;
using ScriptTaskExitCleanup = Yomori.Services.Scripting.ScriptTaskExitCleanup;
using ScriptManualStopVerification = Yomori.Services.Scripting.ScriptManualStopVerification;
using ScriptTaskProcess = Yomori.Services.Scripting.ScriptTaskProcess;

namespace Yomori.Services;

public sealed class AbnormalEvent
{
    public string Time { get; set; } = string.Empty;
    public string TaskName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Severity { get; set; } = "error";
    public string LogFile { get; set; } = string.Empty;
    public string LogSession { get; set; } = string.Empty;
}

/// <summary>单个任务完成的快照，用于通知与 RDP 跨会话状态回传。</summary>
public sealed class TaskCompletedInfo
{
    public string Name { get; set; } = string.Empty;

    /// <summary>1-based 序号。未知时为 0。</summary>
    public int Index { get; set; }

    public int Total { get; set; }

    public int ElapsedSeconds { get; set; }

    /// <summary>人类可读的结束原因，例如「正常结束，退出码：0」。</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>是否为异常结束（启动失败 / 超时强退 / 路径无效等）。</summary>
    public bool IsAbnormal { get; set; }

    public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.Now;

    public string Headline =>
        Total > 0 && Index > 0 ? $"({Index}/{Total}) {Name}" : Name;
}

public sealed class AbnormalReport
{
    public string Version { get; set; } = "v2.0 WinUI";
    public string CreatedAt { get; set; } = string.Empty;
    public string LogFile { get; set; } = string.Empty;
    public string LogSession { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<AbnormalEvent> Events { get; set; } = new();
}

/// <summary>带任务归属的外部日志行，供代理写入独立 live-log 文件。</summary>
public sealed class TaskExternalLogLine
{
    public TaskExternalLogLine(string taskName, ExternalLogLine line, string runId = "")
    {
        TaskName = taskName;
        Line = line;
        RunId = runId;
    }

    public string TaskName { get; }
    public ExternalLogLine Line { get; }
    internal string RunId { get; }
    internal bool CaptureModelErrors { get; init; }
}

internal sealed class ExternalLogTailState
{
    public ExternalLogTailState(TaskConfig task, ExternalLogTail tail)
    {
        Task = task;
        Tail = tail;
        Stop = new CancellationTokenSource();
    }

    public TaskConfig Task { get; }
    public ExternalLogTail Tail { get; }
    public CancellationTokenSource Stop { get; }
    public Task? Worker { get; set; }
    public string ReportedError { get; set; } = string.Empty;
    public volatile IMonitoredProcess? ScreenshotProcess;
    public volatile bool AwaitingScreenshotProcess;
    public Task? ScreenshotWorker { get; set; }
    public long? LastLogErrorAt { get; set; }
}

/// <summary>
/// 任务队列执行器。完整移植 Python 版 ScriptRunnerWorker 的调度语义：
/// 顺序执行 / 暂停 / 停止 / 紧急停止 / 三层清理 / 超时兜底。
/// </summary>
public sealed class ScriptRunner
{
    private const double MonitorAbsentGraceSeconds = ScriptMonitorPolicy.MonitorAbsentGraceSeconds;
    private const double MonitorDetectDeadlineSeconds = ScriptMonitorPolicy.MonitorDetectDeadlineSeconds;

    private const int ErrorLockBaseSeconds = 15;
    private static readonly SemaphoreSlim s_taskThreadSlots = new(AppConfig.MaxActiveTaskThreads);
    private static int s_liveTaskWorkers;
    private static int s_liveLogWorkers;

    // Fixed for the lifetime of this runner. Preparation cannot start a process; execution returns
    // the actual monitored process, never a log-derived status or a synthetic completion.
    internal delegate ScriptLaunchService.Preparation PreparePlan(ScriptLaunchService.Request request,
        Func<string, FileAttributes> readAttributes, Func<ScriptLaunchService.CommandInput, ScriptLaunchService.Command> buildCommand);
    internal delegate IMonitoredProcess StartProcess(string fileName, string arguments, string workingDirectory, bool requireElevation);
    internal PreparePlan PrepareScript { get; init; } = ScriptLaunchService.Prepare;
    internal StartProcess StartScript { get; init; } = ProcessLauncher.Start;
    internal Func<string, FileAttributes> ReadScriptAttributes { get; init; } = File.GetAttributes;
    internal delegate IMonitoredProcess? WorkerProbe(int parentPid, string imagePath, long launchedAt,
        uint sessionId, string? correlation, Action<string, int, int>? report);
    internal WorkerProbe FindWorker { get; init; } = ProcessLauncher.FindStartedChild;

    private readonly List<TaskConfig> _tasks;
    private readonly bool _shutdownAfterDone;
    private readonly int _shutdownDelaySeconds;
    private readonly bool _enableTimeoutScreenshot;
    private readonly bool _enableLogErrorScreenshot;
    private readonly bool _analyzeModelErrors;
    private static int _logErrorShotBusy;
    private static long? _lastLogErrorShotAt;
    private readonly FileLogger _logger;
    private readonly string _correlation;
    private readonly RuntimeStatsManager _stats;

    /// <summary>
    /// 已经在**主控端**完成「连接前等待」的任务序号（0 = 没有）。
    /// 代理侧遇到同一个序号就直接跳过那条等待，否则同一次等待会执行两遍。
    /// </summary>
    private readonly int _preWaitDoneForOrder;

    /// <summary>
    /// 本轮是否跑在目标会话的代理进程里。只影响收尾任务的日志措辞：
    /// 本地执行组没有通道，注销 / 断开无处落地，要明确说"已忽略"而不是让它看起来生效了。
    /// </summary>
    private readonly bool _runsInRemoteSession;

    private readonly object _sync = new();
    private readonly List<IMonitoredProcess> _currentProcesses = new();
    private readonly Queue<IMonitoredProcess> _processDisposalQueue = new();
    private volatile bool _earlyStopComplete = true;
    private bool _stopCleanupStarted;

    /// <summary>
    /// 本轮通过窗口标题监控**实际命中**的进程镜像名（如 <c>YuanShen</c> / <c>StarRail</c>）。
    /// 配置里写的常是中文窗口标题，靠它杀不掉也查不出，见 <see cref="LearnMonitorImageNames"/>。
    /// </summary>
    private readonly HashSet<string> _learnedImageNames = new(StringComparer.OrdinalIgnoreCase);

    // 仅供主动停止和候选展示。保留完整身份以拒绝已复用的 PID。
    private readonly HashSet<ProcessIdentity> _scriptDescendants = new();

    private readonly List<AbnormalEvent> _abnormalEvents = new();

    /// <summary>
    /// 当前运行中任务的外部日志跟踪器。
    ///
    /// 为什么放在 runner 里：<c>ScriptRunner</c> 同时被主控端本地执行与
    /// 远程代理（会话代理）复用，挂在这里两条路都有，
    /// 不用各写一遍。每个任务始终由独立 worker 抽取，暂停/启动确认也不停读。
    /// </summary>
    private readonly Dictionary<TaskConfig, ExternalLogTailState> _externalLogTails = new();
    private bool _externalLogTailsClosed;

    private volatile bool _stopRequested;
    private readonly CancellationTokenSource _stopCancellation = new();
    private readonly object _runLock = new();
    private Task? _runTask;
    /// <summary>
    /// 停止信号（<c>RequestStop</c> / <c>RequestEmergencyStop</c> 置位）。
    /// 让轮询循环能用可中断等待替代 <c>Thread.Sleep</c>：点「停止」时不必再
    /// 等满一个轮询周期才响应，循环里的 <c>_stopRequested</c> 检查也能立刻生效。
    /// </summary>
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private volatile bool _pauseRequested;
    private int _liveTaskWorkers;
    private volatile bool _runFinished;

    /// <summary>
    /// 「本次运行期间新出现的进程」候选，按任务名分组。
    ///
    /// <para>【为什么需要它】预设只能覆盖有数据的项目，48 款游戏里绝大多数（尤其手游走模拟器）
    /// 没有可靠的镜像名可预置。与其猜，不如把"这台机器上真的冒出来了什么"递给用户勾一下 ——
    /// 用户不需要知道 `Endfield.exe` 长什么样，点一下就把名字填进「游戏进程」。</para>
    ///
    /// <para>只在**本地执行**路径有意义：远程通道的采集发生在代理进程里，本进程读不到。
    /// 界面据此提示「远程通道请到目标会话里看」。</para>
    /// </summary>
    private readonly Dictionary<string, List<ProcessSnapshotEntry>> _candidateProcesses =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前实际执行 <see cref="RunOneTask"/> 的任务 worker 数，可供主界面采样。</summary>
    public static int LiveTaskWorkers => Volatile.Read(ref s_liveTaskWorkers);

    /// <summary>当前外部日志轮询 worker 数，可供主界面采样。</summary>
    public static int LiveLogWorkers => Volatile.Read(ref s_liveLogWorkers);

    public ScriptRunner(
        IEnumerable<TaskConfig> tasks,
        bool shutdownAfterDone,
        int shutdownDelaySeconds,
        FileLogger logger,
        RuntimeStatsManager stats,
        bool enableTimeoutScreenshot,
        int preWaitDoneForOrder = 0,
        bool runsInRemoteSession = false,
        bool enableLogErrorScreenshot = false, bool captureModelErrors = false, string? correlation = null)
    {
        _tasks = new List<TaskConfig>(tasks);
        _shutdownAfterDone = shutdownAfterDone;
        _shutdownDelaySeconds = Math.Max(0, shutdownDelaySeconds);
        _enableTimeoutScreenshot = enableTimeoutScreenshot;
        _enableLogErrorScreenshot = enableLogErrorScreenshot;
        // 模型结果只用于摘要与异常展示，不再授予或触发截图能力。
        _analyzeModelErrors = enableLogErrorScreenshot && captureModelErrors;
        _logger = logger;
        _correlation = correlation ?? Guid.NewGuid().ToString("N")[..12];
        _stats = stats;
        _preWaitDoneForOrder = preWaitDoneForOrder;
        _runsInRemoteSession = runsInRemoteSession;
        AbnormalReportPath = Path.Combine(logger.LogDir, "last_abnormal_report.json");
    }

    /// <summary>
    /// 【收尾】本轮的会话处置动作，由收尾任务登记，队列结束后由
    /// 远程执行收尾 读取执行。没有收尾任务时保持 <c>keep</c>。
    ///
    /// <para>为什么用属性而不是事件：主控端本地执行组根本没有订阅者，事件会变成"发了没人听"；
    /// 而代理侧是在 runner 跑完之后才需要这个值，读属性最直接，也不会跨轮残留
    /// （代理每轮新建一个 <c>ScriptRunner</c>）。</para>
    /// </summary>
    public string SessionFinishOverride { get; private set; } = SessionFinishModes.Keep;

    // ---------------- 外部脚本实时日志 ----------------

    private LaunchPresetLibrary? _logAdaptations;

    /// <summary>进程启动前建立 baseline；每个任务始终由独立 worker 读取。</summary>
    private ExternalLogTailState? StartExternalLogTail(TaskConfig task, string scriptDirectory)
    {
        if (!task.ExternalLogActive) { return null; }
        StopExternalLogTail(task);
        ExternalLogTail? createdTail = null;
        try
        {
            lock (_sync)
            {
                // WaitFirst 并发任务可能仍在启动，队列收尾后禁止再注册 worker。
                if (_externalLogTailsClosed) { return null; }
                var hint = new ExternalLogAdapterHint
                {
                    PresetId = task.LaunchPresetId,
                    EntryName = EntryNameOf(task.ScriptPath),
                    LogPath = task.ExternalLogPath,
                    LogPattern = task.ExternalLogPattern,
                };
                var tail = createdTail = new ExternalLogTail(task.ExternalLogPath, task.ExternalLogPattern,
                    task.ExternalLogEncoding, task.ExternalLogFollowTail, scriptDirectory,
                    task.ExternalLogRecursive, task.ExternalLogView, hint, _enableLogErrorScreenshot, analyzePanel: true,
                    displayRules: _logAdaptations is { } library ? LaunchPresetStore.FindLogRules(library, task) : null,
                    captureModelErrors: _analyzeModelErrors,
                    rawArchiveRoot: ExternalLogStore.RootDir, rawArchiveTag: ExternalLogStore.LocalChannelTag, rawCommand: _correlation)
                {
                    ModelTaskName = task.DisplayName,
                };
                var state = new ExternalLogTailState(task, tail)
                {
                    AwaitingScreenshotProcess = _enableLogErrorScreenshot
                };
                _externalLogTails[task] = state;
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                state.Worker = Task.Run(async () =>
                {
                    await start.Task.ConfigureAwait(false);
                    await ExternalLogTailLoopAsync(state).ConfigureAwait(false);
                });
                start.SetResult(true);
                createdTail = null; // the registered worker now owns the tail.
                return state;
            }
        }
        catch (Exception ex)
        {
            if (createdTail is not null)
            {
                lock (_sync)
                    if (_externalLogTails.TryGetValue(task, out var failed) && ReferenceEquals(failed.Tail, createdTail))
                        _externalLogTails.Remove(task);
                try { createdTail.Dispose(); }
                catch (Exception error) { FailureLog.Write("raw-log-archive.failed-tail-start", error, localOnly: true); }
            }
            FailureLog.Write("script-runner.start-external-log", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            EmitExternalLogDiagnostic(task, $"日志采集无法启动：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 取入口可执行文件名（识别深度适配器用）。
    ///
    /// <para>纯字符串处理、不做文件 IO：任务可能指向远程会话里的路径，本进程根本读不到；
    /// 同时认 `\` 与 `/`，Windows 路径与 Linux 风格路径都能取对。首尾引号先去掉 ——
    /// 用户从资源管理器「复制文件地址」粘进来的路径是带引号的。</para>
    /// </summary>
    private static string EntryNameOf(string? scriptPath)
    {
        var text = (scriptPath ?? string.Empty).Trim().Trim('"').Trim();
        if (text.Length == 0) { return string.Empty; }
        var cut = text.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? text[(cut + 1)..].Trim() : text;
    }

    private void StopAllExternalLogTails()
    {
        List<TaskConfig> tasks;
        lock (_sync)
        {
            _externalLogTailsClosed = true;
            tasks = new List<TaskConfig>(_externalLogTails.Keys);
        }
        foreach (var task in tasks) { StopExternalLogTail(task); }
    }

    /// <summary>等待该任务 worker 完成 final drain 和 Dispose 后才返回。</summary>
    private void StopExternalLogTail(TaskConfig task)
    {
        ExternalLogTailState? state;
        lock (_sync) { _externalLogTails.Remove(task, out state); }
        if (state is null) { return; }
        state.Tail.StopRawCapture();
        state.ScreenshotProcess = null;
        try
        {
            try { state.Stop.Cancel(); }
            catch (Exception error) { FailureLog.Write("script-runner.cancel-log-tail", error, _correlation); }
            WaitForLogWorker(state.Worker, "script-runner.join-log-tail");
            WaitForLogWorker(state.ScreenshotWorker, "script-runner.join-log-screenshot");
        }
        finally
        {
            try { state.Stop.Dispose(); }
            catch (Exception error) { FailureLog.Write("script-runner.dispose-log-tail", error, _correlation); }
        }

        void WaitForLogWorker(Task? worker, string operation)
        {
            try { worker?.GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                FailureLog.Write(operation, error, _correlation);
                EmitExternalLogDiagnostic(task, $"日志采集收尾失败：{error.GetType().Name}（0x{error.HResult:X8}）。");
            }
        }
    }

    private async Task ExternalLogTailLoopAsync(ExternalLogTailState state)
    {
        Interlocked.Increment(ref s_liveLogWorkers);
        try
        {
            // 保持异步启动，不让注册日志 worker 的任务同步执行首次文件轮询。
            await Task.Yield();
            while (!state.Stop.IsCancellationRequested)
            {
                if (!state.AwaitingScreenshotProcess) { ReadExternalLog(state, final: false); }
                try
                {
                    await Task.Delay(ExternalLogDefaults.PollIntervalMs, state.Stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (state.Stop.IsCancellationRequested)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.script-runner.external-log-tail-l.ecda9a92", handledRoute: true);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-runner.external-log-loop", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            EmitExternalLogDiagnostic(state.Task, $"日志采集停止：{ex.Message}");
        }
        finally
        {
            try
            {
                // HasUnreadData covers both the 256 KiB read cap and the 200-line emit cap.
                // Keep shutdown bounded even when a writer continues appending indefinitely.
                for (var batch = 0; batch < 64; batch++)
                {
                    ReadExternalLog(state, final: true);
                    if (!state.Tail.HasUnreadData) { break; }
                }
            }
            finally
            {
                try
                {
                    state.Tail.Dispose();
                }
                finally
                {
                    Interlocked.Decrement(ref s_liveLogWorkers);
                }
            }
        }
    }

    private int ReadExternalLog(ExternalLogTailState state, bool final)
    {
        var lines = final ? state.Tail.Drain(state.Task.ExternalLogKeywords)
            : state.Tail.Poll(state.Task.ExternalLogKeywords);
        var error = state.Tail.LastError;
        if (!string.Equals(state.ReportedError, error, StringComparison.Ordinal))
        {
            state.ReportedError = error;
            EmitExternalLogDiagnostic(state.Task, error.Length == 0 ? "日志采集已恢复。" : error);
        }
        if (!final && state.Tail.RawErrorCaptureId is { Length: > 0 } rawCaptureId)
            RequestLogErrorScreenshot(state, rawCaptureId);
        foreach (var line in lines) EmitExternalLogLine(state.Task, line);

        // 心跳 / 日志中断 / 适配器积压：没有新行的时候才更需要它（否则长任务在面板上看起来像卡死）。
        // Tick 一次可能吐出多条（适配器内部的合并组收尾、节流窗口到期），逐条照样发。
        foreach (var tick in state.Tail.Tick()) EmitExternalLogLine(state.Task, tick);

        return lines.Count;
    }

    private bool RequestLogErrorScreenshot(ExternalLogTailState state, string captureId)
    {
        var now = Environment.TickCount64;
        if (state.ScreenshotProcess is null || _stopRequested) { return false; }
        if (!ExternalLogFilter.StartsScreenshotErrorGroup(state.LastLogErrorAt, now))
        {
            state.LastLogErrorAt = now;
            return false;
        }
        state.LastLogErrorAt = now;
        if (Interlocked.CompareExchange(ref _logErrorShotBusy, 1, 0) != 0) { return false; }

        state.ScreenshotWorker = Task.Run(() =>
        {
            try
            {
                var started = Environment.TickCount64;
                if (_lastLogErrorShotAt is { } shotAt && started - shotAt < 2000) { return; }
                if (started - now >= 2000) { return; }
                lock (_sync)
                {
                    var process = state.ScreenshotProcess;
                    if (_stopRequested ||
                        process is null || !_currentProcesses.Contains(process) ||
                        process.Poll() is not null) { return; }
                }
                _lastLogErrorShotAt = started;
                CaptureTaskScreenshot(state.Task.DisplayName, "raw_log_error", captureId);
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-screenshot.error-worker", ex, captureId);
                Log($"日志报错截图失败：{ex.Message}");
            }
            finally { Volatile.Write(ref _logErrorShotBusy, 0); }
        });
        return true;
    }

    private void EmitExternalLogDiagnostic(TaskConfig task, string message) =>
        EmitExternalLogLine(task, new ExternalLogLine
        {
            Text = $"[日志采集] {message.Replace("异常", "错误", StringComparison.Ordinal)}",
            Level = ExternalLogLevel.Warn,
        }, diagnostic: true);

    private void EmitExternalLogLine(TaskConfig task, ExternalLogLine line, bool diagnostic = false)
    {
        // 诊断只走带任务归属的实时日志通道，不经 Logged/status.json.Events。
        InvokeSafely(TaskExternalLogLineRead, new TaskExternalLogLine(task.DisplayName, line, _stats.SessionId)
        {
            CaptureModelErrors = _analyzeModelErrors,
        }, nameof(TaskExternalLogLineRead));
        if (!diagnostic) { InvokeSafely(ExternalLogLineRead, line, nameof(ExternalLogLineRead)); }
    }

    public string AbnormalReportPath { get; }

    public bool HadTaskError { get; private set; }

    public int TaskErrorCount { get; private set; }

    /// <summary>
    /// 本轮是否被停止请求打断。
    ///
    /// <para>存在的理由：<see cref="Finished"/> 的参数是"停止或出错"，
    /// 停止分支同样传 true。回调方若只看那个参数，会把"用户点了停止"写成"异常"
    /// —— 远程代理以前就是这么把停止报成「已完成（有异常）」的。</para>
    /// </summary>
    public bool WasStopped => _stopRequested;

    public IReadOnlyList<AbnormalEvent> AbnormalEvents => _abnormalEvents;

    public event EventHandler<string>? Logged;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<(int Current, int Total)>? ProgressChanged;
    public event EventHandler<(string Name, int Index, int Total)>? TaskStarted;
    public event EventHandler<TaskCompletedInfo>? TaskCompleted;
    public event EventHandler<int>? ElapsedChanged;
    public event EventHandler<string>? TaskLaunchSucceeded;
    internal event EventHandler<string>? TaskScreenshotSaved;
    public event EventHandler<string>? TaskError;
    public event EventHandler<int>? ShutdownPrompt;
    public event EventHandler<bool>? Finished;
    // Snapshot the terminal branch before raising the legacy bool event; a later stop cannot rewrite it.
    internal enum EndReason { Completed, Stopped, Failed, CleanupUnconfirmed }
    internal EndReason CompletionReason { get; private set; }

    /// <summary>
    /// 外部脚本实时日志的一行（**全部**行都会触发，不抽样、不丢弃）。
    /// 订阅方自行决定怎么展示；跟踪失败不触发本事件。
    /// </summary>
    public event EventHandler<ExternalLogLine>? ExternalLogLineRead;

    /// <summary>外部日志行及其任务名，供代理独立写入 live-log.ndjson。</summary>
    public event EventHandler<TaskExternalLogLine>? TaskExternalLogLineRead;

    // ---------------- 对外控制 ----------------

    public void RequestPause()
    {
        _pauseRequested = true;
        RaiseStatus("已暂停");
        Log("收到暂停请求：任务队列会暂停计时和后续检查，已启动的外部脚本不会被强制暂停。");
    }

    public void RequestResume()
    {
        if (!_pauseRequested)
        {
            return;
        }

        _pauseRequested = false;
        RaiseStatus("运行中");
        Log("收到继续请求：任务队列恢复运行。");
    }

    /// <summary>
    /// 停止执行：队列立即停，并按**全部任务配置**做统一收尾。
    ///
    /// <para>【收尾范围为什么取全部】界面上只有一个停止按钮（原「紧急停止全部」已合并进来），
    /// 那它必须是"能停干净"的那个 —— 只清本轮启动过的任务会漏掉「启动后不等待」那类
    /// 已经脱离本轮的进程，用户看到的就是"点了停止，游戏还在跑"。</para>
    ///
    /// <para>请求线程只发取消信号并请求已登记的直接进程退出。整轮核对留给主循环，
    /// 等子任务汇合后再做，避免在界面线程等待进程退出。</para>
    /// </summary>
    public void RequestStop()
    {
        lock (_sync)
        {
            if (_stopRequested) return;
            _stopRequested = true;
        }
        _stopCancellation.Cancel();
        _stopSignal.Set();
        _pauseRequested = false;
        Log("收到停止请求：本轮立即停止，并按全部任务配置清理进程。");
        try { TerminateTrackedProcesses(); }
        catch (Exception error)
        {
            _earlyStopComplete = false;
            FailureLog.Write("script-cleanup.early-stop", error, _correlation);
        }
    }

    /// <summary>
    /// 兼容旧主控端下发的 <c>stop.json</c>（<c>emergency = true</c>）。
    ///
    /// <para>停止只有一个档位了，本方法等价于 <see cref="RequestStop"/>；保留它是因为
    /// 桥协议里 <c>emergency</c> 字段还在，旧版本主控端仍会带着 true 发过来。</para>
    /// </summary>
    public void RequestEmergencyStop() => RequestStop();

    // 请求线程只处理仍在登记表中的直接进程。先保存其后代身份，完整配置留待汇合后处理。
    private void TerminateTrackedProcesses()
    {
        lock (_sync)
        {
            if (!_stopRequested || _stopCleanupStarted || _currentProcesses.Count == 0) return;
            var processes = new List<IMonitoredProcess>(_currentProcesses);
            using var pins = new PinnedProcesses(_correlation);
            var targets = CaptureStopTargets(new List<TaskConfig>(), processes, pins, directOnly: true);
            _earlyStopComplete &= targets.Complete;
            if (!targets.Complete) return;
            foreach (var id in targets.Identities)
            {
                var process = processes.Find(item => item.Pid == id.Pid);
                if (process is null) _scriptDescendants.Add(id);
                else if (_currentProcesses.Contains(process) && process.Poll() is null && pins.IsAlive(id) is true)
                {
                    try { pins.RequestExit(id); }
                    catch (Exception error) { FailureLog.Write("script-cleanup.request-stop", error, _correlation, id.Pid); }
                }
            }
        }
    }

    /// <summary>Starts this runner at most once; concurrent callers observe the same execution task.</summary>
    public Task RunAsync()
    {
        lock (_runLock)
        {
            return _runTask ??= Task.Run(RunCore);
        }
    }

    // ---------------- 主循环 ----------------

    internal sealed record CleanupResult(bool Confirmed, string Stage, string Correlation);

    /// <summary>每个父任务与自己的子任务共享一次复查结果。后到的成功、取消或异常都不能覆盖首个失败。</summary>
    internal sealed class TaskCleanup
    {
        private CleanupResult? _failure;
        public CleanupResult? Failure => Volatile.Read(ref _failure);

        public void Record(CleanupResult result)
        {
            if (!result.Confirmed) Interlocked.CompareExchange(ref _failure, result, null);
        }

        public void Check(string stage, string correlation, Func<CleanupResult> verify)
        {
            try { Record(verify()); }
            catch (Exception error)
            {
                Record(new CleanupResult(false, stage, correlation));
                FailureLog.Write("script-cleanup.verify", error, correlation);
            }
        }

        public RunOutcome Resolve(RunOutcome outcome, bool stopRequested)
        {
            if (Failure is not null) return RunOutcome.CleanupUnconfirmed;
            return stopRequested ? RunOutcome.StopRequested : outcome;
        }
    }

    // 子任务和退出后清理结束前，不能把父任务成功写进统计或通知订阅者。
    internal sealed record PendingCompletion(int ElapsedSeconds, string? Status, bool Abnormal,
        string? StatsStatus = null, string? StatsWaitMode = null);

    internal sealed class TaskStep
    {
        public TaskCleanup Cleanup { get; } = new();
        public PendingCompletion? Completion { get; set; }
    }

    private void RunCore()
    {
        var stopped = false;

        try
        {
            _logAdaptations = LaunchPresetStore.Library;
            lock (_sync) _candidateProcesses.Clear();
            RaiseStatus("运行中");

            var enabledTasks = new List<TaskConfig>();
            foreach (var task in _tasks)
            {
                if (TaskCompatibilityGuard.IsEffectivelyEnabled(task))
                {
                    enabledTasks.Add(task);
                }
            }

            // 收尾任务恒排最后（与 TaskScopePlanner.TasksForScope 同一口径）：
            // 配置层已经保证过，这里再兜一次，免得指令是旧版主控端拼的、或导入的脏配置。
            enabledTasks.Sort((a, b) =>
            {
                var ra = TaskTypeResolver.IsFinish(a) ? 1 : 0;
                var rb = TaskTypeResolver.IsFinish(b) ? 1 : 0;
                return ra != rb ? ra.CompareTo(rb) : a.Order.CompareTo(b.Order);
            });

            var total = enabledTasks.Count;
            if (total == 0)
            {
                Log("没有启用的任务，执行结束。");
                RaiseStatus("已完成");
                RaiseProgress(0, 0);
                RaiseFinished(EndReason.Completed);
                return;
            }

            Log($"运行日志文件：{Path.GetFileName(_logger.LogPath)}");
            Log($"开始执行任务队列，共 {total} 个启用任务。");
            RaiseProgress(0, total);

            var index = 0;
            while (index < total)
            {
                WaitIfPaused();
                if (_stopRequested)
                {
                    stopped = true;
                    Log("检测到停止请求，后续任务不再执行。");
                    break;
                }

                var task = enabledTasks[index];

                // 并发组已停用：concurrent_group / concurrent_policy 字段只为兼容旧配置保留，
                // 执行器一律顺序执行，旧配置里填了组名也不会再并行。
                RaiseProgress(index + 1, total);
                RaiseTaskStarted(task.DisplayName, index + 1, total);
                RaiseStatus("运行中");
                RaiseElapsed(0);
                if (!WaitForTaskThreadSlot())
                {
                    stopped = true;
                    break;
                }

                var step = new TaskStep();
                RunOutcome outcome;
                try
                {
                    outcome = RunOneTask(task, index + 1, total, step);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("script-runner.execute-task", ex, level: FailureLog.Level.Warning, localOnly: true);
                    outcome = step.Cleanup.Resolve(RunOutcome.Continue, _stopRequested);
                    if (outcome != RunOutcome.CleanupUnconfirmed)
                    {
                        var message = $"任务「{task.DisplayName}」执行异常：{ex.Message}";
                        Log(message);
                        MarkTaskError(message, task.DisplayName);
                        step.Completion = new(0, "执行异常", true);
                    }
                }
                finally
                {
                    s_taskThreadSlots.Release();
                }

                // 只有用户确实请求了停止，才保留其整轮清理范围。失败本身不触发该操作。
                if (_stopRequested && outcome == RunOutcome.CleanupUnconfirmed)
                {
                    step.Cleanup.Check("用户请求结束本轮", _correlation, CleanupForStop);
                }

                if (outcome == RunOutcome.CleanupUnconfirmed)
                {
                    const string status = "异常（进程清理未确认）";
                    var failure = step.Cleanup.Failure!;
                    var elapsed = step.Completion?.ElapsedSeconds ?? 0;
                    SessionFinishOverride = SessionFinishModes.Keep;
                    _stopCancellation.Cancel();
                    var message = $"任务「{task.DisplayName}」在{failure.Stage}时未能确认进程退出，已取消后续任务和自动关机。请检查残留进程后重试。诊断编号 {failure.Correlation}。";
                    MarkTaskError(message, task.DisplayName);
                    Log(message);
                    RaiseStatus(status);
                    _stats.AddRecord(task.DisplayName, elapsed, status, step.Completion?.StatsWaitMode ?? task.WaitMode);
                    RaiseTaskCompleted(task.DisplayName, index + 1, total, elapsed, status, abnormal: true);
                    SaveAbnormalReport();
                    SaveStatsQuietly("清理未确认");
                    RaiseFinished(EndReason.CleanupUnconfirmed);
                    return;
                }

                if (step.Completion is { } done)
                {
                    if (done.StatsStatus is not null)
                        _stats.AddRecord(task.DisplayName, done.ElapsedSeconds, done.StatsStatus, done.StatsWaitMode ?? task.WaitMode);
                    if (done.Status is not null)
                        RaiseTaskCompleted(task.DisplayName, index + 1, total, done.ElapsedSeconds, done.Status, done.Abnormal);
                }
                index++;

                if (outcome != RunOutcome.Continue)
                {
                    stopped = true;
                    break;
                }
            }

            if (stopped)
            {
                // 等子任务退出复查结束后再统一执行一次，启动确认阶段被打断的进程也仍在登记表内。
                _stopCancellation.Cancel();
                // StopAll 只停止调度。整轮清理的唯一授权来自 RequestStop。
                if (_stopRequested)
                {
                    var stopCleanup = CleanupForStop();
                    if (!stopCleanup.Confirmed)
                    {
                        SessionFinishOverride = SessionFinishModes.Keep;
                        MarkTaskError($"队列收尾时未能确认相关进程退出，请检查残留进程。诊断编号 {stopCleanup.Correlation}。");
                    }
                }
                StopAllExternalLogTails();

                RaiseStatus("已停止");
                Log("任务队列已停止。");
                SaveAbnormalReport();
                SaveStatsQuietly("本次运行");
                RaiseFinished(EndReason.Stopped);
                return;
            }

            if (HadTaskError)
            {
                RaiseStatus("已完成（有异常）");
                RaiseProgress(total, total);
                Log("任务队列执行结束，但存在启动失败、脚本缺失、超时强退等异常。");
                Log($"异常已写入上次运行报告：{Path.GetFileName(AbnormalReportPath)}（位于日志目录）。");
            }
            else if (_abnormalEvents.Count > 0)
            {
                RaiseStatus("已完成（有提醒）");
                RaiseProgress(total, total);
                Log("任务队列执行结束，存在配置或监控目标提醒，但未判定为严重异常。");
                Log($"提醒已写入上次运行报告：{Path.GetFileName(AbnormalReportPath)}（位于日志目录）。");
            }
            else
            {
                RaiseStatus("已完成");
                RaiseProgress(total, total);
                Log("所有任务执行完成。");
            }

            SaveAbnormalReport();

            if (_shutdownAfterDone)
            {
                var delay = Math.Max(1, _shutdownDelaySeconds == 0 ? 60 : _shutdownDelaySeconds);
                Log($"已启用自动关机，将交由主界面弹出 {delay} 秒倒计时确认窗口。");
                InvokeSafely(ShutdownPrompt, delay, nameof(ShutdownPrompt));
            }
            else
            {
                Log("未启用自动关机。");
            }

            SaveStatsQuietly("本次运行");

            RaiseFinished(HadTaskError ? EndReason.Failed : EndReason.Completed);
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-runner.execute", ex, _correlation);
            RaiseStatus("异常");
            Log($"执行器发生异常：{ex.Message}");
            MarkTaskError($"执行器发生异常：{ex.Message}");
            SaveAbnormalReport();
            SaveStatsQuietly("异常前");

            RaiseFinished(EndReason.Failed);
        }
        finally
        {
            try { StopAllExternalLogTails(); }
            catch (Exception error) { FailureLog.Write("script-runner.stop-all-log-tails", error, _correlation); }
            try { QueueAllTrackedProcessesForDisposeIfFinished(markRunFinished: true); }
            catch (Exception error) { FailureLog.Write("script-runner.dispose-remaining-processes", error, _correlation); }
        }
    }

    private RunOutcome RunOneTask(TaskConfig task, int index, int total, TaskStep step)
    {
        // 「本次运行新出现了哪些进程」的基准：必须在真正起进程**之前**拍。
        // 放在 wrapper 里而不是 Core 里，是因为 Core 有多条 return 路径（正常完成 /
        // 停止 / 超时 / 失败），只有 finally 能一次盖全。
        var closeGames = task.UsesScriptExitCleanup;
        var cleanupId = Guid.NewGuid().ToString("N")[..12];
        var beforePids = CapturePidSnapshot(cleanupId, out var baselineComplete);
        using var scope = new TaskProcessScope(beforePids, baselineComplete, cleanupId);
        var scriptExited = false;
        using var subtasks = new ScriptSubtaskService.SubtaskRun(_stopCancellation.Token);
        RunOutcome outcome = RunOutcome.StopAll;
        Interlocked.Increment(ref s_liveTaskWorkers);
        Interlocked.Increment(ref _liveTaskWorkers);
        try
        {
            outcome = RunOneTaskCore(task, index, total, step, () =>
            {
                if (!task.HasEnabledSubtasks) return;
                subtasks.StartWorker((clock, cancellation) => RunSubtasksAsync(task, clock, cancellation, step.Cleanup));
            }, scope, out scriptExited);
        }
        catch (Exception error) when (scope.Started)
        {
            // 已经拿到启动句柄但尚未完成交接。异常不授权扩大清理范围，也不能放行下一项。
            step.Cleanup.Record(new CleanupResult(false, "脚本监控异常", cleanupId));
            FailureLog.Write("script-cleanup.monitor-interrupted", error, cleanupId);
            throw;
        }
        finally
        {
            try
            {
                subtasks.JoinWorker(task, outcome, step.Cleanup, () => _stopRequested, _correlation, Log);
            }
            finally
            {
                try
                {
                    LearnScriptDescendants(scope);
                    if (baselineComplete) RecordCandidateProcesses(task, beforePids);
                }
                catch (Exception error) { FailureLog.Write("script-runner.collect-candidate-processes", error, _correlation); }
                Interlocked.Decrement(ref s_liveTaskWorkers);
                if (Interlocked.Decrement(ref _liveTaskWorkers) == 0)
                {
                    try { QueueAllTrackedProcessesForDisposeIfFinished(); }
                    catch (Exception error) { FailureLog.Write("script-runner.queue-process-cleanup", error, _correlation); }
                }
                if (scriptExited && closeGames && !_stopRequested)
                {
                    step.Cleanup.Check("脚本退出后关闭游戏", cleanupId,
                        () => CloseGamesAfterScriptExit(task, scope, cleanupId));
                }
            }
        }
        return step.Cleanup.Resolve(outcome, _stopRequested);
    }

    private Task RunSubtasksAsync(TaskConfig task, Stopwatch clock, CancellationToken cancellation, TaskCleanup cleanup)
    {
        return ScriptSubtaskService.RunSubtasksAsync(task, clock, cancellation, cleanup,
            () => _pauseRequested, _correlation, CapturePidSnapshot, Log);
    }

    internal static CleanupResult StopSubtaskProcess(IMonitoredProcess process, string correlation)
    {
        return ScriptSubtaskService.StopSubtaskProcess(process, correlation);
    }

    // ---------------- 「本次运行新出现的进程」采集 ----------------

    /// <summary>
    /// 出现在候选里只会误导用户的进程名：系统/公共宿主、以及本程序自己。
    ///
    /// <para>判据是"杀掉它或把它登记进清理名单，会波及与本任务无关的东西"。
    /// 与进程清理的排除规则同源（见 llmdoc/execution/lifecycle.mdx），另加 Yomori 自身与
    /// 几个每次跑自动化都必然出现的壳（`conhost` / `WerFault` / `SearchApp`）。</para>
    /// </summary>
    private static readonly HashSet<string> CandidateProcessBlocklist = new(StringComparer.OrdinalIgnoreCase)
    {
        // 内核 / 会话宿主
        "system", "idle", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe",
        "services.exe", "lsass.exe", "svchost.exe", "fontdrvhost.exe", "dwm.exe",
        // 桌面外壳与交互宿主
        "explorer.exe", "sihost.exe", "ctfmon.exe", "conhost.exe", "dllhost.exe",
        "runtimebroker.exe", "taskhostw.exe", "searchapp.exe", "startmenuexperiencehost.exe",
        "shellexperiencehost.exe", "backgroundtaskhost.exe", "applicationframehost.exe",
        "textinputhost.exe", "werfault.exe", "wmiprvse.exe", "taskmgr.exe",
        // 本程序自己
        "yomori.exe", "yomori.agent.exe", "msedgewebview2.exe",
        // 运行时与脚本宿主：自动化工具必然带它们，但不是"这次任务专用的"
        "cmd.exe", "powershell.exe", "pwsh.exe", "python.exe", "pythonw.exe", "uv.exe",
        "node.exe", "java.exe", "javaw.exe", "dotnet.exe",
        // 系统服务（真机日志里这三个被当成候选报出来过）
        "rtkauduservice64.exe", "searchprotocolhost.exe", "searchfilterhost.exe",
        "searchindexer.exe", "sppsvc.exe", "spoolsv.exe", "audiodg.exe",
        "msmpeng.exe", "securityhealthservice.exe", "securityhealthsystray.exe",
        "smartscreen.exe", "wudfhost.exe", "useroobebroker.exe", "dcomlaunch.exe",
        "igfxem.exe", "nvcontainer.exe", "nvngx_update.exe", "nvsphelper64.exe",
        // 游戏栏与浏览器：跑自动化时被系统顺手拉起，或用户自己开着，都不是游戏本体
        "gamebar.exe", "gamebarftserver.exe", "gamebarpresencewriter.exe",
        "xboxgamebarwidgets.exe", "msedge.exe", "chrome.exe", "firefox.exe",
        // 本程序自己起的检测进程（TasklistHasImage）也会被采集到
        "tasklist.exe",
    };

    private static HashSet<int> CapturePidSnapshot(string? correlation, out bool complete)
    {
        var set = new HashSet<int>();
        foreach (var item in ProcessHelper.SnapshotProcesses(out complete, correlation))
        {
            if (item.Pid > 0)
            {
                set.Add(item.Pid);
            }
        }

        return set;
    }

    /// <summary>
    /// 算出本次任务"新出现、且不像工具/系统"的进程，存进 <see cref="_candidateProcesses"/>。
    ///
    /// <para>**只记录、不写入任何配置**。这些名字会被拿去填「游戏进程」，而那一栏是
    /// 在主动停止时会按名全局匹配，必须由用户勾选确认。</para>
    /// </summary>
    private void RecordCandidateProcesses(TaskConfig task, HashSet<int> beforePids)
    {
        if (beforePids.Count == 0)
        {
            // 开工前拍不到快照（系统受限），此时"差集"就是全量进程表 —— 宁可没有候选，
            // 也不能把几百个进程名糊到用户脸上。
            return;
        }

        var after = ProcessHelper.SnapshotProcesses();
        if (after.Count == 0)
        {
            return;
        }

        // 已在册的脚本进程与后代不算候选：它们本来就会被清理，不需要用户登记
        var knownPids = new HashSet<int>();
        lock (_sync)
        {
            foreach (var process in _currentProcesses)
            {
                knownPids.Add(process.Pid);
            }

            foreach (var item in _scriptDescendants)
            {
                knownPids.Add(item.Pid);
            }
        }

        // 工具自己的名字也不算：那正是"清理登记"里已经自动覆盖的部分
        var toolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scriptPath = task.ScriptPath.Trim().Length > 0
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(task.ScriptPath.Trim()))
            : null;
        foreach (var name in ProcessNamesForTask(task, scriptPath))
        {
            foreach (var candidate in ProcessHelper.ProcessNameCandidates(name))
            {
                toolNames.Add(ProcessHelper.BareImageName(candidate));
            }
        }

        var picked = new List<ProcessSnapshotEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in after)
        {
            if (item.Pid <= 0 || beforePids.Contains(item.Pid) || knownPids.Contains(item.Pid))
            {
                continue;
            }

            var bare = ProcessHelper.BareImageName(item.Name);
            if (bare.Length == 0
                || CandidateProcessBlocklist.Contains(bare)
                || CandidateProcessBlocklist.Contains(item.Name)
                || toolNames.Contains(bare)
                || !seenNames.Add(bare))
            {
                continue;
            }

            picked.Add(item);
            if (picked.Count >= CandidateProcessLimit)
            {
                break;
            }
        }

        if (picked.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            _candidateProcesses[task.DisplayName] = picked;
        }

        Log($"本次运行新出现 {picked.Count} 个进程，可作为「游戏进程」候选："
            + string.Join("、", picked.ConvertAll(p => p.Name)));
    }

    /// <summary>单个任务最多给几个候选（再多用户就不看了，而且多半是噪音）。</summary>
    private const int CandidateProcessLimit = 12;

    /// <summary>取某个任务的候选进程（界面的「从上次运行填入」用）。</summary>
    public IReadOnlyList<ProcessSnapshotEntry> CandidatesFor(string? taskName)
    {
        lock (_sync)
        {
            return _candidateProcesses.TryGetValue(taskName ?? string.Empty, out var list)
                ? new List<ProcessSnapshotEntry>(list)
                : new List<ProcessSnapshotEntry>();
        }
    }

    /// <summary>
    /// 全部候选（任务名 + 镜像名 + PID），供代理写进 <c>status.json</c> 回传主控端。
    ///
    /// <para>为什么要带任务名：一次运行可能有多个任务，主控端要按"用户当前选中的那条任务"
    /// 过滤候选 —— 把 A 任务的候选填到 B 任务里，等于给 B 配了它根本不认识的进程名。</para>
    /// </summary>
    public List<(string Task, string Name, int Pid)> CandidateSnapshot()
    {
        var result = new List<(string, string, int)>();
        lock (_sync)
        {
            foreach (var pair in _candidateProcesses)
            {
                foreach (var item in pair.Value)
                {
                    result.Add((pair.Key, item.Name, item.Pid));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 等待任务：只等一段时间。等待本身走 <see cref="WaitPoll"/>，暂停与停止都和脚本任务一致。
    ///
    /// <para>「连接前」的等待由主控端在写指令之前完成（那条通道只有首条任务能兑现），
    /// 所以这里遇到"连接前"的配置只有两种可能：它不是首条，或者主控端是老版本。
    /// 两种情况都按队列内等待处理，并留一行日志说明 —— 不静默降级。</para>
    /// </summary>
    private RunOutcome RunWaitTask(TaskConfig task, TaskStep step)
    {
        return ScriptTaskStepService.RunWaitTask(task, step, _preWaitDoneForOrder,
            () => _stopRequested, WaitPoll, Log, RaiseStatus);
    }

    private RunOutcome RunFinishTask(TaskConfig task, int index, int total)
    {
        return ScriptTaskStepService.RunFinishTask(task, index, total, _runsInRemoteSession,
            action => SessionFinishOverride = action, Log, RaiseTaskCompleted);
    }

    private RunOutcome RunOneTaskCore(TaskConfig task, int index, int total, TaskStep step, Action started,
        TaskProcessScope scope, out bool scriptExited)
    {
        scriptExited = false;
        if (TaskCompatibilityGuard.IsLegacyMasTask(task))
        {
            var blocked = TaskCompatibilityGuard.ReasonFor(task);
            var taskId = TaskCompatibilityGuard.StableTaskId(task);
            Log($"兼容检查：任务 ID {(taskId.Length == 0 ? "未分配" : taskId)}，入口 script-runner：{blocked}");
            MarkTaskError(blocked, task.DisplayName);
            RaiseTaskCompleted(task.DisplayName, index, total, 0, blocked, abnormal: true);
            return RunOutcome.Continue;
        }

        // 先按任务类型分流：等待与收尾都不起进程，只有脚本任务走下面那条完整链路。
        // 判据放在最前面，是为了不让"脚本路径为空"的分支误伤这两类任务。
        if (TaskKinds.IsWait(task.TaskKind))
        {
            started();
            return RunWaitTask(task, step);
        }

        if (TaskKinds.IsFinish(task.TaskKind))
        {
            return RunFinishTask(task, index, total);
        }

        var name = task.DisplayName;
        var scriptText = task.ScriptPath.Trim();
        var timeoutSeconds = task.TimeoutSeconds;

        Log($"开始执行任务：{name}");
        Log(FileLogger.BuildSessionMarker(name, "START"));
        Log($"脚本路径：{scriptText}");
        if (task.UseArgs && task.Args.Trim().Length > 0)
        {
            Log($"启动参数：{task.Args.Trim()}");
        }

        var monitorSpec = BuildMonitorSpec(task);
        var monitorOkWindow = task.UsesOkWindowMonitor;
        if (task.WaitMode == WaitModes.FireAndContinue)
        {
            Log("等待模式：启动后不等待；此任务启动成功后会立即进入后续任务。");
        }
        else
        {
            Log($"监控模式：{monitorSpec.Describe()}。监控目标出现后开始等待，连续消失 {MonitorAbsentGraceSeconds:0} 秒后继续下一个任务；超时仅作为兜底。");
        }

        using var windowDiagnostics = new MonitorDiagnostics();
        var attributeProbes = new List<(string Path, Exception? Error, bool IsDirectory)>();
        FileAttributes ReadAttributes(string path)
        {
            try
            {
                var attributes = ReadScriptAttributes(path);
                attributeProbes.Add((path, null, (attributes & FileAttributes.Directory) != 0));
                return attributes;
            }
            catch (Exception error)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.script-runner.read-attributes.d575e33e", handledRoute: true);
                attributeProbes.Add((path, error, false));
                throw;
            }
        }

        var preparation = PrepareScript(
            new ScriptLaunchService.Request(
                task.ScriptPath,
                task.ScriptProjectId,
                task.UseArgs,
                task.Args,
                monitorSpec.Kind,
                task.UsesOkWindowMonitor,
                task.WaitMode,
                AppPaths.BaseDir),
            ReadAttributes,
            input =>
            {
                var sourceRoot = input.OneDragonSourceRoot;
                var (commandFile, commandArguments) = sourceRoot is null
                    ? CommandLine.BuildTaskCommand(input.ScriptPath, input.UseArgs, input.Args ?? string.Empty)
                    : CommandLine.BuildOneDragonSourceCommand(sourceRoot, input.UseArgs, input.Args ?? string.Empty);
                return new ScriptLaunchService.Command(commandFile, commandArguments);
            });

        if (!preparation.Ready || preparation.Plan is not { } plan)
        {
            switch (preparation.Status)
            {
                case ScriptLaunchService.PreparationStatus.EmptyScriptPath:
                {
                    var message = $"任务「{name}」脚本路径为空，已跳过。";
                    Log(message);
                    MarkTaskError(message, name);
                    RaiseTaskCompleted(name, index, total, 0, "脚本路径为空，已跳过", abnormal: true);
                    return RunOutcome.Continue;
                }

                case ScriptLaunchService.PreparationStatus.ScriptNotFound:
                case ScriptLaunchService.PreparationStatus.InvalidScriptPath:
                case ScriptLaunchService.PreparationStatus.ScriptAccessFailed:
                {
                    var error = preparation.Error;
                    FailureLog.Write("script-runner.check-entry", code: error?.HResult ?? 0,
                        level: FailureLog.Level.Warning, localOnly: true);
                    var cause = preparation.Status switch
                    {
                        ScriptLaunchService.PreparationStatus.ScriptNotFound => "脚本不存在",
                        ScriptLaunchService.PreparationStatus.InvalidScriptPath => "脚本路径非法",
                        _ => "无法访问脚本",
                    };
                    var message = $"任务「{name}」{cause}，已跳过：{scriptText}";
                    Log(message);
                    MarkTaskError(message, name);
                    RaiseTaskCompleted(name, index, total, 0, $"{cause}，已跳过", abnormal: true);
                    return RunOutcome.Continue;
                }

                case ScriptLaunchService.PreparationStatus.CommandBuildFailed:
                case ScriptLaunchService.PreparationStatus.Ready:
                default:
                {
                    var error = preparation.Error ?? new InvalidOperationException("未生成启动计划");
                    FailureLog.Write("script-runner.build-launch", error, level: FailureLog.Level.Warning, localOnly: true);
                    var message = $"任务「{name}」构建启动命令失败，已跳过：{error.Message}";
                    Log(message);
                    MarkTaskError(message, name);
                    RaiseTaskCompleted(name, index, total, 0, "构建启动命令失败，已跳过", abnormal: true);
                    return RunOutcome.Continue;
                }

                case ScriptLaunchService.PreparationStatus.OkApEnvironmentUnconfirmed:
                {
                    foreach (var probe in attributeProbes)
                    {
                        if (probe.Error is null && !probe.IsDirectory) continue;
                        var probeFileName = Path.GetFileName(probe.Path);
                        string? operation = string.Equals(probeFileName, "pythonw.exe", StringComparison.OrdinalIgnoreCase)
                            ? "script-launch.ok-worker-file"
                            : string.Equals(probeFileName, "main.py", StringComparison.OrdinalIgnoreCase)
                                ? "script-launch.ok-entry-file"
                                : null;
                        if (operation is null) continue;
                        if (probe.Error is null)
                        {
                            FailureLog.Write(operation + "-directory", correlation: windowDiagnostics.Id);
                        }
                        else
                        {
                            FailureLog.Write(operation, probe.Error, windowDiagnostics.Id);
                        }
                    }
                    var message = $"任务「{name}」无法确认 ok-ap 便携版的运行环境，请完整解压并重新绑定 ok-ap.cmd。诊断编号 {windowDiagnostics.Id}。";
                    Log(message);
                    MarkTaskError(message, name);
                    RaiseTaskCompleted(name, index, total, 0, message, abnormal: true);
                    return RunOutcome.Continue;
                }
            }
        }

        var scriptPath = plan.ScriptPath;
        var sourceRoot = plan.OneDragonSourceRoot;
        var fileName = plan.FileName;
        var arguments = plan.Arguments;
        var workingDirectory = plan.WorkingDirectory;
        var workerPath = plan.OkApWorkerPath;
        var launchOkAp = plan.LaunchOkAp;
        var trackOkAp = plan.TrackOkAp;

        uint workerSession = 0;
        if ((launchOkAp || monitorOkWindow) &&
            !NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out workerSession))
        {
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            FailureLog.Write("script-launch.ok-session", error, windowDiagnostics.Id);
            var message = $"任务「{name}」无法确认 OK 脚本的执行会话，已跳过。诊断编号 {windowDiagnostics.Id}。";
            Log(message);
            MarkTaskError(message, name);
            RaiseTaskCompleted(name, index, total, 0, message, abnormal: true);
            return RunOutcome.Continue;
        }

        var logTail = StartExternalLogTail(task, workingDirectory);

        IMonitoredProcess process;
        var processNames = ProcessNamesForTask(task, scriptPath);
        var launchedAt = DateTime.UtcNow.ToFileTimeUtc();
        try
        {
            process = StartScript(fileName, arguments, workingDirectory, requireElevation: launchOkAp);
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-runner.launch-process", ex, level: FailureLog.Level.Warning, localOnly: true);
            StopExternalLogTail(task);
            var detail = sourceRoot is not null && ex is System.ComponentModel.Win32Exception { NativeErrorCode: 2 }
                ? "找不到 uv.exe。请安装 uv，确保它在 PATH 中，然后在一条龙源码目录执行 uv sync。"
                : ex.Message;
            // ShellExecuteEx 成功后也可能取不到进程句柄或 PID。此时既不能猜测名称，也不能确认退出。
            if (ex is InvalidOperationException { InnerException: not System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } })
            {
                Log($"任务「{name}」启动失败：{detail}");
                step.Cleanup.Record(new CleanupResult(false, "启动进程身份确认", windowDiagnostics.Id));
                return RunOutcome.CleanupUnconfirmed;
            }
            var message = $"任务「{name}」启动失败，已跳过：{detail}";
            Log(message);
            MarkTaskError(message, name);
            RaiseTaskCompleted(name, index, total, 0, "启动失败，已跳过", abnormal: true);
            return RunOutcome.Continue;
        }

        TrackProcess(process);
        scope.Begin(process.Pid, launchedAt);
        started();
        if (logTail is not null)
        {
            if (_enableLogErrorScreenshot) { logTail.ScreenshotProcess = process; }
            logTail.AwaitingScreenshotProcess = false;
        }

        Log($"任务「{name}」已启动，PID：{process.Pid}");


        if (processNames.Count > 0)
        {
            Log($"主动停止时将核对这些进程名：{string.Join(", ", processNames)}");
        }

        var stopwatch = Stopwatch.StartNew();
        var confirmed = false;
        if (trackOkAp)
        {
            Log($"任务「{name}」正在等待 ok-ap 便携版启动工作进程。");
            var worker = ScriptLaunchConfirmation.WaitForOkWorker(
                () => stopwatch.Elapsed.TotalSeconds,
                () => _stopRequested || step.Cleanup.Failure is not null,
                () => FindWorker(process.Pid, workerPath, launchedAt, workerSession,
                    windowDiagnostics.Id, windowDiagnostics.Report),
                windowDiagnostics.EndObservation, milliseconds => WaitPoll(milliseconds));
            if (worker is not null)
            {
                TrackProcess(worker);
                if (logTail is not null && _enableLogErrorScreenshot) logTail.ScreenshotProcess = worker;
                UntrackProcess(process);
                process = worker;
                scope.Follow(worker.Pid);
                Log($"任务「{name}」已接续跟踪 ok-ap 工作进程，PID：{worker.Pid}。");
                confirmed = true;
            }
            if (!confirmed && !_stopRequested && step.Cleanup.Failure is null)
            {
                FailureLog.Write("script-launch.ok-worker-timeout", correlation: windowDiagnostics.Id, code: process.Pid,
                    elapsedMs: stopwatch.ElapsedMilliseconds);
                var message = $"任务「{name}」未检测到本次启动的 ok-ap 工作进程，请检查完整解压、管理员权限及本次启动日志。诊断编号 {windowDiagnostics.Id}。";
                Log(message);
                MarkTaskError(message, name);
            }
        }
        else
        {
            // OK 的直接进程可以在更新交接时先退出，主循环仍需等待本轮脚本窗口。
            confirmed = monitorOkWindow || ConfirmLaunchSuccess(task, process, name, stopwatch, monitorSpec, scope, windowDiagnostics, step.Cleanup);
        }

        RunOutcome FinishUnconfirmed()
        {
            // 只结束本地监控。子任务失败不授权额外终止父脚本或清理其他任务。
            Log($"任务「{name}」清理未确认，请检查脚本进程（PID {process.Pid}）是否仍在运行。");
            StopExternalLogTail(task);
            if (!_stopRequested) UntrackProcess(process);
            step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, true);
            return RunOutcome.CleanupUnconfirmed;
        }

        if (step.Cleanup.Failure is not null) return FinishUnconfirmed();
        if (!confirmed)
        {
            // 停止请求把启动确认 / 接力确认打断了 —— 进程很可能还活着（是我们主动放弃等待，
            // 不是它退出了），所以既不解除登记、也不记"启动失败或提前退出"这条异常：
            // 登记信息要留给 RunCore 的统一收尾去清（提权接力起来的新实例也在关键词范围内）。
            if (_stopRequested)
            {
                Log($"任务「{name}」在启动确认阶段被停止请求打断，交给统一收尾清理。");
                step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, false, "已停止");
                return RunOutcome.StopRequested;
            }

            step.Cleanup.Check("启动失败清理", windowDiagnostics.Id,
                () => scope.Stop("启动失败清理", windowDiagnostics.Id, task));
            if (step.Cleanup.Failure is not null) return FinishUnconfirmed();
            UntrackProcess(process);
            StopExternalLogTail(task);
            var failedElapsed = (int)stopwatch.Elapsed.TotalSeconds;
            step.Completion = new(failedElapsed, "启动失败或提前退出", true, "启动失败或提前退出");
            return RunOutcome.Continue;
        }

        if (!monitorOkWindow) InvokeSafely(TaskLaunchSucceeded, name, nameof(TaskLaunchSucceeded));

        if (task.WaitMode == WaitModes.FireAndContinue)
        {
            if (logTail is not null) { logTail.ScreenshotProcess = null; }
            Log($"任务「{name}」已按“启动后不等待”处理，继续后续任务。");
            UntrackProcess(process);
            step.Completion = new(0, "已启动（启动后不等待）", false, "启动后不等待");
            return RunOutcome.Continue;
        }

        if (task.ConfirmEnterDelaySeconds > 0)
        {
            SchedulePressEnter(task.ConfirmEnterDelaySeconds, name, step.Cleanup);
        }

        var lastEmitSecond = -1;

        var progress = new ScriptMonitorPolicy.Progress();
        int? knownWindowPid = null;

        // 这里原本还有一条「疑似过早退出」判据（实际耗时 < 超时上限的 1/6 即记异常），
        // 已移除：阈值随超时配置浮动，正常结束的短脚本很容易被误判成故障。
        RunOutcome FinishLaunchFailure(string failure, bool evidenceComplete)
        {
            MarkTaskError(failure, name);
            if (!evidenceComplete)
                step.Cleanup.Record(new CleanupResult(false, "启动监控复查", windowDiagnostics.Id));
            else if (!_stopRequested)
                step.Cleanup.Check("启动失败清理", windowDiagnostics.Id,
                    () => scope.Stop("启动失败清理", windowDiagnostics.Id, task));
            return step.Cleanup.Failure is null ? FinishWithLog(failure, abnormal: true) : FinishUnconfirmed();
        }

        RunOutcome FinishWithLog(string status, bool abnormal = false)
        {
            if (logTail is not null) { logTail.ScreenshotProcess = null; }
            var elapsedDone = (int)stopwatch.Elapsed.TotalSeconds;
            RaiseElapsed(elapsedDone);
            Log(FileLogger.BuildSessionMarker(name, "END"));
            Log($"任务「{name}」{status}，耗时：{FormatHelper.FormatSeconds(elapsedDone)}。");

            // 最后一次抽水：脚本退出前的最后几行别漏掉
            StopExternalLogTail(task);

            UntrackProcess(process);
            step.Completion = new(elapsedDone, status, abnormal, status);
            return RunOutcome.Continue;
        }

        while (true)
        {
            WaitIfPaused(step.Cleanup);
            if (step.Cleanup.Failure is not null) return FinishUnconfirmed();
            if (_stopRequested)
            {
                Log($"任务「{name}」执行中收到停止请求，正在按统一清理顺序收尾。");
                step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, false, "已停止");
                return RunOutcome.StopRequested;
            }

            var exitCode = PollTrackedProcess(process);
            scope.Observe();
            var now = stopwatch.Elapsed.TotalSeconds;

            var monitorKind = monitorSpec.Kind;

            if (monitorKind is MonitorKinds.Window or MonitorKinds.Process or MonitorKinds.Cmdline)
            {
                bool present;
                string matchedKeyword;
                bool complete;
                if (monitorOkWindow)
                {
                    var window = ProcessHelper.FindOkScriptWindow(scriptPath, launchedAt, workerSession,
                        knownWindowPid, windowDiagnostics.Report);
                    windowDiagnostics.EndObservation();
                    var owner = window.Process;
                    present = owner is not null;
                    complete = window.Complete;
                    matchedKeyword = owner is not null ? $"{window.Title}，PID {owner.Pid}" : string.Empty;
                    if (owner is not null)
                    {
                        knownWindowPid = owner.Pid;
                        if (exitCode.HasValue && owner.Pid != process.Pid)
                        {
                            TrackProcess(owner);
                            UntrackProcess(process);
                            process = owner;
                            scope.Follow(owner.Pid);
                            if (logTail is not null && _enableLogErrorScreenshot) logTail.ScreenshotProcess = owner;
                        }
                        else
                        {
                            owner.Dispose();
                        }
                    }
                }
                else
                {
                    (present, matchedKeyword, complete) = IsMonitorPresent(monitorSpec, windowDiagnostics);
                }
                var label = monitorSpec.Label;
                var observation = progress.Observe(present, complete, exitCode is not null, monitorOkWindow, now, timeoutSeconds);
                if (observation.FirstPresent)
                {
                    Log($"检测到{label}「{matchedKeyword}」，现在开始等待它消失。");

                    // 监控命中 = 目标真的起来了，此刻它的**真实镜像名**是可查的。
                    // 记下来，停止时按它清理和复查，不再依赖窗口标题（见 LearnMonitorImageNames）。
                    if (monitorOkWindow) InvokeSafely(TaskLaunchSucceeded, name, nameof(TaskLaunchSucceeded));
                    else LearnMonitorImageNames(task, windowDiagnostics.Id, scope);
                }
                else if (observation.AbsenceStarted)
                {
                    Log($"{label}暂时消失，开始 {(int)MonitorAbsentGraceSeconds} 秒确认，避免更新/闪退造成误判。");
                }
                else if (observation.AbsenceConfirmed)
                {
                    return FinishWithLog($"{label}已连续消失 {(int)MonitorAbsentGraceSeconds} 秒");
                }
                else
                {
                    if (observation.FirstLauncherExit)
                    {
                        Log($"直接启动进程已结束，仍在等待{label}出现：{string.Join(", ", monitorSpec.Keywords)}。");
                    }
                    if (observation.AppearanceDeadline)
                    {
                        var keywords = string.Join(", ", monitorSpec.Keywords);
                        if (!complete)
                        {
                            var failure = $"未能确认{label}出现，监控查询失败。诊断编号 {windowDiagnostics.Id}。";
                            FailureLog.Write("script-monitor.appearance-unverified", correlation: windowDiagnostics.Id, code: process.Pid);
                            return FinishLaunchFailure(failure, complete);
                        }
                        if (monitorOkWindow)
                        {
                            var failure = $"启动失败：直接进程退出后 {MonitorDetectDeadlineSeconds:0} 秒内未检测到本轮{label}「{keywords}」";
                            return FinishLaunchFailure(failure, complete);
                        }
                        var message = $"直接进程已结束，180 秒内未检测到{label}「{keywords}」，按提醒处理：可能是配置不匹配";
                        Log(message);
                        MarkTaskWarning(message, name);
                        return FinishWithLog(message);
                    }
                }
            }
            else if (exitCode is not null)
            {
                scriptExited = true;
                if (trackOkAp && exitCode != 0)
                {
                    var message = $"ok-ap 工作进程异常退出，退出码：{exitCode}";
                    MarkTaskError(message, name);
                    return FinishWithLog(message, abnormal: true);
                }
                return FinishWithLog($"正常结束，退出码：{exitCode}");
            }

            var elapsed = (int)now;
            if (elapsed != lastEmitSecond)
            {
                lastEmitSecond = elapsed;
                RaiseElapsed(elapsed);
            }

            if (timeoutSeconds > 0 && elapsed >= timeoutSeconds)
            {
                if (logTail is not null) { logTail.ScreenshotProcess = null; }
                RaiseStatus("超时处理中");
                var timeoutMessage =
                    $"任务「{name}」已超时，最大运行时间：{task.TimeoutMinutes} 分钟，" +
                    $"超时处理方式：{TimeoutActions.Label(task.TimeoutAction)}。";
                Log(timeoutMessage);

                var screenshotNames = new List<string>();
                if (_enableTimeoutScreenshot)
                {
                    var before = CaptureTimeoutScreenshot(name, "before_kill");
                    if (before is not null)
                    {
                        screenshotNames.Add(Path.GetFileName(before));
                    }
                }

                var timeoutOutcome = HandleTimeout(task, process, name, step.Cleanup, scope);
                if (task.TimeoutAction != TimeoutActions.SkipAndContinue) { StopExternalLogTail(task); }

                if (_enableTimeoutScreenshot)
                {
                    var after = CaptureTimeoutScreenshot(name, "after_kill");
                    if (after is not null)
                    {
                        screenshotNames.Add(Path.GetFileName(after));
                    }
                }

                if (screenshotNames.Count > 0)
                {
                    timeoutMessage = $"{timeoutMessage} 已保存现场截图：{string.Join(", ", screenshotNames)}";
                }

                MarkTaskError(timeoutMessage, name);
                step.Completion = new(elapsed, $"超时处理：{TimeoutActions.Label(task.TimeoutAction)}", true, "超时处理");
                return timeoutOutcome;
            }

            WaitPoll(250);
        }
    }

    private bool ConfirmLaunchSuccess(
        TaskConfig task,
        IMonitoredProcess process,
        string name,
        Stopwatch stopwatch,
        MonitorSpec monitorSpec,
        TaskProcessScope scope,
        MonitorDiagnostics windowDiagnostics,
        TaskCleanup cleanup)
    {
        return ScriptLaunchConfirmation.ConfirmLaunchSuccess(task, process, name, stopwatch, monitorSpec,
            windowDiagnostics, () => _stopRequested || cleanup.Failure is not null,
            () => WaitIfPaused(cleanup), milliseconds => WaitPoll(milliseconds),
            PollTrackedProcess, force => scope.Observe(force),
            IsMonitorPresent, ProcessNamesForTask, Log, MarkTaskError);
    }

    private RunOutcome HandleTimeout(TaskConfig task, IMonitoredProcess process, string name, TaskCleanup cleanup, TaskProcessScope scope)
    {
        return ScriptTaskTimeout.HandleTimeout(task, name, cleanup, _correlation,
            () => UntrackProcess(process), () => scope.Stop("超时处理", _correlation, task), Log, RaiseStatus);
    }

    // ---------------- 进程清理 ----------------

    // 以下类型只保留 ScriptRunner 的原入口；真实内核统一位于 Scripting/ScriptTaskProcess.cs。
    internal record struct ProcessIdentity
    {
        private ScriptTaskProcess.ProcessIdentity _value;

        public ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName)
            => _value = new ScriptTaskProcess.ProcessIdentity(Pid, Created, SessionId, ImageName);

        public int Pid
        {
            get => _value.Pid;
            init => _value = _value with { Pid = value };
        }

        public long Created
        {
            get => _value.Created;
            init => _value = _value with { Created = value };
        }

        public uint SessionId
        {
            get => _value.SessionId;
            init => _value = _value with { SessionId = value };
        }

        public string ImageName
        {
            get => _value.ImageName;
            init => _value = _value with { ImageName = value };
        }

        public void Deconstruct(out int Pid, out long Created, out uint SessionId, out string ImageName)
        {
            Pid = _value.Pid;
            Created = _value.Created;
            SessionId = _value.SessionId;
            ImageName = _value.ImageName;
        }

        public static implicit operator ScriptTaskProcess.ProcessIdentity(ProcessIdentity value) => value._value;
        public static implicit operator ProcessIdentity(ScriptTaskProcess.ProcessIdentity value) =>
            new(value.Pid, value.Created, value.SessionId, value.ImageName);
    }

    internal sealed class CleanupTargets
    {
        private readonly ScriptTaskProcess.CleanupTargets _targets;

        public IReadOnlyList<ProcessIdentity> Identities { get; }
        public bool Complete => _targets.Complete;
        internal ScriptTaskProcess.CleanupTargets Kernel => _targets;

        public CleanupTargets(IEnumerable<ProcessIdentity> identities, bool complete)
        {
            _targets = new ScriptTaskProcess.CleanupTargets(
                identities.Select(id => (ScriptTaskProcess.ProcessIdentity)id), complete);
            Identities = Array.AsReadOnly(_targets.Identities.Select(id => (ProcessIdentity)id).ToArray());
        }

        internal CleanupTargets(ScriptTaskProcess.CleanupTargets targets)
        {
            _targets = targets;
            Identities = Array.AsReadOnly(_targets.Identities.Select(id => (ProcessIdentity)id).ToArray());
        }
    }

    /// <summary>仅接受一次直接启动。后代必须有已登记的同一父实例，名称和窗口从不建立归属。</summary>
    internal sealed class TaskProcessTracker
    {
        private readonly ScriptTaskProcess.TaskProcessTracker _inner;

        public TaskProcessTracker(IEnumerable<int> before, bool complete, long launchedAt, uint sessionId)
            => _inner = new ScriptTaskProcess.TaskProcessTracker(before, complete, launchedAt, sessionId);

        public bool Register(ProcessIdentity root) => _inner.Register(root);
        public bool Observe(ProcessIdentity child, ProcessIdentity parent) => _inner.Observe(child, parent);
        public bool Owns(int pid) => _inner.Owns(pid);
        public bool Owns(ProcessIdentity id) => _inner.Owns(id);
        public uint SessionId => _inner.SessionId;
        public int Depth(ProcessIdentity id) => _inner.Depth(id);
        public IEnumerable<ProcessIdentity> Owned => _inner.Owned.Select(id => (ProcessIdentity)id);

        public CleanupTargets Snapshot(Func<ProcessIdentity, bool> matches, bool includeRoot, bool complete) =>
            new(_inner.Snapshot(id => matches(id), includeRoot, complete));
    }

    internal static class TaskCleanupService
    {
        public static CleanupResult Stop(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive,
            Action<ProcessIdentity> terminate, string stage, string correlation) =>
            ScriptTaskProcess.TaskCleanupService.Stop(targets.Kernel, id => isAlive(id), id => terminate(id),
                stage, correlation);

        internal static bool VerifyEmpty(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, string correlation) =>
            ScriptTaskProcess.TaskCleanupService.VerifyEmpty(targets.Kernel, id => isAlive(id), correlation);

        internal static bool IsCompleteEmpty(CleanupTargets targets) =>
            ScriptTaskProcess.TaskCleanupService.IsCompleteEmpty(targets.Kernel);
    }

    /// <summary>只在首次取证时按 PID 打开句柄。终止和复查都通过同一个句柄，绝不按 PID 重开。</summary>
    private sealed class PinnedProcesses(string correlation) : IDisposable
    {
        private readonly ScriptTaskProcess.PinnedProcesses _inner = new(correlation);
        public bool Complete => _inner.Complete;
        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt) =>
            _inner.Track(item, observedAt) is { } id ? (ProcessIdentity)id : null;
        public bool? IsAlive(ProcessIdentity id) => _inner.IsAlive(id);
        public void RequestExit(ProcessIdentity id) => _inner.RequestExit(id);
        public void Terminate(ProcessIdentity id) => _inner.Terminate(id);
        public void Dispose() => _inner.Dispose();
    }

    internal interface ITaskProcessScopeAccess : IDisposable
    {
        bool Complete { get; }
        uint? CurrentSession();
        List<ProcessSnapshotEntry> Snapshot(out bool complete);
        ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt);
        bool? IsAlive(ProcessIdentity id);
        void Terminate(ProcessIdentity id);
    }

    private sealed class SystemTaskProcessScopeAccess(PinnedProcesses pins, string correlation) : ITaskProcessScopeAccess
    {
        public bool Complete => pins.Complete;
        public uint? CurrentSession() =>
            NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? session : null;
        public List<ProcessSnapshotEntry> Snapshot(out bool complete) =>
            ProcessHelper.SnapshotProcesses(out complete, correlation);
        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt) => pins.Track(item, observedAt);
        public bool? IsAlive(ProcessIdentity id) => pins.IsAlive(id);
        public void Terminate(ProcessIdentity id) => pins.Terminate(id);
        public void Dispose() => pins.Dispose();
    }

    /// <summary>一次启动的一组证据。接力只切换监控句柄，不能把同名的窗口所有者提升为第二个根。</summary>
    internal sealed class TaskProcessScope(HashSet<int> before, bool baselineComplete, string correlation,
        ITaskProcessScopeAccess? access = null) : IDisposable
    {
        private readonly ITaskProcessScopeAccess _access = access ??
            new SystemTaskProcessScopeAccess(new PinnedProcesses(correlation), correlation);
        private TaskProcessTracker? _tracker;
        private long _nextScan;
        private bool _complete = true;
        private int _scriptPid;
        private List<ProcessSnapshotEntry> _snapshot = new();
        private long _snapshotObservedAt;
        private bool _windowSnapshotRefreshed;
        private readonly HashSet<ProcessIdentity> _windowTargets = new();

        public bool Started { get; private set; }

        public void Begin(int pid, long launchedAt)
        {
            Started = true;
            try { RegisterLaunch(pid, launchedAt); }
            catch (Exception error)
            {
                _complete = false;
                FailureLog.Write("script-cleanup.register-launch", error, correlation, pid);
            }
        }

        private void RegisterLaunch(int pid, long launchedAt)
        {
            var session = _access.CurrentSession();
            if (!baselineComplete || !before.Contains(Environment.ProcessId) || before.Contains(pid) ||
                session is null)
            {
                FailureLog.Write("script-cleanup.baseline-unavailable", correlation: correlation, code: pid, observations: before.Count);
                return;
            }
            _tracker = new TaskProcessTracker(before, baselineComplete, launchedAt, session.Value);
            var root = _access.Track(new ProcessSnapshotEntry(pid, 0, string.Empty), DateTime.UtcNow.ToFileTimeUtc());
            if (root is null || !_tracker.Register(root.Value))
            {
                _complete = false;
                FailureLog.Write("script-cleanup.root-unconfirmed", correlation: correlation, code: pid);
                return;
            }
            _scriptPid = pid;
            Observe(force: true);
        }

        public void Follow(int pid)
        {
            Observe(force: true);
            if (_tracker?.Owns(pid) == true) _scriptPid = pid;
            else _complete = false;
        }

        public void Observe(bool force = false)
        {
            try { Scan(force); }
            catch (Exception error)
            {
                _complete = false;
                FailureLog.Write("script-cleanup.scan", error, correlation, _scriptPid);
            }
        }

        private void Scan(bool force)
        {
            var now = Environment.TickCount64;
            if (_tracker is null || _scriptPid == 0 || (!force && now < _nextScan)) return;
            _nextScan = now + 500;
            var observedAt = DateTime.UtcNow.ToFileTimeUtc();
            var snapshot = _access.Snapshot(out var complete);
            _snapshot = snapshot;
            _snapshotObservedAt = observedAt;
            _complete &= complete && snapshot.Count != 0;
            // 每个已登记实例都持有句柄。中间启动器已退出仍可接续，不能只凭旧 PPID 认领新树。
            var children = snapshot.ToLookup(item => item.ParentPid);
            var parents = new Queue<ProcessIdentity>(_tracker.Owned);
            while (parents.TryDequeue(out var parent))
            {
                foreach (var item in children[parent.Pid])
                {
                    if (_tracker.Owns(item.Pid)) continue;
                    if (before.Contains(item.Pid))
                    {
                        // 旧进程或复用的 PID 出现在新父链上，不能据此下探或确认清空。
                        _complete = false;
                        continue;
                    }
                    var child = _access.Track(item, observedAt);
                    if (child is null || !_tracker.Observe(child.Value, parent))
                    {
                        _complete = false;
                        continue;
                    }
                    parents.Enqueue(child.Value);
                }
            }
        }

        public IEnumerable<ProcessIdentity> Descendants => _tracker is { } tracker
            ? tracker.Owned.Where(id => tracker.Depth(id) > 0) : Enumerable.Empty<ProcessIdentity>();

        public void RecordWindowTargets(IEnumerable<int> pids, bool complete)
        {
            var candidates = pids.ToArray();
            _complete &= complete;
            var tracker = _tracker;
            if (tracker is null)
            {
                _complete = false;
                return;
            }
            bool Excluded(int pid) => pid == Environment.ProcessId || before.Contains(pid) || tracker.Owns(pid);
            if (!_windowSnapshotRefreshed && NeedsForcedWindowRefresh(candidates, _snapshot, Excluded))
            {
                _windowSnapshotRefreshed = true;
                Observe(force: true);
            }
            var observedAt = _snapshotObservedAt;
            foreach (var pid in candidates)
            {
                var (identity, incomplete) = ResolveWindowTargetEvidence(pid, _snapshot, Excluded, _access.Track,
                    tracker.SessionId, observedAt);
                if (incomplete)
                {
                    _complete = false;
                    FailureLog.Write("script-cleanup.window-target-unconfirmed", correlation: correlation, code: pid);
                    continue;
                }
                if (!identity.HasValue) continue;
                _windowTargets.Add(identity.Value);
            }
        }

        // 配置名和窗口仅用于发现缺口。启动器可能已经退出，而窗口通过第三方启动器接力。
        // 未证明归属的新命中不能进入终止列表，也不能只凭启动器退出就宣告清理成功。
        private bool AccountedFor(TaskConfig? task, TaskProcessTracker tracker, HashSet<string>? games)
        {
            if (task is null) return true;
            bool Known(int pid) => before.Contains(pid) || tracker.Owns(pid);
            bool? MatchesTaskSession(ProcessSnapshotEntry item)
            {
                if (IsSharedHostProcess(item.Name)) return false;
                var identity = _access.Track(item, _snapshotObservedAt);
                if (identity is null) return null;
                return IsSameTaskSessionCandidate(identity.Value, tracker.SessionId);
            }
            if (games is not null)
            {
                foreach (var item in _snapshot)
                {
                    if (Known(item.Pid) || !games.Contains(ProcessHelper.BareImageName(item.Name))) continue;
                    if (MatchesTaskSession(item) is not false) return false;
                }
            }
            else
            {
                var names = ExactCleanupImageNames(
                    BuildCleanupPlan(task, task.ScriptPath).SelectMany(plan => plan.Names));
                foreach (var item in _snapshot)
                {
                    if (Known(item.Pid)) continue;
                    if (!MatchesCleanupImageName(item.Name, names)) continue;
                    if (MatchesTaskSession(item) is not false) return false;
                }
            }
            if (!AreTaskEvidenceTargetsAccounted(_windowTargets, id => tracker.Owns(id),
                    _access.IsAlive))
                return false;
            foreach (var keyword in KeywordHelper.Normalize(task.WindowKeywords))
            {
                var owners = FindCleanupWindowPids(keyword, out var complete, correlation);
                if (!complete) return false;
                foreach (var pid in owners)
                {
                    if (Known(pid)) continue;
                    var item = _snapshot.FirstOrDefault(entry => entry.Pid == pid);
                    if (item is null || MatchesTaskSession(item) is not false) return false;
                }
            }
            return true;
        }

        public CleanupResult Stop(string stage, string id, TaskConfig? task = null, HashSet<string>? games = null)
        {
            Observe(force: true);
            var tracker = _tracker;
            if (tracker is null || _scriptPid == 0) return new CleanupResult(false, stage, id);
            bool Matches(ProcessIdentity item)
            {
                if (IsSharedHostProcess(item.ImageName)) return false;
                // 超时、启动失败和中断的子任务原本清整棵树。现在逐个核对已证明归属的实例。
                if (games is null) return true;
                if (item.Pid == _scriptPid) return false;
                var bare = ProcessHelper.BareImageName(item.ImageName);
                if (games.Count != 0) return games.Contains(bare);
                // 未配置游戏名时，保留原有的两层限制和公共程序排除规则。
                return tracker.Depth(item) <= 2 && !CandidateProcessBlocklist.Contains(item.ImageName) &&
                    !CandidateProcessBlocklist.Contains(bare);
            }
            var targets = tracker.Snapshot(Matches, includeRoot: games is null,
                complete: _complete && _access.Complete && AccountedFor(task, tracker, games));
            var result = games is not null && TaskCleanupService.IsCompleteEmpty(targets)
                ? new CleanupResult(true, stage, id)
                : TaskCleanupService.Stop(targets, _access.IsAlive, _access.Terminate, stage, id);
            // 收尾期间若又出现后代，不能给旧快照追加终止权限，也不能放行下一项。
            Observe(force: true);
            var after = tracker.Snapshot(Matches, includeRoot: games is null,
                complete: _complete && _access.Complete && AccountedFor(task, tracker, games));
            if (!result.Confirmed || !after.Complete || !targets.Identities.SequenceEqual(after.Identities))
            {
                FailureLog.Write("script-cleanup.task-incomplete", correlation: id, code: _scriptPid, observations: targets.Identities.Count);
                return new CleanupResult(false, stage, id);
            }
            return result;
        }

        public void Dispose() => _access.Dispose();
    }

    private CleanupResult CloseGamesAfterScriptExit(TaskConfig task, TaskProcessScope scope, string correlation)
    {
        return ScriptTaskExitCleanup.CloseGamesAfterScriptExit(task, correlation,
            (stage, games) => scope.Stop(stage, correlation, task, games), Log);
    }

    // 下列范围仅用于用户主动停止。配置、整轮学习和后代登记均不得流入自动收尾。
    private void LearnScriptDescendants(TaskProcessScope scope)
    {
        lock (_sync)
        {
            foreach (var child in scope.Descendants) _scriptDescendants.Add(child);
        }
    }

    private CleanupTargets CaptureStopTargets(List<TaskConfig> tasks, List<IMonitoredProcess> directProcesses,
        PinnedProcesses pins, bool directOnly = false)
    {
        var observedAt = DateTime.UtcNow.ToFileTimeUtc();
        var snapshot = ProcessHelper.SnapshotProcesses(out var complete, _correlation);
        complete &= snapshot.Count != 0;
        complete &= NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var executionSession);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var descendants = new HashSet<ProcessIdentity>();
        if (!directOnly)
        {
            lock (_sync)
            {
                names.UnionWith(ExactCleanupImageNames(_learnedImageNames));
                descendants.UnionWith(_scriptDescendants);
            }
        }
        var requested = new HashSet<int>();
        var directPids = new HashSet<int>();
        foreach (var process in directProcesses)
        {
            if (PollTrackedProcess(process) is not null) continue;
            requested.Add(process.Pid);
            directPids.Add(process.Pid);
        }
        foreach (var task in tasks)
        {
            if (!task.IsScriptTask) continue;
            var scriptPath = string.IsNullOrWhiteSpace(task.ScriptPath) ? null
                : Path.GetFullPath(Environment.ExpandEnvironmentVariables(task.ScriptPath.Trim()));
            names.UnionWith(ExactCleanupImageNames(
                BuildCleanupPlan(task, scriptPath).SelectMany(plan => plan.Names)));
            foreach (var keyword in KeywordHelper.Normalize(task.WindowKeywords))
            {
                requested.UnionWith(FindCleanupWindowPids(keyword, out var windowsComplete, _correlation));
                complete &= windowsComplete;
            }
        }
        var hits = new Dictionary<int, ProcessIdentity>();
        var known = descendants.Select(item => item.Pid).ToHashSet();
        foreach (var item in snapshot)
        {
            if (item.Pid == Environment.ProcessId) continue;
            var requestedHit = requested.Remove(item.Pid);
            var direct = directPids.Contains(item.Pid);
            var configured = requestedHit || direct || MatchesCleanupImageName(item.Name, names);
            if (!configured && !known.Contains(item.Pid)) continue;
            if (IsSharedHostProcess(item.Name)) continue;
            var identity = pins.Track(item, observedAt);
            if (identity is null) continue;
            if (!IsManualStopTarget(identity.Value, executionSession, direct)) continue;
            // 历史后代只有完全相同的实例才可再次入选。关键词/窗口按用户本次主动停止的配置独立取证。
            if (configured || descendants.Contains(identity.Value)) hits.TryAdd(item.Pid, identity.Value);
        }
        complete &= requested.Count == 0;

        // 保留手停的后代范围，逐边确认创建顺序与会话，拒绝在结束时再按裸 PID 扩大进程树。
        var children = snapshot.ToLookup(item => item.ParentPid);
        var parents = new Queue<ProcessIdentity>(hits.Values);
        while (parents.TryDequeue(out var parent))
        {
            foreach (var item in children[parent.Pid])
            {
                if (item.Pid == Environment.ProcessId || hits.ContainsKey(item.Pid) || IsSharedHostProcess(item.Name)) continue;
                var id = pins.Track(item, observedAt);
                if (id is null || IsSharedHostProcess(id.Value.ImageName)) continue;
                if (id.Value.Created < parent.Created || !IsSameTaskSessionCandidate(id.Value, parent.SessionId)) continue;
                hits.Add(item.Pid, id.Value);
                parents.Enqueue(id.Value);
            }
        }
        return new CleanupTargets(hits.Values.OrderByDescending(item => item.Created), complete && pins.Complete);
    }

    private CleanupResult CleanupProcessesForTasks(List<TaskConfig> tasks, List<IMonitoredProcess> directProcesses,
        string scopeLabel)
    {
        if (!_stopRequested) return new CleanupResult(false, scopeLabel, _correlation);
        using var pins = new PinnedProcesses(_correlation);
        var targets = CaptureStopTargets(tasks, directProcesses, pins);
        void StopManually(ProcessIdentity id)
        {
            try { pins.Terminate(id); }
            catch (System.ComponentModel.Win32Exception error)
            {
                FailureLog.Write("script-cleanup.manual-stop", error, _correlation, id.Pid);
                if (pins.IsAlive(id) is true) ProcessHelper.CloseMainWindowsByPid(id.Pid, _correlation);
            }
        }
        var result = TaskCleanupService.Stop(targets, pins.IsAlive, StopManually, scopeLabel, _correlation);
        var complete = result.Confirmed || TaskCleanupService.IsCompleteEmpty(targets);
        complete &= _earlyStopComplete;
        complete = ScriptManualStopVerification.VerifyDirectExit(directProcesses, complete, PollTrackedProcess,
            pid => FailureLog.Write("script-cleanup.direct-exit-unconfirmed", correlation: _correlation, code: pid));
        // 除原命中集合外再看是否重启。第二次查询只用于查漏，不能用空窗口列表覆盖第一次失败。
        using var finalPins = new PinnedProcesses(_correlation);
        var remaining = CaptureStopTargets(tasks, directProcesses, finalPins);
        return ReportCleanupResult(scopeLabel, complete, remaining);
    }

    private CleanupResult ReportCleanupResult(string scopeLabel, bool complete, CleanupTargets remaining)
    {
        return ScriptManualStopVerification.ReportCleanupResult(scopeLabel, complete, remaining.Complete,
            remaining.Identities.Count, () => string.Join("、", remaining.Identities.Select(id => $"{id.ImageName}（PID {id.Pid}）")),
            _correlation, Log);
    }

    private static readonly HashSet<string> SharedHostProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost.exe", "msedgewebview2.exe", "werfault.exe", "runtimebroker.exe",
        "dllhost.exe", "taskhostw.exe", "sihost.exe", "ctfmon.exe",
        "textinputhost.exe", "applicationframehost.exe", "searchapp.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe",
        "backgroundtaskhost.exe", "wmiprvse.exe", "dwm.exe",
    };

    internal static bool IsSharedHostProcess(string? imageName)
    {
        var bare = ProcessHelper.BareImageName(imageName);
        return bare.Length != 0 &&
            SharedHostProcesses.Any(host => string.Equals(ProcessHelper.BareImageName(host), bare, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsSameTaskSessionCandidate(ProcessIdentity identity, uint sessionId) =>
        !IsSharedHostProcess(identity.ImageName) && identity.SessionId == sessionId;

    internal static bool IsManualStopTarget(ProcessIdentity identity, uint executionSession, bool explicitDirect) =>
        !IsSharedHostProcess(identity.ImageName) &&
        (explicitDirect || identity.SessionId == executionSession);

    internal static bool AreTaskEvidenceTargetsAccounted(IEnumerable<ProcessIdentity> evidence,
        Func<ProcessIdentity, bool> accounted, Func<ProcessIdentity, bool?> isAlive)
    {
        foreach (var id in evidence)
        {
            if (accounted(id)) continue;
            if (isAlive(id) is not false) return false;
        }
        return true;
    }

    internal static bool NeedsForcedWindowRefresh(IEnumerable<int> pids,
        IReadOnlyCollection<ProcessSnapshotEntry> snapshot, Func<int, bool> excluded)
    {
        var present = new HashSet<int>();
        foreach (var item in snapshot) present.Add(item.Pid);
        foreach (var pid in pids)
        {
            if (pid <= 0 || pid == Environment.ProcessId || excluded(pid)) continue;
            if (!present.Contains(pid)) return true;
        }
        return false;
    }

    internal static (ProcessIdentity? Target, bool Incomplete) ResolveWindowTargetEvidence(int pid,
        IReadOnlyList<ProcessSnapshotEntry> snapshot, Func<int, bool> excluded,
        Func<ProcessSnapshotEntry, long, ProcessIdentity?> identify, uint sessionId, long observedAt)
    {
        if (pid <= 0 || excluded(pid)) return (null, false);
        var item = snapshot.FirstOrDefault(entry => entry.Pid == pid);
        if (item is null) return (null, true);
        if (IsSharedHostProcess(item.Name)) return (null, false);
        var identity = identify(item, observedAt);
        if (identity is null) return (null, true);
        if (!IsSameTaskSessionCandidate(identity.Value, sessionId)) return (null, false);
        return (identity.Value, false);
    }

    internal static string NormalizeCleanupImageName(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        try { return ProcessHelper.BareImageName(Path.GetFileName(text)); }
        catch (ArgumentException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-runner.normalize-cleanup-image-name.4b8808f9", handledRoute: true);
            return string.Empty;
        }
    }

    internal static HashSet<string> ExactCleanupImageNames(IEnumerable<string> names)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            var name = NormalizeCleanupImageName(raw);
            if (name.Length != 0) result.Add(name);
        }
        return result;
    }

    internal static bool MatchesCleanupImageName(string? imageName, IReadOnlySet<string> exactNames)
    {
        var bare = ProcessHelper.BareImageName(imageName);
        return bare.Length != 0 && exactNames.Contains(bare);
    }

    /// <summary>
    /// 记下"本轮监控命中的那个窗口属于哪个进程"。
    ///
    /// 为什么必须学：任务配置里写的往往是中文窗口标题（「原神」「星穹铁道」），
    /// 而游戏真实镜像名是英文（<c>YuanShen</c> / <c>StarRail</c>）——
    /// 只用配置里的关键词，会同时踩两个坑：
    ///   ① 杀不掉：<c>taskkill /IM "原神"</c> 打不中英文镜像名；
    ///   ② 复查不出：按中文名字查进程永远是"不在"，明明还在跑也会报"已结束"。
    /// 监控命中的那一刻真实镜像名是可查的，记下来就能绕开窗口标题这条脆弱链路。
    ///
    /// <para>【为什么条件从"监控类型是窗口"改成"有窗口关键词"】原先只在
    /// <c>monitor.kind == window</c> 时学，而 MaaEnd 这类预设的监控类型是 <c>process</c>
    /// （关键词写的是工具名 <c>MaaEnd</c>）—— 于是这条"绕开配置写错"的路一直没启用。
    /// 现在只要任务配了窗口关键词就学，与监控类型无关：学到的名字只进
    /// <c>_learnedImageNames</c>，不改变 <c>BuildMonitorSpec</c> 的任何判定。</para>
    /// </summary>
    private void LearnMonitorImageNames(TaskConfig task, string monitorId, TaskProcessScope scope)
    {
        var keywords = KeywordHelper.Normalize(task.WindowKeywords);
        if (keywords.Count == 0)
        {
            // 没有窗口关键词就没有反查的入口（靠窗口标题找 PID 必须先有标题片段）
            return;
        }

        foreach (var keyword in keywords)
        {
            var pids = ProcessHelper.WindowPidsByKeyword(keyword, out var complete, monitorId);
            scope.RecordWindowTargets(pids, complete);
            foreach (var pid in pids)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    var imageName = process.ProcessName;
                    if (imageName.Length == 0)
                    {
                        continue;
                    }

                    lock (_sync)
                    {
                        if (!_learnedImageNames.Add(imageName))
                        {
                            continue;
                        }
                    }

                    Log($"已记下监控命中的真实进程名：{imageName}（PID {pid}）—— 停止时按它清理与复查，不再依赖窗口标题。");
                }
                catch (Exception error)
                {
                    FailureLog.Write("script-monitor.learn-image", error, monitorId, pid, FailureLog.Level.Warning);
                }
            }
        }
    }

    private static List<int> FindCleanupWindowPids(string keyword, out bool complete, string correlation)
    {
        var pids = ProcessHelper.WindowPidsByKeyword(keyword, out complete, correlation);
        if (pids.Count != 0) return pids;
        var stripped = ProcessHelper.TitleMatchKey(keyword);
        if (stripped.Length == 0 || string.Equals(stripped, keyword.Trim(), StringComparison.OrdinalIgnoreCase)) return pids;
        pids = ProcessHelper.WindowPidsByKeyword(stripped, out var fallbackComplete, correlation);
        complete &= fallbackComplete;
        return pids;
    }

    /// <summary>
    /// 主动停止时的整轮匹配范围，自动收尾仅用它检查是否存在归属不明的命中：
    /// 1. 启动进程（脚本 exe + launcher_process）
    /// 2. 目标进程（wait_process_name + main_process + process_keywords）
    /// 3. 游戏/扩展进程（game_process + window_keywords 中的 .exe）
    ///
    /// 清理与复查**共用这一份计划** —— 只清不查会漏，只查不清会误报，
    /// 两边用的名字必须来自同一个函数（2026-09-27 假 ✓ 事故的教训）。
    /// </summary>
    /// <summary>清理计划里「游戏/扩展进程」这一层的阶段名（清理、复查、告警三处共用一份）。</summary>
    private const string GameCleanupStage = "游戏/扩展进程";

    internal static List<(string Stage, List<string> Names)> BuildCleanupPlan(TaskConfig task, string? scriptPath)
    {
        var plan = new List<(string, List<string>)>();
        if (!task.IsScriptTask) return plan;

        var launcherNames = new List<string>();
        var mainNames = new List<string>();
        var gameNames = new List<string>();

        if (scriptPath is not null &&
            Path.GetExtension(scriptPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique(launcherNames, Path.GetFileName(scriptPath));
        }

        // 三栏都按分号展开：一个游戏往往要连同平台进程 / Unity 崩溃处理器一起收尾，
        // 只写一个名字会留下"游戏关了、崩溃处理器还占着文件"的尾巴。
        // 单值配置展开后仍是原来那个名字，行为不变。
        foreach (var item in KeywordHelper.Normalize(task.LauncherProcess))
        {
            AddUnique(launcherNames, item);
        }

        AddUnique(mainNames, task.WaitProcessName);
        foreach (var item in KeywordHelper.Normalize(task.MainProcess))
        {
            AddUnique(mainNames, item);
        }

        foreach (var item in KeywordHelper.Normalize(task.ProcessKeywords))
        {
            AddUnique(mainNames, item);
        }

        foreach (var item in KeywordHelper.Normalize(task.GameProcess))
        {
            AddUnique(gameNames, item);
        }
        foreach (var item in KeywordHelper.Normalize(task.WindowKeywords))
        {
            if (item.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                AddUnique(gameNames, item);
            }
        }

        if (launcherNames.Count > 0)
        {
            plan.Add(("启动脚本进程", launcherNames));
        }

        if (mainNames.Count > 0)
        {
            plan.Add(("目标进程", mainNames));
        }

        if (gameNames.Count > 0)
        {
            plan.Add((GameCleanupStage, gameNames));
        }

        return plan;
    }

    private static List<string> ProcessNamesForTask(TaskConfig task, string? scriptPath)
    {
        var names = new List<string>();
        foreach (var (_, items) in BuildCleanupPlan(task, scriptPath))
        {
            foreach (var item in items)
            {
                foreach (var candidate in ProcessHelper.ProcessNameCandidates(item))
                {
                    AddUnique(names, candidate);
                }
            }
        }

        return names;
    }

    // ---------------- 监控目标 ----------------

    public static MonitorSpec BuildMonitorSpec(TaskConfig task) => ScriptMonitorPolicy.BuildMonitorSpec(task);

    internal static bool ConfirmedMonitorAbsence(ref double? since, bool present, bool complete, double now) =>
        ScriptMonitorPolicy.ConfirmedMonitorAbsence(ref since, present, complete, now);

    private static (bool Present, string Keyword, bool Complete) IsMonitorPresent(MonitorSpec spec, MonitorDiagnostics diagnostics)
        => ScriptMonitorProbe.IsMonitorPresent(spec, diagnostics);

    // ---------------- 辅助 ----------------

    /// <summary>
    /// 轮询用的等待：<b>等满 <paramref name="milliseconds"/>，或收到停止信号时立刻返回</b>。
    ///
    /// 为什么不用 <c>Thread.Sleep</c>：轮询周期是 200～350ms，点「停止」后最坏要等满
    /// 一整个周期才走到循环顶部的 <c>_stopRequested</c> 检查。而停止路径上每一拍都很贵 ——
    /// 进程还在跑、进度还在涨，用户看到的就是"点了停止没反应"。
    /// 用事件等待后，停止信号一到所有轮询线程同拍醒来，CPU 开销与 Sleep 完全相同。
    /// </summary>
    private void WaitPoll(int milliseconds, TaskCleanup? cleanup = null)
    {
        // 已经停了就别等 —— 那样只会把"停止"的响应拖后一整拍
        if (_stopRequested)
        {
            return;
        }

        if (cleanup is null)
        {
            _stopSignal.Wait(milliseconds);
            return;
        }

        // 长等待也可能带子任务。复查失败只打断当前等待，不设置用户停止标志。
        var deadline = Environment.TickCount64 + milliseconds;
        while (cleanup.Failure is null)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0 || _stopSignal.Wait((int)Math.Min(remaining, 250))) return;
        }
    }

    private void WaitIfPaused(TaskCleanup? cleanup = null)
    {
        while (_pauseRequested && !_stopRequested && cleanup?.Failure is null)
        {
            WaitPoll(250);
        }
    }

    /// <summary>Wait for capacity before beginning a task, without making a stop request wait for a slot.</summary>
    private bool WaitForTaskThreadSlot()
    {
        while (!_stopRequested)
        {
            if (s_taskThreadSlots.Wait(250))
            {
                // Wait 成功后可能立刻收到停止请求；此时归还已取得的槽位。
                if (_stopRequested)
                {
                    s_taskThreadSlots.Release();
                    return false;
                }

                return true;
            }

            WaitIfPaused();
        }

        return false;
    }

    private void TrackProcess(IMonitoredProcess process)
    {
        lock (_sync) _currentProcesses.Add(process);
    }

    private void UntrackProcess(IMonitoredProcess process)
    {
        lock (_sync)
        {
            if (!_currentProcesses.Remove(process))
            {
                return;
            }

            EnqueueProcessForDisposeLocked(process);
        }

        DrainProcessDisposalQueue();
    }

    /// <summary>在登记锁内读取进程状态，避免停止线程同时终止或释放同一进程句柄。</summary>
    private int? PollTrackedProcess(IMonitoredProcess process)
    {
        lock (_sync)
        {
            // 清理线程可能还拿着摘除前的快照；已摘除的进程不再触碰其句柄。
            return _currentProcesses.Contains(process) ? process.Poll() : null;
        }
    }

    private void EnqueueProcessForDisposeLocked(IMonitoredProcess process)
    {
        if (process is IDisposable)
        {
            _processDisposalQueue.Enqueue(process);
        }
    }

    /// <summary>锁外释放已摘除的句柄；绝不在这里终止或 Kill 进程。</summary>
    private void DrainProcessDisposalQueue()
    {
        while (true)
        {
            IMonitoredProcess? process;
            lock (_sync)
            {
                process = _processDisposalQueue.Count > 0 ? _processDisposalQueue.Dequeue() : null;
            }

            if (process is null)
            {
                return;
            }

            try
            {
                ((IDisposable)process).Dispose();
            }
            catch (Exception ex)
            {
                FailureLog.Write("script-runner.dispose-process-handle", ex,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                Log($"释放脚本进程 PID：{process.Pid} 的句柄失败：{ex.Message}");
            }
        }
    }

    /// <summary>运行结束且所有任务 worker 退出后，释放尚未由任务路径摘除的句柄。</summary>
    private void QueueAllTrackedProcessesForDisposeIfFinished(bool markRunFinished = false)
    {
        lock (_sync)
        {
            if (markRunFinished)
            {
                _runFinished = true;
            }

            if (!_runFinished || Volatile.Read(ref _liveTaskWorkers) != 0)
            {
                return;
            }

            foreach (var process in _currentProcesses)
            {
                EnqueueProcessForDisposeLocked(process);
            }

            _currentProcesses.Clear();
        }

        DrainProcessDisposalQueue();
    }

    /// <summary>
    /// 仅用户主动停止时按整轮配置收尾。
    /// 单任务清理未确认本身不授权扩展到其他任务。
    /// </summary>
    private CleanupResult CleanupForStop()
    {
        if (!_stopRequested) return new CleanupResult(false, "停止执行", _correlation);
        List<IMonitoredProcess> processes;
        List<TaskConfig> tasks;
        lock (_sync)
        {
            _stopCleanupStarted = true;
            processes = new List<IMonitoredProcess>(_currentProcesses);
            // 范围取全部任务配置：停止只有一个档位，界面上没有"更彻底的那个"可点第二次，
            // 所以这里必须一次清到位（含「启动后不等待」那类已脱离本轮的进程）。
            tasks = new List<TaskConfig>(_tasks);
        }

        if (processes.Count == 0 && tasks.Count == 0)
        {
            return new CleanupResult(false, "停止执行", _correlation);
        }

        Log($"停止执行：统一收尾 —— 复查 {tasks.Count} 个任务配置、{processes.Count} 个登记进程。");
        return CleanupProcessesForTasks(tasks, processes, "停止执行");
    }

    private void SchedulePressEnter(int delaySeconds, string taskName, TaskCleanup cleanup)
    {
        _ = SchedulePressEnterAsync(delaySeconds, taskName, cleanup);
    }

    private async Task SchedulePressEnterAsync(int delaySeconds, string taskName, TaskCleanup cleanup)
    {
        try
        {
            var remainingMilliseconds = (long)Math.Max(0, delaySeconds) * 1000;
            while (remainingMilliseconds > 0)
            {
                var waitMilliseconds = (int)Math.Min(remainingMilliseconds, int.MaxValue);
                await Task.Delay(waitMilliseconds, _stopCancellation.Token).ConfigureAwait(false);
                remainingMilliseconds -= waitMilliseconds;
            }

            if (_stopRequested || cleanup.Failure is not null || _stopCancellation.IsCancellationRequested)
            {
                return;
            }

            try
            {
                ProcessHelper.PressEnter();
                Log($"任务「{taskName}」已按配置发送一次 Enter 确认键。");
            }
            catch (Exception ex)
            {
                FailureLog.Write("script-runner.send-enter", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                Log($"任务「{taskName}」发送 Enter 失败：{ex.Message}");
            }
        }
        catch (OperationCanceledException) when (_stopCancellation.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-runner.schedule-press-ente.1aaf6e87", handledRoute: true);
            // 延迟 Enter 到期前队列已停止。
        }
    }

    private string? CaptureTimeoutScreenshot(string taskName, string stage) => CaptureTaskScreenshot(taskName, stage);

    private string? CaptureTaskScreenshot(string taskName, string stage, string? instance = null)
    {
        var diagnosticId = instance ?? Guid.NewGuid().ToString("N")[..12];
        var label = instance is null ? "超时" : "日志报错";
        string? path;
        try
        {
            var directory = Path.Combine(_logger.LogDir, "screenshots");
            var safeName = Regex.Replace(taskName, @"[^0-9A-Za-z_\-一-鿿]+", "_").Trim('_');
            if (safeName.Length == 0) safeName = "task";
            var safeStage = Regex.Replace(stage, @"[^0-9A-Za-z_\-]+", "_").Trim('_');
            var fileName = instance is null
                ? $"{_logger.SessionLabel}_{DateTime.Now:HHmmss}_{safeName}_timeout_{safeStage}.png"
                : $"{_logger.SessionLabel}_{DateTime.Now:HHmmssfff}_{safeName}_{instance}_{safeStage}.png";
            path = ScreenshotService.CaptureFullScreen(directory, fileName, diagnosticId);
        }
        catch (Exception ex)
        {
            FailureLog.Write("task-screenshot.prepare", ex, diagnosticId);
            path = null;
        }

        if (path is null)
        {
            Log($"{label}截图失败（{stage}），诊断编号 {diagnosticId}。");
            return null;
        }

        Log($"{label}现场截图已保存：{path}");
        InvokeSafely(TaskScreenshotSaved, path, nameof(TaskScreenshotSaved));
        return path;
    }

    private void MarkTaskError(string message, string taskName = "")
    {
        RecordTaskIssue(message, taskName, severity: "error", notifyError: true);
    }

    private void MarkTaskWarning(string message, string taskName = "")
    {
        RecordTaskIssue(message, taskName, severity: "warning", notifyError: false);
    }

    private void RecordTaskIssue(string message, string taskName, string severity, bool notifyError)
    {
        if (severity == "error")
        {
            HadTaskError = true;
            TaskErrorCount++;
        }

        _abnormalEvents.Add(new AbnormalEvent
        {
            Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            TaskName = taskName.Length > 0 ? taskName : GuessTaskNameFromMessage(message),
            Message = message,
            Severity = severity,
            LogFile = Path.GetFileName(_logger.LogPath),
            LogSession = _logger.SessionLabel,
        });

        if (notifyError)
        {
            InvokeSafely(TaskError, message, nameof(TaskError));
        }
    }

    private static string GuessTaskNameFromMessage(string message)
    {
        const string marker = "任务「";
        var index = message.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return string.Empty;
        }

        var rest = message.Substring(index + marker.Length);
        var end = rest.IndexOf('」');
        return end < 0 ? string.Empty : rest.Substring(0, end);
    }

    private void SaveAbnormalReport()
    {
        try
        {
            var directory = Path.GetDirectoryName(AbnormalReportPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (_abnormalEvents.Count == 0)
            {
                if (File.Exists(AbnormalReportPath))
                {
                    File.Delete(AbnormalReportPath);
                }

                return;
            }

            var errorCount = 0;
            var warningCount = 0;
            foreach (var item in _abnormalEvents)
            {
                if (item.Severity == "warning")
                {
                    warningCount++;
                }
                else
                {
                    errorCount++;
                }
            }

            var report = new AbnormalReport
            {
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                LogFile = Path.GetFileName(_logger.LogPath),
                LogSession = _logger.SessionLabel,
                Summary = $"上次运行发现 {errorCount} 个异常项，{warningCount} 个提醒项。",
                Events = new List<AbnormalEvent>(_abnormalEvents),
            };

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };

            File.WriteAllText(AbnormalReportPath, JsonSerializer.Serialize(report, options), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-runner.save-abnormal-report", ex);
            Log($"保存异常报告失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 保存本次运行的耗时统计。
    ///
    /// 统计只是"锦上添花"：写失败（多账户共用副本时目录权限不够、文件名撞车都可能）
    /// 绝不该把整轮任务判成异常 —— 所以这里吞掉异常，只留一条日志。
    /// </summary>
    private void SaveStatsQuietly(string label)
    {
        try
        {
            var paths = _stats.SaveSession(_correlation);
            if (paths.Count > 0)
            {
                Log($"{label}耗时统计已保存：{paths[0]}");
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-runner.save-stats", ex, _correlation);
            Log($"{label}耗时统计保存失败（不影响任务结果）：{ex.Message}。诊断编号 {_correlation}。");
        }
    }

    private void Log(string message)
    {
        var line = _logger.Log(message);
        InvokeSafely(Logged, line, nameof(Logged));
    }

    private void RaiseStatus(string status) => InvokeSafely(StatusChanged, status, nameof(StatusChanged));

    private void RaiseProgress(int current, int total) => InvokeSafely(ProgressChanged, (current, total), nameof(ProgressChanged));

    private void RaiseElapsed(int seconds) => InvokeSafely(ElapsedChanged, seconds, nameof(ElapsedChanged));

    private void RaiseTaskStarted(string name, int index, int total) => InvokeSafely(TaskStarted, (name, index, total), nameof(TaskStarted));

    // 注意：本回调会在工作线程上触发，订阅方需自行切回 UI 线程。
    private void RaiseTaskCompleted(string name, int index, int total, int elapsedSeconds, string status, bool abnormal)
    {
        InvokeSafely(TaskCompleted, new TaskCompletedInfo
        {
            Name = name,
            Index = index,
            Total = total,
            ElapsedSeconds = elapsedSeconds,
            Status = status,
            IsAbnormal = abnormal,
            FinishedAt = DateTimeOffset.Now,
        }, nameof(TaskCompleted));
    }

    private void RaiseFinished(EndReason reason)
    {
        StopAllExternalLogTails();
        CompletionReason = reason;
        InvokeSafely(Finished, reason != EndReason.Completed, nameof(Finished));
    }

    /// <summary>隔离订阅者异常，避免后台任务线程因事件回调抛出而退出进程。</summary>
    private void InvokeSafely<T>(EventHandler<T>? handler, T args, string eventName)
    {
        if (handler is null) { return; }

        foreach (EventHandler<T> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(this, args);
            }
            catch (Exception ex)
            {
                FailureLog.Write("script-runner.event-" + eventName.ToLowerInvariant(), ex, _correlation);
                try { _logger.Log($"事件「{eventName}」订阅者异常：{ex.Message}"); }
                catch (Exception logError) { FailureLog.Write("script-runner.event-log", logError, _correlation); }
            }
        }
    }

    private static void AddUnique(List<string> target, string? value) => ProcessHelper.AddUnique(target, value);

    internal enum RunOutcome
    {
        Continue,
        StopRequested,
        StopAll,
        CleanupUnconfirmed,
    }
}
