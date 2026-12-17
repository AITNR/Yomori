// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>UU 远程会话修复的结果分类。</summary>
internal enum UuFixOutcome
{
    /// <summary>注入成功，且投屏进程已落到控制台会话。</summary>
    Success,

    /// <summary>该进程里已经装过，未重复注入。</summary>
    AlreadyInstalled,

    /// <summary>UU 服务没在运行。</summary>
    ServiceNotRunning,

    /// <summary>载荷文件不在程序目录。</summary>
    PayloadMissing,

    /// <summary>打不开目标进程（通常是权限不足）。</summary>
    AccessDenied,

    /// <summary>远程线程未能加载载荷。</summary>
    InjectFailed,

    /// <summary>载荷里没找到 wtsapi32!WTSEnumerateSessionsW 的导入项。</summary>
    HookFailed,

    /// <summary>注入成功但投屏进程没回到控制台会话。</summary>
    NotEffective,

    /// <summary>重启 UU 服务成功，已恢复原行为。</summary>
    Restored,

    /// <summary>重启 UU 服务失败。</summary>
    RestoreFailed,

    /// <summary>其他未归类错误。</summary>
    Unknown,
}

internal sealed record UuFixResult
{
    public UuFixOutcome Outcome { get; init; } = UuFixOutcome.Unknown;

    public string Detail { get; init; } = string.Empty;

    public int ServicePid { get; init; }

    public int? ServerSessionId { get; init; }

    public int? ConsoleSessionId { get; init; }

    public bool IsSuccess => Outcome is UuFixOutcome.Success or UuFixOutcome.AlreadyInstalled;
}

/// <summary>
/// 把 UU 远程的投屏进程拉回主控所在的会话。
///
/// <para>问题链路：本机 <c>wtsapi32.dll</c> 是多会话补丁的兼容层，缺
/// <c>WTSGetActiveConsoleSessionId</c> 导出；UU 的 GameViewerService 取不到控制台身份，
/// 退化成挑一个活动会话，于是远控进到通道账户的桌面。</para>
///
/// <para>对策：向该服务注入 <c>uu_session_fix.dll</c>，它在进程内 hook
/// <c>WTSEnumerateSessionsW</c>，把「非 console 且 Active」的会话标记为断开。
/// 只改返回结构体，不动任何文件；服务重启即失效。</para>
///
/// <para>本类不做权限提升 —— 主控清单已是 requireAdministrator，缺少权限时如实回报。</para>
/// </summary>
internal static class UuSessionFixService
{
    public const string ServiceName = "GameViewerService";
    public const string ServiceProcessName = "GameViewerService";
    public const string ServerProcessName = "GameViewerServer";
    public const string PayloadFileName = "uu_session_fix.dll";

    private const string ConsoleWinStation = "console";

    private const uint PROCESS_ALL_ACCESS = 0x001F0FFF;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;
    private const uint WAIT_FAILED = uint.MaxValue;
    private const int ERROR_NO_MORE_FILES = 18;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const int SE_PRIVILEGE_ENABLED = 0x0002;

    public static string PayloadPath => Path.Combine(AppContext.BaseDirectory, PayloadFileName);

    private static bool HasPayload(string correlation)
    {
        try
        {
            if (!File.GetAttributes(PayloadPath).HasFlag(FileAttributes.Directory)) return true;
            FailureLog.Write("uu-fix.payload-not-file", correlation: correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.payload-unavailable", error, correlation);
        }
        return false;
    }

    /// <summary>UU 服务是否在运行；返回其 PID。</summary>
    private static int? TryGetServicePid(string correlation, out bool observed)
    {
        var processes = QueryProcesses(ServiceProcessName, "uu-fix.enumerate-service", correlation);
        observed = processes is not null;
        if (processes is null) return null;
        try
        {
            return processes.FirstOrDefault()?.Id;
        }
        catch (Exception error)
        {
            observed = false;
            FailureLog.Write("uu-fix.read-service-pid", error, correlation);
            return null;
        }
        finally { DisposeProcesses(processes, correlation); }
    }

    /// <summary>
    /// 本机控制台会话 ID。不使用 WTSGetActiveConsoleSessionId（本机该导出不存在），
    /// 而是枚举后按窗口站名判定。
    /// </summary>
    private static bool TryGetConsoleSessionId(string correlation, out int sessionId)
    {
        sessionId = -1;
        try
        {
            foreach (var session in RdpSessionService.EnumerateSessions(out _, correlation))
            {
                if (string.Equals(session.WinStationName, ConsoleWinStation, StringComparison.OrdinalIgnoreCase))
                {
                    sessionId = unchecked((int)session.Id);
                    return true;
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.query-console-session", error, correlation, level: FailureLog.Level.Warning);
        }

        return false;
    }

    /// <summary>当前投屏进程所在会话；没有进程时返回 null。</summary>
    private static int? TryGetServerSessionId(string correlation)
    {
        var processes = QueryProcesses(ServerProcessName, "uu-fix.enumerate-server", correlation);
        if (processes is null) return null;
        try
        {
            return processes.FirstOrDefault()?.SessionId;
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.read-server-session", error, correlation, level: FailureLog.Level.Warning);
            return null;
        }
        finally { DisposeProcesses(processes, correlation); }
    }

    private static Process[]? QueryProcesses(string name, string operation, string correlation)
    {
        try { return Process.GetProcessesByName(name); }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static void DisposeProcesses(Process[] processes, string correlation)
    {
        foreach (var process in processes)
        {
            try { process.Dispose(); }
            catch (Exception error) { FailureLog.Write("uu-fix.dispose-process-probe", error, correlation, level: FailureLog.Level.Warning); }
        }
    }

    /// <summary>
    /// 只注入、不碰投屏进程。
    ///
    /// <para>开关一打开就要调这个：hook 装上后，UU 后续枚举就看不到其它会话，
    /// 不会再跑去占通道会话。而 18 秒的延迟只用于「把已经连错的投屏进程迁回来」，
    /// 不适合用来决定要不要装 hook —— 那个窗口正好够 UU 把会话抢走。</para>
    /// </summary>
    public static async Task<UuFixResult> InjectOnlyAsync(CancellationToken cancellationToken, string? correlation = null)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        if (!HasPayload(correlation))
        {
            return new UuFixResult
            {
                Outcome = UuFixOutcome.PayloadMissing,
                Detail = "程序目录里没有 " + PayloadFileName + "。",
            };
        }

        if (TryGetServicePid(correlation, out var observed) is not { } pid)
        {
            return ServiceUnavailable(observed, correlation, "UU 服务未运行，等它启动后连接通道时会自动补装。");
        }

        var result = await LoadAsync(pid, correlation, cancellationToken).ConfigureAwait(false);
        ReportLoadOutcome(result, pid, correlation);
        return result with { ServicePid = pid };
    }

    /// <summary>
    /// 执行修复：注入载荷 → 结束当前投屏进程，让服务按修正后的枚举结果重新拉起。
    /// </summary>
    public static async Task<UuFixResult> ApplyAsync(CancellationToken cancellationToken, string? correlation = null)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        if (!HasPayload(correlation))
        {
            return new UuFixResult
            {
                Outcome = UuFixOutcome.PayloadMissing,
                Detail = "程序目录里没有 " + PayloadFileName + "，请重新安装或先构建 Yomori.UuFix.Native。",
            };
        }

        if (TryGetServicePid(correlation, out var observed) is not { } pid)
        {
            return ServiceUnavailable(observed, correlation, "没有找到 " + ServiceName + " 进程（UU 远程未安装或服务未启动）。");
        }

        var consoleKnown = TryGetConsoleSessionId(correlation, out var consoleId);
        if (!consoleKnown) FailureLog.Write("uu-fix.console-session-unconfirmed", correlation: correlation, level: FailureLog.Level.Warning);

        var inject = await LoadAsync(pid, correlation, cancellationToken).ConfigureAwait(false);
        ReportLoadOutcome(inject, pid, correlation);
        if (inject.Outcome != UuFixOutcome.Success && inject.Outcome != UuFixOutcome.AlreadyInstalled)
        {
            return inject with { ServicePid = pid, ConsoleSessionId = consoleKnown ? consoleId : null };
        }

        // 注入只改变量：现有投屏进程仍绑在旧会话上，必须让它重启一次。
        // 但若它本来就在控制台会话，重启只会白断一次远控 —— 此时保留进程，只装上 hook 即可。
        var currentServerSession = TryGetServerSessionId(correlation);
        if (consoleKnown && currentServerSession == consoleId)
        {
            FailureLog.Write("uu-fix.server-already-in-console", correlation: correlation, code: consoleId, level: FailureLog.Level.Info);
            return new UuFixResult
            {
                Outcome = UuFixOutcome.Success,
                ServicePid = pid,
                ServerSessionId = currentServerSession,
                ConsoleSessionId = consoleId,
                Detail = "已启用：投屏进程本来就在主控会话，未打断当前连接。",
            };
        }

        KillServers(correlation);
        var (serverSession, completed) = await WaitForServerSessionAsync(cancellationToken, correlation).ConfigureAwait(false);
        if (!completed)
        {
            return new UuFixResult
            {
                Outcome = UuFixOutcome.Unknown,
                ServicePid = pid,
                ConsoleSessionId = consoleKnown ? consoleId : null,
                Detail = $"修正已装载，投屏进程所在会话未能确认。诊断编号 {correlation}。",
            };
        }

        // 投屏进程是**按需拉起**的：没有连接请求时它根本不常驻。
        // 杀完等不到新进程，只说明「现在没人连」，不代表修正失效 ——
        // hook 已经装进服务进程，下次 UU 连接时会按修正后的结果选会话。
        if (serverSession is null)
        {
            return new UuFixResult
            {
                Outcome = UuFixOutcome.Success,
                ServicePid = pid,
                ServerSessionId = null,
                ConsoleSessionId = consoleKnown ? consoleId : null,
                Detail = "已启用：修正已装载。投屏进程当前未运行，下次 UU 连接时会直接进入主控桌面。",
            };
        }

        var effective = consoleKnown && serverSession == consoleId;
        FailureLog.Write(effective ? "uu-fix.server-console-confirmed" : "uu-fix.server-console-unconfirmed",
            correlation: correlation, code: serverSession, level: effective ? FailureLog.Level.Info : FailureLog.Level.Warning);

        return new UuFixResult
        {
            Outcome = effective ? UuFixOutcome.Success : UuFixOutcome.NotEffective,
            ServicePid = pid,
            ServerSessionId = serverSession,
            ConsoleSessionId = consoleKnown ? consoleId : null,
            Detail = effective
                ? $"已修复：投屏进程 ${serverSession} 落回控制台会话。UU 重新连接后画面即为主控桌面。"
                : consoleKnown
                    ? $"注入成功，但投屏进程在会话 {(serverSession?.ToString() ?? "未知")}，控制台会话是 {consoleId}。"
                    : $"注入成功，但未能确认控制台会话；投屏进程在会话 {(serverSession?.ToString() ?? "未知")}。",
        };
    }

    private static UuFixResult ServiceUnavailable(bool observed, string correlation, string notRunning)
    {
        FailureLog.Write(observed ? "uu-fix.service-not-running" : "uu-fix.service-state-unconfirmed",
            correlation: correlation, level: FailureLog.Level.Warning);
        return new UuFixResult
        {
            Outcome = observed ? UuFixOutcome.ServiceNotRunning : UuFixOutcome.Unknown,
            Detail = observed ? notRunning : $"无法查询 UU 服务进程，未能确认服务状态。诊断编号 {correlation}。",
        };
    }

    private static void ReportLoadOutcome(UuFixResult result, int pid, string correlation) =>
        FailureLog.Write("uu-fix.load-outcome", correlation: correlation, code: (int)result.Outcome,
            level: result.IsSuccess ? FailureLog.Level.Info : FailureLog.Level.Warning, observations: pid);

    /// <summary>撤销：重启 UU 服务，进程内 hook 随进程消失。</summary>
    public static UuFixResult Restore()
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var result = RdpServiceControl.Restart(ServiceName);
            if (!result.CoreOk) FailureLog.Write("uu-fix.restore-service-failed", correlation: correlation);
            return new UuFixResult
            {
                Outcome = result.CoreOk ? UuFixOutcome.Restored : UuFixOutcome.RestoreFailed,
                Detail = result.CoreOk
                    ? "已重启 UU 服务，会话修复失效，行为恢复原状。"
                    : "重启 UU 服务失败：" + result.Message,
            };
        }
        catch (Exception ex)
        {
            FailureLog.Write("uu-fix.restore-service", ex, correlation);
            return new UuFixResult
            {
                Outcome = UuFixOutcome.RestoreFailed,
                Detail = "重启 UU 服务异常：" + (ex.Message.Length == 0 ? ex.GetType().Name : ex.Message),
            };
        }
    }

    // ---------------- 注入 ----------------

    private static async Task<UuFixResult> LoadAsync(int pid, string correlation, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => Inject(pid, correlation, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write("uu-fix.load-cancelled-before-start", error, correlation, level: FailureLog.Level.Info, observations: pid);
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.load-worker-failed", error, correlation, observations: pid);
            throw;
        }
    }

    private static UuFixResult Inject(int pid, string correlation, CancellationToken cancellationToken)
    {
        var hProcess = IntPtr.Zero;
        try
        {
            EnableDebugPrivilege(correlation, pid);
            hProcess = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
            if (hProcess == IntPtr.Zero)
            {
                var error = RecordWin32Failure("open-service-process", correlation, pid);
                return new UuFixResult
                {
                    Outcome = UuFixOutcome.AccessDenied,
                    Detail = $"打不开目标进程（Win32 {error}）。本程序需以管理员身份运行。诊断编号 {correlation}。",
                };
            }

            var path = PayloadPath;
            var pathBytes = System.Text.Encoding.Unicode.GetBytes(path + "\0");

            IntPtr remotePath = VirtualAllocEx(hProcess, IntPtr.Zero, (IntPtr)pathBytes.Length,
                MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (remotePath == IntPtr.Zero)
            {
                return NativeLoadFailure("allocate-path-buffer", "远程分配路径缓冲区失败", correlation, pid);
            }

            try
            {
                if (!WriteProcessMemory(hProcess, remotePath, pathBytes, (IntPtr)pathBytes.Length, out _))
                {
                    return NativeLoadFailure("write-path-buffer", "写入远程路径失败", correlation, pid);
                }

                IntPtr kernel32 = GetModuleHandleW("kernel32.dll");
                if (kernel32 == IntPtr.Zero)
                {
                    return NativeLoadFailure("query-kernel-module", "取不到 kernel32 模块句柄", correlation, pid);
                }

                IntPtr loadLibrary = GetProcAddress(kernel32, "LoadLibraryW");
                if (loadLibrary == IntPtr.Zero)
                {
                    return NativeLoadFailure("resolve-loader", "在当前进程里解析不到 LoadLibraryW", correlation, pid);
                }

                if (!RunRemote(hProcess, loadLibrary, remotePath, "load", correlation, pid, cancellationToken, out _))
                {
                    return Fail(UuFixOutcome.InjectFailed, "远程 LoadLibrary 超时、取消或失败", correlation);
                }

                // 关键：GetExitCodeThread 只有 32 位，装不下 x64 的 HMODULE。
                // 早期版本直接拿退出码当模块基址，高位被截断 → 算出的 Install 地址是野指针
                // → 远程线程一跳就 0xC0000005。这里改从目标进程的模块表取完整地址。
                //
                // 而且必须按**完整路径**匹配，不能按文件名：同一台机器上同时存在开发版
                // （repo\...\bin\...）与安装版（C:\Program Files\Yomori\）两份载荷时，
                // 后加载的那份会以"同名不同路径"再加载一次；按文件名找到的可能是**另一份**，
                // 于是「远端基址 + 本地偏移」算出来的地址落在对方的代码中间 ——
                // 远程线程跳过去就是 0xC0000005，且崩在函数中间（偏移不对齐）。
                // 2026-10-27 21:02 与 21:27 两次故障都是这个形状。
                if (!TryFindRemoteModule(pid, path, correlation, out var remoteModule))
                {
                    FailureLog.Write("uu-fix.loaded-module-unconfirmed", correlation: correlation, observations: pid);
                    return Fail(UuFixOutcome.InjectFailed,
                        "载荷没出现在目标进程的模块表里（加载被拒，或已加载的是另一份同名文件）", correlation);
                }

                // 远端导出地址 = 远端基址 + (本地偏移)
                IntPtr localModule = LoadLibraryW(path);
                if (localModule == IntPtr.Zero)
                {
                    return NativeLoadFailure("load-local-payload", "本地加载载荷失败，无法定位导出", correlation, pid);
                }

                try
                {
                    IntPtr localInstall = GetProcAddress(localModule, "UuFixInstall");
                    if (localInstall == IntPtr.Zero)
                    {
                        return NativeLoadFailure("resolve-payload-export", "载荷缺少 UuFixInstall 导出", correlation, pid);
                    }

                    // 再用 PE 时间戳确认「远端那份」与「本地这份」是同一个产物。
                    // 不同版本的代码布局不同，偏移一错就跳到函数中间。
                    if (!TryReadPeIdentity(hProcess, remoteModule, correlation, pid, out var remoteStamp, out var remoteSize))
                    {
                        return Fail(UuFixOutcome.InjectFailed, "读不到远端载荷的 PE 头，拒绝按错误的基址调用", correlation);
                    }

                    var localStamp = ReadLocalPeTimeStamp(localModule, correlation, pid);
                    if (localStamp != 0 && remoteStamp != localStamp)
                    {
                        FailureLog.Write("uu-fix.payload-identity-mismatch", correlation: correlation, observations: pid);
                        return Fail(UuFixOutcome.InjectFailed,
                            "目标进程里已加载另一份同名载荷（版本不一致），需先重启 UU 服务再注入", correlation);
                    }

                    var offset = localInstall.ToInt64() - localModule.ToInt64();
                    var remoteInstall = remoteModule.ToInt64() + offset;

                    // 兜底：算出来的地址必须还落在这个模块的映像范围内
                    if (remoteSize == 0 || remoteInstall < remoteModule.ToInt64()
                        || remoteInstall >= remoteModule.ToInt64() + remoteSize)
                    {
                        FailureLog.Write("uu-fix.payload-export-out-of-range", correlation: correlation, observations: pid);
                        return Fail(UuFixOutcome.InjectFailed,
                            "算出的远程函数地址不在载荷映像内（基址不可信），已放弃调用", correlation);
                    }

                    if (!RunRemote(hProcess, (IntPtr)remoteInstall, IntPtr.Zero, "install", correlation, pid, cancellationToken, out var code))
                    {
                        return Fail(UuFixOutcome.InjectFailed, "调用远程安装函数超时、取消或失败", correlation);
                    }

                    FailureLog.Write("uu-fix.payload-install-result", correlation: correlation, code: unchecked((int)code),
                        level: code is 1 or 2 ? FailureLog.Level.Info : FailureLog.Level.Error, observations: pid);
                    return (int)code switch
                    {
                        1 => new UuFixResult { Outcome = UuFixOutcome.Success, Detail = "载荷已安装。" },
                        2 => new UuFixResult { Outcome = UuFixOutcome.AlreadyInstalled, Detail = "该进程里已安装过，未重复注入。" },
                        0 => new UuFixResult
                        {
                            Outcome = UuFixOutcome.HookFailed,
                            Detail = "载荷没找到 wtsapi32!WTSEnumerateSessionsW 的导入项 —— 该版本可能改成动态获取，此修复不适用。",
                        },
                        -3 => new UuFixResult
                        {
                            Outcome = UuFixOutcome.HookFailed,
                            Detail = "载荷在目标进程里发生访问冲突（0xC0000005）并已自行中止，服务未受影响。"
                                     + "该版本的导入表结构可能不标准（加壳 / 重定向），此修复不适用。",
                        },
                        _ => new UuFixResult { Outcome = UuFixOutcome.HookFailed, Detail = "安装函数返回 " + (int)code + "（改写导入表失败）。" },
                    };
                }
                finally
                {
                    if (!FreeLibrary(localModule)) RecordWin32Failure("release-local-payload", correlation, pid);
                }
            }
            finally
            {
                if (!VirtualFreeEx(hProcess, remotePath, IntPtr.Zero, MEM_RELEASE))
                    RecordWin32Failure("release-path-buffer", correlation, pid);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("uu-fix.load-unexpected", ex, correlation, observations: pid);
            return Fail(UuFixOutcome.Unknown, ex.Message.Length == 0 ? ex.GetType().Name : ex.Message, correlation);
        }
        finally
        {
            if (hProcess != IntPtr.Zero && !CloseHandle(hProcess)) RecordWin32Failure("close-service-process", correlation, pid);
        }
    }

    private static bool RunRemote(IntPtr hProcess, IntPtr start, IntPtr parameter,
        string phase, string correlation, int pid, CancellationToken cancellationToken, out uint result)
    {
        result = 0;

        var thread = CreateRemoteThread(hProcess, IntPtr.Zero, IntPtr.Zero, start, parameter, 0, out _);
        if (thread == IntPtr.Zero)
        {
            RecordWin32Failure($"{phase}-start-thread", correlation, pid);
            return false;
        }

        var clock = Stopwatch.StartNew();
        try
        {
            // 等 15 秒：加载 DLL 一般远快于此，超时按失败处理但不重试
            while (clock.ElapsedMilliseconds < 15_000)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    FailureLog.Write($"uu-fix.{phase}-wait-cancelled", correlation: correlation,
                        level: FailureLog.Level.Info, observations: pid, elapsedMs: clock.ElapsedMilliseconds);
                    return false;
                }

                var wait = WaitForSingleObject(thread, 250);
                if (wait == WAIT_OBJECT_0)
                {
                    if (GetExitCodeThread(thread, out result)) return true;
                    RecordWin32Failure($"{phase}-read-thread-exit", correlation, pid);
                    return false;
                }

                if (wait == WAIT_TIMEOUT) continue;
                if (wait == WAIT_FAILED) RecordWin32Failure($"{phase}-wait-thread", correlation, pid);
                else FailureLog.Write($"uu-fix.{phase}-wait-unexpected", correlation: correlation,
                    code: unchecked((int)wait), observations: pid, elapsedMs: clock.ElapsedMilliseconds);
                return false;
            }

            FailureLog.Write($"uu-fix.{phase}-wait-timeout", correlation: correlation, code: (int)WAIT_TIMEOUT,
                observations: pid, elapsedMs: clock.ElapsedMilliseconds);
            return false;
        }
        finally
        {
            if (!CloseHandle(thread)) RecordWin32Failure($"{phase}-close-thread", correlation, pid);
        }
    }

    private static int RecordWin32Failure(string stage, string correlation, int pid,
        FailureLog.Level level = FailureLog.Level.Error)
    {
        var code = Marshal.GetLastPInvokeError();
        FailureLog.Write($"uu-fix.{stage}", correlation: correlation, code: code, level: level, observations: pid);
        return code;
    }

    private static UuFixResult NativeLoadFailure(string stage, string detail, string correlation, int pid)
    {
        var code = RecordWin32Failure(stage, correlation, pid);
        return Fail(UuFixOutcome.InjectFailed, $"{detail}（Win32 {code}）", correlation);
    }

    private static UuFixResult Fail(UuFixOutcome outcome, string detail, string correlation) =>
        new() { Outcome = outcome, Detail = $"{detail}。诊断编号 {correlation}。" };

    /// <summary>
    /// 在目标进程的模块表里按**完整路径**找载荷基址。
    ///
    /// <p>不能按文件名找：开发版与安装版各有一份 <c>uu_session_fix.dll</c>，
    /// 先后注入时目标进程里会同时存在两个同名模块，按名字拿到的那份未必是刚加载的这份，
    /// 用它算偏移必然算错地址。路径对不上就退一步按「名字 + PE 时间戳」比对，
    /// 仍然对不上则视为失败 —— 宁可放弃，也不按可疑基址调用。</p>
    ///
    /// <p>也不能用 <c>GetExitCodeThread</c> 接 <c>LoadLibraryW</c> 的返回值：那个 API 只给
    /// 32 位，而 x64 的 HMODULE 是 64 位，高位被截断后算出的导出地址必然是野指针。</p>
    /// </summary>
    private static bool TryFindRemoteModule(int pid, string modulePath, string correlation, out IntPtr baseAddress)
    {
        const uint TH32CS_SNAPMODULE = 0x00000008;
        const uint TH32CS_SNAPMODULE32 = 0x00000010;
        var invalid = new IntPtr(-1);

        baseAddress = IntPtr.Zero;

        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
        if (snapshot == invalid || snapshot == IntPtr.Zero)
        {
            RecordWin32Failure("take-module-snapshot", correlation, pid);
            return false;
        }

        var fileName = System.IO.Path.GetFileName(modulePath);
        var candidates = new List<(string Name, string Path, IntPtr Base)>();

        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            if (!Module32FirstW(snapshot, ref entry))
            {
                var code = Marshal.GetLastPInvokeError();
                if (code != ERROR_NO_MORE_FILES)
                    FailureLog.Write("uu-fix.read-first-module", correlation: correlation, code: code, observations: pid);
                return false;
            }

            do
            {
                // 一次遍历把候选收齐：Toolhelp 的快照只能顺序走一遍
                if (string.Equals(entry.szExePath, modulePath, StringComparison.OrdinalIgnoreCase))
                {
                    baseAddress = entry.modBaseAddr;
                    return true;
                }

                if (string.Equals(entry.szModule, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((entry.szModule, entry.szExePath, entry.modBaseAddr));
                }
            }
            while (Module32NextW(snapshot, ref entry));

            var endCode = Marshal.GetLastPInvokeError();
            if (endCode != ERROR_NO_MORE_FILES)
                FailureLog.Write("uu-fix.read-next-module", correlation: correlation, code: endCode, observations: pid);
        }
        finally
        {
            if (!CloseHandle(snapshot)) RecordWin32Failure("close-module-snapshot", correlation, pid);
        }

        // 路径对不上（例如长短名差异）：退一步按「同名 + PE 时间戳一致」认。
        // 同名但时间戳不同，说明目标进程里加载的是**另一份**载荷 —— 宁可失败，
        // 也不能拿它的基址去加本地偏移。
        var localStamp = ReadLocalFilePeTimeStamp(modulePath, correlation, pid);
        if (localStamp == 0)
        {
            return false;
        }

        foreach (var candidate in candidates)
        {
            if (TryReadPeIdentity(IntPtr.Zero, candidate.Base, correlation, pid, out var stamp, out _) && stamp == localStamp)
            {
                baseAddress = candidate.Base;
                return true;
            }
        }

        return false;
    }

    /// <summary>按文件路径取 PE 时间戳（临时加载一份，读完立刻释放）。</summary>
    private static uint ReadLocalFilePeTimeStamp(string path, string correlation, int pid)
    {
        var module = LoadLibraryW(path);
        if (module == IntPtr.Zero)
        {
            RecordWin32Failure("load-local-payload-for-identity", correlation, pid);
            return 0;
        }

        try
        {
            return ReadLocalPeTimeStamp(module, correlation, pid);
        }
        finally
        {
            if (!FreeLibrary(module)) RecordWin32Failure("release-local-identity-payload", correlation, pid);
        }
    }

    /// <summary>
    /// 读某个模块的 PE 时间戳与映像大小。
    /// <paramref name="hProcess"/> 传 <see cref="IntPtr.Zero"/> 表示读当前进程。
    /// </summary>
    private static bool TryReadPeIdentity(IntPtr hProcess, IntPtr moduleBase, string correlation, int pid,
        out uint timeStamp, out uint sizeOfImage)
    {
        timeStamp = 0;
        sizeOfImage = 0;

        if (moduleBase == IntPtr.Zero)
        {
            FailureLog.Write("uu-fix.payload-identity-missing-module", correlation: correlation, observations: pid);
            return false;
        }

        var header = new byte[0x400];
        if (!TryReadMemory(hProcess, moduleBase, header, correlation, pid))
        {
            return false;
        }

        if (header[0] != (byte)'M' || header[1] != (byte)'Z')
        {
            FailureLog.Write("uu-fix.payload-invalid-dos-signature", correlation: correlation, observations: pid);
            return false;
        }

        var peOffset = BitConverter.ToInt32(header, 0x3C);
        if (peOffset <= 0 || peOffset > header.Length - 0x60)
        {
            FailureLog.Write("uu-fix.payload-invalid-pe-offset", correlation: correlation, observations: pid);
            return false;
        }

        if (header[peOffset] != (byte)'P' || header[peOffset + 1] != (byte)'E')
        {
            FailureLog.Write("uu-fix.payload-invalid-pe-signature", correlation: correlation, observations: pid);
            return false;
        }

        timeStamp = BitConverter.ToUInt32(header, peOffset + 8);
        sizeOfImage = BitConverter.ToUInt32(header, peOffset + 24 + 56);
        return true;
    }

    private static bool TryReadMemory(IntPtr hProcess, IntPtr address, byte[] buffer, string correlation, int pid)
    {
        if (hProcess == IntPtr.Zero)
        {
            Marshal.Copy(address, buffer, 0, buffer.Length);
            return true;
        }

        if (!ReadProcessMemory(hProcess, address, buffer, (IntPtr)buffer.Length, out var read))
        {
            RecordWin32Failure("read-payload-identity", correlation, pid);
            return false;
        }

        if (read.ToInt64() == buffer.Length) return true;
        FailureLog.Write("uu-fix.payload-identity-short-read", correlation: correlation,
            code: unchecked((int)read.ToInt64()), observations: pid);
        return false;
    }

    private static uint ReadLocalPeTimeStamp(IntPtr moduleBase, string correlation, int pid)
    {
        try
        {
            return TryReadPeIdentity(IntPtr.Zero, moduleBase, correlation, pid, out var stamp, out _) ? stamp : 0;
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.read-local-payload-identity", error, correlation, observations: pid);
            return 0;
        }
    }

    private static void KillServers(string correlation)
    {
        var processes = QueryProcesses(ServerProcessName, "uu-fix.enumerate-server-for-stop", correlation);
        if (processes is null) return;
        try
        {
            foreach (var process in processes)
            {
                int? pid = null;
                try
                {
                    pid = process.Id;
                    process.Kill();
                    FailureLog.Write("uu-fix.server-stop-requested", correlation: correlation, code: pid, level: FailureLog.Level.Info);
                }
                catch (Exception error)
                {
                    FailureLog.Write("uu-fix.stop-server", error, correlation, code: pid, level: FailureLog.Level.Warning);
                }
            }
        }
        finally { DisposeProcesses(processes, correlation); }
    }

    /// <summary>等服务重新拉起投屏进程，并返回它所在的会话 ID。</summary>
    private static async Task<(int? Session, bool Observed)> WaitForServerSessionAsync(CancellationToken cancellationToken, string correlation)
    {
        var clock = Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(20);
        var enumerateFailure = new FailureLog.RepeatedFailure("uu-fix.wait-server-enumeration", correlation: correlation);
        var sessionFailure = new FailureLog.RepeatedFailure("uu-fix.wait-server-session", correlation: correlation);
        var observed = false;
        try
        {
            while (clock.Elapsed < budget)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Process[]? processes = null;
                observed = false;
                try
                {
                    processes = Process.GetProcessesByName(ServerProcessName);
                    enumerateFailure.End(recovered: true);
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.uu-session-fix-service.wait-for-server-ses.db0a42ed", handledRoute: true);
                    enumerateFailure.Report(error);
                }

                if (processes is not null)
                {
                    try
                    {
                        if (processes.FirstOrDefault() is { } process)
                        {
                            await Task.Delay(700, cancellationToken).ConfigureAwait(false);
                            var session = process.SessionId;
                            sessionFailure.End(recovered: true);
                            FailureLog.Write("uu-fix.wait-server-observed", correlation: correlation, code: session,
                                level: FailureLog.Level.Info, elapsedMs: clock.ElapsedMilliseconds);
                            return (session, true);
                        }
                        observed = true;
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.uu-session-fix-service.wait-for-server-ses.ae97c28d", handledRoute: true);
                        sessionFailure.Report(error);
                    }
                    finally { DisposeProcesses(processes, correlation); }
                }
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
            FailureLog.Write(observed ? "uu-fix.wait-server-not-running" : "uu-fix.wait-server-unconfirmed",
                correlation: correlation, level: observed ? FailureLog.Level.Info : FailureLog.Level.Warning,
                elapsedMs: clock.ElapsedMilliseconds);
            return (null, observed);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write("uu-fix.wait-server-cancelled", error, correlation, level: FailureLog.Level.Info,
                elapsedMs: clock.ElapsedMilliseconds);
            return (null, false);
        }
        finally
        {
            enumerateFailure.End(recovered: false);
            sessionFailure.End(recovered: false);
        }
    }

    private static void EnableDebugPrivilege(string correlation, int pid)
    {
        var token = IntPtr.Zero;
        try
        {
            using var current = Process.GetCurrentProcess();
            if (!OpenProcessToken(current.Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
            {
                RecordWin32Failure("open-debug-token", correlation, pid, FailureLog.Level.Warning);
                return;
            }

            if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid))
            {
                RecordWin32Failure("lookup-debug-privilege", correlation, pid, FailureLog.Level.Warning);
                return;
            }

            var state = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            var adjusted = AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
            var code = Marshal.GetLastPInvokeError();
            if (!adjusted || code != 0)
                FailureLog.Write("uu-fix.adjust-debug-privilege", correlation: correlation, code: code,
                    level: FailureLog.Level.Warning, observations: pid);
        }
        catch (Exception error)
        {
            FailureLog.Write("uu-fix.probe-debug-privilege", error, correlation, level: FailureLog.Level.Warning, observations: pid);
        }
        finally
        {
            if (token != IntPtr.Zero && !CloseHandle(token)) RecordWin32Failure("close-debug-token", correlation, pid);
        }
    }

    // ---------------- Win32 ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32W entry);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, IntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, IntPtr stackSize,
        IntPtr start, IntPtr parameter, uint flags, out IntPtr threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    // GetProcAddress 只接受 ANSI 函数名（LPCSTR），这里必须是 CharSet.Ansi + ExactSpelling。
    // 之前写成 Unicode，它把 "LoadLibraryW" 当 UTF-16 读成 "L"，返回 0 且 GetLastError=127。
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TOKEN_PRIVILEGES newState, int length, IntPtr previous, IntPtr returnLength);
}
