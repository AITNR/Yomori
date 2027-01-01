using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Backend.Windows;

internal static class LauncherWindows
{
    private delegate bool Visit(nint window, nint data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(Visit visit, nint data);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder title, int capacity);

    // The retained process handle prevents a recycled PID from inheriting a match.
    // Never read captions of unrelated processes or persist sampled text.
    internal static bool? Contains(Process launcher, string keyword)
    {
        if (launcher.HasExited) return false;
        bool complete = true, found = false;
        var title = new StringBuilder(4096);
        var enumerated = EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var pid) == 0 || pid != launcher.Id || !IsWindowVisible(window)) return true;
            title.Clear();
            var length = GetWindowTextW(window, title, title.Capacity);
            if (length == 0 && Marshal.GetLastPInvokeError() != 0 || length == title.Capacity - 1 ||
                GetWindowThreadProcessId(window, out var after) == 0 || after != pid)
                complete = false;
            else found = title.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase);
            return !found;
        }, 0);
        if (launcher.HasExited) return false;
        return found ? true : enumerated && complete ? false : null;
    }
}
