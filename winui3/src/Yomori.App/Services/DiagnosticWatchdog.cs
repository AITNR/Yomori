using System.Diagnostics;
using System.Globalization;

namespace Yomori.Services;

/// <summary>Opt-in for this run. The helper monitors only this process/window and exits with it.</summary>
internal static class DiagnosticWatchdog
{
    private static Process? _worker;
    private static CrashDumpSignal? _signal;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static bool IsEnabled
    {
        get { try { return _worker is { HasExited: false }; } catch { return false; } }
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
