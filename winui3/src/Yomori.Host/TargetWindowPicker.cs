using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Yomori.Host;

// A person in the paired session drags from this window onto one application and then
// explicitly confirms the displayed identity. No enumeration of top-level windows, global
// mouse hook, foreground fallback, HWND argument or automation command selects a window.
internal sealed class TargetWindowPicker(SelectionOffer offer, SelectionProcess self, CancellationTokenSource stop)
{
    private const uint CheckMessage = 0x8001, Close = 0x10, SessionChange = 0x2B1;
    private readonly TaskCompletionSource<SelectionConfirmation> _selected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<TaskCompletionSource<bool>> _checks = new();
    private nint _window, _label, _confirm, _hook;
    private SelectionProcess? _owner;
    private SelectedApplication? _application;
    private bool _dragging, _buttonDown, _confirming;
    private EventCallback? _callback;

    internal Task<SelectionConfirmation> PickAsync()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "Yomori single-window selector" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return _selected.Task.WaitAsync(stop.Token);
    }

    internal async ValueTask<bool> RecheckAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || stop.IsCancellationRequested || !_selected.Task.IsCompletedSuccessfully) return false;
        var check = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.Enqueue(check);
        try
        {
            if (PostMessageW(_window, CheckMessage, 0, 0) &&
                await check.Task.WaitAsync(TimeSpan.FromMilliseconds(750), ct) && !stop.IsCancellationRequested) return true;
        }
        // A normal media Stop cancels its own recheck. Leave the independent watch
        // alive for the release receipt. A failed UI check or a timeout still revokes.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception) { }
        Revoke();
        return false;
    }

    private void Revoke()
    {
        try { _ = stop.CancelAsync(); } catch (ObjectDisposedException) { }
    }

    private void Run()
    {
        WindowProc proc = Procedure;
        ButtonProc button = ConfirmProcedure;
        try
        {
            if (stop.IsCancellationRequested || self.Session != offer.Peer.Session || !Environment.UserInteractive ||
                SetThreadDpiAwarenessContext(-4) == 0) return;
            const int Default = unchecked((int)0x80000000);
            const uint WindowStyle = 0x00C80000; // caption and system menu
            var cls = new WindowClass
            {
                Name = "Yomori.WindowPicker", Procedure = Marshal.GetFunctionPointerForDelegate(proc),
                Module = GetModuleHandleW(0), Cursor = LoadCursorW(0, 32512), Background = 16
            };
            if (cls.Module == 0 || RegisterClassW(ref cls) == 0) return;
            _window = CreateWindowExW(0, cls.Name, "Yomori · 选择单个应用窗口", WindowStyle,
                Default, Default, 580, 225, 0, 0, cls.Module, 0);
            if (_window == 0 || !WTSRegisterSessionNotification(_window, 0) || !SessionActive()) return;
            _label = CreateWindowExW(0, "STATIC", $"通道 {offer.Peer.Channel}　请从此处按住鼠标左键，拖到目标应用后松开。\r\n\r\n只选择一个应用，不要选择桌面或远控画面。关闭此窗口即撤销。",
                0x50000081, 12, 16, 540, 108, _window, 0, 0, 0);
            _confirm = CreateWindowExW(0, "BUTTON", "确认选择此应用", 0x48000000, 140, 130, 150, 32, _window, 1, 0, 0);
            var cancel = CreateWindowExW(0, "BUTTON", "关闭并撤销", 0x50000000, 310, 130, 130, 32, _window, 2, 0, 0);
            if (_label == 0 || _confirm == 0 || cancel == 0 || !SetWindowSubclass(_confirm, button, 1, 0)) return;
            using var registration = stop.Token.UnsafeRegister(static h => PostMessageW((nint)h!, Close, 0, 0), _window);
            ShowWindow(_window, 5);
            while (!stop.IsCancellationRequested && GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception) { /* No fallback selection or diagnostics containing a window identity. */ }
        finally
        {
            Revoke();
            _selected.TrySetCanceled();
            while (_checks.TryDequeue(out var check)) check.TrySetResult(false);
            if (_hook != 0) UnhookWinEvent(_hook);
            if (_window != 0)
            {
                WTSUnRegisterSessionNotification(_window);
                DestroyWindow(_window);
            }
            UnregisterClassW("Yomori.WindowPicker", GetModuleHandleW(0));
            _owner?.Dispose();
            GC.KeepAlive(_callback);
            GC.KeepAlive(button);
            GC.KeepAlive(proc);
        }
    }

    private bool SessionActive()
    {
        if (!WTSQuerySessionInformationW(0, self.Session, 8, out var data, out int size)) return false;
        try { return data != 0 && size == 4 && Marshal.ReadInt32(data) == 0; } // WTSActive
        finally { WTSFreeMemory(data); }
    }

    private bool Current() => !stop.IsCancellationRequested && _owner != null && _application is { } original &&
        SessionActive() &&
        SelectedApplicationWindow.Read((nint)original.Hwnd, original.WindowGeneration, _owner) == original &&
        !stop.IsCancellationRequested;

    // Out-of-context hooks are delivered on this STA, including while confirmation is pending.
    // A transient hide/destroy/recreate must invalidate the old choice even if all values return.
    internal static bool Invalidates(uint evt, long hwnd, long original, int obj, int child) =>
        hwnd == original && original != 0 && obj == 0 && child == 0 &&
        evt is 0x8000 or 0x8001 or 0x8002 or 0x8003 or 0x800B or 0x800C or 0x800F or 0x8017 or 0x8018;

    private bool Pick()
    {
        nint hwnd = SelectedApplicationWindow.UnderPointer(out int pid);
        if (hwnd == 0 || _owner != null) return false;
        _owner = new SelectionProcess(pid);
        if (_owner.Session != self.Session || _owner.User != self.User) return false;
        _callback = (_, evt, changed, obj, child, _, _) =>
        {
            if (Invalidates(evt, changed, hwnd, obj, child)) Revoke();
        };
        _hook = SetWinEventHook(0x8000, 0x8018, 0, _callback, checked((uint)pid), 0, 0);
        if (_hook == 0) return false;
        _application = SelectedApplicationWindow.Read(hwnd, Guid.NewGuid(), _owner);
        if (_application is not { } app || !app.Valid(offer) || !Current()) return false;
        string file = Path.GetFileName(_owner.Image);
        if (file.Length > 70 || file.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            app.Title.Length > 80 || !SetWindowTextW(_label,
            $"通道 {offer.Peer.Channel}　{file}　进程 {pid}　{app.Width} × {app.Height}\r\n{app.Title}\r\n\r\n确认这是单个应用。主控仍须另行批准本次观察。")) return false;
        EnableWindow(_confirm, true);
        ShowWindow(_confirm, 5);
        return true;
    }

    // Reject unsolicited WM_COMMAND, BM_CLICK and SendInput drags. Windows
    // also attributes trusted UIAccess input to IMO_HARDWARE. This is a gesture check,
    // independent of the controller's per-request approval and pipe authentication.
    internal static bool LocalMouse(uint device, uint origin) => device == 2 && origin == 1;
    private static bool LocalMouse() => GetCurrentInputMessageSource(out var source) && LocalMouse(source.Device, source.Origin);

    private nint ConfirmProcedure(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data)
    {
        try
        {
            if (msg == 0x201) _buttonDown = LocalMouse();
            if (msg != 0x202) return DefSubclassProc(hwnd, msg, w, l);
            _confirming = _buttonDown && LocalMouse();
            _buttonDown = false;
            try { return DefSubclassProc(hwnd, msg, w, l); }
            finally { _confirming = false; }
        }
        catch (Exception) { Revoke(); return 0; }
    }

    private nint Procedure(nint hwnd, uint msg, nint w, nint l)
    {
        try
        {
            switch (msg)
            {
                case Close or SessionChange:
                    Revoke();
                    return 0;
                case 0x201 when _owner == null: // WM_LBUTTONDOWN on picker body
                    if (!LocalMouse()) return 0;
                    SetCapture(hwnd);
                    _dragging = GetCapture() == hwnd;
                    return 0;
                case 0x202 when _dragging: // WM_LBUTTONUP
                    _dragging = false;
                    if (!LocalMouse() || GetCapture() != hwnd || !ReleaseCapture() || !Pick()) Revoke();
                    return 0;
                case 0x215: // WM_CAPTURECHANGED
                    _dragging = false;
                    return 0;
                case 0x111 when w == 2: // WM_COMMAND, cancel
                    Revoke();
                    return 0;
                case 0x111 when w == 1 && l == _confirm && _confirming && !_selected.Task.IsCompleted:
                    if (!Current()) { Revoke(); return 0; }
                    ShowWindow(_confirm, 0);
                    SetWindowTextW(_label, "已选定单个应用。关闭本窗口、切换会话或更改目标窗口都会撤销选择。");
                    _selected.TrySetResult(new(offer, Guid.NewGuid(), _application!));
                    return 0;
                case CheckMessage:
                    if (_checks.TryDequeue(out var check))
                    {
                        bool valid = Current();
                        if (!valid) Revoke();
                        check.TrySetResult(valid);
                    }
                    return 0;
            }
            return DefWindowProcW(hwnd, msg, w, l);
        }
        catch (Exception) { Revoke(); return 0; }
    }

    private delegate nint WindowProc(nint hwnd, uint message, nint w, nint l);
    private delegate nint ButtonProc(nint hwnd, uint message, nint w, nint l, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential)] private struct InputSource { public uint Device, Origin; }
    [DllImport("user32")] private static extern bool GetCurrentInputMessageSource(out InputSource source);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, ButtonProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint message, nint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Module, Icon, Cursor, Background, Menu;
        public string Name;
    }
    private delegate void EventCallback(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] private struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }
    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint value);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex, string cls, string text, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint module, nint data);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("kernel32")] private static extern nint GetModuleHandleW(nint name);
    [DllImport("user32")] private static extern nint LoadCursorW(nint instance, nint cursor);
    [DllImport("user32")] private static extern ushort RegisterClassW(ref WindowClass cls);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string cls, nint instance);
    [DllImport("wtsapi32")] private static extern bool WTSQuerySessionInformationW(nint server, int session, int field, out nint data, out int size);
    [DllImport("wtsapi32")] private static extern void WTSFreeMemory(nint data);
    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int show);
    [DllImport("user32")] private static extern bool EnableWindow(nint hwnd, bool enable);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SetWindowTextW(nint hwnd, string text);
    [DllImport("user32")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] private static extern nint GetCapture();
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("user32")] private static extern nint SetWinEventHook(uint min, uint max, nint module, EventCallback callback, uint pid, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("wtsapi32")] private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32")] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
}
