// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>
/// 崩溃现场留痕。三条路径互相独立、互不依赖：
/// <list type="number">
/// <item><b>托管异常</b>（UI 线程由 <c>App.UnhandledException</c> 转来，后台线程 / 线程池 /
/// 非 UI 线程由 <see cref="AppDomain"/> 转来）→ 写完整 <c>Exception.ToString()</c> 栈。</item>
/// <item><b>漏掉的 async 异常</b>（<c>UnobservedTaskException</c>）→ 写栈并 <c>SetObserved()</c>。
/// 默认行为是在终结器线程上重抛 → 又一次进程终止，而那次终止不经过
/// <c>AppDomain.UnhandledException</c>，等于完全不留痕。</item>
/// <item><b>原生层崩溃</b>（FreeRDP / D3D 里的 access violation）→ 走
/// <c>SetUnhandledExceptionFilter</c>。这条最关键也最难：进程此刻已经半死，
/// 托管堆可能分配不出来、任何锁都可能已被 AV 打断而永远等不到。</item>
/// </list>
///
/// <para><b>原生路径的铁律：零堆分配、零加锁。</b>
/// <c>File.AppendAllText</c> 会分配内存并抢 <c>_writeLock</c>。若 AV 恰好发生在别的线程
/// 持有该锁时，我们就把"记录崩溃"变成了"永久挂起" —— 进程还在、界面还在、却再也不会有
/// 任何后续动作也不退出，比不记录更糟。原生路径使用预开的文件、固定的记录槽和已启用的转储信号，
/// 只获取记录必需的时间和进程信息。文件都无法写入时才退到调试输出。模块名靠启动时拍好的非托管快照二分查表，
/// 异常信息靠 <c>Marshal.ReadInt32</c> 逐字段读。</para>
///
/// <para>判据：崩溃路径上出现的每一个 <c>new</c>、每一次 <c>ToString()</c>、
/// 每一次 LINQ，都是"这一行可能把唯一的证据变成沉默"的地方。</para>
///
/// <para><b>落盘位置</b>：<see cref="AppPaths.LogDir"/>/crash.log，备用文件位于账户诊断目录。</para>
/// </summary>
public static class CrashLog
{
    /// <summary>崩溃遥测钩子：由主程序注册；测试工程只链接本文件，不包含遥测服务。</summary>
    internal static Action<string, string?, string?>? CrashObserver { get; set; }
    [ThreadStatic] private static bool _notifyingCrashObserver;
    // ───────────────────────────── 常量 / 状态 ─────────────────────────────

    private const string CrashFileName = "crash.log";

    private const string ExitMarkerFileName = "last_run.state";

    private const string CleanExitToken = "clean-exit";
    private const string ActiveToken = "running";
    private const string StartupFailureToken = "startup-failure";
    private static int _abnormalExit;

    private const int CrashBufferSize = 4096;
    private const int NativeRecordSlots = 4;

    /// <summary>轮转阈值：4MB。崩溃日志的价值全在"最近几次"，无限增长只会把盘吃满。</summary>
    private const long MaxCrashLogBytes = 4L * 1024 * 1024;

    private static readonly object _writeLock = new();

    private static bool _installed;

    /// <summary>
    /// 崩溃路径专用的文件句柄，装的时候就打开并长期持有。
    /// 崩溃那一刻再开文件是一次分配 + 一次可能失败的创建调用，赌不起。
    /// 以 FILE_APPEND_DATA 打开 → 内核维护写指针，崩溃路径不必调 SetFilePointer。
    /// </summary>
    private static IntPtr _crashFile = IntPtr.Zero;
    private static IntPtr _emergencyCrashFile = IntPtr.Zero;

    /// <summary>崩溃路径的固定缓冲（非托管），不参与 GC。</summary>
    private static IntPtr _nativeRecordBuffers = IntPtr.Zero;
    private static int _occupiedNativeSlots;

    /// <summary>
    /// 仅获得主窗口所有权的进程会设置标记路径，沿用诊断运行记录的账户与会话作用域。
    /// </summary>
    private static string _exitMarker = string.Empty;

    private static string PrimaryCrashLogPath => Path.Combine(AppPaths.LogDir, CrashFileName);

    public static string CrashLogPath => !IsOpen(_crashFile) && IsOpen(_emergencyCrashFile) &&
        FailureLog.EmergencyDirectory is { } emergency ? Path.Combine(emergency, "crash-fallback.log") : PrimaryCrashLogPath;

    public static string ExitMarkerPath => _exitMarker;

    // ───────────────────────────── 安装 ─────────────────────────────

    /// <summary>
    /// 装上全部崩溃路径。<b>必须在任何业务代码跑之前调用</b>（<c>Program.Main</c> 的第一件事）——
    /// 晚装就意味着早于它的那段代码崩了照样没人管。
    /// </summary>
    public static void Install()
    {
        if (_installed)
        {
            return;
        }

        _installed = true;

        // 每一段独立 try：日志设施本身绝不能成为启动失败的原因。
        try
        {
            PrepareCrashFile();
        }
        catch (Exception error) { FailureLog.Write("crash-log.prepare", error); }

        try
        {
            SnapshotModules();
        }
        catch (Exception error) { FailureLog.Write("crash-log.snapshot-modules", error); }

        // ① 托管异常。后台线程 / 线程池 / 非 UI 线程抛的都会走这里；
        //    UI 线程那条由 App.UnhandledException 单独接（它能拿到 WinUI 的上下文）。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.IsTerminating)
            {
                Volatile.Write(ref _abnormalExit, 1);
                CrashDumpSignal.NotifyManaged();
            }
            WriteManaged("托管异常（" + (e.IsTerminating ? "即将终止进程" : "未终止") + "）",
                e.ExceptionObject as Exception);
        };

        // ② 漏掉的 async 异常。记完必须 SetObserved，否则这条记录本身会把进程带走。
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteManaged("未观察的 Task 异常（async 漏接）", e.Exception);
            e.SetObserved();
        };

        // ③ 原生崩溃。链式调用 CoreCLR 自己的 filter：只旁路记录，不改变崩溃后的行为
        //    （弹 WER、写事件日志、终止都照旧）。
        //
        //    返回值是函数指针而不是委托，要自己转一次。转换放在这里（进程启动期）而不是
        //    崩溃路径上 —— Marshal.GetDelegateForFunctionPointer 会分配，
        //    正好是这条路径承诺不做的操作。
        try
        {
            var previous = SetUnhandledExceptionFilter(CrashFilter);
            if (previous != IntPtr.Zero)
            {
                _previousFilter = Marshal.GetDelegateForFunctionPointer<UnhandledExceptionFilter>(previous);
            }
        }
        catch (Exception error) { FailureLog.Write("crash-log.install-filter", error); }

        // ④ 正常退出打标记。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            MarkCleanExit();
            FailureLog.FlushPending(force: true, waitForWriter: false);
        };
    }

    // ───────────────────────────── 托管路径（可以随便分配） ─────────────────────────────

    internal static void NotifyManagedObserver(Exception? exc)
    {
        if (_notifyingCrashObserver || CrashObserver is not { } observer) return;
        _notifyingCrashObserver = true;
        try { observer("managed", exc?.GetType().Name, exc?.TargetSite?.Module.Name); }
        catch (Exception error)
        {
            FailureLog.Write("crash-log.notify-observer", error, level: FailureLog.Level.Warning, localOnly: true);
        }
        finally { _notifyingCrashObserver = false; }
    }

    /// <summary>写一条带完整异常栈的记录。</summary>
    public static void WriteManaged(string title, Exception? exc)
    {
        NotifyManagedObserver(exc);
        try
        {
            var builder = new StringBuilder();
            builder.AppendLine(new string('=', 78))
                   .AppendLine(Stamp() + "  " + title)
                   .AppendLine("  Runtime   : " + Environment.Version)
                   .AppendLine("  PID       : " + Environment.ProcessId)
                   .AppendLine("  账户      : " + Environment.UserName)
                   .AppendLine("  线程      : " + CurrentManagedThreadId())
                   .AppendLine("  模式      : " + (AppPaths.AgentMode ? "会话代理" : "主控端"))
                   .AppendLine("  BaseDir   : " + AppPaths.BaseDir);

            if (exc is AccessViolationException av)
            {
                // 访问违规是本项目最需要盯的那一类：FreeRDP / D3D 里崩就是这个。
                //
                // ❗ 它<b>通常不走 SetUnhandledExceptionFilter</b>。实测（_probe/crashprobe，
                // 2026-10-06）：在 P/Invoke 里让原生函数写只读页制造真 AV，进程确实崩了
                // （退出码 139），但 UEF 一次都没被调用 —— CLR 跨过 P/Invoke 边界把 AV
                // 消费掉、 转成托管的 AccessViolationException 再 FailFast，
                // 全程不经过 UEF。打开 EnableConsumingManagedExceptionsFromNativeHosts
                // 开关也不改变这一点。
                //
                // 所以对这类异常要显式标出来：它是原生层的锅，栈顶那个 P/Invoke 帧
                // 就是崩进去的原生调用，不是托管代码写错了。
                builder.AppendLine("  ---- 原生层访问违规（AV） ----")
                       .AppendLine("  判定      : 由原生层冒出来的，不是托管代码的逻辑错误")
                   .AppendLine("  注意      : 这类崩溃不会经过 SetUnhandledExceptionFilter，"
                               + "UEF 里那套零分配记录是多余的")
                   .AppendLine("  栈顶帧    : 崩进去的原生调用（P/Invoke 目标）")
                   .AppendLine("  待查      : 该原生 DLL 内部；对照 crash.log 上方 session "
                               + "段看崩前在做什么");
            }

            builder.AppendLine(exc is not null
                ? "  ---- 异常 ----"
                : "  ---- 无 Exception 对象（抛出的是非 Exception 实例） ----");

            if (exc is not null)
            {
                builder.AppendLine(Indent(exc.ToString()));
            }

            AppendTail(builder, 20);
            WriteRaw(builder.ToString());
        }
        catch (Exception error)
        {
            FailureLog.Write("crash-log.managed-record", error);
            if (exc is not null) FailureLog.Write("crash-log.original-exception", exc);
        }
    }

    /// <summary>写一条纯文字记录。用于"发现异常状态"这类诊断标记。</summary>
    public static void WriteNote(string message)
    {
        try
        {
            var builder = new StringBuilder();
            builder.AppendLine(new string('-', 78))
                   .AppendLine(Stamp() + "  " + message)
                   .AppendLine("  PID " + Environment.ProcessId + " / 线程 " + CurrentManagedThreadId());
            AppendTail(builder, 10);
            WriteRaw(builder.ToString());
        }
        catch (Exception error) { FailureLog.Write("crash-log.note", error); }
    }

    internal static void BeginPrimaryRun()
    {
        var previous = "无可用记录";
        try
        {
            _exitMarker = Path.Combine(DiagnosticRun.ScopedDirectory(AppPaths.LogDir), ExitMarkerFileName);
            previous = ReadExitMarker(_exitMarker) switch
            {
                CleanExitToken => "正常",
                StartupFailureToken => "启动失败",
                ActiveToken => "未记录正常退出",
                _ => previous,
            };
            WriteExitMarker(_exitMarker, ActiveToken);
        }
        catch (Exception error) { FailureLog.Write("crash-log.begin-primary-run", error); }
        WriteSessionHeader(previous);
    }

    private static void WriteSessionHeader(string previous)
    {
        try
        {
            WriteRaw(
                new string('=', 78) + Environment.NewLine
                + Stamp() + "  进程启动" + Environment.NewLine
                + "  PID       : " + Environment.ProcessId + Environment.NewLine
                + "  账户      : " + Environment.UserName + Environment.NewLine
                + "  模式      : " + (AppPaths.AgentMode ? "会话代理" : "主控端") + Environment.NewLine
                + "  BaseDir   : " + AppPaths.BaseDir + Environment.NewLine
                + "  上次退出  : " + previous
                + Environment.NewLine);
        }
        catch (Exception error) { FailureLog.Write("crash-log.write-session-header", error); }
    }

    // ───────────────────────────── 原生崩溃路径（零分配 / 零加锁） ─────────────────────────────

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int UnhandledExceptionFilter(IntPtr exceptionPointers);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilter callback);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(IntPtr moduleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void GetSystemTimeAsFileTime(out long fileTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr file, IntPtr buffer, uint count, out uint written, IntPtr overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void OutputDebugStringA(IntPtr message);

    /// <summary>CoreCLR 自己装的那个 filter。转回去，崩溃行为保持原样。</summary>
    private static UnhandledExceptionFilter? _previousFilter;

    /// <summary>必须被静态字段引用住，否则回调时可能已被 GC 回收 → 跳进野指针。</summary>
    private static readonly UnhandledExceptionFilter CrashFilter = OnNativeCrash;

    private static int OnNativeCrash(IntPtr exceptionPointers)
    {
        Volatile.Write(ref _abnormalExit, 1);
        try
        {
            if (_nativeRecordBuffers == IntPtr.Zero)
            {
                WriteNativeDiagnostic("record-buffer-unavailable", 0);
            }
            else
            {
                var claimed = false;
                // Windows can call the exception filter on several threads. Each writer
                // claims one preallocated buffer and never waits for another faulting thread.
                for (var index = 0; index < NativeRecordSlots; index++)
                {
                    var slot = 1 << index;
                    if ((Interlocked.Or(ref _occupiedNativeSlots, slot) & slot) != 0) continue;
                    claimed = true;
                    try
                    {
                        var buffer = IntPtr.Add(_nativeRecordBuffers, index * CrashBufferSize);
                        var length = new NativeRecordWriter(buffer).Build(exceptionPointers);
                        if (length > 0) WriteNativeCrashRecord(buffer, (uint)length);
                        else WriteNativeDiagnostic("record-empty", 0);
                    }
                    finally { Interlocked.And(ref _occupiedNativeSlots, ~slot); }
                    break;
                }
                if (!claimed) WriteNativeDiagnostic("record-slots-busy", NativeRecordSlots);
            }
        }
        catch (Exception error)
        {
            WriteNativeDiagnostic("record-exception", unchecked((uint)error.HResult));
        }

        CrashDumpSignal.Notify(exceptionPointers);
        try
        {
            // UEF 的返回值语义是"是否已处理"，我们不替 CoreCLR 做决定。
            return _previousFilter is not null ? _previousFilter(exceptionPointers) : 1;
        }
        catch (Exception error)
        {
            WriteNativeDiagnostic("previous-filter-exception", unchecked((uint)error.HResult));
            return 1;
        }
    }

    private static void WriteNativeCrashRecord(IntPtr buffer, uint length)
    {
        var primary = TryWriteCrashFile(_crashFile, buffer, length, out var primaryCode);
        if (primary == CrashWrite.Complete) return;

        var backup = TryWriteCrashFile(_emergencyCrashFile, buffer, length, out var backupCode);
        if (backup != CrashWrite.Complete)
        {
            Marshal.WriteByte(buffer, (int)length, 0);
            OutputDebugStringA(buffer);
        }
        WriteNativeDiagnostic(primary switch
        {
            CrashWrite.Unavailable => "primary-unavailable",
            CrashWrite.Short => "primary-short-write",
            _ => "primary-write-failed",
        }, primaryCode, emergencyOnly: true, debuggerOnly: backup != CrashWrite.Complete);
        if (backup != CrashWrite.Complete)
            WriteNativeDiagnostic(backup switch
            {
                CrashWrite.Unavailable => "emergency-unavailable",
                CrashWrite.Short => "emergency-short-write",
                _ => "emergency-write-failed",
            }, backupCode, debuggerOnly: true);
    }

    internal static unsafe void WriteNativeDiagnostic(string stage, uint code, bool emergencyOnly = false,
        bool debuggerOnly = false)
    {
        try
        {
            // One short record fits on the faulting thread's stack even if every crash buffer is in use.
            byte* storage = stackalloc byte[256];
            var buffer = (IntPtr)storage;
            GetSystemTimeAsFileTime(out var fileTime);
            var count = BuildNativeDiagnostic(buffer, stage, code, fileTime, GetCurrentProcessId(), GetCurrentThreadId());
            if (!debuggerOnly)
            {
                if (!emergencyOnly && TryWriteCrashFile(_crashFile, buffer, (uint)count, out _) == CrashWrite.Complete) return;
                if (TryWriteCrashFile(_emergencyCrashFile, buffer, (uint)count, out _) == CrashWrite.Complete) return;
            }
            storage[count] = 0;
            OutputDebugStringA(buffer);
        }
        catch { /* No allocations or recursive logging on the fatal path. */ }
    }

    private static int BuildNativeDiagnostic(IntPtr buffer, string stage, uint code, long fileTime, uint pid, uint tid)
    {
        var pos = WriteAscii(buffer, 0, "\r\n[native-crash-diag] time=0x");
        pos = WriteHexValue(buffer, pos, unchecked((ulong)fileTime));
        pos = WriteNumber(buffer, WriteAscii(buffer, pos, " pid="), pid);
        pos = WriteNumber(buffer, WriteAscii(buffer, pos, " tid="), tid);
        pos = WriteAscii(buffer, pos, " stage=");
        pos = WriteAscii(buffer, pos, stage, maxChars: 64);
        pos = WriteHexValue(buffer, WriteAscii(buffer, pos, " code=0x"), code);
        return WriteAscii(buffer, pos, "\r\n");
    }

    internal static unsafe string RenderNativeDiagnosticForTest(string stage, uint code, DateTimeOffset at, uint pid, uint tid)
    {
        byte* storage = stackalloc byte[256];
        var count = BuildNativeDiagnostic((IntPtr)storage, stage, code, at.ToFileTime(), pid, tid);
        return Encoding.ASCII.GetString(new ReadOnlySpan<byte>(storage, count));
    }

    /// <summary>
    /// 1601-01-01（FILETIME 纪元）到 1970-01-01（Unix 纪元）的毫秒差。
    ///
    /// <b>这个数字写错不会崩，只会安静地给出错误年份</b> —— 2026-10-06 实际写成
    /// 116444736000000000（多了三个数量级），时间戳就成了 1970-01-29 47382803。
    /// 冒烟靠"与 DateTime.UtcNow 相差 5 秒内"这条行为断言抓到的，形状断言抓不到。
    /// </summary>
    private const long UnixEpochMilliseconds = 11644473600000L;

    /// <summary>
    /// 在非托管缓冲里拼一条崩溃记录。全程只有栈上 Span 与 <c>Marshal.Read/WriteInt32</c>：
    /// 没有 <c>new</c>、没有 <c>ToString()</c>、没有 LINQ、没有锁。
    /// </summary>
    private readonly struct NativeRecordWriter(IntPtr buffer)
    {
        internal int Build(IntPtr exceptionPointers)
        {
            var pos = PutAscii(0, "==================== NATIVE CRASH ====================\r\n");
            GetSystemTimeAsFileTime(out var fileTime);
            pos = PutUtcStamp(pos, (fileTime / 10000L) - UnixEpochMilliseconds);
            pos = PutAscii(pos, "  type        : native unhandled exception\r\n");

            var address = IntPtr.Zero;
            var code = 0u;
            IntPtr record = exceptionPointers == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(exceptionPointers, 0);
            // EXCEPTION_RECORD starts with two DWORDs and then the chained EXCEPTION_RECORD*.
            // ExceptionAddress follows the pointer on both 32-bit and 64-bit Windows.
            var addressOffset = 8 + IntPtr.Size;
            if (record != IntPtr.Zero)
            {
                code = unchecked((uint)Marshal.ReadInt32(record, 0));
                address = Marshal.ReadIntPtr(record, addressOffset);
            }

            pos = PutHex(pos, "  exception   : 0x", code);
            pos = PutHex(pos, "  fault addr  : 0x", PointerValue(address));
            if (record != IntPtr.Zero && code is (0xC0000005 or 0xC0000006))
            {
                var parameterCountOffset = addressOffset + IntPtr.Size;
                var parameters = Marshal.ReadInt32(record, parameterCountOffset);
                if (parameters >= 2)
                {
                    // ExceptionInformation is pointer-aligned after NumberParameters.
                    var operation = PointerValue(Marshal.ReadIntPtr(record, parameterCountOffset + IntPtr.Size));
                    var target = Marshal.ReadIntPtr(record, parameterCountOffset + 2 * IntPtr.Size);
                    pos = PutAscii(pos, operation switch
                    {
                        0 => "  access      : read\r\n",
                        1 => "  access      : write\r\n",
                        8 => "  access      : execute\r\n",
                        _ => "  access      : unknown\r\n",
                    });
                    pos = PutHex(pos, "  access addr : 0x", PointerValue(target));
                    if (code == 0xC0000006 && parameters >= 3)
                    {
                        var status = Marshal.ReadIntPtr(record, parameterCountOffset + 3 * IntPtr.Size);
                        pos = PutHex(pos, "  page status : 0x", unchecked((uint)status.ToInt64()));
                    }
                }
            }
            pos = PutAscii(pos, "  module      : ");
            pos = PutModuleName(pos, address);
            pos = PutAscii(pos, "\r\n  thread id   : ");
            pos = PutNumber(pos, GetCurrentThreadId());
            pos = PutAscii(pos, "\r\n  process id  : ");
            pos = PutNumber(pos, GetCurrentProcessId());
            pos = PutHex(PutAscii(pos, "\r\n"), "  image base  : 0x", PointerValue(GetModuleHandleW(IntPtr.Zero)));
            return PutAscii(pos, "  note        : no managed exception object or stack for this one."
                                 + " See the session section above in this file for what was running.\r\n");
        }

        private static ulong PointerValue(IntPtr address) => unchecked((ulong)(nuint)address);

        private int PutModuleName(int pos, IntPtr address) => WriteModuleName(buffer, pos, address);

        private int PutAscii(int pos, string value) => WriteAscii(buffer, pos, value);

        private int PutNumber(int pos, uint value) => WriteNumber(buffer, pos, value);

        private int PutHex(int pos, string label, ulong value) =>
            WriteAscii(buffer, WriteHexValue(buffer, WriteAscii(buffer, pos, label), value), "\r\n");

        private int PutUtcStamp(int pos, long unixMs) => WriteUtcStamp(buffer, pos, unixMs);
    }

    // ── 非托管缓冲写入原语 ──

    private static int WriteAscii(IntPtr buffer, int pos, string value, int maxChars = int.MaxValue)
    {
        for (var i = 0; i < value.Length && i < maxChars && pos < CrashBufferSize - 4; i++)
        {
            var ch = value[i];
            // 调用点全是 ASCII 字面量（加载时已驻留），走到非 ASCII 只可能是意外 → 写 '?'。
            Marshal.WriteByte(buffer, pos++, ch < 128 ? (byte)ch : (byte)'?');
        }

        return pos;
    }

    private static int WriteNumber(IntPtr buffer, int pos, uint value)
    {
        Span<byte> digits = stackalloc byte[10];
        var n = 0;
        do
        {
            digits[n++] = (byte)('0' + (value % 10));
            value /= 10;
        }
        while (value > 0 && n < digits.Length);

        for (var i = n - 1; i >= 0 && pos < CrashBufferSize - 4; i--)
        {
            Marshal.WriteByte(buffer, pos++, digits[i]);
        }

        return pos;
    }

    private static int WriteHexValue(IntPtr buffer, int pos, ulong value)
    {
        const string hex = "0123456789ABCDEF";

        // 必须是可写 span：先填后读的临时数组。写成 ReadOnlySpan 会在编译期报
        // CS8331（不能给只读变量赋值），而那条错误在 XAML 工程里会连带一串 WMC 报错，
        // 很容易被误判成 XAML 出了问题（见 MEMORY「XAML 纪律」条）。
        Span<byte> digits = stackalloc byte[16];
        var n = 0;
        var v = value;
        do
        {
            digits[n++] = (byte)hex[(int)(v & 0xF)];
            v >>= 4;
        }
        while (v > 0 && n < digits.Length);

        for (var i = n - 1; i >= 0 && pos < CrashBufferSize - 4; i--)
        {
            Marshal.WriteByte(buffer, pos++, digits[i]);
        }

        return pos;
    }

    /// <summary>
    /// 把时间戳写进缓冲。<b>不调用 <c>DateTime.ToString</c></c>：那会分配字符串。
    /// 纯整数历法运算，缓冲区也是栈上的。
    /// </summary>
    private static int WriteUtcStamp(IntPtr buffer, int pos, long unixMs)
    {
        var days = unixMs / 86400000L;
        var rem = (int)(unixMs % 86400000L);
        if (rem < 0)
        {
            rem += 86400000;
            days -= 1;
        }

        var year = 1970;
        while (true)
        {
            var yearDays = IsLeapYear(year) ? 366 : 365;
            if (days < yearDays)
            {
                break;
            }

            days -= yearDays;
            year += 1;
        }

        var month = 1;
        for (var i = 0; i < 12; i++)
        {
            var len = MonthLength(year, i + 1);
            if (days < len)
            {
                month = i + 1;
                break;
            }

            days -= len;
            month = i + 1;
        }

        pos = WriteAscii(buffer, pos, "  time (UTC)  : ");
        pos = WritePadded(buffer, pos, (uint)year, 4);
        pos = WriteAscii(buffer, pos, '-');
        pos = WritePadded(buffer, pos, (uint)month, 2);
        pos = WriteAscii(buffer, pos, '-');
        pos = WritePadded(buffer, pos, (uint)days + 1, 2);
        pos = WriteAscii(buffer, pos, ' ');
        pos = WritePadded(buffer, pos, (uint)(rem / 3600000), 2);
        pos = WriteAscii(buffer, pos, ':');
        pos = WritePadded(buffer, pos, (uint)(rem / 60000 % 60), 2);
        pos = WriteAscii(buffer, pos, ':');
        pos = WritePadded(buffer, pos, (uint)(rem / 1000 % 60), 2);
        pos = WriteAscii(buffer, pos, '.');
        pos = WritePadded(buffer, pos, (uint)(rem % 1000), 3);
        return WriteAscii(buffer, pos, " UTC\r\n");
    }

    private static int WriteAscii(IntPtr buffer, int pos, char value)
    {
        if (pos < CrashBufferSize - 4)
        {
            Marshal.WriteByte(buffer, pos++, value < 128 ? (byte)value : (byte)'?');
        }

        return pos;
    }

    private static int WritePadded(IntPtr buffer, int pos, uint value, int width)
    {
        Span<byte> digits = stackalloc byte[12];
        var n = 0;
        var v = value;
        do
        {
            digits[n++] = (byte)('0' + (v % 10));
            v /= 10;
        }
        while (v > 0 && n < digits.Length);

        for (var i = n; i < width && pos < CrashBufferSize - 4; i++)
        {
            Marshal.WriteByte(buffer, pos++, (byte)'0');
        }

        for (var i = n - 1; i >= 0 && pos < CrashBufferSize - 4; i--)
        {
            Marshal.WriteByte(buffer, pos++, digits[i]);
        }

        return pos;
    }

    private static int MonthLength(int year, int month)
    {
        switch (month)
        {
            case 1: case 3: case 5: case 7: case 8: case 10: case 12: return 31;
            case 4: case 6: case 9: case 11: return 30;
            case 2: return IsLeapYear(year) ? 29 : 28;
            default: return 30;
        }
    }

    private static bool IsLeapYear(int year) =>
        (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;

    // ───────────────────────────── 模块快照（启动时拍，崩溃时查） ─────────────────────────────

    /// <summary>PSAPI MODULEINFO uses a DWORD image size followed by an aligned entry pointer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo
    {
        public IntPtr BaseOfImage;
        public uint SizeOfImage;
        public IntPtr EntryPoint;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModules(
        IntPtr process, IntPtr[] modules, uint size, out uint needed);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetModuleInformation(
        IntPtr process, IntPtr module, out ModuleInfo info, uint size);

    [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetModuleBaseNameW(
        IntPtr process, IntPtr module, StringBuilder name, uint size);

    /// <summary>行格式：<c>基址16位HEX | 结束地址16位HEX | 模块名\n</c>，按基址升序。</summary>
    private const int ModuleLineStartWidth = 16;
    private const int ModuleNameOffset = 34;

    private static IntPtr _moduleSnapshot = IntPtr.Zero;

    private static int _moduleSnapshotLength;

    private static void SnapshotModules()
    {
        const int maxModules = 512;

        var modules = new IntPtr[maxModules];
        if (!EnumProcessModules(
            GetCurrentProcess(), modules, (uint)(modules.Length * IntPtr.Size), out var needed))
        {
            FailureLog.Write("crash-log.enumerate-modules", code: Marshal.GetLastWin32Error());
            return;
        }

        var count = (int)Math.Min(needed / (uint)IntPtr.Size, (uint)maxModules);
        if (needed / (uint)IntPtr.Size > maxModules)
            FailureLog.Write("crash-log.module-list-truncated", code: (int)(needed / (uint)IntPtr.Size), level: FailureLog.Level.Warning);
        if (count <= 0)
        {
            return;
        }

        _moduleSnapshot = Marshal.AllocHGlobal(count * 128 + 64);
        _moduleSnapshotLength = 0;
        _moduleLineCount = 0;

        var list = new List<(ulong Start, ulong End, string Name)>(count);
        var self = GetCurrentProcess();
        var buffer = new StringBuilder(64);
        var infoSize = (uint)Marshal.SizeOf<ModuleInfo>();

        for (var i = 0; i < count; i++)
        {
            if (!GetModuleInformation(self, modules[i], out var info, infoSize))
            {
                continue;
            }

            buffer.Clear();
            if (GetModuleBaseNameW(self, modules[i], buffer, (uint)buffer.Capacity) == 0)
            {
                continue;
            }

            var start = unchecked((ulong)(nuint)info.BaseOfImage);
            var size = info.SizeOfImage;

            // 大小为 0 的行会让区间退化成空集，二分时永远命中不了。
            // 宁可丢掉这一行（那个模块查不到名字）也不要放进来搅乱排序。
            if (size == 0)
            {
                continue;
            }

            list.Add((start, start + size, buffer.ToString()));
        }

        list.Sort((a, b) => a.Start.CompareTo(b.Start));

        foreach (var (start, end, name) in list)
        {
            var line = start.ToString("X16") + "|" + end.ToString("X16") + "|" + name;
            var bytes = Encoding.ASCII.GetBytes(line);
            Marshal.Copy(bytes, 0, _moduleSnapshot + _moduleSnapshotLength, bytes.Length);
            Marshal.WriteByte(_moduleSnapshot, _moduleSnapshotLength + bytes.Length, (byte)'\n');
            _moduleSnapshotLength += bytes.Length + 1;
            _moduleLineCount++;
        }
    }

    /// <summary>
    /// 二分查模块，把"<c>名字+0x偏移</c>"直接写进崩溃缓冲。
    /// <b>绝不返回字符串</b> —— 返回就要分配，而这条路径的全部意义就是不分配。
    ///
    /// ⚠️ 二分必须在<b>行号</b>上做，不能在字节偏移上做。
    /// 早先的写法把 <c>high</c> 改成 <c>lineStart - 1</c>（字节偏移），
    /// 于是 <c>high</c> 落到上一行的 <c>\n</c> 之后 —— 区间与行边界不同步，
    /// 查主模块基址这种"最该命中"的地址反而报"不属于任何已知模块"。
    /// 行为断言（拿 <c>GetModuleHandleW(NULL)</c> 当故障地址）当场抓到了这个。
    /// </summary>
    private static int WriteModuleName(IntPtr buffer, int pos, IntPtr address)
    {
        if (_moduleSnapshot == IntPtr.Zero || address == IntPtr.Zero)
        {
            return WriteAscii(buffer, pos, "(no module snapshot)");
        }

        var target = unchecked((ulong)(nuint)address);
        var lineCount = CountSnapshotLines();
        if (lineCount <= 0)
        {
            return WriteAscii(buffer, pos, "(module snapshot empty)");
        }

        var low = 0;
        var high = lineCount - 1;

        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var lineStart = LineStart(mid);
            if (lineStart < 0)
            {
                return WriteAscii(buffer, pos, "(snapshot corrupt)");
            }

            var startValue = ReadHex(lineStart, ModuleLineStartWidth);
            var endValue = ReadHex(lineStart + ModuleLineStartWidth + 1, ModuleLineStartWidth);

            if (startValue == 0)
            {
                return WriteAscii(buffer, pos, "(snapshot corrupt)");
            }

            if (target < startValue)
            {
                high = mid - 1;   // 目标在更前面的模块里
                continue;
            }

            if (target >= endValue)
            {
                low = mid + 1;    // 目标在更后面的模块里
                continue;
            }

            // 命中。
            var nameStart = lineStart + ModuleNameOffset;
            var length = 0;
            while (nameStart + length < _moduleSnapshotLength
                && Marshal.ReadByte(_moduleSnapshot, nameStart + length) != (byte)'\n')
            {
                length++;
            }

            if (length == 0)
            {
                return WriteAscii(buffer, pos, "(unnamed module)");
            }

            for (var i = 0; i < length && pos < CrashBufferSize - 4; i++)
            {
                var b = Marshal.ReadByte(_moduleSnapshot, nameStart + i);
                Marshal.WriteByte(buffer, pos++, b < 128 ? b : (byte)'?');
            }

            pos = WriteAscii(buffer, pos, "+0x");
            return WriteHexValue(buffer, pos, target - startValue);
        }

        return WriteAscii(buffer, pos, "(address not in any known module)");
    }

    /// <summary>快照里有多少行。Install 时顺手记下来，崩溃路径就不必再数一遍。</summary>
    private static int _moduleLineCount;

    private static int CountSnapshotLines() => _moduleLineCount;

    /// <summary>取第 <paramref name="lineIndex"/> 行（0 起）的起始字节偏移。</summary>
    private static int LineStart(int lineIndex)
    {
        var offset = 0;
        for (var i = 0; i < lineIndex; i++)
        {
            while (offset < _moduleSnapshotLength
                && Marshal.ReadByte(_moduleSnapshot, offset) != (byte)'\n')
            {
                offset++;
            }

            if (offset >= _moduleSnapshotLength)
            {
                return -1;
            }

            offset++;   // 跳过 \n
        }

        return offset;
    }

    private static ulong ReadHex(int offset, int length)
    {
        ulong value = 0;
        for (var i = 0; i < length; i++)
        {
            var c = (char)Marshal.ReadByte(_moduleSnapshot, offset + i);
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => 0
            };

            value = (value << 4) | (uint)digit;
        }

        return value;
    }

    // ───────────────────────────── 退出标记 ─────────────────────────────

    internal static string? ReadExitMarker(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            Span<char> prefix = stackalloc char[64];
            var count = reader.ReadBlock(prefix);
            var line = prefix[..count];
            var end = line.IndexOfAny('\r', '\n');
            var token = (end < 0 ? line : line[..end]).Trim().ToString();
            if (token is CleanExitToken or ActiveToken or StartupFailureToken) return token;
            FailureLog.Write("crash-log.invalid-exit-marker", level: FailureLog.Level.Warning);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.crash-log.read-exit-marker.8e1ee5a6", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("crash-log.read-exit-marker", error, level: FailureLog.Level.Warning);
        }
        return null;
    }

    internal static void MarkStartupFailure()
    {
        Volatile.Write(ref _abnormalExit, 1);
        if (_exitMarker.Length != 0) WriteExitMarker(_exitMarker, StartupFailureToken);
    }

    private static void MarkCleanExit()
    {
        if (_exitMarker.Length != 0 && Volatile.Read(ref _abnormalExit) == 0)
            WriteExitMarker(_exitMarker, CleanExitToken);
    }

    internal static bool WriteExitMarker(string path, string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes(token + Environment.NewLine + Stamp());
            return ArtifactFileWriter.Publish(path, stream => stream.Write(bytes), "crash-log.exit-marker", "state", null);
        }
        catch (Exception error)
        {
            FailureLog.Write("crash-log.write-exit-marker", error);
            return false;
        }
    }

    // ───────────────────────────── 文件准备 / 写盘 ─────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    private const uint FileAppendData = 0x00000004;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenAlways = 4;
    private const uint FileFlagWriteThrough = 0x80000000;

    private static bool IsOpen(IntPtr handle) => handle != IntPtr.Zero && handle != new IntPtr(-1);

    private enum CrashWrite { Complete, Unavailable, Failed, Short }

    private static CrashWrite TryWriteCrashFile(IntPtr handle, IntPtr buffer, uint length, out uint code)
    {
        code = 0;
        if (!IsOpen(handle)) return CrashWrite.Unavailable;
        if (!WriteFile(handle, buffer, length, out var written, IntPtr.Zero))
        {
            code = unchecked((uint)Marshal.GetLastPInvokeError());
            return CrashWrite.Failed;
        }
        if (written == length) return CrashWrite.Complete;
        code = written;
        return CrashWrite.Short;
    }

    private static bool WriteManagedCrashFile(IntPtr handle, IntPtr buffer, uint length, bool emergency)
    {
        switch (TryWriteCrashFile(handle, buffer, length, out var code))
        {
            case CrashWrite.Complete:
                return true;
            case CrashWrite.Failed:
                FailureLog.Write(emergency ? "crash-log.write-emergency" : "crash-log.write-primary", code: unchecked((int)code));
                break;
            case CrashWrite.Short:
                // A successful short write does not set a meaningful Win32 last-error value.
                FailureLog.Write(emergency ? "crash-log.short-write-emergency" : "crash-log.short-write-primary", code: unchecked((int)code));
                break;
        }
        return false;
    }

    private static void PrepareCrashFile()
    {
        _crashFile = OpenCrashFile(PrimaryCrashLogPath, "crash-log.open-primary");
        if (FailureLog.EmergencyDirectory is { } emergency)
            _emergencyCrashFile = OpenCrashFile(Path.Combine(emergency, "crash-fallback.log"), "crash-log.open-emergency");
        _nativeRecordBuffers = Marshal.AllocHGlobal(CrashBufferSize * NativeRecordSlots);
    }

    private static IntPtr OpenCrashFile(string path, string stage)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RotateIfTooLarge(path);
            var handle = CreateFileW(path, FileAppendData, FileShareReadWriteDelete, IntPtr.Zero,
                OpenAlways, FileFlagWriteThrough, IntPtr.Zero);
            if (!IsOpen(handle)) FailureLog.Write(stage, code: Marshal.GetLastPInvokeError());
            return handle;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error);
            return IntPtr.Zero;
        }
    }

    private static void RotateIfTooLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxCrashLogBytes)
            {
                return;
            }

            var archive = path + ".1";
            if (File.Exists(archive))
            {
                File.Delete(archive);
            }

            File.Move(path, archive);
        }
        catch (Exception error) { FailureLog.Write("crash-log.rotate", error); }
    }

    private static void WriteRaw(string text)
    {
        lock (_writeLock)
        {
            var bytes = Encoding.UTF8.GetBytes(text);

            var unmanaged = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
            try
            {
                Marshal.Copy(bytes, 0, unmanaged, bytes.Length);
                if (WriteManagedCrashFile(_crashFile, unmanaged, (uint)bytes.Length, emergency: false)) return;
                if (WriteManagedCrashFile(_emergencyCrashFile, unmanaged, (uint)bytes.Length, emergency: true)) return;
            }
            finally
            {
                Marshal.FreeHGlobal(unmanaged);
            }

            try { Append(PrimaryCrashLogPath); }
            catch (Exception error)
            {
                FailureLog.Write("crash-log.reopen-primary", error);
                if (FailureLog.EmergencyDirectory is not { } emergency) throw;
                Append(Path.Combine(emergency, "crash-fallback.log"));
            }
        }

        void Append(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, text, new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// 附上业务日志末尾若干行。崩溃现场最值钱的往往不是栈，而是"崩之前最后在干什么"——
    /// 这一段是那句经验判断的自动化版本。
    /// </summary>
    private static void AppendTail(StringBuilder builder, int lines)
    {
        try
        {
            var dir = AppPaths.LogDir;
            if (!Directory.Exists(dir))
            {
                return;
            }

            var latest = Directory.GetFiles(dir, "*.log")
                .Where(p => !Path.GetFileName(p).StartsWith(CrashFileName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is null)
            {
                return;
            }

            using var stream = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var bytes = new byte[(int)Math.Min(length, 64 * 1024)];
            stream.Position = length - bytes.Length;
            var bytesRead = stream.ReadAtLeast(bytes, bytes.Length, false);
            using var reader = new StringReader(Encoding.UTF8.GetString(bytes, 0, bytesRead));
            if (length > bytes.Length) reader.ReadLine(); // Skip the partial line at the start of the window.
            var tail = new Queue<string>(lines);
            while (reader.ReadLine() is { } line)
            {
                if (tail.Count == lines) tail.Dequeue();
                tail.Enqueue(line);
            }
            builder.AppendLine("  ---- 业务日志末尾（" + Path.GetFileName(latest) + "） ----");
            foreach (var line in tail)
            {
                builder.Append("    ").AppendLine(line.TrimEnd());
            }
        }
        catch (Exception error) { FailureLog.Write("crash-log.read-business-tail", error); }
    }

    // ───────────────────────────── 冒烟测试钩子（internal，不参与生产流程） ─────────────────────────────

    /// <summary>
    /// 造一条假的崩溃记录并返回渲染结果，**只供冒烟验证原生路径的正确性**。
    ///
    /// 为什么要专门开这个口子：原生路径的正确性（模块查找、十六进制、历法换算）
    /// 靠源码形状断言验不出来 —— 那只能证明"代码长什么样"，证明不了"算出来对不对"。
    /// 而真正触发一次 access violation 来验证，等于把测试进程自己搞崩。
    /// 所以这里让冒烟能直接调渲染逻辑、对着已知输入核对输出。
    ///
    /// 与异常过滤器共用同一记录写法。测试记录用独立的缓冲区。
    /// </summary>
    internal static string RenderNativeRecordForTest(uint exceptionCode, ulong faultAddress, ulong accessedAddress, uint operation)
    {
        PrepareForTest();

        var record = Marshal.AllocHGlobal(Marshal.SizeOf<TestExceptionRecord>());
        var pointers = Marshal.AllocHGlobal(IntPtr.Size);
        var nativeBuffer = Marshal.AllocHGlobal(CrashBufferSize);
        try
        {
            Marshal.StructureToPtr(new TestExceptionRecord
            {
                Code = exceptionCode,
                ChainedRecord = new IntPtr(0x1111),
                ExceptionAddress = unchecked((IntPtr)(nuint)faultAddress),
                ParameterCount = 2,
                Operation = unchecked((IntPtr)(nuint)operation),
                AccessedAddress = unchecked((IntPtr)(nuint)accessedAddress),
            }, record, fDeleteOld: false);
            Marshal.WriteIntPtr(pointers, 0, record);

            var length = new NativeRecordWriter(nativeBuffer).Build(pointers);
            if (length <= 0)
            {
                return string.Empty;
            }

            var buffer = new byte[length];
            Marshal.Copy(nativeBuffer, buffer, 0, length);
            return Encoding.UTF8.GetString(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(record);
            Marshal.FreeHGlobal(pointers);
            Marshal.FreeHGlobal(nativeBuffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestExceptionRecord
    {
        internal uint Code;
        internal uint Flags;
        internal IntPtr ChainedRecord;
        internal IntPtr ExceptionAddress;
        internal uint ParameterCount;
        internal IntPtr Operation;
        internal IntPtr AccessedAddress;
    }

    /// <summary>测试只准备模块快照，避免替换测试进程的异常过滤器。</summary>
    internal static void PrepareForTest()
    {
        lock (_writeLock)
        {
            if (_moduleSnapshot == IntPtr.Zero) SnapshotModules();
        }
    }

    /// <summary>快照诊断（供冒烟排查用）：行数、字节数、首行原文。</summary>
    internal static string DescribeModuleSnapshot()
    {
        if (_moduleSnapshot == IntPtr.Zero)
        {
            return "(快照为空)";
        }

        var firstLineEnd = 0;
        while (firstLineEnd < _moduleSnapshotLength
            && Marshal.ReadByte(_moduleSnapshot, firstLineEnd) != (byte)'\n')
        {
            firstLineEnd++;
        }

        var first = new byte[firstLineEnd];
        Marshal.Copy(_moduleSnapshot, first, 0, firstLineEnd);
        return $"行数={_moduleLineCount} 字节={_moduleSnapshotLength} 首行={Encoding.ASCII.GetString(first)}";
    }

    // ───────────────────────────── 小工具 ─────────────────────────────

    private static string Indent(string text) => "    " + text.Replace("\n", "\n    ");

    private static string Stamp() => "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "]";

    private static int CurrentManagedThreadId()
    {
        try
        {
            return Environment.CurrentManagedThreadId;
        }
        catch
        {
            return -1;
        }
    }
}
