// -*- coding: utf-8 -*-
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Yomori.Services;

/// <summary>
/// 统一进程监控抽象，让普通子进程与 ShellExecuteEx(runas) 提权进程可以沿用同一套监控逻辑。
/// </summary>
public interface IMonitoredProcess : IDisposable
{
    int Pid { get; }

    /// <summary>返回退出码；仍在运行则返回 null。</summary>
    int? Poll();

    /// <summary>等待指定毫秒；已退出返回 true。</summary>
    bool Wait(int milliseconds);

    void Terminate();

    void Terminate(string? correlation) => Terminate();
}

public sealed class ManagedProcessAdapter : IMonitoredProcess
{
    private readonly object _gate = new();
    private Process? _process;
    private readonly int _pid;

    public ManagedProcessAdapter(Process process)
    {
        _process = process;
        _pid = process.Id;
    }

    public int Pid => _pid;

    public int? Poll()
    {
        lock (_gate)
        {
            if (_process is null)
            {
                return null;
            }

            if (_process.HasExited)
            {
                return _process.ExitCode;
            }
        }

        return null;
    }

    public bool Wait(int milliseconds)
    {
        var remaining = milliseconds;
        while (true)
        {
            if (Poll() is not null)
            {
                return true;
            }

            if (remaining <= 0)
            {
                return false;
            }

            var slice = Math.Min(100, remaining);
            lock (_gate)
            {
                if (_process is null)
                {
                    return false;
                }

                if (_process.WaitForExit(slice))
                {
                    return true;
                }
            }

            remaining -= slice;
        }
    }

    public void Terminate() => Terminate(null);

    public void Terminate(string? correlation)
    {
        try
        {
            lock (_gate)
            {
                if (_process is null || _process.HasExited)
                {
                    return;
                }

                _process.Kill(entireProcessTree: true);
            }

            if (!Wait(5000)) FailureLog.Write("process.terminate-wait-timeout", correlation: correlation, code: _pid, elapsedMs: 5000);
        }
        catch (Exception error)
        {
            FailureLog.Write("process.terminate-managed", error, correlation, _pid);
        }
    }

    public void Dispose()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }

        process?.Dispose();
    }
}

/// <summary>监控通过 ShellExecuteEx 或 OpenProcess 取得的进程句柄。</summary>
public sealed class ElevatedProcessAdapter : IMonitoredProcess
{
    private readonly object _gate = new();
    private readonly FailureLog.RepeatedFailure _waitFailure;
    private IntPtr _handle;
    private int? _exitCode;

    public ElevatedProcessAdapter(IntPtr handle, int pid)
    {
        _handle = handle;
        Pid = pid;
        _waitFailure = new FailureLog.RepeatedFailure("process.monitor-wait", pid);
    }

    public int Pid { get; }

    public int? Poll()
    {
        lock (_gate)
        {
            if (_exitCode is not null)
            {
                return _exitCode;
            }

            if (_handle == IntPtr.Zero)
            {
                return null;
            }

            WaitLocked(0);
            return _exitCode;
        }
    }

    public bool Wait(int milliseconds)
    {
        var remaining = milliseconds;
        var step = 100;
        while (true)
        {
            var slice = Math.Clamp(remaining, 0, step);
            lock (_gate)
            {
                if (_exitCode is not null) return true;
                if (_handle == IntPtr.Zero) return false;
                var result = WaitLocked((uint)slice);
                if (result == NativeMethods.WaitObject0) return true;
                if (result != NativeMethods.WaitTimeout || remaining <= 0) return false;
            }
            remaining -= slice;
        }
    }

    private uint WaitLocked(uint milliseconds)
    {
        const uint WaitFailed = uint.MaxValue;
        var result = NativeMethods.WaitForSingleObject(_handle, milliseconds);
        if (result == WaitFailed)
        {
            var error = Marshal.GetLastPInvokeError();
            _waitFailure.Report(new Win32Exception(error));
        }
        else if (result == NativeMethods.WaitTimeout || result == NativeMethods.WaitObject0)
        {
            _waitFailure.End(recovered: true);
            if (result == NativeMethods.WaitObject0)
            {
                if (NativeMethods.GetExitCodeProcess(_handle, out var code)) _exitCode = unchecked((int)code);
                else
                {
                    var error = Marshal.GetLastPInvokeError();
                    FailureLog.Write("process.monitor-exit-code", new Win32Exception(error), code: Pid);
                    _exitCode = -1;
                }
            }
        }
        else
        {
            _waitFailure.Report(new ExternalException("Unexpected process wait status.", unchecked((int)result)));
        }
        return result;
    }

    public void Terminate() => Terminate(null);

    public void Terminate(string? correlation)
    {
        var id = correlation ?? Guid.NewGuid().ToString("N");
        try
        {
            if (Pid > 0 && Poll() is null)
            {
                var result = ProcessHelper.TerminatePidTree(Pid, id);
                if (result.Ok) return;
                FailureLog.Write("process.terminate-elevated-tree", correlation: id, code: Pid);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("process.terminate-elevated-tree", error, id, Pid);
        }

        lock (_gate)
        {
            if (_handle != IntPtr.Zero && _exitCode is null)
            {
                if (!NativeMethods.TerminateProcess(_handle, 1))
                {
                    var error = Marshal.GetLastPInvokeError();
                    FailureLog.Write("process.terminate-elevated-handle", new Win32Exception(error), id, Pid);
                }
            }
        }
    }

    public void Dispose()
    {
        IntPtr handle;
        lock (_gate)
        {
            handle = _handle;
            _handle = IntPtr.Zero;
            _waitFailure.End(recovered: false);
        }

        if (handle != IntPtr.Zero && !NativeMethods.CloseHandle(handle))
        {
            var error = Marshal.GetLastPInvokeError();
            FailureLog.Write("process.monitor-close", new Win32Exception(error), code: Pid);
        }
    }
}

public static class ProcessLauncher
{
    /// <summary>
    /// 启动子进程。若目标带 requireAdministrator 清单（WinError 740），
    /// 自动改用 ShellExecuteEx(runas) 弹出 UAC，而不是让用户手动右键管理员启动。
    ///
    /// 注意：这里【不能】加 CreateNoWindow —— 与 Python 原版对齐。
    /// 被启动的 .exe / .bat 会自己弹出控制台窗口，这正是用户想在目标会话屏幕上看到的效果。
    /// （内部工具调用如 tasklist / powershell 仍应隐藏，见 ProcessHelper.RunHidden。）
    /// </summary>
    public static IMonitoredProcess Start(string fileName, string arguments, string workingDirectory, bool requireElevation = false) =>
        Start(fileName, arguments, workingDirectory, requireElevation, null);

    internal static IMonitoredProcess Start(string fileName, string arguments, string workingDirectory, bool requireElevation, string? correlation)
    {
        if (requireElevation)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return StartElevated(fileName, arguments, workingDirectory, correlation);
        }

        try
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = false,
            };

            var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException("进程启动返回空句柄。");
            }

            return new ManagedProcessAdapter(process);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            FailureLog.Write("process.launch-requires-elevation", ex, correlation, level: FailureLog.Level.Warning);
            return StartElevated(fileName, arguments, workingDirectory, correlation);
        }
    }

    internal static IMonitoredProcess? FindStartedChild(int parentPid, string imagePath, long launchedAt, uint sessionId,
        string? correlation = null, Action<string, int, int>? report = null)
    {
        var fileName = Path.GetFileName(imagePath);
        Action<string, Exception>? snapshotReport = report is null ? null : (stage, error) =>
            report(stage, parentPid, (error as Win32Exception)?.NativeErrorCode ?? error.HResult);
        var snapshot = ProcessHelper.SnapshotProcesses(out _, correlation, snapshotReport);
        var observedAt = DateTime.UtcNow.ToFileTimeUtc();
        foreach (var item in snapshot)
        {
            if (item.ParentPid != parentPid || !string.Equals(item.Name, fileName, StringComparison.OrdinalIgnoreCase)) continue;
            var child = OpenStartedProcess((uint)item.Pid, launchedAt, observedAt, sessionId,
                image => string.Equals(image, imagePath, StringComparison.OrdinalIgnoreCase), expectedChild: true, report: report);
            if (child is not null) return child;
        }
        return null;
    }

    internal static IMonitoredProcess? OpenStartedProcess(uint pid, long launchedAt, long observedAt, uint sessionId,
        Func<string, bool> matchesImage, bool expectedChild = false, Action<string, int, int>? report = null)
    {
        const uint queryAndWait = 0x1000 | 0x00100000;
        const int ErrorInvalidParameter = 87;
        var handle = NativeMethods.OpenProcess(queryAndWait, 0, pid);
        if (handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            if ((expectedChild || report is not null) && error != ErrorInvalidParameter)
                Report("process.attach-open", error);
            return null;
        }
        try
        {
            if (!NativeMethods.GetProcessTimes(handle, out var created, out _, out _, out _))
            {
                var error = Marshal.GetLastPInvokeError();
                Report("process.attach-query-time", error);
                return null;
            }
            if (created < launchedAt || created > observedAt) return null;
            if (!NativeMethods.ProcessIdToSessionId(pid, out var session))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != ErrorInvalidParameter)
                    Report("process.attach-query-session", error);
                return null;
            }
            if (session != sessionId) return null;
            var actualImage = new StringBuilder(32768);
            var length = (uint)actualImage.Capacity;
            if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, actualImage, ref length))
            {
                var error = Marshal.GetLastPInvokeError();
                Report("process.attach-query-image", error);
                return null;
            }
            if (!matchesImage(actualImage.ToString())) return null;
            var process = new ElevatedProcessAdapter(handle, (int)pid);
            handle = IntPtr.Zero;
            return process;
        }
        finally
        {
            if (handle != IntPtr.Zero && !NativeMethods.CloseHandle(handle))
                Report("process.attach-close", Marshal.GetLastPInvokeError());
        }

        void Report(string stage, int error)
        {
            var target = unchecked((int)pid);
            if (report is not null) report(stage, target, error);
            else FailureLog.Write(stage, new Win32Exception(error), code: target);
        }
    }

    /// <summary>拆分后的完整命令行提权启动。</summary>
    public static IMonitoredProcess StartElevated(string fileName, string arguments, string workingDirectory) =>
        StartElevated(fileName, arguments, workingDirectory, null);

    private static IMonitoredProcess StartElevated(string fileName, string arguments, string workingDirectory, string? correlation)
    {
        var info = new NativeMethods.ShellExecuteInfoW
        {
            cbSize = Marshal.SizeOf<NativeMethods.ShellExecuteInfoW>(),
            fMask = NativeMethods.SeeMaskNoCloseProcess,
            hwnd = IntPtr.Zero,
            lpVerb = "runas",
            lpFile = fileName,
            lpParameters = arguments,
            lpDirectory = workingDirectory,
            nShow = NativeMethods.SwShowNormal,
        };

        if (!NativeMethods.ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastWin32Error();
            var failure = new Win32Exception(error);
            if (error == 1223)
            {
                FailureLog.Write("process.launch-elevation-canceled", failure, correlation, level: FailureLog.Level.Info);
                throw new InvalidOperationException("用户取消了 UAC 管理员权限确认。", failure);
            }

            FailureLog.Write("process.launch-elevated", failure, correlation);
            throw failure;
        }

        if (info.hProcess == IntPtr.Zero)
        {
            FailureLog.Write("process.launch-elevated-no-handle", correlation: correlation);
            throw new InvalidOperationException("提权启动后无法取得可监控的进程句柄。");
        }
        var pid = NativeMethods.GetProcessId(info.hProcess);
        if (pid == 0)
        {
            var failure = new Win32Exception(Marshal.GetLastPInvokeError());
            FailureLog.Write("process.launch-elevated-read-id", failure, correlation);
            if (!NativeMethods.CloseHandle(info.hProcess))
                FailureLog.Write("process.launch-elevated-close", new Win32Exception(Marshal.GetLastPInvokeError()), correlation);
            throw new InvalidOperationException("提权启动后无法取得可监控的进程 ID。", failure);
        }
        return new ElevatedProcessAdapter(info.hProcess, (int)pid);
    }
}
