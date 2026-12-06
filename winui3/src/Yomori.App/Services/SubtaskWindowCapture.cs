using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;

namespace Yomori.Services;

internal static class SubtaskWindowCapture
{
    internal sealed record Snapshot(Bitmap Image, string Process, string Title, NativeMethods.NativeRect Bounds) : IDisposable
    {
        public void Dispose() => Image.Dispose();
    }

    internal static async Task<IntPtr> SelectWindowAsync(DispatcherQueue queue, Func<bool> stillSelecting)
    {
        const int mouseHook = 14;
        const int leftDown = 0x0201;
        const int leftUp = 0x0202;
        const int escape = 0x1B;
        var result = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selection = IntPtr.Zero;
        var pressed = false;
        var hook = IntPtr.Zero;
        HookProc callback = (code, message, data) =>
        {
            if (code == 0 && message.ToInt64() == leftDown)
            {
                var point = Marshal.PtrToStructure<NativeMethods.POINT>(data);
                selection = GetAncestor(WindowFromPoint(point), 2); // GA_ROOT
                pressed = true;
                return new IntPtr(1);
            }
            if (code == 0 && message.ToInt64() == leftUp && pressed)
            {
                queue.TryEnqueue(() => result.TrySetResult(selection));
                return new IntPtr(1);
            }
            return CallNextHookEx(hook, code, message, data);
        };
        hook = SetWindowsHookExW(mouseHook, callback, GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var deadline = Stopwatch.StartNew();
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(80);
        timer.Tick += (_, _) =>
        {
            if (deadline.Elapsed >= TimeSpan.FromSeconds(20) || (!pressed && (!stillSelecting() || GetAsyncKeyState(escape) < 0)))
            {
                result.TrySetResult(IntPtr.Zero);
            }
        };
        timer.Start();
        try
        {
            return await result.Task.ConfigureAwait(false);
        }
        finally
        {
            UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
            queue.TryEnqueue(() => timer.Stop());
        }
    }

    internal static Snapshot Capture(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId || !NativeMethods.GetWindowRect(window, out var bounds))
        {
            throw new InvalidOperationException("请选择目标应用窗口。");
        }

        using var process = Process.GetProcessById(checked((int)pid));
        var title = new StringBuilder(NativeMethods.GetWindowTextLengthW(window) + 1);
        NativeMethods.GetWindowTextW(window, title, title.Capacity);
        var windowRect = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        var desktop = new Rectangle(NativeMethods.GetSystemMetrics(NativeMethods.SmXVirtualScreen),
            NativeMethods.GetSystemMetrics(NativeMethods.SmYVirtualScreen),
            NativeMethods.GetSystemMetrics(NativeMethods.SmCxVirtualScreen),
            NativeMethods.GetSystemMetrics(NativeMethods.SmCyVirtualScreen));
        var visible = Rectangle.Intersect(windowRect, desktop);
        if (visible.Width <= 0 || visible.Height <= 0 || windowRect.Width > 16384 || windowRect.Height > 16384)
        {
            throw new InvalidOperationException("目标窗口没有可截取的画面。");
        }

        var image = new Bitmap(windowRect.Width, windowRect.Height);
        try
        {
            using var graphics = Graphics.FromImage(image);
            // 保留整个窗口包围盒，含屏幕外的部分，确保落点比例与回放一致。
            graphics.CopyFromScreen(visible.X, visible.Y, visible.X - windowRect.X, visible.Y - windowRect.Y, visible.Size);
            return new Snapshot(image, process.ProcessName, title.ToString(), bounds);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int hook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? module);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativeMethods.POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
