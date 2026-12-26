using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Models;
using Yomori.Services;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _headerDrive, _driveArmed, _driveBusy, _driveStopping;
    private int _driveGeneration;
    private CodexAccount? _driveAccount;
    private CodexWindow? _driveTarget;
    private SkydiveConfig? _driveConfig;
    private string? _driveResult;
    private readonly DispatcherTimer _driveWatch = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CodexSessionCoordinator DriveSession => VM.CodexSessions;
    private bool DriveConflict => _exiting || _headerStarting || _legacyPageStarting || _stopPending ||
        _scriptSettingsTransitionActive || VM.IsRunning || VM.CanStop;

    private void AddSkydiveChoice()
    {
        var page = ContentFrame.Content;
        var generation = _channelFlyoutGeneration;
        var item = new Button
        {
            Content = (_headerDrive ? "✓　" : "　　") + "Skydive",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            IsEnabled = !DriveConflict && !_driveStopping
        };
        AutomationProperties.SetName(item, _headerDrive ? "Skydive，已选择" : "Skydive");
        item.Click += (_, _) =>
        {
            CurrentChannelFlyout.Hide();
            if (_headerDrive || DriveConflict || _driveStopping || generation != _channelFlyoutGeneration ||
                !ReferenceEquals(page, ContentFrame.Content) || page is not FrameworkElement { IsLoaded: true }) return;
            SetDriveHeader(true);
            SyncHeaderRunVisibility();
        };
        CurrentChannelFlyoutPanel.Children.Add(item);
    }

    private void SetDriveHeader(bool enabled)
    {
        if (_headerDrive == enabled) return;
        _headerDrive = enabled;
        if (enabled)
        {
            _driveWatch.Start();
            DriveMessage("先选窗口。任务与连接参数在「设置 → Skydive」中配置。");
        }
        else
        {
            _driveWatch.Stop();
            CancelHeaderDrive("已退出 Drive。");
            _driveResult = null;
        }
        UpdateCurrentChannelButton();
        UpdateHeaderSpace();
        RefreshDriveHeader();
    }

    private void InitializeDriveHeader()
    {
        DriveTargetFlyout.Opened += async (_, _) =>
        {
            RefreshDriveHeader();
            if (!DriveSession.HeaderOwns && !_driveBusy) await HeaderDriveActionAsync(null, false);
        };
        DriveTargetFlyout.Closed += (_, _) => RefreshDriveHeader();
        DriveRefresh.Click += async (_, _) => await HeaderDriveActionAsync(null, false);
        DriveDisarm.Click += (_, _) => CancelHeaderDrive("已撤销本轮，请重新选窗。");
        DriveArm.Click += (_, _) =>
        {
            if (!DriveReady()) return;
            _driveArmed = true;
            DriveTargetFlyout.Hide();
            RefreshDriveHeader();
        };
        DriveStart.Click += async (_, _) =>
        {
            if (!_driveArmed || !DriveReady()) { DriveTargetFlyout.ShowAt(DriveTargetButton); return; }
            DriveTargetFlyout.Hide();
            await HeaderDriveActionAsync(_driveTarget, true);
        };
        DriveStop.Click += (_, _) => CancelHeaderDrive("已请求停止，不会重放未确认操作。");
        _driveWatch.Tick += (_, _) =>
        {
            if (!_headerDrive || _driveStopping || DriveSession.Releasing) return;
            if (DriveSession.HeaderOwns && (DriveConflict || DriveSession.Revoked ||
                (!_driveBusy && DriveSession.PreviewExpired) || (_driveTarget is { } w && !DriveCurrent(w))))
            {
                CancelHeaderDrive("窗口、配置、输入锁或预览状态变化，请重新选窗。");
                return;
            }
            RefreshDriveHeader();
        };
    }

    private void DriveMessage(string text)
    {
        DriveProgress.Text = DriveStatus.Text = text;
        ToolTipService.SetToolTip(DriveProgress, text);
    }

    private void ResetDriveSelection()
    {
        _driveArmed = false;
        _driveAccount = null;
        _driveTarget = null;
        _driveConfig = null;
        DriveImage.Source = null;
        DriveConsent.Text = "";
        DriveChoices.Children.Clear();
        DriveTargetLabel.Text = _driveResult == null ? "选窗口" : "查看结果";
    }

    private bool DriveCurrent(CodexWindow window) => _headerDrive && !DriveConflict && ReferenceEquals(_driveTarget, window) &&
        ReferenceEquals(_driveConfig, VM.Config.Skydive) && !VM.IsSurfaceInputLocked(window.Target.Channel) &&
        window.Target.Current && VM.CodexTargetFor(window.Target.Channel) == window.Target;

    private bool DriveReady() => !_driveBusy && !_driveStopping && DriveSession.HeaderOwns && !DriveSession.Busy &&
        _driveAccount?.Workspace != null && _driveTarget is { } window && ReferenceEquals(DriveSession.Preview, window) &&
        DriveSession.CanDrive && DriveCurrent(window);

    private void RefreshDriveHeader()
    {
        if (!_headerDrive) return;
        bool waiting = _driveBusy || _driveStopping;
        bool selecting = !waiting && !DriveSession.HeaderOwns && !DriveSession.Busy && DriveSession.Preview == null &&
            !DriveSession.Blocked && !DriveConflict;
        DriveRefresh.Visibility = DriveChoices.Visibility = DriveSession.HeaderOwns && _driveTarget != null ? Visibility.Collapsed : Visibility.Visible;
        DriveRefresh.IsEnabled = selecting;
        DriveChoices.IsHitTestVisible = selecting;
        // Keep the Flyout anchor loaded while enumerating or previewing. Hiding it can
        // dismiss the window picker before the user sees the local preview.
        bool running = waiting && !DriveTargetFlyout.IsOpen;
        DriveTargetButton.IsEnabled = !_driveStopping;
        DriveTargetButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        DriveProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        DriveStart.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        DriveStart.IsEnabled = _driveArmed && DriveReady();
        DriveStop.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        DriveStop.IsEnabled = !_driveStopping;
        DriveArm.Visibility = DriveConsent.Visibility = DriveReady() ? Visibility.Visible : Visibility.Collapsed;
        DriveDisarm.Visibility = DriveSession.HeaderOwns && !waiting ? Visibility.Visible : Visibility.Collapsed;
        if (DriveSession.Blocked) DriveStatus.Text = "上次清理未确认，请重启 Yomori。";
        else if (!DriveSession.HeaderOwns && (DriveSession.Busy || DriveSession.Preview != null))
            DriveStatus.Text = "请先停止设置页的预览或连接测试。";
    }

    private async void CancelHeaderDrive(string reason)
    {
        if (_driveStopping || (!_headerDrive && !DriveSession.HeaderOwns && _driveAccount == null)) return;
        ++_driveGeneration;
        _driveStopping = true;
        _driveArmed = false;
        if (DriveTargetFlyout.IsOpen) DriveTargetFlyout.Hide();
        if (DriveSession.HeaderOwns)
        {
            DriveMessage("正在停止并核对输入…");
            RefreshDriveHeader();
            await DriveSession.StopAsync();
            DriveSession.HeaderOwns = false;
        }
        _driveResult = _headerDrive ? DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : reason : null;
        ResetDriveSelection();
        _driveStopping = _driveBusy = false;
        if (!_exiting)
        {
            if (_headerDrive) RefreshDriveHeader();
            else StartButton.IsEnabled = VM.CanStart && !LegacyStartBlocked;
        }
    }

    private static string? DriveRestriction(CodexWindow w, SkydiveProfile? profile, bool locked)
    {
        if (!w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) return "不支持自动输入";
        if (locked) return "请在多画面解除此通道的输入锁";
        if (profile == null || string.IsNullOrWhiteSpace(profile.InstructionTemplate)) return "请先在设置 → Skydive 保存任务";
        if (profile.ChannelId != w.Target.Channel || profile.ProcessExe.Length > 0 &&
            !w.Exe.Equals(profile.ProcessExe, StringComparison.OrdinalIgnoreCase)) return "与当前任务的通道或进程不符";
        return null;
    }

    private async Task ListDriveWindowsAsync(int generation, CancellationToken ct)
    {
        ResetDriveSelection();
        DriveMessage("正在读取窗口列表，不采集画面…");
        var profile = VM.Config.Skydive.DriveProfile;
        int channels = 0, supported = 0, enabled = 0;
        foreach (var channel in VM.Config.Rdp.Channels.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (VM.CodexTargetFor(channel.Id) is not { } target) continue;
            ++channels;
            DriveChoices.Children.Add(new TextBlock { Text = channel.DisplayName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            List<CodexWindow> windows;
            try { windows = await Task.Run(() => WindowGpuCapture.ListAsync(target, ct), ct); }
            catch (Exception ex) when (ex is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException))
            {
                FailureLog.Write("sky.window-list", code: (int)CodexIssue.Target, level: FailureLog.Level.Warning);
                ct.ThrowIfCancellationRequested();
                DriveChoices.Children.Add(new TextBlock { Text = "窗口列表不可用，请检查此通道代理。" });
                continue;
            }
            ct.ThrowIfCancellationRequested();
            if (generation != _driveGeneration || VM.CodexTargetFor(channel.Id) != target) throw SkyReceipt.Invalid();
            if (windows.Count == 0) DriveChoices.Children.Add(new TextBlock { Text = "没有可见窗口。" });
            foreach (var w in windows.OrderByDescending(w => w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)))
            {
                var reason = DriveRestriction(w, profile, VM.IsSurfaceInputLocked(channel.Id));
                if (w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) ++supported;
                if (reason == null) ++enabled;
                var button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    IsEnabled = reason == null, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                        Text = w.Label + (reason == null ? " · 本地预览" : "\n" + reason) } };
                button.Click += async (_, _) =>
                {
                    if (generation == _driveGeneration && DriveTargetFlyout.IsOpen) await HeaderDriveActionAsync(w, false);
                };
                DriveChoices.Children.Add(button);
            }
        }
        var prompt = channels == 0 ? "没有就绪的本机显存直连通道，请检查连接、代理和任务。" :
            supported == 0 ? "未发现测试窗。请在隔离副会话运行 WindowInputProbe.exe --drive 后刷新。" :
            enabled == 0 ? "没有可操作的窗口，请查看下方原因。" : "选择一个测试窗口进行本地预览。";
        DriveMessage((_driveResult == null ? "" : _driveResult + "\n") + prompt);
    }

    private async Task HeaderDriveActionAsync(CodexWindow? window, bool run)
    {
        if (!_headerDrive || _driveStopping || _driveBusy || DriveConflict || DriveSession.Busy || DriveSession.Blocked) return;
        if (run ? !_driveArmed || !DriveReady() : DriveSession.HeaderOwns || DriveSession.Preview != null) return;
        var page = ContentFrame.Content;
        int generation = ++_driveGeneration;
        var config = VM.Config.Skydive;
        var profile = config.DriveProfile;
        bool Current() => generation == _driveGeneration && _headerDrive && !_driveStopping && !_exiting &&
            ReferenceEquals(ContentFrame.Content, page);
        void Validate()
        {
            if (!Current() || window == null || !DriveCurrent(window) || !DriveSession.HeaderOwns ||
                !ReferenceEquals(config, _driveConfig) || !ReferenceEquals(profile, config.DriveProfile)) throw SkyReceipt.Invalid();
        }
        void Report(string message) { if (Current()) DriveMessage(message); }
        async Task Show(CodexFrame frame, CancellationToken token)
        {
            Validate();
            using var bytes = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(bytes))
            {
                writer.WriteBytes(Convert.FromBase64String(frame.Png));
                await writer.StoreAsync();
                writer.DetachStream();
            }
            bytes.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(bytes);
            token.ThrowIfCancellationRequested();
            Validate();
            DriveImage.Source = bitmap;
        }
        _driveBusy = DriveSession.HeaderOwns = true;
        _driveArmed = false;
        if (window != null)
        {
            _driveResult = null;
            _driveConfig = config;
            _driveTarget = window;
            DriveChoices.Children.Clear();
        }
        RefreshDriveHeader();
        try
        {
            await DriveSession.ExecuteAsync(async ct =>
            {
                if (window == null) { await ListDriveWindowsAsync(generation, ct); return; }
                Validate();
                if (DriveRestriction(window, profile, VM.IsSurfaceInputLocked(window.Target.Channel)) is string reason)
                    throw new CodexFailure(reason, CodexIssue.Target);
                SkydiveEngine.Validate(config.RealtimeModel, config.ReasoningEffort);
                if (!run)
                {
                    if (window.ReferenceExpired) throw new CodexFailure("窗口列表已过期，请刷新。", CodexIssue.Target);
                    Report("正在核对专用登录与窗口，尚未共享…");
                    using var client = await CodexAppServerClient.StartAsync(ct);
                    var account = await client.AccountAsync(ct) ?? throw new CodexFailure("请先在设置 → Skydive 登录。", CodexIssue.Account);
                    account.RequireWorkspace();
                    Validate();
                    await DriveSession.PreviewAsync(window, Validate, Show, ct);
                    Validate();
                    if (!DriveSession.CanDrive) throw new CodexFailure(DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage :
                        "请在隔离副会话用 --drive 启动同构建测试窗，保持前台、无遮挡且步骤为 0。", CodexIssue.Target);
                    _driveAccount = account;
                    DriveTargetLabel.Text = window.Target.Name;
                    Report($"仅本地预览 · {window.Target.Name} · {window.Label}");
                    DriveConsent.Text = $"{Views.SettingsPage.MaskSkyAccount(account)} · {config.RealtimeModel} / {config.ReasoningEffort}\n任务：{profile!.InstructionTemplate}\n" +
                        "确认后还需点开始。届时将提交文字及该窗口实时视频，可能消耗额度。仅在选定隔离会话执行右方向键、中央单击或下滚一格，最多 5 步、90 秒。已入队动作不能撤回。";
                    return;
                }
                var owner = _driveAccount ?? throw SkyReceipt.Invalid();
                Report("正在建立实时连接…");
                await DriveSession.DriveAsync(window, owner, new SkydiveEngine(owner.Workspace!, config.RealtimeModel, config.ReasoningEffort),
                    profile!.InstructionTemplate, Validate, Show, Report, ct);
                Validate();
                _driveResult = DriveStatus.Text;
            }, retainPreview: !run && window != null);
        }
        catch (Exception error)
        {
            var issue = (error as CodexFailure)?.Issue ?? (error is OperationCanceledException ? CodexIssue.Cancelled : CodexIssue.LocalTest);
            FailureLog.Write("sky.header-drive", code: (int)issue, level: FailureLog.Level.Warning);
            if (Current())
            {
                _driveResult = DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage :
                    $"[SKY-{(int)issue}] " + (error is CodexFailure known ? known.Message : "操作中止，请检查账号、窗口和连接。");
                Report(_driveResult);
            }
        }
        finally
        {
            if (generation == _driveGeneration)
            {
                _driveBusy = false;
                if (DriveSession.Preview == null || !DriveSession.CanDrive)
                {
                    DriveSession.HeaderOwns = false;
                    if (window != null) ResetDriveSelection();
                }
                RefreshDriveHeader();
            }
        }
    }
}
