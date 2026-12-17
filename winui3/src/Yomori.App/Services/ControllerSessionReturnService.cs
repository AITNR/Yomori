// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 把主控进程所在的会话转交回物理控制台。
///
/// <para>目标会话 ID <b>只能</b>来自主控进程自身（<see cref="Process.SessionId"/>）。
/// 内嵌 RDP 客户端回调里的 Session 是桥接库内部编号，传进 tscon 会切错会话；
/// 按用户名匹配又会踩到「同名账户有多个会话」，所以两者都不作为来源。</para>
///
/// <para>命令形式为 <c>tscon.exe &lt;会话ID&gt; /dest:console</c>。参数逐个进
/// <see cref="ProcessStartInfo.ArgumentList"/>，不经过 cmd/PowerShell，也没有任何口令参数 ——
/// 会话归属不符时让它直接失败，由上层如实报错，不做额外的令牌或密码获取。</para>
/// </summary>
internal sealed class ControllerSessionReturnService
{
    /// <summary>命令等待上限：超过即视为结果不确定，直接复核，不重发命令。</summary>
    internal static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>命令结束后复查控制台归属的等待上限。</summary>
    internal static readonly TimeSpan DefaultVerifyTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _verifyTimeout;

    public ControllerSessionReturnService(TimeSpan? commandTimeout = null, TimeSpan? verifyTimeout = null)
    {
        _commandTimeout = commandTimeout ?? DefaultCommandTimeout;
        _verifyTimeout = verifyTimeout ?? DefaultVerifyTimeout;
    }

    /// <summary>主控进程自身的 Windows 会话 ID；取不到时返回 0。</summary>
    public uint GetControllerSessionId(string? correlation = null)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return (uint)process.SessionId;
        }
        catch (Exception error)
        {
            FailureLog.Write("controller-return.read-process-session", error, correlation);
            return 0;
        }
    }

    /// <summary>
    /// 读取当前控制台会话。返回 false 表示「查询不到/暂时没有控制台」，
    /// 调用方不得用返回值去执行命令。
    /// </summary>
    public bool TryGetConsoleSessionId(out uint sessionId, string? correlation = null)
    {
        try { return ReadConsoleSession(NativeMethods.WTSGetActiveConsoleSessionId, out sessionId); }
        catch (Exception error)
        {
            sessionId = 0;
            FailureLog.Write("controller-return.read-console-session", error, correlation);
            return false;
        }
    }

    private static bool ReadConsoleSession(Func<uint> query, out uint sessionId)
    {
        sessionId = 0;
        var raw = query();
        if (raw == NativeMethods.WtsNoActiveConsoleSession) return false;
        sessionId = raw;
        return true;
    }

    /// <summary>
    /// 执行一次切回并复核。调用方须已验证开关、批次与取消状态；
    /// 本方法只负责「做一次、等结果、复核」，不做重试。
    /// </summary>
    public async Task<ControllerSessionReturnResult> ReturnAsync(
        string source,
        uint controllerSessionId,
        bool consoleKnown,
        uint consoleSessionIdBefore,
        CancellationToken cancellationToken,
        string correlation)
    {
        var decision = ControllerSessionReturnPolicy.Decide(
            enabled: true,
            hasLocalChannel: true,
            controllerSessionId: controllerSessionId,
            consoleKnown: consoleKnown,
            consoleSessionId: consoleSessionIdBefore);

        if (decision == ControllerSessionReturnOutcome.AlreadyConsole)
        {
            return new ControllerSessionReturnResult
            {
                Outcome = ControllerSessionReturnOutcome.AlreadyConsole,
                Source = source,
                ControllerSessionId = controllerSessionId,
                ConsoleSessionIdBefore = consoleSessionIdBefore,
                ConsoleSessionIdAfter = consoleSessionIdBefore,
                Detail = "主控已经在控制台上，无需切换。",
            };
        }

        if (decision != ControllerSessionReturnOutcome.Needed)
        {
            FailureLog.Write("controller-return.preflight-unverified", correlation: correlation,
                code: unchecked((int)controllerSessionId), level: FailureLog.Level.Warning);
            return new ControllerSessionReturnResult
            {
                Outcome = decision,
                Source = source,
                ControllerSessionId = controllerSessionId,
                ConsoleSessionIdBefore = consoleSessionIdBefore,
                Detail = controllerSessionId == 0 ? "主控进程会话 ID 不可用。" : "当前控制台会话 ID 不可用。",
            };
        }

        if (cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write("controller-return.cancelled-before-start", correlation: correlation, level: FailureLog.Level.Info);
            return new ControllerSessionReturnResult
            {
                Outcome = ControllerSessionReturnOutcome.Cancelled,
                Source = source,
                ControllerSessionId = controllerSessionId,
                ConsoleSessionIdBefore = consoleSessionIdBefore,
                Detail = "请求已取消，未执行命令。",
            };
        }

        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tscon.exe");
        var start = new ProcessStartInfo(exe);
        start.ArgumentList.Add(controllerSessionId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("/dest:console");
        var run = await RunCommandAsync(start, _commandTimeout, cancellationToken, correlation).ConfigureAwait(false);
        var exitCode = run.ExitCode;
        var timedOut = run.TimedOut;
        var commandError = run.Error;

        if (run.Cancelled && !run.Started)
        {
            return new ControllerSessionReturnResult
            {
                Outcome = ControllerSessionReturnOutcome.Cancelled,
                Source = source,
                ControllerSessionId = controllerSessionId,
                ConsoleSessionIdBefore = consoleSessionIdBefore,
                Detail = "请求已取消，未执行命令。",
            };
        }

        var (verified, afterSessionId) = await WaitForConsoleAsync(NativeMethods.WTSGetActiveConsoleSessionId,
                controllerSessionId, _verifyTimeout, cancellationToken, correlation)
            .ConfigureAwait(false);

        if (verified)
        {
            return new ControllerSessionReturnResult
            {
                Outcome = ControllerSessionReturnOutcome.Succeeded,
                Source = source,
                ControllerSessionId = controllerSessionId,
                ConsoleSessionIdBefore = consoleSessionIdBefore,
                ConsoleSessionIdAfter = afterSessionId ?? 0,
                Detail = "控制台已切回主控会话。",
            };
        }

        var outcome = timedOut
            ? ControllerSessionReturnOutcome.Timeout
            : run.Cancelled ? ControllerSessionReturnOutcome.VerifyFailed
            : commandError.Length > 0 || exitCode != 0
                ? ControllerSessionReturnOutcome.CommandFailed
                : ControllerSessionReturnOutcome.VerifyFailed;

        var observed = afterSessionId is { } session ? $"当前控制台会话为 {session}" : "当前控制台会话无法确认";
        var detail = run.Cancelled
            ? $"命令已提交，等待已取消。{observed}。"
            : timedOut
            ? $"tscon 在 {_commandTimeout.TotalSeconds:0} 秒内没有结束，结果未确认，未重复执行。"
            : commandError.Length > 0
                ? $"{(run.Started ? "tscon 执行状态读取失败" : "tscon 启动失败")}：{commandError}。{observed}。"
                : exitCode != 0
                    ? $"tscon 退出码 {exitCode}。{observed}。"
                    : $"命令已返回，未确认切回主控会话 {controllerSessionId}。{observed}。";

        return new ControllerSessionReturnResult
        {
            Outcome = outcome,
            Source = source,
            ControllerSessionId = controllerSessionId,
            ConsoleSessionIdBefore = consoleSessionIdBefore,
            ConsoleSessionIdAfter = afterSessionId ?? 0,
            Detail = detail,
        };
    }

    /// <summary>有限时间轮询控制台归属；不重发命令。</summary>
    internal static async Task<(bool Verified, uint? SessionId)> WaitForConsoleAsync(Func<uint> query,
        uint expected, TimeSpan timeout, CancellationToken cancellationToken, string correlation)
    {
        var clock = Stopwatch.StartNew();
        uint? last = null;
        var noConsole = 0;
        var readFailure = new FailureLog.RepeatedFailure("controller-return.verify-read-console", correlation: correlation);
        while (true)
        {
            try
            {
                var found = ReadConsoleSession(query, out var current);
                readFailure.End(recovered: true);
                last = found ? current : null;
                if (!found) noConsole++;
                if (last == expected)
                {
                    FailureLog.Write("controller-return.verified", correlation: correlation, code: unchecked((int)expected),
                        observations: noConsole, elapsedMs: clock.ElapsedMilliseconds, level: FailureLog.Level.Info);
                    return (true, last);
                }
            }
            catch (Exception error)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.controller-session-ret.wait-for-console-as.702b9544", handledRoute: true);
                last = null;
                readFailure.Report(error);
            }

            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero || cancellationToken.IsCancellationRequested) break;

            try
            {
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(200) ? remaining : TimeSpan.FromMilliseconds(200),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.controller-session-ret.wait-for-console-as.49b8d090", handledRoute: true);
                break;
            }
        }
        readFailure.End(recovered: false);
        FailureLog.Write(cancellationToken.IsCancellationRequested ? "controller-return.verify-cancelled" : "controller-return.verify-unconfirmed",
            correlation: correlation, code: last is uint observed ? unchecked((int)observed) : null,
            observations: noConsole, elapsedMs: clock.ElapsedMilliseconds, level: FailureLog.Level.Warning);
        return (false, last);
    }

    internal readonly record struct CommandResult(int ExitCode, bool TimedOut, bool Cancelled, bool Started, string Error);

    internal static async Task<CommandResult> RunCommandAsync(ProcessStartInfo start, TimeSpan timeout,
        CancellationToken token, string correlation)
    {
        var stage = "controller-return.start-command";
        var clock = Stopwatch.StartNew();
        var started = false;
        try
        {
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(timeout);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start);
            if (process is null)
            {
                FailureLog.Write(stage, correlation: correlation, elapsedMs: clock.ElapsedMilliseconds);
                return new(-1, false, false, false, "进程没有启动");
            }

            started = true;
            FailureLog.Write("controller-return.command-started", correlation: correlation, code: process.Id, level: FailureLog.Level.Info);
            stage = "controller-return.open-command-output";
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var drain = Task.WhenAll(
                DrainAsync(stdout.BaseStream, budget.Token, "controller-return.read-command-stdout", correlation),
                DrainAsync(stderr.BaseStream, budget.Token, "controller-return.read-command-stderr", correlation));

            stage = "controller-return.wait-command";
            await process.WaitForExitAsync(budget.Token).ConfigureAwait(false);
            var exit = process.ExitCode;
            FailureLog.Write("controller-return.command-exit", correlation: correlation, code: exit,
                elapsedMs: clock.ElapsedMilliseconds, level: exit == 0 ? FailureLog.Level.Info : FailureLog.Level.Error);
            try { await drain.WaitAsync(budget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (budget.IsCancellationRequested)
            {
                FailureLog.Write("controller-return.drain-interrupted", error, correlation, elapsedMs: clock.ElapsedMilliseconds,
                    level: token.IsCancellationRequested ? FailureLog.Level.Info : FailureLog.Level.Warning);
            }
            return new(exit, false, false, true, "");
        }
        catch (OperationCanceledException error) when (started || token.IsCancellationRequested)
        {
            var cancelled = token.IsCancellationRequested;
            var outcome = cancelled ? started ? "command-wait-cancelled" : "cancelled-before-start" : "command-timeout";
            FailureLog.Write("controller-return." + outcome, error, correlation, elapsedMs: clock.ElapsedMilliseconds,
                level: cancelled ? FailureLog.Level.Info : FailureLog.Level.Warning);
            // The submitted command may still change the console session. Leave it running and verify separately.
            return new(-1, !cancelled, cancelled, started, "");
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, elapsedMs: clock.ElapsedMilliseconds);
            return new(-1, false, false, started, ex.GetType().Name);
        }
    }

    private static async Task DrainAsync(Stream stream, CancellationToken token, string operation, string correlation)
    {
        try { await stream.CopyToAsync(Stream.Null, 4096, token).ConfigureAwait(false); }
        catch (Exception error) when (token.IsCancellationRequested && error is (OperationCanceledException or ObjectDisposedException))
        {
            FailureLog.Write(operation + "-interrupted", correlation: correlation, level: FailureLog.Level.Info);
        }
        catch (Exception error) { FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning); }
    }
}
