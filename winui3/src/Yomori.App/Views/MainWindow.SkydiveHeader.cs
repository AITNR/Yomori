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
    private bool _headerDrive, _driveArmed, _driveBusy, _driveStopping, _driveSync;
    private int _driveGeneration;
    private CodexAccount? _driveAccount;
    private CodexWindow? _driveTarget;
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
            DriveMessage("请选定通道，刷新并预览配套测试窗口。尚未共享。");
        }
        else
        {
            _driveWatch.Stop();
            CancelHeaderDrive("已退出 Drive。");
            DriveCommand.Text = "";
        }
        UpdateCurrentChannelButton();
        UpdateHeaderSpace();
        RefreshDriveHeader();
    }

    private void InitializeDriveHeader()
    {
        DriveChannel.DisplayMemberPath = nameof(RdpChannel.DisplayName);
        DriveWindow.DisplayMemberPath = nameof(CodexWindow.Label);
        DriveTargetFlyout.Opening += (_, _) =>
        {
            if (!_headerDrive || DriveSession.HeaderOwns || _driveStopping) return;
            var current = DriveChannel.SelectedItem as RdpChannel;
            var connected = VM.Config.Rdp.Channels.Where(c => VM.CodexTargetFor(c.Id) != null).ToArray();
            _driveSync = true;
            try
            {
                DriveChannel.ItemsSource = connected;
                DriveChannel.SelectedItem = connected.FirstOrDefault(c => ReferenceEquals(current, c));
            }
            finally { _driveSync = false; }
            if (DriveChannel.SelectedItem == null)
            {
                ResetDriveSelection();
                DriveMessage(connected.Length == 0 ? "请先在多画面连接空闲的本机显存直连通道。" : "请选择要操作的副会话。");
            }
            RefreshDriveHeader();
        };
        DriveChannel.SelectionChanged += (_, _) =>
        {
            if (_driveSync) return;
            if (DriveSession.HeaderOwns) { CancelHeaderDrive("目标已变化，请重新预览。"); return; }
            ResetDriveSelection();
            DriveMessage("请刷新账号、视觉模型和窗口。");
            RefreshDriveHeader();
        };
        DriveWindow.SelectionChanged += (_, _) => RefreshDriveHeader();
        DriveModel.SelectionChanged += (_, _) => RefreshDriveHeader();
        DriveRefresh.Click += async (_, _) => await HeaderDriveActionAsync(DrivePhase.List);
        DrivePreview.Click += async (_, _) => await HeaderDriveActionAsync(DrivePhase.Preview);
        DriveArm.Click += (_, _) =>
        {
            if (!DriveReady()) return;
            _driveArmed = true;
            DriveTargetFlyout.Hide();
            DriveMessage("目标已确认，点击开始才共享本轮文字和图片。");
            RefreshDriveHeader();
            DispatcherQueue.TryEnqueue(() => { if (_driveArmed) DriveCommand.Focus(FocusState.Programmatic); });
        };
        DriveCommand.TextChanged += (_, _) => RefreshDriveHeader();
        DriveStart.Click += async (_, _) =>
        {
            if (!_driveArmed) { DriveTargetFlyout.ShowAt(DriveTargetButton); return; }
            if (DriveReady() && !string.IsNullOrWhiteSpace(DriveCommand.Text)) await HeaderDriveActionAsync(DrivePhase.Run);
        };
        DriveStop.Click += (_, _) => CancelHeaderDrive("已停止 Drive，请重新预览。");
        DriveDisarm.Click += (_, _) => CancelHeaderDrive("已撤销预览和授权。");
        _driveWatch.Tick += (_, _) =>
        {
            if (!_headerDrive || _driveStopping || DriveSession.Releasing) return;
            if (DriveSession.HeaderOwns && (DriveConflict || DriveSession.Revoked ||
                (!_driveBusy && DriveSession.PreviewExpired) || (_driveTarget is { } w && !DriveCurrent(w))))
            {
                CancelHeaderDrive("目标已失效、输入被锁定或预览过期，请重新选窗。");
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
        DriveImage.Source = null;
        DriveModel.ItemsSource = null;
        DriveWindow.ItemsSource = null;
        DriveTargetLabel.Text = "选窗口";
        DriveCommand.PlaceholderText = "输入操作指令…";
    }

    private bool DriveCurrent(CodexWindow window) => _headerDrive && !DriveConflict &&
        DriveChannel.SelectedItem is RdpChannel channel && channel.Id == window.Target.Channel &&
        ReferenceEquals(DriveWindow.SelectedItem, window) && !VM.IsSurfaceInputLocked(channel.Id) &&
        VM.CodexTargetFor(channel.Id) == window.Target;

    private bool DriveReady() => !_driveBusy && !_driveStopping && DriveSession.HeaderOwns && !DriveSession.Busy &&
        _driveAccount?.Workspace != null && DriveModel.SelectedItem is string && _driveTarget is { } window &&
        ReferenceEquals(DriveSession.Preview, window) && DriveSession.CanDrive && DriveCurrent(window);

    private void RefreshDriveHeader()
    {
        if (!_headerDrive) return;
        bool selecting = !DriveSession.HeaderOwns && !DriveSession.Busy && DriveSession.Preview == null &&
            !DriveSession.Blocked && !_driveBusy && !_driveStopping && !DriveConflict;
        bool waiting = _driveBusy || _driveStopping;
        DriveChannel.IsEnabled = selecting;
        DriveRefresh.IsEnabled = selecting && DriveChannel.SelectedItem != null;
        DriveWindow.IsEnabled = DriveModel.IsEnabled = selecting && _driveAccount != null;
        DrivePreview.IsEnabled = selecting && DriveModel.SelectedItem is string && DriveWindow.SelectedItem is CodexWindow;
        DriveArm.IsEnabled = DriveReady();
        DriveCommand.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        DriveProgress.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        DriveTargetButton.IsEnabled = !_driveStopping;
        DriveDisarm.Visibility = DriveSession.HeaderOwns ? Visibility.Visible : Visibility.Collapsed;
        DriveStart.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        DriveStart.IsEnabled = !_driveArmed || (DriveReady() && !string.IsNullOrWhiteSpace(DriveCommand.Text));
        DriveStop.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        DriveStop.IsEnabled = !_driveStopping;
        if (DriveSession.Blocked) DriveStatus.Text = "采集清理未确认，需重启 Yomori。";
        else if (!DriveSession.HeaderOwns && (DriveSession.Busy || DriveSession.Preview != null))
            DriveStatus.Text = "请先停止设置页的 Skydive 预览或任务。";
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
        ResetDriveSelection();
        DriveCommand.Text = "";
        _driveStopping = _driveBusy = false;
        DriveMessage(DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : reason);
        if (!_exiting)
        {
            if (_headerDrive) RefreshDriveHeader();
            else StartButton.IsEnabled = VM.CanStart && !LegacyStartBlocked;
        }
    }

    private enum DrivePhase { List, Preview, Run }

    private async Task HeaderDriveActionAsync(DrivePhase phase)
    {
        if (!_headerDrive || _driveStopping || _driveBusy || DriveConflict || DriveSession.Busy || DriveSession.Blocked ||
            DriveChannel.SelectedItem is not RdpChannel channel) return;
        bool run = phase == DrivePhase.Run;
        if (run ? !_driveArmed || !DriveReady() : DriveSession.HeaderOwns || DriveSession.Preview != null) return;
        var window = DriveWindow.SelectedItem as CodexWindow;
        var model = DriveModel.SelectedItem as string;
        var account = _driveAccount;
        var task = DriveCommand.Text.Trim();
        var page = ContentFrame.Content;
        int generation = ++_driveGeneration;
        bool Current() => generation == _driveGeneration && _headerDrive && !_driveStopping && !_exiting &&
            ReferenceEquals(ContentFrame.Content, page) && ReferenceEquals(DriveChannel.SelectedItem, channel);
        void Validate()
        {
            if (!Current() || window == null || !DriveCurrent(window) || !DriveSession.HeaderOwns ||
                DriveModel.SelectedItem as string != model || _driveAccount != account) throw SkyReceipt.Invalid();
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
        RefreshDriveHeader();
        try
        {
            await DriveSession.ExecuteAsync(async ct =>
            {
                if (phase == DrivePhase.List)
                {
                    ResetDriveSelection();
                    Report("正在核对订阅和窗口，不上传画面…");
                    var target = VM.CodexTargetFor(channel.Id) ?? throw new CodexFailure("通道未就绪，请重新连接。");
                    using var client = await CodexAppServerClient.StartAsync(ct);
                    var owner = await client.AccountAsync(ct) ?? throw new CodexFailure("请在设置 → Skydive 登录 ChatGPT。");
                    var models = await client.ReadCatalogAsync(owner, ct);
                    var windows = await Task.Run(() => WindowGpuCapture.ListAsync(target, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!Current() || VM.CodexTargetFor(channel.Id) != target) throw SkyReceipt.Invalid();
                    var probes = windows.Where(w => w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
                    _driveAccount = owner;
                    DriveModel.ItemsSource = models;
                    DriveModel.SelectedItem = VM.Config.Skydive.ResolveModel("", models);
                    DriveWindow.ItemsSource = probes;
                    DriveWindow.SelectedIndex = -1;
                    Report(models.Length == 0 ? "没有可用视觉模型。" : probes.Length == 0 ? "未找到配套测试窗，请在副会话启动 WindowInputProbe.exe --drive。" :
                        $"已登录 {Views.SettingsPage.MaskSkyAccount(owner)} · 请选择实际窗口并预览。");
                    return;
                }
                if (account == null || model == null || window == null) throw SkyReceipt.Invalid();
                if (VM.IsSurfaceInputLocked(channel.Id)) throw new CodexFailure("请先在多画面解除所选通道的输入锁，再重新预览。", CodexIssue.Target);
                Validate();
                if (phase == DrivePhase.Preview)
                {
                    if (window.ReferenceExpired) throw new CodexFailure("窗口引用过期，请刷新。");
                    _driveTarget = window;
                    Report("核验目标窗口和焦点…");
                    await DriveSession.PreviewAsync(window, Validate, Show, ct);
                    Validate();
                    if (!DriveSession.CanDrive) throw new CodexFailure(DriveSession.TestHint ?? "无法核验配套窗口。");
                    DriveTargetLabel.Text = channel.DisplayName;
                    Report($"{Views.SettingsPage.MaskSkyAccount(account)} · {window.Label} · 请确认本轮操作。仅本地预览。");
                    return;
                }
                Report("正在核对订阅和目标…");
                await DriveSession.DriveAsync(window, account, model, task, Validate, Show, Report, ct);
            }, retainPreview: phase == DrivePhase.Preview);
        }
        catch (Exception error)
        {
            var issue = (error as CodexFailure)?.Issue ?? CodexIssue.LocalTest;
            FailureLog.Write("sky.header-drive", code: (int)issue, level: FailureLog.Level.Warning);
            Report(DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage :
                $"[SKY-{(int)issue}] " + (error is CodexFailure known ? known.Message : "操作中止，请检查账号、窗口和连接。"));
        }
        finally
        {
            if (generation == _driveGeneration)
            {
                _driveBusy = false;
                if (DriveSession.Preview == null || !DriveSession.CanDrive)
                {
                    DriveSession.HeaderOwns = false;
                    _driveTarget = null;
                    DriveImage.Source = null;
                    if (run)
                    {
                        DriveCommand.Text = "";
                        DriveTargetLabel.Text = "查看结果";
                        DriveCommand.PlaceholderText = "本轮已结束 · 点击左侧查看结果";
                    }
                }
                RefreshDriveHeader();
            }
        }
    }
}
