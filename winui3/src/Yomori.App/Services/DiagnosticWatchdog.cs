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
        get { try { return _worker is { HasExited: false }; } catch { return false; } }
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
            try { CrashLog.WriteNote("测试版默认开启故障转储失败：" + ex.Message); } catch { }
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
            _signal?.Stop.Set();
            if (_worker is { HasExited: false } running)
                await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            _signal?.Dispose();
            _signal = null;
            _worker?.Dispose();
            _worker = null;
            return;
        }
        _signal?.Dispose();
        _signal = null;
        _worker?.Dispose();
        _worker = null;
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("主窗口尚未就绪。");
        var executable = Path.Combine(AppContext.BaseDirectory, "Yomori.Watchdog.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("当前构建未包含外置看门狗。");
        using var own = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var signal = new CrashDumpSignal();
        Process? worker = null;
        try
        {
            foreach (var value in new[] { "--own-window", own.Id.ToString(CultureInfo.InvariantCulture),
                own.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture), hwnd.ToInt64().ToString(CultureInfo.InvariantCulture),
                signal.Token, CrashDumpSignal.Packet.ToInt64().ToString(CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(value);
            worker = Process.Start(info) ?? throw new InvalidOperationException("外置看门狗未能启动。");
            var reply = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (reply != "ready" || worker.HasExited) throw new InvalidOperationException("外置看门狗未能确认目标窗口。");
            _worker = worker;
            _signal = signal;
            CrashDumpSignal.Arm(signal);
        }
        catch
        {
            try { signal.Stop.Set(); } catch { }
            worker?.Dispose();
            signal.Dispose();
            throw;
        }
    }
}
