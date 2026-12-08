using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Services;

internal readonly record struct MstscClientIdentity(int Pid, long StartTime)
{
    internal static MstscClientIdentity? TryCapture(Process process)
    {
        try { return new(process.Id, process.StartTime.ToFileTimeUtc()); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return null; }
    }
}

/// <summary>A read-only DWM projection. It never owns the mstsc window or its connection.</summary>
internal sealed class MstscWindowPreview : IDisposable
{
    private nint _thumbnail, _source, _destination;
    private Rect _lastBounds;

    internal static nint FindWindow(MstscClientIdentity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.Pid);
            if (MstscClientIdentity.TryCapture(process) != identity) return 0;
            nint candidate = 0;
            var count = 0;
            var name = new StringBuilder(64);
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != (uint)identity.Pid || !NativeMethods.IsWindowVisible(hwnd)) return true;
                GetClassName(hwnd, name, name.Capacity);
                if (name.ToString() == "TscShellContainerClass" && GetWindow(hwnd, 4) == 0)
                {
                    candidate = hwnd;
                    count++;
                }
                return true;
            }, 0);
            return count == 1 && !process.HasExited ? candidate : 0;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException) { return 0; }
    }

    internal static bool CanDisplay(nint window) => window != 0 && NativeMethods.IsWindowVisible(window) && !IsIconic(window);

    internal static void Activate(nint window)
    {
        if (window == 0) return;
        if (IsIconic(window)) ShowWindowAsync(window, 9); // SW_RESTORE
        SetForegroundWindow(window);
    }

    internal static bool EnterFullScreen(nint window)
    {
        if (window == 0) return false;
        if (IsIconic(window)) NativeMethods.ShowWindow(window, 9); // SW_RESTORE
        if (!SetForegroundWindow(window) || GetForegroundWindow() != window) return false;

        // Windows Remote Desktop handles Ctrl+Alt+Break in the existing connection.
        if ((GetWindowLongW(window, -16) & 0x00C00000) == 0) return true; // already borderless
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
            || !GetClientRect(source, out var client) || client.Right <= 0 || client.Bottom <= 0
            || !GetClientRect(destination, out var target)
            || x < 0 || y < 0 || x + width > target.Right + 1 || y + height > target.Bottom + 1)
        {
            Dispose();
            return false;
        }

        if (_source != source || _destination != destination) Dispose();
        if (_thumbnail == 0)
        {
            if (DwmRegisterThumbnail(destination, source, out var thumbnail) < 0) return false;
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
        if (DwmUpdateThumbnailProperties(_thumbnail, ref props) < 0)
        {
            Dispose();
            return false;
        }
        _lastBounds = bounds;
        return true;
    }

    public void Dispose()
    {
        if (_thumbnail != 0) DwmUnregisterThumbnail(_thumbnail);
        _thumbnail = _source = _destination = 0;
        _lastBounds = default;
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
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int count);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
}
