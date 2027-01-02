using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori;

// This window owns only the DWM thumbnail. Closing it leaves the system client running.
internal sealed partial class MstscPreviewWindow : Window
{
    private readonly MstscClientIdentity _identity;
    private readonly Func<bool> _isCurrent;
    private readonly MstscWindowPreview _thumbnail = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TextBlock _placeholder = new() { Text = "等待原系统窗口。请确认客户端未最小化并已完成登录。",
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private bool _closed;
    internal string Channel { get; }

    internal MstscPreviewWindow(string channel, MstscClientIdentity identity, Func<bool> isCurrent)
    {
        Channel = channel;
        _identity = identity;
        _isCurrent = isCurrent;
        Title = "Yomori · 系统远程桌面只读预览";
        var panel = new Grid { Children = { _placeholder } };
        Content = panel;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 580));
        panel.SizeChanged += (_, _) => Refresh();
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => { _closed = true; _timer.Stop(); _thumbnail.Dispose(); };
        _timer.Start();
    }

    internal bool Reconcile()
    {
        if (_closed) return false;
        if (_isCurrent()) return true;
        Close();
        return false;
    }

    private void Refresh()
    {
        if (!Reconcile() || Content.XamlRoot is not { } root) return;
        var source = MstscWindowPreview.FindWindow(_identity, Channel);
        var destination = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = root.RasterizationScale;
        var shown = _thumbnail.Update(destination, source, 0, 0, root.Size.Width * scale, root.Size.Height * scale);
        _placeholder.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
    }
}
