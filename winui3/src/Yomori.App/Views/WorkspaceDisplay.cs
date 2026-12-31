using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceDisplay : Window
{
    internal Guid Epoch { get; }
    private readonly Guid _lease = Guid.NewGuid();
    private readonly HostClient _client;
    private readonly SurfaceView _target;
    private readonly TextBlock _status = new() { Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap };
    private readonly SwapChainPanel _panel = new();
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(1) };
    private MstscaxCaptureSession? _capture;
    private bool _busy, _mounted, _closed, _failed;
    private long _source;
    private readonly DispatcherTimer _present = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private RdpD3DRenderer? _renderer;
    private Guid _binding;
    private long _frames, _waiting;
    private bool _verified;
    internal WorkspaceDisplay(HostClient client, Guid epoch, SurfaceView target)
    {
        _client = client;
        Epoch = epoch;
        _target = target;
        var texture = target.Mode is "mstscax_capture" or "embedded" or "direct_gpu";
        Title = "Yomori · " + target.Channel + (texture ? " · 只读纹理画面" : " · 原生窗口管理");
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_status);
        if (texture) { Grid.SetRow(_panel, 1); body.Children.Add(_panel); }
        Content = body;
        AppWindow.Resize(texture ? new Windows.Graphics.SizeInt32(960, 610) : new Windows.Graphics.SizeInt32(480, 160));
        _present.Tick += (_, _) => PresentDirect();
        _heartbeat.Tick += async (_, _) => await RenewAsync();
        body.Loaded += async (_, _) => { _heartbeat.Start(); await RenewAsync(); };
        Closed += async (_, _) =>
        {
            _closed = true;
            _heartbeat.Stop();
            DropCapture();
            await ReleaseAsync();
        };
    }
    private Command Intent(string method) => new(method, Channel: _target.Channel, Instance: _target.Instance, Lease: _lease,
        Binding: _binding, Adapter: method == "surface-renew" ? _renderer?.AdapterLuid ?? 0 : 0);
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
            if (_renderer.TryPresentDirect(_verified ? null : DirectGpuBridge.IsUsableFirstFrame, out var error))
            {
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
        _capture?.Dispose();
        _capture = null;
        _panel.Visibility = Visibility.Collapsed;
    }
    private async Task ReleaseAsync()
    {
        if (!_mounted) return;
        _mounted = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await _client.SendAsync(Intent("surface-unmount"), Epoch, timeout.Token);
            if (response.Error != null) throw new InvalidOperationException(response.Error.Message);
            if (response.Gpu != null && _binding != Guid.Empty)
            {
                do
                {
                    await Task.Delay(120, timeout.Token);
                    response = await _client.SendAsync(Intent("surface-released"), Epoch, timeout.Token);
                } while (response.ObjectId == "retiring");
                if (response.ObjectId != "released") throw new InvalidOperationException("未确认显存发布器释放。");
            }
        }
        catch (Exception error) { FailureLog.Write("workspace.release-display", error, localOnly: true); }
        finally
        {
            _renderer?.Dispose();
            if (_renderer is { ReleaseSucceeded: false }) FailureLog.Write("workspace.renderer-release", correlation: _binding.ToString("N"), localOnly: true);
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
            var response = await _client.SendAsync(Intent(_mounted ? "surface-renew" : "surface-mount"), Epoch, deadline.Token);
            if (response.Error != null || response.Surface is not { } view || view.Pid != _target.Pid || view.Instance != _target.Instance)
                throw new InvalidOperationException(response.Error?.Message ?? "图形进程已改变。");
            _mounted = true;
            if (_closed || _failed) { await ReleaseAsync(); return; }
            var label = WorkspaceWindow.SurfaceLabel(view);
            if (view.Error != null || view.State == "closing") throw new InvalidOperationException(label);
            if (_target.Mode == "direct_gpu") { UpdateDirect(response.Gpu); return; }
            if (_target.Mode == "mstscax")
            {
                _status.Text = label + "。请在原生远程桌面窗口中操作。关闭此管理窗口可隐藏画面并保留连接。";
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
                _capture = new MstscaxCaptureSession(view.Channel, source, DispatcherQueue, null);
                _capture.Faulted += reason => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closed && !_failed) { _failed = true; _heartbeat.Stop(); DropCapture(); _status.Text = reason; _ = ReleaseAsync(); }
                });
                if (!_capture.Bind(_panel)) throw new InvalidOperationException(_capture.LastError);
            }
            _status.Text = label + (_capture?.PresentedFrames > 0 ? $" · 已呈现 {_capture.PresentedFrames} 帧" : " · 等待首帧");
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
