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
    internal WorkspaceDisplay(HostClient client, Guid epoch, SurfaceView target)
    {
        _client = client;
        Epoch = epoch;
        _target = target;
        var texture = target.Mode is "mstscax_capture" or "embedded";
        Title = "Yomori · " + target.Channel + (texture ? " · 只读纹理画面" : " · 原生窗口管理");
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_status);
        if (texture) { Grid.SetRow(_panel, 1); body.Children.Add(_panel); }
        Content = body;
        AppWindow.Resize(texture ? new Windows.Graphics.SizeInt32(960, 610) : new Windows.Graphics.SizeInt32(480, 160));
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
    private Command Intent(string method) => new(method, Channel: _target.Channel, Instance: _target.Instance, Lease: _lease);
    private void DropCapture()
    {
        _capture?.Dispose();
        _capture = null;
        _panel.Visibility = Visibility.Collapsed;
    }
    private async Task ReleaseAsync()
    {
        if (!_mounted) return;
        _mounted = false;
        try { await _client.SendAsync(Intent("surface-unmount"), Epoch); }
        catch (Exception error) { FailureLog.Write("workspace.release-display", error, localOnly: true); }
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
            if (_closed) { await ReleaseAsync(); return; }
            var label = WorkspaceWindow.SurfaceLabel(view);
            if (view.Error != null || view.State == "closing") throw new InvalidOperationException(label);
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
