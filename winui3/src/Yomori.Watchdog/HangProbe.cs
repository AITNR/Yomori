// -*- coding: utf-8 -*-
// 外置 UI 看门狗核心：进程外探测主控端是否整窗假死。
//
// 为什么必须放在进程外（2026-10-16 三次漏报后的结论）：
//   进程内看门狗（Services/UiHangWatchdog.cs）用自己的后台线程 + SendMessageTimeout 探测，
//   逻辑本身是对的，但真实冻结场景是 68 个线程一起卡住、连低优先级后台线程都得不到调度，
//   于是看门狗自己也跑不起来 → 什么都没记下。实测三次（10-12 / 10-15 / 10-16）全部漏报。
//
//   放到独立进程后，主控端怎么卡都影响不到本进程，探测一定还能跑。
//
// 探测判据（与进程内版一致，踩过三次坑后固化，详见 RdpView 侧文档 §10）：
//   rc != 0                      → 响应了，活着
//   rc == 0 且 IsWindow(hwnd)    → 窗口还在却不响应 = 假死
//   rc == 0 且 !IsWindow(hwnd)   → 窗口没了 = 正在关，不报
//   ⚠️ 不要看 GetLastError（卡死时会出现 1460 / 0 / 1400，毫无规律）
//   ⚠️ 不要看 IsHungAppWindow（卡在 WrLpcReply 时它返回 false）
//
// 发现假死后做三件事：
//   ① 写日志（主控端 logs/watchdog.log，与 crash.log 分开，便于区分）
//   ② 抓目标进程全部线程状态快照（NtQuerySystemInformation，一次系统调用）
//   ③ 连续假死超过阈值 → 触发一次崩溃转储（createdump / MiniDumpWriteDump），
//      让「假死」也能留下可分析的栈，而不只是文字描述
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Watchdog;

/// <summary>目标进程的一次线程状态快照（一行一个线程）。</summary>
public sealed class ThreadSnapshot
{
    public uint Tid;
    public uint ContextSwitches;
    public long KernelMs;
    public long UserMs;
    public uint State;
    public uint WaitReason;
}

/// <summary>同一窗口上的卡顿观测。探测异常不提交结果，窗口消失单独结束观测。</summary>
internal sealed class HangObservation(int failuresBeforeReport, TimeSpan repeatInterval)
{
    private int _failures;
    private string? _id;
    private long _started;
    private long _lastReport;

    internal readonly record struct Change(string Stage, string Id, int Failures, long ElapsedMs, int NativeError);

    internal string? Id => _id;
    internal TimeSpan Duration(long now) => _id is null ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_started, now);

    internal Change? Observe(HangProbe.ProbeObservation sample, long now)
    {
        if (sample.Result != HangProbe.ProbeResult.Hung)
        {
            Change? ended = _id is { } id
                ? new Change(sample.Result == HangProbe.ProbeResult.Alive ? "recovered" : "target-ended",
                    id, _failures, (long)Duration(now).TotalMilliseconds, sample.NativeError)
                : null;
            _failures = 0;
            _id = null;
            return ended;
        }

        if (++_failures < failuresBeforeReport) return null;
        if (_id is null)
        {
            _id = Guid.NewGuid().ToString("N")[..12];
            _started = _lastReport = now;
            return new("detected", _id, _failures, 0, sample.NativeError);
        }

        if (Stopwatch.GetElapsedTime(_lastReport, now) < repeatInterval) return null;
        _lastReport = now;
        return new("ongoing", _id, _failures, (long)Duration(now).TotalMilliseconds, sample.NativeError);
    }
}

/// <summary>
/// 对指定窗口句柄做无响应探测，并能在需要时抓取目标进程的线程快照。
/// 静态工具类：不持有状态，便于测试与复用。
/// </summary>
public static class HangProbe
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass, IntPtr buffer, int bufferLength, out int returnLength);

    private const uint WmNull = 0x0000;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int MaxSnapshotBytes = 1 << 27;

    /// <summary>NtQuerySystemInformation 进程块内线程数组的起始偏移（x64）。</summary>
    private const int ThreadArrayOffset = 256;

    /// <summary>SYSTEM_THREAD_INFORMATION 在 x64 上的大小。</summary>
    private const int ThreadEntrySize = 80;

    private static readonly string[] ThreadStates =
    {
        "Initialized", "Ready", "Running", "Standby", "Terminated",
        "Waiting", "Transition", "DeferredReady", "GateWaitObsolete", "WaitingForProcessInSwap",
    };

    private static readonly string[] WaitReasons =
    {
        "Executive", "FreePage", "PageIn", "PoolAllocation", "DelayExecution", "Suspended", "UserRequest",
        "WrExecutive", "WrFreePage", "WrPageIn", "WrPoolAllocation", "WrDelayExecution", "WrSuspended",
        "WrUserRequest", "WrEventPair", "WrQueue", "WrLpcReceive", "WrLpcReply", "WrVirtualMemory",
        "WrPageOut", "WrRendezvous", "WrKeyedEvent", "WrTerminated", "WrProcessInSwap",
        "WrCpuRateControl", "WrCalloutStack", "WrKernel", "WrResource", "WrPushLock", "WrMutex",
        "WrQuantumEnd", "WrDispatchInt", "WrPreempted", "WrYieldExecution", "WrFastMutex",
        "WrGuardedMutex", "WrRundown", "WrAlertByThreadId", "WrDeferredPreempt", "WrPhysicalFault",
    };

    /// <summary>探测结果。</summary>
    public enum ProbeResult
    {
        /// <summary>窗口正常响应。</summary>
        Alive,

        /// <summary>窗口存在但无响应 —— 假死。</summary>
        Hung,

        /// <summary>窗口已不存在（应用正在关）。</summary>
        WindowGone,
    }

    internal readonly record struct ProbeObservation(ProbeResult Result, int NativeError);
    internal readonly record struct ThreadCapture(List<ThreadSnapshot>? Threads, string? Failure = null,
        int? Code = null, int? Count = null);

    /// <summary>按响应和窗口存在性判定，原始 Win32 错误供诊断对照。</summary>
    internal static ProbeObservation Probe(IntPtr hwnd, int timeoutMs)
    {
        IntPtr result;
        var rc = SendMessageTimeout(
            hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, (uint)timeoutMs, out result);

        if (rc != 0)
        {
            return new(ProbeResult.Alive, 0);
        }

        var nativeError = Marshal.GetLastPInvokeError();
        return new(IsWindow(hwnd) ? ProbeResult.Hung : ProbeResult.WindowGone, nativeError);
    }

    /// <summary>
    /// 抓取指定进程的线程状态，返回可区分的查询、格式和进程查找结果。
    /// </summary>
    internal static ThreadCapture CaptureThreads(int pid)
    {
        if (IntPtr.Size != 8) return new(null, "unsupported-layout", IntPtr.Size);
        var buffer = IntPtr.Zero;
        try
        {
            var length = 1 << 22;
            while (true)
            {
                buffer = Marshal.AllocHGlobal(length);
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, length, out var used);
                if (status == 0)
                    return used <= length ? ReadThreadSnapshot(buffer, used, pid) : new(null, "invalid-length", used);
                if (status != StatusInfoLengthMismatch) return new(null, "query", status);
                if (length == MaxSnapshotBytes || used > MaxSnapshotBytes)
                    return new(null, "buffer-limit", status, Math.Max(length, used));

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                length = Math.Min(MaxSnapshotBytes, Math.Max(length * 2, used));
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    internal static ThreadCapture ReadThreadSnapshot(IntPtr buffer, int length, int pid)
    {
        if (buffer == IntPtr.Zero || length < ThreadArrayOffset) return new(null, "invalid-length", length);

        var offset = 0;
        while (length - offset >= ThreadArrayOffset)
        {
            var cursor = IntPtr.Add(buffer, offset);
            var remaining = length - offset;
            var next = Marshal.ReadInt32(cursor, 0);
            if (next != 0 && (next < ThreadArrayOffset || next > remaining - ThreadArrayOffset))
                return new(null, "invalid-entry-offset", next, offset);

            if (Marshal.ReadIntPtr(cursor, 80).ToInt64() == pid)
            {
                var threadCount = Marshal.ReadInt32(cursor, 4);
                var blockLength = next == 0 ? remaining : next;
                if (threadCount < 0 || threadCount > (blockLength - ThreadArrayOffset) / ThreadEntrySize)
                    return new(null, "invalid-thread-count", threadCount, blockLength);

                var list = new List<ThreadSnapshot>(threadCount);
                for (var i = 0; i < threadCount; i++)
                {
                    var entry = IntPtr.Add(cursor, ThreadArrayOffset + i * ThreadEntrySize);
                    list.Add(new ThreadSnapshot
                    {
                        KernelMs = Marshal.ReadInt64(entry, 0) / 10000,
                        UserMs = Marshal.ReadInt64(entry, 8) / 10000,
                        Tid = (uint)Marshal.ReadInt32(entry, 48),
                        ContextSwitches = (uint)Marshal.ReadInt32(entry, 64),
                        State = (uint)Marshal.ReadInt32(entry, 68),
                        WaitReason = (uint)Marshal.ReadInt32(entry, 72),
                    });
                }
                return new(list);
            }

            if (next == 0) return new(null, "process-not-found");
            offset += next;
        }
        return new(null, "invalid-length", length);
    }

    /// <summary>把线程快照格式化成可读文本（按 ctxSw 降序，最活跃的排前面）。</summary>
    public static string FormatThreads(List<ThreadSnapshot> threads, int maxRows = 128)
    {
        var ordered = new List<ThreadSnapshot>(threads);
        ordered.Sort(static (a, b) => b.ContextSwitches.CompareTo(a.ContextSwitches));

        var builder = new StringBuilder();
        builder.Append("  进程 ").Append(threads.Count).AppendLine(" 个线程：");

        var limit = Math.Min(ordered.Count, maxRows);
        for (var i = 0; i < limit; i++)
        {
            var t = ordered[i];
            var state = t.State < ThreadStates.Length
                ? ThreadStates[t.State]
                : "st" + t.State.ToString(CultureInfo.InvariantCulture);
            var reason = t.WaitReason < WaitReasons.Length
                ? WaitReasons[t.WaitReason]
                : "wr" + t.WaitReason.ToString(CultureInfo.InvariantCulture);

            builder.Append("    tid=").Append(t.Tid.ToString(CultureInfo.InvariantCulture))
                .Append("  ").Append(state.PadRight(12))
                .Append(' ').Append(reason.PadRight(20))
                .Append(" ctxSw=").Append(t.ContextSwitches.ToString(CultureInfo.InvariantCulture))
                .Append(" cpuK=").Append(t.KernelMs.ToString(CultureInfo.InvariantCulture)).Append("ms")
                .Append(" cpuU=").Append(t.UserMs.ToString(CultureInfo.InvariantCulture)).Append("ms")
                .AppendLine();
        }

        if (limit < ordered.Count)
        {
            builder.Append("    …另有 ").Append(ordered.Count - limit).AppendLine(" 个线程未列出");
        }

        return builder.ToString().TrimEnd();
    }
}
