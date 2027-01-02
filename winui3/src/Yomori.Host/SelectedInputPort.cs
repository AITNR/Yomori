using System.Runtime.InteropServices;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

namespace Yomori.Host;

// Selector process only. The original picker watches destroy/recreate, movement,
// title, visibility and WTS changes. Also latch transient foreground loss here;
// observing the same HWND again does not restore the old authorization.
internal sealed class SelectedInputPort : ITargetInputPort, IDisposable
{
    private readonly TargetWindowSelection _selection;
    private readonly SelectedApplication _app;
    private readonly SelectionProcess _owner, _controller;
    private readonly CancellationTokenSource _lifetime;
    private readonly Thread _events;
    private readonly ManualResetEventSlim _started = new();
    private nint Hwnd => (nint)_app.Hwnd;

    internal SelectedInputPort(TargetWindowSelection selection, SelectionProcess owner, SelectionProcess controller,
        CancellationTokenSource lifetime)
    {
        _selection = selection;
        _app = selection.Choice!.Application;
        _owner = owner;
        _controller = controller;
        _lifetime = lifetime;
        _events = new Thread(WatchForeground) { IsBackground = true, Name = "Yomori selected window focus" };
        _events.Start();
        if (!_started.Wait(TimeSpan.FromMilliseconds(500))) Revoke();
    }

    private void Revoke()
    {
        try { _ = _lifetime.CancelAsync(); } catch (ObjectDisposedException) { }
    }

    private void WatchForeground()
    {
        nint hook = 0;
        WinEvent callback = (_, _, hwnd, _, _, _, _) => { if (hwnd != Hwnd) Revoke(); };
        try
        {
            uint thread = GetCurrentThreadId();
            PeekMessageW(out _, 0, 0, 0, 0); // create queue before exposing the thread id
            using var quit = _lifetime.Token.Register(() => PostThreadMessageW(thread, 0x12, 0, 0));
            hook = SetWinEventHook(3, 3, 0, callback, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
            if (hook == 0 || GetForegroundWindow() != Hwnd) return;
            _started.Set();
            while (!_lifetime.IsCancellationRequested && GetMessageW(out var msg, 0, 0, 0) > 0) DispatchMessageW(ref msg);
        }
        catch (Exception) { }
        finally
        {
            Revoke();
            if (hook != 0) UnhookWinEvent(hook);
            _started.Set();
            GC.KeepAlive(callback);
        }
    }

    public void Dispose()
    {
        Revoke();
        if (_events.Join(500)) _started.Dispose();
    }

    public InputHostSurface? Inspect(bool cleanup)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        if (previous == 0) return null;
        try { return Read(cleanup); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    private InputHostSurface? Read(bool cleanup)
    {
        if (!_selection.Target.IsValid || !_owner.Live || _owner.Created != _app.CreatedUtcTicks ||
            _owner.Session != _selection.Target.SessionId || _owner.Pid != _app.ProcessId ||
            SelectedApplicationWindow.Read(Hwnd, _app.WindowGeneration, _owner) != _app || !IsWindowEnabled(Hwnd) ||
            !GetClientRect(Hwnd, out var rect) || rect.Left != 0 || rect.Top != 0) return null;
        Point origin = default;
        if (!ClientToScreen(Hwnd, ref origin)) return null;
        var surface = new InputHostSurface(MonitorFromWindow(Hwnd, 0), checked((int)GetDpiForWindow(Hwnd)),
            _app.Left, _app.Top, _app.Width, _app.Height, origin.X, origin.Y, rect.Right, rect.Bottom);
        if (!surface.Valid || !_selection.Target.IsValid || !_owner.Live) return null;
        if (!cleanup && (!_controller.Live || _lifetime.IsCancellationRequested || !Unlocked() || !Foreground())) return null;
        return surface;
    }

    private bool Foreground()
    {
        var gui = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        return GetForegroundWindow() == Hwnd && GetGUIThreadInfo(_app.ThreadId, ref gui) && gui.Active == Hwnd &&
            gui.Focus == Hwnd && (gui.Capture == 0 || gui.Capture == Hwnd) && (gui.Flags & ~1) == 0 &&
            gui.Menu == 0 && gui.MoveSize == 0 && GetForegroundWindow() == Hwnd;
    }

    private bool Unlocked()
    {
        // WTSInfoEx level 1 (Windows 10+ x64). Check both session state and lock
        // flag. An inaccessible or non-default input desktop (e.g. UAC) also fails.
        if (IntPtr.Size != 8 || !WTSQuerySessionInformationW(0, _owner.Session, 25, out var data, out int bytes)) return false;
        try
        {
            if (data == 0 || bytes < 20 || Marshal.ReadInt32(data) != 1 || Marshal.ReadInt32(data, 8) != _owner.Session ||
                Marshal.ReadInt32(data, 12) != 0 || Marshal.ReadInt32(data, 16) != 1) return false;
        }
        finally { WTSFreeMemory(data); }
        nint desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return false;
        try
        {
            var name = new System.Text.StringBuilder(64);
            return GetUserObjectInformationW(desktop, 2, name, name.Capacity * 2, out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    public bool Deliver(InputHostSurface original, InputHostIntent intent, InputHostSignal signal, Func<bool> begin)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        if (previous == 0) return false;
        try
        {
            bool up = signal.Kind is Up or ShiftUp;
            if (Read(up) != original) return false;
            if (signal.Kind == ShiftDown && intent.Mode is 2 or 3 &&
                WindowFromPoint(new(original.ClientLeft + signal.X, original.ClientTop + signal.Y)) != Hwnd) return false;
            uint msg;
            int key, value;
            if (intent.Mode == 1 || signal.Kind is ShiftDown or ShiftUp)
            {
                msg = up ? 0x101u : 0x100u;
                key = signal.Kind is ShiftDown or ShiftUp ? 16 : intent.Key;
                uint scan = MapVirtualKeyExW((uint)key, 4, GetKeyboardLayout(_app.ThreadId));
                if (scan == 0) return false;
                value = 1 | ((int)(scan & 255) << 16) | ((scan & 0xff00) != 0 ? 1 << 24 : 0) |
                    (up ? unchecked((int)0xc0000000) : 0);
            }
            else
            {
                long x = signal.X, y = signal.Y;
                if (signal.Kind == Relative)
                {
                    // A bounded client-local move only. Never change the system cursor.
                    if (!GetCursorPos(out var point) || WindowFromPoint(point) != Hwnd ||
                        !ScreenToClient(Hwnd, ref point) || (uint)point.X >= (uint)original.ClientWidth ||
                        (uint)point.Y >= (uint)original.ClientHeight) return false;
                    x += point.X;
                    y += point.Y;
                }
                if (x < 0 || x >= original.ClientWidth || y < 0 || y >= original.ClientHeight) return false;
                if (!up && WindowFromPoint(new(original.ClientLeft + (int)x, original.ClientTop + (int)y)) != Hwnd) return false;
                msg = signal.Kind is Move or Relative ? 0x200u : intent.Mode == 2 ? (up ? 0x202u : 0x201u) : (up ? 0x205u : 0x204u);
                key = (intent.Shift ? 4 : 0) | (up || signal.Kind == Relative ? 0 : intent.Mode == 2 ? 1 : 2);
                value = (int)x | ((int)y << 16);
            }
            if (!_selection.Target.IsValid || !_owner.Live || (!up && (_lifetime.IsCancellationRequested ||
                !_controller.Live || !Foreground())) || GetWindowThreadProcessId(Hwnd, out int pid) != _app.ThreadId ||
                pid != _app.ProcessId || !begin()) return false;
            // SMTO_BLOCK | ABORTIFHUNG | ERRORONEXIT. Never post an unacknowledged
            // message, synthesize global input, focus another window or retry a timeout.
            return SendMessageTimeoutW(Hwnd, msg, key, value, 0x23, 50, out _) != 0 && _owner.Live && _selection.Target.IsValid;
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point(int x, int y) { internal int X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiInfo
    {
        internal int Size, Flags;
        internal nint Active, Focus, Capture, Menu, MoveSize, Caret;
        internal Rect CaretRect;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    {
        internal nint Hwnd;
        internal uint Id;
        internal nint WParam, LParam;
        internal uint Time;
        internal Point Point;
        internal uint Private;
    }
    private delegate void WinEvent(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint flags);
    [DllImport("user32")] private static extern int GetMessageW(out Message msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32")] private static extern uint MapVirtualKeyExW(uint code, uint mode, nint layout);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport("wtsapi32")] private static extern bool WTSQuerySessionInformationW(nint server, int session, int kind, out nint data, out int bytes);
    [DllImport("wtsapi32")] private static extern void WTSFreeMemory(nint data);
    [DllImport("user32")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformationW(nint handle, int index, System.Text.StringBuilder buffer, int bytes, out int needed);
    [DllImport("user32")] private static extern bool CloseDesktop(nint desktop);
}
