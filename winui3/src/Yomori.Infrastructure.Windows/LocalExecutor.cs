using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed class LocalExecutor(Workspace workspace, WorkspaceAgents? agent, ExecutionLog log) : IExecutor
{
    public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop)
    {
        if (work.Channel.Length != 0)
            return agent == null ? new("failed", null, "代理入口未启用。") : await agent.Require(work.Channel).ExecuteAsync(work, stop, log);
        for (int i = 0; i < work.Steps.Count; i++)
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
                else result = await RunProcessAsync(step.File, step.TimeoutMinutes, stop,
                    (process, token) => ChildrenAsync(work, i + 1, step, process, token));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = new("stopped", null, null); }
            catch (Exception) { result = new("uncertain", null, "请核实程序退出和子任务清理结果。"); }
            log.Record(work, i + 1, result.State, clock.ElapsedMilliseconds, result.ExitCode);
            if (result.State != "completed") return result;
        }
        return new("completed", 0, null);
    }
    private async Task ChildrenAsync(Work work, int index, Launch step, Process parent, CancellationToken stop)
    {
        var origin = Stopwatch.StartNew();
        // Offsets are relative to the parent. OrderBy preserves the editor order for equal delays.
        foreach (var child in step.Children.OrderBy(c => c.DelaySeconds))
        {
            var remaining = TimeSpan.FromSeconds(child.DelaySeconds) - origin.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                try { await Task.Delay(remaining, stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            }
            if (stop.IsCancellationRequested || parent.HasExited) return;
            var timer = Stopwatch.StartNew();
            log.Record(work, index, "started", child: child);
            Completion result;
            try { result = await RunProcessAsync(child.File, 2, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = new("stopped", null, null); }
            catch (Exception) { log.Record(work, index, "uncertain", timer.ElapsedMilliseconds, child: child); throw; }
            log.Record(work, index, result.State, timer.ElapsedMilliseconds, result.ExitCode, child);
            if (result.State == "uncertain") throw new InvalidOperationException("无法确认子任务清理结果。");
        }
    }
    private async Task<Completion> RunProcessAsync(string file, int timeout, CancellationToken stop,
        Func<Process, CancellationToken, Task>? children = null)
    {
        var path = workspace.ApprovedPath(Path.GetFileName(file));
        if (!string.Equals(path, file, StringComparison.OrdinalIgnoreCase)) return new("failed", null, "任务目标已改变。");
        stop.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false, WorkingDirectory = workspace.Scripts
        }};
        try
        {
            if (!process.Start()) return new("failed", null, "无法启动目标。");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return new("failed", null, $"启动本机程序失败，系统错误 {e.NativeErrorCode}。");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (timeout > 0) limit.CancelAfter(TimeSpan.FromMinutes(timeout));
        var worker = children?.Invoke(process, limit.Token) ?? Task.CompletedTask;
        try
        {
            await process.WaitForExitAsync(limit.Token);
            return process.ExitCode == 0 ? new("completed", 0, null) : new("failed", process.ExitCode, "本机程序返回非零退出码。");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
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
    public void ChannelCompleted(string channel, Completion result)
    {
        var name = channel.Length == 0 ? "本机" : channel;
        var state = result.State switch
        {
            "completed" => "已完成", "stopped" => "已停止", "timeout" => "已超时",
            "uncertain" => "结果待核实", _ => "执行失败"
        };
        Center.Add("通道" + state, name, AppNotificationKinds.Info);
        Center.Flush();
    }
    public void Completed(string batch, Completion result)
    {
        var title = result.State switch
        {
            "completed" => "批次已完成", "stopped" => "批次已停止", "timeout" => "批次超时",
            "uncertain" => "批次结果待核实", _ => "批次执行失败"
        };
        Center.Add(title, batch, AppNotificationKinds.Info);
        Center.Flush();
    }
}
