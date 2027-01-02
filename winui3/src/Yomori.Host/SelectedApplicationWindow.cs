using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Host;

// User32 and DWM calls are confined to the target process's per-monitor-aware picker thread.
// Never reconstruct an HWND from any external packet, including a Rust window reference.
internal static class SelectedApplicationWindow
{
    internal static bool ApplicationOnly(string file, string windowClass, int style, int extendedStyle)
    {
        // Reject child, tool, no-activate, transparent and non-redirection windows. Desktop,
        // shell and viewer windows must never qualify as a dedicated application surface.
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(windowClass) ||
            (style & 0x40000000) != 0 || (extendedStyle & 0x082000A0) != 0) return false;
        string name = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
        if (name.StartsWith("YOMORI", StringComparison.Ordinal) || name is "EXPLORER" or "MSTSC" or "MSRDC" or
            "APPLICATIONFRAMEHOST" or "SHELLEXPERIENCEHOST" or "DWM" or "WINLOGON" or "LOGONUI" or "TEAMVIEWER" or
            "ANYDESK" or "RUSTDESK" or "VNCVIEWER" or "WFREERDP" or "QUICKASSIST") return false;
        return windowClass.ToUpperInvariant() is not ("PROGMAN" or "WORKERW" or "SHELL_TRAYWND" or
            "SHELL_SECONDARYTRAYWND" or "TSSHELLCONTAINERCLASS" or "MSCTLS_RDPCLIENT" or "RAIL_WINDOW" or "#32768" or "#32770");
    }

    internal static nint UnderPointer(out int pid)
    {
        pid = 0;
        if (!GetCursorPos(out var point)) return 0;
        nint hit = WindowFromPoint(point), root = GetAncestor(hit, 2);
        if (hit == 0 || root == 0 || GetWindowThreadProcessId(hit, out int hitPid) == 0 ||
            GetWindowThreadProcessId(root, out pid) == 0 || hitPid != pid || pid == Environment.ProcessId) return 0;
        return root;
    }

    internal static SelectedApplication? Read(nint hwnd, Guid generation, SelectionProcess owner)
    {
        if (hwnd == 0 || !owner.Live || hwnd == GetDesktopWindow() || hwnd == GetShellWindow() ||
            GetAncestor(hwnd, 2) != hwnd || GetWindow(hwnd, 4) != 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd) ||
            DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) != 0 || cloaked != 0 ||
            DwmGetWindowAttribute(hwnd, 9, out RECT bounds, 16) != 0 ||
            !GetWindowDisplayAffinity(hwnd, out uint affinity) || affinity != 0) return null;
        uint thread = GetWindowThreadProcessId(hwnd, out int pid);
        var title = new StringBuilder(514);
        var cls = new StringBuilder(257);
        if (thread == 0 || pid != owner.Pid || GetClassNameW(hwnd, cls, cls.Capacity) is <= 0 or >= 256 ||
            GetWindowTextW(hwnd, title, title.Capacity) is <= 0 or > 512 ||
            !ApplicationOnly(owner.Image, cls.ToString(), GetWindowLongW(hwnd, -16), GetWindowLongW(hwnd, -20))) return null;
        // Do not include browser/desktop hosts embedding a second process's visible HWND.
        bool children = true;
        EnumChildWindows(hwnd, (child, _) => children = !IsWindowVisible(child) ||
            (GetWindowThreadProcessId(child, out int childPid) != 0 && childPid == pid), 0);
        if (!children || !owner.Live || GetWindowThreadProcessId(hwnd, out int again) != thread || again != pid) return null;
        return new(generation, hwnd, pid, owner.Created, title.ToString(), bounds.Left, bounds.Top,
            checked(bounds.Right - bounds.Left), checked(bounds.Bottom - bounds.Top), thread, cls.ToString());
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    private delegate bool Child(nint hwnd, nint data);
    [DllImport("user32")] private static extern bool EnumChildWindows(nint parent, Child callback, nint data);
    [DllImport("user32")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32")] private static extern nint WindowFromPoint(POINT point);
    [DllImport("user32")] private static extern nint GetAncestor(nint hwnd, uint mode);
    [DllImport("user32")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32")] private static extern nint GetDesktopWindow();
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, StringBuilder text, int size);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out RECT rect, int size);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int size);
}
