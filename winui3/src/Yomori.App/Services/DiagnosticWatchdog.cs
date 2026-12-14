using System.Diagnostics;
using System.Globalization;

namespace Yomori.Services;

/// <summary>
/// 本次运行的故障转储开关。测试版构建默认开启、正式版默认关闭；
/// 无论默认值如何，用户都能在设置页手动开关，且只影响当前进程。
/// 外置看门狗只监视发起采集的那一个进程/窗口，并随进程退出。
/// </summary>
internal static class DiagnosticWatchdog
{
    private static Process? _worker;
    private static CrashDumpSignal? _signal;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>本次运行的默认状态（由构建版本决定，与更新渠道设置无关）。</summary>
    internal static bool DefaultEnabled => DiagnosticBuild.DumpEnabledByDefault;

    /// <summary>
    /// 启动时的自动采集任务。设置页在同步开关前等它结束，避免开关显示与实际采集状态不一致。
    /// </summary>
    internal static Task? StartupTask { get; private set; }

    internal static bool IsEnabled
    {
        get
        {
            try { return _worker is { HasExited: false }; }
            catch (Exception error)
            {
                FailureLog.Write("watchdog.query-worker", error);
                return false;
            }
        }
    }

    /// <summary>在窗口就绪后调用：测试版构建自动启用本次运行的故障转储。</summary>
    internal static void StartForCurrentRun(IntPtr hwnd)
    {
        if (!DefaultEnabled || IsEnabled) return;
        StartupTask = StartCoreAsync(hwnd);
    }

    private static async Task StartCoreAsync(IntPtr hwnd)
    {
        try
        {
            await SetEnabledAsync(true, hwnd).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 自动开启失败不能影响启动流程；写进 crash.log 而不是弹窗打扰用户。
            FailureLog.Write("watchdog.enable-default", ex);
            CrashLog.WriteNote("测试版默认开启故障转储失败：" + ex.Message);
        }
    }

    internal static async Task SetEnabledAsync(bool enabled, IntPtr hwnd)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try { await UpdateAsync(enabled, hwnd).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private static async Task UpdateAsync(bool enabled, IntPtr hwnd)
    {
        if (enabled && IsEnabled) return;
        CrashDumpSignal.Arm(null);
        if (!enabled)
        {
            var stopStage = "watchdog.signal-stop";
            int? workerPid = null;
            try
            {
                workerPid = _worker?.Id;
                if (_signal is { } signal && !signal.Stop.Set())
                    throw new IOException("未能通知外置看门狗停止。");
                stopStage = "watchdog.wait-worker-exit";
                if (_worker is { HasExited: false } running)
                    await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                if (_worker is { ExitCode: not 0 } stopped)
                    FailureLog.Write("watchdog.worker-exit-code", code: stopped.ExitCode, observations: workerPid);
                stopStage = "watchdog.dispose-worker";
                _signal?.Dispose();
                _signal = null;
                _worker?.Dispose();
                _worker = null;
            }
            catch (Exception error)
            {
                FailureLog.Write(stopStage, error, code: workerPid);
                if (stopStage == "watchdog.signal-stop" && IsEnabled) CrashDumpSignal.Arm(_signal);
                throw;
            }
            return;
        }
        CrashDumpSignal? prepared = null;
        Process? worker = null;
        int? childPid = null;
        var stage = "watchdog.dispose-previous-worker";
        try
        {
            _signal?.Dispose();
            _signal = null;
            _worker?.Dispose();
            _worker = null;
            stage = "watchdog.prepare-worker";
            if (hwnd == IntPtr.Zero) throw new InvalidOperationException("主窗口尚未就绪。");
            var executable = Path.Combine(AppContext.BaseDirectory, "Yomori.Watchdog.exe");
            if (!File.Exists(executable)) throw new FileNotFoundException("当前构建未包含外置看门狗。");
            using var own = Process.GetCurrentProcess();
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            stage = "watchdog.create-signals";
            prepared = new CrashDumpSignal();
            stage = "watchdog.start-worker";
            foreach (var value in new[] { "--own-window", own.Id.ToString(CultureInfo.InvariantCulture),
                own.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture), hwnd.ToInt64().ToString(CultureInfo.InvariantCulture),
                prepared.Token, CrashDumpSignal.Packet.ToInt64().ToString(CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(value);
            worker = Process.Start(info) ?? throw new InvalidOperationException("外置看门狗未能启动。");
            childPid = worker.Id;
            stage = "watchdog.wait-worker-ready";
            var reply = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (worker.HasExited)
                FailureLog.Write("watchdog.worker-exited-before-ready", code: worker.ExitCode, observations: childPid);
            if (reply != "ready" || worker.HasExited) throw new InvalidOperationException("外置看门狗未能确认目标窗口。");
            FailureLog.Write("watchdog.worker-ready", code: childPid, level: FailureLog.Level.Info);
            _worker = worker;
            _signal = prepared;
            CrashDumpSignal.Arm(prepared);
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, code: childPid);
            try
            {
                if (prepared is not null && !prepared.Stop.Set())
                    FailureLog.Write("watchdog.stop-after-start-failure", code: childPid);
            }
            catch (Exception stopError) { FailureLog.Write("watchdog.stop-after-start-failure", stopError, code: childPid); }
            worker?.Dispose();
            prepared?.Dispose();
            throw;
        }
    }
}
