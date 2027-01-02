using System.Diagnostics;
using System.Threading.Channels;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.Transport;

namespace Yomori.Backend.Windows;

public sealed record GraphicsTarget(Guid Workspace, string Channel, string Mode, string Host, string Address,
    int Port, string User, int Width, int Height, string Version, bool InputLocked);
internal sealed record GraphicsHello(Guid Instance, GraphicsTarget Target, Guid TrimPermit);
internal sealed record GraphicsControl(string Kind, Guid Lease = default, long Issued = 0,
    Guid Operation = default, int Peer = 0, ManualGesture? Gesture = null, Guid TaskToken = default, int Seconds = 0,
    ProbeStroke? Probe = null);
internal sealed record GraphicsStatus(string State, long? Capture = null, bool LoggedIn = false, string? Error = null, Guid DisplayLease = default,
    Guid Receipt = default, string? Delivery = null, Guid Observation = default, long Sampled = 0, bool Quiet = false, Guid QuietTask = default, WorkspaceStallEvidence? Evidence = null);

// One process and one private pipe per connection. The ordered host is the only lease writer.
// Neither a UI lease expiry nor a request timeout may initiate a second connection.
public sealed class GraphicsSession : IDisposable
{
    private readonly Process _child;
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<GraphicsControl> _send = Channel.CreateBounded<GraphicsControl>(16);
    private readonly Task _pump;
    private volatile GraphicsStatus _status = new("starting");
    // The child owns a single presentation. Its lease outlives either UI subscription.
    // The host is the only writer. Network continuations read an immutable snapshot.
    private sealed record MonitorState(Guid Display, Guid Observation, long Renewed);
    private volatile MonitorState _monitorState = new(default, default, 0);
    private Guid _lease { get => _monitorState.Display; set => _monitorState = _monitorState with { Display = value }; }
    private readonly record struct Viewer(bool Observer, long Renewed);
    private readonly Dictionary<Guid, Viewer> _windows = new();
    private sealed record Pending(Guid Id, TaskCompletionSource<string> Completion);
    private Pending? _pending;
    public bool Owns(Guid lease) => !_closing && _windows.TryGetValue(lease, out var viewer) &&
        !viewer.Observer && Environment.TickCount64 - viewer.Renewed < 6000;
    public Task<string> DispatchGesture(Guid operation, Guid lease, int peer, ManualGesture gesture)
        => DispatchInput(lease, new("gesture", _lease, gesture.Issued, operation, peer, gesture));

    internal Task<string> DispatchProbe(Guid lease, int peer, ProbeStroke stroke)
        => DispatchInput(lease, new("probe", _lease, stroke.Issued, Guid.NewGuid(), peer, Probe: stroke));

    private Task<string> DispatchInput(Guid lease, GraphicsControl message)
    {
        if (!Owns(lease)) throw new InvalidOperationException("查看租约已失效。");
        var pending = new Pending(message.Operation, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref _pending, pending, null) != null) throw new InvalidOperationException("上次输入尚未确认。");
        try { Post(message); }
        catch { Interlocked.CompareExchange(ref _pending, null, pending); throw; }
        return pending.Completion.Task;
    }
    public bool TrackGesture(Guid operation, Guid lease, int peer, ManualGesture gesture)
    {
        if (!Owns(lease) || Volatile.Read(ref _pending)?.Id != operation || _pump.IsCompleted) return false;
        return _send.Writer.TryWrite(new("track", _lease, gesture.Issued, operation, peer, gesture));
    }
    private bool _requested, _closing;
    private readonly int _pid;
    public GraphicsTarget Target { get; }
    public Guid Instance { get; }
    public bool Ended => _pump.IsCompleted && _child.HasExited;
    private bool _muted;
    public void SetMuted(bool muted)
    {
        // Keep the original process handle alive while enumerating endpoint sessions.
        // An exited process with an open handle cannot be confused with a reused PID.
        if (_closing || _pump.IsCompleted || _child.HasExited)
            throw new InvalidOperationException("图形进程已退出，未修改声音。");
        if (!Yomori.Services.ProcessAudioMute.TrySetMute(_pid, muted, out _))
            throw new InvalidOperationException("未找到可控制的图形进程音频会话。请等到远端出声后重试。");
        if (_child.HasExited) throw new InvalidOperationException("图形进程已退出，静音状态未确认。");
        _muted = muted;
    }
    public SurfaceView View
    {
        get
        {
            var status = _status;
            if (Target.Mode == "embedded" && status.DisplayLease != _lease && status.State is "presenting" or "display-error")
                status = new(_lease == Guid.Empty ? "connected" : "waiting-frame");
            return new(Instance, Target.Channel, Target.Mode, _closing ? "closing" : status.State, _pid,
                status.Capture, _windows.Count != 0, status.LoggedIn, status.Error, _windows.Count, Muted: _muted);
        }
    }
    public GraphicsSession(Guid instance, GraphicsTarget target, CancellationToken trimCancellation)
    {
        Target = target;
        Instance = instance;
        var nonce = Guid.NewGuid().ToString("N");
        var pipe = LocalPipe.Listen("yomori-surface-" + nonce);
        try
        {
            var image = Environment.ProcessPath!;
            _child = Process.Start(new ProcessStartInfo(image) { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { "--graphics-worker", nonce, Environment.ProcessId.ToString() } })
                ?? throw new IOException("图形宿主启动失败。");
            _pid = _child.Id;
            _pump = PumpAsync(pipe, image, trimCancellation);
        }
        catch { pipe.Dispose(); throw; }
    }
    private async Task PumpAsync(System.IO.Pipes.NamedPipeServerStream pipe, string image, CancellationToken trimCancellation)
    {
        using (pipe)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token))
        {
            try
            {
                stop.CancelAfter(TimeSpan.FromSeconds(12));
                await pipe.WaitForConnectionAsync(stop.Token);
                if (LocalPipe.Verify(pipe, image) != _pid || _child.HasExited) throw new UnauthorizedAccessException();
                using var trim = GraphicsTrimPermit.Create(Instance, trimCancellation, stop.Token);
                await LocalPipe.WriteAsync(pipe, new GraphicsHello(Instance, Target, trim?.Id ?? Guid.Empty), stop.Token);
                var ready = await LocalPipe.ReadAsync<GraphicsStatus>(pipe, stop.Token);
                if (ready.State != "ready") throw new InvalidDataException("图形宿主握手异常。");
                _status = ready;
                stop.CancelAfter(Timeout.Infinite);
                var reader = ReadAsync();
                var writer = WriteAsync();
                await Task.WhenAny(reader, writer);
                stop.Cancel();
                await Task.WhenAll(reader, writer);

                async Task ReadAsync()
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var frame = await LocalPipe.ReadAsync<GraphicsStatus>(pipe, stop.Token);
                        if (frame.Receipt == Guid.Empty) { _status = frame; continue; }
                        var pending = Volatile.Read(ref _pending);
                        if (pending != null && pending.Id == frame.Receipt && Interlocked.CompareExchange(ref _pending, null, pending) == pending)
                            pending.Completion.TrySetResult(frame.Delivery ?? "unknown");
                    }
                }
                async Task WriteAsync()
                {
                    await foreach (var command in _send.Reader.ReadAllAsync(stop.Token))
                        await LocalPipe.WriteAsync(pipe, command, stop.Token);
                }
            }
            catch (Exception e)
            {
                if (!_closed.IsCancellationRequested && !_closing)
                {
                    if (_status.Error == null) _status = new("failed", Error: "图形宿主连接已断开，请检查工作区日志。");
                    Yomori.Services.FailureLog.Write("workspace.graphics", e, Instance.ToString("N"), localOnly: true);
                }
            }
            finally
            {
                pipe.Dispose();
                _send.Writer.TryComplete();
                try
                {
                    try { await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (TimeoutException)
                    {
                        if (!_child.HasExited) _child.Kill();
                        await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    }
                }
                catch (Exception error)
                {
                    Yomori.Services.FailureLog.Write("workspace.graphics-exit", error, Instance.ToString("N"), localOnly: true);
                    _status = new("failed", Error: "未能确认图形宿主退出，请检查进程状态。");
                }
            }
        }
    }
    public void Confirm(bool savedOnly = false)
    {
        if (_requested || _closing || _status.State != "ready") throw new InvalidOperationException("该宿主尚未就绪或已收到连接请求。");
        Post(new(savedOnly ? "connect-saved" : "connect"));
        _requested = true;
    }
    public void Mount(Guid lease, bool renew, bool observer = false)
    {
        Expire();
        if (lease == Guid.Empty || _closing || _status.State is "failed" or "disconnected" or "starting")
            throw new InvalidOperationException("图形宿主或租约不可用。");
        if (renew)
        {
            if (!_windows.TryGetValue(lease, out var viewer)) throw new InvalidOperationException("查看租约已失效。");
            observer = viewer.Observer;
        }
        else if ((observer && Target.Mode is not ("mstscax_capture" or "embedded")) ||
            _windows.ContainsKey(lease) || _windows.Values.Any(v => v.Observer == observer))
            throw new InvalidOperationException("此模式不支持额外观察窗口或同类窗口已打开。");
        var now = Environment.TickCount64;
        var first = _windows.Count == 0;
        var display = first ? Guid.NewGuid() : _lease;
        Post(new(first ? "mount" : "renew", display, now));
        _lease = display;
        _windows[lease] = new(observer, now);
    }
    public void Unmount(Guid lease)
    {
        if (!_windows.ContainsKey(lease)) throw new InvalidOperationException("此显示租约已失效。");
        if (_windows.Count == 1)
        {
            Post(new("unmount", _lease));
            _lease = Guid.Empty;
        }
        _windows.Remove(lease);
    }
    private Guid _observation => _monitorState.Observation;
    private long _renewedObservation => _monitorState.Renewed;
    public bool Observing => _observation != Guid.Empty;
    public Guid Observation => _observation;
    public bool LiveObservation(Guid token) => LiveObservation(token, _status);
    private bool LiveObservation(Guid token, GraphicsStatus status)
    {
        var state = _monitorState;
        return token != Guid.Empty && state.Observation == token && !_pump.IsCompleted && status.Error == null &&
            status.State is "connected" or "presenting" && status.DisplayLease == state.Display && status.Observation == token &&
            Environment.TickCount64 - state.Renewed is >= 0 and < BackgroundPictureMonitor.LeaseMs &&
            status.Sampled > 0 && Environment.TickCount64 - status.Sampled is >= 0 and <= 8000;
    }
    internal WorkspaceStallEvidence? CurrentEvidence()
    {
        var status = _status;
        return LiveObservation(status.Observation, status) && status.Evidence is { } sample && sample.Source == status.Sampled && sample.Observation == status.Observation &&
            sample.Task == status.QuietTask ? sample : null;
    }
    public void Observe(bool enabled)
    {
        if (enabled == Observing) return;
        if (enabled)
        {
            var token = Guid.NewGuid();
            var now = Environment.TickCount64;
            Post(new("observe", token, now));
            _monitorState = new(_lease, token, now);
        }
        else
        {
            _send.Writer.TryWrite(new("stop-observing", _observation));
            _monitorState = new(_lease, Guid.Empty, 0);
        }
    }
    public bool TaskQuiet(Guid token) => token != Guid.Empty && _status.QuietTask == token && WithObservation(View).PictureFresh;
    public void RenewObservation(bool allowed, WorkspaceAgent.PictureTask? task)
    {
        if (!Observing) return;
        var now = Environment.TickCount64;
        if (!allowed || _closing || now - _renewedObservation >= BackgroundPictureMonitor.LeaseMs ||
            !_send.Writer.TryWrite(new("observe", _observation, now, TaskToken: task?.Token ?? Guid.Empty,
                Seconds: task?.Seconds ?? 0))) Observe(false);
        else _monitorState = _monitorState with { Renewed = now };
    }
    public SurfaceView WithObservation(SurfaceView view)
    {
        var status = _status;
        bool fresh = Observing && status.DisplayLease == _lease && status.Observation == _observation && status.Sampled > 0 &&
            Environment.TickCount64 - _renewedObservation < BackgroundPictureMonitor.LeaseMs &&
            Environment.TickCount64 - status.Sampled is >= 0 and <= 8000 && status.Error == null;
        return view with { BackgroundPicture = Observing, Observation = _observation, PictureFresh = fresh, PictureQuiet = fresh && status.Quiet };
    }
    public void Expire()
    {
        if (_windows.Count == 0) return;
        var now = Environment.TickCount64;
        foreach (var (key, viewer) in _windows)
            if (now - viewer.Renewed >= 6000) _windows.Remove(key);
        if (_windows.Count > 0) return;
        _send.Writer.TryWrite(new("unmount", _lease));
        _lease = Guid.Empty;
    }
    private void Post(GraphicsControl command)
    {
        if (_pump.IsCompleted || !_send.Writer.TryWrite(command)) throw new InvalidOperationException("图形宿主暂不可用。");
    }
    public void Close()
    {
        Observe(false);
        _closing = true;
        _windows.Clear();
        _lease = Guid.Empty;
        _closed.Cancel();
    }
    public void Dispose()
    {
        Close();
        _pump.GetAwaiter().GetResult();
        _child.Dispose();
        _closed.Dispose();
    }
}
