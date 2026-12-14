// -*- coding: utf-8 -*-
// 外置 UI 看门狗入口。
//
// 用法：
//   Yomori.Watchdog.exe                常驻模式：监视主控端，假死就记录 + 抓 dump
//   Yomori.Watchdog.exe --once         单次模式：探测一次并打印结果（自检用）
//   Yomori.Watchdog.exe --pid <pid>    只监视指定 PID（调试用）
//
// 为什么不用进程内看门狗：见 HangProbe.cs 头部注释。三次漏报的结论是
// 「进程内线程监视进程内卡死不可靠」，必须独立进程。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Yomori.Services;

namespace Yomori.Watchdog;

public static class Program
{
    // ---------------- P/Invoke：找主控端窗口 ----------------

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>脱离控制台。常驻模式下调用，避免开机自启时弹出黑窗。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    // ---------------- P/Invoke：抓崩溃转储 ----------------

    /// <summary>Stack and module evidence; no full process memory.</summary>
    private const uint StackDumpFlags = 0x00001020; // ThreadInfo + unloaded modules; never full memory.
    private static bool _allowDump;
    private static Process? _parent;
    private static IntPtr _parentWindow;
    private static IntPtr _crashPacket;
    private static EventWaitHandle? _crashDone;
    private static WaitHandle[]? _signals;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DumpException
    {
        public uint ThreadId;
        public IntPtr Pointers;
        public int ClientPointers;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, UIntPtr size, out UIntPtr read);
    private static readonly string PrivateDumpDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "Diagnostics", "HangDumps");

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess,
        uint processId,
        IntPtr hFile,
        uint dumpType,
        IntPtr exceptionParam,
        IntPtr userStreamParam,
        IntPtr callbackParam);

    // ---------------- 参数 ----------------

    /// <summary>探测间隔。要明显大于一次正常 UI 卡顿（几十毫秒），避免误报。</summary>
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(3);

    /// <summary>单次探测超时。UI 健康时 WM_NULL 是微秒级的。</summary>
    private const int ProbeTimeoutMs = 3000;

    /// <summary>连续多少次假死才判定为真（防抖）。</summary>
    private const int FailuresBeforeReport = 2;

    /// <summary>已判定假死后，重复记录的间隔。</summary>
    private static readonly TimeSpan RereportInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 假死持续多久才抓转储。设成 90 秒：短于它可能只是瞬时卡顿，
    /// 而抓 dump 会让目标进程暂停更久，不能一发现就抓。
    /// </summary>
    private static readonly TimeSpan DumpAfter = TimeSpan.FromSeconds(90);

    /// <summary>两次抓 dump 的最小间隔，避免反复抓把磁盘写满。</summary>
    private static readonly TimeSpan DumpCooldown = TimeSpan.FromMinutes(10);

    /// <summary>主控端进程名（不含扩展名）。</summary>
    private const string TargetProcessName = "Yomori";

    /// <summary>本看门狗的数据目录（与 agent 平级）。
    ///
    /// 🔑 <b>不能写到 exe 同级的 logs\</b>（2026-10-16 实测踩过）：
    /// 安装目录 <c>C:\Program Files\Yomori</c> 只给 Administrators 写权限，
    /// 而本看门狗 manifest 是 asInvoker（标准用户）—— 写进去会静默失败，
    /// 日志一行都留不下。（主控端能写是因为它自己就是管理员进程。）
    /// ProgramData 已验证标准用户可写，且 agent 的日志也在这里。
    /// </summary>
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Yomori", "watchdog");

    /// <summary>本看门狗自己的日志文件名。</summary>
    private const string WatchdogLogName = "watchdog.log";

    /// <summary>当前被监视的 PID（日志与 dump 目录要按它定位）。</summary>
    private static int? _currentPid;

    private static IntPtr _currentWindow;
    private static readonly HangObservation Observation = new(FailuresBeforeReport, RereportInterval);
    private static long? _lastDumpAt;
    private static bool _dumpTaken;

    /// <summary>常驻模式是否已脱离控制台（只做一次）。</summary>
    private static bool _consoleDetached;

    public static int Main(string[] args)
    {
        var stage = "watchdog.initialize";

        try
        {
            FailureLog.Configure(DataDir);
            Console.OutputEncoding = Encoding.UTF8;
            if (args is ["--own-window", var pidText, var startText, var hwndText, var token, var packetText])
            {
                if (!int.TryParse(pidText, out var pid) || pid <= 0 || !long.TryParse(startText, out var start)
                    || !long.TryParse(hwndText, out var hwnd) || hwnd == 0 || !Guid.TryParseExact(token, "N", out _)
                    || !long.TryParse(packetText, out var packet) || packet <= 0)
                {
                    FailureLog.Write("watchdog.invalid-owner-arguments", code: pid > 0 ? pid : null);
                    return 2;
                }
                _currentPid = pid;
                stage = "watchdog.open-owner-process";
                using var parent = Process.GetProcessById(pid);
                var window = new IntPtr(hwnd);
                stage = "watchdog.verify-owner";
                var windowThread = GetWindowThreadProcessId(window, out var owner);
                if (windowThread == 0)
                {
                    FailureLog.Write("watchdog.owner-window-unavailable", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()), code: pid);
                    return 2;
                }
                if (owner != pid || parent.StartTime.ToUniversalTime().ToFileTimeUtc() != start
                    || !parent.ProcessName.Equals(TargetProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    FailureLog.Write("watchdog.owner-identity-mismatch", code: pid);
                    return 2;
                }
                // Hold the original process handle for the entire watch, even if the numeric PID is reused.
                _ = parent.Handle;
                stage = "watchdog.open-stop-signal";
                using var stop = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.stop");
                stage = "watchdog.open-dump-request";
                using var request = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.request");
                stage = "watchdog.open-dump-completion";
                using var done = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.done");
                _parent = parent;
                _parentWindow = window;
                _crashPacket = new IntPtr(packet);
                _crashDone = done;
                _signals = [stop, request];
                _allowDump = true;
                stage = "watchdog.publish-ready";
                Console.WriteLine("ready");
                Console.Out.Flush();
                FailureLog.Write("watchdog.owner-ready", code: pid, level: FailureLog.Level.Info);
                stage = "watchdog.run";
                return RunLoop(pid);
            }
            if (args.Contains("--own-window", StringComparer.OrdinalIgnoreCase))
            {
                FailureLog.Write("watchdog.invalid-owner-arguments");
                return 2;
            }
            stage = "watchdog.run";
            if (args is ["--dump-self-test"]) return DumpSelfTest();
            if (args is ["--dump-self-test-child"]) { Console.WriteLine("ready"); Console.ReadLine(); return 0; }
            var once = args.Contains("--once", StringComparer.OrdinalIgnoreCase);
            var forcedPid = ReadIntArg(args, "--pid");
            if (args.Contains("--pid", StringComparer.OrdinalIgnoreCase) && forcedPid is not > 0)
            {
                FailureLog.Write("watchdog.invalid-target-pid", code: forcedPid);
                return 2;
            }
            return once ? RunOnce(forcedPid) : RunLoop(forcedPid);
        }
        catch (Exception ex)
        {
            // 看门狗自己绝不能无声无息地死掉
            FailureLog.Write(stage, ex, code: _currentPid);
            try { Console.Error.WriteLine("看门狗异常退出：" + ex); }
            catch (Exception error) { FailureLog.Write("watchdog.write-error-console", error, code: _currentPid); }
            return 1;
        }
        finally
        {
            FailureLog.FlushPending(force: true, waitForWriter: false);
        }
    }

    // ---------------- 单次模式（自检） ----------------

    private static int RunOnce(int? forcedPid)
    {
        var target = FindTarget(forcedPid);
        if (target is null)
        {
            FailureLog.Write("watchdog.once-target-missing", code: forcedPid, level: FailureLog.Level.Warning);
            Console.WriteLine("未找到主控端进程（" + TargetProcessName + ".exe，可见窗口）。");
            return 2;
        }

        Console.WriteLine("目标 PID=" + target.Value.Pid + " HWND=" + target.Value.Hwnd.ToInt64());

        var result = HangProbe.Probe(target.Value.Hwnd, ProbeTimeoutMs);
        Console.WriteLine($"探测结果 = {result.Result}，Win32={result.NativeError}");

        if (result.Result == HangProbe.ProbeResult.Hung)
        {
            FailureLog.Write("watchdog.once-window-unresponsive", code: result.NativeError,
                level: FailureLog.Level.Warning, observations: target.Value.Pid);
            var snapshot = HangProbe.CaptureThreads(target.Value.Pid);
            Console.WriteLine(snapshot.Threads is { } threads
                ? HangProbe.FormatThreads(threads)
                : $"线程快照失败（{snapshot.Failure}，值={snapshot.Code}）。");
            if (snapshot.Threads is null) LogSnapshotFailure(snapshot, target.Value.Pid);
        }
        else if (result.Result == HangProbe.ProbeResult.WindowGone)
            FailureLog.Write("watchdog.once-window-gone", code: result.NativeError, observations: target.Value.Pid);

        return result.Result == HangProbe.ProbeResult.Hung ? 1 : result.Result == HangProbe.ProbeResult.WindowGone ? 2 : 0;
    }

    // ---------------- 常驻模式 ----------------

    private static int RunLoop(int? forcedPid)
    {
        // 🔑 脱离控制台（2026-10-16 实测踩过）：本工程 OutputType=Exe，
        // 进程一启动就会附加一个控制台窗口（实测到 ConsoleWindowClass 类的顶层窗口）。
        // 看门狗是开机自启、常驻后台的，不该弹黑窗扰人。
        // 保留 Exe 以支持 --once 的控制台输出。
        if (!_consoleDetached)
        {
            try
            {
                if (!FreeConsole()) FailureLog.Write("watchdog.detach-console", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            }
            catch (Exception error) { FailureLog.Write("watchdog.detach-console", error); }
            _consoleDetached = true;
        }

        Log("外置 UI 看门狗启动（pid=" + Environment.ProcessId
            + "，间隔 " + ProbeInterval.TotalSeconds + "s，超时 " + ProbeTimeoutMs + "ms"
            + "，连续 " + FailuresBeforeReport + " 次判定，" + (_allowDump ? $"假死 {DumpAfter.TotalSeconds}s 后抓小型转储" : "不采集内存转储") + "）");

        var targetFailure = new FailureLog.RepeatedFailure("watchdog.find-target");
        var probeFailure = new FailureLog.RepeatedFailure("watchdog.probe-window");
        try
        {
            while (true)
            {
                try
                {
                    if (_signals is { } signals)
                    {
                        var signaled = WaitHandle.WaitAny(signals, ProbeInterval);
                        if (signaled == 0)
                        {
                            FailureLog.Write("watchdog.stop-signal", correlation: Observation.Id, code: _currentPid,
                                level: FailureLog.Level.Info);
                            return 0;
                        }
                        if (signaled == 1)
                        {
                            var id = Guid.NewGuid().ToString("N")[..12];
                            try { TryCaptureDump(_parent!.Id, fatal: true, correlation: id); }
                            finally
                            {
                                try
                                {
                                    if (!_crashDone!.Set()) FailureLog.Write("watchdog.acknowledge-dump", correlation: id, code: _currentPid);
                                }
                                catch (Exception error) { FailureLog.Write("watchdog.acknowledge-dump", error, id, _currentPid); }
                            }
                            return 0;
                        }
                    }
                    else Thread.Sleep(ProbeInterval);
                }
                catch (ThreadInterruptedException error)
                {
                    FailureLog.Write("watchdog.wait-interrupted", error, Observation.Id, _currentPid);
                    continue;
                }
                catch (Exception error)
                {
                    FailureLog.Write("watchdog.wait-signals", error, Observation.Id, _currentPid);
                    return 1;
                }
                FailureLog.FlushPending(waitForWriter: false);

                (int Pid, IntPtr Hwnd)? target;
                try
                {
                    if (_parent is { } ownerProcess)
                    {
                        if (ownerProcess.HasExited)
                        {
                            EndTarget();
                            FailureLog.Write("watchdog.owner-exited", code: ownerProcess.Id, level: FailureLog.Level.Info);
                            return 0;
                        }
                        var thread = GetWindowThreadProcessId(_parentWindow, out var ownerPid);
                        if (thread == 0 || ownerPid != ownerProcess.Id)
                        {
                            var native = thread == 0 ? Marshal.GetLastPInvokeError() : 0;
                            EndTarget(native);
                            FailureLog.Write("watchdog.owner-window-ended", code: ownerProcess.Id,
                                level: FailureLog.Level.Info, observations: native);
                            return 0;
                        }
                        target = (ownerProcess.Id, _parentWindow);
                    }
                    else target = FindTarget(forcedPid);
                    targetFailure.End(recovered: true);
                }
                catch (Exception error)
                {
                    targetFailure.Report(error, Observation.Id);
                    continue;
                }

                if (target is not { } window)
                {
                    EndTarget();
                    continue;
                }
                if (_currentPid != window.Pid || _currentWindow != window.Hwnd)
                {
                    EndTarget();
                    _currentPid = window.Pid;
                    _currentWindow = window.Hwnd;
                }

                HangProbe.ProbeObservation sample;
                try
                {
                    sample = HangProbe.Probe(window.Hwnd, ProbeTimeoutMs);
                    probeFailure.End(recovered: true);
                }
                catch (Exception error)
                {
                    probeFailure.Report(error, Observation.Id);
                    continue;
                }

                var now = Stopwatch.GetTimestamp();
                if (Observation.Observe(sample, now) is { } change) ReportHang(change, window.Pid);
                if (sample.Result == HangProbe.ProbeResult.WindowGone)
                {
                    EndTarget();
                    continue;
                }
                if (sample.Result == HangProbe.ProbeResult.Alive) _dumpTaken = false;

                if (_allowDump && !_dumpTaken && Observation.Id is { } hang && Observation.Duration(now) >= DumpAfter
                    && (_lastDumpAt is not { } last || Stopwatch.GetElapsedTime(last, now) >= DumpCooldown))
                {
                    _dumpTaken = true;
                    _lastDumpAt = now;
                    TryCaptureDump(window.Pid, correlation: hang);
                }
            }
        }
        finally
        {
            targetFailure.End(recovered: false);
            probeFailure.End(recovered: false);
        }
    }

    private static void EndTarget(int nativeError = 0)
    {
        var ended = Observation.Observe(new(HangProbe.ProbeResult.WindowGone, nativeError), Stopwatch.GetTimestamp());
        if (_currentPid is { } pid && ended is { } change) ReportHang(change, pid);
        _currentPid = null;
        _currentWindow = IntPtr.Zero;
        _dumpTaken = false;
    }

    private static void ReportHang(HangObservation.Change change, int pid)
    {
        var isHung = change.Stage is "detected" or "ongoing";
        var error = change.NativeError == 0 ? null : new System.ComponentModel.Win32Exception(change.NativeError);
        FailureLog.Write("watchdog.hang-" + change.Stage, error, change.Id, pid,
            isHung ? FailureLog.Level.Warning : FailureLog.Level.Info, change.Failures, change.ElapsedMs);
        var duration = FormatDuration(TimeSpan.FromMilliseconds(change.ElapsedMs));
        var message = change.Stage switch
        {
            "detected" => $"UI 线程无响应（假死）：连续 {change.Failures} 次探测失败，pid={pid}，Win32={change.NativeError}。",
            "ongoing" => $"UI 线程仍无响应（已持续 {duration}，pid={pid}）。",
            "recovered" => $"UI 线程无响应已恢复（本次持续 {duration}，pid={pid}）。",
            _ => $"UI 线程无响应观察结束：目标窗口消失，历时 {duration}，pid={pid}。",
        };
        Log($"{message} 诊断编号 {change.Id}。");
        if (isHung) WriteThreadSnapshot(pid, change.Id);
    }

    private static void WriteThreadSnapshot(int pid, string correlation)
    {
        try
        {
            var snapshot = HangProbe.CaptureThreads(pid);
            if (snapshot.Threads is { } threads) Log(HangProbe.FormatThreads(threads));
            else LogSnapshotFailure(snapshot, pid, correlation);
        }
        catch (Exception ex)
        {
            FailureLog.Write("watchdog.capture-threads", ex, correlation, pid);
        }
    }

    private static void LogSnapshotFailure(HangProbe.ThreadCapture snapshot, int pid, string? correlation = null)
    {
        FailureLog.Write("watchdog.threads-" + snapshot.Failure, correlation: correlation,
            code: snapshot.Code ?? pid, observations: snapshot.Count);
        Log($"  线程快照失败（{snapshot.Failure}，值={snapshot.Code}，pid={pid}）。");
    }

    private static void TryCaptureDump(int pid, bool fatal = false, string? correlation = null)
    {
        try
        {
            if (_parent is not { HasExited: false } parent || parent.Id != pid)
            {
                FailureLog.Write("watchdog.dump-target-unavailable", correlation: correlation, code: pid);
                return;
            }
            for (DirectoryInfo? directory = new(PrivateDumpDir); directory is not null; directory = directory.Parent)
                if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("转储目录不能经过重解析点。");
            Directory.CreateDirectory(PrivateDumpDir);

            // Serialize the per-user limit across Windows sessions. The lock has no content and
            // is released by the OS even if the helper exits unexpectedly.
            var quotaLock = Path.Combine(PrivateDumpDir, ".quota.lock");
            if (File.Exists(quotaLock) && File.GetAttributes(quotaLock).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("配额锁不能是重解析点。");
            using var quota = new FileStream(quotaLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // Never remove a user's existing captures. Stop collecting when the local quota is full.
            var existing = new DirectoryInfo(PrivateDumpDir).EnumerateFiles("*.dmp")
                .Where(item => item.Name.StartsWith("hang-", StringComparison.OrdinalIgnoreCase) || item.Name.StartsWith("crash-", StringComparison.OrdinalIgnoreCase)).Take(4).ToArray();
            if (existing.Length >= 4 || existing.Sum(file => file.Length) > 48L * 1024 * 1024)
            {
                FailureLog.Write("watchdog.dump-quota", correlation: correlation, code: pid, level: FailureLog.Level.Warning, observations: existing.Length);
                Log($"  转储跳过：本地配额已满，pid={pid}。");
                return;
            }
            var dumpId = correlation ?? Guid.NewGuid().ToString("N");
            var fileName = $"{(fatal ? "crash" : "hang")}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{pid}-{dumpId}.dmp";
            var context = fatal ? ReadFaultContext(parent, _crashPacket, correlation) : null;
            var destination = Path.Combine(PrivateDumpDir, fileName);
            try { CaptureStackDump(parent, destination, context); }
            catch (System.ComponentModel.Win32Exception error) when (context.HasValue && !parent.HasExited)
            {
                // If the runtime did not preserve usable exception pointers, the stacks still have diagnostic value.
                FailureLog.Write("watchdog.dump-context-rejected", error, correlation, pid, FailureLog.Level.Warning);
                Log($"  带异常上下文的转储失败，pid={pid}，Win32=0x{error.NativeErrorCode:X8}，重试线程栈转储。");
                context = null;
                CaptureStackDump(parent, destination);
            }
            FailureLog.Write(fatal ? "watchdog.crash-dump-saved" : "watchdog.hang-dump-saved", correlation: correlation,
                code: pid, level: FailureLog.Level.Info);
            Log($"  已保存小型{(fatal ? "崩溃" : "假死")}转储，pid={pid}。" +
                (fatal && context is null ? "未取得原生异常上下文。" : ""));
        }
        catch (Exception ex)
        {
            FailureLog.Write("watchdog.capture-dump", ex, correlation, pid);
            Log($"  小型转储失败，pid={pid}，HRESULT=0x{ex.HResult:X8}。");
        }
    }

    private static DumpException? ReadFaultContext(Process target, IntPtr packet, string? correlation)
    {
        var bytes = new byte[12];
        if (!ReadProcessMemory(target.Handle, packet, bytes, (UIntPtr)12, out var count))
        {
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            FailureLog.Write("watchdog.read-fault-context", error, correlation, target.Id, FailureLog.Level.Warning);
            Log($"  读取崩溃上下文失败，pid={target.Id}，Win32=0x{error.NativeErrorCode:X8}。");
            return null;
        }
        if (count.ToUInt64() != 12)
        {
            FailureLog.Write("watchdog.read-fault-context-short", correlation: correlation, code: target.Id, level: FailureLog.Level.Warning,
                observations: (int)count.ToUInt64());
            Log($"  崩溃上下文读取不完整，pid={target.Id}，读取 {count.ToUInt64()} 字节。");
            return null;
        }
        var pointer = BitConverter.ToInt64(bytes, 0);
        var thread = BitConverter.ToUInt32(bytes, 8);
        if (pointer <= 0 || thread == 0)
        {
            FailureLog.Write("watchdog.fault-context-unavailable", correlation: correlation, code: target.Id, level: FailureLog.Level.Info);
            return null;
        }
        return new DumpException { ThreadId = thread, Pointers = new IntPtr(pointer), ClientPointers = 1 };
    }

    private static unsafe void CaptureStackDump(Process target, string path, DumpException? exception = null)
    {
        // The caller holds the original process open; use its exact handle rather than reopening by PID.
        const long maxBytes = 16L * 1024 * 1024;
        var temp = path + ".part";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var fault = exception.GetValueOrDefault();
                var context = exception.HasValue ? new IntPtr(&fault) : IntPtr.Zero;
                if (!MiniDumpWriteDump(target.Handle, (uint)target.Id, file.SafeFileHandle.DangerousGetHandle(),
                    StackDumpFlags, context, IntPtr.Zero, IntPtr.Zero))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                if (file.Length > maxBytes) throw new IOException("小型转储超过 16 MiB。");
            }
            File.Move(temp, path);
        }
        finally { TryDelete(temp); }
    }

    private static int DumpSelfTest()
    {
        // Exercise the real out-of-process capture without touching a running Yomori or the user's dump directory.
        var path = Path.Combine(Path.GetTempPath(), $"yomori-test-{Guid.NewGuid():N}.dmp");
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("未找到测试宿主。");
        var info = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Yomori.Watchdog.dll"));
        info.ArgumentList.Add("--dump-self-test-child");
        using var child = Process.Start(info) ?? throw new InvalidOperationException("启动转储测试子进程失败。");
        try
        {
            if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() != "ready") return 3;
            CaptureStackDump(child, path);
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadUInt32() != 0x504D444D) return 4; // MDMP
            _ = reader.ReadUInt32();
            var count = reader.ReadUInt32();
            var table = reader.ReadUInt32();
            if (count is 0 or > 4096 || table + 12L * count > reader.BaseStream.Length) return 5;
            reader.BaseStream.Position = table;
            var streams = new HashSet<uint>();
            for (var i = 0; i < count; i++)
            {
                var type = reader.ReadUInt32();
                var size = reader.ReadUInt32();
                var offset = reader.ReadUInt32();
                if (size > 0 && (long)offset + size <= reader.BaseStream.Length) streams.Add(type);
            }
            if (!streams.Contains(3) || !streams.Contains(4) || streams.Contains(9)) return 6; // threads, modules, no Memory64
            Console.WriteLine($"PASS: {reader.BaseStream.Length} bytes; thread and module streams, no full memory stream.");
            return 0;
        }
        finally
        {
            try { child.StandardInput.Close(); if (!child.WaitForExit(3000)) child.Kill(); }
            catch (Exception error) { FailureLog.Write("watchdog.stop-dump-test-child", error); }
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error)
        {
            FailureLog.Write("watchdog.delete-dump-file", error, level: FailureLog.Level.Warning);
        }
    }

    // ---------------- 目标查找 ----------------

    /// <summary>
    /// 找主控端进程的主窗口。要求：进程名匹配 + 顶层窗口 + 可见。
    /// 这样能天然排掉 --rdp-agent（无窗口）和本看门狗自己。
    /// </summary>
    private static (int Pid, IntPtr Hwnd)? FindTarget(int? forcedPid)
    {
        if (forcedPid is int pid)
        {
            var hwnd = MainWindowOf(pid);
            return hwnd == IntPtr.Zero ? null : (pid, hwnd);
        }

        var found = new List<(int Pid, IntPtr Hwnd)>();

        bool Callback(IntPtr hWnd, IntPtr _)
        {
            if (!IsWindowVisible(hWnd))
            {
                return true;
            }

            GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid == 0 || windowPid == Environment.ProcessId)
            {
                return true;
            }

            string name;
            try
            {
                using var process = Process.GetProcessById((int)windowPid);
                name = process.ProcessName;
            }
            catch (ArgumentException)
            {
                return true; // 枚举期间进程退出。
            }
            catch (Exception error)
            {
                FailureLog.Write("watchdog.read-window-process", error, code: (int)windowPid);
                return true;
            }

            if (string.Equals(name, TargetProcessName, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(((int)windowPid, hWnd));
            }

            return true;
        }

        if (!EnumWindows(Callback, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());

        if (found.Count == 0)
        {
            return null;
        }

        // 多个主窗口时取 PID 最小的那个，保证行为确定
        found.Sort(static (a, b) => a.Pid.CompareTo(b.Pid));
        return found[0];
    }

    private static IntPtr MainWindowOf(int pid)
    {
        IntPtr result = IntPtr.Zero;

        bool Callback(IntPtr hWnd, IntPtr _)
        {
            if (!IsWindowVisible(hWnd))
            {
                return true;
            }

            GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid == pid)
            {
                result = hWnd;
                return false;
            }

            return true;
        }

        // Callback returns false on a match. A false return without a match is an enumeration failure.
        if (!EnumWindows(Callback, IntPtr.Zero) && result == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return result;
    }

    // ---------------- 日志 ----------------

    private static void Log(string message)
    {
        var line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
            + "] " + message;

        try
        {
            Directory.CreateDirectory(DataDir);
            WatchdogLog.Append(Path.Combine(DataDir, WatchdogLogName), line, _currentPid);
        }
        catch (Exception ex)
        {
            FailureLog.Write("watchdog.write-log", ex, code: _currentPid);
            FailureLog.WriteEmergencyBusinessLine(line);
        }

        if (!_consoleDetached)
        {
            try { Console.WriteLine(line); }
            catch (Exception error) { FailureLog.Write("watchdog.write-console", error, code: _currentPid); }
        }
    }

    private static int? ReadIntArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[i + 1], out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}",
                (int)span.TotalHours, span.Minutes, span.Seconds);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0}分{1:00}秒", span.Minutes, span.Seconds);
    }
}
