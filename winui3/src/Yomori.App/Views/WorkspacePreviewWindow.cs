using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspacePreviewWindow : Window
{
    private readonly MstscClientIdentity _identity;
    private readonly MstscWindowPreview _thumbnail = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TextBlock _placeholder = new() { Text = "等待原系统窗口。请确认客户端未最小化并已完成登录。",
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private bool _closed;
    internal WorkspacePreviewWindow(MstscClientIdentity identity)
    {
        _identity = identity;
        Title = $"Yomori · 系统远程桌面只读预览 · PID {identity.Pid}";
        var panel = new Grid { Children = { _placeholder } };
        Content = panel;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 580));
        panel.SizeChanged += (_, _) => Refresh();
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => { _closed = true; _timer.Stop(); _thumbnail.Dispose(); };
        _timer.Start();
    }
    internal bool Matches(DesktopView? current) => current?.Pid == _identity.Pid && current.Created == _identity.StartTime;
    private void Refresh()
    {
        if (_closed || Content.XamlRoot == null) return;
        var source = MstscWindowPreview.FindWindow(_identity, "workspace");
        var destination = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var size = Content.XamlRoot.Size;
        var scale = Content.XamlRoot.RasterizationScale;
        var shown = _thumbnail.Update(destination, source, 0, 0, size.Width * scale, size.Height * scale);
        _placeholder.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
    }
}
