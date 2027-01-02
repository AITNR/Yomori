using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Lan;
using Yomori.Services;

namespace Yomori.Views;

internal sealed partial class LanSettings
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private sealed record LanDisplay(WorkspaceTile Tile, RdpChannelWindow Window, Grid Overlay);

    // GraphicsControl checks current ownership, visibility state, non-observer mode and
    // the live binding. Only the original single-channel popup may host a consent card.
    private LanDisplay? LocalDisplay(string channel, Guid epoch, Guid instance)
    {
        if (_models.GraphicsControl(channel) is not { } display || display.Window is not RdpChannelWindow window ||
            !window.AppWindow.IsVisible || !display.Overlay.IsLoaded || display.Overlay.XamlRoot != display.Root ||
            display.Tile.Epoch != epoch || display.Tile.Target.Channel != channel || display.Tile.Target.Instance != instance ||
            display.Tile.Target.Mode != "direct_gpu" || display.Tile.LiveBinding == Guid.Empty) return null;
        return new(display.Tile, window, display.Overlay);
    }

    private readonly StackPanel _inputSettings = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch _inputSwitch = new() { Header = "本次允许已配对设备申请远程输入" };
    private readonly TextBlock _inputStatus = Text(13);
    private readonly Button _verifyInput = new() { Content = "核实原目标已释放…", Visibility = Visibility.Collapsed };
    private LanInputReview? _unverifiedReview;
    private bool _inputRendering, _inputChanging;
    private long _inputRevision;
    private InputPanel? _inputPanel;

    private sealed class InputPanel(LanDisplay display, LanInputReview review)
    {
        internal readonly LanDisplay Display = display;
        internal readonly LanInputReview Review = review;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TextBlock Status = Text(14);
        internal readonly Button Cancel = new() { Content = "取消" };
        internal readonly Button Approve = new() { Content = "仅允许本次输入" };
        internal readonly Border Card = new()
        {
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16), Margin = new Thickness(12), MaxWidth = 410,
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SolidBackgroundFillColorBaseBrush"]
        };
    }

    private void AddLanInputSettings(StackPanel panel)
    {
        panel.Children.Add(_inputSettings);
        _inputSettings.Children.Add(_inputSwitch);
        _inputSettings.Children.Add(Text(13, "需先开放观察申请。每次都要在本机单路直传画面里单独确认。一次仅允许一个操作，申请起最长 60 秒。关闭输入不影响观察和任务权限，关闭观察会同时关闭输入。"));
        _inputSettings.Children.Add(_inputStatus);
        _inputSettings.Children.Add(_verifyInput);
        _verifyInput.Click += async (_, _) =>
        {
            if (_unverifiedReview is not { } review || _lan is not { } desktop || !ObservationConnected(desktop)) return;
            _verifyInput.IsEnabled = false;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = _panel.XamlRoot, Title = "已在本机检查原窗口的键鼠状态？",
                    Content = $"{ObservationDevice(review.DeviceName, review.DeviceId)} · 通道 {review.Channel}\n" +
                        $"窗口　{review.WindowTitle}\n操作　{review.Gesture}\n请确认按键和鼠标按钮均已松开。系统将复核原目标，不会再次发送松开动作。",
                    PrimaryButtonText = "已检查，开始核验", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                };
                if (await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && _unverifiedReview == review && ObservationConnected(desktop))
                    await ChangeLanInputAsync(desktop, () => desktop.VerifyInputReleaseAsync(review, _closed.Token));
            }
            catch (Exception)
            {
                if (!_closed.IsCancellationRequested && desktop == _lan && _unverifiedReview == review)
                    FailureLog.Write("settings.lan-verify-release", localOnly: true, coalesce: true);
                _inputStatus.Text = "未能完成核验，后续输入仍冻结。";
            }
            finally { _verifyInput.IsEnabled = true; }
        };
        _inputSwitch.Toggled += async (_, _) =>
        {
            if (_inputRendering || _lan is not { InputAvailable: true } desktop) return;
            bool enabled = _inputSwitch.IsOn;
            if (!enabled) DismissInputPanel();
            await ChangeLanInputAsync(desktop, () => desktop.SetInputEnabledAsync(enabled, _closed.Token));
        };
    }

    private void SetInputSwitch(bool enabled, bool editable)
    {
        _inputRendering = true;
        try { _inputSwitch.IsOn = enabled; _inputSwitch.IsEnabled = editable && _observationRequestsEnabled; }
        finally { _inputRendering = false; }
    }

    private void ResetLanInput(bool available)
    {
        _inputRevision++;
        _inputChanging = false;
        _unverifiedReview = null;
        _verifyInput.Visibility = Visibility.Collapsed;
        DismissInputPanel();
        _inputSettings.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        SetInputSwitch(false, available);
        _inputStatus.Text = "";
    }

    private async Task PollLanInputAsync(LanDesktop desktop)
    {
        if (_inputChanging) return;
        var revision = _inputRevision;
        var state = await desktop.ReadInputAsync(_closed.Token);
        if (revision == _inputRevision && ObservationConnected(desktop)) RenderLanInput(desktop, state);
    }

    // A stop supersedes a pending snapshot read, a queued approval, or a stale poll.
    private async Task ChangeLanInputAsync(LanDesktop desktop, Func<Task<LanInputStatus>> change)
    {
        if (desktop != _lan || _closed.IsCancellationRequested) return;
        var revision = ++_inputRevision;
        _inputChanging = true;
        _inputSwitch.IsEnabled = false;
        try
        {
            LanInputStatus state;
            try { state = await change(); }
            catch (InvalidOperationException) when (revision == _inputRevision && ObservationConnected(desktop))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.settings-lan.input-recheck.770096b2", handledRoute: true);
                state = await desktop.ReadInputAsync(_closed.Token);
            }
            if (revision == _inputRevision && ObservationConnected(desktop)) RenderLanInput(desktop, state);
        }
        catch (Exception)
        {
            if (desktop == _lan && revision == _inputRevision)
            {
                await StopLanAsync("无法确认远程输入已停止，已关闭局域网访问。请在本机核对原窗口的键鼠状态。");
                if (!_closed.IsCancellationRequested && _lan == null)
                    FailureLog.Write("settings.lan-input-change", localOnly: true, coalesce: true);
            }
        }
        finally { if (revision == _inputRevision) _inputChanging = false; }
    }

    private LanDisplay? InputDisplay(LanInputReview review, Snapshot? view)
    {
        if (review.Workspace != _id || review.ExpiresAt <= DateTimeOffset.UtcNow ||
            view == null || !CurrentLanMedia(view).Input || !_observationRequestsEnabled ||
            view.Position.Epoch != review.Epoch || view.Profile?.Version != review.ConfigVersion ||
            view.Profile?.Channels.Any(c => c.Id == review.Channel && c.Enabled && !c.InputLocked) != true ||
            view.Surfaces?.Any(s => s.Channel == review.Channel && s.Instance == review.Instance && s.Mode == "direct_gpu" &&
                s.Mounted && s.Viewers == 1 && s.State == "connected" && s.Error == null) != true ||
            LocalDisplay(review.Channel, review.Epoch, review.Instance) is not { } display ||
            display.Tile.LiveBinding != review.Binding ||
            GetForegroundWindow() != WinRT.Interop.WindowNative.GetWindowHandle(display.Window)) return null;
        return display;
    }

    private void RenderLanInput(LanDesktop desktop, LanInputStatus state)
    {
        var phase = state.Phase;
        SetInputSwitch(state.Enabled, phase is not (LanInputPhase.Stopping or LanInputPhase.ReleaseUnknown or LanInputPhase.VerifyingRelease));
        _unverifiedReview = phase == LanInputPhase.ReleaseUnknown && state.CanVerify ? state.Review : null;
        _verifyInput.Visibility = _unverifiedReview == null ? Visibility.Collapsed : Visibility.Visible;
        _inputStatus.Text = phase switch
        {
            LanInputPhase.Pending => "设备正在申请输入，请在原画面核对目标和操作。",
            LanInputPhase.Approved => "已批准一次输入。可在原画面立即停止，切出画面也会停止。",
            LanInputPhase.Stopping => "正在停止输入，等待原目标确认键鼠已释放。",
            LanInputPhase.ReleaseUnknown => "无法确认键鼠已释放，已冻结后续输入。请在本机核对原目标键鼠状态。",
            LanInputPhase.VerifyingRelease => "正在核验原目标，收到核验结果前保持冻结。",
            _ => state.Enabled ? "等待设备申请。观察权限不能用于输入。" : "远程输入已关闭。"
        };
        bool pending = phase == LanInputPhase.Pending;
        if (_inputPanel?.Review != state.Review || !pending && phase != LanInputPhase.Approved) DismissInputPanel();
        if ((!pending && phase != LanInputPhase.Approved) || state.Review is not { } review) return;
        if (!state.Enabled || InputDisplay(review, _view) is not { } display ||
            (!pending && _inputPanel == null) || _inputPanel != null && _inputPanel.Display != display)
        {
            DismissInputPanel();
            _ = ChangeLanInputAsync(desktop, () => desktop.StopInputAsync(review, _closed.Token));
            return;
        }
        var prompt = _inputPanel ?? ShowInputPanel(desktop, display, review);
        prompt.Approve.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        prompt.Cancel.Content = pending ? "取消" : "立即停止输入";
        int seconds = Math.Max(0, (int)Math.Ceiling((review.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        prompt.Status.Text = pending ? $"还剩 {seconds} 秒，超时、失焦或关闭画面将取消。" :
            $"输入已批准，最多还剩 {seconds} 秒。失焦或关闭画面将停止。";
    }

    private InputPanel ShowInputPanel(LanDesktop desktop, LanDisplay display, LanInputReview review)
    {
        var prompt = new InputPanel(display, review);
        _inputPanel = prompt;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(Text(18, "网页设备申请一次输入"));
        content.Children.Add(Text(14, $"{ObservationDevice(review.DeviceName, review.DeviceId)}\n通道　{review.Channel}"));
        content.Children.Add(Text(14, $"请核对当前画面中的窗口\n{review.WindowTitle}"));
        content.Children.Add(Text(16, review.Gesture));
        content.Children.Add(Text(13, $"仅本次操作，至 {review.ExpiresAt.ToLocalTime():HH:mm:ss}。按住最长 6 秒。可能触发提交或快捷键。"));
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(new ScrollViewer { Content = content });
        Grid.SetRow(prompt.Status, 1);
        body.Children.Add(prompt.Status);
        var actions = Row(prompt.Cancel, prompt.Approve);
        Grid.SetRow(actions, 2);
        body.Children.Add(actions);
        prompt.Card.Child = body;
        prompt.Cancel.Click += (_, _) => StopPanel();
        prompt.Approve.Click += async (_, _) => await ApproveInputAsync(desktop, prompt);
        prompt.Card.Loaded += (_, _) => prompt.Cancel.Focus(FocusState.Programmatic);
        prompt.Card.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            e.Handled = true;
            StopPanel();
        };
        display.Window.Activated += InputDisplayActivated;
        display.Window.Closed += InputDisplayClosed;
        display.Overlay.Unloaded += InputOverlayUnloaded;
        display.Overlay.Children.Add(prompt.Card);
        return prompt;

        void StopPanel()
        {
            if (prompt == _inputPanel) StopLocalInput();
        }
    }

    private void InputDisplayActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && ReferenceEquals(sender, _inputPanel?.Display.Window))
            StopLocalInput();
    }

    private void InputDisplayClosed(object sender, WindowEventArgs args)
    {
        if (ReferenceEquals(sender, _inputPanel?.Display.Window)) StopLocalInput();
    }

    private void InputOverlayUnloaded(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _inputPanel?.Display.Overlay)) StopLocalInput();
    }

    private void StopLocalInput()
    {
        if (_inputPanel is not { } prompt || _lan is not { } desktop) return;
        DismissInputPanel();
        _ = ChangeLanInputAsync(desktop, () => desktop.StopInputAsync(prompt.Review, _closed.Token));
    }

    private async Task ApproveInputAsync(LanDesktop desktop, InputPanel prompt)
    {
        if (_inputPanel != prompt || !ObservationConnected(desktop)) return;
        prompt.Approve.IsEnabled = false;
        var lifetime = prompt.Lifetime.Token;
        var review = prompt.Review;
        bool valid;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, lifetime);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            var snapshot = await ReadSnapshotAsync(limit.Token);
            valid = InputDisplay(review, snapshot) == prompt.Display && InputDisplay(review, _view) == prompt.Display;
        }
        catch (Exception)
        {
            valid = false;
            if (!_closed.IsCancellationRequested && !lifetime.IsCancellationRequested && _inputPanel == prompt && desktop == _lan)
                FailureLog.Write("settings.lan-input-review", localOnly: true, coalesce: true);
        }
        if (lifetime.IsCancellationRequested || _inputPanel != prompt || !ObservationConnected(desktop)) return;
        await ChangeLanInputAsync(desktop, () => desktop.DecideInputAsync(review, valid, _closed.Token, lifetime));
    }

    private void DismissInputPanel()
    {
        if (_inputPanel is not { } prompt) return;
        _inputPanel = null;
        prompt.Display.Window.Activated -= InputDisplayActivated;
        prompt.Display.Window.Closed -= InputDisplayClosed;
        prompt.Display.Overlay.Unloaded -= InputOverlayUnloaded;
        prompt.Lifetime.Cancel();
        prompt.Lifetime.Dispose();
        if (prompt.Card.Parent is Grid root) root.Children.Remove(prompt.Card);
    }
}
