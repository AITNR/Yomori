using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Yomori.Models;
using MonitorDiagnostics = Yomori.Services.Scripting.ScriptMonitorProbe.MonitorDiagnostics;

namespace Yomori.Services.Scripting;

/// <summary>Startup confirmation/relay observations. The caller retains process ownership and stop signaling.</summary>
internal static class ScriptLaunchConfirmation
{
    private const double LaunchConfirmSeconds = 2.0;
    /// <summary>
    /// 直接进程秒退后确认"是否由新进程接力"的最长等待（秒）。
    /// 提权重启要过 UAC、新实例要初始化，给 10 秒足够；太长会把真崩溃的判定拖慢。
    /// </summary>
    internal const double LaunchRelayGraceSeconds = 10.0;

    /// <summary>Waits for one observable OK worker; never tracks, closes or replaces a process handle.</summary>
    internal static IMonitoredProcess? WaitForOkWorker(Func<double> elapsedSeconds, Func<bool> interrupted,
        Func<IMonitoredProcess?> probe, Action endObservation, Action<int> waitPoll)
    {
        while (elapsedSeconds() < LaunchRelayGraceSeconds)
        {
            if (interrupted()) break;
            var worker = probe();
            endObservation();
            if (worker is not null) return worker;
            waitPoll(100);
        }
        return null;
    }

    internal static bool ConfirmLaunchSuccess(
        TaskConfig task,
        IMonitoredProcess process,
        string name,
        Stopwatch stopwatch,
        MonitorSpec monitorSpec,
        MonitorDiagnostics windowDiagnostics,
        Func<bool> interrupted,
        Action waitIfPaused,
        Action<int> waitPoll,
        Func<IMonitoredProcess, int?> poll,
        Action<bool> observe,
        Func<MonitorSpec, MonitorDiagnostics, (bool Present, string Keyword, bool Complete)> sample,
        Func<TaskConfig, string?, List<string>> processNames,
        Action<string> Log,
        Action<string, string> MarkTaskError)
    {
        while (stopwatch.Elapsed.TotalSeconds < LaunchConfirmSeconds)
        {
            waitIfPaused();
            if (interrupted())
            {
                return false;
            }

            var exitCode = poll(process);
            observe(exitCode.HasValue);
            if (exitCode is not null)
            {
                var (present, matchedKeyword, _) = sample(monitorSpec, windowDiagnostics);
                if (present)
                {
                    Log($"任务「{name}」直接进程已退出，但已检测到{monitorSpec.Label}「{matchedKeyword}」，判定启动成功。");
                    return true;
                }

                // 直接进程秒退 ≠ 启动失败：提权重启（BetterGI 未以管理员运行时会 runas 重启自己并
                // 用退出码 553 退出）、单实例转发都会让原进程立刻退出、由新进程接手。
                // 给它一个短窗口确认是否真的被"接力"起来了。
                if (TryConfirmRelayLaunch(task, name, stopwatch, monitorSpec, windowDiagnostics, interrupted, waitIfPaused, waitPoll, sample, processNames, Log))
                {
                    return true;
                }
                if (interrupted()) return false;

                var message = $"工作出现了问题！！！任务「{name}」运行出现问题或者提前退出了，退出码：{exitCode}。";
                Log(message);
                MarkTaskError(message, name);
                return false;
            }

            waitPoll(200);
        }

        Log($"任务「{name}」启动确认通过：进程稳定运行超过 {(int)LaunchConfirmSeconds} 秒。");
        return true;
    }

    /// <summary>
    /// 接力判定：直接进程已退出、监控目标还没出现时，等一小会儿看真正的程序有没有被"接力"起来。
    ///
    /// 典型场景：BetterGI 检测到自己不是管理员就用 runas 提权重启，原进程带着退出码 553 秒退，
    /// 提权后的新实例才是我要等的那个（它起来后才会拉起原神窗口，监控目标短期内本就不该出现）。
    /// 单实例程序同理：新实例把参数转给已在运行的实例后就退出。
    ///
    /// 命中条件（任一）：① 监控目标出现；② 与脚本/任务登记同名的进程又在跑。
    /// 命中即判启动成功 —— 后续由主循环继续按监控目标等待完成。
    /// 纯"等待直接进程"模式没有接力可言（退出就是结束），直接返回 false。
    /// </summary>
    private static bool TryConfirmRelayLaunch(
        TaskConfig task,
        string name,
        Stopwatch stopwatch,
        MonitorSpec monitorSpec,
        MonitorDiagnostics windowDiagnostics,
        Func<bool> interrupted,
        Action waitIfPaused,
        Action<int> waitPoll,
        Func<MonitorSpec, MonitorDiagnostics, (bool Present, string Keyword, bool Complete)> sample,
        Func<TaskConfig, string?, List<string>> processNames,
        Action<string> Log)
    {
        if (monitorSpec.Kind == MonitorKinds.Direct)
        {
            return false;
        }

        var relayNames = processNames(task, task.ScriptPath);
        if (relayNames.Count == 0)
        {
            var fallback = Path.GetFileNameWithoutExtension(task.ScriptPath.Trim());
            if (fallback.Length > 0)
            {
                relayNames.Add(fallback);
            }
        }

        while (stopwatch.Elapsed.TotalSeconds < LaunchRelayGraceSeconds)
        {
            waitIfPaused();
            if (interrupted())
            {
                return false;
            }

            var (present, matchedKeyword, _) = sample(monitorSpec, windowDiagnostics);
            if (present)
            {
                Log($"任务「{name}」直接进程已退出，但已检测到{monitorSpec.Label}「{matchedKeyword}」，判定为提权/单实例接力成功。");
                return true;
            }

            foreach (var candidate in relayNames)
            {
                if (ProcessHelper.IsProcessNameRunning(candidate))
                {
                    Log($"任务「{name}」直接进程已退出，但检测到同名进程「{candidate}」在运行，判定为提权/单实例接力成功。");
                    return true;
                }
            }

            waitPoll(300);
        }

        return false;
    }
}
