using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed class LocalExecutor(Workspace workspace, WorkspaceAgents? agent) : IExecutor
{
    public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop)
    {
        if (work.Channel.Length != 0)
            return agent == null ? new("failed", null, "代理入口未启用。") : await agent.Require(work.Channel).ExecuteAsync(work, stop);
        foreach (var step in work.Steps)
        {
            await Task.Delay(TimeSpan.FromSeconds(step.WaitSeconds), stop);
            var path = workspace.ApprovedPath(Path.GetFileName(step.File));
            if (!string.Equals(path, step.File, StringComparison.OrdinalIgnoreCase))
                return new("failed", null, "任务目标已改变。");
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
            if (step.TimeoutMinutes > 0) limit.CancelAfter(TimeSpan.FromMinutes(step.TimeoutMinutes));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                return new(stop.IsCancellationRequested ? "stopped" : "timeout", process.ExitCode, null);
            }
            if (process.ExitCode != 0) return new("failed", process.ExitCode, "本机程序返回非零退出码。");
        }
        return new("completed", 0, null);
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
