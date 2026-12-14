using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Services;

internal readonly record struct MstscClientIdentity(int Pid, long StartTime)
{
    internal static MstscClientIdentity? TryCapture(Process process, string? channelId)
    {
        int? pid = null;
        try
        {
            pid = process.Id;
            return new(pid.Value, process.StartTime.ToFileTimeUtc());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            FailureLog.Write("mstsc-window.read-process-identity", ex, channelId, pid, FailureLog.Level.Warning);
            return null;
        }
    }
}

/// <summary>A read-only DWM projection. It never owns the mstsc window or its connection.</summary>
internal sealed class MstscWindowPreview : IDisposable
{
    private nint _thumbnail, _source, _destination;
    private Rect _lastBounds;

    internal static nint FindWindow(MstscClientIdentity identity, string? channelId, bool reportUnavailable = false)
    {
        try
        {
            using var process = Process.GetProcessById(identity.Pid);
            if (MstscClientIdentity.TryCapture(process, channelId) is not { } observed) return 0;
            if (observed != identity)
            {
                if (reportUnavailable) FailureLog.Write("mstsc-window.process-replaced", correlation: channelId, code: identity.Pid);
                return 0;
            }
            nint candidate = 0;
            var count = 0;
            int? classError = null;
            var classFailures = 0;
            var name = new StringBuilder(64);
            var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != (uint)identity.Pid || !NativeMethods.IsWindowVisible(hwnd)) return true;
                if (NativeMethods.GetClassName(hwnd, name, name.Capacity) == 0)
                {
                    classError ??= Marshal.GetLastPInvokeError();
                    classFailures++;
                    return true;
                }
                if (name.ToString() == "TscShellContainerClass" && GetWindow(hwnd, 4) == 0)
                {
                    candidate = hwnd;
                    count++;
                }
                return true;
            }, 0);
            var enumError = enumerated ? (int?)null : Marshal.GetLastPInvokeError();
            if (classFailures != 0)
                FailureLog.Write("mstsc-window.read-class", correlation: channelId, code: classError,
                    level: FailureLog.Level.Warning, observations: classFailures);
            if (enumError is { } error)
            {
                FailureLog.Write("mstsc-window.enumerate", correlation: channelId, code: error);
                return 0;
            }
            if ((count == 1 || reportUnavailable) && process.HasExited)
            {
                if (reportUnavailable) FailureLog.Write("mstsc-window.process-exited", correlation: channelId, code: process.ExitCode);
                return 0;
            }
            if (count == 1) return candidate;
            if (reportUnavailable)
                FailureLog.Write(count == 0 ? "mstsc-window.window-missing" : "mstsc-window.window-ambiguous",
                    correlation: channelId, code: identity.Pid, observations: count, level: FailureLog.Level.Warning);
            return 0;
        }
        catch (ArgumentException ex)
        {
            // The process may exit before the next layout poll.
            if (reportUnavailable) FailureLog.Write("mstsc-window.process-missing", ex, channelId, identity.Pid, FailureLog.Level.Warning);
            return 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            FailureLog.Write("mstsc-window.find", ex, channelId, identity.Pid, FailureLog.Level.Warning);
            return 0;
        }
    }

    internal static bool CanDisplay(nint window) => window != 0 && NativeMethods.IsWindowVisible(window) && !IsIconic(window);

    internal static void Activate(nint window)
    {
        if (window == 0) return;
        if (IsIconic(window) && !ShowWindowAsync(window, 9)) // SW_RESTORE
            FailureLog.Write("mstsc-window.restore-request", level: FailureLog.Level.Warning);
        if (!SetForegroundWindow(window)) FailureLog.Write("mstsc-window.activation-denied", level: FailureLog.Level.Warning);
    }

    internal static bool EnterFullScreen(nint window, string? channelId)
    {
        if (window == 0) return false;
        if (IsIconic(window)) NativeMethods.ShowWindow(window, 9); // SW_RESTORE
        if (!SetForegroundWindow(window))
        {
            FailureLog.Write("mstsc-window.fullscreen-activation-denied", correlation: channelId, level: FailureLog.Level.Warning);
            return false;
        }
        if (GetForegroundWindow() != window)
        {
            FailureLog.Write("mstsc-window.fullscreen-foreground-changed", correlation: channelId, level: FailureLog.Level.Warning);
            return false;
        }

        // Windows Remote Desktop handles Ctrl+Alt+Break in the existing connection.
        var style = GetWindowLongW(window, -16);
        var styleError = style == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (styleError != 0)
        {
            FailureLog.Write("mstsc-window.fullscreen-read-style", correlation: channelId, code: styleError);
            return false;
        }
        if ((style & 0x00C00000) == 0) return true; // already borderless
        NativeMethods.keybd_event(0x11, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(0x12, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(0x03, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(0x03, 0, 2, UIntPtr.Zero);
        NativeMethods.keybd_event(0x12, 0, 2, UIntPtr.Zero);
        NativeMethods.keybd_event(0x11, 0, 2, UIntPtr.Zero);
        return true;
    }

    internal bool Update(nint destination, nint source, double x, double y, double width, double height)
    {
        if (!CanDisplay(destination) || !CanDisplay(source) || !IsWindowEnabled(source)
            || !double.IsFinite(x + y + width + height) || width < 1 || height < 1
            || !TryGetThumbnailBounds(source, "mstsc-window.thumbnail-source-bounds", out var client)
            || client.Right <= 0 || client.Bottom <= 0
            || !TryGetThumbnailBounds(destination, "mstsc-window.thumbnail-destination-bounds", out var target)
            || x < 0 || y < 0 || x + width > target.Right + 1 || y + height > target.Bottom + 1)
        {
            Dispose();
            return false;
        }

        if (_source != source || _destination != destination) Dispose();
        if (_thumbnail == 0)
        {
            var result = DwmRegisterThumbnail(destination, source, out var thumbnail);
            if (result < 0 || thumbnail == 0)
            {
                FailureLog.Write("mstsc-window.thumbnail-register", code: result);
                return false;
            }
            _thumbnail = thumbnail;
            _source = source;
            _destination = destination;
        }

        var fit = Math.Min(width / client.Right, height / client.Bottom);
        var w = client.Right * fit;
        var h = client.Bottom * fit;
        var left = x + (width - w) / 2;
        var top = y + (height - h) / 2;
        var bounds = new Rect((int)left, (int)top, (int)(left + w), (int)(top + h));
        if (bounds == _lastBounds) return true;
        var props = new Properties { Flags = 1 | 4 | 8 | 16, Destination = bounds, Opacity = 255, Visible = 1, ClientOnly = 1 };
        var update = DwmUpdateThumbnailProperties(_thumbnail, ref props);
        if (update < 0)
        {
            FailureLog.Write("mstsc-window.thumbnail-update", code: update);
            Dispose();
            return false;
        }
        _lastBounds = bounds;
        return true;
    }

    public void Dispose()
    {
        if (_thumbnail != 0)
        {
            var result = DwmUnregisterThumbnail(_thumbnail);
            if (result < 0) FailureLog.Write("mstsc-window.thumbnail-unregister", code: result);
        }
        _thumbnail = _source = _destination = 0;
        _lastBounds = default;
    }

    private static bool TryGetThumbnailBounds(nint window, string operation, out Rect bounds)
    {
        if (GetClientRect(window, out bounds)) return true;
        FailureLog.Write(operation, code: Marshal.GetLastPInvokeError());
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct Properties
    {
        public uint Flags;
        public Rect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref Properties props);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLongW(nint hwnd, int index);
}
