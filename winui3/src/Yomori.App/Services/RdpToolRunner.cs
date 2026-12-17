// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>外部工具的运行结果。</summary>
/// <remarks>
/// <see cref="ProcessId"/> 只在工具真的启动过之后才有值：调用方超时后要靠它
/// （连同启动时间）判断「这个东西还在不在写文件」，而不是按固定进程名全局扫。
/// </remarks>
public readonly record struct RdpToolRunResult(int ExitCode, bool TimedOut, string OutputTail)
{
    /// <summary>工具进程 PID；0 表示没能启动或没记录。</summary>
    public int ProcessId { get; init; }

    /// <summary>工具进程的启动时间（UTC ticks）；0 表示没记录。</summary>
    public long StartTimeUtcTicks { get; init; }

    internal bool Cancelled { get; init; }
    internal bool ExitCodeObserved { get; init; }
    internal bool ExitObservationFailed { get; init; }
    internal bool OutputDrainInterrupted { get; init; }
    internal bool OutputReadFailed { get; init; }

    internal string ExitSummary => ExitCodeObserved ? $"退出码 {ExitCode}" : "未取得退出码";

    internal string? DescribeIncompleteWait(TimeSpan timeout)
    {
        if (OutputDrainInterrupted)
        {
            var reason = OutputReadFailed ? "读取输出管道失败"
                : Cancelled ? "读取剩余输出时取消" : "输出管道在等待期限内未关闭";
            return $"工具主进程已退出（退出码 {ExitCode}），{reason}";
        }
        if (ExitObservationFailed) return "未能核验工具退出状态";
        if (!TimedOut) return null;
        return Cancelled ? "等待工具退出已取消" : $"在 {timeout.TotalSeconds:0} 秒内未确认工具主进程退出";
    }
}

/// <summary>
/// 跑上游工具（安装器 / 卸载器 / RDPWInst）的公共实现。
/// </summary>
/// <remarks>
/// <para>抽出来是因为解锁流程和卸载流程都要跑同一个 exe，而这两个流程对"超时"的处理必须一致：
/// <b>不杀进程</b>（计划书 6.2：正在写文件的工具不能强杀），把结论交给调用方按"结果不明"处理。</para>
/// <para>⚠️ 2026-10-26 真机教训：<c>RDPW_Installer.exe</c> / <c>RDPW_Uninstaller.exe</c> 就是
/// <c>RDPWInst.exe</c> 改了名，而它**无参运行是交互式菜单**（等着按键）。
/// 无参调用 → 装是装成功了，但进程永不退出 → 180 秒超时 → 界面报"安装器超时"，用户以为失败。
/// 所以两条纪律：① 调用方必须传 <c>-i</c> / <c>-u</c> 这类动作开关；
/// ② 这里把 stdin 重定向后立刻关掉 —— 万一工具里还有 <c>ReadLn</c>/<c>pause</c>，
/// 读到 EOF 会直接返回，而不是永远挂在那里。</para>
/// </remarks>
public static class RdpToolRunner
{
    /// <summary>卸载动作开关。</summary>
    public const string UninstallArguments = "-u";

    /// <summary>更新 INI 的动作开关。</summary>
    public const string UpdateIniArguments = "-w";

    /// <summary>
    /// 是否还有上游工具在跑。上一次操作超时/崩溃后进程可能还活着，
    /// 那种情况下不能开始新的操作（计划书 5.2：子进程尚在运行时禁止同时回滚和新建操作）。
    /// </summary>
    public static bool IsToolRunning(string? correlation = null) => IsToolRunning(out _, correlation);

    internal static bool IsToolRunning(out int failedQueries, string? correlation)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        failedQueries = 0;
        var names = new[] { "RDPWInst", "RDPW_Installer", "RDPW_Uninstaller" };
        for (var i = 0; i < names.Length; i++)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(names[i]);
            }
            catch (Exception error)
            {
                failedQueries++;
                FailureLog.Write("rdp-tool.find-process", error, correlation, i + 1, FailureLog.Level.Warning);
                continue;
            }
            if (processes.Length == 0) continue;

            foreach (var process in processes)
            {
                try { process.Dispose(); }
                catch (Exception error)
                {
                    FailureLog.Write("rdp-tool.find-process-dispose", error, correlation, i + 1, FailureLog.Level.Warning);
                }
            }
            FailureLog.Write("rdp-tool.name-fallback-hit", correlation: correlation, code: i + 1,
                level: FailureLog.Level.Info, observations: processes.Length);
            return true;
        }

        if (failedQueries > 0)
            FailureLog.Write("rdp-tool.name-scan-unverified", correlation: correlation, level: FailureLog.Level.Warning,
                observations: failedQueries);
        return false;
    }

    public static async Task<RdpToolRunResult> RunAsync(
        string path,
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? correlation = null,
        Action<Models.RdpToolProcessRecord>? onStarted = null)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var clock = Stopwatch.StartNew();
        var stage = "rdp-tool.start";
        var pid = 0;
        var startTicks = 0L;
        var started = false;
        int? exitCode = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = path,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // 重定向 stdin 的目的不是给输入，而是能在启动后立刻关掉它 —— 见类注释
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using var process = new Process { StartInfo = startInfo };
            var output = new StringBuilder();
            var outputGate = new object();

            async Task<bool> DrainAsync(StreamReader reader, string operation, CancellationToken token)
            {
                var buffer = new char[256];
                try
                {
                    while (true)
                    {
                        var read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                        if (read == 0) return true;
                        lock (outputGate)
                        {
                            const int MaxTailBuffer = 512;
                            var overflow = output.Length + read - MaxTailBuffer;
                            if (overflow > 0) output.Remove(0, overflow);
                            output.Append(buffer, 0, read);
                        }
                    }
                }
                catch (Exception error) when (token.IsCancellationRequested && error is (OperationCanceledException or ObjectDisposedException))
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.rdp-tool-runner.drain-async.7c63b75e", handledRoute: true);
                    throw new OperationCanceledException(null, error, token);
                }
                catch (Exception error)
                {
                    FailureLog.Write(operation, error, correlation, pid, FailureLog.Level.Warning, elapsedMs: clock.ElapsedMilliseconds);
                    return false;
                }
            }

            string GetTail()
            {
                lock (outputGate) return Tail(output.ToString());
            }

            if (!process.Start())
            {
                FailureLog.Write(stage, correlation: correlation, elapsedMs: clock.ElapsedMilliseconds);
                return new RdpToolRunResult(-1, false, "进程无法启动");
            }
            started = true;

            // 记下 PID 与启动时间：超时后调用方要用它判断工具树是否还活着
            try
            {
                pid = process.Id;
                startTicks = process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-tool.read-identity", error, correlation, level: FailureLog.Level.Warning);
            }
            FailureLog.Write("rdp-tool.started", correlation: correlation, code: pid > 0 ? pid : null,
                level: FailureLog.Level.Info, elapsedMs: clock.ElapsedMilliseconds);

            // 立刻关掉 stdin：工具若在等按键，读到 EOF 就会返回，而不是卡满整个超时窗口
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-tool.close-input", error, correlation, level: FailureLog.Level.Warning);
            }

            if (pid > 0 && onStarted is not null)
            {
                try
                {
                    onStarted(new Models.RdpToolProcessRecord
                    {
                        Pid = pid,
                        Name = Path.GetFileName(path),
                        StartTimeUtcTicks = startTicks,
                        Role = Models.RdpToolProcessRecord.RoleBlocking,
                    });
                }
                catch (Exception error)
                {
                    FailureLog.Write("rdp-tool.record-started-process", error, correlation, pid);
                }
            }

            stage = "rdp-tool.set-wait-budget";
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(timeout);
            stage = "rdp-tool.open-stdout";
            using var stdout = process.StandardOutput;
            stage = "rdp-tool.open-stderr";
            using var stderr = process.StandardError;
            // Direct reads keep WaitForExitAsync independent of inherited output pipes.
            var drainingStdout = DrainAsync(stdout, "rdp-tool.read-stdout", budget.Token);
            var drainingStderr = DrainAsync(stderr, "rdp-tool.read-stderr", budget.Token);
            var allOutput = Task.WhenAll(drainingStdout, drainingStderr);
            try
            {
                stage = "rdp-tool.wait";
                try { await process.WaitForExitAsync(budget.Token).ConfigureAwait(false); }
                catch (OperationCanceledException error) when (budget.IsCancellationRequested)
                {
                    stage = "rdp-tool.recheck-exit";
                    if (!process.HasExited)
                    {
                        var cancelled = cancellationToken.IsCancellationRequested;
                        FailureLog.Write(cancelled ? "rdp-tool.cancelled" : "rdp-tool.timed-out", error, correlation, pid,
                            level: cancelled ? FailureLog.Level.Info : FailureLog.Level.Warning, elapsedMs: clock.ElapsedMilliseconds);
                        return new RdpToolRunResult(-1, true, GetTail())
                        {
                            ProcessId = pid,
                            StartTimeUtcTicks = startTicks,
                            Cancelled = cancelled,
                        };
                    }
                }

                stage = "rdp-tool.read-exit-code";
                var exit = process.ExitCode;
                exitCode = exit;
                FailureLog.Write("rdp-tool.exit", correlation: correlation, code: exit,
                    level: exit == 0 ? FailureLog.Level.Info : FailureLog.Level.Error,
                    elapsedMs: clock.ElapsedMilliseconds);
                stage = "rdp-tool.drain-output";
                var drainInterrupted = false;
                var drainCancelled = false;
                var outputReadFailed = false;
                try
                {
                    var drained = await allOutput.WaitAsync(budget.Token).ConfigureAwait(false);
                    outputReadFailed = !drained[0] || !drained[1];
                }
                catch (OperationCanceledException error) when (budget.IsCancellationRequested)
                {
                    var unavailableStreams = (drainingStdout.IsCompletedSuccessfully ? 0 : 1) |
                        (drainingStderr.IsCompletedSuccessfully ? 0 : 2);
                    if (unavailableStreams != 0)
                    {
                        drainInterrupted = true;
                        drainCancelled = cancellationToken.IsCancellationRequested;
                        FailureLog.Write(drainCancelled ? "rdp-tool.output-drain-cancelled" : "rdp-tool.output-drain-timeout",
                            error, correlation, exit, drainCancelled ? FailureLog.Level.Info : FailureLog.Level.Warning,
                            observations: unavailableStreams, elapsedMs: clock.ElapsedMilliseconds);
                    }
                }
                return new RdpToolRunResult(exit, false, GetTail())
                {
                    ProcessId = pid,
                    StartTimeUtcTicks = startTicks,
                    ExitCodeObserved = true,
                    OutputDrainInterrupted = drainInterrupted || outputReadFailed,
                    OutputReadFailed = outputReadFailed,
                    Cancelled = drainCancelled,
                };
            }
            finally
            {
                if (!allOutput.IsCompleted && !budget.IsCancellationRequested)
                {
                    try { budget.Cancel(); }
                    catch (Exception error) { FailureLog.Write("rdp-tool.cancel-output-read", error, correlation, pid); }
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, elapsedMs: clock.ElapsedMilliseconds);
            return new RdpToolRunResult(exitCode ?? -1, false, $"{ex.GetType().Name}: {ex.Message}")
            {
                ProcessId = pid,
                StartTimeUtcTicks = startTicks,
                ExitCodeObserved = exitCode.HasValue,
                ExitObservationFailed = started && !exitCode.HasValue,
                OutputDrainInterrupted = exitCode.HasValue,
                OutputReadFailed = exitCode.HasValue,
            };
        }
    }

    /// <summary>
    /// 等待退出或读取输出中断后，复查工具进程树是否仍在运行。
    /// </summary>
    /// <remarks>
    /// 判据顺序：账本/结果里记下的 PID + 启动时间 → 退回按固定进程名扫一遍。
    /// 后者只作兜底（用户可能手工跑过同名工具），所以要能说出「是按名字判的」。
    /// </remarks>
    public static (bool Running, string Detail) DescribeRunning(RdpToolRunResult run, string label, string? correlation = null)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        string? unverified = null;
        if (run.ProcessId > 0)
        {
            var record = new Models.RdpToolProcessRecord
            {
                Pid = run.ProcessId,
                Name = label,
                StartTimeUtcTicks = run.StartTimeUtcTicks,
                Role = Models.RdpToolProcessRecord.RoleBlocking,
            };

            var observed = RdpToolProcessTree.Observe(record, correlation);
            if (observed.State == RdpToolProcessTree.ProcessState.Running) return (true, observed.Detail);
            if (observed.State == RdpToolProcessTree.ProcessState.Unverified) unverified = observed.Detail;
        }
        else if (run.TimedOut || run.ExitObservationFailed || run.OutputDrainInterrupted)
        {
            FailureLog.Write("rdp-tool.running-pid-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
            unverified = "工具启动后未取得进程号";
        }

        if (IsToolRunning(out var failedQueries, correlation))
            return (true, $"本机还有同名的上游工具进程在跑（按进程名判定：{label}）");

        if (failedQueries > 0) unverified ??= "同名工具进程查询未完成";
        return (false, unverified is null ? "" : $"无法确认工具是否已退出（{unverified}，诊断编号 {correlation}）");
    }

    private static string Tail(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "（无输出）";
        }

        return trimmed.Length <= 400 ? trimmed : "…" + trimmed.Substring(trimmed.Length - 400);
    }
}
