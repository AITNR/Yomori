using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Yomori.Models;
using Yomori.ViewModels;
using FailureLog = global::Yomori.Services.FailureLog;

namespace Yomori.Views;

public sealed partial class RdpSurfaceCell
{
    private SurfaceToolbarLayout? _toolbarLayout;
    private MenuFlyout? _toolbarMenu;
    private MenuFlyoutItem? _fullScreenMenuItem;
    private string? _titleTip;
    private int _menuVersion;
    internal event EventHandler<string>? CodexRequested;

    // 单通道页也使用此控件，但不启用多画面排布。
    internal void EnableResponsiveToolbar()
    {
        if (_toolbarMenu is not null) return;
        _toolbarMenu = new MenuFlyout();
        _toolbarMenu.Opening += OnToolbarMenuOpening;
        _toolbarMenu.Closed += (_, _) => _fullScreenMenuItem = null;
        MoreButton.Flyout = _toolbarMenu;
        TopBar.SizeChanged += (_, _) => ApplyToolbarLayout();
        Loaded += (_, _) => ApplyToolbarLayout();
        Unloaded += (_, _) => CloseToolbarMenu();
        ApplyToolbarLayout();
    }

    private void ApplyToolbarLayout()
    {
        if (_toolbarMenu is null)
        {
            PromoteButton.Visibility = IsPromoteTarget ? Visibility.Visible : Visibility.Collapsed;
            FullScreenButton.Visibility = ShowFullScreenButton ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var width = TopBar.ActualWidth;
        if (width <= 0)
        {
            CloseToolbarMenu();
            return;
        }
        var layout = SurfaceToolbarLayout.Measure(width, IsPromoteTarget, ShowFullScreenButton);
        if (_toolbarLayout == layout) return;
        CloseToolbarMenu();
        _toolbarLayout = layout;

        // 标题可缩。间距跟随实际显示的子项，避免折叠后的 Auto 列仍占空间。
        TopBar.Padding = new Thickness(layout.Padding, 6, layout.Padding, 5);
        TitleArea.ColumnSpacing = 0;
        SwapGripHost.Margin = new Thickness(0, 0, layout.TitleGap, 0);
        PromoteButton.Margin = StateText.Margin = new Thickness(layout.TitleGap, 0, 0, 0);
        StateText.MaxWidth = 76;
        StateText.Visibility = layout.Wide ? Visibility.Visible : Visibility.Collapsed;
        PromoteButton.MinWidth = 0;
        PromoteButton.MinHeight = 0;
        PromoteButton.Width = layout.Wide ? 76 : 28;
        PromoteButton.Padding = new Thickness(0);
        PromoteLabel.Visibility = layout.Wide ? Visibility.Visible : Visibility.Collapsed;

        ActionStrip.Spacing = layout.Spacing;
        foreach (var child in ActionStrip.Children)
        {
            if (child is not Button button) continue;
            button.MinWidth = 0;
            button.Width = layout.ButtonWidth;
        }
        // 三个核心按钮始终在原位，是否可用仍由各后端的 Chrome 刷新决定。
        PromoteButton.Visibility = Inline(layout.Promote);
        PopOutButton.Visibility = Inline(layout.PopOut);
        FullScreenButton.Visibility = Inline(layout.FullScreen);
        DisconnectButton.Visibility = Inline(layout.Disconnect);
        MoreButton.Visibility = Visibility.Visible;

        static Visibility Inline(SurfaceActionPlacement placement) =>
            placement == SurfaceActionPlacement.Inline ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void CloseToolbarMenu()
    {
        // Hide 的关闭动画结束前，旧菜单项也不能再作用于新槽位。
        _menuVersion++;
        if (_toolbarMenu is { IsOpen: true } menu) menu.Hide();
    }

    private string FullScreenMenuText => FullScreenIconExit.Visibility == Visibility.Visible ? "退出全屏" : "全屏";

    private void OnToolbarMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout menu || _toolbarLayout is not { } layout) return;
        menu.Items.Clear();
        var channel = _channelId;
        var version = ++_menuVersion;
        // An open menu can outlive the connection even when the slot and channel stay unchanged.
        var display = _key ?? VM.Identity(channel);
        Add(layout.Promote, "设为主画面", PromoteButton, OnPromoteButtonClicked);
        Add(layout.PopOut, "弹出为独立窗口", PopOutButton, OnPopOutClicked);
        var key = _key;
        var access = VM.CaptureSkydiveAccess();
        if (key.HasValue && VM.Surface(channel) is { } view)
        {
            var locked = App.RemoteChannel.Channel(channel)?.InputLocked == true;
            ActionItem(locked ? "解除通道输入锁" : "锁定通道输入", async () =>
            {
                if (App.RemoteChannel.Channel(channel)?.InputLocked == locked) await VM.SetInputLockAsync(channel, !locked);
            });
            if (view.Mode == "embedded")
                ActionItem(view.BackgroundPicture ? "关闭后台静止提醒" : "开启后台静止提醒", () => VM.ToggleObservationAsync(key.Value));
            if (access() && !_multi && view.Mode == "direct_gpu")
            {
                var sky = (ISkydivePage)App.PageModels;
                if (sky.SkyBusy) ActionItem("停止实时观察", () => { sky.StopSky(); return Task.CompletedTask; });
                else
                {
                    ActionItem("实时观察", () => sky.StartSkyAsync(channel));
                    ActionItem("等待本机确认委派", () => sky.StartSkyAsync(channel, true));
                    ActionItem("核对目标和预览", () => sky.InspectSkyAsync(channel));
                }
            }
        }
        void ActionItem(string caption, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = caption };
            item.Click += async (_, _) =>
            {
                if (!IsLoaded || version != _menuVersion || _channelId != channel || key != VM.Identity(channel)) return;
                DisplayView.Revoke();
                try
                {
                    await DisplayView.Releasing;
                    if (IsLoaded && version == _menuVersion && key == VM.Identity(channel)) await action();
                }
                catch (Exception ex)
                {
                    FailureLog.Write("graphics.menu", ex, localOnly: true);
                    App.Capture.ReportDisplay("画面操作未确认，请检查后台状态。");
                }
            };
            menu.Items.Add(item);
        }
        if (access() && CodexRequested != null)
            Add(SurfaceActionPlacement.More, "在 Skydive 中打开", MoreButton,
                (_, _) => { if (access()) CodexRequested?.Invoke(this, channel); });
        _fullScreenMenuItem = Add(layout.FullScreen, FullScreenMenuText, FullScreenButton, OnFullScreenClicked);
        Add(layout.Disconnect, "断开连接", DisconnectButton, OnDisconnectClicked);

        MenuFlyoutItem? Add(SurfaceActionPlacement placement, string text, Button source, RoutedEventHandler click)
        {
            if (placement != SurfaceActionPlacement.More) return null;
            var item = new MenuFlyoutItem { Text = text };
            item.SetBinding(Control.IsEnabledProperty, new Binding
            {
                Source = source, Path = new PropertyPath(nameof(Button.IsEnabled)), Mode = BindingMode.OneWay,
            });
            item.Click += (_, args) =>
            {
                if (version != _menuVersion || channel.Length == 0 || channel != _channelId ||
                    !IsLoaded || Visibility != Visibility.Visible || !source.IsEnabled) return;
                if ((source == PopOutButton || source == FullScreenButton) &&
                    (display == null || display != VM.Identity(channel))) return;
                click(source, args);
            };
            menu.Items.Add(item);
            return item;
        }
    }
}
