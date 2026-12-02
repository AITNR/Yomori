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

namespace Yomori.Watchdog;

public static class Program
{
    // ---------------- P/Invoke：找主控端窗口 ----------------

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>脱离控制台。常驻模式下调用，避免开机自启时弹出黑窗。</summary>
    [DllImport("kernel32.dll")]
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

    /// <summary>
    /// 日志文件大小上限（5 MB）。超过就截断保留末尾部分。
    /// 看门狗是常驻进程（开机至关机），不加上限的话会一直长；
    /// 而且真正有用的总是最近那几次卡死记录。
    /// </summary>
    private const long MaxLogBytes = 5 * 1024 * 1024;

    private static readonly object Gate = new();

    private static StreamWriter? _log;

    /// <summary>当前日志文件路径；与 _log 配套，用于检测目标变化时重开。</summary>
    private static string? _logPath;

    /// <summary>当前被监视的 PID（日志与 dump 目录要按它定位）。</summary>
    private static int? _currentPid;

    private static int _consecutiveFailures;
    private static bool _reported;
    private static DateTime _hangStartedAt;
    private static DateTime _lastReportAt;
    private static DateTime _lastDumpAt = DateTime.MinValue;
    private static bool _dumpTaken;

    /// <summary>常驻模式是否已脱离控制台（只做一次）。</summary>
    private static bool _consoleDetached;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var once = args.Contains("--once", StringComparer.OrdinalIgnoreCase);
        var forcedPid = ReadIntArg(args, "--pid");

        try
        {
            if (args is ["--own-window", var pidText, var startText, var hwndText, var token, var packetText])
            {
                if (!int.TryParse(pidText, out var pid) || pid <= 0 || !long.TryParse(startText, out var start)
                    || !long.TryParse(hwndText, out var hwnd) || hwnd == 0 || !Guid.TryParseExact(token, "N", out _)
                    || !long.TryParse(packetText, out var packet) || packet <= 0) return 2;
                using var parent = Process.GetProcessById(pid);
                var window = new IntPtr(hwnd);
                GetWindowThreadProcessId(window, out var owner);
                if (owner != pid || parent.StartTime.ToUniversalTime().ToFileTimeUtc() != start
                    || !parent.ProcessName.Equals(TargetProcessName, StringComparison.OrdinalIgnoreCase)) return 2;
                // Hold the original process handle for the entire watch, even if the numeric PID is reused.
                _ = parent.Handle;
                using var stop = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.stop");
                using var request = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.request");
                using var done = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{token}.done");
                _parent = parent;
                _parentWindow = window;
                _crashPacket = new IntPtr(packet);
                _crashDone = done;
                _signals = [stop, request];
                _allowDump = true;
                Console.WriteLine("ready");
                Console.Out.Flush();
                return RunLoop(pid);
            }
            if (args is ["--dump-self-test"]) return DumpSelfTest();
            if (args is ["--dump-self-test-child"]) { Console.WriteLine("ready"); Console.ReadLine(); return 0; }
            return once ? RunOnce(forcedPid) : RunLoop(forcedPid);
        }
        catch (Exception ex)
        {
            // 看门狗自己绝不能无声无息地死掉
            Console.Error.WriteLine("看门狗异常退出：" + ex);
            return 1;
        }
        finally
        {
            lock (Gate)
            {
                _log?.Dispose();
                _log = null;
                _logPath = null;
            }
        }
    }

    // ---------------- 单次模式（自检） ----------------

    private static int RunOnce(int? forcedPid)
    {
        var target = FindTarget(forcedPid);
        if (target is null)
        {
            Console.WriteLine("未找到主控端进程（" + TargetProcessName + ".exe，可见窗口）。");
            return 2;
        }

        Console.WriteLine("目标 PID=" + target.Value.Pid + " HWND=" + target.Value.Hwnd.ToInt64());

        var result = HangProbe.Probe(target.Value.Hwnd, ProbeTimeoutMs);
        Console.WriteLine("探测结果 = " + result);

        if (result == HangProbe.ProbeResult.Hung)
        {
            var threads = HangProbe.CaptureThreads(target.Value.Pid);
            Console.WriteLine(threads is null
                ? "（线程快照失败）"
                : HangProbe.FormatThreads(threads));
        }

        return result == HangProbe.ProbeResult.Hung ? 1 : 0;
    }

    // ---------------- 常驻模式 ----------------

    private static int RunLoop(int? forcedPid)
    {
        // 🔑 脱离控制台（2026-10-16 实测踩过）：本工程 OutputType=Exe，
        // 进程一启动就会附加一个控制台窗口（实测到 ConsoleWindowClass 类的顶层窗口）。
        // 看门狗是开机自启、常驻后台的，不该弹黑窗扰人。
        // 不改成 WinExe 是为了保留 --once / --pid 的控制台输出（人工自检需要）。
        if (!_consoleDetached)
        {
            try { FreeConsole(); } catch { }
            _consoleDetached = true;
        }

        Log("外置 UI 看门狗启动（pid=" + Environment.ProcessId
            + "，间隔 " + ProbeInterval.TotalSeconds + "s，超时 " + ProbeTimeoutMs + "ms"
            + "，连续 " + FailuresBeforeReport + " 次判定，" + (_allowDump ? $"假死 {DumpAfter.TotalSeconds}s 后抓小型转储" : "不采集内存转储") + "）");

        while (true)
        {
            try
            {
                if (_signals is { } signals)
                {
                    var signaled = WaitHandle.WaitAny(signals, ProbeInterval);
                    if (signaled == 0) return 0;
                    if (signaled == 1)
                    {
                        try { if (_parent is { HasExited: false } crashing) TryCaptureDump(crashing.Id, fatal: true); }
                        finally { _crashDone!.Set(); }
                        return 0;
                    }
                }
                else Thread.Sleep(ProbeInterval);
            }
            catch
            {
                // 被唤醒打断就继续下一轮
            }

            (int Pid, IntPtr Hwnd)? target;
            try
            {
                if (_parent is { } ownerProcess)
                {
                    if (ownerProcess.HasExited) return 0;
                    GetWindowThreadProcessId(_parentWindow, out var ownerPid);
                    if (ownerPid != ownerProcess.Id) return 0;
                    target = (ownerProcess.Id, _parentWindow);
                }
                else target = FindTarget(forcedPid);
            }
            catch (Exception ex)
            {
                Log("查找目标进程失败：" + ex.Message);
                continue;
            }

            if (target is null)
            {
                // 主控端没开：复位状态，等它下次启动
                Reset();
                continue;
            }

            HangProbe.ProbeResult result;
            try
            {
                result = HangProbe.Probe(target.Value.Hwnd, ProbeTimeoutMs);
            }
            catch (Exception ex)
            {
                // 探测本身出错（句柄失效等）：当作「窗口没了」，不误报
                Log("探测异常（当作窗口已关闭）：" + ex.Message);
                result = HangProbe.ProbeResult.WindowGone;
            }

            _currentPid = target.Value.Pid;

            switch (result)
            {
                case HangProbe.ProbeResult.Alive:
                    HandleAlive(target.Value);
                    break;

                case HangProbe.ProbeResult.Hung:
                    HandleHung(target.Value);
                    break;

                default:
                    Reset();
                    break;
            }
        }
    }

    private static void HandleAlive((int Pid, IntPtr Hwnd) target)
    {
        if (!_reported)
        {
            _consecutiveFailures = 0;
            return;
        }

        var since = DateTime.Now - _hangStartedAt;
        Log("UI 线程无响应已恢复（本次持续 " + FormatDuration(since)
            + "，pid=" + target.Pid + "）");
        Reset();
    }

    private static void HandleHung((int Pid, IntPtr Hwnd) target)
    {
        var failures = Interlocked.Increment(ref _consecutiveFailures);
        if (failures < FailuresBeforeReport)
        {
            return;
        }

        var now = DateTime.Now;

        if (!_reported)
        {
            _reported = true;
            _hangStartedAt = now;
            _lastReportAt = now;

            Log("UI 线程无响应（假死）：连续 " + failures + " 次探测失败"
                + "（每次 " + ProbeTimeoutMs + "ms），pid=" + target.Pid
                + "。这是<b>假死</b>，不是崩溃：进程仍活着但消息泵停摆。"
                + " 进程内看门狗在这种场景下会一起被冻住，所以由本进程（外部）记录。");

            WriteThreadSnapshot(target.Pid);
        }
        else if (now - _lastReportAt >= RereportInterval)
        {
            _lastReportAt = now;
            Log("UI 线程仍无响应（已持续 " + FormatDuration(now - _hangStartedAt)
                + "，pid=" + target.Pid + "），追加线程快照。");
            WriteThreadSnapshot(target.Pid);
        }

        // 持续假死足够久 → 抓一次转储，留下可分析的栈
        if (_allowDump && !_dumpTaken && now - _hangStartedAt >= DumpAfter
            && now - _lastDumpAt >= DumpCooldown)
        {
            _dumpTaken = true;
            _lastDumpAt = now;
            TryCaptureDump(target.Pid);
        }
    }

    private static void WriteThreadSnapshot(int pid)
    {
        try
        {
            var threads = HangProbe.CaptureThreads(pid);
            Log(threads is null
                ? "  线程快照失败（NtQuerySystemInformation 未返回该进程）。"
                : HangProbe.FormatThreads(threads));
        }
        catch (Exception ex)
        {
            Log("  线程快照异常：" + ex.Message);
        }
    }

    private static void TryCaptureDump(int pid, bool fatal = false)
    {
        try
        {
            if (_parent is not { HasExited: false } parent || parent.Id != pid) return;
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
                Log($"  转储跳过：本地配额已满，pid={pid}。");
                return;
            }
            var fileName = $"{(fatal ? "crash" : "hang")}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{pid}-{Guid.NewGuid():N}.dmp";
            var context = fatal ? ReadFaultContext(parent, _crashPacket) : null;
            var destination = Path.Combine(PrivateDumpDir, fileName);
            try { CaptureStackDump(parent, destination, context); }
            catch (System.ComponentModel.Win32Exception) when (context.HasValue && !parent.HasExited)
            {
                // If the runtime did not preserve usable exception pointers, the stacks still have diagnostic value.
                context = null;
                CaptureStackDump(parent, destination);
            }
            Log($"  已保存小型{(fatal ? "崩溃" : "假死")}转储，pid={pid}。" +
                (fatal && context is null ? "未取得原生异常上下文。" : ""));
        }
        catch (Exception ex)
        {
            Log($"  小型转储失败，pid={pid}，HRESULT=0x{ex.HResult:X8}。");
        }
    }

    private static DumpException? ReadFaultContext(Process target, IntPtr packet)
    {
        var bytes = new byte[12];
        if (!ReadProcessMemory(target.Handle, packet, bytes, (UIntPtr)12, out var count) || count.ToUInt64() != 12) return null;
        var pointer = BitConverter.ToInt64(bytes, 0);
        var thread = BitConverter.ToUInt32(bytes, 8);
        if (pointer <= 0 || thread == 0) return null;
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
            try { child.StandardInput.Close(); if (!child.WaitForExit(3000)) child.Kill(); } catch { }
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删不掉就算了，磁盘上多一个空文件不影响判断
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
                name = Process.GetProcessById((int)windowPid).ProcessName;
            }
            catch
            {
                return true; // 进程已退出
            }

            if (string.Equals(name, TargetProcessName, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(((int)windowPid, hWnd));
            }

            return true;
        }

        EnumWindows(Callback, IntPtr.Zero);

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

        EnumWindows(Callback, IntPtr.Zero);
        return result;
    }

    // ---------------- 路径解析 ----------------

    private static string ResolveLogPath(int? pid)
    {
        _ = pid;
        return Path.Combine(DataDir, WatchdogLogName);
    }

    // ---------------- 日志 ----------------

    private static void Log(string message)
    {
        var line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
            + "] " + message;

        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var path = ResolveLogPath(_currentPid);

                // 超过上限就截断保留末尾：看门狗是开机至关机的常驻进程，
                // 不编辑会一直长；有用的只有最近那几次卡死记录。
                TruncateIfTooLarge(path);

                if (_log is null || !string.Equals(_logPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _log?.Dispose();
                    _logPath = path;
                    _log = new StreamWriter(new FileStream(
                        path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        AutoFlush = true,
                    };
                }

                _log.WriteLine(line);
            }
            catch
            {
                // 日志写不进不影响探测
            }

            // 常驻模式已 FreeConsole，这里写不出去（也不会报错）；
            // --once / --pid 还有控制台，保留输出供人工自检。
            if (!_consoleDetached)
            {
                try
                {
                    Console.WriteLine(line);
                }
                catch
                {
                    // 无控制台时忽略
                }
            }
        }
    }

    /// <summary>日志超过上限时截断，保留末尾。</summary>
    private static void TruncateIfTooLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= MaxLogBytes)
            {
                return;
            }

            // 当前句柄可能还开着：先关再截断，由调用方重开
            _log?.Dispose();
            _log = null;
            _logPath = null;

            var keep = MaxLogBytes / 2;
            var bytes = File.ReadAllBytes(path);
            var tail = bytes[(bytes.Length - (int)keep)..];
            File.WriteAllText(path,
                "[日志超过 " + (MaxLogBytes / 1024 / 1024) + " MB，已截断保留末尾]" + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.AppendAllText(path, Encoding.UTF8.GetString(tail));
        }
        catch
        {
            // 截断失败不影响主流程（下次再试）
        }
    }

    private static void Reset()
    {
        _reported = false;
        _consecutiveFailures = 0;
        _dumpTaken = false;
        _lastReportAt = default;
        _currentPid = null;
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
