using System.Runtime.InteropServices;
using Yomori.Services;

// Exercise only our own hidden window. Never broadcast or restart Explorer.
internal sealed class TrayProbe(StaPump pump)
{
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string className, string? name);

    private readonly TrayIcon _tray = new("") { Tip = "Yomori isolated test" };
    private nint _window;
    private int _shows, _lost;
    private bool _registered;

    internal static Task RunAsync(Action<TrayProbe> exercise, CancellationToken ct) =>
        StaPump.RunAsync(pump => new TrayProbe(pump).Run(exercise), ct);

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
        if (_registered) CheckWorkspaceRetirement();
        Console.WriteLine($"tray hidden-window released callbacks={_shows} registrationLost={_lost} ExplorerRestart=untested");
    }

    private void CheckWorkspaceRetirement()
    {
        // Only the private test HWND receives simulated callbacks. Never show a balloon.
        using var workspace = new TrayIcon("") { WorkspaceMenu = true, Tip = "Yomori isolated retirement test" };
        if (!workspace.TryInstall()) throw new InvalidOperationException(workspace.LastError);
        var handle = FindWindowW("YomoriTrayWindow-" + workspace.DiagnosticId, "YomoriTray");
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) != GetCurrentThreadId() ||
            pid != Environment.ProcessId || IsWindowVisible(handle)) throw new InvalidOperationException("Unexpected tray owner");
        int clicks = 0;
        workspace.BalloonClosed += clicked => { if (clicked) clicks++; };
        if (!workspace.RetireWorkspaceBalloon() || !workspace.IsInstalled)
            throw new InvalidOperationException("Workspace icon did not re-register");
        foreach (int id in new[] { 1, 2 })
        {
            if (!TrayNative.PostMessageW(handle, TrayNative.TrayCallbackMessage, (nint)id, (nint)0x405))
                throw new InvalidOperationException("Cannot post workspace callback");
            pump.Drain();
            if (clicks != id - 1) throw new InvalidOperationException("Wrong workspace notification identity");
        }
        Console.WriteLine("PASS tray missing close recovery, stale click rejected, current click accepted");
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
        pump.Drain();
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

    internal void Wait(Task work) => pump.Wait(work);
}
