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
    private bool _driveManualLocked;
    private InputPolicy DrivePolicy => _external != null ? new(_externalStrategy) :
        _driveConfig?.DriveProfile is { } profile ? new(profile.Strategy, profile.Horizontal, profile.Vertical, profile.Invert) : new("auto");
    private SkydiveConfig? _driveConfig;
    private string? _driveResult;
    private bool _driveMicRequested, _driveOpeningDevice, _drivePlayRequested;
    private SkyAudioInput? _driveDevice;
    private bool _syncVoiceOption;
    private bool WantsDriveVoice => SkyAudioInput.Requested(_external != null, _driveMicRequested,
        DrivePrepareVoice.IsOn, _driveConfig?.VoiceEnabled == true);
    private void SyncPrepareVoice(bool enabled)
    {
        _syncVoiceOption = true;
        try { DrivePrepareVoice.IsOn = enabled; }
        finally { _syncVoiceOption = false; }
    }
    private SkyRunControl? _driveControl;
    private string? _driveMicError;
    private string _driveText = "";
    private bool LocalDrive => _external == null && _driveTarget?.Controlled == true;
    private bool _composingDrive;
    private int _compositionVersion;
    private int _draftVersion, _sentVersion;
    private string? _driveSendId;
    private long _sentNoticeUntil;
    private long _notSentUntil;
    private string? _driveHint;
    private bool CanSendDrive => _headerDrive && !_driveStopping && !_composingDrive && !DriveConflict &&
        _driveControl is { LocalConsole: true, Connected: true, Paused: false, Sending: false, ClosingRound: false } &&
        _external == null && !DriveSession.Revoked && !string.IsNullOrWhiteSpace(DriveCommand.Text);

    private void SendDriveText()
    {
        if (!CanSendDrive || _driveControl is not { } control || _driveTarget is not { } target || !DriveCurrent(target)) return;
        if (!control.SubmitLocal(DriveCommand.Text.Trim())) DriveMessage("未发送，请检查文字长度和连接状态。");
        DriveCommand.Focus(FocusState.Programmatic);
        RefreshDriveHeader();
    }

    private bool HasDriveTask => !string.IsNullOrWhiteSpace(DriveCommand.Text) || (_driveMicRequested && _driveDevice != null);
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
            DriveCommand.Text = VM.Config.Skydive.DriveProfile?.InstructionTemplate ?? "";
            DriveMessage("选择窗口并核对本地预览。文字只用于本轮，麦克风默认关闭。");
        }
        else
        {
            _driveWatch.Stop();
            CancelHeaderDrive("已退出 Drive。");
            _driveResult = null;
            _driveMicRequested = _drivePlayRequested = false;
            DriveCommand.Text = "";
        }
        UpdateCurrentChannelButton();
        UpdateHeaderSpace();
        RefreshDriveHeader();
    }

    private void InitializeDriveHeader()
    {
        _skyRetention.Tick += (_, _) => ExpireAgentData();
        DriveCommand.TextChanged += (_, _) =>
        {
            ++_draftVersion;
            if (!_headerDrive) return;
            if (!_driveBusy && !LocalDrive) _driveArmed = false;
            RefreshDriveHeader();
        };
        DriveCommand.TextCompositionStarted += (_, _) => { ++_compositionVersion; _composingDrive = true; DriveSend.IsEnabled = false; };
        DriveCommand.TextCompositionEnded += (_, _) =>
        {
            int version = _compositionVersion;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (version != _compositionVersion) return;
                _composingDrive = false;
                RefreshDriveHeader();
            });
        };
        DriveCommand.KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || _composingDrive) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) SendDriveText();
        };
        DriveSend.Click += (_, _) => SendDriveText();
        DrivePrepareVoice.Toggled += async (_, _) =>
        {
            if (_syncVoiceOption || !DriveReady() || _external != null || _driveConfig?.VoiceEnabled != true) return;
            _driveArmed = false;
            if (!DrivePrepareVoice.IsOn) _driveMicRequested = false;
            await PrepareDriveDeviceAsync();
            RefreshDriveHeader();
        };
        DriveMic.Click += async (_, _) =>
        {
            if (_external != null) return;
            if (!_headerDrive || _driveStopping || _driveOpeningDevice || DriveConflict) return;
            if (_driveControl is { Connected: true, VoiceAllowed: true } control)
            {
                if (control.Voice.Enabled) control.Voice.Mute();
                else if (!control.ClosingRound && _driveTarget is { } target && DriveCurrent(target) && !DriveSession.Revoked) control.Voice.Enable();
            }
            else if (!_driveBusy)
            {
                _driveMicRequested = !_driveMicRequested;
                SyncPrepareVoice(_driveMicRequested && _driveConfig?.VoiceEnabled == true);
                _driveArmed = false;
                if (DriveReady())
                {
                    await PrepareDriveDeviceAsync();
                    if (DriveReady() && !LocalDrive) DriveTargetFlyout.ShowAt(DriveTargetButton);
                    else if (LocalDrive) _driveHint = "请核对目标";
                }
            }
            RefreshDriveHeader();
        };
        DriveTargetFlyout.Opened += async (_, _) =>
        {
            RefreshDriveHeader();
            if (!DriveSession.HeaderOwns && !_driveBusy)
                await HeaderDriveActionAsync(_externalChoice?.Window, false);
        };
        DriveTargetFlyout.Closed += (_, _) => { _drivePlayRequested = false; RefreshDriveHeader(); };
        DriveRefresh.Click += async (_, _) => await HeaderDriveActionAsync(null, false);
        DriveDisarm.Click += (_, _) => CancelHeaderDrive("已撤销本轮，请重新选窗。");
        DriveArm.Click += async (_, _) =>
        {
            if (!DriveReady() || _driveOpeningDevice) return;
            if ((!LocalDrive && !HasDriveTask) || (WantsDriveVoice && _driveDevice == null))
            {
                DriveTargetFlyout.Hide();
                _drivePlayRequested = false;
                DriveCommand.Focus(FocusState.Programmatic);
                return;
            }
            _driveArmed = true;
            bool start = _drivePlayRequested || LocalDrive;
            _driveHint = null;
            _drivePlayRequested = false;
            DriveTargetFlyout.Hide();
            RefreshDriveHeader();
            if (start) await HeaderDriveActionAsync(_driveTarget, true);
        };
        DriveStart.Click += async (_, _) =>
        {
            if (_driveControl is { } control)
            {
                if (control.CanResume) { _pausedLocally = false; control.Resume(); }
                else if (control.Connected) { _pausedLocally = true; control.Pause(); }
                RefreshDriveHeader();
                return;
            }
            if (_driveBusy || _driveStopping || _driveOpeningDevice || DriveConflict) return;
            if (!_driveArmed || !DriveReady())
            {
                if (_external == null && _driveTarget?.Controlled != false)
                {
                    _driveHint = _driveTarget == null ? "请先选目标" : "请核对目标";
                    DriveMessage(_driveTarget == null ? "请点左侧选择目标并核对预览。" : "请在左侧核对目标与语音权限。");
                    RefreshDriveHeader();
                    return;
                }
                _drivePlayRequested = true;
                DriveTargetFlyout.ShowAt(DriveTargetButton);
                return;
            }
            _driveHint = null;
            DriveTargetFlyout.Hide();
            await HeaderDriveActionAsync(_driveTarget, true);
        };
        DriveStop.Click += (_, _) => CancelHeaderDrive("已请求停止，不会重放未确认操作。");
        _driveWatch.Tick += (_, _) =>
        {
            if (!_headerDrive || _driveStopping || DriveSession.Releasing) return;
            if (_external != null && (!ExternalCurrent || DriveConflict))
            {
                CancelHeaderDrive("外部请求已过期、调用方失联或授权已撤销。");
                return;
            }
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
        _driveText = text;
        DriveStatus.Text = text;
        ToolTipService.SetToolTip(DriveProgress, text);
        if (_headerDrive) RefreshDriveHeader();
    }

    private async Task PrepareDriveDeviceAsync()
    {
        var config = _driveConfig;
        var generation = _driveGeneration;
        _driveDevice = null;
        _driveMicError = null;
        if (config == null || !WantsDriveVoice) return;
        _driveOpeningDevice = true;
        RefreshDriveHeader();
        try
        {
            var devices = await SkydiveMicrophone.ListAsync();
            if (generation != _driveGeneration || !ReferenceEquals(config, _driveConfig)) return;
            _driveDevice = SkyAudioInput.Select(devices, config.MicrophoneId);
            if (_driveDevice == null) _driveMicError = "请在设置 → Skydive 手动选择可用录音设备，或关闭本轮语音改用文字。";
        }
        catch (Exception)
        {
            FailureLog.Write("sky.mic-enumeration", code: 1, localOnly: true, level: FailureLog.Level.Warning);
            if (generation == _driveGeneration) _driveMicError = "无法读取麦克风，请检查录音设备和隐私权限。";
        }
        finally
        {
            if (generation == _driveGeneration) { _driveOpeningDevice = false; RefreshDriveHeader(); }
        }
    }

    private void UpdateDriveConsent()
    {
        if (_driveAccount == null || _driveConfig == null) return;
        string voice = _driveMicError ?? (_driveDevice == null ? "本轮仅使用文字，不启用语音。" :
            $"主控录音输入：{_driveDevice}。" + (_driveDevice.Line ? "请确认声卡未混入其他声音。" : "") + (_driveMicRequested ? "连接就绪后开麦并实时上传声音。" : "允许本轮使用语音，仅在点击开麦后上传声音。") +
            "单次最多 15 秒，可随时关麦。");
        string task = string.IsNullOrWhiteSpace(DriveCommand.Text) ? (_driveMicRequested ? "仅语音" : "请先输入文字或点麦克风") : DriveCommand.Text.Trim();
        string scope = _driveTarget?.Scope switch
        {
            SkyScope.SessionDesktop => "整个副会话桌面（含通知和其他窗口），只允许操作预览中的前台应用",
            SkyScope.Window => "所选应用客户区",
            _ => "配套测试窗"
        };
        string actions = _driveTarget?.Controlled == true ? $"{DrivePolicy.Strategy} · 移动、左键、滚轮、拖拽、受限按键和短按；相对视角按策略启用。请勿授权敏感应用。" :
            "仅测试窗右方向键、中央单击或下滚一格。";
        DriveConsent.Text = $"{Views.SettingsPage.MaskSkyAccount(_driveAccount)} · {_driveConfig.RealtimeModel} / {_driveConfig.ReasoningEffort}\n" +
            (LocalDrive ? "点下方或顶部开启即授权此目标。草稿不会自动发送，回车或点发送开始任务。\n" : $"任务：{task}\n") + voice + "\n" +
            (_external != null ? "外部 Agent 请求。本轮允许追加文字修正、暂停、恢复和停止；不允许语音。\n" : "") +
            (_driveManualLocked ? "人工输入已锁，但本轮确认后允许 AI 操作。\n" : "") +
            (LocalDrive ? $"连接可能消耗额度。发送指令或开麦后共享{scope}的视频。{actions}每轮最多 5 步、90 秒，结束后待命。暂停停传，不自动重发。F8 停止。" :
                $"开始后发送本轮指令和{scope}的视频，可能消耗额度。{actions}最多 5 步、90 秒。暂停断开连接，继续时重发任务。已提交内容无法撤回。F8 急停。");
        DriveArm.Content = LocalDrive ? (WantsDriveVoice && _driveDevice == null ? "请先选择设备或关闭语音" : "授权此目标并开启") :
            !HasDriveTask || WantsDriveVoice && _driveDevice == null ? "返回输入指令" :
            _drivePlayRequested ? "确认本轮权限并开始" : "确认本轮目标和权限";
        DrivePrepareVoice.IsEnabled = !_driveOpeningDevice;
        DriveArm.IsEnabled = !_driveOpeningDevice && (!LocalDrive || !WantsDriveVoice || _driveDevice != null);
    }

    private void ResetDriveSelection()
    {
        _driveHint = null;
        _driveArmed = false;
        _driveAccount = null;
        SyncPrepareVoice(false);
        _driveDevice = null;
        _driveOpeningDevice = false;
        _driveMicError = null;
        _driveTarget = null;
        _driveConfig = null;
        DriveImage.Source = null;
        DriveConsent.Text = "";
        DriveChoices.Children.Clear();
        DriveTargetLabel.Text = _driveResult == null ? "选窗口" : "查看结果";
    }

    private bool DriveCurrent(CodexWindow window) => _headerDrive && ExternalCurrent && !DriveConflict && ReferenceEquals(_driveTarget, window) &&
        ReferenceEquals(_driveConfig, VM.Config.Skydive) && (!VM.IsSurfaceInputLocked(window.Target.Channel) ? !_driveManualLocked : window.Controlled && _driveManualLocked) &&
        (!window.Controlled || VM.Config.Skydive.ControlEnabled) &&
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
        DriveRefresh.IsEnabled = selecting && _external == null;
        DriveChoices.IsHitTestVisible = selecting;
        // Keep the Flyout anchor loaded while enumerating or previewing. Hiding it can
        // dismiss the window picker before the user sees the local preview.
        var control = _driveControl;
        bool running = control != null;
        bool paused = control?.Paused == true;
        bool live = control?.Connected == true;
        bool recording = live && control!.Voice.Enabled;
        bool armedMic = !running && _driveMicRequested;
        DriveTargetButton.IsEnabled = !waiting || DriveTargetFlyout.IsOpen;
        DriveTargetButton.Visibility = running || waiting && !DriveTargetFlyout.IsOpen ? Visibility.Collapsed : Visibility.Visible;
        DriveStop.Visibility = DriveTargetButton.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        DriveStop.IsEnabled = !_driveStopping;
        bool local = control?.LocalConsole == true;
        DriveCommand.Visibility = waiting && !local && _external != null ? Visibility.Collapsed : Visibility.Visible;
        DriveCommand.IsReadOnly = _external != null || running && !local;
        DriveSend.Visibility = _external == null && (!running || local) ? Visibility.Visible : Visibility.Collapsed;
        DriveSend.IsEnabled = CanSendDrive;
        bool error = _driveResult?.StartsWith("[SKY-", StringComparison.Ordinal) == true;
        DriveProgress.Visibility = waiting || error || _driveHint != null || Environment.TickCount64 < _notSentUntil ? Visibility.Visible : Visibility.Collapsed;
        DriveProgress.Text = _driveStopping ? "停止中" : paused ? "已暂停" : recording ? $"开麦 {control!.Voice.Remaining}s" :
            control?.ClosingRound == true ? "收尾中" : control?.Sending == true ? "发送中" :
            Environment.TickCount64 < _notSentUntil ? "未发送" : live && Environment.TickCount64 < _sentNoticeUntil ? "已发送" :
            live ? (local && !control!.Sharing ? "已连接" : "共享中") : running ? "连接中" : waiting ? "核验中" :
            _driveHint ?? (error ? _driveResult!.Split(']')[0].TrimStart('[') : "");
        ToolTipService.SetToolTip(DriveProgress, recording ? $"开麦 · 音量 {control!.Voice.Level}% · {_driveText}" : _driveText);
        DriveCommand.PlaceholderText = armedMic ? "开始后开麦 · 文字可选" : paused ? "暂停中，草稿保留" :
            local && live ? "输入指令，回车发送" : running ? "可先输入草稿" : LocalDrive ? "点击开启，连接后发送" : "选择目标并开启";
        DriveMic.IsEnabled = control?.ClosingRound != true && _external == null && !_driveStopping && !_driveOpeningDevice && (!waiting || live && control!.VoiceAllowed);
        DriveMicIcon.Glyph = recording || armedMic ? "\uE720" : "\uEC54";
        DriveMicIcon.Foreground = new SolidColorBrush(recording ? Microsoft.UI.Colors.OrangeRed :
            armedMic ? Microsoft.UI.Colors.DodgerBlue : Microsoft.UI.Colors.Gray);
        string microphone = recording ? "关闭麦克风 · 声音正在实时发送" : armedMic ? "取消本轮自动开麦 · 当前未采集" :
            running && control?.VoiceAllowed != true ? "本轮未授权语音，下次开始前请先点麦克风" : live ? "打开麦克风并实时发送声音" : "本轮使用实时语音，确认并开始后开麦";
        AutomationProperties.SetName(DriveMic, microphone);
        ToolTipService.SetToolTip(DriveMic, microphone);
        DrivePlayIcon.Glyph = running && !paused ? "\uE769" : "\uE768";
        string play = paused ? "继续 Skydive · 不会自动开麦" : running ? "暂停 Skydive" :
            LocalDrive && _driveArmed ? $"授权并开启 · {_driveTarget!.Label}" : "开启 Skydive";
        AutomationProperties.SetName(DriveStart, play);
        ToolTipService.SetToolTip(DriveStart, play);
        DriveStart.IsEnabled = !_driveStopping && !_driveOpeningDevice && !DriveConflict &&
            (running ? live || control!.CanResume : !waiting && !DriveSession.Blocked);
        DriveVoiceOptions.Visibility = DriveReady() && _external == null && _driveConfig?.VoiceEnabled == true
            ? Visibility.Visible : Visibility.Collapsed;
        DriveArm.Visibility = DriveConsent.Visibility = DriveReady() ? Visibility.Visible : Visibility.Collapsed;
        if (DriveReady() && DriveTargetFlyout.IsOpen)
        {
            UpdateDriveConsent();
            // Selecting a target alone does not start the service. Only offer direct
            // play after the user could see this exact preview and its permissions.
            if (LocalDrive && !_driveOpeningDevice && (!WantsDriveVoice || _driveDevice != null))
                _driveArmed = true;
        }
        DriveDisarm.Visibility = DriveSession.HeaderOwns && !waiting ? Visibility.Visible : Visibility.Collapsed;
        if (DriveSession.Blocked) DriveStatus.Text = "上次清理未确认，请重启 Yomori。";
        else if (!DriveSession.HeaderOwns && (DriveSession.Busy || DriveSession.Preview != null))
            DriveStatus.Text = "请先停止设置页的预览或连接测试。";
    }

    private async void CancelHeaderDrive(string reason)
    {
        if (_driveStopping || (!_headerDrive && !DriveSession.HeaderOwns && _driveAccount == null && _external == null)) return;
        _external?.Update("stopping");
        ++_driveGeneration;
        _driveControl?.Disconnect();
        _driveControl = null;
        _driveMicRequested = _drivePlayRequested = false;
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
        FinishExternal(_externalStop);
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
        if (w.Controlled && !w.Foreground) return "请先在副会话将应用切到前台，再刷新";
        if (!w.Controlled && !w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) return "请先在设置 → Skydive 允许普通目标";
        if (!w.Controlled && locked) return "请在多画面解除此通道的输入锁";
        if (profile == null) return null; // An explicitly selected probe can use a one-off instruction.
        if (profile.ChannelId != w.Target.Channel || profile.ProcessExe.Length > 0 &&
            !w.Exe.Equals(profile.ProcessExe, StringComparison.OrdinalIgnoreCase)) return "与当前任务的通道或进程不符";
        return null;
    }

    private static IEnumerable<CodexWindow> DriveTargets(List<CodexWindow> rows, bool enabled)
    {
        foreach (var row in rows.OrderByDescending(w => w.Foreground))
        {
            if (!enabled || row.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) { yield return row; continue; }
            yield return row with { Scope = SkyScope.Window };
            if (row.Foreground) yield return row with { Scope = SkyScope.SessionDesktop, Label = $"整个副会话桌面 · 仅控制 {row.Exe} · 单屏" };
        }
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
            foreach (var w in DriveTargets(windows, VM.Config.Skydive.ControlEnabled))
            {
                var reason = DriveRestriction(w, profile, VM.IsSurfaceInputLocked(channel.Id));
                if (w.Controlled || w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) ++supported;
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
            supported == 0 ? "可在设置 → Skydive 开启普通目标，或在副会话运行配套测试窗。" :
            enabled == 0 ? "没有可操作的窗口，请查看下方原因。" : "选择目标进行本地预览。";
        DriveMessage((_driveResult == null ? "" : _driveResult + "\n") + prompt);
    }

    private async Task HeaderDriveActionAsync(CodexWindow? window, bool run)
    {
        if (!_headerDrive || _driveStopping || _driveBusy || DriveConflict || DriveSession.Busy || DriveSession.Blocked) return;
        if (run ? !_driveArmed || !DriveReady() || (!LocalDrive && !HasDriveTask) || _driveOpeningDevice || (WantsDriveVoice && _driveDevice == null)
                : DriveSession.HeaderOwns || DriveSession.Preview != null) return;
        var external = _external;
        if (external != null && (!ExternalCurrent || !ReferenceEquals(_externalChoice?.Window, window) ||
            _driveMicRequested || DriveCommand.Text != _externalText)) { CancelHeaderDrive("外部授权已变化。"); return; }
        bool console = run && external == null && window?.Controlled == true;
        string instruction = console ? "" : DriveCommand.Text.Trim();
        bool succeeded = false;
        var page = ContentFrame.Content;
        int generation = ++_driveGeneration;
        var config = VM.Config.Skydive;
        var profile = external == null ? config.DriveProfile : null;
        bool Current() => generation == _driveGeneration && _headerDrive && !_driveStopping && !_exiting &&
            ReferenceEquals(ContentFrame.Content, page);
        void Validate()
        {
            if (!Current() || window == null || !DriveCurrent(window) || !DriveSession.HeaderOwns ||
                !ReferenceEquals(config, _driveConfig) || (!ReferenceEquals(external, _external) || external == null && !ReferenceEquals(profile, config.DriveProfile))) throw SkyReceipt.Invalid();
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
        if (run)
        {
            var selected = WantsDriveVoice ? _driveDevice : null;
            var control = _driveControl = new SkyRunControl(selected?.Id) { LineInput = selected?.Line == true, LocalConsole = console };
            if (console)
            {
                _driveSendId = null;
                _sentNoticeUntil = 0;
                control.InstructionStatus = (id, state) =>
                {
                    if (!Current() || !ReferenceEquals(_driveControl, control)) return;
                    if (state == "queued") { _driveSendId = id; _sentVersion = _draftVersion; _notSentUntil = 0; }
                    if (_driveSendId != id) return;
                    if (state == "sent")
                    {
                        if (_draftVersion == _sentVersion && !_composingDrive) DriveCommand.Text = "";
                        _sentNoticeUntil = Environment.TickCount64 + 1800;
                        DriveMessage("已写入实时通道，等待服务处理。");
                    }
                    if (state is "discarded" or "unknown")
                    {
                        _notSentUntil = state == "discarded" ? Environment.TickCount64 + 3000 : 0;
                        DriveMessage(state == "discarded" ? "未发送，已保留草稿。" : "发送结果未确认，不会自动重发。");
                    }
                    if (state is "sent" or "unknown" or "discarded") _driveSendId = null;
                    RefreshDriveHeader();
                };
            }
            if (external != null)
            {
                external.Update("connecting");
                control.InstructionStatus = external.Instruction;
                control.StepReleased = steps => external.Update("running", steps);
            }
            bool openOnFirstFrame = _driveMicRequested;
            SyncPrepareVoice(false);
            _driveMicRequested = false;
            control.Changed = () =>
            {
                if (!Current() || !ReferenceEquals(_driveControl, control)) return;
                external?.Update(control.Paused ? "paused" : control.Connected ? "running" : "connecting");
                if (openOnFirstFrame && control.Connected && control.VoiceAllowed)
                {
                    openOnFirstFrame = false;
                    if (window != null && DriveCurrent(window) && !DriveSession.Revoked) control.Voice.Enable();
                }
                RefreshDriveHeader();
            };
        }
        _driveBusy = DriveSession.HeaderOwns = true;
        _driveArmed = false;
        if (window != null)
        {
            _driveResult = _driveHint = null;
            _driveConfig = config;
            if (!run) _driveManualLocked = VM.IsSurfaceInputLocked(window.Target.Channel);
            if (!run) SyncPrepareVoice(_driveMicRequested && config.VoiceEnabled && external == null);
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
                    await PrepareDriveDeviceAsync();
                    ct.ThrowIfCancellationRequested();
                    Validate();
                    external?.Update("pending_confirmation");
                    UpdateDriveConsent();
                    return;
                }
                var owner = _driveAccount ?? throw SkyReceipt.Invalid();
                Report("正在建立实时连接…");
                await DriveSession.DriveAsync(window, owner, new SkydiveEngine(owner.Workspace!, config.RealtimeModel, config.ReasoningEffort),
                    instruction, _driveControl ?? throw SkyReceipt.Invalid(), Validate, Show, Report, ct, window.Controlled ? DrivePolicy : null);
                Validate();
                _driveResult = DriveStatus.Text;
                succeeded = true;
            }, retainPreview: !run && window != null, console: console);
        }
        catch (Exception error)
        {
            var issue = (error as CodexFailure)?.Issue ?? (error is OperationCanceledException ? CodexIssue.Cancelled : CodexIssue.LocalTest);
            FailureLog.Write("sky.header-drive", code: (int)issue, level: FailureLog.Level.Warning);
            if (Current())
            {
                _driveResult = DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage :
                    $"[SKY-{(int)issue}] " + (error is CodexFailure known ? known.Message :
                        _driveControl?.VoiceFailure == true ? "麦克风不可用或权限被拒绝，请检查录音设备。" :
                        error is TimeoutException ? "暂停或等待已超时，请重新预览。" : "操作中止，请检查账号、窗口和连接。");
                Report(_driveResult);
            }
        }
        finally
        {
            if (generation == _driveGeneration)
            {
                if (run)
                {
                    _driveControl?.Disconnect();
                    _driveControl = null;
                    _driveMicRequested = false;
                    if (!console) DriveCommand.Text = "";
                }
                _driveBusy = false;
                if (DriveSession.Preview == null || !DriveSession.CanDrive)
                {
                    DriveSession.HeaderOwns = false;
                    if (window != null) ResetDriveSelection();
                    FinishExternal(succeeded ? "ended_unverified" : "failed");
                }
                RefreshDriveHeader();
            }
        }
    }
}
