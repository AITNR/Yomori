// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.Threading;
using Yomori.Watchdog;

namespace Yomori.Services;

/// <summary>从后台线程探测主窗口，将假死和线程快照记录到运行诊断。</summary>
public static class UiHangWatchdog
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RereportInterval = TimeSpan.FromSeconds(60);
    private const int ProbeTimeoutMs = 3000;
    private const int FailuresBeforeReport = 2;
    private static readonly object Gate = new();

    private static volatile bool _installed;
    private static volatile bool _stopping;

    public static bool Installed => _installed;

    public static void Install(IntPtr hwnd)
    {
        lock (Gate)
        {
            if (_installed) return;
            if (hwnd == IntPtr.Zero)
            {
                FailureLog.Write("ui-watchdog.window-unavailable", level: FailureLog.Level.Warning);
                return;
            }

            _installed = true;
            _stopping = false;
            try
            {
                var thread = new Thread(() => Loop(hwnd))
                {
                    IsBackground = true,
                    Name = "yomori-ui-hang-watchdog",
                    Priority = ThreadPriority.BelowNormal,
                };
                thread.Start();
            }
            catch (Exception error)
            {
                _installed = false;
                FailureLog.Write("ui-watchdog.start-thread", error);
            }
        }
    }

    public static void Stop() => _stopping = true;

    private static void Loop(IntPtr hwnd)
    {
        var probeFailure = new FailureLog.RepeatedFailure("ui-watchdog.probe");
        var observation = new HangObservation(FailuresBeforeReport, RereportInterval);
        try
        {
            while (!_stopping)
            {
                try { Thread.Sleep(ProbeInterval); }
                catch (ThreadInterruptedException error)
                {
                    FailureLog.Write("ui-watchdog.wait-interrupted", error, observation.Id);
                    continue;
                }
                if (_stopping) break;

                HangProbe.ProbeObservation sample;
                try
                {
                    sample = HangProbe.Probe(hwnd, ProbeTimeoutMs);
                    probeFailure.End(recovered: true);
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.ui-hang-watchdog.loop.6475154a", handledRoute: true);
                    probeFailure.Report(error, observation.Id);
                    continue;
                }

                if (observation.Observe(sample, Stopwatch.GetTimestamp()) is { } change) Report(change);
                if (sample.Result == HangProbe.ProbeResult.WindowGone) break;
            }
        }
        catch (Exception error) { FailureLog.Write("ui-watchdog.loop", error, observation.Id); }
        finally
        {
            probeFailure.End(recovered: false);
            lock (Gate) _installed = false;
        }
    }

    private static void Report(HangObservation.Change change)
    {
        var level = change.Stage is "detected" or "ongoing" ? FailureLog.Level.Warning : FailureLog.Level.Info;
        FailureLog.Write("ui-watchdog.hang-" + change.Stage, correlation: change.Id, code: change.NativeError,
            level: level, observations: change.Failures, elapsedMs: change.ElapsedMs);
        var note = change.Stage switch
        {
            "detected" => $"UI 线程无响应（卡死）：连续 {change.Failures} 次探测失败，每次 {ProbeTimeoutMs} 毫秒。Win32={change.NativeError}。",
            "ongoing" => $"UI 线程仍无响应（已持续 {change.ElapsedMs / 1000} 秒）。",
            "recovered" => $"UI 线程无响应已恢复（本次持续 {change.ElapsedMs / 1000} 秒）。",
            _ => $"UI 线程无响应观察结束：窗口已关闭，历时 {change.ElapsedMs / 1000} 秒。",
        };
        CrashLog.WriteNote($"{note} 诊断编号 {change.Id}。");
        if (change.Stage is not ("detected" or "ongoing")) return;

        try
        {
            var snapshot = HangProbe.CaptureThreads(Environment.ProcessId);
            if (snapshot.Threads is { } threads)
                CrashLog.WriteNote(HangProbe.FormatThreads(threads));
            else
                FailureLog.Write("ui-watchdog.threads-" + snapshot.Failure, correlation: change.Id,
                    code: snapshot.Code, observations: snapshot.Count);
        }
        catch (Exception error) { FailureLog.Write("ui-watchdog.capture-threads", error, change.Id); }
    }
}
