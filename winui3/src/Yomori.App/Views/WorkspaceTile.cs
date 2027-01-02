using Yomori.Domain.Skydive;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed class WorkspaceTile
{
    internal Guid Epoch { get; }
    private readonly Guid _lease = Guid.NewGuid();
    private readonly bool _observer;
    private readonly HostClient _client;
    private readonly Func<bool>? _current;
    private Task<Reply> ExchangeAsync(Command request, Guid epoch, CancellationToken ct = default)
    {
        if (epoch != Epoch || _current?.Invoke() == false) throw new InvalidOperationException("后台连接已变化。");
        return _client.SendAsync(request, Epoch, ct);
    }
    internal bool Failed => _failed;
    internal bool Released { get; private set; } = true;
    internal bool RendererReleased { get; private set; } = true;
    internal Command ReleaseCheck => Intent("surface-released");
    internal long Frames => _capture?.PresentedFrames ?? _frames;
    internal bool HasPicture => !_closed && !_failed && _mounted && _panel.IsLoaded && _panel.Visibility == Visibility.Visible &&
        (_target.Mode == "direct_gpu" ? _verified : _capture?.PresentedFrames > 0);
    internal static string SurfaceLabel(SurfaceView surface) => surface.Error ?? (surface.State switch
    {
        "starting" => "正在启动", "ready" => "已准备，等待确认连接", "authorizing" => "正在核对凭据",
        "waiting-frame" => "等待 AVC444 直显首帧", "presenting" => "AVC444 GPU 已呈现",
        "connecting" => "正在连接", "connected" when surface.Mode == "direct_gpu" => "基础连接已建立",
        "connected" when surface.Mode == "embedded" => "已连接，等待查看",
        "connected" => surface.LoggedIn ? "已登录" : "已连接，等待登录确认",
        "closing" => "正在断开", "disconnected" => "已断开", _ => "连接状态待核实"
    });
    private readonly SurfaceView _target;
    private readonly TextBlock _status = new() { Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap };
    private readonly SwapChainPanel _panel = new();
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(1) };
    private MstscaxCaptureSession? _capture;
    private bool _busy, _mounted, _closed, _failed;
    private long _source;
    internal nint CaptureSource => (nint)_source;
    private readonly DispatcherTimer _present = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private RdpD3DRenderer? _renderer;
    private Guid _binding;
    private long _frames, _waiting;
    private RdpPreviewStallTap? _visualTap;
    private PreviewStallDetector _visual = new();
    private bool _awaitingPicture;
    private long _nextVisual;
    private ulong _publishedSequence;
    private PictureProgress? _picture;
    internal void MonitorPicture(bool enabled)
    {
        ResetPicture();
        _visualTap = enabled && !_closed && !_failed && !_observer && _target.Mode == "direct_gpu"
            ? new RdpPreviewStallTap(_target.Channel) : null;
    }
    private void ResetPicture()
    {
        _visualTap?.Invalidate(this);
        if (_nextVisual != 0) _visual = new();
        _awaitingPicture = false;
        _nextVisual = 0;
        _publishedSequence = 0;
        _picture = null;
    }
    private void ObservePicture(ulong published)
    {
        if (_visualTap is not { } tap) return;
        if (!CanInput || _panel.ActualWidth <= 0 || _panel.ActualHeight <= 0 || published == 0)
        {
            ResetPicture();
            return;
        }
        if (published < _publishedSequence) ResetPicture();
        _publishedSequence = published;
        var now = PreviewStallDetector.NowMs();
        if (now >= _nextVisual)
        {
            if (_awaitingPicture) { _visual.Interrupt(); _picture = null; }
            _awaitingPicture = true;
            tap.Bind(this, PreviewStallRoute.DirectGpu, 1);
            tap.Request(this, now);
            tap.IsFreshDirect(published);
            _nextVisual = now + PreviewStallDetector.IntervalMs;
        }
        if (_visual.IsStalled) _status.Text += " · 画面至少 60 秒基本未变，请核对任务";
        else if (!_visual.HasObservation) _status.Text += " · 等待有效画面样本";
    }
    private RdpPreviewStallTap? SamplePicture()
    {
        if (_visualTap is not { } tap || !_verified || _nextVisual == 0) return null;
        if (!CanInput || _panel.ActualWidth <= 0 || _panel.ActualHeight <= 0)
        {
            ResetPicture();
            return null;
        }
        tap.CollectGpu(this);
        var now = PreviewStallDetector.NowMs();
        if (tap.Take(this, now) is { } sample)
        {
            _awaitingPicture = false;
            _visual.Observe(sample);
            _picture = _visual.HasObservation ? new(_publishedSequence, Environment.TickCount64, _visual.ObservedMs, _visual.StableTiles) : null;
        }
        else if (_awaitingPicture && !tap.HasDemand)
        {
            _awaitingPicture = false;
            _picture = null;
            tap.Cancel(this);
            _visual.Interrupt();
        }
        return tap.IsFreshDirect(_publishedSequence) ? tap : null;
    }
    private readonly WorkspaceProgress _published = new(20000), _presented = new(20000);
    private void ObserveFrames(ulong? published, long? presented)
    {
        var active = _mounted && _panel.IsLoaded && _panel.Visibility == Visibility.Visible &&
            _panel.ActualWidth > 0 && _panel.ActualHeight > 0;
        var id = _target.Instance.ToString("N");
        _published.Sample("gpu-publish", id, active ? published : null);
        _presented.Sample("presentation", id, active && presented.HasValue ? (ulong)presented.Value : null);
        if (_published.Quiet) _status.Text += " · 20 秒未观察到新发布帧";
        else if (_presented.Quiet) _status.Text += " · 20 秒未观察到新呈现帧";
    }
    private bool _verified;
    internal Grid Body { get; } = new();
    internal SurfaceView Target => _target;
    internal SwapChainPanel Picture => _panel;
    internal bool CanInput => !_observer && HasPicture && _current?.Invoke() != false;
    internal Guid LiveBinding => CanInput && _target.Mode == "direct_gpu" ? _binding : Guid.Empty;
    internal Command LocalSkyViewer(long window, string version, long revision) =>
        Intent("sky-local") with { ViewerWindow = window, Version = version, Revision = revision,
            Scope = "list", Name = Guid.NewGuid().ToString("N") };
    internal async Task RevokeLiveAsync(long window, Guid review, Guid originalBinding)
    {
        // A remount must not suppress or redirect the stop for the original review.
        var command = Intent("sky-review") with { Enabled = false, ViewerWindow = window,
            Target = review.ToString("N"), Binding = originalBinding };
        var reply = await ExchangeAsync(command, Epoch);
        if (reply.Error != null) throw new InvalidOperationException("停止请求未获确认。");
    }
    internal async Task<SkyInspection> PrepareLiveAsync(long window, string version, bool offer, bool desktop, CancellationToken ct)
    {
        if (!CanInput || _target.Mode != "direct_gpu") throw new InvalidOperationException("请等待单路直传画面就绪。");
        var command = Intent("sky-live-prepare") with { Enabled = true, Name = offer ? "offer" : null, ViewerWindow = window,
            Scope = desktop ? "desktop" : null, Version = version };
        var reply = await ExchangeAsync(command, Epoch, ct);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + error.Action);
        if (!CanInput || command.Binding != _binding || reply.Sky is not { Review: Guid review } view || review == Guid.Empty ||
            view.ReaderPid != Environment.ProcessId)
            throw new InvalidOperationException("前台窗口已变化，请重新检查。");
        return view;
    }
    internal async Task<SkyInstruction?> InstructionAsync(long window, Guid ticket, Guid? op, CancellationToken ct,
        Guid? ack = null, bool? sent = null)
    {
        if (!CanInput) throw new OperationCanceledException();
        var command = Intent("sky-live-instruction") with { ViewerWindow = window, Target = ticket.ToString("N"),
            Child = op?.ToString("N"), Name = op == null ? "preview" : ack == null ? "take" : "ack",
            FromChannel = ack?.ToString("N"), Enabled = sent };
        var reply = await ExchangeAsync(command, Epoch, ct);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + error.Action);
        if (!CanInput || command.Binding != _binding) throw new OperationCanceledException();
        return reply.Instruction;
    }
    internal async Task<SkyLivePipe> OpenLiveAsync(long window, string version, SkyInspection view, SkyInstruction? instruction,
        WorkspaceLiveMode mode, CancellationToken ct)
    {
        if (!CanInput || view.Review is not Guid ticket || view.ReaderPid != Environment.ProcessId ||
            !WorkspaceLiveApproval.Allowed(mode, instruction))
            throw new InvalidOperationException("请重新核对本机实时会话。");
        var command = Intent("sky-live-open") with { Enabled = true, Name = WorkspaceLiveApproval.Confirmation(mode), ViewerWindow = window,
            Version = version, Target = ticket.ToString("N"), Child = instruction?.Operation.ToString("N") };
        var reply = await ExchangeAsync(command, Epoch, ct);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + error.Action);
        if (!CanInput || command.Binding != _binding || reply.LivePipe is not { } live || live.Channel != _target.Channel ||
            live.Width != view.Width || live.Height != view.Height || live.AdapterLuid != _renderer?.AdapterLuid)
            throw new InvalidOperationException("实时画面来源已变化，请重新确认。");
        return live;
    }
    internal Func<Guid, ControlLiveRequest, CancellationToken, Task<ControlLiveResult>> BindLiveControl(long window, string version, Guid review)
    {
        // Capture the original graphical binding once. A subsequent remount must
        // never redirect a valid request, including a queued request, to a new view.
        var basis = Intent("control.live") with { ViewerWindow = window, Version = version, Target = review.ToString("N") };
        bool Current() => basis.Binding != Guid.Empty && basis.Binding == LiveBinding;
        return async (operation, payload, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
            var reply = await ExchangeAsync(basis with { Operation = operation, LiveControl = payload }, Epoch, ct);
            if (!Current()) throw new OperationCanceledException();
            if (reply.Error != null || reply.LiveResult is not { } result || result.OperationId != operation)
                throw new InvalidDataException("键鼠请求回执缺失或不匹配。");
            return result;
        };
    }
    internal async Task<SkyInspection> InspectSkyAsync(long window)
    {
        if (!CanInput || _target.Mode != "direct_gpu") throw new InvalidOperationException("请等待直传画面就绪。");
        var binding = _binding;
        var reply = await ExchangeAsync(Intent("sky-inspect") with { Enabled = true, ViewerWindow = window }, Epoch);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + error.Action);
        if (!CanInput || binding != _binding || reply.Sky == null) throw new InvalidOperationException("目标已变化，请重新检查。");
        return reply.Sky;
    }
    internal async Task<string> SkyProgressAsync(long window, Guid code)
    {
        var command = Intent("sky-progress") with { ViewerWindow = window, Target = code.ToString("N") };
        var reply = await ExchangeAsync(command, Epoch);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message);
        return reply.ObjectId ?? throw new InvalidOperationException("核对状态未知。");
    }
    internal async Task ReviewSkyAsync(long window, Guid code, bool approved, bool preview = false, string? navigation = null, bool frames = false, int readerPid = 0)
    {
        // A lost frame must not suppress a stop request. The host still checks the
        // original viewer, instance, lease, binding, channel and review code.
        if ((approved && !CanInput) || _target.Mode != "direct_gpu") throw new InvalidOperationException("直传画面已变化。");
        var command = Intent("sky-review") with { Enabled = approved, Name = approved && readerPid > 0 ? $"confirm-video-{readerPid}" : approved && navigation != null ? ReviewedPointer.Confirmation(navigation) : approved && frames ? "confirm-five-previews" : approved && preview ? "confirm-window-preview" : null, ViewerWindow = window, Target = code.ToString("N") };
        var reply = await ExchangeAsync(command, Epoch);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message);
    }
    internal async Task<string> ClaimAsync(long window, bool relative)
    {
        if (!CanInput) throw new InvalidOperationException("请等待当前画面就绪。");
        var command = new Command("manual-input", Guid.NewGuid(), Enabled: true, Channel: _target.Channel,
            Instance: _target.Instance, Lease: _lease, Binding: _binding,
            Gesture: new(window, Environment.TickCount64, relative ? "claim-relative" : "claim", 0, 0));
        var reply = await ExchangeAsync(command, Epoch);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + " " + error.Action);
        return reply.ObjectId ?? throw new InvalidOperationException("未取得输入授权。");
    }
    internal async Task ReleaseControlAsync(string token)
    {
        try
        {
            var response = await ExchangeAsync(new("release-manual", Target: token, Instance: _target.Instance,
                Lease: _lease, Binding: _binding), Epoch);
            if (response.Error != null) throw new InvalidOperationException(response.Error.Message);
        }
        catch (Exception error) { FailureLog.Write("workspace.control-release", error, localOnly: true); if (_current != null) throw; }
    }
    internal async Task SendAsync(string token, Guid operation, ManualGesture gesture, int? sequence = null)
    {
        if (!CanInput) throw new InvalidOperationException("当前窗口还没有可操作的画面。");
        var command = new Command("manual-input", operation, Target: token, Enabled: true, Channel: _target.Channel,
            Instance: _target.Instance, Lease: _lease, Binding: _binding, Gesture: gesture, Index: sequence);
        var reply = await ExchangeAsync(command, Epoch);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + " " + error.Action);
    }
    private readonly Grid _viewport = new();
    private double _ratio = 16d / 9;
    private Task _renewing = Task.CompletedTask;
    private Task _releasing = Task.CompletedTask;
    internal WorkspaceTile(HostClient client, Guid epoch, SurfaceView target, bool multi, Func<bool>? current = null)
    {
        _client = client;
        _current = current;
        Epoch = epoch;
        _target = target;
        _observer = multi && target.Mode is "mstscax_capture" or "embedded";
        var texture = target.Mode is "mstscax_capture" or "embedded" or "direct_gpu";
        var body = Body;
        body.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black);
        _status.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        _status.MaxLines = 2;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.Text = target.Channel + " · 等待接入";
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_status);
        if (texture)
        {
            Grid.SetRow(_viewport, 1);
            _viewport.Children.Add(_panel);
            body.Children.Add(_viewport);
            _viewport.SizeChanged += (_, _) => Fit();
        }
        _present.Tick += (_, _) => PresentDirect();
        _heartbeat.Tick += (_, _) => Renew();
        body.Loaded += (_, _) => { if (!_closed && !_failed) { _heartbeat.Start(); Renew(); } };
    }
    private void Fit()
    {
        if (_closed || _viewport.ActualWidth <= 0 || _viewport.ActualHeight <= 0) return;
        var box = WorkspaceLayout.Fit(_viewport.ActualWidth, _viewport.ActualHeight, _ratio);
        _panel.HorizontalAlignment = HorizontalAlignment.Center;
        _panel.VerticalAlignment = VerticalAlignment.Center;
        _panel.Width = box.Width;
        _panel.Height = box.Height;
    }
    private void Renew()
    {
        if (!_busy && !_closed && !_failed) _renewing = RenewAsync();
    }
    internal async Task DetachAsync()
    {
        _closed = true;
        _heartbeat.Stop();
        DropCapture();
        await _renewing;
        await ReleaseAsync();
    }
    private Command Intent(string method) => new(method, Name: _observer && method == "surface-mount" ? "observer" : null, Channel: _target.Channel, Instance: _target.Instance, Lease: _lease,
        Binding: _binding, Picture: method == "surface-renew" ? _picture : null, Adapter: method == "surface-renew" ? _renderer?.AdapterLuid ?? 0 : 0);
    private void UpdateDirect(GpuView? gpu)
    {
        if (gpu == null)
        {
            if (_renderer != null) throw new InvalidOperationException("直传订阅已失效。");
            _status.Text = "正在等待 FreeRDP 基础连接和代理。";
            return;
        }
        if (gpu.Error != null) throw new InvalidOperationException(gpu.Error);
        if (_renderer == null)
        {
            if (!_panel.IsLoaded) return;
            if (gpu.Phase != "offer" || gpu.Binding == Guid.Empty || !DirectGpuPresentation.Enabled)
                throw new InvalidOperationException("无法创建直传订阅，请核对显示设置。");
            _ratio = (double)gpu.Width / gpu.Height;
            Fit();
            _binding = gpu.Binding;
            _renderer = new RdpD3DRenderer(_target.Channel);
            if (!_renderer.Initialize(_panel, gpu.Width, gpu.Height, directOnly: true) || _renderer.AdapterLuid == 0)
                throw new InvalidOperationException(_renderer.LastError ?? "无法初始化直传显卡。");
            if (!_renderer.TryCreateDirectPresentation(gpu.Texture, gpu.Sid, out var reason))
                throw new InvalidOperationException(reason ?? "无法创建直呈缓冲。");
        }
        if (_binding != gpu.Binding) throw new InvalidOperationException("直传资源代次已改变。");
        if (gpu.Phase != "stream" || gpu.Sequence == 0)
        {
            _present.Stop();
            ResetPicture();
            _verified = false;
            _panel.Opacity = 0;
            _waiting = 0;
            _status.Text = gpu.Phase == "waiting-desktop" ? "目标桌面暂不可采集，等待恢复。" : "正在核实共享纹理、显卡和首帧。";
            return;
        }
        if (!_present.IsEnabled) { _waiting = Environment.TickCount64; _present.Start(); }
        _status.Text = _verified ? $"显存直传 · 发布序号 {gpu.Sequence} · 本窗口已呈现 {_frames} 帧" : "正在验证直传首帧内容。";
    }
    private void PresentDirect()
    {
        if (_closed || _failed || _renderer == null) return;
        try
        {
            var sample = SamplePicture();
            if (_renderer.TryPresentDirect(_verified ? null : DirectGpuBridge.IsUsableFirstFrame, out var error, sample))
            {
                _visualTap?.NoteDirectPresent();
                _frames++;
                if (!_verified) { _verified = true; _panel.Opacity = 1; }
                return;
            }
            if (error != null || (!_verified && Environment.TickCount64 - _waiting > 20000))
                throw new InvalidOperationException(error ?? "无法验证直传首帧内容。");
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.present-direct", error, localOnly: true);
            _failed = true;
            _heartbeat.Stop();
            DropCapture();
            _status.Text = error.Message + " 请核对目标桌面后重新接回画面。";
            _ = ReleaseAsync();
        }
    }
    private void DropCapture()
    {
        _present.Stop();
        MonitorPicture(false);
        _capture?.Dispose();
        _capture = null;
        _panel.Visibility = Visibility.Collapsed;
    }
    private Task ReleaseAsync() => _mounted ? _releasing = UnmountAsync() : _releasing;
    private async Task UnmountAsync()
    {
        if (!_mounted) return;
        _mounted = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await ExchangeAsync(Intent("surface-unmount"), Epoch, timeout.Token);
            if (response.Error != null || response.Surface is not { } detached || detached.Instance != _target.Instance ||
                detached.Pid != _target.Pid || detached.Channel != _target.Channel || detached.Mode != _target.Mode)
                throw new InvalidOperationException("解绑目标已变化。");
            if (response.Gpu != null && _binding != Guid.Empty && response.Gpu.Binding != _binding)
                throw new InvalidOperationException("纹理绑定已变化。");
            if (response.Gpu is { } retiring && _binding == Guid.Empty) _binding = retiring.Binding;
            if (_target.Mode == "direct_gpu" && _binding != Guid.Empty)
            {
                do
                {
                    await Task.Delay(120, timeout.Token);
                    response = await ExchangeAsync(Intent("surface-released"), Epoch, timeout.Token);
                } while (response.ObjectId == "retiring");
                if (response.Error != null || response.ObjectId != "released") throw new InvalidOperationException("未确认显存发布器释放。");
            }
            Released = true;
        }
        catch (Exception error) { FailureLog.Write("workspace.release-display", error, localOnly: true); }
        finally
        {
            _renderer?.Dispose();
            if (_renderer is { ReleaseSucceeded: false })
            {
                RendererReleased = Released = false;
                FailureLog.Write("workspace.renderer-release", correlation: _binding.ToString("N"), localOnly: true);
            }
            _renderer = null;
        }
    }
    private async Task RenewAsync()
    {
        if (_busy || _closed || _failed) return;
        _busy = true;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Released = false;
            var response = await ExchangeAsync(Intent(_mounted ? "surface-renew" : "surface-mount"), Epoch, deadline.Token);
            if (!_mounted && response.Error is { MayHaveApplied: false }) Released = true;
            if (response.Error != null || response.Position.Epoch != Epoch || _current?.Invoke() == false ||
                response.Surface is not { Mounted: true } view || view.Pid != _target.Pid || view.Instance != _target.Instance ||
                view.Channel != _target.Channel || view.Mode != _target.Mode)
                throw new InvalidOperationException(response.Error?.Message ?? "图形进程已改变。");
            _mounted = true;
            if (_closed || _failed) { await ReleaseAsync(); return; }
            var label = view.Channel + " · " + SurfaceLabel(view);
            if (view.Error != null || view.State == "closing") throw new InvalidOperationException(label);
            if (_target.Mode == "direct_gpu")
            {
                UpdateDirect(response.Gpu);
                _status.Text = view.Channel + " · " + _status.Text;
                if (response.Gpu is { Phase: "stream" } stream)
                {
                    ObserveFrames(stream.Sequence, _frames);
                    ObservePicture(stream.Sequence);
                }
                else { ResetPicture(); ObserveFrames(null, null); }
                return;
            }
            if (_target.Mode == "mstscax")
            {
                _status.Text = label + "。请在原生远程桌面窗口中操作，离开画面页时隐藏并保留连接。";
                return;
            }
            if (view.Capture is not long handle || handle == 0)
            {
                if (_capture != null) throw new InvalidOperationException("图形宿主已停止呈现。");
                _status.Text = label + " · 等待图形宿主";
                return;
            }
            var source = new IntPtr(handle);
            if (!NativeMethods.IsWindow(source) || NativeMethods.GetWindowThreadProcessId(source, out var pid) == 0 ||
                pid != view.Pid || (_source != 0 && _source != handle)) throw new InvalidOperationException("捕获窗口已失效。");
            if (_capture == null && _panel.IsLoaded)
            {
                _source = handle;
                var dispatcher = Body.DispatcherQueue;
                _capture = new MstscaxCaptureSession(view.Channel, source, dispatcher, null);
                _capture.FrameSizeChanged += (width, height) => dispatcher.TryEnqueue(() =>
                {
                    if (!_closed && !_failed && width > 0 && height > 0) { _ratio = (double)width / height; Fit(); }
                });
                _capture.Faulted += reason => dispatcher.TryEnqueue(() =>
                {
                    if (!_closed && !_failed) { _failed = true; _heartbeat.Stop(); DropCapture(); _status.Text = reason; _ = ReleaseAsync(); }
                });
                if (!_capture.Bind(_panel)) throw new InvalidOperationException(_capture.LastError);
            }
            _status.Text = label + (_capture?.PresentedFrames > 0 ? $" · 已呈现 {_capture.PresentedFrames} 帧" : " · 等待首帧");
            ObserveFrames(null, _capture?.PresentedFrames);
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.display", error, localOnly: true);
            _failed = true;
            _heartbeat.Stop();
            if (!_closed)
            {
                DropCapture();
                _status.Text = error.Message + " 请关闭此窗口，核实原连接后重新接回画面。";
            }
            await ReleaseAsync();
        }
        finally { _busy = false; }
    }
}
