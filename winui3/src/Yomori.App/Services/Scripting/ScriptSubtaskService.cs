using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using CleanupResult = Yomori.Services.ScriptRunner.CleanupResult;
using TaskCleanup = Yomori.Services.ScriptRunner.TaskCleanup;
using RunOutcome = Yomori.Services.ScriptRunner.RunOutcome;
using TaskProcessScope = Yomori.Services.ScriptRunner.TaskProcessScope;

namespace Yomori.Services.Scripting;

/// <summary>Executes a parent's subtasks using the same sticky cleanup state and individually owned process scopes.</summary>
internal static class ScriptSubtaskService
{
    internal delegate HashSet<int> CaptureBaseline(string? correlation, out bool complete);

    /// <summary>One parent's delayed subtask worker. Owns only its linked cancellation and join, never the parent's processes.</summary>
    internal sealed class SubtaskRun(CancellationToken parentStop) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(parentStop);
        private Task? _worker;

        // The real parent invokes this only after its script has started.
        internal void StartWorker(Func<Stopwatch, CancellationToken, Task> run)
        {
            var clock = Stopwatch.StartNew();
            _worker = Task.Run(() => run(clock, _stop.Token));
        }

        // Join even if cancellation callbacks fail. The shared cleanup state keeps the first failure.
        internal void JoinWorker(TaskConfig task, RunOutcome outcome, TaskCleanup cleanup,
            Func<bool> stopRequested, string correlation, Action<string> Log)
        {
            var worker = _worker;
            if (worker is not null)
            {
                if (outcome != RunOutcome.Continue || cleanup.Failure is not null)
                {
                    try { _stop.Cancel(); }
                    catch (Exception error)
                    {
                        cleanup.Record(new CleanupResult(false, "取消子任务", correlation));
                        FailureLog.Write("script-runner.subtask-cancel-worker", error, correlation);
                    }
                }
                try { worker.GetAwaiter().GetResult(); }
                catch (Exception error)
                {
                    cleanup.Record(new CleanupResult(false, "等待子任务退出", correlation));
                    FailureLog.Write("script-runner.subtask-join-worker", error, correlation);
                }
            }
            else if (task.HasEnabledSubtasks && !stopRequested())
            {
                Log($"[子任务] {task.DisplayName} 未启动，已跳过子任务。");
            }
        }

        public void Dispose() => _stop.Dispose();
    }

    internal static async Task RunSubtasksAsync(TaskConfig task, Stopwatch clock, CancellationToken cancellation,
        TaskCleanup cleanup, Func<bool> isPaused, string runCorrelation, CaptureBaseline CapturePidSnapshot, Action<string> Log)
    {
        var order = 0;
        // OrderBy is stable: equal offsets retain their configuration order.
        foreach (var step in System.Linq.Enumerable.OrderBy(task.Subtasks.FindAll(s => s?.Enabled == true), s => s.DelaySeconds))
        {
            if (cleanup.Failure is not null) return;
            order++;
            var name = $"{task.DisplayName} / {(string.IsNullOrWhiteSpace(step.Name) ? "子任务" : step.Name)}";
            var replayId = step.Kind == SubtaskConfig.GuiClickKind ? Guid.NewGuid().ToString("N")[..12] : null;
            if (replayId is not null) name += $"（回放 {replayId}）";
            var correlation = replayId ?? runCorrelation;
            var stage = "delay";
            IMonitoredProcess? process = null;
            GuiReplayErrorCapture? replayErrors = null;
            var exited = false;
            try
            {
                var remaining = TimeSpan.FromSeconds(step.DelaySeconds) - clock.Elapsed;
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellation).ConfigureAwait(false);
                stage = "pause";
                while (isPaused()) await Task.Delay(100, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (cleanup.Failure is not null) return;
                stage = "start";
                Log($"[子任务] {name} 开始（父任务已运行 {clock.Elapsed.TotalSeconds:F1} 秒）。");
                process = StartSubtask(step, replayId, correlation, cleanup, CapturePidSnapshot, out replayErrors);
                FailureLog.Write(replayId is null ? "script-runner.subtask-started" : "gui-replay.started",
                    correlation: correlation, code: process.Pid, level: FailureLog.Level.Info, observations: order);

                stage = "monitor";
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (process.Poll() is int code)
                    {
                        exited = true;
                        FailureLog.Write(replayId is null ? "script-runner.subtask-exit" : "gui-replay.exited",
                            correlation: correlation, code: code, level: code == 0 ? FailureLog.Level.Info : FailureLog.Level.Error,
                            observations: process.Pid, elapsedMs: timer.ElapsedMilliseconds);
                        Log(code == 0 ? $"[子任务] {name} 已完成。" : $"[子任务] {name} 失败，退出码 {code}。");
                        break;
                    }
                    if (timer.Elapsed >= TimeSpan.FromMinutes(2))
                    {
                        stage = "timeout";
                        throw new TimeoutException("超过 2 分钟。");
                    }
                    await Task.Delay(100, cancellation).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            {
                FailureLog.Write($"script-runner.subtask-{stage}-cancelled", error, correlation, process?.Pid,
                    FailureLog.Level.Info, observations: order, elapsedMs: clock.ElapsedMilliseconds);
                Log($"[子任务] {name} 已取消。");
                return;
            }
            catch (Exception ex)
            {
                if (stage == "start" && ex is InvalidOperationException { InnerException: not System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } })
                    cleanup.Record(new CleanupResult(false, "子任务启动进程身份确认", correlation));
                FailureLog.Write($"script-runner.subtask-{stage}", ex, correlation, process?.Pid,
                    observations: order, elapsedMs: clock.ElapsedMilliseconds);
                Log($"[子任务] {name} 失败：{ex.Message}");
            }
            finally
            {
                if (process is not null)
                {
                    if (!exited) cleanup.Record(StopSubtaskProcess(process, correlation));
                    try { if (replayErrors is not null) await replayErrors.FinishAsync().ConfigureAwait(false); }
                    catch (Exception error) { FailureLog.Write("gui-replay.stderr-finish", error, correlation, process.Pid); }
                    DisposeSubtaskProcess(process, correlation);
                }
            }
        }
    }

    internal static CleanupResult StopSubtaskProcess(IMonitoredProcess process, string correlation)
    {
        var timer = Stopwatch.StartNew();
        try { process.Terminate(correlation); }
        catch (Exception error) { FailureLog.Write("script-runner.subtask-terminate", error, correlation, process.Pid); }
        try
        {
            var code = process.Poll();
            if (code is not null)
            {
                FailureLog.Write("script-runner.subtask-exit-after-stop", correlation: correlation, code: code,
                    level: FailureLog.Level.Info, observations: process.Pid, elapsedMs: timer.ElapsedMilliseconds);
                return new CleanupResult(true, "子任务退出复查", correlation);
            }
            FailureLog.Write("script-runner.subtask-exit-unconfirmed", correlation: correlation, code: process.Pid,
                level: FailureLog.Level.Warning, elapsedMs: timer.ElapsedMilliseconds);
        }
        catch (Exception error) { FailureLog.Write("script-runner.subtask-read-exit-after-stop", error, correlation, process.Pid); }
        return new CleanupResult(false, "子任务退出复查", correlation);
    }

    private static void DisposeSubtaskProcess(IMonitoredProcess process, string correlation)
    {
        try { process.Dispose(); }
        catch (Exception error) { FailureLog.Write("script-runner.subtask-dispose-process", error, correlation, process.Pid); }
    }

    private static void CheckSubtaskFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            throw new InvalidDataException("子任务入口应为文件，当前选择的是目录。");
    }

    // 子任务也必须只终止已登记的实例。原适配器 Terminate 会递归结束整棵树，故这里只复用它的监控句柄。
    private sealed class ScopedSubtask : IMonitoredProcess
    {
        private readonly IMonitoredProcess _process;
        private readonly TaskProcessScope _scope;
        private bool _confirmed = true;

        public ScopedSubtask(IMonitoredProcess process, HashSet<int> before, bool complete, long launchedAt, string correlation)
        {
            _process = process;
            _scope = new TaskProcessScope(before, complete, correlation);
            _scope.Begin(process.Pid, launchedAt);
        }

        public int Pid => _process.Pid;
        public int? Poll()
        {
            _scope.Observe();
            var exit = _process.Poll();
            return _confirmed ? exit : null;
        }

        public bool Wait(int milliseconds) => _process.Wait(milliseconds);
        public void Terminate() => Terminate(null);
        public void Terminate(string? correlation)
        {
            _confirmed = false;
            _confirmed = _scope.Stop("子任务退出复查", correlation ?? Guid.NewGuid().ToString("N")).Confirmed;
        }

        public void Dispose()
        {
            _scope.Dispose();
            _process.Dispose();
        }
    }

    private static IMonitoredProcess StartSubtask(SubtaskConfig step, string? replayId, string correlation,
        TaskCleanup cleanup, CaptureBaseline CapturePidSnapshot, out GuiReplayErrorCapture? replayErrors)
    {
        replayErrors = null;
        if (step.Kind == SubtaskConfig.ScriptKind)
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(step.ScriptPath));
            CheckSubtaskFile(path);
            var (file, args) = CommandLine.BuildTaskCommand(path, !string.IsNullOrWhiteSpace(step.Args), step.Args);
            var before = CapturePidSnapshot(correlation, out var complete);
            var launchedAt = DateTime.UtcNow.ToFileTimeUtc();
            var process = ProcessLauncher.Start(file, args, Path.GetDirectoryName(path)!, requireElevation: false, correlation);
            return new ScopedSubtask(process, before, complete, launchedAt, correlation);
        }
        if (replayId is null || step.Locator is not ("annotated" or "template" or "uia"))
            throw new InvalidOperationException("不支持的子任务类型或定位方式。");

        var tools = Path.Combine(AppPaths.BaseDir, "gui");
        var script = Path.Combine(tools, "GuiReplay.ps1");
        CheckSubtaskFile(script);
        var profile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(step.ProfilePath));
        CheckSubtaskFile(profile);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = tools, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        info.Environment["YOMORI_GUI_REPLAY_ID"] = replayId;
        // ⚠️ 必须带 -ExecutionPolicy Bypass：本机 LocalMachine 策略是 Restricted
        // （Windows 客户端默认值），只有当前账户在 HKCU 里被改成 RemoteSigned 才跑得动。
        // 通道里的目标账户多半没有这条 HKCU 覆盖 → 脚本被策略拒掉、子任务直接「退出码 1」，
        // 而且**一行日志都不会有**（脚本根本没执行）。2026-12-02 现场：
        // 本地 AITNR 能点、通道 zdh 点了两次都是退出码 1，1 秒内结束。
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-File", script, "-Mode", step.Locator, "-InputFile", profile })
            info.ArgumentList.Add(argument);
        var baseline = CapturePidSnapshot(correlation, out var captured);
        var startedAt = DateTime.UtcNow.ToFileTimeUtc();
        var child = Process.Start(info) ?? throw new InvalidOperationException("回放进程启动失败。");
        var owner = new ScopedSubtask(new ManagedProcessAdapter(child), baseline, captured, startedAt, correlation);
        // 回放错误采集初始化失败时，调用方还没拿到 owner，必须在这里交回退出证据。
        void StopSubtaskProcess(IMonitoredProcess started, string id) =>
            cleanup.Record(ScriptSubtaskService.StopSubtaskProcess(started, id));

        try
        {
            replayErrors = new GuiReplayErrorCapture(child, replayId);
            return owner;
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.script-runner.start-subtask.7a268cc1", handledRoute: true);
            StopSubtaskProcess(owner, correlation);
            DisposeSubtaskProcess(owner, correlation);
            throw;
        }
    }
}
