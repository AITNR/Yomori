using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Yomori.Lan;
using Yomori.Services;
using WinButton = Microsoft.UI.Xaml.Controls.Button;

namespace Yomori.Views;

internal sealed partial class LanSettings
{
    private readonly StackPanel _observationSettings = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch _observationSwitch = new() { Header = "本次允许已配对设备申请观察一个窗口" };
    private readonly TextBlock _observationStatus = Text(13);
    private readonly ComboBox _displayChannel = new() { Header = "本机单路画面" };
    private readonly TextBlock _selectionStatus = Text(14);
    private readonly WinButton _copySelection = new() { Content = "复制选窗参数", IsEnabled = false };
    private sealed record LanChannel(string Id, string Label);
    private LanChannel[] _displayTargets = [];
    private bool _selectingChannel;
    private ObservationWindow? _observationWindow;
    private bool _observationRendering, _observationChanging, _observationRequestsEnabled;
    private long _observationRevision;

    private sealed class ObservationWindow(LanObservationReview review)
    {
        internal readonly LanObservationReview Review = review;
        internal readonly Window Window = new() { Title = "Yomori · 网页单窗口观察" };
        internal readonly TextBlock Status = Text(15);
        internal readonly WinButton Stop = new() { Content = "拒绝" };
        internal readonly WinButton Approve = new() { Content = "仅允许这一次" };
        internal readonly CancellationTokenSource Lifetime = new();
    }

    private void AddObservationSettings(StackPanel panel)
    {
        panel.Children.Add(_observationSettings);
        _observationSettings.Children.Add(_observationSwitch);
        _observationSettings.Children.Add(Text(13, "每次申请都要在电脑上确认。只共享所选窗口的画面，最长 5 分钟。关闭开关会拒绝申请并停止观察，不改变设备的任务权限。"));
        _observationSettings.Children.Add(_observationStatus);
        var instructions = new StackPanel { Spacing = 6 };
        instructions.Children.Add(Text(13, "1. 在本机弹出单路显存直传画面，确认通道代理在线，再选择对应通道。"));
        instructions.Children.Add(_displayChannel);
        instructions.Children.Add(Text(13, "2. 在目标 Windows 账户内手动运行同一套件的 server\\Yomori.Host.exe，附上从这里复制的选窗参数。请核对通道与后台进程，仅使用本机生成的参数。"));
        instructions.Children.Add(_selectionStatus);
        instructions.Children.Add(_copySelection);
        _copySelection.Click += (_, _) =>
        {
            if (SelectionArguments() is not { } arguments) { RefreshLanWindowSelection(); return; }
            try
            {
                var package = new DataPackage();
                package.SetText(arguments);
                var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
                _observationStatus.Text = Clipboard.SetContentWithOptions(package, options)
                    ? "已复制本次选窗参数。更换后台或画面后请重新核对。"
                    : "无法写入本机剪贴板，请稍后重试。";
            }
            catch
            {
                if (!_closed.IsCancellationRequested)
                    FailureLog.Write("settings.lan-copy-selection", localOnly: true, coalesce: true);
                _observationStatus.Text = "无法写入剪贴板，请稍后重试。";
            }
        };
        instructions.Children.Add(Text(13, "3. 从选窗器拖到目标应用，核对后确认。保持选窗器打开，将目标应用和主控单路原画面各自置于前台。随后由设备发起申请，在本机逐次确认。关闭选窗器或原画面、断线、切换目标后，原选择失效，需重新选窗。"));
        _observationSettings.Children.Add(new Expander { Header = "如何在目标账户选择窗口", Content = instructions,
            HorizontalAlignment = HorizontalAlignment.Stretch });
        _displayChannel.SelectionChanged += (_, _) => RefreshLanWindowSelection();
        _observationSwitch.Toggled += async (_, _) =>
        {
            if (_observationRendering || _lan is not { ObservationAvailable: true } desktop) return;
            bool enabled = _observationSwitch.IsOn;
            Task stopInput = Task.CompletedTask;
            if (!enabled)
            {
                _observationRequestsEnabled = false;
                _observationWindow?.Lifetime.Cancel();
                DismissInputPanel();
                if (desktop.InputAvailable)
                    stopInput = ChangeLanInputAsync(desktop, () => desktop.SetInputEnabledAsync(false, _closed.Token));
            }
            await ChangeObservationAsync(desktop, () => desktop.SetObservationEnabledAsync(enabled, _closed.Token));
            await stopInput;
        };
    }

    private void ResetObservation(bool available)
    {
        ++_observationRevision;
        _observationChanging = false;
        DismissObservation();
        _observationSettings.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        SetObservationSwitch(false, available);
        _observationStatus.Text = "";
        RefreshLanWindowSelection();
    }

    private string? SelectionArguments()
    {
        if (_lan is not { ObservationAvailable: true } desktop || !ObservationConnected(desktop) ||
            _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex) is not { } selected ||
            _view is not { } view) return null;
        return _models.LanGrantFor(view).Host.SelectionArguments(_id, view.Profile?.Policy?.HostPid, view.Position.Epoch,
            selected.Id, view.Agents, view.Surfaces, instance => LocalDisplay(selected.Id, view.Position.Epoch, instance) != null);
    }

    private void RefreshLanWindowSelection()
    {
        if (_selectingChannel) return;
        if (_lan is not { ObservationAvailable: true } desktop || !ObservationConnected(desktop) || _view is not { } view)
        {
            _copySelection.IsEnabled = false;
            _selectionStatus.Text = "";
            _displayTargets = [];
            if (_displayChannel.ItemsSource != null) _displayChannel.ItemsSource = null;
            return;
        }
        var targets = Channels(view).Where(id => id.Length > 0).Select(id => new LanChannel(id,
            view.Profile?.Channels.FirstOrDefault(c => c.Id == id) is { } channel ? $"{channel.Name} · {id}" : id)).ToArray();
        if (!_displayTargets.SequenceEqual(targets))
        {
            _selectingChannel = true;
            try
            {
                var previous = _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex);
                _displayTargets = targets;
                _displayChannel.ItemsSource = targets.Select(c => c.Label).ToArray();
                _displayChannel.SelectedIndex = Array.FindIndex(targets, c => c == previous);
            }
            finally { _selectingChannel = false; }
        }
        var ready = SelectionArguments() != null;
        _copySelection.IsEnabled = ready;
        _selectionStatus.Text = ready ? $"后台进程 {view.Profile?.Policy?.HostPid}，仅供本机选窗。" :
            "暂无可用参数。请选择通道，确认代理在线且本机已弹出该通道的单路直传画面。";
    }

    private void SetObservationSwitch(bool enabled, bool editable)
    {
        _observationRequestsEnabled = enabled && editable;
        if (!_observationRequestsEnabled) _inputSwitch.IsEnabled = false;
        _observationRendering = true;
        try { _observationSwitch.IsOn = enabled; _observationSwitch.IsEnabled = editable; }
        finally { _observationRendering = false; }
    }

    private bool ObservationConnected(LanDesktop desktop) => desktop == _lan && !_closed.IsCancellationRequested &&
        MatchesLanHost(desktop) && desktop.Running;

    private static string ObservationDevice(string name, Guid id) => $"{name} · 设备 {id.ToString("N")[..8]}";

    private async Task PollObservationAsync(LanDesktop desktop)
    {
        if (_observationChanging || !ObservationConnected(desktop)) return;
        RefreshLanWindowSelection();
        var revision = _observationRevision;
        var state = await desktop.ReadObservationAsync(_closed.Token);
        if (revision == _observationRevision && ObservationConnected(desktop)) RenderObservation(desktop, state);
    }

    // A stop can supersede an in-flight decision. Do not let an older poll or reply restore its UI.
    private async Task ChangeObservationAsync(LanDesktop desktop, Func<Task<LanObservationStatus>> change)
    {
        if (!ObservationConnected(desktop)) return;
        var revision = ++_observationRevision;
        _observationChanging = true;
        _observationSwitch.IsEnabled = false;
        try
        {
            LanObservationStatus state;
            try { state = await change(); }
            catch (InvalidOperationException) when (ObservationConnected(desktop))
            {
                // Revoked, expired or replaced between the last poll and the local click.
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.settings-lan.observation-recheck.f6069835", handledRoute: true);
                state = await desktop.ReadObservationAsync(_closed.Token);
            }
            if (revision == _observationRevision && ObservationConnected(desktop)) RenderObservation(desktop, state);
        }
        catch (Exception)
        {
            if (desktop == _lan && revision == _observationRevision)
            {
                await StopLanAsync("无法核对观察状态，已关闭局域网访问。请重新连接后核实。");
                if (!_closed.IsCancellationRequested && _lan == null)
                    FailureLog.Write("settings.lan-observation-change", localOnly: true, coalesce: true);
            }
        }
        finally { if (revision == _observationRevision) _observationChanging = false; }
    }

    private void RenderObservation(LanDesktop desktop, LanObservationStatus state)
    {
        var phase = state.Phase;
        SetObservationSwitch(state.Enabled, phase is not (LanObservationPhase.Stopping or LanObservationPhase.ReleaseUnknown));
        _observationStatus.Text = phase switch
        {
            LanObservationPhase.Pending => "设备正在申请观察，请在本机确认窗口中核对。",
            LanObservationPhase.Approved => "本次观察已批准。可在确认窗口停止，或关闭上方开关。",
            LanObservationPhase.Stopping => "正在停止观察，等待确认资源已释放。",
            LanObservationPhase.ReleaseUnknown => "无法确认观察资源已释放，请在本机核实。已禁止再次申请。",
            _ => state.Enabled ? "等待设备申请。" : "观察已关闭。"
        };
        if (_observationWindow?.Review != state.Review || phase is not (LanObservationPhase.Pending or LanObservationPhase.Approved))
            DismissObservation();
        if (phase is not (LanObservationPhase.Pending or LanObservationPhase.Approved) || state.Review is not { } review) return;
        if (review.Workspace != _id || review.Epoch != desktop.Options.Epoch || !state.Enabled ||
            !_channels.Contains(review.Channel, StringComparer.Ordinal))
        {
            _ = ChangeObservationAsync(desktop, () => desktop.StopObservationAsync(review, _closed.Token));
            return;
        }

        var window = _observationWindow ?? ShowObservation(desktop, review);
        bool pending = phase == LanObservationPhase.Pending;
        window.Approve.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        window.Stop.Content = pending ? "拒绝" : "立即停止观察";
        var seconds = (int)Math.Ceiling((review.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds);
        window.Status.Text = pending ? $"还剩 {Math.Max(0, seconds)} 秒。关闭此窗口或超时将拒绝。" :
            "已批准本次连接。关闭此窗口也会停止观察。";
        if (pending && seconds <= 0) window.Approve.IsEnabled = false;
    }

    // A nonmodal window keeps Stop reachable even during a task ContentDialog. Never await user
    // input on the dispatcher poll or the management pipe. Keyboard focus starts on rejection.
    private ObservationWindow ShowObservation(LanDesktop desktop, LanObservationReview review)
    {
        var prompt = new ObservationWindow(review);
        _observationWindow = prompt;
        var channel = _view?.Profile?.Channels.FirstOrDefault(c => c.Id == review.Channel)?.Name;
        var body = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        body.Children.Add(Text(21, "网页单窗口观察"));
        var device = ObservationDevice(review.DeviceName, review.DeviceId);
        var channelLabel = string.IsNullOrWhiteSpace(channel) ? review.Channel : $"{channel} · {review.Channel}";
        body.Children.Add(Text(15, $"已配对设备　{device}\n通道　{channelLabel}"));
        body.Children.Add(Text(14, "本机正在显示的目标窗口"));
        body.Children.Add(new ScrollViewer { Content = Text(16, review.WindowTitle), MaxHeight = 110 });
        body.Children.Add(Text(14, "仅允许此设备查看这个窗口，最长 5 分钟。不共享整个桌面、声音或键鼠权限。请先核对窗口中的隐私内容。"));
        body.Children.Add(prompt.Status);
        body.Children.Add(Row(prompt.Stop, prompt.Approve));
        prompt.Window.Content = new ScrollViewer { Content = body };
        prompt.Window.AppWindow.Resize(new Windows.Graphics.SizeInt32(580, 540));
        prompt.Approve.Click += async (_, _) => await ApproveObservationAsync(desktop, prompt);
        prompt.Stop.Click += (_, _) => prompt.Window.Close();
        prompt.Window.Closed += async (_, _) =>
        {
            if (_observationWindow != prompt) return;
            _observationWindow = null;
            prompt.Lifetime.Cancel();
            prompt.Lifetime.Dispose();
            // Handles both a pending request and approval already dispatched to the owner.
            await ChangeObservationAsync(desktop, () => desktop.StopObservationAsync(review, _closed.Token));
        };
        prompt.Window.Activate();
        prompt.Stop.Focus(FocusState.Programmatic);
        return prompt;
    }

    private async Task ApproveObservationAsync(LanDesktop desktop, ObservationWindow prompt)
    {
        if (_observationWindow != prompt || !ObservationConnected(desktop)) return;
        var review = prompt.Review;
        var lifetime = prompt.Lifetime.Token;
        prompt.Approve.IsEnabled = false;
        bool valid;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, lifetime);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            var snapshot = await ReadSnapshotAsync(limit.Token);
            valid = CurrentLanMedia(snapshot).Observation && snapshot.Position.Epoch == review.Epoch &&
                review.Workspace == _id && review.ExpiresAt > DateTimeOffset.UtcNow &&
                (snapshot.Profile?.Channels.Any(c => c.Id == review.Channel) == true ||
                 snapshot.Agents?.Any(a => a.Channel == review.Channel) == true);
        }
        catch (Exception)
        {
            valid = false;
            if (!_closed.IsCancellationRequested && !lifetime.IsCancellationRequested && _observationWindow == prompt && desktop == _lan)
                FailureLog.Write("settings.lan-observation-review", localOnly: true, coalesce: true);
        }
        if (lifetime.IsCancellationRequested || _observationWindow != prompt || !ObservationConnected(desktop)) return;
        await ChangeObservationAsync(desktop, () => desktop.DecideObservationAsync(review, valid, _closed.Token, lifetime));
    }

    private void DismissObservation()
    {
        if (_observationWindow is not { } prompt) return;
        _observationWindow = null;
        prompt.Lifetime.Cancel();
        prompt.Lifetime.Dispose();
        prompt.Window.Close();
    }
}
