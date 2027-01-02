using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    Task ISkydivePage.StartSkyAsync(string channelId, bool external) => SkyViewAsync(channelId, external, false);
    Task ISkydivePage.InspectSkyAsync(string channelId) => SkyViewAsync(channelId, false, true);

    private async Task SkyViewAsync(string channelId, bool external, bool inspect)
    {
        LocalSkyStopped?.Invoke();
        if (_skyRun != null) { Report("请先停止当前 Skydive 会话并等待回执。"); return; }
        if (_skyBasis is not { Settings.Enabled: true } basis || !SkyCurrent(basis))
        { Report("请接入后台并在设置中启用 Skydive。"); return; }
        if (GraphicsControl(channelId) is not { } graphics || graphics.Tile.LiveBinding == Guid.Empty ||
            graphics.Tile.Target.Channel != channelId || Current?.Active != null)
        { Report("请先打开此通道的单路直传画面，等待首帧并结束正在执行的任务。"); return; }
        if (external && (!basis.Settings.Control || !basis.Settings.External || Current?.Profile?.Policy?.Mcp != "write"))
        { Report("请启用外部申请并核对后台 MCP 写入授权。"); return; }
        var (tile, window, root, overlay) = graphics;
        var binding = tile.LiveBinding;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(external ? 2 : 5));
        var ct = stop.Token;
        using var console = new WorkspaceSkyConsole();
        var panel = new StackPanel { Spacing = 4, Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Bottom,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(240, 32, 32, 32)),
            RequestedTheme = ElementTheme.Dark };
        var bar = new Grid { ColumnSpacing = 8 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var status = new TextBlock { Text = "正在核对当前目标…", VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap };
        var end = new Button { Content = "立即停止" };
        void StopIfCurrent() { if (ReferenceEquals(_skyRun, stop)) stop.Cancel(); }
        end.Click += (_, _) => StopIfCurrent();
        Grid.SetColumn(end, 1);
        bar.Children.Add(status);
        bar.Children.Add(end);
        panel.Children.Add(bar);
        panel.Children.Add(console.Element);
        string result = "";
        bool Bound() => ReferenceEquals(_skyRun, stop) && tile.Epoch == basis.Epoch && tile.LiveBinding == binding && SkyCurrent(basis) &&
            !_detached && Current?.Active == null && (!external || Current?.Profile?.Policy?.Mcp == "write") &&
            (inspect || GraphicsControl(channelId) is { } owner && owner.Tile == tile && owner.Window == window && owner.Overlay == overlay);
        bool Valid() => !ct.IsCancellationRequested && Bound();
        void Status(string text)
        {
            if (!ReferenceEquals(_skyRun, stop)) return;
            result = text;
            status.Text = text;
        }
        void FocusChanged(object sender, WindowActivatedEventArgs args)
        {
            if (!ReferenceEquals(_skyRun, stop)) return;
            if (args.WindowActivationState == WindowActivationState.Deactivated) stop.Cancel();
        }
        void Closed(object sender, WindowEventArgs args) => StopIfCurrent();
        void Detached(object sender, RoutedEventArgs args) => StopIfCurrent();
        async Task<ContentDialogResult> ConfirmAsync(ContentDialog dialog)
        {
            if (!Valid()) throw new OperationCanceledException(ct);
            dialog.XamlRoot = root;
            if (string.IsNullOrEmpty(dialog.CloseButtonText)) dialog.CloseButtonText = "取消";
            dialog.DefaultButton = ContentDialogButton.Close;
            var queue = panel.DispatcherQueue;
            using var hide = ct.Register(() => queue.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
            var choice = await dialog.ShowAsync();
            if (!Valid()) throw new OperationCanceledException(ct);
            return choice;
        }
        _skyRun = stop;
        _skyExternal = external;
        try
        {
            window.Activated += FocusChanged;
            window.Closed += Closed;
            overlay.Unloaded += Detached;
            overlay.Children.Add(panel);
            Notify(nameof(ISkydivePage.SkyBusy));
            long hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64();
            if (inspect) await SkyInspectAsync(tile, hwnd, binding, stop, Valid, Status, ConfirmAsync);
            else
            {
                // Keep the original deadline, focus handlers and F8 owner across all segments.
                var sequence = new SkyLiveSequence();
                while (Valid())
                {
                    sequence.ResumeRequested = false;
                    await SkyLiveAsync(tile, hwnd, binding, basis, external, console, stop, Valid, Status, ConfirmAsync, sequence);
                    if (!sequence.ResumeRequested) break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.sky.viewer-cancel.62637019", handledRoute: true);
            result = "已取消本轮操作。";
        }
        catch (Exception error)
        {
            FailureLog.Write("sky.viewer", code: error.HResult, localOnly: true);
            result = error is CodexFailure ? error.Message : "操作未确认，请核对当前画面和后台状态。";
        }
        finally
        {
            stop.Cancel();
            _skyRun = null;
            _skyExternal = false;
            window.Activated -= FocusChanged;
            window.Closed -= Closed;
            overlay.Unloaded -= Detached;
            overlay.Children.Remove(panel);
            Notify(nameof(ISkydivePage.SkyBusy));
            if (!_detached && result.Length > 0) Report(result);
        }
    }
}
