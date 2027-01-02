using System.Runtime.InteropServices;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Dedicated graphics process only. Decode, present and release stay outside the WinUI viewer.
internal sealed class EmbeddedDesktop : IDisposable
{
    private readonly RdpEmbeddedClient _client = new();
    internal int? ConnectedSession
    {
        get
        {
            if (_client.State != RdpClientState.Connected) return null;
            var session = _client.Session;
            return session > 0 ? session : null;
        }
    }
    private CompositionWindow? _window;
    private nint _presenter;
    private long _arrived, _presented, _waitingSince;
    private bool _consumer, _direct;
    private Guid _lease;
    private uint _width, _height;
    internal string Probe(ProbeStroke stroke, int peer)
    {
        if (!_direct || _client.ProbeDesktop is not { } desktop || desktop.Width != stroke.Width || desktop.Height != stroke.Height ||
            _width != desktop.Width || _height != desktop.Height || !_client.BeginProbe(stroke, desktop)) return "rejected";
        bool attempted = false;
        try
        {
            bool accepted = _client.SubmitProbe(stroke, desktop, CancellationToken.None, session =>
            {
                if (!stroke.Current(peer)) return false;
                attempted = true;
                // Extended scan code for Right. SkyWire pairs each press with its release.
                return SkyWire.Enqueue(stroke.Step, stroke.Move,
                    flags => RdpNativeInterop.ycn_rdp_send_mouse(session, flags, (ushort)stroke.X, (ushort)stroke.Y) == 0,
                    down => RdpNativeInterop.ycn_rdp_send_key(session, down ? 1 : 0, 1, 0x4d) == 0);
            });
            return accepted ? "queued" : attempted ? "unknown" : "rejected";
        }
        finally { _client.EndProbe(stroke); }
    }
    public string Gesture(Yomori.Contracts.ManualGesture input, uint scan, Guid lease)
    {
        if (_client.State != RdpClientState.Connected || (!_direct && (_lease != lease || _window == null)) ||
            _width is 0 or > 65535 || _height is 0 or > 65535) return "rejected";
        if (input.Kind == "key")
            return ManualInput.Pair(down => _client.SendKey(down, (scan & 0xff00) == 0xe000, (ushort)(scan & 255)));
        ushort x = (ushort)Math.Round(input.X * (_width - 1)), y = (ushort)Math.Round(input.Y * (_height - 1));
        uint button = input.Kind == "left" ? 0x1000u : 0x2000u;
        return ManualInput.Pair(down => _client.SendMouse(button | (down ? 0x8000u : 0u), x, y));
    }
    internal bool CanSendKey(Guid lease) => _client.State == RdpClientState.Connected &&
        (_direct || (_lease == lease && _window != null));
    internal bool Key(Guid lease, uint scan, bool down) => (!down || CanSendKey(lease)) &&
        _client.SendKey(down, (scan & 0xff00) == 0xe000, (ushort)(scan & 255));
    internal bool Pointer(Guid lease, string button, string action, double x, double y)
    {
        if (_client.State != RdpClientState.Connected || _width is 0 or > 65535 || _height is 0 or > 65535 ||
            (action != "up" && !_direct && (_lease != lease || _window == null))) return false;
        uint flags = action == "move" ? 0x0800u : (button == "left" ? 0x1000u : 0x2000u) | (action == "down" ? 0x8000u : 0u);
        return _client.SendMouse(flags, (ushort)Math.Round(x * (_width - 1)), (ushort)Math.Round(y * (_height - 1)));
    }
    private string? _displayError;
    public void Start(GraphicsTarget target, string password)
    {
        // Package layout is <application>/server/Yomori.Host.exe. Do not probe PATH or the working directory.
        var directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        var library = Path.Combine(directory, "ycn_rdp.dll");
        Workspace.CheckPath(directory);
        Workspace.CheckPath(library);
        if (!File.Exists(library)) throw new InvalidOperationException("缺少同版本 FreeRDP 原生组件，请使用完整整包。");
        nint module = LoadLibraryExW(library, 0, 0x00000100 | 0x00000800);
        if (module == 0) throw new InvalidOperationException($"FreeRDP 加载失败，系统错误 {Marshal.GetLastWin32Error()}。");
        // One pinned native module per worker. Native callback teardown may outlive Disconnect.
        NativeLibrary.SetDllImportResolver(typeof(RdpNativeInterop).Assembly, (name, _, _) => name == "ycn_rdp" ? module : 0);
        int slash = target.User.LastIndexOf((char)92);
        _direct = target.Mode == ClientModes.DirectGpu;
        _width = (uint)target.Width;
        _height = (uint)target.Height;
        if (!_direct) _client.FrameArrived += OnFrame;
        if (!_client.Connect(new RdpConnectInfo
        {
            Host = target.Address, Port = checked((ushort)target.Port), Password = password,
            Username = slash > 0 ? target.User[(slash + 1)..] : target.User, Domain = slash > 0 ? target.User[..slash] : "",
            DesktopWidth = checked((uint)target.Width), DesktopHeight = checked((uint)target.Height),
            UseGfx = true, DirectGpuGfx = _direct, AllowSelfsigned = false
        })) throw new InvalidOperationException("FreeRDP 未能启动，请检查配套组件与目标证书。");
        if (!_direct && !_client.Avc444DirectRequested) throw new InvalidOperationException("原生组件未提供 AVC444 GPU 直显能力，未切换为软件复制。");
    }
    private void OnFrame(object? sender, RdpFrameEventArgs args) => Interlocked.Increment(ref _arrived);
    private readonly BackgroundPictureMonitor _monitor = new();
    private byte[]? _luma;
    internal void Observe(GraphicsControl message)
    {
        if (_direct) return;
        if (message.Kind == "observe") _monitor.Apply(message.Lease, message.Issued, Environment.TickCount64, message.TaskToken, message.Seconds);
        else _monitor.Stop(message.Lease);
    }
    public GraphicsStatus Pump(Guid lease)
    {
        var state = _client.State;
        if (state is RdpClientState.Disconnected or RdpClientState.Failed)
            throw new InvalidOperationException("FreeRDP 连接已结束，请核对凭据、证书和远程服务。");
        // A base connection is never frame evidence for a direct publisher.
        if (_direct) return new(state == RdpClientState.Connected ? "connected" : "connecting");
        var observing = _monitor.Advance(Environment.TickCount64);
        if (!observing) _luma = null;
        if (_lease != lease || (_consumer && lease == Guid.Empty && !observing))
        {
            StopViewing(keepDecoder: observing);
            _lease = lease;
            _displayError = null;
        }
        if (_displayError != null) return new("display-error", Error: _displayError, DisplayLease: lease);
        if (state != RdpClientState.Connected) return new("connecting");
        if (lease == Guid.Empty && !observing) return new("connected");
        if (!_consumer)
        {
            _presented = Interlocked.Read(ref _arrived);
            _client.AddFrameConsumer();
            _consumer = true;
        }
        try
        {
            // With no viewer only pump the GPU during a sampling request. Never create a window.
            var status = lease == Guid.Empty && _monitor.Ticket == 0 ? new GraphicsStatus("connected") : Present();
            return status with { Observation = _monitor.Token, Sampled = _monitor.Sampled, Quiet = _monitor.Quiet,
                QuietTask = _monitor.TaskQuiet ? _monitor.TaskToken : Guid.Empty, Evidence = _monitor.Evidence };
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.embedded-present", error, localOnly: true);
            StopViewing();
            _displayError = error is InvalidOperationException ? error.Message : "GPU 呈现失败，连接保留，请检查工作区日志。";
            return new("display-error", Error: _displayError, DisplayLease: lease);
        }
    }
    private GraphicsStatus Present()
    {
        if (_waitingSince == 0) _waitingSince = Environment.TickCount64;
        var sequence = Interlocked.Read(ref _arrived);
        bool active = _client.Avc444DirectActive;
        if (!active && _window != null) throw new InvalidOperationException("AVC444 直显已中断，连接保留。");
        if (sequence != _presented && active)
        {
            var ticket = _monitor.Ticket;
            long sampled = 0;
            var result = ticket == 0
                ? _client.PresentAvc444(ref _presenter, out var chain, out uint width, out uint height)
                : _client.PresentAvc444WithSample(ref _presenter, out chain, out width, out height, ticket,
                    _monitor.Requested, _luma ??= new byte[PreviewStallDetector.Side * PreviewStallDetector.Side], out sampled);
            if (result < 0 || (result == 0 && _window != null)) throw new InvalidOperationException("AVC444 GPU 直显发生中断。");
            if (result == 1)
            {
                if (_lease != Guid.Empty)
                {
                    _window ??= new CompositionWindow(checked((int)width), checked((int)height));
                    _window.Bind(chain, width, height);
                }
                if (sampled > 0 && _luma != null)
                    _monitor.Accept(ticket, sampled, Environment.TickCount64, checked((int)width), checked((int)height), _luma);
                (_width, _height) = (width, height);
                _presented = sequence;
            }
        }
        if (_lease == Guid.Empty) return new("connected");
        if (_window == null && Environment.TickCount64 - _waitingSince > 20000)
            throw new InvalidOperationException("20 秒内未收到 AVC444 直显首帧，请核对协商编码和硬解支持。");
        return new(_window == null ? "waiting-frame" : "presenting", _window?.Window.ToInt64(), DisplayLease: _lease);
    }
    private void StopViewing(bool keepDecoder = false)
    {
        _monitor.Reset();
        _luma = null;
        if (_consumer && !keepDecoder)
        {
            _client.RemoveFrameConsumer();
            _consumer = false;
        }
        _presented = Interlocked.Read(ref _arrived);
        _waitingSince = 0;
        _window?.Dispose();
        _window = null;
        if (_presenter != 0) RdpNativeInterop.ycn_rdp_avc444_release_v1(_presenter);
        _presenter = 0;
    }
    public void Dispose()
    {
        if (!_direct) _client.FrameArrived -= OnFrame;
        StopViewing();
        _client.Dispose();
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);
}
