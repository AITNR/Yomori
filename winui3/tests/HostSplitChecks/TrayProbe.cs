using System.Runtime.InteropServices;
using Yomori.Services;

// Exercise only our own hidden window. Never broadcast or restart Explorer.
internal sealed class TrayProbe(CancellationToken ct)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public TrayNative.POINT Point;
        public uint Private;
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string className, string? name);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles,
        uint timeout, uint mask, uint flags);

    private readonly TrayIcon _tray = new("") { Tip = "Yomori isolated test" };
    private nint _window;
    private int _shows, _lost;
    private bool _registered;

    internal static Task RunAsync(Action<TrayProbe> exercise, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { new TrayProbe(ct).Run(exercise); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private void Run(Action<TrayProbe> exercise)
    {
        using (_tray)
        {
            _tray.ShowRequested += (_, _) => _shows++;
            _tray.RegistrationLost += (_, _) => _lost++;
            _registered = _tray.TryInstall();
            _window = FindWindowW("YomoriTrayWindow-" + _tray.DiagnosticId, "YomoriTray");
            CheckWindow();
            if (!_registered && (GetShellWindow() != 0 || !_tray.LastError.Contains("Shell_NotifyIcon")))
                throw new InvalidOperationException(_tray.LastError);
            if (_registered && !_tray.TryInstall()) throw new InvalidOperationException("Repeated registration failed");
            Console.WriteLine($"tray hwnd={_window} shell={GetShellWindow() != 0} installed={_registered} reason={_tray.LastError}");
            CheckCallback();
            exercise(this);
            CheckCallback();
        }
        if (_tray.IsInstalled || IsWindow(_window)) throw new InvalidOperationException("Tray window leaked");
        Console.WriteLine($"tray hidden-window released callbacks={_shows} registrationLost={_lost} ExplorerRestart=untested");
    }

    internal void CheckCallback(bool recreate = false)
    {
        CheckWindow();
        int lost = _lost;
        var data = new TrayNative.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<TrayNative.NOTIFYICONDATAW>(), hWnd = _window, uID = 1,
            szTip = _tray.Tip, szInfo = "", szInfoTitle = ""
        };
        if (recreate)
        {
            // Remove only the fixture icon before replaying Explorer's registered message.
            if (_registered && !TrayNative.Shell_NotifyIconW(TrayNative.NIM_DELETE, ref data))
                throw new InvalidOperationException("Cannot remove test icon before simulated shell recreation");
            Post(TrayNative.RegisterWindowMessageW("TaskbarCreated"), 0);
        }
        int before = _shows;
        Post(TrayNative.TrayCallbackMessage, (nint)TrayNative.WM_LBUTTONUP);
        Drain();
        data.uFlags = TrayNative.NIF_TIP;
        if (_registered && !TrayNative.Shell_NotifyIconW(TrayNative.NIM_MODIFY, ref data))
            throw new InvalidOperationException("Shell lost the test icon");
        if (_shows != before + 1 || _tray.IsInstalled != _registered || _lost - lost != (recreate && !_registered ? 1 : 0))
            throw new InvalidOperationException("Unexpected tray event or registration state");
        if (recreate) Console.WriteLine(_registered ? "tray simulated TaskbarCreated re-registered" :
            "LIMITED no shell, registration loss observed, real tray icon unverified");
    }

    private void CheckWindow()
    {
        if (_window == 0 || GetWindowThreadProcessId(_window, out uint pid) != GetCurrentThreadId() ||
            pid != Environment.ProcessId || IsWindowVisible(_window))
            throw new InvalidOperationException("Missing or foreign hidden window: " + _tray.LastError);
    }

    private void Post(uint message, nint data)
    {
        if (message == 0 || !TrayNative.PostMessageW(_window, message, 0, data))
            throw new InvalidOperationException("Cannot post to fixture window");
    }

    private void Drain()
    {
        while (PeekMessageW(out var msg, 0, 0, 0, 1))
        {
            ct.ThrowIfCancellationRequested();
            DispatchMessageW(ref msg);
        }
    }

    // Keep pumping the STA while asynchronous pipe I/O runs on the thread pool.
    internal void Wait(Task work)
    {
        while (!work.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            Drain();
            if (MsgWaitForMultipleObjectsEx(0, 0, 10, 0x04ff, 4) == uint.MaxValue)
                throw new InvalidOperationException("Waiting for window messages failed");
        }
        work.GetAwaiter().GetResult();
    }
}
