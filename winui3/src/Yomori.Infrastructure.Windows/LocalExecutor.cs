using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed class LocalExecutor(Workspace workspace, WorkspaceAgents? agent, ExecutionLog log,
    Func<Work, CancellationToken, Task<bool>> resume, Func<Work, CancellationToken, Task<string>> admit) : IExecutor
{
    public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly)
    {
        if (work.Before != null)
        {
            var timer = Stopwatch.StartNew();
            log.Record(work, 1, "started");
            var state = "failed";
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(work.Steps[0].WaitSeconds), stop);
                if (!await resume(work, stop)) return new("failed", null, "等待后日期、计划、通道或代理已变化，未启动。");
                stop.ThrowIfCancellationRequested();
                state = "completed";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { state = "stopped"; throw; }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
            { return new("failed", null, "等待后无法核实计划或目标，请重新预检。"); }
            finally { log.Record(work, 1, state, timer.ElapsedMilliseconds); }
            if (work.Steps.Count == 1) return new("completed", 0, null);
        }
        if (work.Admission != null)
        {
            try { work = work with { Generation = await admit(work, stop) }; }
            catch (InvalidOperationException error) { return new("failed", null, error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                FailureLog.Write("workspace.agent-admission", error, work.Batch, localOnly: true);
                return new("failed", null, "等待代理期间无法核对计划或连接目标，未派发。");
            }
            stop.ThrowIfCancellationRequested();
        }
        if (work.Channel.Length != 0)
            return agent == null ? new("failed", null, "代理入口未启用。") : await agent.Require(work.Channel).ExecuteAsync(work, stop, log, scriptOnly);
        Completion? timedOut = null;
        for (int i = work.Before == null ? 0 : 1; i < work.Steps.Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var step = work.Steps[i];
            var clock = Stopwatch.StartNew();
            log.Record(work, i + 1, "started");
            Completion result;
            try
            {
                if (step.File == null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(step.WaitSeconds), stop);
                    result = new("completed", null, null);
                }
                else result = await log.Panel.FollowAsync(work, i + 1, step, () => RunProcessAsync(work.Batch, step.File, step.Args, step.TimeoutMinutes, stop,
                    (process, token) => ChildrenAsync(work, i + 1, step, process, token), step.TimeoutAction, step.WaitMode, step.MonitorPath, step.MonitorKeyword, step.Children, step.CleanupTarget));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = new("stopped", null, null); }
            catch (Exception) { result = new("uncertain", null, "请核实程序退出和子任务清理结果。"); }
            log.Record(work, i + 1, result.State, clock.ElapsedMilliseconds, result.ExitCode);
            if (result.State == "timeout" && step.TimeoutAction != TimeoutActions.StopAll)
            {
                timedOut ??= result;
                continue;
            }
            if (result.State != "completed") return result;
        }
        return timedOut ?? new Completion("completed", 0, null);
    }
    private async Task<Completion?> ChildrenAsync(Work work, int index, Launch step, Process parent, CancellationToken stop)
    {
        var origin = Stopwatch.StartNew();
        // Offsets are relative to the parent. OrderBy preserves the editor order for equal delays.
        foreach (var child in step.Children.OrderBy(c => c.DelaySeconds))
        {
            var remaining = TimeSpan.FromSeconds(child.DelaySeconds) - origin.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                try { await Task.Delay(remaining, stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
            }
            if (stop.IsCancellationRequested || parent.HasExited) return null;
            var timer = Stopwatch.StartNew();
            log.Record(work, index, "started", child: child);
            Completion result;
            try
            {
                result = child.Locator == null ? await RunProcessAsync(work.Batch, child.File, child.Args, 2, stop)
                    : await ReplayAsync(work.Batch, step, child, parent, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = new("stopped", null, null); }
            catch (Exception) { log.Record(work, index, "uncertain", timer.ElapsedMilliseconds, child: child); throw; }
            log.Record(work, index, result.State, timer.ElapsedMilliseconds, result.ExitCode, child);
            if (result.State == "uncertain") throw new InvalidOperationException("无法确认子任务清理结果。");
            if (child.Locator != null && result.State != "completed" && !stop.IsCancellationRequested)
                return new("failed", result.ExitCode, "本机回放未完成，请检查原进程和回放记录。");
        }
        return null;
    }
    private async Task<Completion> ReplayAsync(string batch, Launch step, Child child, Process parent, CancellationToken stop)
    {
        if (step.File == null || child.Locator == null || parent.HasExited || child.Fingerprint == null)
            return new("failed", null, "回放目标已退出或授权无效。");
        using var files = new Workspace.ReplayFiles(workspace, step.File, child.File, child.Locator);
        if (files.Digest != child.Fingerprint || workspace.ApprovedPath(workspace.ProgramKey(step.File)) != step.File || parent.HasExited)
            return new("failed", null, "回放文件或父进程已改变。");
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        using var host = Process.GetCurrentProcess();
        using var replay = new Process { StartInfo = new ProcessStartInfo(shell)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(files.Script)!
        } };
        var replayLog = Path.Combine(workspace.Root, "logs", batch + ".replay.log");
        Workspace.CheckPath(Path.GetDirectoryName(replayLog)!);
        Workspace.CheckPath(replayLog);
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", files.Script, "-Mode", child.Locator,
            "-InputFile", files.Profile, "-WorkspaceProcess", parent.Id.ToString(), "-WorkspaceStarted",
            parent.StartTime.ToUniversalTime().Ticks.ToString(), "-WorkspaceHost", host.Id.ToString(), "-WorkspaceHostStarted",
            host.StartTime.ToUniversalTime().Ticks.ToString(), "-Log", replayLog })
            replay.StartInfo.ArgumentList.Add(arg);
        stop.ThrowIfCancellationRequested();
        if (!replay.Start()) return new("failed", null, "无法启动随包回放组件。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            log.Remember(batch, replay);
            await replay.WaitForExitAsync(limit.Token);
            return replay.ExitCode == 0 ? new("completed", 0, null) : new("failed", replay.ExitCode, "回放未完成，请检查目标窗口和标注。");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        { return new(stop.IsCancellationRequested ? "stopped" : "timeout", null, null); }
        finally
        {
            if (!replay.HasExited)
            {
                try { replay.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (replay.HasExited) { }
                await replay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }
    // An observation is never a grant to stop the matching process. Only the launcher
    // returned by Start and its ordinary cancellation path are owned by this executor.
    internal static bool CommandMatches(string path, string arguments, string keyword) =>
        path.Contains(keyword, StringComparison.OrdinalIgnoreCase) || arguments.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    private static bool? ObserveTarget(string path)
    {
        using var current = Process.GetCurrentProcess();
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        bool complete = true;
        try
        {
            foreach (var candidate in candidates)
            {
                try
                {
                    if (candidate.SessionId != current.SessionId || candidate.HasExited) continue;
                    if (candidate.MainModule?.FileName is not string image) complete = false;
                    else if (string.Equals(image, path, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException) { complete = false; }
                catch (System.ComponentModel.Win32Exception) { complete = false; }
            }
            return complete ? false : null;
        }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }

    private static async Task<Completion> MonitorAsync(Process launcher, Func<bool?> observe, CancellationToken stop)
    {
        var progress = new Yomori.Services.Scripting.ScriptMonitorPolicy.Progress();
        var timer = Stopwatch.StartNew();
        double? unknownSince = null;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var present = observe();
            var now = timer.Elapsed.TotalSeconds;
            if (present.HasValue) unknownSince = null;
            else if (now - (unknownSince ??= now) >= 180)
                return new("uncertain", null, "连续 180 秒无法核实目标进程，请检查运行状态。");
            var observation = progress.Observe(present == true, present.HasValue, launcher.HasExited, false, now, 0);
            stop.ThrowIfCancellationRequested();
            if (observation.AppearanceDeadline)
                return new("uncertain", launcher.ExitCode, "脚本已退出，未确认目标进程出现。");
            if (observation.AbsenceConfirmed)
            {
                if (!launcher.HasExited) return new("uncertain", null, "目标已消失，但启动程序仍在运行。");
                return launcher.ExitCode == 0 ? new("completed", 0, null) : new("failed", launcher.ExitCode, "启动程序返回非零退出码。");
            }
            await Task.Delay(500, stop);
        }
    }

    private async Task<Completion> RunProcessAsync(string batch, string file, string arguments, int timeout, CancellationToken stop,
        Func<Process, CancellationToken, Task<Completion?>>? children = null, string timeoutAction = TimeoutActions.StopAll,
        string waitMode = WaitModes.DirectProcess, string? monitorPath = null, string? keyword = null, IReadOnlyList<Child>? steps = null, string? cleanup = null)
    {
        var path = workspace.ApprovedPath(workspace.ProgramKey(file));
        if (!string.Equals(path, file, StringComparison.OrdinalIgnoreCase)) return new("failed", null, "任务目标已改变。");
        stop.ThrowIfCancellationRequested();
        if (waitMode is WaitModes.CmdlineKeyword or WaitModes.WindowTitle && (string.IsNullOrWhiteSpace(keyword) ||
            waitMode == WaitModes.CmdlineKeyword && !CommandMatches(path, arguments, keyword)))
            return new("failed", null, "监控关键词与授权命令不匹配，未启动。");
        if (waitMode == WaitModes.ProcessName)
        {
            if (monitorPath == null || workspace.ApprovedPath(Path.GetFileName(monitorPath)) != monitorPath ||
                ObserveTarget(monitorPath) != false)
                return new("failed", null, "目标程序已在运行或无法确认其身份，未启动脚本。");
            stop.ThrowIfCancellationRequested();
        }
        if (cleanup != null && (waitMode != WaitModes.DirectProcess || workspace.ApprovedPath(Path.GetFileName(cleanup)) != cleanup))
            return new("failed", null, "退出清理目标发生变化，未启动脚本。");
        using var job = cleanup == null ? null : new ScriptProcessJob();
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, Arguments = arguments, WorkingDirectory = Path.GetDirectoryName(path)!
        };
        Process process;
        // A prior script or wait can outlive preflight. Hold the approved inputs through
        // process creation, then independently pin them again when each replay fires.
        List<Workspace.ReplayFiles>? pins = null;
        try
        {
            if (steps != null)
            {
                foreach (var child in steps)
                {
                    if (child.Locator == null) continue;
                    stop.ThrowIfCancellationRequested();
                    Workspace.ReplayFiles pin;
                    try { pin = new(workspace, path, child.File, child.Locator); }
                    catch (InvalidOperationException) { return new("failed", null, "无法核对回放文件，未启动父程序。请检查文件并重新授权。"); }
                    (pins ??= []).Add(pin);
                    if (pin.Digest != child.Fingerprint)
                        return new("failed", null, "回放文件已改变，未启动父程序。请重新核对并授权。");
                }
            }
            stop.ThrowIfCancellationRequested();
            process = job == null ? Process.Start(info)! : job.Start(info);
            if (process == null) return new("failed", null, "无法启动目标。");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return new("failed", null, $"启动本机程序失败，系统错误 {e.NativeErrorCode}。");
        }
        finally
        {
            if (pins != null) foreach (var pin in pins) pin.Dispose();
        }
        using var ownedProcess = process;
        try { log.Remember(batch, process); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            // Failure to add recovery evidence must not abandon ownership of a live launcher.
            FailureLog.Write("workspace.recovery-stamp", error, batch, localOnly: true);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (timeout > 0) limit.CancelAfter(TimeSpan.FromMinutes(timeout));
        var worker = children?.Invoke(process, limit.Token) ?? Task.FromResult<Completion?>(null);
        async Task StopLauncherAsync()
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        try
        {
            if (monitorPath != null) return await MonitorAsync(process, () => ObserveTarget(monitorPath), limit.Token);
            if (waitMode == WaitModes.WindowTitle)
                return await MonitorAsync(process, () => LauncherWindows.Contains(process, keyword!), limit.Token);
            if (waitMode == WaitModes.CmdlineKeyword)
            {
                // Start succeeded with the verified arguments. Even a fast exit counts as a witnessed launch.
                bool launched = true;
                return await MonitorAsync(process, () =>
                {
                    if (!launched) return !process.HasExited;
                    launched = false;
                    return true;
                }, limit.Token);
            }
            if (waitMode == WaitModes.FireAndContinue)
            {
                // Keep ownership through launch confirmation. Only a live, confirmed worker is detached.
                var exited = process.WaitForExitAsync(limit.Token);
                await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(2), limit.Token));
                limit.Token.ThrowIfCancellationRequested();
                if (exited.IsCompleted) await exited;
                if (process.HasExited) return new("failed", process.ExitCode, "脚本在启动确认期间提前退出。");
                return new("completed", null, "已确认启动，不等待脚本退出。");
            }
            var parentExit = process.WaitForExitAsync(limit.Token);
            await Task.WhenAny(parentExit, worker);
            if (parentExit.IsCompletedSuccessfully) limit.Cancel();
            if (parentExit.IsCanceled) await parentExit;
            Completion? failure;
            try { failure = await worker; }
            catch { await StopLauncherAsync(); throw; }
            if (failure != null)
            {
                await StopLauncherAsync();
                return failure;
            }
            await parentExit;
            if (job != null && !stop.IsCancellationRequested && !job.CloseTarget(cleanup!, stop))
                return new("uncertain", process.ExitCode, "脚本已退出，无法确认本次启动的游戏进程已关闭。请核对后再继续。");
            return process.ExitCode == 0 ? new("completed", 0, null) : new("failed", process.ExitCode, "本机程序返回非零退出码。");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            if (!stop.IsCancellationRequested && timeoutAction == TimeoutActions.SkipAndContinue)
                return new("timeout", null, "任务超时，已按设置跳过，原脚本可能仍在运行。");
            await StopLauncherAsync();
            return new(stop.IsCancellationRequested ? "stopped" : "timeout", process.ExitCode, null);
        }
        finally
        {
            limit.Cancel();
            await worker;
        }
    }
}

public sealed class Inbox : INoticeSink
{
    public NotificationCenter Center { get; }
    public Inbox(Workspace workspace)
    {
        Center = new NotificationCenter(Path.Combine(workspace.Root, "notifications.json"));
        Center.Load();
    }
    public Action<string, string>? Deliver { get; set; }
    public static string? RunOf(AppNotification notice) => notice.ActionKind == "workspace-run" &&
        notice.ActionTarget?.Split('/')[0] is { } id && Guid.TryParseExact(id, "N", out _) ? id : null;
    private void Publish(string batch, string identity, string title, string body)
    {
        var key = batch + "/" + identity;
        if (Center.Items.Any(n => n.ActionKind == "workspace-run" && n.ActionTarget == key)) return;
        Center.Add(title, body, AppNotificationKinds.Info, "workspace-run", key);
        Center.Flush();
        try { Deliver?.Invoke(batch, title); }
        catch (Exception error) { FailureLog.Write("workspace.notice-delivery", error, batch, localOnly: true); }
    }
    public void PictureReminder(string channel, WorkspaceAgent.PictureTask task) =>
        Publish(task.Batch, $"picture/{channel}/{task.Index}", "通道画面长时间未变",
            $"{channel} · {task.Name} 的画面已连续 {task.Seconds} 秒基本未变。" +
            (task.ForceRequested ? "已配置强停，须通过代理复核才会执行。请查看任务结果。" : "请核对任务，未自动停止。"));
    public void TaskCompleted(string batch, ActivityRow row)
    {
        var name = row.Channel.Length == 0 ? "本机" : row.Channel;
        var title = row.State switch
        {
            "launched" => "脚本已启动，未等待退出", "completed" => "任务已完成", "timeout" => "任务已超时", "stopped" => "任务已停止", _ => "任务执行失败"
        };
        Publish(batch, $"task/{row.Channel}/{row.Index}", title, $"{name} · {row.Name}");
    }
    public void ChannelCompleted(string batch, string channel, Completion result)
    {
        var name = channel.Length == 0 ? "本机" : channel;
        var state = result.State switch
        {
            "completed" => "已完成", "stopped" => "已停止", "timeout" => "已超时",
            "uncertain" => "结果待核实", _ => "执行失败"
        };
        Publish(batch, "channel/" + channel, "通道" + state, name);
    }
    public void Completed(string batch, Completion result)
    {
        var title = result.State switch
        {
            "completed" => "批次已完成", "stopped" => "批次已停止", "timeout" => "批次超时",
            "uncertain" => "批次结果待核实", _ => "批次执行失败"
        };
        Publish(batch, "batch", title, batch);
    }
}
