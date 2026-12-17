// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 记录并查询「我们启动的上游工具进程树还在不在跑」。
/// </summary>
/// <remarks>
/// <para><b>为什么需要它</b>（2026-10-26 检查记录 P0）：隐藏桌面上启动的安装器只返回一个 PID，
/// 之后没人再关心它还活着没有。180 秒超时后流程把事务记成失败就返回了，可那个安装器
/// 可能正在写 ServiceDll / 注册表 / 安装目录。用户紧接着点卸载或还原，两边就会互相抢文件。</para>
/// <para><b>为什么不止看根进程</b>：上游工具会拉起子进程（<c>reg.exe</c>、<c>netsh</c>、
/// <c>RDP_CnC.exe</c>），根进程退出不代表它们停了。所以按 Toolhelp 快照里的父进程关系
/// 把整棵子树算出来。</para>
/// <para><b>为什么记启动时间</b>：PID 会被系统复用。只比 PID 会把「别人的进程」当成我们的工具，
/// 于是永远拦着用户不放；比一下启动时间就能区分。</para>
/// <para><b>为什么不主动结束</b>：计划书 6.2 明确不强制结束正在写系统文件的工具。
/// 这里只负责如实回答「还在不在」，把结论交给流程决定等还是拦。</para>
/// </remarks>
public static class RdpToolProcessTree
{
    internal enum ProcessState { Exited, Running, Unverified }
    internal readonly record struct ProcessObservation(ProcessState State, string Detail);

    /// <summary>把一个刚启动的进程记成可查询的记录。进程已退出或读不到启动时间时返回 null。</summary>
    public static RdpToolProcessRecord? Capture(int pid, string role, string path = "")
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            var startUtc = process.StartTime.ToUniversalTime();

            return new RdpToolProcessRecord
            {
                Pid = pid,
                Name = process.ProcessName,
                Path = path,
                StartTimeUtcTicks = startUtc.Ticks,
                Role = role,
            };
        }
        catch (ArgumentException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-tool-process-tree.capture.2bb7b34b", handledRoute: true);
            return null;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-tool.capture-process", error, level: FailureLog.Level.Warning);
            return null;
        }
    }

    /// <summary>查询是否发现这条记录对应的进程树仍在运行。</summary>
    public static (bool Alive, string Detail) Check(RdpToolProcessRecord record, string? correlation = null)
    {
        var result = Observe(record, correlation);
        return result.State == ProcessState.Running ? (true, result.Detail) : (false, "");
    }

    internal static ProcessObservation Observe(RdpToolProcessRecord record, string? correlation)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var processes = Snapshot(out var complete, correlation);
        return Observe(record, processes, complete, ReadProcessStartTime, correlation);
    }

    internal static ProcessObservation Observe(RdpToolProcessRecord record, List<RdpProcess> processes, bool complete,
        Func<int, long?> readStartTime, string correlation)
    {
        if (record.Pid <= 0)
        {
            Record("rdp-tool.invalid-process-id", FailureLog.Level.Warning);
            return new(ProcessState.Unverified, "工具进程号无效");
        }

        var rootIndex = IndexOfPid(processes, record.Pid);
        var reused = false;
        var identityUnknown = false;
        var alive = new List<string>();
        if (rootIndex >= 0)
        {
            var root = processes[rootIndex];
            if (record.StartTimeUtcTicks <= 0)
            {
                Record("rdp-tool.process-pid-only", FailureLog.Level.Warning);
                alive.Add($"{root.Name}(pid {root.Pid})");
            }
            else
            {
                try
                {
                    var ticks = readStartTime(record.Pid);
                    if (ticks is null)
                    {
                        Record("rdp-tool.process-gone-on-query", FailureLog.Level.Info);
                    }
                    else if (ticks == record.StartTimeUtcTicks)
                    {
                        alive.Add($"{root.Name}(pid {root.Pid})");
                    }
                    else
                    {
                        reused = true;
                        Record("rdp-tool.process-pid-reused", FailureLog.Level.Info);
                    }
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-tool-process-tree.observe.51e522fa", handledRoute: true);
                    identityUnknown = true;
                    Record("rdp-tool.read-process-start-time", FailureLog.Level.Warning, error);
                }
            }
        }

        var ambiguousDescendants = 0;
        foreach (var process in processes)
        {
            if (process.Pid == record.Pid || !IsDescendantOf(processes, process, record.Pid)) continue;
            if (reused || identityUnknown || (!complete && rootIndex < 0)) ambiguousDescendants++;
            else alive.Add($"{process.Name}(pid {process.Pid})");
        }

        if (ambiguousDescendants > 0)
        {
            Record("rdp-tool.process-descendants-unverified", FailureLog.Level.Warning, count: ambiguousDescendants);
            return new(ProcessState.Unverified, "无法确认这些子进程是否属于上一次工具运行");
        }
        if (alive.Count > 0) return new(ProcessState.Running, string.Join("、", alive));
        if (!complete || identityUnknown)
        {
            Record("rdp-tool.process-tree-unverified", FailureLog.Level.Warning, count: processes.Count);
            return new(ProcessState.Unverified, complete ? "工具进程身份查询失败" : "进程快照不完整");
        }
        return new(ProcessState.Exited, "");

        void Record(string operation, FailureLog.Level level, Exception? error = null, int? count = null) =>
            FailureLog.Write(operation, error, correlation, record.Pid, level, observations: count);
    }

    /// <summary>检查账本里的阻塞型工具是否仍在运行。</summary>
    public static bool AnyBlockingAlive(IEnumerable<RdpToolProcessRecord> records, out string detail) =>
        AnyBlockingAlive(records, out detail, out _, null);

    internal static bool AnyBlockingAlive(IEnumerable<RdpToolProcessRecord> records, out string detail,
        out int unverified, string? correlation)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var entries = records.ToArray();
        unverified = entries.Count(record => record is null);
        if (unverified > 0)
            FailureLog.Write("rdp-tool.transaction-process-record-invalid", correlation: correlation,
                level: FailureLog.Level.Warning, observations: unverified);
        var blocking = entries.Where(record => record is not null &&
            string.Equals(record.Role, RdpToolProcessRecord.RoleBlocking, StringComparison.Ordinal)).ToArray();
        if (blocking.Length == 0)
        {
            detail = "";
            return false;
        }

        var processes = Snapshot(out var complete, correlation);
        var alive = new List<string>();
        foreach (var record in blocking)
        {
            var result = Observe(record, processes, complete, ReadProcessStartTime, correlation);
            if (result.State == ProcessState.Running) alive.Add(result.Detail);
            if (result.State == ProcessState.Unverified) unverified++;
        }

        detail = string.Join("；", alive);
        return detail.Length > 0;
    }

    /// <summary>按可执行文件名找进程（用于报告上游安装器拉起的 <c>RDP_CnC.exe</c> 残留）。</summary>
    public static IReadOnlyList<(int Pid, string Name)> FindByName(string exeNameWithoutExtension)
    {
        var result = new List<(int, string)>();

        foreach (var process in Snapshot())
        {
            if (process.Name.Equals(exeNameWithoutExtension, StringComparison.OrdinalIgnoreCase))
            {
                result.Add((process.Pid, process.Name));
            }
        }

        return result;
    }

    /// <summary>读一份进程快照（PID / 父 PID / 映像名），保留已枚举的条目。</summary>
    public static List<RdpProcess> Snapshot(string? correlation = null) => Snapshot(out _, correlation);

    private static List<RdpProcess> Snapshot(out bool complete, string? correlation)
    {
        var snapshot = ProcessHelper.SnapshotProcesses(out complete, correlation);
        if (!complete)
        {
            FailureLog.Write("rdp-tool.process-snapshot-incomplete", correlation: correlation,
                level: FailureLog.Level.Warning, observations: snapshot.Count);
        }

        return snapshot.ConvertAll(entry => new RdpProcess(entry.Pid, entry.ParentPid, entry.Name));
    }

    /// <summary>一条进程快照记录。</summary>
    public readonly record struct RdpProcess(int Pid, int ParentPid, string Name);

    /// <summary>父链能不能一路走到 <paramref name="ancestorPid"/>。</summary>
    private static bool IsDescendantOf(List<RdpProcess> all, RdpProcess process, int ancestorPid)
    {
        var current = process;
        // 深度上限防环（父 PID 关系出现环只可能是数据异常，但不能让它把流程卡死）
        for (var depth = 0; depth < 64; depth++)
        {
            if (current.ParentPid == ancestorPid && current.Pid != ancestorPid)
            {
                return true;
            }

            if (current.ParentPid <= 0 || current.ParentPid == current.Pid)
            {
                return false;
            }

            var parentIndex = IndexOfPid(all, current.ParentPid);
            if (parentIndex < 0)
            {
                return false;
            }

            current = all[parentIndex];
        }

        return false;
    }

    /// <summary>按 PID 找下标；找不到返回 -1（结构体不能用 <c>List.Find</c>，它返回 default 而不是 null）。</summary>
    private static int IndexOfPid(List<RdpProcess> all, int pid)
    {
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Pid == pid)
            {
                return i;
            }
        }

        return -1;
    }

    private static long? ReadProcessStartTime(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-tool-process-tree.read-process-start.728607f6", handledRoute: true);
            return null;
        }
        using (process)
        {
            return process.StartTime.ToUniversalTime().Ticks;
        }
    }
}
