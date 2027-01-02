using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Yomori.Models;
using Yomori.Services;
using Yomori.Transport;

namespace Yomori.Backend.Windows;

// This process has no workspace write lock and no timer or task owner. The one verified parent
// supplies an immutable target. Only an explicit second message may access credentials or connect.
public static class GraphicsWorker
{
    public static int Run(string nonce, string parent)
    {
        if (!Guid.TryParseExact(nonce, "N", out var token) || token == Guid.Empty || !int.TryParse(parent, out var pid) || pid <= 0) return 2;
        int exit = 5;
        var thread = new Thread(() =>
        {
            try
            {
                Marshal.ThrowExceptionForHR(CoInitializeEx(0, 2));
                try { exit = Serve(nonce, pid); }
                finally { CoUninitialize(); }
            }
            catch (Exception ex) { Console.Error.WriteLine($"图形宿主退出 {ex.GetType().Name} 0x{ex.HResult:X8}"); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return exit;
    }
    private static int Serve(string nonce, int pid)
    {
        using var pipe = new NamedPipeClientStream(".", "yomori-surface-" + nonce, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = Process.GetProcessById(pid);
        pipe.Connect(5000);
        if (LocalPipe.Verify(pipe, Environment.ProcessPath!) != pid || owner.HasExited) return 4;
        var hello = LocalPipe.ReadAsync<GraphicsHello>(pipe, timeout.Token).GetAwaiter().GetResult();
        var target = hello.Target;
        if (hello.Instance == Guid.Empty || target.Workspace == Guid.Empty || target.Mode is not (ClientModes.Mstscax or ClientModes.MstscaxCapture or ClientModes.Embedded or ClientModes.DirectGpu)) return 2;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "HostWorkspaces", target.Workspace.ToString("N"));
        Workspace.CheckPath(root);
        var logs = Path.Combine(root, "logs");
        Workspace.CheckPath(logs);
        FailureLog.Configure(logs, logs);
        using var wake = new AutoResetEvent(false);
        void Wake()
        {
            try { wake.Set(); }
            catch (ObjectDisposedException) { /* Pipe completion after worker shutdown. */ }
        }
        // Let the STA release a held button and drain its final messages first.
        // A blocked credential prompt still needs an independent exit deadline.
        owner.Exited += async (_, _) =>
        {
            Wake();
            await Task.Delay(1000).ConfigureAwait(false);
            Environment.Exit(4);
        };
        owner.EnableRaisingEvents = true;
        var ownerHandle = owner.SafeHandle;
        if (owner.HasExited) return 4;
        using var desktop = new GraphicsDesktop(target);
        GraphicsStatus? last = null;
        void Report(GraphicsStatus state)
        {
            if (state == last) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            LocalPipe.WriteAsync(pipe, state, deadline.Token).GetAwaiter().GetResult();
            last = state;
        }
        Report(new("ready"));
        Task<GraphicsControl> Receive()
        {
            var read = LocalPipe.ReadAsync<GraphicsControl>(pipe, CancellationToken.None);
            if (!read.IsCompleted) read.ConfigureAwait(false).GetAwaiter().OnCompleted(Wake);
            return read;
        }
        var next = Receive();
        var trim = hello.TrimPermit == Guid.Empty ? null : new GraphicsTrimDeadline();
        void TrimIfCurrent(int session)
        {
            bool Current() => !next.IsFaulted && !next.IsCanceled && pipe.IsConnected &&
                WaitForSingleObject(ownerHandle, 0) == 258 && desktop.ConnectedSession == session;
            // Diagnostic correlation is unrelated to the private permit or channel identity.
            var correlation = Guid.NewGuid().ToString("N");
            if (WorkingSetTrimmer.TryTrim(correlation,
                () => GraphicsTrimPermit.TryClaim(hello.Instance, hello.TrimPermit, Current)) is not { } result) return;
            FailureLog.Write("memory.trim-before-mib", correlation: correlation, level: FailureLog.Level.Info,
                observations: (int)result.Before, localOnly: true);
            if (result.After is long after)
                FailureLog.Write("memory.trim-after-mib", correlation: correlation, level: FailureLog.Level.Info,
                    observations: (int)after, localOnly: true);
        }
        long started = Environment.TickCount64;
        try
        {
            // WAIT_TIMEOUT means the original process is still alive. Never reopen by PID.
            while (WaitForSingleObject(ownerHandle, 0) == 258)
            {
                // Drain queued lease heartbeats without delaying the next message pump.
                // Preserve a pump boundary after every input or lifecycle command.
                for (int i = 0; i < 8 && next.IsCompleted; i++)
                {
                    var command = next.GetAwaiter().GetResult();
                    next = Receive();
                    if (command.Kind is "connect" or "connect-saved")
                    {
                        Report(new("authorizing"));
                        desktop.Connect(root, command.Kind == "connect-saved");
                    }
                    else if (command.Kind == "probe")
                        Report(new("receipt", Receipt: command.Operation, Delivery: desktop.Probe(command)));
                    else if (command.Kind == "gesture")
                    {
                        if (desktop.Gesture(command) is { } outcome)
                            Report(new("receipt", Receipt: command.Operation, Delivery: outcome));
                    }
                    else if (command.Kind == "track")
                    {
                        if (desktop.Track(command) is { } receipt) Report(receipt);
                    }
                    else desktop.Apply(command);
                    if (command.Kind != "renew") break;
                }
                if (desktop.CheckHold() is { } completed) Report(completed);
                if (!desktop.Created && Environment.TickCount64 - started >= 60000) return 0;
                if (desktop.Pump() is { } status) Report(status);
                if (desktop.Created && trim is { Finished: false })
                {
                    var session = desktop.ConnectedSession;
                    if (trim.Due(Environment.TickCount64, session) && session is int connected)
                        TrimIfCurrent(connected);
                }
                if (desktop.Created) Thread.Sleep(16);
                else if (!next.IsCompleted)
                {
                    // Reuse one wake handle. A late signal is harmless: the loop always
                    // checks the current read before accessing the command.
                    wake.WaitOne(50);
                }
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception ex)
        {
            FailureLog.Write("workspace.graphics-worker", ex, hello.Instance.ToString("N"), localOnly: true);
            if (pipe.IsConnected) Report(new("failed", Error: ex is InvalidOperationException ? ex.Message : "图形宿主发生异常，请检查工作区日志。"));
            return 5;
        }
        return 0;
    }

    private sealed class GraphicsDesktop(GraphicsTarget target) : IDisposable
    {
        private readonly MstscaxSurface _surface = new(target.Channel);
        private readonly bool _capture = target.Mode == ClientModes.MstscaxCapture;
        private EmbeddedDesktop? _embedded;
        private IntPtr _window;
        private Guid _lease;
        private long _renewed, _lastPoll;
        public bool Created { get; private set; }
        // ActiveX has one surface per worker. FreeRDP additionally identifies its native session.
        public int? ConnectedSession => _embedded != null ? _embedded.ConnectedSession :
            _surface.State == MstscaxSurfaceState.Connected ? 0 : null;
        public void Connect(string root, bool savedOnly)
        {
            if (Created) throw new InvalidOperationException("该进程已有连接。");
            var path = Path.Combine(root, "config.json");
            Workspace.CheckPath(path);
            var source = LegacyQueueSource.Capture(path);
            if (source.Digest != target.Version) throw new InvalidOperationException("配置已改变，请重新核对目标。");
            string password = ResolvePassword(target, source, savedOnly);
            if (!source.IsCurrent()) throw new InvalidOperationException("确认期间目标已改变，本次未连接。");
            if (target.Mode is ClientModes.Embedded or ClientModes.DirectGpu)
            {
                _embedded = new EmbeddedDesktop();
                _embedded.Start(target, password);
                Created = true;
                return;
            }
            if (!_capture)
            {
                // The native child never changes parents, even across multiple UI lifetimes.
                _window = NativeMethods.CreateWindowExW(0, "STATIC", "Yomori · " + target.Channel,
                    0x02CF0000, unchecked((int)0x80000000), 0, Math.Min(target.Width + 16, 1350), Math.Min(target.Height + 40, 840),
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (_window == IntPtr.Zero) throw new InvalidOperationException("无法创建远程画面的独立父窗口。");
            }
            var presentation = _capture ? MstscaxPresentation.CaptureTopLevel : MstscaxPresentation.ChildWindow;
            if (!_surface.CreateHost(target.Width, target.Height, _window, presentation, null) || (_capture && !_surface.IsCloaked))
                throw new InvalidOperationException("远程桌面控件创建或隐藏失败，已停止连接。");
            int slash = target.User.LastIndexOf('\\');
            var options = new MstscaxConnectOptions
            {
                Server = target.Address, Port = target.Port, DesktopWidth = target.Width, DesktopHeight = target.Height,
                Domain = slash > 0 ? target.User[..slash] : "", UserName = slash > 0 ? target.User[(slash + 1)..] : target.User,
                Password = password, SmartSizing = true
            };
            if (!_surface.Configure(options, null)) throw new InvalidOperationException("无法配置远程桌面控件。");
            options.Password = "";
            if (!_capture) _surface.PrepareHiddenConnect();
            if (!_surface.Connect(null)) throw new InvalidOperationException("远程桌面控件拒绝连接。");
            Created = true;
        }
        private HeldGesture? _hold;
        private GraphicsStatus? EndHold(string? delivery)
        {
            if (_hold == null || delivery == null) return null;
            var id = _hold.Operation;
            _hold = null;
            return new("receipt", Receipt: id, Delivery: delivery);
        }
        public GraphicsStatus? CheckHold() => EndHold(_hold?.Check(Environment.TickCount64));
        public GraphicsStatus? Track(GraphicsControl message)
        {
            if (_hold == null || _hold.Operation != message.Operation || message.Lease != _lease ||
                message.Gesture is not { Kind: "track" or "release" } update || !ManualInput.Current(update, message.Peer)) return null;
            return EndHold(_hold.Update(Environment.TickCount64, update.Issued, update.X, update.Y, update.Kind == "release"));
        }
        public string Probe(GraphicsControl message)
        {
            if (!Created || target.InputLocked || target.Mode != ClientModes.DirectGpu || _embedded == null || _hold != null ||
                message.Probe is not { } stroke || message.Gesture != null || message.Operation == Guid.Empty ||
                message.Lease == Guid.Empty || message.Lease != _lease || Environment.TickCount64 - _renewed is < 0 or >= 6000 ||
                !stroke.Current(message.Peer)) return "rejected";
            return _embedded.Probe(stroke, message.Peer);
        }
        public string? Gesture(GraphicsControl message)
        {
            if (target.InputLocked || !Created || message.Gesture is not { } input || message.Lease == Guid.Empty || _lease != message.Lease ||
                Environment.TickCount64 - _renewed >= 6000 || input.Kind is "claim" or "claim-relative" or "relative" || !ManualInput.Current(input, message.Peer)) return "rejected";
            if (_hold != null || input.Kind is "track" or "release") return "rejected";
            bool Current() => _lease == message.Lease && Environment.TickCount64 - _renewed < 6000 &&
                ManualInput.Focused(input.Window, message.Peer) &&
                (_embedded?.CanSendKey(message.Lease) ?? (_capture && _surface.IsLoginComplete && _surface.InputEnabled));
            if (input.Kind is "hold-key" or "ctrl-key" or "shift-key")
            {
                uint keyScan = ManualInput.MapVirtualKeyW((uint)input.Key, 4);
                if ((keyScan & 255) == 0) return "rejected";
                bool Send(int key, uint code, bool down) => _embedded != null
                    ? _embedded.Key(message.Lease, code, down) : _surface.SendKey(key, (int)code, down, 0, null);
                bool Key(bool down) => Send(input.Key, keyScan, down);
                if (input.Kind != "hold-key")
                {
                    int modifier = input.Kind == "ctrl-key" ? 17 : 16;
                    uint code = ManualInput.MapVirtualKeyW((uint)modifier, 4);
                    if ((code & 255) == 0) return "rejected";
                    return HeldGesture.Chord(Current, down => Send(modifier, code, down), Key);
                }
                _hold = new(message.Operation, input.Issued, 0, 0, Current,
                    (action, _, _) => action != "move" && Key(action == "down"));
                var result = _hold.Begin();
                if (result != null) _hold = null;
                return result;
            }
            if (input.Kind is "hold-left" or "hold-right")
            {
                string button = input.Kind[5..];
                _hold = new(message.Operation, input.Issued, input.X, input.Y,
                    () => _lease == message.Lease && Environment.TickCount64 - _renewed < 6000 &&
                        ManualInput.Focused(input.Window, message.Peer) &&
                        (_embedded != null || (_capture && _surface.IsLoginComplete && _surface.InputEnabled)),
                    (action, x, y) => _embedded != null ? _embedded.Pointer(message.Lease, button, action, x, y) :
                        _surface.SendPointer(action, button, x, y, 0, null));
                var result = _hold.Begin();
                if (result != null) _hold = null;
                return result;
            }
            uint scan = input.Kind == "key" ? ManualInput.MapVirtualKeyW((uint)input.Key, 4) : 0;
            if (input.Kind == "key" && (scan & 0xff) == 0) return "rejected";
            if (_embedded != null) return _embedded.Gesture(input, scan, _lease);
            if (!_capture || !_surface.IsLoginComplete || !_surface.InputEnabled) return "rejected";
            return ManualInput.Pair(down => input.Kind == "key"
                ? _surface.SendKey(input.Key, (int)scan, down, 0, null)
                : _surface.SendPointer(down ? "down" : "up", input.Kind, input.X, input.Y, 0, null));
        }
        public void Apply(GraphicsControl message)
        {
            if (message.Kind is "observe" or "stop-observing")
            {
                _embedded?.Observe(message);
                return;
            }
            if (message.Lease == Guid.Empty) return;
            if (message.Kind != "unmount" && Environment.TickCount64 - message.Issued >= 6000) return;
            if (message.Kind is "mount" or "renew" && _lease == Guid.Empty) _lease = message.Lease;
            if (message.Lease != _lease) return;
            if (message.Kind == "unmount") _lease = Guid.Empty;
            else if (message.Kind is "renew" or "mount") _renewed = message.Issued;
        }
        public GraphicsStatus? Pump()
        {
            for (int i = 0; i < 128 && PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1); i++)
            {
                if (msg.Id == 0x12) throw new InvalidOperationException("图形线程已结束。");
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            if (!Created) return null;
            var now = Environment.TickCount64;
            if (now - _renewed >= 6500) _lease = Guid.Empty;
            if (_embedded != null) return _embedded.Pump(_lease);
            if (!_capture)
            {
                if (!NativeMethods.IsWindow(_window)) throw new InvalidOperationException("原生画面窗口已关闭。");
                bool visible = _lease != Guid.Empty;
                if (visible != NativeMethods.IsWindowVisible(_window)) NativeMethods.ShowWindow(_window, visible ? 4 : 0);
                if (visible && NativeMethods.GetClientRect(_window, out var area) && area.Right > 0 && area.Bottom > 0)
                    _surface.SetWindowBounds(0, 0, area.Right, area.Bottom, true);
            }
            if (now - _lastPoll >= 1000) { _surface.Poll(); _lastPoll = now; }
            var state = _surface.State.ToString().ToLowerInvariant();
            return new(state, _capture ? _surface.CaptureHwnd.ToInt64() : null, _surface.IsLoginComplete,
                state is "failed" or "disconnected" ? "远程连接已中断，请核对目标和登录状态。" : null);
        }
        public void Dispose()
        {
            _hold?.Finish();
            _embedded?.Dispose();
            _surface.Dispose();
            if (_window != IntPtr.Zero && NativeMethods.IsWindow(_window)) NativeMethods.DestroyWindow(_window);
        }
    }
    private static string ResolvePassword(GraphicsTarget target, LegacyQueueSource source, bool savedOnly)
    {
        var key = RdpCredentialStore.WorkspaceKey(target.Workspace, target.Host, target.User);
        var stored = RdpCredentialStore.ReadSecretWithStatus(key);
        if (stored.Status == CredentialReadStatus.Found && !string.IsNullOrEmpty(stored.Secret)) return stored.Secret;
        if (savedOnly) throw new InvalidOperationException("自动连接需要已保存的工作区凭据。请在界面中手动连接一次。");
        if (stored.Status == CredentialReadStatus.Failed) throw new InvalidOperationException("无法访问工作区凭据。");
        var info = new Prompt { Size = Marshal.SizeOf<Prompt>(), Title = "Yomori 独立工作区",
            Message = $"远程桌面 {target.Host} · {target.User}。仅用于此工作区。" };
        var account = new StringBuilder(target.User, 514);
        var password = new StringBuilder(257);
        bool save = false;
        uint code = CredUIPromptForCredentialsW(ref info, key, IntPtr.Zero, 0, account, account.Capacity,
            password, password.Capacity, ref save, 0x40000 | 0x80 | 0x2 | 0x40 | 0x100000);
        string secret;
        try
        {
            if (code != 0 || account.ToString() != target.User || password.Length == 0)
                throw new InvalidOperationException("登录已取消或账户不符，未发起远程连接。");
            secret = password.ToString();
        }
        finally
        {
            for (int i = 0; i < password.Length; i++) password[i] = (char)0;
            password.Clear();
        }
        if (!source.IsCurrent()) throw new InvalidOperationException("确认期间目标已改变，本次未保存凭据或连接。");
        if (save && !RdpCredentialStore.WriteSecret(key, target.User, secret)) throw new InvalidOperationException("工作区凭据保存失败。");
        return secret;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Prompt { public int Size; public IntPtr Parent; public string Message, Title; public IntPtr Banner; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public uint Id; public UIntPtr WParam; public IntPtr LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message msg);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint apartment);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint milliseconds);
    [DllImport("credui.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CredUIPromptForCredentialsW(ref Prompt info, string target, IntPtr reserved, int error,
        StringBuilder username, int userLength, StringBuilder password, int passwordLength, ref bool save, int flags);
}
